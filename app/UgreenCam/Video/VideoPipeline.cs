using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using WinRT;

namespace UgreenCam.Video;

[ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
unsafe interface IMemoryBufferByteAccess
{
    void GetBuffer(out byte* buffer, out uint capacity);
}

/// <summary>
/// Captures the physical camera (shared read-only by default, see <see cref="SharedOnly"/>; NV12 decoded and
/// scaled to 1080p or 4K by the frame server),
/// runs <see cref="FrameProcessor"/> on every frame and hands the result to the virtual camera bridge
/// and/or a preview consumer.
/// </summary>
public sealed class VideoPipeline : IAsyncDisposable
{
    MediaCapture? capture;
    MediaFrameReader? reader;
    readonly FrameProcessor processor = new();
    readonly object gate = new();
    int busy;

    public string? Error { get; private set; }
    /// <summary>
    /// Read the camera in shared mode only (default). Exclusive control blocked every other app from opening the
    /// physical camera while the virtual camera was in use (Windows Camera: CameraReservedByAnotherApp when switching
    /// back from the virtual camera, measured 2026-12-02). Shared readers coexist with one exclusive app.
    /// Cost: without a controlling app this camera streams its default 4K MJPEG and the frame server scales it
    /// (measured ~5% more total CPU on 16 cores than exclusive 1080p, only while the pipeline runs).
    /// </summary>
    public bool SharedOnly { get; set; } = true;
    public bool Running => reader != null;
    public string FormatText { get; private set; } = "";
    public bool Exclusive { get; private set; }

    /// <summary>Snapshot taken before each frame; replace (not mutate) to change processing.</summary>
    public ProcessingSettings Settings { get; set; } = new();

    /// <summary>Where processed frames go. Called on a worker thread with the processed frame.</summary>
    public FrameBridge? Bridge { get; set; }
    public int OutputWidth { get; set; } = 1920;
    public int OutputHeight { get; set; } = 1080;

    /// <summary>Raised (worker thread) with each processed frame while <see cref="PreviewWanted"/> is set.</summary>
    public event Action<Nv12>? Processed;
    public bool PreviewWanted { get; set; }

    // stats
    /// <summary>Environment.TickCount64 of the start and of the last processed frame (for the watchdog).</summary>
    public long StartedAt { get; private set; }
    public long LastFrameAt => Volatile.Read(ref lastFrameAt);
    long lastFrameAt;

    public double Fps { get; private set; }
    public double ProcessMs { get; private set; }
    long frames, statFrames, statTicks = Environment.TickCount64;
    double msAccum;
    byte[] previewBuf = [];

    public async Task<bool> StartAsync(string deviceName, bool want4K)
    {
        if (Running) return true;
        Error = null;
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            var group = groups.FirstOrDefault(g => g.DisplayName.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                        ?? groups.FirstOrDefault(g => g.DisplayName.Contains(deviceName, StringComparison.OrdinalIgnoreCase));
            if (group == null) { Error = "找不到摄像头"; return false; }

            var modes = SharedOnly
                ? new[] { MediaCaptureSharingMode.SharedReadOnly }
                : new[] { MediaCaptureSharingMode.ExclusiveControl, MediaCaptureSharingMode.SharedReadOnly };
            foreach (var mode in modes)
            {
                capture = new MediaCapture();
                try
                {
                    await capture.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        SharingMode = mode,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                        StreamingCaptureMode = StreamingCaptureMode.Video,
                    });
                    Exclusive = mode == MediaCaptureSharingMode.ExclusiveControl;
                    break;
                }
                catch when (mode == MediaCaptureSharingMode.ExclusiveControl)
                {
                    capture.Dispose(); capture = null; // someone else controls the camera: share instead
                }
            }
            if (capture == null) { Error = "无法打开摄像头"; return false; }

            var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source == null) { Error = "摄像头没有彩色画面源"; await StopAsync(); return false; }

            if (Exclusive)
            {
                int tw = want4K ? 3840 : 1920, th = want4K ? 2160 : 1080;
                var fmt = source.SupportedFormats
                    .Where(f => f.VideoFormat.Width == tw && f.VideoFormat.Height == th)
                    // The frame server lists every MJPEG mode also as NV12 (it decodes for us). A reader on the raw
                    // MJPG format cannot convert (OutputFormatNotSupported, measured), so pick the NV12 twin.
                    .OrderBy(f => f.Subtype.Equals("NV12", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(f => Math.Abs(f.FrameRate.Numerator / (double)Math.Max(1, f.FrameRate.Denominator) - 30))
                    .FirstOrDefault();
                if (fmt != null) await source.SetFormatAsync(fmt);
            }
            var cur = source.CurrentFormat;
            FormatText = $"{cur.VideoFormat.Width}×{cur.VideoFormat.Height} {cur.Subtype} " +
                         $"{cur.FrameRate.Numerator / (double)Math.Max(1, cur.FrameRate.Denominator):0}fps" +
                         (Exclusive ? "" : "（共享）");

            // In shared mode the camera runs at whatever the controlling app chose (often 4K): ask the frame
            // server to scale to the size we would have picked ourselves.
            reader = Exclusive
                ? await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Nv12)
                : await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Nv12,
                    new BitmapSize { Width = want4K ? 3840u : 1920u, Height = want4K ? 2160u : 1080u });
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnFrameArrived;
            StartedAt = Environment.TickCount64;
            lastFrameAt = 0;
            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                Error = status.ToString();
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
        if (Interlocked.Exchange(ref busy, 1) == 1) return; // still processing the previous frame: drop
        try
        {
            using var frame = r.TryAcquireLatestFrame();
            using var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (sb == null) return;
            SoftwareBitmap? conv = null;
            try
            {
                var bmp = sb;
                if (sb.BitmapPixelFormat != BitmapPixelFormat.Nv12)
                    bmp = conv = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Nv12);
                ProcessBitmap(bmp);
            }
            finally { conv?.Dispose(); }
        }
        catch (Exception e) { Error = e.Message; }
        finally { Volatile.Write(ref busy, 0); }
    }

    unsafe void ProcessBitmap(SoftwareBitmap bmp)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        using var buf = bmp.LockBuffer(BitmapBufferAccessMode.Read);
        var py = buf.GetPlaneDescription(0);
        var puv = buf.GetPlaneDescription(1);
        using var reference = buf.CreateReference();
        reference.As<IMemoryBufferByteAccess>().GetBuffer(out byte* data, out _);
        var src = new Nv12((nint)(data + py.StartIndex), py.Stride, (nint)(data + puv.StartIndex), puv.Stride,
                           bmp.PixelWidth & ~1, bmp.PixelHeight & ~1);
        var s = Settings;
        int ow = OutputWidth, oh = OutputHeight;

        var bridge = Bridge;
        Nv12? outFrame = null;
        lock (gate)
        {
            if (bridge is { IsOpen: true })
            {
                var dst = bridge.BeginFrame(ow, oh);
                processor.Process(src, dst, s);
                bridge.EndFrame();
                outFrame = dst;
            }
            else if (PreviewWanted)
            {
                int size = Nv12.Size(ow, oh);
                if (previewBuf.Length < size) previewBuf = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                fixed (byte* p = previewBuf)
                {
                    var dst = Nv12.Packed((nint)p, ow, oh);
                    processor.Process(src, dst, s);
                    outFrame = dst;
                }
            }
            if (outFrame is { } f && PreviewWanted) Processed?.Invoke(f);
        }

        Volatile.Write(ref lastFrameAt, Environment.TickCount64);
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        frames++; statFrames++; msAccum += ms;
        long now = Environment.TickCount64;
        if (now - statTicks >= 1000)
        {
            Fps = statFrames * 1000.0 / (now - statTicks);
            ProcessMs = msAccum / Math.Max(1, statFrames);
            statFrames = 0; msAccum = 0; statTicks = now;
        }
    }

    public async Task StopAsync()
    {
        var r = reader; reader = null;
        if (r != null)
        {
            r.FrameArrived -= OnFrameArrived;
            try { await r.StopAsync().AsTask().ConfigureAwait(false); } catch { }
            r.Dispose();
        }
        capture?.Dispose();
        capture = null;
        Fps = 0;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
