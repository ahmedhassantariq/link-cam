using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LinkCam.Core;

/// <summary>Wire protocol shared with the iPhone app. See docs/PROTOCOL.md.</summary>
public enum MsgType : byte
{
    Hello = 0x01,
    ServerHello = 0x02,
    Auth = 0x04,
    AuthOk = 0x05,
    VideoFormat = 0x10,
    Video = 0x11,
    AudioFormat = 0x20,
    Audio = 0x21,
    Control = 0x30,
    Status = 0x31,
    Ping = 0x40,
    Pong = 0x41,
}

public static class LinkCamProtocol
{
    public const int Version = 1;
    public const int Port = 47800;
    public const string BonjourService = "_linkcam._tcp.local";
    public const int MaxFrameBytes = 16 * 1024 * 1024;
}

public sealed class ProtocolException(string message) : Exception(message);

public sealed class NotPairedException(string deviceName)
    : Exception($"“{deviceName}” doesn't know this PC yet. Click “Pair a phone” and scan the QR code with the LinkCam app.")
{
    public string DeviceName { get; } = deviceName;
}

/// <summary>
/// AES-256-GCM session keyed from the pairing secret. Must match ios/LinkCam/Sources/SecureChannel.swift.
/// Keys: HKDF-SHA256(ikm: pairingKey, salt: clientNonce || serverNonce, info: "linkcam c2s" / "linkcam s2c").
/// Nonce: 4 zero bytes || big-endian 64-bit counter per direction. Sealed message = ciphertext || 16-byte tag.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    private readonly AesGcm _send;
    private readonly AesGcm _recv;
    private ulong _sendCounter;
    private ulong _recvCounter;

    public SecureChannel(byte[] pairingKey, byte[] clientNonce, byte[] serverNonce, bool isServer)
    {
        var salt = new byte[clientNonce.Length + serverNonce.Length];
        clientNonce.CopyTo(salt, 0);
        serverNonce.CopyTo(salt, clientNonce.Length);
        var c2s = HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingKey, 32, salt, Encoding.ASCII.GetBytes("linkcam c2s"));
        var s2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingKey, 32, salt, Encoding.ASCII.GetBytes("linkcam s2c"));
        _send = new AesGcm(isServer ? s2c : c2s, 16);
        _recv = new AesGcm(isServer ? c2s : s2c, 16);
    }

    private static byte[] Nonce(ulong counter)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), counter);
        return n;
    }

    /// <summary>Not thread-safe: callers serialize sends (FramedStream does).</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[plaintext.Length + 16];
        _send.Encrypt(Nonce(_sendCounter), plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, 16));
        _sendCounter++;
        return output;
    }

    public byte[] Open(ReadOnlySpan<byte> message)
    {
        if (message.Length < 16) throw new ProtocolException("Encrypted message too short");
        var plain = new byte[message.Length - 16];
        _recv.Decrypt(Nonce(_recvCounter), message[..^16], message[^16..], plain);
        _recvCounter++;
        return plain;
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
    }
}
