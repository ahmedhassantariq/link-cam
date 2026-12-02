import Foundation
import AVFoundation
import UIKit

enum ResolutionPreset: String, CaseIterable, Identifiable {
    case hd720 = "720p"
    case hd1080 = "1080p"

    var id: String { rawValue }
    var sessionPreset: AVCaptureSession.Preset { self == .hd720 ? .hd1280x720 : .hd1920x1080 }
    /// Default bitrate ceiling; the adaptive controller goes lower when Wi-Fi is congested.
    var defaultBitrate: Int { self == .hd720 ? 5_000_000 : 10_000_000 }
}

struct LensInfo: Identifiable, Hashable {
    let id: String
    let name: String
}

/// State read from capture queues; guarded by a lock.
private final class SharedState {
    private let lock = NSLock()
    private var _streaming = false
    private var _blur = false
    private var _mic = true
    private var _fps = 30
    private var _frames = 0

    var streaming: Bool { get { read { _streaming } } set { write { _streaming = newValue } } }
    var blur: Bool { get { read { _blur } } set { write { _blur = newValue } } }
    var mic: Bool { get { read { _mic } } set { write { _mic = newValue } } }
    var fps: Int { get { read { _fps } } set { write { _fps = newValue } } }

    func countFrame() { write { _frames += 1 } }
    func takeFrameCount() -> Int { lock.lock(); defer { lock.unlock() }; let f = _frames; _frames = 0; return f }

    private func read<T>(_ f: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return f() }
    private func write(_ f: () -> Void) { lock.lock(); f(); lock.unlock() }
}

/// Owns the capture session, the encoder and the server, and applies settings coming from
/// the phone UI or from the Windows app.
final class CameraController: NSObject, ObservableObject {
    // UI state (main thread)
    @Published private(set) var connectedPC: String?
    @Published private(set) var listenerStatus = "Starting…"
    @Published private(set) var interrupted = false
    @Published private(set) var lenses: [LensInfo] = []
    @Published private(set) var currentLensID: String?
    @Published private(set) var centerStageSupported = false
    @Published private(set) var centerStageOn = false
    @Published private(set) var torchSupported = false
    @Published private(set) var torchOn = false
    @Published private(set) var statsLine = ""
    @Published private(set) var thermal = ProcessInfo.processInfo.thermalState
    @Published private(set) var permissionDenied = false
    @Published private(set) var micPermission = true
    @Published var lastMessage: String?

    @Published var blurEnabled = false {
        didSet { shared.blur = blurEnabled; pushStatus() }
    }
    @Published var micEnabled = true {
        didSet { shared.mic = micEnabled; pushStatus() }
    }
    @Published var resolution: ResolutionPreset = .hd1080 {
        didSet { if oldValue != resolution { applyResolutionAndRate() } }
    }
    @Published var fps = 30 {
        didSet { if oldValue != fps { applyResolutionAndRate() } }
    }
    /// 0 = automatic (based on resolution)
    @Published var maxBitrateKbps = 0 {
        didSet { applyBitrateCeiling() }
    }

    let session = AVCaptureSession()
    let server: StreamServer

    private let pairing: PairingStore
    private let sessionQueue = DispatchQueue(label: "linkcam.session")
    private let videoQueue = DispatchQueue(label: "linkcam.video", qos: .userInteractive)
    private let audioQueue = DispatchQueue(label: "linkcam.audio", qos: .userInteractive)
    private let videoOutput = AVCaptureVideoDataOutput()
    private let audioOutput = AVCaptureAudioDataOutput()
    private var videoInput: AVCaptureDeviceInput?
    private var devices: [AVCaptureDevice] = []
    private var rotationCoordinator: AVCaptureDevice.RotationCoordinator?
    private var rotationObservation: NSKeyValueObservation?

    private let shared = SharedState()
    private let encoder = H264Encoder()          // video queue only
    private let audioPacker = AudioPacker()      // audio queue only
    private let blur = BackgroundBlur()          // video queue only
    private var encoderActive = false            // video queue only
    private var lastFramePTS = CMTime.invalid    // video queue only

    private var started = false
    private var appActive = true
    private var measuredFps = 0
    private var statusTimer: Timer?

    init(pairing: PairingStore) {
        self.pairing = pairing
        self.server = StreamServer(pairing: pairing, deviceName: UIDevice.current.name)
        super.init()
    }

    // MARK: - Lifecycle

    func start() {
        guard !started else { return }
        started = true
        UIDevice.current.isBatteryMonitoringEnabled = true
        wireServer()
        wireEncoder()
        observeNotifications()
        applyBitrateCeiling()

        AVCaptureDevice.requestAccess(for: .video) { videoOK in
            AVCaptureDevice.requestAccess(for: .audio) { audioOK in
                DispatchQueue.main.async {
                    self.micPermission = audioOK
                    guard videoOK else {
                        self.permissionDenied = true
                        return
                    }
                    self.sessionQueue.async {
                        self.configureSession(includeAudio: audioOK)
                        self.session.startRunning()
                    }
                    self.server.start()
                }
            }
        }

        statusTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            self?.statusTick()
        }
    }

    /// The QR scanner needs the camera; pause our session while it is open.
    func pauseForScanning() {
        sessionQueue.async { self.session.stopRunning() }
    }

    func resumeAfterScanning() {
        sessionQueue.async { if !self.session.isRunning { self.session.startRunning() } }
    }

    func disconnectPC() {
        server.disconnectClient()
    }

    // MARK: - Wiring

    private func wireServer() {
        server.onListenerState = { [weak self] text in self?.listenerStatus = text }
        server.onClientAuthenticated = { [weak self] name in
            guard let self else { return }
            self.connectedPC = name
            self.lastMessage = nil
            self.shared.streaming = true
            self.videoQueue.async {
                // Fresh session -> resends the video format and starts with a keyframe.
                self.encoder.invalidate()
                self.encoder.requestKeyframe()
            }
            self.server.sendJSON(.audioFormat, ["rate": Int(AudioPacker.sampleRate), "channels": 1, "format": "s16le"])
            self.pushStatus()
        }
        server.onClientDisconnected = { [weak self] in
            guard let self else { return }
            self.connectedPC = nil
            self.shared.streaming = false
            self.videoQueue.async {
                self.encoder.invalidate()
                self.encoderActive = false
            }
        }
        server.onUnknownPC = { [weak self] name in
            self?.lastMessage = "“\(name)” tried to connect but isn't paired. Tap “Pair with a PC” and scan the QR code in the Windows app."
        }
        server.onControl = { [weak self] obj in self?.handleControl(obj) }
        server.onRequestKeyframe = { [weak self] in
            guard let self else { return }
            self.videoQueue.async { self.encoder.requestKeyframe() }
        }
        server.onBitrateChange = { [weak self] bps in
            guard let self else { return }
            self.videoQueue.async { self.encoder.setBitrate(bps) }
        }
    }

    private func wireEncoder() {
        encoder.onFormatChange = { [weak self] w, h, fps in
            self?.server.sendJSON(.videoFormat, ["codec": "h264", "width": w, "height": h, "fps": fps])
        }
        encoder.onEncoded = { [weak self] data, isKey, ts in
            self?.server.sendVideo(tsMicros: ts, isKeyframe: isKey, annexB: data)
        }
    }

    private func observeNotifications() {
        let nc = NotificationCenter.default
        nc.addObserver(forName: AVCaptureSession.wasInterruptedNotification, object: session, queue: .main) { [weak self] _ in
            self?.interrupted = true
            self?.pushStatus()
        }
        nc.addObserver(forName: AVCaptureSession.interruptionEndedNotification, object: session, queue: .main) { [weak self] _ in
            self?.interrupted = false
            self?.videoQueue.async { self?.encoder.requestKeyframe() }
            self?.pushStatus()
        }
        nc.addObserver(forName: AVCaptureSession.runtimeErrorNotification, object: session, queue: .main) { [weak self] _ in
            guard let self else { return }
            self.sessionQueue.asyncAfter(deadline: .now() + 0.5) {
                if !self.session.isRunning { self.session.startRunning() }
            }
        }
        nc.addObserver(forName: UIApplication.willResignActiveNotification, object: nil, queue: .main) { [weak self] _ in
            self?.appActive = false
            self?.pushStatus() // tell the PC right away, before iOS suspends the camera
        }
        nc.addObserver(forName: UIApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            self.appActive = true
            self.server.ensureListening()
            if self.started && !self.permissionDenied {
                self.sessionQueue.async { if !self.session.isRunning { self.session.startRunning() } }
            }
            self.pushStatus()
        }
        nc.addObserver(forName: ProcessInfo.thermalStateDidChangeNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            self.thermal = ProcessInfo.processInfo.thermalState
            self.applyResolutionAndRate()
        }
    }

    // MARK: - Session configuration (session queue)

    private func configureSession(includeAudio: Bool) {
        let audioSession = AVAudioSession.sharedInstance()
        // .videoChat enables voice processing (noise suppression, AGC) which suits calls.
        try? audioSession.setCategory(.playAndRecord, mode: .videoChat, options: [.allowBluetooth, .defaultToSpeaker])
        try? audioSession.setActive(true)

        session.beginConfiguration()
        session.automaticallyConfiguresApplicationAudioSession = false

        let preset = effectiveResolution.sessionPreset
        if session.canSetSessionPreset(preset) { session.sessionPreset = preset }

        devices = AVCaptureDevice.DiscoverySession(
            deviceTypes: [.builtInWideAngleCamera, .builtInUltraWideCamera, .builtInTelephotoCamera],
            mediaType: .video, position: .unspecified).devices
        let initial = devices.first { $0.position == .back && $0.deviceType == .builtInWideAngleCamera }
            ?? devices.first
        if let initial, let input = try? AVCaptureDeviceInput(device: initial), session.canAddInput(input) {
            session.addInput(input)
            videoInput = input
        }

        if includeAudio, let mic = AVCaptureDevice.default(for: .audio),
           let micInput = try? AVCaptureDeviceInput(device: mic), session.canAddInput(micInput) {
            session.addInput(micInput)
        }

        videoOutput.videoSettings = [
            // Video range (16-235) matches what Windows apps assume for NV12.
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
        ]
        videoOutput.alwaysDiscardsLateVideoFrames = true
        videoOutput.setSampleBufferDelegate(self, queue: videoQueue)
        if session.canAddOutput(videoOutput) { session.addOutput(videoOutput) }

        audioOutput.setSampleBufferDelegate(self, queue: audioQueue)
        if includeAudio, session.canAddOutput(audioOutput) { session.addOutput(audioOutput) }

        // iPad (and supported iPhones): keep the camera running in Split View / Slide Over.
        if session.isMultitaskingCameraAccessSupported {
            session.isMultitaskingCameraAccessEnabled = true
        }
        session.commitConfiguration()

        if let device = videoInput?.device {
            setupRotation(for: device)
            applyFrameRate(to: device)
        }
        publishDeviceInfo()
    }

    private func setupRotation(for device: AVCaptureDevice) {
        rotationObservation = nil
        let coordinator = AVCaptureDevice.RotationCoordinator(device: device, previewLayer: nil)
        rotationCoordinator = coordinator
        applyRotation(coordinator.videoRotationAngleForHorizonLevelCapture)
        // Follow the phone's physical orientation: landscape on a stand -> landscape video.
        rotationObservation = coordinator.observe(\.videoRotationAngleForHorizonLevelCapture, options: [.new]) { [weak self] c, _ in
            let angle = c.videoRotationAngleForHorizonLevelCapture
            self?.sessionQueue.async { self?.applyRotation(angle) }
        }
    }

    private func applyRotation(_ angle: CGFloat) {
        guard let conn = videoOutput.connection(with: .video), conn.isVideoRotationAngleSupported(angle) else { return }
        if conn.videoRotationAngle != angle { conn.videoRotationAngle = angle }
    }

    private var effectiveResolution: ResolutionPreset {
        thermal == .critical ? .hd720 : resolution
    }

    private var effectiveFps: Int {
        switch thermal {
        case .serious: return min(fps, 24)
        case .critical: return min(fps, 15)
        default: return fps
        }
    }

    private func applyFrameRate(to device: AVCaptureDevice) {
        let target = Double(effectiveFps)
        shared.fps = effectiveFps
        let supported = device.activeFormat.videoSupportedFrameRateRanges.contains {
            $0.minFrameRate <= target && target <= $0.maxFrameRate
        }
        guard supported, (try? device.lockForConfiguration()) != nil else { return }
        let duration = CMTime(value: 1, timescale: CMTimeScale(target))
        device.activeVideoMinFrameDuration = duration
        device.activeVideoMaxFrameDuration = duration
        device.unlockForConfiguration()
    }

    private func applyResolutionAndRate() {
        let preset = effectiveResolution.sessionPreset
        let rate = effectiveFps
        shared.fps = rate
        sessionQueue.async {
            if self.session.sessionPreset != preset, self.session.canSetSessionPreset(preset) {
                self.session.beginConfiguration()
                self.session.sessionPreset = preset
                self.session.commitConfiguration()
            }
            if let device = self.videoInput?.device { self.applyFrameRate(to: device) }
            self.publishDeviceInfo()
        }
        videoQueue.async { self.encoder.setFrameRate(rate) }
        applyBitrateCeiling()
        pushStatus()
    }

    private func applyBitrateCeiling() {
        var ceiling = maxBitrateKbps > 0 ? maxBitrateKbps * 1000 : effectiveResolution.defaultBitrate
        switch thermal {
        case .serious: ceiling = Int(Double(ceiling) * 0.7)
        case .critical: ceiling = Int(Double(ceiling) * 0.5)
        default: break
        }
        server.setTargetBitrate(ceiling)
    }

    func selectLens(_ id: String) {
        sessionQueue.async {
            guard let device = self.devices.first(where: { $0.uniqueID == id }),
                  device.uniqueID != self.videoInput?.device.uniqueID,
                  let newInput = try? AVCaptureDeviceInput(device: device) else { return }
            self.session.beginConfiguration()
            let old = self.videoInput
            if let old { self.session.removeInput(old) }
            if self.session.canAddInput(newInput) {
                self.session.addInput(newInput)
                self.videoInput = newInput
            } else if let old {
                self.session.addInput(old)
            }
            // Some lenses don't support every preset; fall back to 720p if needed.
            let preset = self.effectiveResolution.sessionPreset
            if self.session.canSetSessionPreset(preset) {
                self.session.sessionPreset = preset
            } else if self.session.canSetSessionPreset(.hd1280x720) {
                self.session.sessionPreset = .hd1280x720
            }
            self.session.commitConfiguration()
            if let d = self.videoInput?.device {
                self.setupRotation(for: d)
                self.applyFrameRate(to: d)
            }
            self.videoQueue.async {
                self.blur.reset()
                self.encoder.requestKeyframe()
            }
            self.publishDeviceInfo()
        }
    }

    func setCenterStage(_ on: Bool) {
        AVCaptureDevice.centerStageControlMode = .cooperative
        AVCaptureDevice.isCenterStageEnabled = on
        centerStageOn = AVCaptureDevice.isCenterStageEnabled
        pushStatus()
    }

    func setTorch(_ on: Bool) {
        sessionQueue.async {
            guard let d = self.videoInput?.device, d.hasTorch, d.isTorchModeSupported(on ? .on : .off),
                  (try? d.lockForConfiguration()) != nil else { return }
            d.torchMode = on ? .on : .off
            d.unlockForConfiguration()
            DispatchQueue.main.async { self.torchOn = on; self.pushStatus() }
        }
    }

    func setZoom(_ factor: Double) {
        sessionQueue.async {
            guard let d = self.videoInput?.device, (try? d.lockForConfiguration()) != nil else { return }
            let maxZoom = min(d.maxAvailableVideoZoomFactor, 10)
            d.videoZoomFactor = max(d.minAvailableVideoZoomFactor, min(CGFloat(factor), maxZoom))
            d.unlockForConfiguration()
        }
    }

    /// Opens Apple's Video Effects panel (Portrait blur, Studio Light, Center Stage on supported devices).
    func showVideoEffects() {
        AVCaptureDevice.showSystemUserInterface(.videoEffects)
    }

    private func publishDeviceInfo() {
        let list = devices.map { LensInfo(id: $0.uniqueID, name: Self.lensName($0)) }
        let device = videoInput?.device
        let current = device?.uniqueID
        let csSupported = device?.activeFormat.isCenterStageSupported ?? false
        let torch = device?.hasTorch ?? false
        DispatchQueue.main.async {
            self.lenses = list
            self.currentLensID = current
            self.centerStageSupported = csSupported
            self.centerStageOn = AVCaptureDevice.isCenterStageEnabled
            self.torchSupported = torch
            if !torch { self.torchOn = false }
            self.server.setCapabilities(self.capabilities())
            self.pushStatus()
        }
    }

    static func lensName(_ d: AVCaptureDevice) -> String {
        if d.position == .front { return "Front" }
        switch d.deviceType {
        case .builtInUltraWideCamera: return "Back Ultra Wide (0.5×)"
        case .builtInTelephotoCamera: return "Back Telephoto"
        default: return "Back Wide (1×)"
        }
    }

    // MARK: - Remote control from the PC (main thread)

    private func handleControl(_ obj: [String: Any]) {
        guard let cmd = obj["cmd"] as? String else { return }
        switch cmd {
        case "setLens":
            if let id = obj["id"] as? String { selectLens(id) }
        case "setResolution":
            if let p = obj["preset"] as? String, let r = ResolutionPreset(rawValue: p) { resolution = r }
        case "setFps":
            if let f = (obj["fps"] as? NSNumber)?.intValue, [15, 24, 30].contains(f) { fps = f }
        case "setMaxBitrate":
            if let k = (obj["kbps"] as? NSNumber)?.intValue { maxBitrateKbps = max(0, k) }
        case "mic":
            if let on = obj["on"] as? Bool { micEnabled = on }
        case "blur":
            if let on = obj["on"] as? Bool { blurEnabled = on }
        case "centerStage":
            if let on = obj["on"] as? Bool { setCenterStage(on) }
        case "torch":
            if let on = obj["on"] as? Bool { setTorch(on) }
        case "zoom":
            if let f = (obj["factor"] as? NSNumber)?.doubleValue { setZoom(f) }
        case "videoEffects":
            showVideoEffects()
        default:
            break
        }
        pushStatus()
    }

    // MARK: - Status

    private func capabilities() -> [String: Any] {
        [
            "model": Self.modelIdentifier(),
            "lenses": lenses.map { ["id": $0.id, "name": $0.name] },
            "presets": ResolutionPreset.allCases.map(\.rawValue),
            "fpsOptions": [15, 24, 30],
            "features": [
                "blur": true,
                "videoEffects": true,
                "centerStage": centerStageSupported,
                "torch": torchSupported,
                "zoom": true,
            ],
        ]
    }

    private func statusTick() {
        measuredFps = shared.takeFrameCount()
        let st = server.stats
        if connectedPC != nil {
            statsLine = "\(measuredFps) fps · \(st.sendKbps / 1000).\((st.sendKbps % 1000) / 100) Mbps · limit \(st.bitrate / 1_000_000).\((st.bitrate % 1_000_000) / 100_000) Mbps"
                + (st.droppedFrames > 0 ? " · \(st.droppedFrames) dropped" : "")
        } else {
            statsLine = ""
        }
        pushStatus()
    }

    func pushStatus() {
        guard connectedPC != nil else { return }
        let st = server.stats
        let device = UIDevice.current
        var status: [String: Any] = [
            "paused": interrupted || !appActive,
            "lens": currentLensID ?? "",
            "blur": blurEnabled,
            "mic": micEnabled && micPermission,
            "centerStage": centerStageOn,
            "centerStageSupported": centerStageSupported,
            "portraitEffect": AVCaptureDevice.isPortraitEffectEnabled,
            "torch": torchOn,
            "resolution": resolution.rawValue,
            "effectiveResolution": effectiveResolution.rawValue,
            "fps": measuredFps,
            "targetFps": effectiveFps,
            "bitrate": st.bitrate,
            "targetBitrate": st.targetBitrate,
            "sendKbps": st.sendKbps,
            "dropped": st.droppedFrames,
            "thermal": Self.thermalName(thermal),
            "charging": device.batteryState == .charging || device.batteryState == .full,
        ]
        if device.batteryLevel >= 0 { status["battery"] = Double(device.batteryLevel) }
        server.sendJSON(.status, status)
    }

    static func thermalName(_ s: ProcessInfo.ThermalState) -> String {
        switch s {
        case .nominal: return "nominal"
        case .fair: return "fair"
        case .serious: return "serious"
        case .critical: return "critical"
        @unknown default: return "unknown"
        }
    }

    static func modelIdentifier() -> String {
        var info = utsname()
        uname(&info)
        return withUnsafeBytes(of: &info.machine) { buf in
            String(decoding: buf.prefix(while: { $0 != 0 }), as: UTF8.self)
        }
    }
}

// MARK: - Capture delegates

extension CameraController: AVCaptureVideoDataOutputSampleBufferDelegate, AVCaptureAudioDataOutputSampleBufferDelegate {
    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer,
                       from connection: AVCaptureConnection) {
        if output === videoOutput {
            handleVideo(sampleBuffer)
        } else if output === audioOutput {
            handleAudio(sampleBuffer)
        }
    }

    private func handleVideo(_ sampleBuffer: CMSampleBuffer) {
        guard shared.streaming else {
            if encoderActive {
                encoder.invalidate()
                encoderActive = false
            }
            return
        }
        guard var pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)

        // Software frame-rate cap for lenses/formats that ignore the requested frame duration.
        let minInterval = 0.9 / Double(max(shared.fps, 1))
        if lastFramePTS.isValid, (pts - lastFramePTS).seconds < minInterval { return }
        lastFramePTS = pts

        if shared.blur, let blurred = blur.process(pixelBuffer) {
            pixelBuffer = blurred
        }
        encoderActive = true
        encoder.encode(pixelBuffer, pts: pts)
        shared.countFrame()
    }

    private func handleAudio(_ sampleBuffer: CMSampleBuffer) {
        guard shared.streaming, shared.mic, let pcm = audioPacker.convert(sampleBuffer) else { return }
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let micros = pts.isValid ? UInt64(max(0, pts.seconds * 1_000_000)) : 0
        server.sendAudio(tsMicros: micros, pcm: pcm)
    }
}
