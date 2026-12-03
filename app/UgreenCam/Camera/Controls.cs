namespace UgreenCam.Camera;

public enum CtlKind { ProcAmp, Camera }

/// <summary>A DirectShow camera control (IAMVideoProcAmp / IAMCameraControl property id).</summary>
public sealed record ControlDef(string Key, string Label, CtlKind Kind, int Id);

public readonly record struct ControlRange(int Min, int Max, int Step, int Default, bool CanAuto, bool CanManual);

public sealed record ControlValue
{
    public int Value { get; init; }
    public bool Auto { get; init; }

    public static ControlValue Manual(int v) => new() { Value = v, Auto = false };
    public static ControlValue Automatic(int v = 0) => new() { Value = v, Auto = true };

    /// <summary>True when the camera's actual state satisfies this desired state.</summary>
    public bool IsSatisfiedBy(ControlValue actual) => Auto ? actual.Auto : !actual.Auto && actual.Value == Value;

    public override string ToString() => Auto ? "自动" : Value.ToString();
}

public static class Controls
{
    public static readonly ControlDef Exposure = new("Exposure", "曝光", CtlKind.Camera, 4);
    public static readonly ControlDef Focus = new("Focus", "对焦", CtlKind.Camera, 6);
    public static readonly ControlDef Zoom = new("Zoom", "数码变焦", CtlKind.Camera, 3);
    public static readonly ControlDef WhiteBalance = new("WhiteBalance", "白平衡", CtlKind.ProcAmp, 7);
    public static readonly ControlDef Brightness = new("Brightness", "亮度", CtlKind.ProcAmp, 0);
    public static readonly ControlDef Contrast = new("Contrast", "对比度", CtlKind.ProcAmp, 1);
    public static readonly ControlDef Hue = new("Hue", "色调", CtlKind.ProcAmp, 2);
    public static readonly ControlDef Saturation = new("Saturation", "饱和度", CtlKind.ProcAmp, 3);
    public static readonly ControlDef Sharpness = new("Sharpness", "锐度", CtlKind.ProcAmp, 4);
    public static readonly ControlDef Gamma = new("Gamma", "伽马", CtlKind.ProcAmp, 5);
    public static readonly ControlDef Backlight = new("BacklightCompensation", "背光补偿", CtlKind.ProcAmp, 8);
    public static readonly ControlDef Gain = new("Gain", "增益", CtlKind.ProcAmp, 9);
    public static readonly ControlDef PowerLine = new("PowerLineFrequency", "抗闪烁", CtlKind.ProcAmp, 13);

    /// <summary>Display order in the panel.</summary>
    public static readonly ControlDef[] All =
    [
        Exposure, Focus, WhiteBalance, Brightness, Contrast, Saturation, Sharpness,
        Gamma, Gain, Backlight, Hue, PowerLine, Zoom,
    ];

    public static ControlDef? ByKey(string key) => All.FirstOrDefault(c => c.Key == key);

    /// <summary>Human-friendly explanation of a raw value.</summary>
    public static string Describe(ControlDef d, int v) => d.Key switch
    {
        "Exposure" => v <= 0 ? $"≈ 1/{Math.Round(Math.Pow(2, -v))} 秒" : $"{Math.Pow(2, v)} 秒",
        "PowerLineFrequency" => v switch { 0 => "关闭", 1 => "50 Hz", 2 => "60 Hz", 3 => "自动", _ => "" },
        "Zoom" => $"{v / 100.0:0.00}×",
        _ => "",
    };
}
