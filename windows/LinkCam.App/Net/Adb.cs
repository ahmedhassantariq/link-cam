using System.Diagnostics;

namespace LinkCam.Net;

public sealed record AdbDevice(string Serial, string Model);

/// <summary>
/// USB mode for Android phones: uses Google's adb tool to forward a local port to the LinkCam app on the phone.
/// Needs "USB debugging" enabled on the phone and adb.exe (Android SDK platform-tools) on the PC.
/// </summary>
public static class Adb
{
    public const int LocalPort = 47810;

    /// <summary>adb.exe next to LinkCam.exe, in a platform-tools folder, in the Android SDK, or on PATH.</summary>
    public static string? FindAdb()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"),
        };
        var sdk = Environment.GetEnvironmentVariable("ANDROID_HOME") ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
        if (!string.IsNullOrEmpty(sdk)) candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!string.IsNullOrWhiteSpace(dir)) candidates.Add(Path.Combine(dir.Trim(), "adb.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<List<AdbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        var result = new List<AdbDevice>();
        var output = await RunAsync("devices -l", ct).ConfigureAwait(false);
        if (output == null) return result;
        foreach (var line in output.Split('\n'))
        {
            // "R58M123ABC    device usb:1-1 product:x model:SM_G991B device:y transport_id:3"
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[1] != "device") continue;
            var model = parts.FirstOrDefault(p => p.StartsWith("model:", StringComparison.Ordinal))?[6..].Replace('_', ' ') ?? "Android";
            result.Add(new AdbDevice(parts[0], model));
        }
        return result;
    }

    /// <summary>Forwards 127.0.0.1:<see cref="LocalPort"/> to the LinkCam port on the phone.</summary>
    public static async Task ForwardAsync(string serial, int phonePort, CancellationToken ct)
    {
        var output = await RunAsync($"-s {serial} forward tcp:{LocalPort} tcp:{phonePort}", ct).ConfigureAwait(false);
        if (output == null) throw new IOException("adb.exe not found. Install Android SDK Platform-Tools or put adb.exe next to LinkCam.exe.");
        if (output.Contains("error", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"adb forward failed: {output.Trim()}");
    }

    private static async Task<string?> RunAsync(string arguments, CancellationToken ct)
    {
        var adb = FindAdb();
        if (adb == null) return null;
        var psi = new ProcessStartInfo(adb, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process == null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch { /* ignore */ }
            throw new IOException("adb didn't respond.");
        }
        return await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
    }
}
