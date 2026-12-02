using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using LinkCam.Core;

namespace LinkCam.Net;

public abstract record ConnectTarget(string Name)
{
    public sealed record Wifi(string DisplayName, IPAddress Address, int Port) : ConnectTarget(DisplayName);
    public sealed record Usb(string DisplayName, int DeviceId, string Serial) : ConnectTarget(DisplayName);
    /// <summary>Android phone over USB via `adb forward`.</summary>
    public sealed record Adb(string DisplayName, string Serial) : ConnectTarget(DisplayName);

    public string Describe() => this switch
    {
        Wifi w => $"{w.Name} (Wi-Fi {w.Address})",
        Usb u => $"{u.Name} (USB)",
        Adb a => $"{a.Name} (USB/adb)",
        _ => Name,
    };
}

/// <summary>One authenticated, encrypted connection to the iPhone app.</summary>
public sealed class PhoneClient : IAsyncDisposable
{
    public event Action<JsonElement>? VideoFormatReceived;
    public event Action<JsonElement>? AudioFormatReceived;
    public event Action<JsonElement>? StatusReceived;
    /// <summary>(timestamp µs on the phone clock, isKeyframe, Annex-B data). Raised on the network thread.</summary>
    public event Action<ulong, bool, byte[]>? VideoReceived;
    /// <summary>(timestamp µs on the phone clock, PCM s16le 48 kHz mono). Raised on the network thread.</summary>
    public event Action<ulong, byte[]>? AudioReceived;
    public event Action<double>? RoundTripMeasured;
    /// <summary>Raised once when the connection ends (reason text).</summary>
    public event Action<string>? Disconnected;

    public ConnectTarget Target { get; }
    public JsonElement Capabilities { get; }
    public string DeviceName { get; }

    private readonly TcpClient _tcp;
    private readonly FramedStream _stream;
    private readonly CancellationTokenSource _cts = new();
    private long _lastReceiveTicks = Stopwatch.GetTimestamp();
    private long _bytesReceived;

    /// <summary>Total payload bytes received (for the receive-rate feedback sent to the phone).</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    private int _disconnected;
    private Task? _receiveTask;
    private Task? _pingTask;

    private PhoneClient(ConnectTarget target, TcpClient tcp, FramedStream stream, JsonElement caps, string deviceName)
    {
        Target = target;
        _tcp = tcp;
        _stream = stream;
        Capabilities = caps;
        DeviceName = deviceName;
    }

    public static async Task<PhoneClient> ConnectAsync(ConnectTarget target, PcIdentity identity, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;

        TcpClient tcp;
        switch (target)
        {
            case ConnectTarget.Wifi w:
                tcp = new TcpClient(w.Address.AddressFamily) { NoDelay = true, ReceiveBufferSize = 1 << 20 };
                try
                {
                    await tcp.ConnectAsync(w.Address, w.Port, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException)
                {
                    tcp.Dispose();
                    throw new IOException($"Couldn't reach {w.Address}:{w.Port}. Is LinkCam open on the iPhone and on the same Wi-Fi?", e);
                }
                break;
            case ConnectTarget.Usb u:
                tcp = await UsbMux.ConnectAsync(u.DeviceId, LinkCamProtocol.Port, token).ConfigureAwait(false);
                tcp.ReceiveBufferSize = 1 << 20;
                break;
            case ConnectTarget.Adb a:
                await Net.Adb.ForwardAsync(a.Serial, LinkCamProtocol.Port, token).ConfigureAwait(false);
                tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, ReceiveBufferSize = 1 << 20 };
                try
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, Net.Adb.LocalPort, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException)
                {
                    tcp.Dispose();
                    throw new IOException("Couldn't reach the phone over USB. Is the LinkCam app running on it?", e);
                }
                break;
            default:
                throw new ArgumentException("Unknown target");
        }

        var stream = new FramedStream(tcp.GetStream());
        try
        {
            var clientNonce = RandomNumberGenerator.GetBytes(16);
            await stream.WriteMessageAsync(MsgType.Hello, JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["v"] = LinkCamProtocol.Version,
                ["pcId"] = identity.Id,
                ["pcName"] = identity.Name,
                ["nonce"] = Convert.ToBase64String(clientNonce),
            }), token).ConfigureAwait(false);

            var (type, body) = await stream.ReadMessageAsync(token).ConfigureAwait(false);
            if (type != MsgType.ServerHello) throw new ProtocolException("Unexpected reply from phone");
            using var hello = JsonDocument.Parse(body);
            var root = hello.RootElement;
            var deviceName = root.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "iPhone" : "iPhone";
            if (!root.TryGetProperty("paired", out var paired) || !paired.GetBoolean())
                throw new NotPairedException(deviceName);

            var serverNonce = Convert.FromBase64String(root.GetProperty("nonce").GetString() ?? "");
            stream.Channel = new SecureChannel(identity.Key, clientNonce, serverNonce, isServer: false);
            await stream.WriteMessageAsync(MsgType.Auth, JsonSerializer.SerializeToUtf8Bytes(new { hello = "linkcam" }), token)
                .ConfigureAwait(false);

            (type, body) = await stream.ReadMessageAsync(token).ConfigureAwait(false);
            if (type != MsgType.AuthOk) throw new ProtocolException("Phone did not accept authentication");
            var caps = JsonDocument.Parse(body).RootElement.Clone();
            return new PhoneClient(target, tcp, stream, caps, deviceName);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stream.Dispose();
            tcp.Dispose();
            throw new TimeoutException("The phone didn't answer. Make sure the LinkCam app is open on the iPhone.");
        }
        catch (Exception e) when (e is IOException)
        {
            stream.Dispose();
            tcp.Dispose();
            // The phone closes the socket if our key doesn't match what it stored for this PC.
            throw new IOException("The phone closed the connection during login. If you reset pairing on this PC, scan the new QR code on the phone.", e);
        }
        catch
        {
            stream.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    public void Start()
    {
        _receiveTask = Task.Run(ReceiveLoopAsync);
        _pingTask = Task.Run(PingLoopAsync);
    }

    public Task SendControlAsync(object command)
    {
        if (_disconnected != 0) return Task.CompletedTask;
        return SafeSend(MsgType.Control, JsonSerializer.SerializeToUtf8Bytes(command));
    }

    private async Task SafeSend(MsgType type, byte[] body)
    {
        try
        {
            await _stream.WriteMessageAsync(type, body, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (type, body) = await _stream.ReadMessageAsync(_cts.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastReceiveTicks, Stopwatch.GetTimestamp());
                Interlocked.Add(ref _bytesReceived, body.Length + 21);
                switch (type)
                {
                    case MsgType.Video when body.Length > 9:
                    {
                        var ts = BinaryPrimitives.ReadUInt64BigEndian(body);
                        var key = (body[8] & 1) != 0;
                        VideoReceived?.Invoke(ts, key, body.AsSpan(9).ToArray());
                        break;
                    }
                    case MsgType.Audio when body.Length > 8:
                    {
                        var ts = BinaryPrimitives.ReadUInt64BigEndian(body);
                        AudioReceived?.Invoke(ts, body.AsSpan(8).ToArray());
                        break;
                    }
                    case MsgType.VideoFormat:
                        VideoFormatReceived?.Invoke(ParseJson(body));
                        break;
                    case MsgType.AudioFormat:
                        AudioFormatReceived?.Invoke(ParseJson(body));
                        break;
                    case MsgType.Status:
                        StatusReceived?.Invoke(ParseJson(body));
                        break;
                    case MsgType.Pong when body.Length >= 8:
                    {
                        var sent = BinaryPrimitives.ReadInt64BigEndian(body);
                        RoundTripMeasured?.Invoke(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                        break;
                    }
                }
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
                var body = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(body, Stopwatch.GetTimestamp());
                await SafeSend(MsgType.Ping, body).ConfigureAwait(false);

                var silent = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastReceiveTicks));
                if (silent > TimeSpan.FromSeconds(6))
                {
                    Fail(new TimeoutException("The phone stopped responding (app closed, screen locked, or Wi-Fi dropped)."));
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static JsonElement ParseJson(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private void Fail(Exception e)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0) return;
        _cts.Cancel();
        var reason = e switch
        {
            OperationCanceledException => "Disconnected",
            EndOfStreamException or IOException => "The phone closed the connection.",
            CryptographicException => "Encryption error — please re-pair the phone.",
            _ => e.Message,
        };
        try { _tcp.Close(); } catch { /* ignore */ }
        Log.Write($"Disconnected from {Target.Describe()}: {reason} ({e.GetType().Name}: {e.Message})");
        Disconnected?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Fail(new OperationCanceledException());
        try
        {
            if (_receiveTask != null) await _receiveTask.ConfigureAwait(false);
            if (_pingTask != null) await _pingTask.ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }
        _stream.Dispose();
        _tcp.Dispose();
    }
}
