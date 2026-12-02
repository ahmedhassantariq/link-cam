import SwiftUI
import AVFoundation
import UIKit

struct ContentView: View {
    @EnvironmentObject var camera: CameraController
    @EnvironmentObject var pairing: PairingStore
    @State private var showScanner = false
    @State private var dimmed = false
    @State private var savedBrightness: CGFloat = 0.5
    @State private var wifiAddress: String?

    var body: some View {
        ZStack {
            NavigationStack {
                List {
                    previewSection
                    statusSection
                    cameraSection
                    pairingSection
                    tipsSection
                }
                .navigationTitle("LinkCam")
                .toolbar {
                    ToolbarItem(placement: .topBarTrailing) {
                        Button { dim() } label: { Label("Dim screen", systemImage: "moon.fill") }
                    }
                }
                .sheet(isPresented: $showScanner, onDismiss: { camera.resumeAfterScanning() }) {
                    ScannerSheet { pc in
                        camera.lastMessage = "Paired with \(pc.name). Click Connect in the Windows app."
                    }
                    .environmentObject(pairing)
                }
            }

            if dimmed {
                // Saves battery and keeps the screen awake (iOS pauses the camera if the app leaves the foreground).
                Color.black.ignoresSafeArea()
                    .overlay(
                        VStack(spacing: 8) {
                            Image(systemName: camera.connectedPC != nil ? "video.fill" : "video.slash")
                            Text(camera.connectedPC != nil ? "Streaming to \(camera.connectedPC!)" : "Waiting for PC")
                            Text("Tap to wake").font(.footnote)
                        }
                        .foregroundStyle(.gray.opacity(0.5))
                    )
                    .onTapGesture { undim() }
                    .statusBarHidden()
            }
        }
        .onAppear { wifiAddress = NetworkInfo.wifiIPv4() }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            wifiAddress = NetworkInfo.wifiIPv4()
        }
    }

    // MARK: Sections

    private var previewSection: some View {
        Section {
            CameraPreview(session: camera.session)
                .aspectRatio(4.0 / 3.0, contentMode: .fit)
                .clipShape(RoundedRectangle(cornerRadius: 12))
                .overlay(alignment: .topLeading) {
                    if camera.connectedPC != nil {
                        Label("LIVE", systemImage: "dot.radiowaves.left.and.right")
                            .font(.caption.bold())
                            .padding(6)
                            .background(.red, in: Capsule())
                            .foregroundStyle(.white)
                            .padding(8)
                    }
                }
                .listRowInsets(EdgeInsets())
        }
    }

    private var statusSection: some View {
        Section("Status") {
            if camera.permissionDenied {
                Label("Camera access is off. Enable it in Settings › LinkCam.", systemImage: "exclamationmark.triangle")
                    .foregroundStyle(.red)
            }
            if let pc = camera.connectedPC {
                Label("Streaming to \(pc)", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                if !camera.statsLine.isEmpty {
                    Text(camera.statsLine).font(.footnote.monospacedDigit()).foregroundStyle(.secondary)
                }
                Button("Disconnect", role: .destructive) { camera.disconnectPC() }
            } else {
                Label("Waiting for your PC…", systemImage: "hourglass")
                Text(wifiAddress.map { "Wi-Fi address: \($0)  ·  port \(LinkCamProtocol.port)" }
                     ?? "Not on Wi-Fi — connect with a USB cable, or join the same Wi-Fi as your PC.")
                    .font(.footnote).foregroundStyle(.secondary)
                Text(camera.listenerStatus).font(.footnote).foregroundStyle(.secondary)
            }
            if camera.interrupted {
                Label("Camera paused by iOS. Keep LinkCam open on screen.", systemImage: "pause.circle")
                    .foregroundStyle(.orange)
            }
            if camera.thermal == .serious || camera.thermal == .critical {
                Label("iPhone is hot — quality reduced to protect it. Remove the case or point a fan at it.",
                      systemImage: "thermometer.sun")
                    .foregroundStyle(.orange)
            }
            if let msg = camera.lastMessage {
                Text(msg).font(.footnote).foregroundStyle(.orange)
            }
            if !camera.micPermission {
                Label("Microphone access is off — video only.", systemImage: "mic.slash").foregroundStyle(.orange)
            }
        }
    }

    private var cameraSection: some View {
        Section("Camera") {
            if !camera.lenses.isEmpty {
                Picker("Lens", selection: Binding(
                    get: { camera.currentLensID ?? "" },
                    set: { camera.selectLens($0) })) {
                    ForEach(camera.lenses) { lens in Text(lens.name).tag(lens.id) }
                }
            }
            Picker("Resolution", selection: $camera.resolution) {
                ForEach(ResolutionPreset.allCases) { Text($0.rawValue).tag($0) }
            }
            Picker("Frame rate", selection: $camera.fps) {
                Text("15 fps").tag(15)
                Text("24 fps").tag(24)
                Text("30 fps").tag(30)
            }
            Picker("Max bitrate", selection: $camera.maxBitrateKbps) {
                Text("Auto").tag(0)
                Text("2 Mbps").tag(2000)
                Text("4 Mbps").tag(4000)
                Text("8 Mbps").tag(8000)
                Text("12 Mbps").tag(12000)
                Text("20 Mbps (USB)").tag(20000)
            }
            Toggle("Microphone", isOn: $camera.micEnabled)
            Toggle("Background blur", isOn: $camera.blurEnabled)
            if camera.centerStageSupported {
                Toggle("Center Stage", isOn: Binding(get: { camera.centerStageOn },
                                                     set: { camera.setCenterStage($0) }))
            }
            if camera.torchSupported {
                Toggle("Torch", isOn: Binding(get: { camera.torchOn }, set: { camera.setTorch($0) }))
            }
            Button("Apple Video Effects (Portrait, Studio Light)…") { camera.showVideoEffects() }
        }
    }

    private var pairingSection: some View {
        Section {
            ForEach(pairing.pcs) { pc in
                VStack(alignment: .leading) {
                    Text(pc.name)
                    Text("Paired \(pc.added.formatted(date: .abbreviated, time: .omitted))")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            .onDelete { idx in idx.map { pairing.pcs[$0] }.forEach(pairing.remove) }
            Button {
                camera.pauseForScanning()
                showScanner = true
            } label: {
                Label("Pair with a PC", systemImage: "qrcode.viewfinder")
            }
        } header: {
            Text("Paired computers")
        } footer: {
            Text("Only paired PCs can connect. Video and audio are encrypted with a key shared through the QR code.")
        }
    }

    private var tipsSection: some View {
        Section("Tips") {
            Label("Keep LinkCam open and on screen. iOS stops the camera for apps in the background. Use the moon button to dim the screen.", systemImage: "iphone")
            Label("Plug in your iPhone for long calls.", systemImage: "battery.100.bolt")
            Label("Use 5 GHz Wi-Fi, or a USB cable for the most stable picture.", systemImage: "wifi")
            Label("In Zoom/Teams/Meet choose the camera “LinkCam”.", systemImage: "video")
        }
        .font(.footnote)
    }

    // MARK: Dimming

    private func dim() {
        savedBrightness = UIScreen.main.brightness
        UIScreen.main.brightness = 0.0
        dimmed = true
    }

    private func undim() {
        UIScreen.main.brightness = savedBrightness
        dimmed = false
    }
}

/// Live preview of what's being sent.
struct CameraPreview: UIViewRepresentable {
    let session: AVCaptureSession

    func makeUIView(context: Context) -> PreviewView {
        let v = PreviewView()
        v.previewLayer.session = session
        v.previewLayer.videoGravity = .resizeAspect
        v.backgroundColor = .black
        return v
    }

    func updateUIView(_ uiView: PreviewView, context: Context) {}
}

final class PreviewView: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var previewLayer: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }

    override func layoutSubviews() {
        super.layoutSubviews()
        // The UI is portrait-only.
        if let conn = previewLayer.connection, conn.isVideoRotationAngleSupported(90), conn.videoRotationAngle != 90 {
            conn.videoRotationAngle = 90
        }
    }
}
