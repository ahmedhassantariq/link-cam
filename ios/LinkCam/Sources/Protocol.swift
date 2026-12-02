import Foundation
import Security

/// Wire protocol shared with the Windows receiver. See docs/PROTOCOL.md.
enum LinkCamProtocol {
    static let version = 1
    static let port: UInt16 = 47800
    static let bonjourType = "_linkcam._tcp"
    static let maxControlFrame = 1 << 20  // 1 MB, frames from the PC are small
}

enum MsgType: UInt8 {
    case hello = 0x01        // PC -> phone, plaintext JSON
    case serverHello = 0x02  // phone -> PC, plaintext JSON
    case auth = 0x04         // PC -> phone, encrypted JSON
    case authOk = 0x05       // phone -> PC, encrypted JSON (capabilities)
    case videoFormat = 0x10  // phone -> PC, JSON
    case video = 0x11        // phone -> PC, u64 ts_us | u8 flags | Annex-B H.264
    case audioFormat = 0x20  // phone -> PC, JSON
    case audio = 0x21        // phone -> PC, u64 ts_us | PCM s16le
    case control = 0x30      // PC -> phone, JSON {"cmd": ...}
    case status = 0x31       // phone -> PC, JSON
    case ping = 0x40         // PC -> phone, u64 opaque
    case pong = 0x41         // phone -> PC, echoes ping body
}

extension Data {
    mutating func appendBE<T: FixedWidthInteger>(_ value: T) {
        var be = value.bigEndian
        Swift.withUnsafeBytes(of: &be) { append(contentsOf: $0) }
    }

    func readBE<T: FixedWidthInteger>(_ type: T.Type, at offset: Int) -> T? {
        let size = MemoryLayout<T>.size
        guard offset >= 0, offset + size <= count else { return nil }
        var v: T = 0
        for i in 0..<size {
            v = (v << 8) | T(truncatingIfNeeded: self[startIndex + offset + i])
        }
        return v
    }

    static func json(_ object: Any) -> Data {
        (try? JSONSerialization.data(withJSONObject: object, options: [])) ?? Data("{}".utf8)
    }

    static func random(count: Int) -> Data {
        var d = Data(count: count)
        d.withUnsafeMutableBytes { buf in
            _ = SecRandomCopyBytes(kSecRandomDefault, count, buf.baseAddress!)
        }
        return d
    }
}

func parseJSONObject(_ data: Data) -> [String: Any]? {
    (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
}
