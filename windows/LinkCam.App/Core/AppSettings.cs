using System.Text.Json;

namespace LinkCam.Core;

/// <summary>Small user preferences file in %APPDATA%\LinkCam\settings.json.</summary>
public sealed class AppSettings
{
    public string? LastTargetKind { get; set; }   // "wifi" | "usb" (iPhone) | "adb" (Android)
    public string? LastAddress { get; set; }      // IP for Wi-Fi
    public string? LastUsbSerial { get; set; }    // iPhone serial or adb serial
    public string? LastName { get; set; }
    public string? AudioDevice { get; set; }      // waveOut device name, null = auto
    public int AvOffsetMs { get; set; }           // + delays audio, - delays video
    public bool VirtualCameraEnabled { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public int Smoothness { get; set; } = 1;      // 0 lowest latency, 1 balanced, 2 smoothest

    private static string FilePath => Path.Combine(PairingStore.Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // ignore and use defaults
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(PairingStore.Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // non-fatal
        }
    }
}
