package com.linkcam

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import androidx.camera.core.ImageProxy
import kotlin.concurrent.thread

/**
 * Hardware H.264 encoder (MediaCodec) fed with YUV frames from CameraX ImageAnalysis.
 * encode()/stop() are called only from the camera analysis thread; the other setters are thread-safe.
 * Output is Annex-B; SPS/PPS are prepended to every keyframe so the PC can (re)start anywhere.
 */
class VideoEncoder(private val listener: Listener) {
    interface Listener {
        fun onFormat(width: Int, height: Int, fps: Int)
        fun onEncoded(annexB: ByteArray, keyframe: Boolean, tsMicros: Long)
    }

    @Volatile var targetBitrate = 3_000_000
    @Volatile var fps = 30
    @Volatile private var keyRequested = false

    private var codec: MediaCodec? = null
    private var session: Session? = null
    private var width = 0
    private var height = 0
    private var appliedBitrate = 0
    private var lastKeyUs = 0L

    private class Session(val codec: MediaCodec) {
        @Volatile var running = true
        @Volatile var csd: ByteArray? = null
        var thread: Thread? = null
    }

    fun requestKeyframe() {
        keyRequested = true
    }

    fun encode(image: ImageProxy, tsMicros: Long) {
        val w = image.width and 1.inv()
        val h = image.height and 1.inv()
        if (codec == null || w != width || h != height) {
            stop()
            if (!start(w, h)) return
        }
        val c = codec ?: return
        try {
            if (appliedBitrate != targetBitrate) {
                c.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, targetBitrate) })
                appliedBitrate = targetBitrate
            }
            // Keyframe at least every 2 s so a dropped frame never freezes the picture for long.
            if (tsMicros - lastKeyUs >= 2_000_000) keyRequested = true
            if (keyRequested) {
                keyRequested = false
                lastKeyUs = tsMicros
                c.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) })
            }

            val index = c.dequeueInputBuffer(5_000)
            if (index < 0) return // encoder busy: drop this frame
            val input = c.getInputImage(index)
            if (input != null) {
                copyPlanes(image, input, w, h)
            } else {
                // Rare: codec without Image input. Write NV12 into the raw buffer.
                val buf = c.getInputBuffer(index) ?: return
                buf.clear()
                writeNv12(image, buf, w, h)
            }
            c.queueInputBuffer(index, 0, w * h * 3 / 2, tsMicros, 0)
        } catch (e: IllegalStateException) {
            stop() // codec died (e.g. after a long suspend); it is recreated on the next frame
        }
    }

    private fun start(w: Int, h: Int): Boolean {
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible)
            setInteger(MediaFormat.KEY_BIT_RATE, targetBitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // real-time
            if (Build.VERSION.SDK_INT >= 29) setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
        }
        val c = try {
            MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        } catch (e: Exception) {
            return false
        }
        try {
            c.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            c.start()
        } catch (e: Exception) {
            c.release()
            return false
        }
        codec = c
        width = w
        height = h
        appliedBitrate = targetBitrate
        keyRequested = false
        lastKeyUs = 0L
        val s = Session(c)
        session = s
        s.thread = thread(name = "linkcam-encoder", isDaemon = true) { drain(s) }
        listener.onFormat(w, h, fps)
        return true
    }

    fun stop() {
        val c = codec ?: return
        val s = session
        codec = null
        session = null
        s?.running = false
        s?.thread?.join(300)
        try { c.stop() } catch (_: Exception) {}
        try { c.release() } catch (_: Exception) {}
    }

    private fun drain(s: Session) {
        val info = MediaCodec.BufferInfo()
        while (s.running) {
            val index = try {
                s.codec.dequeueOutputBuffer(info, 10_000)
            } catch (e: IllegalStateException) {
                return
            }
            when {
                index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                    val fmt = s.codec.outputFormat
                    val sps = fmt.getByteBuffer("csd-0")
                    val pps = fmt.getByteBuffer("csd-1")
                    if (sps != null && pps != null) {
                        val a = ByteArray(sps.remaining()).also { sps.get(it) }
                        val b = ByteArray(pps.remaining()).also { pps.get(it) }
                        s.csd = a + b
                    }
                }
                index >= 0 -> {
                    try {
                        val buf = s.codec.getOutputBuffer(index)
                        if (buf != null && info.size > 0) {
                            val data = ByteArray(info.size)
                            buf.position(info.offset)
                            buf.limit(info.offset + info.size)
                            buf.get(data)
                            if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                                s.csd = data
                            } else {
                                val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                                val csd = s.csd
                                listener.onEncoded(if (key && csd != null) csd + data else data, key, info.presentationTimeUs)
                            }
                        }
                        s.codec.releaseOutputBuffer(index, false)
                    } catch (e: IllegalStateException) {
                        return
                    }
                }
            }
        }
    }

    companion object {
        /** Copies Y, U, V planes honouring each side's row and pixel strides. */
        fun copyPlanes(src: ImageProxy, dst: android.media.Image, w: Int, h: Int) {
            val sp = src.planes
            val dp = dst.planes
            for (i in 0 until 3) {
                val s = sp[i]
                val d = dp[i]
                val pw = if (i == 0) w else w / 2
                val ph = if (i == 0) h else h / 2
                val sb = s.buffer
                val db = d.buffer
                val srs = s.rowStride
                val sps = s.pixelStride
                val drs = d.rowStride
                val dps = d.pixelStride
                if (sps == 1 && dps == 1) {
                    val row = ByteArray(pw)
                    for (y in 0 until ph) {
                        sb.position(y * srs)
                        sb.get(row, 0, pw)
                        db.position(y * drs)
                        db.put(row, 0, pw)
                    }
                } else {
                    for (y in 0 until ph) {
                        val so = y * srs
                        val doff = y * drs
                        for (x in 0 until pw) {
                            db.put(doff + x * dps, sb.get(so + x * sps))
                        }
                    }
                }
            }
        }

        private fun writeNv12(src: ImageProxy, out: java.nio.ByteBuffer, w: Int, h: Int) {
            val y = src.planes[0]
            val u = src.planes[1]
            val v = src.planes[2]
            for (row in 0 until h) {
                for (col in 0 until w) out.put(y.buffer.get(row * y.rowStride + col * y.pixelStride))
            }
            for (row in 0 until h / 2) {
                for (col in 0 until w / 2) {
                    out.put(u.buffer.get(row * u.rowStride + col * u.pixelStride))
                    out.put(v.buffer.get(row * v.rowStride + col * v.pixelStride))
                }
            }
        }
    }
}
