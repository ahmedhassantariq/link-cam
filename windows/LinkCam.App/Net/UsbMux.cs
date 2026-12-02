using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LinkCam.Net;

public sealed record UsbDevice(int DeviceId, string Serial, string ConnectionType);

/// <summary>
/// Talks to Apple's usbmux service ("Apple Mobile Device Service", installed with the Apple Devices app or iTunes)
/// on 127.0.0.1:27015 to list iPhones connected by cable and open a TCP tunnel to a port on the phone.
/// </summary>
public static class UsbMux
{
    private const int MuxPort = 27015;
    private const int PlistMessage = 8;
    private static int _tag;

    public static async Task<bool> IsServiceRunningAsync()
    {
        try
        {
            using var tcp = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<List<UsbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        using var tcp = await OpenAsync(ct).ConfigureAwait(false);
        var stream = tcp.GetStream();
        await SendAsync(stream, new Dictionary<string, object>
        {
            ["MessageType"] = "ListDevices",
            ["ClientVersionString"] = "linkcam",
            ["ProgName"] = "LinkCam",
            ["kLibUSBMuxVersion"] = 3L,
        }, ct).ConfigureAwait(false);
        var reply = await ReceiveAsync(stream, ct).ConfigureAwait(false);

        var result = new List<UsbDevice>();
        if (reply.TryGetValue("DeviceList", out var listObj) && listObj is List<object> list)
        {
            foreach (var item in list.OfType<Dictionary<string, object>>())
            {
                if (item.TryGetValue("Properties", out var propsObj) && propsObj is Dictionary<string, object> props)
                {
                    var id = Convert.ToInt32(props.GetValueOrDefault("DeviceID") ?? item.GetValueOrDefault("DeviceID") ?? 0L);
                    var serial = props.GetValueOrDefault("SerialNumber") as string ?? "";
                    var type = props.GetValueOrDefault("ConnectionType") as string ?? "";
                    // Network-attached entries are Wi-Fi sync, not a cable. We use Bonjour for Wi-Fi.
                    if (type.Equals("USB", StringComparison.OrdinalIgnoreCase))
                        result.Add(new UsbDevice(id, serial, type));
                }
            }
        }
        return result;
    }

    /// <summary>Opens a tunnel to <paramref name="port"/> on the phone. The returned TcpClient's stream is the raw tunnel.</summary>
    public static async Task<TcpClient> ConnectAsync(int deviceId, int port, CancellationToken ct)
    {
        var tcp = await OpenAsync(ct).ConfigureAwait(false);
        try
        {
            var stream = tcp.GetStream();
            await SendAsync(stream, new Dictionary<string, object>
            {
                ["MessageType"] = "Connect",
                ["ClientVersionString"] = "linkcam",
                ["ProgName"] = "LinkCam",
                ["DeviceID"] = (long)deviceId,
                ["PortNumber"] = (long)(((port & 0xFF) << 8) | ((port >> 8) & 0xFF)), // network byte order
            }, ct).ConfigureAwait(false);
            var reply = await ReceiveAsync(stream, ct).ConfigureAwait(false);
            var number = Convert.ToInt32(reply.GetValueOrDefault("Number") ?? -1L);
            if (number != 0)
            {
                throw new IOException(number switch
                {
                    2 => "The iPhone was unplugged.",
                    3 => "The iPhone refused the connection. Open the LinkCam app on the phone (and tap Trust if asked).",
                    _ => $"USB connection failed (usbmux error {number}).",
                });
            }
            tcp.NoDelay = true;
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> OpenAsync(CancellationToken ct)
    {
        var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, MuxPort, timeout.Token).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw new IOException("Apple Mobile Device Service isn't running. Install the “Apple Devices” app (or iTunes) for USB mode.");
        }
    }

    private static async Task SendAsync(Stream stream, Dictionary<string, object> message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(Plist.Serialize(message));
        var packet = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0), (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1);           // version
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), PlistMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), (uint)Interlocked.Increment(ref _tag));
        body.CopyTo(packet, 16);
        await stream.WriteAsync(packet, ct).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, object>> ReceiveAsync(Stream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var header = new byte[16];
        await stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < 16 || length > 4 * 1024 * 1024) throw new IOException("Bad usbmux reply");
        var body = new byte[length - 16];
        await stream.ReadExactlyAsync(body, timeout.Token).ConfigureAwait(false);
        return Plist.Parse(Encoding.UTF8.GetString(body)) as Dictionary<string, object>
               ?? throw new IOException("Unexpected usbmux reply");
    }
}

/// <summary>Minimal XML property-list reader/writer (only what usbmux uses).</summary>
public static class Plist
{
    public static string Serialize(Dictionary<string, object> dict)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        WriteValue(sb, dict);
        sb.Append("</plist>\n");
        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, object value)
    {
        switch (value)
        {
            case Dictionary<string, object> d:
                sb.Append("<dict>");
                foreach (var (k, v) in d)
                {
                    sb.Append("<key>").Append(System.Security.SecurityElement.Escape(k)).Append("</key>");
                    WriteValue(sb, v);
                }
                sb.Append("</dict>");
                break;
            case string s:
                sb.Append("<string>").Append(System.Security.SecurityElement.Escape(s)).Append("</string>");
                break;
            case int or long:
                sb.Append("<integer>").Append(Convert.ToInt64(value)).Append("</integer>");
                break;
            case bool b:
                sb.Append(b ? "<true/>" : "<false/>");
                break;
            default:
                throw new ArgumentException($"Unsupported plist type {value.GetType()}");
        }
    }

    public static object? Parse(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root?.Elements().FirstOrDefault();
        return root == null ? null : ParseValue(root);
    }

    private static object? ParseValue(XElement e) => e.Name.LocalName switch
    {
        "dict" => ParseDict(e),
        "array" => e.Elements().Select(ParseValue).Where(v => v != null).Cast<object>().ToList(),
        "string" => e.Value,
        "integer" => long.TryParse(e.Value, out var l) ? l : 0L,
        "real" => double.TryParse(e.Value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.0,
        "true" => true,
        "false" => false,
        "data" => Convert.FromBase64String(string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c)))),
        _ => e.Value,
    };

    private static Dictionary<string, object> ParseDict(XElement e)
    {
        var result = new Dictionary<string, object>();
        var children = e.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i += 2)
        {
            if (children[i].Name.LocalName != "key") { i--; continue; }
            var value = ParseValue(children[i + 1]);
            if (value != null) result[children[i].Value] = value;
        }
        return result;
    }
}
