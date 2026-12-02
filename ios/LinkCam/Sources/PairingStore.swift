import Foundation
import Security

struct PairedPC: Codable, Identifiable, Hashable {
    let id: String
    var name: String
    let key: Data
    let added: Date
}

/// Trusted computers, persisted in the Keychain (this device only).
/// A PC becomes trusted when the user scans the QR code it shows.
final class PairingStore: ObservableObject {
    @Published private(set) var pcs: [PairedPC] = []
    private let lock = NSLock()
    private var cache: [String: PairedPC] = [:]

    private let service = "LinkCam"
    private let account = "pairings.v1"

    init() {
        load()
    }

    /// Thread-safe lookup used by the network queue during the handshake.
    func pc(withID id: String) -> PairedPC? {
        lock.lock(); defer { lock.unlock() }
        return cache[id]
    }

    /// Parses the QR payload shown by the Windows app.
    /// {"app":"linkcam","v":1,"id":"...","name":"...","key":"<base64 32 bytes>"}
    @discardableResult
    func addFromQR(_ text: String) -> Result<PairedPC, PairingError> {
        guard let data = text.data(using: .utf8),
              let obj = parseJSONObject(data),
              (obj["app"] as? String) == "linkcam" else { return .failure(.notLinkCam) }
        guard let id = obj["id"] as? String, !id.isEmpty,
              let keyB64 = obj["key"] as? String,
              let key = Data(base64Encoded: keyB64), key.count == 32 else { return .failure(.malformed) }
        let name = (obj["name"] as? String) ?? "PC"
        let pc = PairedPC(id: id, name: name, key: key, added: Date())
        var list = pcs.filter { $0.id != id }
        list.append(pc)
        save(list)
        return .success(pc)
    }

    func remove(_ pc: PairedPC) {
        save(pcs.filter { $0.id != pc.id })
    }

    private func save(_ list: [PairedPC]) {
        let data = (try? JSONEncoder().encode(list)) ?? Data()
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        SecItemDelete(query as CFDictionary)
        var add = query
        add[kSecValueData as String] = data
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(add as CFDictionary, nil)
        apply(list)
    }

    private func load() {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var out: CFTypeRef?
        if SecItemCopyMatching(query as CFDictionary, &out) == errSecSuccess,
           let data = out as? Data,
           let list = try? JSONDecoder().decode([PairedPC].self, from: data) {
            apply(list)
        }
    }

    private func apply(_ list: [PairedPC]) {
        lock.lock()
        cache = Dictionary(uniqueKeysWithValues: list.map { ($0.id, $0) })
        lock.unlock()
        let sorted = list.sorted { $0.added < $1.added }
        if Thread.isMainThread { pcs = sorted } else { DispatchQueue.main.async { self.pcs = sorted } }
    }
}

enum PairingError: Error, LocalizedError {
    case notLinkCam, malformed
    var errorDescription: String? {
        switch self {
        case .notLinkCam: return "That QR code isn't from the LinkCam Windows app."
        case .malformed: return "The QR code is damaged or from an incompatible version."
        }
    }
}
