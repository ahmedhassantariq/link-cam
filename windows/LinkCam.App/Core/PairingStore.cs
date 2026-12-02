using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace LinkCam.Core;

/// <summary>This PC's identity: an id, a display name and a 32-byte secret shared with phones via QR code.</summary>
public sealed class PcIdentity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public byte[] Key { get; set; } = [];

    /// <summary>Payload encoded in the pairing QR code (read by ios/LinkCam/Sources/PairingStore.swift).</summary>
    public string QrPayload() => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["app"] = "linkcam",
        ["v"] = LinkCamProtocol.Version,
        ["id"] = Id,
        ["name"] = Name,
        ["key"] = Convert.ToBase64String(Key),
    });
}

/// <summary>Stores the identity in %APPDATA%\LinkCam, encrypted with DPAPI for the current Windows user.</summary>
public static class PairingStore
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinkCam");
    private static string FilePath => Path.Combine(Folder, "identity.bin");

    public static PcIdentity LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = Dpapi.Unprotect(File.ReadAllBytes(FilePath));
                var id = JsonSerializer.Deserialize<PcIdentity>(json);
                if (id is { Key.Length: 32 } && !string.IsNullOrEmpty(id.Id)) return id;
            }
        }
        catch
        {
            // Corrupt or from another user: start over (phones will need to re-pair).
        }
        return Reset();
    }

    /// <summary>New id and key. Every previously paired phone must scan the QR code again.</summary>
    public static PcIdentity Reset()
    {
        var id = new PcIdentity
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = Environment.MachineName,
            Key = RandomNumberGenerator.GetBytes(32),
        };
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(FilePath, Dpapi.Protect(JsonSerializer.SerializeToUtf8Bytes(id)));
        return id;
    }
}

internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] data) => Run(data, protect: true);
    public static byte[] Unprotect(byte[] data) => Run(data, protect: false);

    private static byte[] Run(byte[] data, bool protect)
    {
        var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            var ok = protect
                ? CryptProtectData(ref input, "LinkCam", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }
}
