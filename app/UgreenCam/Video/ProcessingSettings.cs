namespace UgreenCam.Video;

/// <summary>Software picture processing for the virtual camera. All zero/one = untouched picture.</summary>
public sealed class ProcessingSettings
{
    /// <summary>1.0 … 3.0. Crops the centre (moved by Pan) and scales it back up to the output size.</summary>
    public double Zoom { get; set; } = 1.0;
    /// <summary>-1 … 1: where the crop sits horizontally / vertically inside the picture.</summary>
    public double PanX { get; set; }
    public double PanY { get; set; }
    /// <summary>0 … 100.</summary>
    public int Sharpen { get; set; }
    /// <summary>-50 … 50.</summary>
    public int Brightness { get; set; }
    public int Contrast { get; set; }
    /// <summary>-100 … 100.</summary>
    public int Saturation { get; set; }
    /// <summary>-50 … 50: negative = cooler (bluer), positive = warmer.</summary>
    public int Warmth { get; set; }
    /// <summary>-50 … 50: negative = greener, positive = more magenta.</summary>
    public int Tint { get; set; }
    public bool Mirror { get; set; }
    /// <summary>Capture 4K instead of 1080p: sharper when zoomed in, costs more CPU.</summary>
    public bool Capture4K { get; set; }

    public ProcessingSettings Clone() => (ProcessingSettings)MemberwiseClone();

    public bool IsNeutral =>
        Zoom <= 1.0001 && Sharpen == 0 && Brightness == 0 && Contrast == 0 &&
        Saturation == 0 && Warmth == 0 && Tint == 0 && !Mirror;
}
