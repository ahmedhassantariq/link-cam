package com.linkcam

import android.util.Base64
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.security.SecureRandom
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread
import kotlin.math.max
import kotlin.math.min

/**
 * TCP server the Windows app connects to (Wi-Fi, or USB via `adb forward`).
 * Pairing-based authentication, AES-GCM, and adaptive bitrate / frame dropping — same rules as the iPhone app.
 * Listener callbacks arrive on background threads.
 */
class StreamServer(
    private val pairing: PairingStore,
    private val deviceName: String,
    private val listener: Listener,
) {
    interface Listener {
        fun onAuthenticated(pcName: String)
        fun onDisconnected()
        fun onUnknownPc(pcName: String)
        fun onControl(command: JSONObject)
        fun onKeyframeRequest()
        fun onBitrateChange(bps: Int)
        fun onServerStatus(text: String)
    }

    data class Stats(val bitrate: Int, val targetBitrate: Int, val dropped: Int, val pendingKb: Int, val sendKbps: Int)

    @Volatile var capabilities: JSONObject = JSONObject()
    @Volatile private var active: Session? = null
    @Volatile private var stopped = false
    @Volatile var stats = Stats(0, 0, 0, 0, 0)
        private set

    private var serverSocket: ServerSocket? = null
    private val scheduler = Executors.newSingleThreadScheduledExecutor()
    private val random = SecureRandom()

    // Adaptive bitrate (guarded by `this`)
    private var targetBitrate = 6_000_000
    private var currentBitrate = 3_000_000
    private var lastCongestion = 0L
    private var lastDecrease = 0L
    private var lastIncrease = 0L
    private var lastKeyframeRequest = 0L
    @Volatile private var dropping = false
    @Volatile private var droppedFrames = 0
    private var bytesAtLastTick = 0L
    private var graceUntil = 0L               // just resumed: tolerate the keyframe in flight
    @Volatile private var lastKeyframeBytes = 0
    private var lastFeedbackAt = 0L           // PC netstats (receive rate + queuing delay)
    private var lastQueueDelayMs = 0

    val hasClient: Boolean get() = active != null

    fun start() {
        thread(name = "linkcam-accept", isDaemon = true) { acceptLoop() }
        scheduler.scheduleWithFixedDelay({ tick() }, 500, 500, TimeUnit.MILLISECONDS)
    }

    fun stop() {
        stopped = true
        try { serverSocket?.close() } catch (_: IOException) {}
        active?.close()
        scheduler.shutdownNow()
    }

    private fun acceptLoop() {
        while (!stopped) {
            try {
                val ss = ServerSocket()
                ss.reuseAddress = true
                ss.bind(InetSocketAddress(LinkCamProtocol.PORT))
                serverSocket = ss
                listener.onServerStatus("Ready on port ${LinkCamProtocol.PORT}")
                while (!stopped) {
                    val socket = ss.accept()
                    Session(socket).start()
                }
            } catch (e: IOException) {
                if (stopped) break
                listener.onServerStatus("Network error: ${e.message}. Retrying…")
                try { serverSocket?.close() } catch (_: IOException) {}
                Thread.sleep(2000)
            }
        }
    }

    // ------------------------------------------------------------- public send API (any thread)

    @Synchronized
    fun setTargetBitrate(bps: Int) {
        targetBitrate = max(MIN_BITRATE, bps)
        if (currentBitrate > targetBitrate) {
            currentBitrate = targetBitrate
            listener.onBitrateChange(currentBitrate)
        }
    }

    /** ~1 s of video and never less than two keyframes, so one big keyframe in flight isn't "congestion". */
    private fun dropThreshold(): Int = maxOf(currentBitrate / 8, 2 * lastKeyframeBytes, 400_000)

    @Synchronized
    fun sendVideo(tsMicros: Long, keyframe: Boolean, annexB: ByteArray) {
        val s = active ?: return
        val now = System.currentTimeMillis()
        if (keyframe) lastKeyframeBytes = annexB.size
        val limit = dropThreshold()
        val pending = s.pending.get()
        if (dropping) {
            if (keyframe && pending < limit / 3) {
                dropping = false
                graceUntil = now + 1000
            } else {
                droppedFrames++
                return
            }
        } else if (pending > (if (now < graceUntil) limit * 2L else limit.toLong())) {
            // The network really can't keep up: stop until the backlog drains, then resume on a keyframe.
            dropping = true
            droppedFrames++
            return
        }
        val body = ByteBuffer.allocate(9 + annexB.size).putLong(tsMicros).put((if (keyframe) 1 else 0).toByte()).put(annexB).array()
        s.send(Msg.VIDEO, body)
    }

    fun sendAudio(tsMicros: Long, pcm: ByteArray) {
        val s = active ?: return
        if (s.pending.get() > max(currentBitrate / 4, 500_000)) return
        val body = ByteBuffer.allocate(8 + pcm.size).putLong(tsMicros).put(pcm).array()
        s.send(Msg.AUDIO, body)
    }

    fun sendJson(type: Int, obj: JSONObject) {
        active?.send(type, obj.toString().toByteArray(Charsets.UTF_8))
    }

    fun disconnectClient() {
        active?.close()
    }

    // ------------------------------------------------------------- adaptive bitrate (every 0.5 s)

    /** Delay-based rate control driven by the PC's measurements (every 0.5 s). */
    @Synchronized
    private fun handleNetstats(obj: JSONObject) {
        val now = System.currentTimeMillis()
        val rxKbps = obj.optInt("rxKbps")
        val delay = obj.optInt("delayMs")
        lastFeedbackAt = now
        val congested = delay > 150 || (delay > 80 && delay > lastQueueDelayMs + 20)
        if (congested) {
            lastCongestion = now
            if (now - lastDecrease > 500) {
                var newRate = (currentBitrate * 0.85).toInt()
                if (rxKbps > 0) newRate = min(newRate, rxKbps * 1000 / 10 * 9)
                newRate = max(MIN_BITRATE, newRate)
                if (newRate != currentBitrate) {
                    currentBitrate = newRate
                    listener.onBitrateChange(currentBitrate)
                }
                lastDecrease = now
            }
        } else if (delay < 40 && now - lastCongestion > 2000 && now - lastIncrease > 1000 && currentBitrate < targetBitrate) {
            currentBitrate = min(targetBitrate, (currentBitrate * 1.08).toInt() + 100_000)
            lastIncrease = now
            listener.onBitrateChange(currentBitrate)
        }
        lastQueueDelayMs = delay
    }

    @Synchronized
    private fun tick() {
        val s = active
        if (s == null) {
            stats = Stats(currentBitrate, targetBitrate, droppedFrames, 0, 0)
            return
        }
        val now = System.currentTimeMillis()
        val pending = s.pending.get()

        if (now - lastFeedbackAt > 2000) {
            // No PC feedback (older Windows app): use our own send backlog.
            val backlogSeconds = pending * 8.0 / max(currentBitrate, 1)
            if (backlogSeconds > 0.5 || dropping) {
                lastCongestion = now
                if (now - lastDecrease > 1000) {
                    val newRate = max(MIN_BITRATE, (currentBitrate * 0.8).toInt())
                    if (newRate != currentBitrate) {
                        currentBitrate = newRate
                        listener.onBitrateChange(currentBitrate)
                    }
                    lastDecrease = now
                }
            } else if (now - lastCongestion > 4000 && now - lastIncrease > 2000 && currentBitrate < targetBitrate) {
                currentBitrate = min(targetBitrate, (currentBitrate * 1.1).toInt() + 100_000)
                lastIncrease = now
                listener.onBitrateChange(currentBitrate)
            }
        } else if (dropping && now - lastDecrease > 1000) {
            currentBitrate = max(MIN_BITRATE, (currentBitrate * 0.7).toInt())
            listener.onBitrateChange(currentBitrate)
            lastDecrease = now
            lastCongestion = now
        }

        if (dropping && pending < dropThreshold() / 3 && now - lastKeyframeRequest > 500) {
            lastKeyframeRequest = now
            listener.onKeyframeRequest()
        }

        val sent = s.bytesSent.get()
        val delta = sent - bytesAtLastTick
        bytesAtLastTick = sent
        stats = Stats(currentBitrate, targetBitrate, droppedFrames, (pending / 1024).toInt(), (delta * 8 * 2 / 1000).toInt())
    }

    @Synchronized
    private fun becomeActive(s: Session) {
        val old = active
        active = s
        dropping = false
        droppedFrames = 0
        bytesAtLastTick = 0
        lastKeyframeBytes = 0
        lastFeedbackAt = 0
        lastQueueDelayMs = 0
        currentBitrate = min(4_000_000, targetBitrate)
        listener.onBitrateChange(currentBitrate)
        old?.close()
    }

    // ------------------------------------------------------------- one connection

    private inner class Session(private val socket: Socket) {
        val pending = AtomicLong()
        val bytesSent = AtomicLong()
        private val queue = LinkedBlockingQueue<ByteArray>()
        private val sendLock = Any()
        private var channel: SecureChannel? = null
        @Volatile private var closed = false
        private var pcName = "PC"

        fun start() {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 256 * 1024
            socket.soTimeout = 10_000 // handshake must finish quickly
            thread(name = "linkcam-read", isDaemon = true) { readLoop() }
            thread(name = "linkcam-write", isDaemon = true) { writeLoop() }
        }

        private val input by lazy { DataInputStream(BufferedInputStream(socket.getInputStream())) }

        private fun readFrame(): ByteArray {
            val len = input.readInt()
            if (len <= 0 || len > LinkCamProtocol.MAX_INCOMING_FRAME) throw IOException("bad frame length $len")
            val b = ByteArray(len)
            input.readFully(b)
            return b
        }

        private fun readLoop() {
            try {
                if (!handshake()) return
                socket.soTimeout = 15_000 // the PC pings every second
                while (!closed) {
                    val plain = channel!!.open(readFrame())
                    if (plain.isEmpty()) continue
                    val body = plain.copyOfRange(1, plain.size)
                    when (plain[0].toInt() and 0xFF) {
                        Msg.PING -> send(Msg.PONG, body)
                        Msg.CONTROL -> {
                            val obj = JSONObject(String(body, Charsets.UTF_8))
                            when (obj.optString("cmd")) {
                                "keyframe" -> listener.onKeyframeRequest()
                                "netstats" -> handleNetstats(obj)
                                else -> listener.onControl(obj)
                            }
                        }
                    }
                }
            } catch (e: Exception) {
                // closed, timeout, bad data or wrong key
            } finally {
                close()
            }
        }

        private fun handshake(): Boolean {
            val hello = readFrame()
            if ((hello[0].toInt() and 0xFF) != Msg.HELLO) return false
            val obj = JSONObject(String(hello, 1, hello.size - 1, Charsets.UTF_8))
            val pcId = obj.optString("pcId")
            val clientNonce = Base64.decode(obj.optString("nonce"), Base64.DEFAULT)
            val helloName = obj.optString("pcName", "PC")
            if (clientNonce.size != 16) return false

            val pc = pairing.find(pcId)
            if (pc == null) {
                sendPlain(Msg.SERVER_HELLO, JSONObject().put("v", LinkCamProtocol.VERSION).put("paired", false).put("deviceName", deviceName))
                listener.onUnknownPc(helloName)
                Thread.sleep(300)
                return false
            }

            val serverNonce = ByteArray(16).also { random.nextBytes(it) }
            channel = SecureChannel(pc.key, clientNonce, serverNonce, isServer = true)
            pcName = pc.name
            sendPlain(
                Msg.SERVER_HELLO,
                JSONObject().put("v", LinkCamProtocol.VERSION).put("paired", true)
                    .put("nonce", Base64.encodeToString(serverNonce, Base64.NO_WRAP)).put("deviceName", deviceName)
            )

            // Throws if the PC doesn't have the right key.
            val auth = channel!!.open(readFrame())
            if (auth.isEmpty() || (auth[0].toInt() and 0xFF) != Msg.AUTH) return false

            becomeActive(this)
            val caps = JSONObject(capabilities.toString())
                .put("deviceName", deviceName)
                .put("protocol", LinkCamProtocol.VERSION)
            send(Msg.AUTH_OK, caps.toString().toByteArray(Charsets.UTF_8))
            listener.onAuthenticated(pcName)
            return true
        }

        private fun sendPlain(type: Int, obj: JSONObject) {
            val json = obj.toString().toByteArray(Charsets.UTF_8)
            val frame = ByteBuffer.allocate(5 + json.size).putInt(json.size + 1).put(type.toByte()).put(json).array()
            pending.addAndGet(frame.size.toLong())
            queue.put(frame)
        }

        fun send(type: Int, body: ByteArray) {
            synchronized(sendLock) {
                val ch = channel ?: return
                if (closed) return
                val plain = ByteArray(body.size + 1)
                plain[0] = type.toByte()
                System.arraycopy(body, 0, plain, 1, body.size)
                val sealed = ch.seal(plain)
                val frame = ByteBuffer.allocate(4 + sealed.size).putInt(sealed.size).put(sealed).array()
                pending.addAndGet(frame.size.toLong())
                queue.put(frame)
            }
        }

        private fun writeLoop() {
            try {
                val out = socket.getOutputStream()
                while (!closed) {
                    val frame = queue.poll(500, TimeUnit.MILLISECONDS) ?: continue
                    out.write(frame)
                    pending.addAndGet(-frame.size.toLong())
                    bytesSent.addAndGet(frame.size.toLong())
                }
            } catch (e: Exception) {
                // socket closed
            } finally {
                close()
            }
        }

        fun close() {
            if (closed) return
            closed = true
            try { socket.close() } catch (_: IOException) {}
            queue.clear()
            var wasActive = false
            synchronized(this@StreamServer) {
                if (active === this) {
                    active = null
                    dropping = false
                    wasActive = true
                }
            }
            if (wasActive) listener.onDisconnected()
        }
    }

    companion object {
        const val MIN_BITRATE = 400_000
    }
}
