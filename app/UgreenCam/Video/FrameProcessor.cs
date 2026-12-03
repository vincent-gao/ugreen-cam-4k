using System.Runtime.CompilerServices;

namespace UgreenCam.Video;

/// <summary>An NV12 image somewhere in memory (Y plane, then interleaved U/V at half resolution).</summary>
public readonly record struct Nv12(nint Y, int YStride, nint UV, int UVStride, int Width, int Height)
{
    public static int Size(int w, int h) => w * h * 3 / 2;

    /// <summary>A tightly packed NV12 image starting at <paramref name="p"/>.</summary>
    public static Nv12 Packed(nint p, int w, int h) => new(p, w, p + w * h, w, w, h);
}

/// <summary>
/// CPU picture processing on NV12: crop/zoom/pan + scale (bilinear, 2×2 box pre-reduction for big reductions),
/// brightness/contrast (luma LUT), saturation (chroma LUTs), warmth/tint (chroma offset weighted by luma), sharpening (cored Laplacian), mirror.
/// Rows are processed in parallel; 1080p takes a few ms on a modern CPU.
/// </summary>
public sealed unsafe class FrameProcessor
{
    readonly byte[] lutY = new byte[256], lutU = new byte[256], lutV = new byte[256];
    // Warmth/tint offset (output UV units) by source luma: full above LumaKnee, fading to 0 at black.
    // A constant offset tinted the shadows (measured with a SpyderCheckr: black patch R19 G18 B9 at warmth 7).
    readonly int[] offU = new int[256], offV = new int[256];
    const int LumaKnee = 96;
    string lutKey = "";
    byte[] tmpY = [];
    byte[] half = [];
    int[] xIdx = [], xFrac = [], cxIdx = [], cxFrac = [];

    static readonly int Chunks = Math.Clamp(Environment.ProcessorCount, 2, 8);

    void BuildLuts(ProcessingSettings s)
    {
        string key = $"{s.Brightness}|{s.Contrast}|{s.Saturation}|{s.Warmth}|{s.Tint}";
        if (key == lutKey) return;
        lutKey = key;
        double c = 1 + s.Contrast / 100.0, b = s.Brightness * 1.2;
        double sat = 1 + s.Saturation / 100.0;
        double du = -s.Warmth * 0.5 + s.Tint * 0.3, dv = s.Warmth * 0.5 + s.Tint * 0.3;
        // Output stays full range (0..255) like the physical camera's own NV12 (tagged MF_MT_VIDEO_NOMINAL_RANGE 0-255,
        // BT.601 matrix). Converting to video range made the virtual camera look darker and flatter than the physical
        // one in Windows Camera (measured 2026-12-03: luma p1/p50/p99 18/146/204 vs 3/152/219).
        for (int i = 0; i < 256; i++)
        {
            double y = Math.Clamp((i - 128) * c + 128 + b, 0, 255);
            lutY[i] = Clamp(y);
            lutU[i] = Clamp(128 + (i - 128) * sat);
            lutV[i] = Clamp(128 + (i - 128) * sat);
            double w = Math.Min(1.0, i / (double)LumaKnee);
            offU[i] = (int)Math.Round(du * w);
            offV[i] = (int)Math.Round(dv * w);
        }
    }

    /// <summary>Chroma byte plus the luma-weighted warmth/tint offset.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte AddOff(byte v, int off) { int r = v + off; return (byte)(r < 0 ? 0 : r > 255 ? 255 : r); }

    /// <summary>Mean of the 2×2 source luma block under chroma sample (cx, cy).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int LumaAt(Nv12 src, int cx, int cy)
    {
        byte* a = (byte*)src.Y + (long)(2 * cy) * src.YStride + 2 * cx, b = a + src.YStride;
        return (a[0] + a[1] + b[0] + b[1] + 2) >> 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte Clamp(double v) => (byte)Math.Clamp((int)Math.Round(v), 0, 255);

    /// <summary>Process <paramref name="src"/> into <paramref name="dst"/> (any sizes; even dimensions).</summary>
    public void Process(Nv12 src, Nv12 dst, ProcessingSettings s)
    {
        BuildLuts(s);
        int dw = dst.Width, dh = dst.Height;

        // Crop rectangle in source pixels: the largest output-aspect rectangle, shrunk by zoom, moved by pan.
        double aspect = (double)dw / dh;
        double cw0 = src.Width, ch0 = src.Height;
        if (cw0 / ch0 > aspect) cw0 = ch0 * aspect; else ch0 = cw0 / aspect;
        double zoom = Math.Clamp(s.Zoom, 1.0, 4.0);
        double cw = cw0 / zoom, ch = ch0 / zoom;
        double x0 = (src.Width - cw) / 2 * (1 + Math.Clamp(s.PanX, -1, 1));
        double y0 = (src.Height - ch) / 2 * (1 + Math.Clamp(s.PanY, -1, 1));

        // Big reductions (4K → 1080p): average 2×2 first so bilinear does not alias.
        if (cw / dw >= 1.9 && ch / dh >= 1.9)
        {
            src = BoxHalve(src);
            x0 /= 2; y0 /= 2; cw /= 2; ch /= 2;
        }

        bool sharpen = s.Sharpen > 0;
        int need = dw * dh;
        if (sharpen && tmpY.Length < need) tmpY = GC.AllocateUninitializedArray<byte>(need, pinned: true);

        fixed (byte* ly = lutY, lu = lutU, lv = lutV, ty = tmpY)
        fixed (int* ou = offU, ov = offV)
        {
            // Luma: scale + LUT, into tmpY (if sharpening) or straight into the output.
            var yOut = sharpen ? new Nv12((nint)ty, dw, 0, 0, dw, dh) : dst;
            bool identity = !s.Mirror && Math.Abs(cw - dw) < 1e-6 && Math.Abs(ch - dh) < 1e-6
                            && x0 == Math.Floor(x0) && y0 == Math.Floor(y0);
            if (identity) CopyLut(src, yOut, (int)x0, (int)y0, (nint)ly, (nint)lu, (nint)lv, (nint)ou, (nint)ov, dst);
            else
            {
                Prepare(ref xIdx, ref xFrac, dw, x0, cw, src.Width, s.Mirror);
                Prepare(ref cxIdx, ref cxFrac, dw / 2, x0 / 2, cw / 2, src.Width / 2, s.Mirror);
                ScaleLuma(src, yOut, y0, ch, (nint)ly);
                ScaleChroma(src, dst, y0 / 2, ch / 2, (nint)lu, (nint)lv, (nint)ou, (nint)ov);
            }
            if (sharpen) Sharpen(yOut, dst, s.Sharpen);
        }
    }

    // ---- scaling ----

    static void Prepare(ref int[] idx, ref int[] frac, int n, double start, double len, int srcLen, bool mirror)
    {
        if (idx.Length < n) { idx = new int[n]; frac = new int[n]; }
        double step = len / n;
        for (int i = 0; i < n; i++)
        {
            int o = mirror ? n - 1 - i : i;
            double sx = start + (o + 0.5) * step - 0.5;
            sx = Math.Clamp(sx, 0, srcLen - 1);
            int ix = (int)sx;
            int f = (int)((sx - ix) * 256);
            if (ix >= srcLen - 1) { ix = srcLen - 2; f = 256; }
            idx[i] = ix; frac[i] = f;
        }
    }

    static (int Row, int Frac) RowOf(int y, double start, double step, int srcLen)
    {
        double sy = Math.Clamp(start + (y + 0.5) * step - 0.5, 0, srcLen - 1);
        int iy = (int)sy, f = (int)((sy - iy) * 256);
        if (iy >= srcLen - 1) { iy = srcLen - 2; f = 256; }
        return (iy, f);
    }

    void ScaleLuma(Nv12 src, Nv12 dst, double y0, double ch, nint lutP)
    {
        int dw = dst.Width, dh = dst.Height;
        double step = ch / dh;
        var xi = xIdx; var xf = xFrac;
        Parallel.For(0, Chunks, c =>
        {
            byte* lut = (byte*)lutP;
            fixed (int* pxi = xi, pxf = xf)
            {
                for (int y = dh * c / Chunks, ye = dh * (c + 1) / Chunks; y < ye; y++)
                {
                    var (iy, fy) = RowOf(y, y0, step, src.Height);
                    byte* r0 = (byte*)src.Y + (long)iy * src.YStride, r1 = r0 + src.YStride;
                    byte* o = (byte*)dst.Y + (long)y * dst.YStride;
                    int gy = 256 - fy;
                    for (int x = 0; x < dw; x++)
                    {
                        int ix = pxi[x], fx = pxf[x], gx = 256 - fx;
                        int top = r0[ix] * gx + r0[ix + 1] * fx;
                        int bot = r1[ix] * gx + r1[ix + 1] * fx;
                        o[x] = lut[(top * gy + bot * fy + 32768) >> 16];
                    }
                }
            }
        });
    }

    void ScaleChroma(Nv12 src, Nv12 dst, double y0, double ch, nint luP, nint lvP, nint ouP, nint ovP)
    {
        int dw = dst.Width / 2, dh = dst.Height / 2, sh = src.Height / 2;
        double step = ch / dh;
        var xi = cxIdx; var xf = cxFrac;
        Parallel.For(0, Chunks, c =>
        {
            byte* lu = (byte*)luP, lv = (byte*)lvP;
            int* ou = (int*)ouP, ov = (int*)ovP;
            fixed (int* pxi = xi, pxf = xf)
            {
                for (int y = dh * c / Chunks, ye = dh * (c + 1) / Chunks; y < ye; y++)
                {
                    var (iy, fy) = RowOf(y, y0, step, sh);
                    byte* r0 = (byte*)src.UV + (long)iy * src.UVStride, r1 = r0 + src.UVStride;
                    byte* o = (byte*)dst.UV + (long)y * dst.UVStride;
                    int gy = 256 - fy;
                    for (int x = 0; x < dw; x++)
                    {
                        int ix = pxi[x] * 2, fx = pxf[x], gx = 256 - fx;
                        int tu = r0[ix] * gx + r0[ix + 2] * fx, bu = r1[ix] * gx + r1[ix + 2] * fx;
                        int tv = r0[ix + 1] * gx + r0[ix + 3] * fx, bv = r1[ix + 1] * gx + r1[ix + 3] * fx;
                        int l = LumaAt(src, pxi[x], iy);
                        o[2 * x] = AddOff(lu[(tu * gy + bu * fy + 32768) >> 16], ou[l]);
                        o[2 * x + 1] = AddOff(lv[(tv * gy + bv * fy + 32768) >> 16], ov[l]);
                    }
                }
            }
        });
    }

    /// <summary>1:1 copy of a window through the LUTs (no scaling needed).</summary>
    static void CopyLut(Nv12 src, Nv12 yOut, int x0, int y0, nint lyP, nint luP, nint lvP, nint ouP, nint ovP, Nv12 dst)
    {
        int dw = dst.Width, dh = dst.Height;
        x0 &= ~1; y0 &= ~1;
        Parallel.For(0, Chunks, c =>
        {
            byte* ly = (byte*)lyP, lu = (byte*)luP, lv = (byte*)lvP;
            int* ou = (int*)ouP, ov = (int*)ovP;
            for (int y = dh * c / Chunks, ye = dh * (c + 1) / Chunks; y < ye; y++)
            {
                byte* s = (byte*)src.Y + (long)(y0 + y) * src.YStride + x0;
                byte* o = (byte*)yOut.Y + (long)y * yOut.YStride;
                for (int x = 0; x < dw; x++) o[x] = ly[s[x]];
            }
            for (int y = dh / 2 * c / Chunks, ye = dh / 2 * (c + 1) / Chunks; y < ye; y++)
            {
                byte* s = (byte*)src.UV + (long)(y0 / 2 + y) * src.UVStride + x0;
                byte* o = (byte*)dst.UV + (long)y * dst.UVStride;
                for (int x = 0; x < dw; x += 2)
                {
                    int l = LumaAt(src, (x0 + x) / 2, y0 / 2 + y);
                    o[x] = AddOff(lu[s[x]], ou[l]); o[x + 1] = AddOff(lv[s[x + 1]], ov[l]);
                }
            }
        });
    }

    /// <summary>2×2 box average of the whole frame into an internal buffer.</summary>
    Nv12 BoxHalve(Nv12 src)
    {
        int w = src.Width / 2 & ~1, h = src.Height / 2 & ~1;
        int size = Nv12.Size(w, h);
        if (half.Length < size) half = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        fixed (byte* p = half)
        {
            var d = Nv12.Packed((nint)p, w, h);
            Parallel.For(0, Chunks, c =>
            {
                for (int y = h * c / Chunks, ye = h * (c + 1) / Chunks; y < ye; y++)
                {
                    byte* a = (byte*)src.Y + (long)(2 * y) * src.YStride, b = a + src.YStride;
                    byte* o = (byte*)d.Y + (long)y * w;
                    for (int x = 0; x < w; x++) o[x] = (byte)((a[2 * x] + a[2 * x + 1] + b[2 * x] + b[2 * x + 1] + 2) >> 2);
                }
                for (int y = h / 2 * c / Chunks, ye = h / 2 * (c + 1) / Chunks; y < ye; y++)
                {
                    byte* a = (byte*)src.UV + (long)(2 * y) * src.UVStride, b = a + src.UVStride;
                    byte* o = (byte*)d.UV + (long)y * w;
                    for (int x = 0; x < w; x += 2)
                    {
                        o[x] = (byte)((a[2 * x] + a[2 * x + 2] + b[2 * x] + b[2 * x + 2] + 2) >> 2);
                        o[x + 1] = (byte)((a[2 * x + 1] + a[2 * x + 3] + b[2 * x + 1] + b[2 * x + 3] + 2) >> 2);
                    }
                }
            });
            return d; // valid while 'half' is pinned (allocated pinned)
        }
    }

    // ---- sharpening ----

    /// <summary>out = c + k·(4c − n − s − e − w) with soft coring (ignores the faintest detail = noise).</summary>
    static void Sharpen(Nv12 from, Nv12 to, int amount)
    {
        int w = to.Width, h = to.Height;
        int k = amount * 128 / 100; // 0..0.5 in 1/256 units
        const int Core = 6;
        Parallel.For(0, Chunks, c =>
        {
            for (int y = h * c / Chunks, ye = h * (c + 1) / Chunks; y < ye; y++)
            {
                byte* m = (byte*)from.Y + (long)y * from.YStride;
                byte* o = (byte*)to.Y + (long)y * to.YStride;
                if (y == 0 || y == h - 1) { Buffer.MemoryCopy(m, o, w, w); continue; }
                byte* up = m - from.YStride, dn = m + from.YStride;
                o[0] = m[0]; o[w - 1] = m[w - 1];
                for (int x = 1; x < w - 1; x++)
                {
                    int cc = m[x];
                    int d = 4 * cc - up[x] - dn[x] - m[x - 1] - m[x + 1];
                    d = d > Core ? d - Core : d < -Core ? d + Core : 0;
                    int v = cc + ((d * k) >> 8);
                    o[x] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                }
            }
        });
    }

    // ---- preview ----

    /// <summary>NV12 → BGRA at half resolution (for on-screen preview). BT.601 full range.</summary>
    public static void ToBgraHalf(Nv12 src, byte[] bgra, out int w, out int h)
    {
        int ow = src.Width / 2, oh = src.Height / 2;
        w = ow; h = oh;
        if (bgra.Length < ow * oh * 4) throw new ArgumentException("buffer too small");
        fixed (byte* pb = bgra)
        {
            nint bp = (nint)pb;
            Parallel.For(0, Chunks, c =>
            {
                for (int y = oh * c / Chunks, ye = oh * (c + 1) / Chunks; y < ye; y++)
                {
                    byte* yr = (byte*)src.Y + (long)(2 * y) * src.YStride;
                    byte* uv = (byte*)src.UV + (long)y * src.UVStride;
                    byte* o = (byte*)bp + (long)y * ow * 4;
                    for (int x = 0; x < ow; x++)
                    {
                        int C = 256 * yr[2 * x], D = uv[2 * x] - 128, E = uv[2 * x + 1] - 128;
                        int r = (C + 359 * E + 128) >> 8, g = (C - 88 * D - 183 * E + 128) >> 8, b = (C + 454 * D + 128) >> 8;
                        o[4 * x] = (byte)Math.Clamp(b, 0, 255);
                        o[4 * x + 1] = (byte)Math.Clamp(g, 0, 255);
                        o[4 * x + 2] = (byte)Math.Clamp(r, 0, 255);
                        o[4 * x + 3] = 255;
                    }
                }
            });
        }
    }
}
