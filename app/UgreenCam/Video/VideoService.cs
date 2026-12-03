namespace UgreenCam.Video;

/// <summary>
/// Runs the virtual camera: registers it, watches the shared memory for an app pulling frames from it,
/// and keeps the capture/processing pipeline running exactly while someone needs it
/// (a virtual-camera consumer or an open processing preview). UI thread only.
/// </summary>
public sealed class VideoService : IDisposable
{
    const int StopAfterIdleMs = 3000, NoFramesRestartMs = 2500;
    long retryAt;

    readonly CamController ctl;
    readonly FrameBridge bridge = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    VirtualCamera? vcam;
    bool busy;
    long idleSince;
    bool pipelineIs4K;
    int previewUsers;

    public VideoPipeline Pipeline { get; } = new();
    public FrameBridge.Consumer Consumer { get; private set; }
    public string? VcamError { get; private set; }
    public bool VcamStarted => vcam?.Started == true;

    /// <summary>Raised on the UI thread when something shown in the UI changed.</summary>
    public event Action? Changed;

    public VideoService(CamController ctl)
    {
        this.ctl = ctl;
        Pipeline.Settings = ctl.Settings.Processing.Clone();
        Pipeline.Bridge = bridge;
        timer.Tick += async (_, _) => await TickAsync();
    }

    public async Task StartAsync()
    {
        timer.Start();
        await EnsureVcamAsync();
    }

    /// <summary>Create/remove the virtual camera device to match the settings.</summary>
    public async Task EnsureVcamAsync()
    {
        bool want = ctl.Settings.VirtualCameraEnabled && VirtualCamera.IsSupported && VirtualCamera.IsInstalled;
        if (want && vcam == null)
        {
            vcam = new VirtualCamera();
            if (!await vcam.StartAsync()) { VcamError = vcam.Error; vcam = null; }
            else VcamError = null;
        }
        else if (!want && vcam != null)
        {
            vcam.Dispose();
            vcam = null;
        }
        Changed?.Invoke();
    }

    /// <summary>Call after editing ctl.Settings.Processing.</summary>
    public void ProcessingChanged() => Pipeline.Settings = ctl.Settings.Processing.Clone();

    /// <summary>A processing preview opened/closed: keeps the pipeline running while &gt; 0.</summary>
    public void AddPreviewUser() { previewUsers++; Pipeline.PreviewWanted = true; _ = TickAsync(); }
    public void RemovePreviewUser() { previewUsers = Math.Max(0, previewUsers - 1); Pipeline.PreviewWanted = previewUsers > 0; }

    async Task TickAsync()
    {
        if (busy) return;
        busy = true;
        try
        {
            bridge.TryOpen();
            var c = bridge.ReadConsumer();
            bool changed = c != Consumer;
            Consumer = c;
            if (c.Active) { Pipeline.OutputWidth = c.Width; Pipeline.OutputHeight = c.Height; }
            else if (previewUsers > 0) { Pipeline.OutputWidth = 1280; Pipeline.OutputHeight = 720; }

            if (changed) AppLog.Write($"virtual camera consumer: {(c.Active ? $"active {c.Width}x{c.Height}" : "none")}");

            bool want = c.Active || previewUsers > 0;
            bool want4K = ctl.Settings.Processing.Capture4K;
            long now = Environment.TickCount64;
            if (want)
            {
                idleSince = 0;
                if (Pipeline.Running && pipelineIs4K != want4K) { await StopPipelineAsync("capture size changed"); changed = true; }
                // Watchdog: "running" but no frames (e.g. another app grabbed the camera through DirectShow
                // while we were starting, measured with WeChat) → reopen.
                if (Pipeline.Running && now - Math.Max(Pipeline.StartedAt, Pipeline.LastFrameAt) > NoFramesRestartMs)
                {
                    await StopPipelineAsync("no frames for " + (now - Math.Max(Pipeline.StartedAt, Pipeline.LastFrameAt)) + " ms");
                    changed = true;
                }
                if (!Pipeline.Running && now >= retryAt)
                {
                    pipelineIs4K = want4K;
                    bool ok = await Pipeline.StartAsync(ctl.Settings.DeviceName, want4K);
                    AppLog.Write(ok ? $"capture started: {Pipeline.FormatText}" : $"capture start failed: {Pipeline.Error}");
                    if (!ok) retryAt = Environment.TickCount64 + 1000;
                    changed = true;
                }
            }
            else if (Pipeline.Running)
            {
                if (idleSince == 0) idleSince = now;
                else if (now - idleSince > StopAfterIdleMs) { await StopPipelineAsync("nobody needs it"); changed = true; }
            }
            ctl.OwnStreaming = Pipeline.Running;
            if (changed) Changed?.Invoke();
        }
        catch (Exception e) { VcamError = e.Message; }
        finally { busy = false; }
    }

    async Task StopPipelineAsync(string why)
    {
        AppLog.Write("capture stopped: " + why);
        await Pipeline.StopAsync();
    }

    public string StatusText
    {
        get
        {
            if (!VirtualCamera.IsSupported) return "虚拟摄像头需要 Windows 11";
            if (!VirtualCamera.IsInstalled) return "虚拟摄像头组件未安装";
            if (!ctl.Settings.VirtualCameraEnabled) return "虚拟摄像头已关闭";
            if (VcamError != null) return "虚拟摄像头出错：" + VcamError;
            if (!VcamStarted) return "虚拟摄像头未启动";
            if (Consumer.Active)
                return Pipeline.Running
                    ? $"正在输出 {Consumer.Width}×{Consumer.Height} · {Pipeline.Fps:0} fps · 处理 {Pipeline.ProcessMs:0.0} ms"
                    : "有程序在用虚拟摄像头，正在打开实体摄像头…" + (Pipeline.Error is { } e ? $"（{e}）" : "");
            return $"“{VirtualCamera.FriendlyName}”已就绪，没有程序在用";
        }
    }

    public void Dispose()
    {
        timer.Stop();
        timer.Dispose();
        try { Pipeline.StopAsync().Wait(2000); } catch { }
        vcam?.Dispose();
        bridge.Dispose();
    }
}
