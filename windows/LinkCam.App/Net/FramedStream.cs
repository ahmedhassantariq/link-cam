using System.Buffers.Binary;
using LinkCam.Core;

namespace LinkCam.Net;

/// <summary>Length-prefixed messages ([u32 BE length][payload]) with optional encryption.</summary>
public sealed class FramedStream(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _header = new byte[4];

    public SecureChannel? Channel { get; set; }

    public async Task<(MsgType Type, byte[] Body)> ReadMessageAsync(CancellationToken ct)
    {
        await stream.ReadExactlyAsync(_header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32BigEndian(_header);
        if (length == 0 || length > LinkCamProtocol.MaxFrameBytes)
            throw new ProtocolException($"Bad frame length {length}");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        if (Channel != null) payload = Channel.Open(payload);
        if (payload.Length < 1) throw new ProtocolException("Empty message");
        return ((MsgType)payload[0], payload.AsSpan(1).ToArray());
    }

    public async Task WriteMessageAsync(MsgType type, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plain = new byte[body.Length + 1];
            plain[0] = (byte)type;
            body.Span.CopyTo(plain.AsSpan(1));
            var payload = Channel != null ? Channel.Seal(plain) : plain;
            var frame = new byte[payload.Length + 4];
            BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)payload.Length);
            payload.CopyTo(frame, 4);
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        Channel?.Dispose();
        stream.Dispose();
        _writeLock.Dispose();
    }
}
