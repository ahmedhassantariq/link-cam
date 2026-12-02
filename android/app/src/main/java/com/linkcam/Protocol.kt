package com.linkcam

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Wire protocol shared with the Windows app and the iPhone app. See docs/PROTOCOL.md. */
object LinkCamProtocol {
    const val VERSION = 1
    const val PORT = 47800
    const val NSD_TYPE = "_linkcam._tcp"
    const val MAX_INCOMING_FRAME = 1 shl 20
}

object Msg {
    const val HELLO = 0x01
    const val SERVER_HELLO = 0x02
    const val AUTH = 0x04
    const val AUTH_OK = 0x05
    const val VIDEO_FORMAT = 0x10
    const val VIDEO = 0x11
    const val AUDIO_FORMAT = 0x20
    const val AUDIO = 0x21
    const val CONTROL = 0x30
    const val STATUS = 0x31
    const val PING = 0x40
    const val PONG = 0x41
}

/**
 * AES-256-GCM session keyed from the pairing secret (same as the Swift and C# implementations).
 * Keys: HKDF-SHA256(ikm = pairingKey, salt = clientNonce || serverNonce, info = "linkcam c2s" / "linkcam s2c").
 * Nonce: 4 zero bytes || big-endian 64-bit counter per direction. Sealed message = ciphertext || 16-byte tag.
 */
class SecureChannel(pairingKey: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray, isServer: Boolean) {
    private val sendKey: SecretKeySpec
    private val recvKey: SecretKeySpec
    private var sendCounter = 0L
    private var recvCounter = 0L

    init {
        val salt = clientNonce + serverNonce
        val c2s = hkdf(pairingKey, salt, "linkcam c2s".toByteArray(Charsets.US_ASCII))
        val s2c = hkdf(pairingKey, salt, "linkcam s2c".toByteArray(Charsets.US_ASCII))
        sendKey = SecretKeySpec(if (isServer) s2c else c2s, "AES")
        recvKey = SecretKeySpec(if (isServer) c2s else s2c, "AES")
    }

    /** Callers must serialize calls (StreamServer does, under its send lock). */
    fun seal(plaintext: ByteArray): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, sendKey, GCMParameterSpec(128, nonce(sendCounter)))
        sendCounter++
        return cipher.doFinal(plaintext) // Java appends the tag: ciphertext || tag
    }

    fun open(message: ByteArray): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, recvKey, GCMParameterSpec(128, nonce(recvCounter)))
        val plain = cipher.doFinal(message)
        recvCounter++
        return plain
    }

    companion object {
        fun nonce(counter: Long): ByteArray = ByteBuffer.allocate(12).putInt(0).putLong(counter).array()

        /** RFC 5869 HKDF-SHA256. */
        fun hkdf(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int = 32): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(salt, "HmacSHA256"))
            val prk = mac.doFinal(ikm)
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            val out = ByteArrayOutputStream()
            var block = ByteArray(0)
            var counter = 1
            while (out.size() < length) {
                mac.update(block)
                mac.update(info)
                mac.update(counter.toByte())
                block = mac.doFinal()
                out.write(block)
                counter++
            }
            return out.toByteArray().copyOf(length)
        }
    }
}
