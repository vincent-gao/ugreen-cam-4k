using System.Text.Encodings.Web;
using System.Text.Json;
using UgreenCam.Camera;

namespace UgreenCam;

public sealed class FocusDistance
{
    public string Name { get; set; } = "";
    public int Value { get; set; }
}

/// <summary>Persisted in %APPDATA%\UgreenCam\settings.json.</summary>
public sealed class AppSettings
{
    public string DeviceName { get; set; } = "UGREEN Camera 4K";

    /// <summary>The state we want the camera in (control key → value). Re-applied on replug and by the guard.</summary>
    public Dictionary<string, ControlValue> Desired { get; set; } = new();

    /// <summary>Re-apply Desired whenever another app changes it.</summary>
    public bool KeepApplied { get; set; } = true;

    /// <summary>When an app starts streaming from the camera, run "focus once and lock" automatically.</summary>
    public bool AutoFocusOnStart { get; set; } = true;

    public string? ActivePreset { get; set; }
    public bool PresetModified { get; set; }
    public Dictionary<string, Dictionary<string, ControlValue>> Presets { get; set; } = new();
    public List<FocusDistance> FocusDistances { get; set; } = new();

    /// <summary>
    /// Controls the app never writes. Writing Sharpness makes the UGREEN Camera 4K firmware drop off
    /// the USB bus and reboot (~0.6 s, value stays at default) — verified 2026-12-02.
    /// </summary>
    public HashSet<string> BlockedControls { get; set; } = ["Sharpness"];

    /// <summary>Software processing applied to the virtual camera output.</summary>
    public Video.ProcessingSettings Processing { get; set; } = new();

    /// <summary>Offer the "UGREEN 虚拟摄像头" device to other apps while the tray app runs.</summary>
    public bool VirtualCameraEnabled { get; set; } = true;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UgreenCam");
    static string FilePath => Path.Combine(Folder, "settings.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch { /* corrupt file → start fresh, the old one is kept as .bak on next save */ }

        // First run: seed focus distances measured with tools/windows/focus-test.ps1 (2026-12-02).
        return new AppSettings
        {
            FocusDistances =
            [
                new() { Name = "正常坐姿 约60cm（参考值）", Value = 45 },
                new() { Name = "靠近 约30cm（参考值）", Value = 51 },
            ],
        };
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        if (File.Exists(FilePath)) File.Replace(tmp, FilePath, FilePath + ".bak");
        else File.Move(tmp, FilePath);
    }
}
