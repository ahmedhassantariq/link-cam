import Foundation
import Network

/// TCP server the Windows app connects to (over Wi-Fi, or over USB through Apple's usbmux service).
/// Handles pairing-based authentication, encryption, and adaptive bitrate / frame dropping.
final class StreamServer {
    struct Stats {
        var bitrate = 0
        var targetBitrate = 0
        var droppedFrames = 0
        var pendingKB = 0
        var sendKbps = 0
    }

    let queue = DispatchQueue(label: "linkcam.server", qos: .userInitiated)

    // Main-queue callbacks
    var onClientAuthenticated: ((String) -> Void)?
    var onClientDisconnected: (() -> Void)?
    var onUnknownPC: ((String) -> Void)?
    var onControl: (([String: Any]) -> Void)?
    var onListenerState: ((String) -> Void)?

    // Server-queue callbacks (fast path, keep them cheap)
    var onRequestKeyframe: (() -> Void)?
    var onBitrateChange: ((Int) -> Void)?

    private let pairing: PairingStore
    private let deviceName: String
    private var listener: NWListener?
    private var pending: [ObjectIdentifier: ClientSession] = [:]
    private var active: ClientSession?
    private var capabilities: [String: Any] = [:]

    // Adaptive bitrate state (server queue only)
    static let minBitrate = 400_000
    private var targetBitrate = 6_000_000
    private var currentBitrate = 3_000_000
    private var lastCongestion = Date.distantPast
    private var lastDecrease = Date.distantPast
    private var lastIncrease = Date.distantPast
    private var lastKeyframeRequest = Date.distantPast
    private var dropping = false
    private var graceUntil = Date.distantPast     // just resumed: tolerate the keyframe in flight
    private var lastKeyframeBytes = 0
    // Feedback from the PC (netstats): receive rate and queuing delay it measures.
    private var lastFeedbackAt = Date.distantPast
    private var lastQueueDelayMs = 0
    private var droppedFrames = 0
    private var bytesAtLastTick = 0
    private var timer: DispatchSourceTimer?

    private let statsLock = NSLock()
    private var _stats = Stats()
    var stats: Stats { statsLock.lock(); defer { statsLock.unlock() }; return _stats }

    var hasClient: Bool { queue.sync { active != nil } }

    init(pairing: PairingStore, deviceName: String) {
        self.pairing = pairing
        self.deviceName = deviceName
    }

    // MARK: - Listener

    func start() {
        queue.async { [self] in
            startListener()
            if timer == nil {
                let t = DispatchSource.makeTimerSource(queue: queue)
                t.schedule(deadline: .now() + 0.5, repeating: 0.5)
                t.setEventHandler { [weak self] in self?.tick() }
                t.resume()
                timer = t
            }
        }
    }

    /// Call when returning to the foreground: iOS may have torn the listener down.
    func ensureListening() {
        queue.async { [self] in
            if listener == nil { startListener() }
        }
    }

    private func startListener() {
        listener?.cancel()
        listener = nil
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.enableKeepalive = true
        tcp.keepaliveIdle = 5
        tcp.keepaliveInterval = 2
        tcp.keepaliveCount = 3
        let params = NWParameters(tls: nil, tcp: tcp)
        params.allowLocalEndpointReuse = true
        guard let port = NWEndpoint.Port(rawValue: LinkCamProtocol.port),
              let l = try? NWListener(using: params, on: port) else {
            report("Could not open port \(LinkCamProtocol.port)")
            retryListener()
            return
        }
        l.service = NWListener.Service(name: deviceName, type: LinkCamProtocol.bonjourType)
        l.newConnectionHandler = { [weak self] conn in self?.accept(conn) }
        l.stateUpdateHandler = { [weak self, weak l] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.report("Ready on port \(LinkCamProtocol.port)")
            case .waiting(let err):
                self.report("Waiting for network (\(err.localizedDescription))")
            case .failed(let err):
                self.report("Listener failed: \(err.localizedDescription)")
                if self.listener === l { self.listener = nil }
                l?.cancel()
                self.retryListener()
            default:
                break
            }
        }
        listener = l
        l.start(queue: queue)
    }

    private func retryListener() {
        queue.asyncAfter(deadline: .now() + 2) { [weak self] in
            guard let self, self.listener == nil else { return }
            self.startListener()
        }
    }

    private func report(_ text: String) {
        DispatchQueue.main.async { self.onListenerState?(text) }
    }

    // MARK: - Public sending API (any thread)

    func setCapabilities(_ caps: [String: Any]) {
        queue.async { self.capabilities = caps }
    }

    /// Ceiling chosen by the user / thermal state. The adaptive controller stays at or below it.
    func setTargetBitrate(_ bps: Int) {
        queue.async { [self] in
            targetBitrate = max(Self.minBitrate, bps)
            if currentBitrate > targetBitrate {
                currentBitrate = targetBitrate
                onBitrateChange?(currentBitrate)
            }
        }
    }

    var currentBitrateValue: Int { queue.sync { currentBitrate } }

    /// Backlog (bytes not yet handed to the network) above which we stop sending video.
    /// About 1 s of video, and never less than two keyframes, so one big keyframe in flight
    /// doesn't look like congestion.
    private var dropThreshold: Int {
        max(currentBitrate / 8, 2 * lastKeyframeBytes, 400_000)
    }

    func sendVideo(tsMicros: UInt64, isKeyframe: Bool, annexB: Data) {
        queue.async { [self] in
            guard let s = active else { return }
            let now = Date()
            if isKeyframe { lastKeyframeBytes = annexB.count }
            let limit = dropThreshold
            if dropping {
                // Resume only on a keyframe (P-frames depend on the frames we dropped).
                if isKeyframe && s.pendingBytes < limit / 3 {
                    dropping = false
                    graceUntil = now.addingTimeInterval(1.0)
                } else {
                    droppedFrames += 1
                    return
                }
            } else if s.pendingBytes > (now < graceUntil ? limit * 2 : limit) {
                // The network really can't keep up: stop until the backlog drains, then resume on a keyframe.
                dropping = true
                droppedFrames += 1
                return
            }
            var body = Data(capacity: annexB.count + 9)
            body.appendBE(tsMicros)
            body.append(UInt8(isKeyframe ? 1 : 0))
            body.append(annexB)
            send(s, .video, body: body)
        }
    }

    func sendAudio(tsMicros: UInt64, pcm: Data) {
        queue.async { [self] in
            guard let s = active else { return }
            // Audio is tiny; only drop it when the link is badly backed up (> ~2 s).
            if s.pendingBytes > max(currentBitrate / 4, 500_000) { return }
            var body = Data(capacity: pcm.count + 8)
            body.appendBE(tsMicros)
            body.append(pcm)
            send(s, .audio, body: body)
        }
    }

    func sendJSON(_ type: MsgType, _ object: [String: Any]) {
        queue.async { [self] in
            guard let s = active else { return }
            send(s, type, body: Data.json(object))
        }
    }

    func disconnectClient() {
        queue.async { [self] in
            if let s = active { close(s) }
        }
    }

    // MARK: - Connections

    private func accept(_ conn: NWConnection) {
        let s = ClientSession(connection: conn)
        pending[ObjectIdentifier(s)] = s
        conn.stateUpdateHandler = { [weak self, weak s] state in
            guard let self, let s else { return }
            switch state {
            case .ready: self.receiveFrame(s)
            case .failed, .cancelled: self.close(s)
            default: break
            }
        }
        conn.start(queue: queue)
        // Unauthenticated connections get 10 s to finish the handshake.
        queue.asyncAfter(deadline: .now() + 10) { [weak self, weak s] in
            guard let self, let s, s.state != .authed else { return }
            self.close(s)
        }
    }

    private func close(_ s: ClientSession) {
        guard !s.closed else { return }
        s.closed = true
        s.conn.cancel()
        pending.removeValue(forKey: ObjectIdentifier(s))
        if active === s {
            active = nil
            dropping = false
            DispatchQueue.main.async { self.onClientDisconnected?() }
        }
    }

    private func receiveFrame(_ s: ClientSession) {
        s.conn.receive(minimumIncompleteLength: 4, maximumLength: 4) { [weak self, weak s] data, _, _, error in
            guard let self, let s, !s.closed else { return }
            guard error == nil, let data, data.count == 4, let len = data.readBE(UInt32.self, at: 0) else {
                self.close(s); return
            }
            let n = Int(len)
            guard n > 0, n <= LinkCamProtocol.maxControlFrame else { self.close(s); return }
            s.conn.receive(minimumIncompleteLength: n, maximumLength: n) { [weak self, weak s] body, _, _, error in
                guard let self, let s, !s.closed else { return }
                guard error == nil, let body, body.count == n else { self.close(s); return }
                self.handle(s, payload: Data(body))
                if !s.closed { self.receiveFrame(s) }
            }
        }
    }

    private func handle(_ s: ClientSession, payload: Data) {
        switch s.state {
        case .hello:
            guard payload.first == MsgType.hello.rawValue,
                  let obj = parseJSONObject(Data(payload.dropFirst())),
                  let pcId = obj["pcId"] as? String,
                  let nonceB64 = obj["nonce"] as? String,
                  let clientNonce = Data(base64Encoded: nonceB64), clientNonce.count == 16 else {
                close(s); return
            }
            let helloName = (obj["pcName"] as? String) ?? "PC"
            guard let pc = pairing.pc(withID: pcId) else {
                sendPlainThenClose(s, .serverHello, ["v": LinkCamProtocol.version, "paired": false,
                                                    "deviceName": deviceName])
                DispatchQueue.main.async { self.onUnknownPC?(helloName) }
                return
            }
            let serverNonce = Data.random(count: 16)
            s.channel = SecureChannel(pairingKey: pc.key, clientNonce: clientNonce,
                                      serverNonce: serverNonce, isServer: true)
            s.pcName = pc.name
            sendPlain(s, .serverHello, ["v": LinkCamProtocol.version, "paired": true,
                                        "nonce": serverNonce.base64EncodedString(),
                                        "deviceName": deviceName])
            s.state = .auth

        case .auth:
            guard let ch = s.channel, let plain = try? ch.open(payload),
                  plain.first == MsgType.auth.rawValue else {
                close(s); return // wrong key -> PC isn't really paired
            }
            s.state = .authed
            pending.removeValue(forKey: ObjectIdentifier(s))
            if let old = active { close(old) }
            active = s
            dropping = false
            droppedFrames = 0
            lastKeyframeBytes = 0
            bytesAtLastTick = 0
            lastFeedbackAt = .distantPast
            lastQueueDelayMs = 0
            currentBitrate = min(4_000_000, targetBitrate)
            onBitrateChange?(currentBitrate)
            var caps = capabilities
            caps["deviceName"] = deviceName
            caps["protocol"] = LinkCamProtocol.version
            send(s, .authOk, body: Data.json(caps))
            let name = s.pcName
            DispatchQueue.main.async { self.onClientAuthenticated?(name) }

        case .authed:
            guard let ch = s.channel, let plain = try? ch.open(payload),
                  let raw = plain.first, let type = MsgType(rawValue: raw) else {
                close(s); return
            }
            let body = Data(plain.dropFirst())
            switch type {
            case .ping:
                send(s, .pong, body: body)
            case .control:
                if let obj = parseJSONObject(body) {
                    let cmd = obj["cmd"] as? String
                    if cmd == "keyframe" {
                        onRequestKeyframe?()
                    } else if cmd == "netstats" {
                        handleNetstats(obj)
                    } else {
                        DispatchQueue.main.async { self.onControl?(obj) }
                    }
                }
            default:
                break
            }
        }
    }

    private func sendPlain(_ s: ClientSession, _ type: MsgType, _ object: [String: Any]) {
        s.conn.send(content: plainFrame(type, object), completion: .contentProcessed { _ in })
    }

    private func sendPlainThenClose(_ s: ClientSession, _ type: MsgType, _ object: [String: Any]) {
        s.conn.send(content: plainFrame(type, object), completion: .contentProcessed { [weak self, weak s] _ in
            guard let self, let s else { return }
            self.queue.asyncAfter(deadline: .now() + 0.3) { self.close(s) }
        })
    }

    private func plainFrame(_ type: MsgType, _ object: [String: Any]) -> Data {
        let json = Data.json(object)
        var frame = Data(capacity: json.count + 5)
        frame.appendBE(UInt32(json.count + 1))
        frame.append(type.rawValue)
        frame.append(json)
        return frame
    }

    @discardableResult
    private func send(_ s: ClientSession, _ type: MsgType, body: Data) -> Bool {
        guard let ch = s.channel, !s.closed else { return false }
        var plain = Data(capacity: body.count + 1)
        plain.append(type.rawValue)
        plain.append(body)
        guard let sealed = try? ch.seal(plain) else { return false }
        var frame = Data(capacity: sealed.count + 4)
        frame.appendBE(UInt32(sealed.count))
        frame.append(sealed)
        let n = frame.count
        s.pendingBytes += n
        s.conn.send(content: frame, completion: .contentProcessed { [weak self, weak s] error in
            guard let s else { return }
            s.pendingBytes -= n
            s.bytesSent += n
            if error != nil { self?.close(s) }
        })
        return true
    }

    // MARK: - Adaptive bitrate controller (every 0.5 s)

    /// Delay-based rate control driven by the PC's measurements (every 0.5 s).
    /// Queuing delay rising = Wi-Fi is buffering = send less, before frames have to be dropped.
    private func handleNetstats(_ obj: [String: Any]) {
        let now = Date()
        let rxKbps = (obj["rxKbps"] as? NSNumber)?.intValue ?? 0
        let delay = (obj["delayMs"] as? NSNumber)?.intValue ?? 0
        lastFeedbackAt = now

        let congested = delay > 150 || (delay > 80 && delay > lastQueueDelayMs + 20)
        if congested {
            lastCongestion = now
            if now.timeIntervalSince(lastDecrease) > 0.5 {
                var newRate = Int(Double(currentBitrate) * 0.85)
                if rxKbps > 0 { newRate = min(newRate, rxKbps * 1000 * 9 / 10) }
                newRate = max(Self.minBitrate, newRate)
                if newRate != currentBitrate {
                    currentBitrate = newRate
                    onBitrateChange?(currentBitrate)
                }
                lastDecrease = now
            }
        } else if delay < 40, now.timeIntervalSince(lastCongestion) > 2,
                  now.timeIntervalSince(lastIncrease) > 1, currentBitrate < targetBitrate {
            currentBitrate = min(targetBitrate, Int(Double(currentBitrate) * 1.08) + 100_000)
            lastIncrease = now
            onBitrateChange?(currentBitrate)
        }
        lastQueueDelayMs = delay
    }

    private func tick() {
        guard let s = active else {
            publishStats(pending: 0, sendKbps: 0)
            return
        }
        let now = Date()

        // Without PC feedback (older Windows app), fall back to our own send backlog.
        if now.timeIntervalSince(lastFeedbackAt) > 2 {
            let backlogSeconds = Double(s.pendingBytes * 8) / Double(max(currentBitrate, 1))
            if backlogSeconds > 0.5 || dropping {
                lastCongestion = now
                if now.timeIntervalSince(lastDecrease) > 1.0 {
                    let newRate = max(Self.minBitrate, Int(Double(currentBitrate) * 0.8))
                    if newRate != currentBitrate {
                        currentBitrate = newRate
                        onBitrateChange?(currentBitrate)
                    }
                    lastDecrease = now
                }
            } else if now.timeIntervalSince(lastCongestion) > 4,
                      now.timeIntervalSince(lastIncrease) > 2,
                      currentBitrate < targetBitrate {
                currentBitrate = min(targetBitrate, Int(Double(currentBitrate) * 1.1) + 100_000)
                lastIncrease = now
                onBitrateChange?(currentBitrate)
            }
        } else if dropping {
            // Dropping means even the delay controller was too slow: cut harder.
            if now.timeIntervalSince(lastDecrease) > 1.0 {
                currentBitrate = max(Self.minBitrate, Int(Double(currentBitrate) * 0.7))
                onBitrateChange?(currentBitrate)
                lastDecrease = now
                lastCongestion = now
            }
        }

        // Backlog drained while dropping: ask the encoder for a keyframe so the stream can resume.
        if dropping && s.pendingBytes < dropThreshold / 3 && now.timeIntervalSince(lastKeyframeRequest) > 0.5 {
            lastKeyframeRequest = now
            onRequestKeyframe?()
        }

        let sent = s.bytesSent - bytesAtLastTick
        bytesAtLastTick = s.bytesSent
        publishStats(pending: s.pendingBytes, sendKbps: sent * 8 * 2 / 1000)
    }

    private func publishStats(pending: Int, sendKbps: Int) {
        statsLock.lock()
        _stats = Stats(bitrate: currentBitrate, targetBitrate: targetBitrate, droppedFrames: droppedFrames,
                       pendingKB: pending / 1024, sendKbps: sendKbps)
        statsLock.unlock()
    }
}

private final class ClientSession {
    enum State { case hello, auth, authed }
    let conn: NWConnection
    var state: State = .hello
    var channel: SecureChannel?
    var pcName = "PC"
    var pendingBytes = 0
    var bytesSent = 0
    var closed = false

    init(connection: NWConnection) { conn = connection }
}
