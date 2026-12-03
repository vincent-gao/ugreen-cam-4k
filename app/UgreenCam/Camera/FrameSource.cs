using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace UgreenCam.Camera;

/// <summary>Metadata of the latest frame. Timestamp is QPC time in 100 ns units (see <see cref="FrameSource.Now"/>).</summary>
public readonly record struct FrameInfo(int Width, int Height, int Stride, long Timestamp, long Sequence);

/// <summary>
/// Reads frames with Media Foundation in <b>shared read-only</b> mode, scaled to BGRA by the frame server.
/// Measured on this camera (2026-12-02): works alongside Media Foundation apps (Camera, Teams, browsers);
/// while we are the only reader, DirectShow apps (OBS, ffmpeg, maybe Zoom) cannot open the camera —
/// so callers should keep this running only while needed.
/// </summary>
public sealed class FrameSource : IAsyncDisposable
{
    public int RequestedWidth { get; }
    public int RequestedHeight { get; }

    MediaCapture? capture;
    MediaFrameReader? reader;
    readonly object gate = new();
    byte[] latest = [];
    FrameInfo info;
    readonly List<(long After, TaskCompletionSource<FrameInfo> Tcs)> waiters = new();

    /// <summary>Raised on a worker thread after each frame is stored.</summary>
    public event Action<FrameInfo>? FrameArrived;

    public bool Running => reader != null;
    public string? Error { get; private set; }

    public FrameSource(int width = 1280, int height = 720)
    {
        RequestedWidth = width;
        RequestedHeight = height;
    }

    /// <summary>Current QPC time in 100 ns units — same clock as frame timestamps.</summary>
    public static long Now => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));

    public async Task<bool> StartAsync(string deviceName)
    {
        if (Running) return true;
        Error = null;
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            var group = groups.FirstOrDefault(g => g.DisplayName.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                        ?? groups.FirstOrDefault(g => g.DisplayName.Contains(deviceName, StringComparison.OrdinalIgnoreCase));
            if (group == null) { Error = "找不到摄像头"; return false; }

            capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video,
            });

            var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source == null) { Error = "摄像头没有彩色画面源"; await StopAsync(); return false; }

            reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8,
                new BitmapSize { Width = (uint)RequestedWidth, Height = (uint)RequestedHeight });
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnFrameArrived;
            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                Error = status switch
                {
                    MediaFrameReaderStartStatus.ExclusiveControlNotAvailable => "摄像头被其它程序独占",
                    MediaFrameReaderStartStatus.DeviceNotAvailable => "摄像头不可用",
                    _ => status.ToString(),
                };
                await StopAsync();
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            await StopAsync();
            return false;
        }
    }

    void OnFrameArrived(MediaFrameReader r, MediaFrameArrivedEventArgs a)
    {
        using var frame = r.TryAcquireLatestFrame();
        var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (sb == null) return;
        SoftwareBitmap? converted = null;
        try
        {
            var bmp = sb;
            if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                bmp = converted = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);

            long ts = frame!.SystemRelativeTime is TimeSpan t ? t.Ticks : Now;
            FrameInfo fi;
            lock (gate)
            {
                int w = bmp.PixelWidth, h = bmp.PixelHeight, size = w * h * 4;
                if (latest.Length != size) latest = new byte[size];
                bmp.CopyToBuffer(latest.AsBuffer());
                info = fi = new FrameInfo(w, h, w * 4, ts, info.Sequence + 1);
                for (int i = waiters.Count - 1; i >= 0; i--)
                    if (ts >= waiters[i].After) { waiters[i].Tcs.TrySetResult(fi); waiters.RemoveAt(i); }
            }
            FrameArrived?.Invoke(fi);
        }
        finally
        {
            converted?.Dispose();
            sb.Dispose();
        }
    }

    /// <summary>Run <paramref name="f"/> on the latest frame (BGRA) while it cannot be overwritten. Keep it short.</summary>
    public T? WithLatest<T>(Func<ReadOnlySpan<byte>, FrameInfo, T> f)
    {
        lock (gate) return info.Sequence == 0 ? default : f(latest, info);
    }

    /// <summary>Completes with the first frame captured at or after <paramref name="timestamp"/> (100 ns QPC).</summary>
    public async Task<FrameInfo> WaitFrameAfterAsync(long timestamp, CancellationToken ct = default)
    {
        TaskCompletionSource<FrameInfo> tcs;
        lock (gate)
        {
            if (info.Sequence > 0 && info.Timestamp >= timestamp) return info;
            tcs = new TaskCompletionSource<FrameInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((timestamp, tcs));
        }
        using var reg = ct.Register(() => tcs.TrySetCanceled());
        var timeout = Task.Delay(3000, ct);
        if (await Task.WhenAny(tcs.Task, timeout) != tcs.Task)
        {
            lock (gate) waiters.RemoveAll(w => w.Tcs == tcs);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("3 秒内没有收到画面");
        }
        return await tcs.Task;
    }

    public async Task StopAsync()
    {
        var r = reader; reader = null;
        if (r != null)
        {
            r.FrameArrived -= OnFrameArrived;
            try { await r.StopAsync(); } catch { }
            r.Dispose();
        }
        capture?.Dispose();
        capture = null;
        lock (gate)
        {
            foreach (var w in waiters) w.Tcs.TrySetCanceled();
            waiters.Clear();
            info = default;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
