package com.linkcam

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.SystemClock
import kotlin.concurrent.thread
import kotlin.math.max

/** Microphone → 48 kHz mono s16le chunks of 20 ms, timestamped on the same clock as video (elapsedRealtime). */
class AudioCapture(private val onPcm: (ByteArray, Long) -> Unit) {
    @Volatile private var running = false
    private var record: AudioRecord? = null
    private var worker: Thread? = null

    @SuppressLint("MissingPermission") // checked by MainActivity before the service starts
    fun start(): Boolean {
        if (running) return true
        val minSize = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        if (minSize <= 0) return false
        val rec = try {
            // VOICE_COMMUNICATION enables the platform's noise suppression / echo cancellation.
            AudioRecord(
                MediaRecorder.AudioSource.VOICE_COMMUNICATION, RATE, AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT, max(minSize, RATE * 2 / 5)
            )
        } catch (e: Exception) {
            return false
        }
        if (rec.state != AudioRecord.STATE_INITIALIZED) {
            rec.release()
            return false
        }
        rec.startRecording()
        record = rec
        running = true
        worker = thread(name = "linkcam-audio", isDaemon = true, priority = Thread.MAX_PRIORITY) {
            val chunk = ByteArray(RATE / 50 * 2) // 20 ms
            while (running) {
                val n = rec.read(chunk, 0, chunk.size)
                if (n > 0) {
                    val endUs = SystemClock.elapsedRealtimeNanos() / 1000
                    val startUs = endUs - (n / 2) * 1_000_000L / RATE
                    onPcm(chunk.copyOf(n), startUs)
                }
            }
        }
        return true
    }

    fun stop() {
        running = false
        worker?.join(300)
        worker = null
        record?.let {
            try { it.stop() } catch (_: Exception) {}
            it.release()
        }
        record = null
    }

    companion object {
        const val RATE = 48_000
    }
}
