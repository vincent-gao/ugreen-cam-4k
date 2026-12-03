using System.Diagnostics;
using UgreenCam.Camera;

namespace UgreenCam.Focus;

public readonly record struct ScanPoint(int Position, double Score);

public sealed record PointFocusResult(
    bool Success, int Position, double Peak, double Floor, IReadOnlyList<ScanPoint> Points, long ElapsedMs, string Message);

/// <summary>
/// Software contrast-detect autofocus on any region of the picture.
/// Tuned from measurements on the UGREEN Camera 4K (2026-12-02):
///  - after a manual focus write, the picture changes ~145 ms later and is settled by ~200 ms;
///  - while streaming, ~1 in 6 focus writes is silently reverted by the firmware → writes are verified;
///  - little backlash (~1 step when moving down), so the final position is approached from below like the scan;
///  - the peak is narrow (half-height width ≈ 6 steps), so a coarse step of 4 always lands near it;
///  - people/desk distances fall in roughly 36..65.
/// </summary>
public static class PointFocus
{
    public const int SettleMs = 180;
    public const int CoarseStep = 4;
    public const int RangeMin = 30, RangeMax = 78;

    /// <param name="setFocus">Writes a focus position and returns the QPC time (100 ns) of the write that stuck, or null.</param>
    public static async Task<PointFocusResult> RunAsync(
        Func<int, Task<long?>> setFocus, FrameSource src, RectangleF roi,
        IProgress<ScanPoint>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var scores = new Dictionary<int, double>();
        var order = new List<ScanPoint>();

        double MeasureNow() => src.WithLatest((p, f) => Sharpness.Measure(p, f, roi));

        async Task<double> At(int pos, bool fresh = false)
        {
            if (!fresh && scores.TryGetValue(pos, out var cached)) return cached;
            var written = await setFocus(pos) ?? throw new InvalidOperationException("写入对焦位置失败（摄像头一直不接受）");
            var first = await src.WaitFrameAfterAsync(written + SettleMs * 10_000L, ct);
            double s1 = MeasureNow();
            await src.WaitFrameAfterAsync(first.Timestamp + 1, ct);
            double s = (s1 + MeasureNow()) / 2;
            scores[pos] = s;
            var pt = new ScanPoint(pos, s);
            order.Add(pt);
            progress?.Report(pt);
            return s;
        }

        // 1) Coarse ascending sweep; stop once we are clearly past a real peak.
        double best = 0, floor = double.MaxValue;
        int bestPos = RangeMin;
        for (int p = RangeMin; p <= RangeMax; p += CoarseStep)
        {
            double s = await At(p);
            floor = Math.Min(floor, s);
            if (s > best) { best = s; bestPos = p; }
            bool realPeak = best > floor * 2.5;
            if (realPeak && p >= bestPos + 2 * CoarseStep && s < best * 0.35) break;
        }

        if (best < floor * 2.0)
            return new PointFocusResult(false, -1, best, floor, order, sw.ElapsedMilliseconds,
                "这块区域细节太少（比如白墙、纯色），无法判断清晰度。请点在有文字、纹理或边缘的地方。");

        // 2) Fine: ±2 around the best coarse point (the true peak is within ±2 of it).
        for (int p = bestPos - 2; p <= bestPos + 2; p++)
            if (p >= 0 && p <= 128) await At(p);

        var top = scores.MaxBy(kv => kv.Value);
        int final = top.Key;
        // Parabolic interpolation through the neighbours for a sub-step estimate, rounded.
        if (scores.TryGetValue(final - 1, out var l) && scores.TryGetValue(final + 1, out var r))
        {
            double denom = l - 2 * top.Value + r;
            if (denom < 0) final = (int)Math.Round(final + 0.5 * (l - r) / denom);
        }

        // 3) Go there the same way the scan did (from below: ~1 step of backlash going down), then verify
        //    (the subject may have moved during the scan).
        if (await setFocus(Math.Max(0, final - 3)) == null) throw new InvalidOperationException("写入对焦位置失败");
        double check = await At(final, fresh: true);
        bool ok = check >= top.Value * 0.6;
        string msg = ok
            ? $"已对焦到 {final}（用时 {sw.ElapsedMilliseconds / 1000.0:0.0} 秒）"
            : $"已对焦到 {final}，但复核时清晰度偏低（画面可能在动），可以再点一次";
        return new PointFocusResult(true, final, top.Value, floor, order, sw.ElapsedMilliseconds, msg);
    }
}
