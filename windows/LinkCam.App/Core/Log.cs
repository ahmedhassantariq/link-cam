namespace LinkCam.Core;

/// <summary>
/// Small diagnostic log: %APPDATA%\LinkCam\linkcam.log (rotated at 4 MB, previous kept as linkcam.old.log).
/// Send this file when reporting a problem.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(PairingStore.Folder, "linkcam.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(PairingStore.Folder);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 4 * 1024 * 1024)
                {
                    var old = Path.Combine(PairingStore.Folder, "linkcam.old.log");
                    File.Copy(FilePath, old, overwrite: true);
                    File.Delete(FilePath);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // logging must never break the app
        }
    }
}
