package com.linkcam

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.BatteryManager
import android.os.Binder
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.util.Size
import android.view.OrientationEventListener
import android.view.Surface
import androidx.camera.core.Camera
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.Preview
import androidx.camera.core.UseCase
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import androidx.lifecycle.LifecycleService
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import org.json.JSONArray
import org.json.JSONObject
import java.net.Inet4Address
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger

data class UiState(
    val connectedPc: String? = null,
    val serverStatus: String = "Starting…",
    val address: String? = null,
    val stats: String = "",
    val lens: String = "back",
    val resolution: String = "1080p",
    val fps: Int = 30,
    val maxBitrateKbps: Int = 0,
    val mic: Boolean = true,
    val torch: Boolean = false,
    val hasTorch: Boolean = false,
    val thermal: String = "nominal",
    val message: String? = null,
)

/**
 * Foreground service that owns the camera, microphone, encoder and server, so streaming keeps going
 * with the screen off or while other apps are open (unlike iOS).
 */
class StreamingService : LifecycleService(), StreamServer.Listener, VideoEncoder.Listener {

    inner class LocalBinder : Binder() {
        val service: StreamingService get() = this@StreamingService
    }

    private val binder = LocalBinder()
    private val main = Handler(Looper.getMainLooper())
    private val _state = MutableStateFlow(UiState())
    val state: StateFlow<UiState> = _state

    private lateinit var pairing: PairingStore
    private lateinit var server: StreamServer
    private val encoder = VideoEncoder(this)
    private val audio = AudioCapture { pcm, ts -> if (streaming && micOn) server.sendAudio(ts, pcm) }
    private val analysisExecutor = Executors.newSingleThreadExecutor()

    private var cameraProvider: ProcessCameraProvider? = null
    private var camera: Camera? = null
    private var analysis: ImageAnalysis? = null
    private var previewProvider: Preview.SurfaceProvider? = null
    private var cameraPaused = false
    private var targetRotation = Surface.ROTATION_0
    private var orientationListener: OrientationEventListener? = null

    @Volatile private var streaming = false
    @Volatile private var micOn = true
    @Volatile private var effectiveFps = 30
    private var lastFrameNs = 0L // analysis thread only
    private val frameCounter = AtomicInteger()
    private var measuredFps = 0

    private var nsd: NsdManager? = null
    private var nsdListener: NsdManager.RegistrationListener? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private val ticker = object : Runnable {
        override fun run() {
            statusTick()
            main.postDelayed(this, 1000)
        }
    }

    // ------------------------------------------------------------- lifecycle

    override fun onCreate() {
        super.onCreate()
        startAsForeground()
        pairing = PairingStore.get(this)
        server = StreamServer(pairing, deviceName(), this)
        server.start()
        registerNsd()
        applyBitrateCeiling()

        orientationListener = object : OrientationEventListener(this) {
            override fun onOrientationChanged(degrees: Int) {
                if (degrees == ORIENTATION_UNKNOWN) return
                // Physical orientation -> output orientation, so a phone lying sideways on a stand sends landscape.
                val rotation = when (degrees) {
                    in 45..134 -> Surface.ROTATION_270
                    in 135..224 -> Surface.ROTATION_180
                    in 225..314 -> Surface.ROTATION_90
                    else -> Surface.ROTATION_0
                }
                if (rotation != targetRotation) {
                    targetRotation = rotation
                    analysis?.targetRotation = rotation
                }
            }
        }.also { if (it.canDetectOrientation()) it.enable() }

        if (Build.VERSION.SDK_INT >= 29) {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            pm.addThermalStatusListener(ContextCompat.getMainExecutor(this)) { applyThermal(it) }
            applyThermal(pm.currentThermalStatus)
        }

        ProcessCameraProvider.getInstance(this).also { future ->
            future.addListener({
                cameraProvider = future.get()
                bindCamera()
            }, ContextCompat.getMainExecutor(this))
        }
        audio.start()
        main.post(ticker)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        super.onStartCommand(intent, flags, startId)
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        return START_STICKY
    }

    override fun onBind(intent: Intent): IBinder {
        super.onBind(intent)
        return binder
    }

    override fun onDestroy() {
        main.removeCallbacks(ticker)
        orientationListener?.disable()
        streaming = false
        server.stop()
        audio.stop()
        analysisExecutor.execute { encoder.stop() }
        analysisExecutor.shutdown()
        cameraProvider?.unbindAll()
        nsdListener?.let { l -> try { nsd?.unregisterService(l) } catch (_: Exception) {} }
        releaseLocks()
        super.onDestroy()
    }

    private fun startAsForeground() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.createNotificationChannel(NotificationChannel(CHANNEL, "LinkCam streaming", NotificationManager.IMPORTANCE_LOW))
        val type = if (Build.VERSION.SDK_INT >= 30) {
            ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
        } else {
            0
        }
        ServiceCompat.startForeground(this, NOTIFICATION_ID, buildNotification("Waiting for your PC…"), type)
    }

    private fun buildNotification(text: String): Notification {
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE
        )
        val stop = PendingIntent.getService(
            this, 1, Intent(this, StreamingService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("LinkCam")
            .setContentText(text)
            .setOngoing(true)
            .setContentIntent(open)
            .addAction(0, "Stop", stop)
            .build()
    }

    private fun updateNotification(text: String) {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.notify(NOTIFICATION_ID, buildNotification(text))
    }

    // ------------------------------------------------------------- camera

    /** The activity shows a live preview while it is visible. */
    fun attachPreview(provider: Preview.SurfaceProvider?) {
        main.post {
            previewProvider = provider
            bindCamera()
        }
    }

    /** The QR scanner needs the camera for a moment. */
    fun pauseCamera() = main.post {
        cameraPaused = true
        cameraProvider?.unbindAll()
    }

    fun resumeCamera() = main.post {
        cameraPaused = false
        bindCamera()
    }

    private fun bindCamera() {
        val provider = cameraProvider ?: return
        if (cameraPaused) return
        provider.unbindAll()
        val s = _state.value
        val size = if (effectiveResolution() == "720p") Size(1280, 720) else Size(1920, 1080)
        val selector = ResolutionSelector.Builder()
            .setResolutionStrategy(ResolutionStrategy(size, ResolutionStrategy.FALLBACK_RULE_CLOSEST_LOWER_THEN_HIGHER))
            .build()
        val a = ImageAnalysis.Builder()
            .setResolutionSelector(selector)
            .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
            .setOutputImageFormat(ImageAnalysis.OUTPUT_IMAGE_FORMAT_YUV_420_888)
            .setOutputImageRotationEnabled(true)
            .setTargetRotation(targetRotation)
            .build()
        a.setAnalyzer(analysisExecutor) { image -> onFrame(image) }

        val useCases = mutableListOf<UseCase>(a)
        previewProvider?.let { p ->
            useCases += Preview.Builder().build().also { it.setSurfaceProvider(p) }
        }
        val cameraSelector = if (s.lens == "front") CameraSelector.DEFAULT_FRONT_CAMERA else CameraSelector.DEFAULT_BACK_CAMERA
        camera = try {
            provider.bindToLifecycle(this, cameraSelector, *useCases.toTypedArray())
        } catch (e: Exception) {
            _state.update { it.copy(message = "Camera error: ${e.message}") }
            null
        }
        analysis = a
        val hasTorch = camera?.cameraInfo?.hasFlashUnit() == true
        _state.update { it.copy(hasTorch = hasTorch, torch = it.torch && hasTorch) }
        if (_state.value.torch) camera?.cameraControl?.enableTorch(true)
        encoder.requestKeyframe()
        server.capabilities = capabilities()
    }

    private fun onFrame(image: ImageProxy) {
        try {
            if (!streaming) {
                encoder.stop()
                return
            }
            val now = SystemClock.elapsedRealtimeNanos()
            if (now - lastFrameNs < 900_000_000L / effectiveFps) return // software frame-rate cap
            lastFrameNs = now
            encoder.fps = effectiveFps
            encoder.encode(image, now / 1000)
            frameCounter.incrementAndGet()
        } finally {
            image.close()
        }
    }

    // ------------------------------------------------------------- settings (UI or PC)

    fun setLens(lens: String) = main.post {
        if (lens != _state.value.lens && (lens == "back" || lens == "front")) {
            _state.update { it.copy(lens = lens, torch = false) }
            bindCamera()
            pushStatus()
        }
    }

    fun setResolution(preset: String) = main.post {
        if (preset != _state.value.resolution && (preset == "720p" || preset == "1080p")) {
            _state.update { it.copy(resolution = preset) }
            bindCamera()
            applyBitrateCeiling()
            pushStatus()
        }
    }

    fun setFps(fps: Int) = main.post {
        if (fps in listOf(15, 24, 30)) {
            _state.update { it.copy(fps = fps) }
            updateEffectiveFps()
            pushStatus()
        }
    }

    fun setMaxBitrate(kbps: Int) = main.post {
        _state.update { it.copy(maxBitrateKbps = maxOf(0, kbps)) }
        applyBitrateCeiling()
        pushStatus()
    }

    fun setMic(on: Boolean) = main.post {
        micOn = on
        _state.update { it.copy(mic = on) }
        pushStatus()
    }

    fun setTorch(on: Boolean) = main.post {
        if (_state.value.hasTorch) {
            camera?.cameraControl?.enableTorch(on)
            _state.update { it.copy(torch = on) }
            pushStatus()
        }
    }

    fun setZoom(ratio: Float) = main.post {
        val zs = camera?.cameraInfo?.zoomState?.value ?: return@post
        camera?.cameraControl?.setZoomRatio(ratio.coerceIn(zs.minZoomRatio, minOf(zs.maxZoomRatio, 10f)))
    }

    fun disconnectPc() = server.disconnectClient()

    fun clearMessage() = _state.update { it.copy(message = null) }

    private fun handleControl(cmd: JSONObject) {
        when (cmd.optString("cmd")) {
            "setLens" -> setLens(cmd.optString("id"))
            "setResolution" -> setResolution(cmd.optString("preset"))
            "setFps" -> setFps(cmd.optInt("fps"))
            "setMaxBitrate" -> setMaxBitrate(cmd.optInt("kbps"))
            "mic" -> setMic(cmd.optBoolean("on"))
            "torch" -> setTorch(cmd.optBoolean("on"))
            "zoom" -> setZoom(cmd.optDouble("factor", 1.0).toFloat())
            // blur / centerStage / videoEffects are iPhone features; ignored here.
        }
    }

    // ------------------------------------------------------------- thermal / bitrate

    private fun applyThermal(status: Int) {
        val name = when {
            Build.VERSION.SDK_INT < 29 -> "nominal"
            status >= PowerManager.THERMAL_STATUS_CRITICAL -> "critical"
            status >= PowerManager.THERMAL_STATUS_SEVERE -> "serious"
            status >= PowerManager.THERMAL_STATUS_MODERATE -> "fair"
            else -> "nominal"
        }
        val changed = name != _state.value.thermal
        _state.update { it.copy(thermal = name) }
        if (changed) {
            updateEffectiveFps()
            applyBitrateCeiling()
            bindCamera() // resolution may change at "critical"
        }
    }

    private fun effectiveResolution() = if (_state.value.thermal == "critical") "720p" else _state.value.resolution

    private fun updateEffectiveFps() {
        val s = _state.value
        effectiveFps = when (s.thermal) {
            "serious" -> minOf(s.fps, 24)
            "critical" -> minOf(s.fps, 15)
            else -> s.fps
        }
    }

    private fun applyBitrateCeiling() {
        val s = _state.value
        var ceiling = if (s.maxBitrateKbps > 0) s.maxBitrateKbps * 1000 else if (effectiveResolution() == "720p") 5_000_000 else 10_000_000
        ceiling = when (s.thermal) {
            "serious" -> (ceiling * 0.7).toInt()
            "critical" -> (ceiling * 0.5).toInt()
            else -> ceiling
        }
        server.setTargetBitrate(ceiling)
    }

    // ------------------------------------------------------------- StreamServer.Listener (background threads)

    override fun onAuthenticated(pcName: String) {
        main.post {
            streaming = true
            acquireLocks()
            _state.update { it.copy(connectedPc = pcName, message = null) }
            server.sendJson(Msg.AUDIO_FORMAT, JSONObject().put("rate", AudioCapture.RATE).put("channels", 1).put("format", "s16le"))
            analysisExecutor.execute { encoder.stop() } // fresh encoder -> resends the format + keyframe
            updateNotification("Streaming to $pcName")
            pushStatus()
        }
    }

    override fun onDisconnected() {
        main.post {
            streaming = false
            releaseLocks()
            _state.update { it.copy(connectedPc = null, stats = "") }
            analysisExecutor.execute { encoder.stop() }
            updateNotification("Waiting for your PC…")
        }
    }

    override fun onUnknownPc(pcName: String) {
        _state.update {
            it.copy(message = "“$pcName” tried to connect but isn't paired. Tap “Pair with a PC” and scan the QR code in the Windows app.")
        }
    }

    override fun onControl(command: JSONObject) = handleControl(command)

    override fun onKeyframeRequest() = encoder.requestKeyframe()

    override fun onBitrateChange(bps: Int) {
        encoder.targetBitrate = bps
    }

    override fun onServerStatus(text: String) {
        _state.update { it.copy(serverStatus = text) }
    }

    // ------------------------------------------------------------- VideoEncoder.Listener (encoder threads)

    override fun onFormat(width: Int, height: Int, fps: Int) {
        server.sendJson(Msg.VIDEO_FORMAT, JSONObject().put("codec", "h264").put("width", width).put("height", height).put("fps", fps))
    }

    override fun onEncoded(annexB: ByteArray, keyframe: Boolean, tsMicros: Long) {
        server.sendVideo(tsMicros, keyframe, annexB)
    }

    // ------------------------------------------------------------- status

    private fun statusTick() {
        measuredFps = frameCounter.getAndSet(0)
        val st = server.stats
        val stats = if (_state.value.connectedPc != null) {
            "$measuredFps fps · %.1f Mbps · limit %.1f Mbps".format(st.sendKbps / 1000.0, st.bitrate / 1_000_000.0) +
                if (st.dropped > 0) " · ${st.dropped} dropped" else ""
        } else ""
        _state.update { it.copy(stats = stats, address = wifiAddress()) }
        pushStatus()
    }

    private fun pushStatus() {
        if (!server.hasClient) return
        val s = _state.value
        val st = server.stats
        val bm = getSystemService(Context.BATTERY_SERVICE) as BatteryManager
        val status = JSONObject()
            .put("paused", cameraPaused)
            .put("lens", s.lens)
            .put("blur", false)
            .put("mic", s.mic)
            .put("centerStage", false)
            .put("centerStageSupported", false)
            .put("portraitEffect", false)
            .put("torch", s.torch)
            .put("resolution", s.resolution)
            .put("effectiveResolution", effectiveResolution())
            .put("fps", measuredFps)
            .put("targetFps", effectiveFps)
            .put("bitrate", st.bitrate)
            .put("targetBitrate", st.targetBitrate)
            .put("sendKbps", st.sendKbps)
            .put("dropped", st.dropped)
            .put("thermal", s.thermal)
            .put("charging", bm.isCharging)
        val level = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
        if (level in 0..100) status.put("battery", level / 100.0)
        server.sendJson(Msg.STATUS, status)
    }

    private fun capabilities(): JSONObject = JSONObject()
        .put("model", "${Build.MANUFACTURER} ${Build.MODEL}")
        .put(
            "lenses", JSONArray()
                .put(JSONObject().put("id", "back").put("name", "Back camera"))
                .put(JSONObject().put("id", "front").put("name", "Front camera"))
        )
        .put("presets", JSONArray().put("720p").put("1080p"))
        .put("fpsOptions", JSONArray().put(15).put(24).put(30))
        .put(
            "features", JSONObject()
                .put("blur", false).put("videoEffects", false).put("centerStage", false)
                .put("torch", _state.value.hasTorch).put("zoom", true)
        )

    // ------------------------------------------------------------- network helpers

    private fun deviceName(): String {
        val model = Build.MODEL ?: "Android"
        val maker = Build.MANUFACTURER ?: ""
        return if (model.startsWith(maker, ignoreCase = true)) model else "$maker $model".trim()
    }

    private fun registerNsd() {
        val manager = getSystemService(Context.NSD_SERVICE) as NsdManager
        val info = NsdServiceInfo().apply {
            serviceName = deviceName()
            serviceType = LinkCamProtocol.NSD_TYPE
            port = LinkCamProtocol.PORT
        }
        val listener = object : NsdManager.RegistrationListener {
            override fun onServiceRegistered(info: NsdServiceInfo) {}
            override fun onRegistrationFailed(info: NsdServiceInfo, errorCode: Int) {
                _state.update { it.copy(message = "Auto-discovery unavailable (error $errorCode). Type this phone's IP address on the PC.") }
            }
            override fun onServiceUnregistered(info: NsdServiceInfo) {}
            override fun onUnregistrationFailed(info: NsdServiceInfo, errorCode: Int) {}
        }
        try {
            manager.registerService(info, NsdManager.PROTOCOL_DNS_SD, listener)
            nsd = manager
            nsdListener = listener
        } catch (e: Exception) {
            // discovery is optional
        }
    }

    private fun wifiAddress(): String? {
        val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val props = cm.getLinkProperties(cm.activeNetwork) ?: return null
        return props.linkAddresses.map { it.address }.firstOrNull { it is Inet4Address && !it.isLoopbackAddress }?.hostAddress
    }

    @Suppress("DEPRECATION")
    private fun acquireLocks() {
        if (wakeLock == null) {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "LinkCam:stream").also { it.acquire(12 * 60 * 60 * 1000L) }
        }
        if (wifiLock == null) {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
            val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
            wifiLock = wm.createWifiLock(mode, "LinkCam:wifi").also { it.acquire() }
        }
    }

    private fun releaseLocks() {
        wakeLock?.let { if (it.isHeld) it.release() }
        wakeLock = null
        wifiLock?.let { if (it.isHeld) it.release() }
        wifiLock = null
    }

    companion object {
        const val ACTION_STOP = "com.linkcam.STOP"
        private const val CHANNEL = "linkcam"
        private const val NOTIFICATION_ID = 1
    }
}
