using System.Drawing.Drawing2D;

namespace UgreenCam.Ui;

/// <summary>Draws the tray/window icon at runtime (no binary .ico in the repo).</summary>
static class AppIcon
{
    static Icon? instance;
    public static Icon Instance => instance ??= Create(Color.FromArgb(0, 150, 110));
    static Icon? busy;
    public static Icon Busy => busy ??= Create(Color.FromArgb(230, 140, 0));

    static Icon Create(Color body)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(body);
            g.FillEllipse(b, 2, 2, 28, 28);
            using var white = new SolidBrush(Color.White);
            g.FillEllipse(white, 9, 9, 14, 14);
            using var dark = new SolidBrush(Color.FromArgb(35, 35, 35));
            g.FillEllipse(dark, 12, 12, 8, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
