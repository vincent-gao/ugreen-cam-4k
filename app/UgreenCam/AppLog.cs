namespace UgreenCam;

/// <summary>Small diagnostic log: %APPDATA%\UgreenCam\app.log (rotated to app.log.1 at 1 MB).</summary>
public static class AppLog
{
    static readonly object gate = new();
    static string FilePath => Path.Combine(AppSettings.Folder, "app.log");

    public static void Write(string message)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(AppSettings.Folder);
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > 1024 * 1024) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break the app */ }
    }
}
