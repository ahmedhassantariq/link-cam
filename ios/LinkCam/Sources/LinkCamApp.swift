import SwiftUI
import UIKit

@main
struct LinkCamApp: App {
    @StateObject private var pairing: PairingStore
    @StateObject private var camera: CameraController

    init() {
        let store = PairingStore()
        _pairing = StateObject(wrappedValue: store)
        _camera = StateObject(wrappedValue: CameraController(pairing: store))
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(camera)
                .environmentObject(pairing)
                .onAppear {
                    // A webcam must never auto-lock mid-call.
                    UIApplication.shared.isIdleTimerDisabled = true
                    camera.start()
                }
        }
    }
}
