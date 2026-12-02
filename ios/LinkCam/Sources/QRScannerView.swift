import SwiftUI
import AVFoundation
import UIKit

/// Scans the pairing QR code shown by the Windows app.
struct QRScannerView: UIViewControllerRepresentable {
    /// Return true to finish, false to keep scanning (e.g. wrong QR code).
    var onCode: (String) -> Bool

    func makeUIViewController(context: Context) -> ScannerViewController {
        let vc = ScannerViewController()
        vc.onCode = onCode
        return vc
    }

    func updateUIViewController(_ vc: ScannerViewController, context: Context) {}
}

final class ScannerViewController: UIViewController, AVCaptureMetadataOutputObjectsDelegate {
    var onCode: ((String) -> Bool)?
    private let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "linkcam.scanner")
    private var previewLayer: AVCaptureVideoPreviewLayer?
    private var busy = false

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .black
        guard let device = AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .back)
                ?? AVCaptureDevice.default(for: .video),
              let input = try? AVCaptureDeviceInput(device: device),
              session.canAddInput(input) else { return }
        session.addInput(input)
        let output = AVCaptureMetadataOutput()
        guard session.canAddOutput(output) else { return }
        session.addOutput(output)
        output.setMetadataObjectsDelegate(self, queue: .main)
        output.metadataObjectTypes = [.qr]

        let layer = AVCaptureVideoPreviewLayer(session: session)
        layer.videoGravity = .resizeAspectFill
        view.layer.addSublayer(layer)
        previewLayer = layer
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        previewLayer?.frame = view.bounds
        if let conn = previewLayer?.connection, conn.isVideoRotationAngleSupported(90) {
            conn.videoRotationAngle = 90
        }
    }

    override func viewWillAppear(_ animated: Bool) {
        super.viewWillAppear(animated)
        queue.async { self.session.startRunning() }
    }

    override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        queue.async { self.session.stopRunning() }
    }

    func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput metadataObjects: [AVMetadataObject],
                        from connection: AVCaptureConnection) {
        guard !busy,
              let code = metadataObjects.first as? AVMetadataMachineReadableCodeObject,
              let text = code.stringValue else { return }
        busy = true
        let accepted = onCode?(text) ?? true
        UINotificationFeedbackGenerator().notificationOccurred(accepted ? .success : .error)
        if !accepted {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { self.busy = false }
        }
    }
}

struct ScannerSheet: View {
    @EnvironmentObject var pairing: PairingStore
    @Environment(\.dismiss) private var dismiss
    @State private var error: String?
    private let onPaired: (PairedPC) -> Void

    init(onPaired: @escaping (PairedPC) -> Void) {
        self.onPaired = onPaired
    }

    var body: some View {
        NavigationStack {
            ZStack(alignment: .bottom) {
                QRScannerView { text in
                    switch pairing.addFromQR(text) {
                    case .success(let pc):
                        onPaired(pc)
                        dismiss()
                        return true
                    case .failure(let err):
                        error = err.localizedDescription
                        return false
                    }
                }
                .ignoresSafeArea()

                VStack(spacing: 8) {
                    Text("On your PC, open LinkCam and click **Pair a phone**, then point this camera at the QR code.")
                        .multilineTextAlignment(.center)
                    if let error {
                        Text(error).foregroundStyle(.yellow).font(.footnote)
                    }
                }
                .padding()
                .frame(maxWidth: .infinity)
                .background(.ultraThinMaterial)
            }
            .navigationTitle("Pair with a PC")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } }
            }
        }
    }
}
