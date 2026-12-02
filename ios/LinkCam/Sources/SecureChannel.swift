import Foundation
import CryptoKit

enum SecureChannelError: Error { case tooShort }

/// AES-256-GCM session keyed from the pairing secret.
/// Keys: HKDF-SHA256(ikm: pairingKey, salt: clientNonce || serverNonce, info: "linkcam c2s" / "linkcam s2c").
/// Nonce: 4 zero bytes || big-endian 64-bit counter, one counter per direction.
/// Wire format of a sealed message: ciphertext || 16-byte tag.
final class SecureChannel {
    private let sendKey: SymmetricKey
    private let recvKey: SymmetricKey
    private var sendCounter: UInt64 = 0
    private var recvCounter: UInt64 = 0

    init(pairingKey: Data, clientNonce: Data, serverNonce: Data, isServer: Bool) {
        let ikm = SymmetricKey(data: pairingKey)
        let salt = clientNonce + serverNonce
        let c2s = HKDF<SHA256>.deriveKey(inputKeyMaterial: ikm, salt: salt,
                                         info: Data("linkcam c2s".utf8), outputByteCount: 32)
        let s2c = HKDF<SHA256>.deriveKey(inputKeyMaterial: ikm, salt: salt,
                                         info: Data("linkcam s2c".utf8), outputByteCount: 32)
        sendKey = isServer ? s2c : c2s
        recvKey = isServer ? c2s : s2c
    }

    private static func nonce(_ counter: UInt64) throws -> AES.GCM.Nonce {
        var d = Data(count: 4)
        d.appendBE(counter)
        return try AES.GCM.Nonce(data: d)
    }

    func seal(_ plaintext: Data) throws -> Data {
        let box = try AES.GCM.seal(plaintext, using: sendKey, nonce: Self.nonce(sendCounter))
        sendCounter += 1
        return box.ciphertext + box.tag
    }

    func open(_ message: Data) throws -> Data {
        guard message.count >= 16 else { throw SecureChannelError.tooShort }
        let ct = message.prefix(message.count - 16)
        let tag = message.suffix(16)
        let box = try AES.GCM.SealedBox(nonce: Self.nonce(recvCounter), ciphertext: ct, tag: tag)
        let plain = try AES.GCM.open(box, using: recvKey)
        recvCounter += 1
        return plain
    }
}
