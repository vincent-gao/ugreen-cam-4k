using UgreenCam.Camera;

namespace UgreenCam.Focus;

public static class Sharpness
{
    /// <summary>
    /// Contrast-detect focus measure: mean squared 4-neighbour Laplacian of luma inside <paramref name="roi"/>
    /// (normalized 0..1 coordinates), divided by mean luma² so auto-exposure drift does not fake a peak.
    /// </summary>
    public static double Measure(ReadOnlySpan<byte> bgra, FrameInfo f, RectangleF roi)
    {
        int x0 = Math.Clamp((int)(roi.Left * f.Width), 1, f.Width - 2);
        int x1 = Math.Clamp((int)(roi.Right * f.Width), x0 + 1, f.Width - 1);
        int y0 = Math.Clamp((int)(roi.Top * f.Height), 1, f.Height - 2);
        int y1 = Math.Clamp((int)(roi.Bottom * f.Height), y0 + 1, f.Height - 1);

        double sumLap2 = 0, sumY = 0;
        long n = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * f.Stride;
            for (int x = x0; x < x1; x++)
            {
                int c = Luma(bgra, row + x * 4);
                int lap = 4 * c
                          - Luma(bgra, row + (x - 1) * 4) - Luma(bgra, row + (x + 1) * 4)
                          - Luma(bgra, row - f.Stride + x * 4) - Luma(bgra, row + f.Stride + x * 4);
                sumLap2 += (double)lap * lap;
                sumY += c;
                n++;
            }
        }
        if (n == 0) return 0;
        double meanY = sumY / n;
        return sumLap2 / n / (meanY * meanY + 1.0) * 1000.0;
    }

    static int Luma(ReadOnlySpan<byte> p, int i) => (p[i] * 29 + p[i + 1] * 150 + p[i + 2] * 77) >> 8; // B, G, R
}
