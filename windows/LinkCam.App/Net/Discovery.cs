using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LinkCam.Core;

namespace LinkCam.Net;

public sealed record DiscoveredPhone(string Name, IPAddress Address, int Port);

/// <summary>
/// Finds iPhones running LinkCam on the local network (Bonjour service "_linkcam._tcp").
/// Uses two methods and merges the results:
///  1. Windows' own DNS-SD API (DnsServiceBrowse), which goes through the system mDNS service and its firewall rule.
///  2. A direct multicast DNS query (fallback for older Windows builds or when the system service is disabled).
/// </summary>
public static class Discovery
{
    public static async Task<List<DiscoveredPhone>> BrowseAsync(TimeSpan timeout, CancellationToken ct)
    {
        var os = Task.Run(() => WindowsDnsSd.BrowseAsync(LinkCamProtocol.BonjourService, timeout, ct), ct);
        var raw = Task.Run(() => RawMdns.BrowseAsync(LinkCamProtocol.BonjourService, timeout, ct), ct);
        var results = new List<DiscoveredPhone>();
        foreach (var task in new[] { os, raw })
        {
            try { results.AddRange(await task.ConfigureAwait(false)); }
            catch { /* one method failing is fine */ }
        }
        return results
            .GroupBy(p => p.Address.ToString())
            .Select(g => g.First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>"Jane’s iPhone._linkcam._tcp.local" -> "Jane’s iPhone"</summary>
    internal static string InstanceLabel(string fullName, string service)
    {
        var suffix = "." + service.TrimEnd('.');
        var name = fullName.TrimEnd('.');
        return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
    }
}

/// <summary>Minimal one-shot mDNS browser ("legacy unicast" query from an ephemeral port, RFC 6762 §6.7).</summary>
public static class RawMdns
{
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    public static async Task<List<DiscoveredPhone>> BrowseAsync(string service, TimeSpan timeout, CancellationToken ct)
    {
        var query = BuildQuery(service);
        var sockets = new List<UdpClient>();
        foreach (var addr in LocalIPv4Addresses())
        {
            try
            {
                var udp = new UdpClient(new IPEndPoint(addr, 0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, addr.GetAddressBytes());
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                await udp.SendAsync(query, MdnsGroup, ct).ConfigureAwait(false);
                sockets.Add(udp);
            }
            catch
            {
                // interface without multicast, etc.
            }
        }

        var records = new ConcurrentBag<(DnsMessage Msg, IPAddress From)>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var receivers = sockets.Select(async udp =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (DnsMessage.TryParse(r.Buffer, out var msg)) records.Add((msg, r.RemoteEndPoint.Address));
                }
            }
            catch
            {
                // timeout / closed
            }
        }).ToArray();
        await Task.WhenAll(receivers).ConfigureAwait(false);
        foreach (var s in sockets) s.Dispose();

        return Interpret(service, records.ToList());
    }

    internal static List<DiscoveredPhone> Interpret(string service, List<(DnsMessage Msg, IPAddress From)> responses)
    {
        var all = responses.SelectMany(r => r.Msg.Records.Select(rec => (rec, r.From))).ToList();
        var results = new List<DiscoveredPhone>();
        foreach (var (ptr, from) in all.Where(x => x.rec.Type == 12 && NameEq(x.rec.Name, service)))
        {
            var instance = ptr.Target ?? "";
            var srv = all.Select(x => x.rec).FirstOrDefault(r => r.Type == 33 && NameEq(r.Name, instance));
            var port = srv?.Port ?? LinkCamProtocol.Port;
            IPAddress? address = null;
            if (srv?.Target != null)
                address = all.Select(x => x.rec).FirstOrDefault(r => r.Type == 1 && NameEq(r.Name, srv.Target))?.Address;
            address ??= from; // the responder is the phone itself
            results.Add(new DiscoveredPhone(Discovery.InstanceLabel(instance, service), address, port));
        }
        return results;
    }

    private static bool NameEq(string a, string b) =>
        string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    internal static byte[] BuildQuery(string name)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[12] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }); // id 0, flags 0, 1 question
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
        ms.Write(new byte[] { 0, 12, 0, 1 }); // PTR, IN
        return ms.ToArray();
    }

    private static IEnumerable<IPAddress> LocalIPv4Addresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || !ni.SupportsMulticast) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork) yield return ua.Address;
            }
        }
    }
}

public sealed class DnsRecord
{
    public string Name = "";
    public ushort Type;
    public string? Target;     // PTR target / SRV target
    public int Port;           // SRV
    public IPAddress? Address; // A
}

public sealed class DnsMessage
{
    public List<DnsRecord> Records { get; } = [];

    public static bool TryParse(byte[] buf, out DnsMessage msg)
    {
        msg = new DnsMessage();
        try
        {
            if (buf.Length < 12) return false;
            var qd = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4));
            var total = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6))
                        + BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(8))
                        + BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(10));
            var pos = 12;
            for (var i = 0; i < qd; i++)
            {
                ReadName(buf, ref pos);
                pos += 4;
            }
            for (var i = 0; i < total; i++)
            {
                var rec = new DnsRecord { Name = ReadName(buf, ref pos) };
                rec.Type = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos));
                var rdLength = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos + 8));
                var rd = pos + 10;
                if (rd + rdLength > buf.Length) return msg.Records.Count > 0;
                switch (rec.Type)
                {
                    case 12: // PTR
                        var p = rd;
                        rec.Target = ReadName(buf, ref p);
                        break;
                    case 33: // SRV
                        rec.Port = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(rd + 4));
                        var t = rd + 6;
                        rec.Target = ReadName(buf, ref t);
                        break;
                    case 1: // A
                        if (rdLength == 4) rec.Address = new IPAddress(buf.AsSpan(rd, 4));
                        break;
                }
                msg.Records.Add(rec);
                pos = rd + rdLength;
            }
            return true;
        }
        catch
        {
            return msg.Records.Count > 0;
        }
    }

    internal static string ReadName(byte[] buf, ref int pos)
    {
        var labels = new List<string>();
        var p = pos;
        var jumped = false;
        var guard = 0;
        while (true)
        {
            if (p >= buf.Length) throw new FormatException("name past end");
            var len = buf[p];
            if (len == 0)
            {
                p++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                var target = ((len & 0x3F) << 8) | buf[p + 1];
                if (!jumped) pos = p + 2;
                jumped = true;
                p = target;
                if (++guard > 64) throw new FormatException("compression loop");
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(buf, p + 1, len));
            p += 1 + len;
        }
        if (!jumped) pos = p;
        return string.Join('.', labels);
    }
}

/// <summary>P/Invoke wrapper for DnsServiceBrowse / DnsServiceResolve (windns.h, Windows 10+).</summary>
internal static class WindowsDnsSd
{
    private const uint DNS_QUERY_REQUEST_VERSION1 = 1;
    private const int ERROR_SUCCESS = 0;
    private const int DNS_REQUEST_PENDING = 9506;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void BrowseCallback(uint status, IntPtr context, IntPtr dnsRecord);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ResolveCallback(uint status, IntPtr context, IntPtr instance);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BrowseRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        [MarshalAs(UnmanagedType.LPWStr)] public string QueryName;
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ResolveRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        [MarshalAs(UnmanagedType.LPWStr)] public string QueryName;
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DnsServiceBrowse(ref BrowseRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceBrowseCancel(IntPtr cancel);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DnsServiceResolve(ref ResolveRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceResolveCancel(IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    [DllImport("dnsapi.dll")]
    private static extern void DnsRecordListFree(IntPtr list, int freeType);

    // DNS_RECORDW (x64): pNext@0, pName@8, wType@16, wDataLength@18, Flags@20, dwTtl@24, dwReserved@28, Data@32
    private const int RecNext = 0, RecName = 8, RecType = 16, RecData = 32;

    public static async Task<List<DiscoveredPhone>> BrowseAsync(string service, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var instances = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        BrowseCallback callback = (status, _, records) =>
        {
            try
            {
                if (status != ERROR_SUCCESS || records == IntPtr.Zero) return;
                for (var r = records; r != IntPtr.Zero; r = Marshal.ReadIntPtr(r, RecNext))
                {
                    if ((ushort)Marshal.ReadInt16(r, RecType) != 12) continue; // PTR
                    var target = Marshal.PtrToStringUni(Marshal.ReadIntPtr(r, RecData));
                    if (!string.IsNullOrEmpty(target)) instances.TryAdd(target, 0);
                }
            }
            finally
            {
                if (records != IntPtr.Zero) DnsRecordListFree(records, 1);
            }
        };

        var cancel = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(cancel, IntPtr.Zero);
        try
        {
            var request = new BrowseRequest
            {
                Version = DNS_QUERY_REQUEST_VERSION1,
                InterfaceIndex = 0,
                QueryName = service,
                Callback = Marshal.GetFunctionPointerForDelegate(callback),
            };
            var rc = DnsServiceBrowse(ref request, cancel);
            if (rc != DNS_REQUEST_PENDING) return [];
            try
            {
                await Task.Delay(timeout, ct).ConfigureAwait(false);
            }
            finally
            {
                DnsServiceBrowseCancel(cancel);
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); // let a final callback finish
            }
        }
        finally
        {
            GC.KeepAlive(callback);
            Marshal.FreeHGlobal(cancel);
        }

        var results = new List<DiscoveredPhone>();
        foreach (var name in instances.Keys)
        {
            var resolved = await ResolveAsync(name, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (resolved != null) results.Add(resolved with { Name = Discovery.InstanceLabel(name, service) });
        }
        return results;
    }

    private static async Task<DiscoveredPhone?> ResolveAsync(string instanceName, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<DiscoveredPhone?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ResolveCallback callback = (status, _, inst) =>
        {
            try
            {
                if (status != ERROR_SUCCESS || inst == IntPtr.Zero)
                {
                    tcs.TrySetResult(null);
                    return;
                }
                // DNS_SERVICE_INSTANCE (x64): pszInstanceName@0 pszHostName@8 ip4Address*@16 ip6Address*@24 wPort@32
                var ip4Ptr = Marshal.ReadIntPtr(inst, 16);
                var port = (ushort)Marshal.ReadInt16(inst, 32);
                IPAddress? address = null;
                if (ip4Ptr != IntPtr.Zero)
                {
                    var raw = new byte[4];
                    Marshal.Copy(ip4Ptr, raw, 0, 4);
                    address = new IPAddress(raw);
                }
                tcs.TrySetResult(address == null ? null : new DiscoveredPhone(instanceName, address, port == 0 ? LinkCamProtocol.Port : port));
            }
            finally
            {
                if (inst != IntPtr.Zero) DnsServiceFreeInstance(inst);
            }
        };

        var cancel = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(cancel, IntPtr.Zero);
        try
        {
            var request = new ResolveRequest
            {
                Version = DNS_QUERY_REQUEST_VERSION1,
                QueryName = instanceName,
                Callback = Marshal.GetFunctionPointerForDelegate(callback),
            };
            if (DnsServiceResolve(ref request, cancel) != DNS_REQUEST_PENDING) return null;
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            if (done != tcs.Task)
            {
                DnsServiceResolveCancel(cancel);
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            GC.KeepAlive(callback);
            Marshal.FreeHGlobal(cancel);
        }
    }
}
