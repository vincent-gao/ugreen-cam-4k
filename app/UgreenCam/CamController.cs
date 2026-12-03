using System.Diagnostics;
using UgreenCam.Camera;
using UgreenCam.Focus;

namespace UgreenCam;

/// <summary>
/// App logic: desired-state bookkeeping, presets, the "keep applied" guard and focus operations.
/// Everything runs on the UI thread.
/// </summary>
public sealed class CamController : IDisposable
{
    public CameraService Cam { get; }
    public AppSettings Settings { get; }

    /// <summary>Something user-visible changed (preset list, focus mode, connection...).</summary>
    public event Action? StateChanged;
    /// <summary>Short message for a tray balloon.</summary>
    public event Action<string>? Notify;

    public int RestoredCount { get; private set; }
    public bool FocusBusy { get; private set; }

    readonly System.Windows.Forms.Timer saveDebounce = new() { Interval = 800 };

    public CamController(CameraService cam, AppSettings settings)
    {
        Cam = cam;
        Settings = settings;
        Cam.IsBlocked = IsBlocked;
        foreach (var k in settings.BlockedControls) settings.Desired.Remove(k);
        foreach (var p in settings.Presets.Values) foreach (var k in settings.BlockedControls) p.Remove(k);
        saveDebounce.Tick += (_, _) => { saveDebounce.Stop(); SaveNow(); };
    }

    public bool IsBlocked(ControlDef d) => Settings.BlockedControls.Contains(d.Key);

    public void SaveSoon() { saveDebounce.Stop(); saveDebounce.Start(); }

    void SaveNow()
    {
        try { Settings.Save(); } catch (Exception e) { Notify?.Invoke("保存设置失败: " + e.Message); }
    }

    void Changed() => StateChanged?.Invoke();

    // ---------------- device & usage ----------------

    public void ChangeDevice(string name)
    {
        Settings.DeviceName = name;
        Cam.DeviceName = name;
        users = lastActivity.TryGetValue(name, out var u) ? u : [];
        SaveSoon();
        Changed();
    }

    IReadOnlyList<CameraUser> users = [];
    IReadOnlyDictionary<string, List<CameraUser>> lastActivity = new Dictionary<string, List<CameraUser>>();

    /// <summary>Friendly name of our virtual camera, whose users are counted as camera users.</summary>
    public string? VirtualCameraName { get; set; }

    /// <summary>True once the sensor activity monitor is running (Windows 10 2004+).</summary>
    public bool UsageKnown { get; set; }

    /// <summary>Other processes currently streaming from our camera.</summary>
    public IEnumerable<CameraUser> Streamers => users.Where(u => u.Streaming);
    public bool InUse => users.Any(u => u.Streaming);

    public string UsageText =>
        !UsageKnown ? "" :
        InUse ? "使用中：" + string.Join("、", Streamers.Select(u => u.Name).Distinct()) : "空闲（没有程序在用）";

    /// <summary>Fed by SensorActivityMonitor on the UI thread.</summary>
    public void OnActivity(IReadOnlyDictionary<string, List<CameraUser>> report)
    {
        lastActivity = report;
        bool was = InUse;
        var list = report.TryGetValue(Settings.DeviceName, out var u) ? new List<CameraUser>(u) : [];
        // Apps on our virtual camera use the real camera through us — count them as users too.
        // (Windows appends " (Windows Virtual Camera)" to the name.)
        if (VirtualCameraName != null)
            foreach (var (name, v) in report)
                if (name.StartsWith(VirtualCameraName, StringComparison.OrdinalIgnoreCase))
                    list.AddRange(v.Select(x => x with { Name = x.Name + "（虚拟摄像头）" }));
        string desc = string.Join(", ", list.Select(x => x.Name + (x.Streaming ? "*" : "")));
        if (desc != lastUsersDesc) { AppLog.Write($"camera users: [{desc}]"); lastUsersDesc = desc; }
        users = list;
        if (!was && InUse)
        {
            streamSession++;
            // Apps such as WeChat open and close the camera several times within seconds while they
            // probe devices / switch cameras. Treat restarts within the grace period as one session:
            // re-apply settings, but don't focus and notify again.
            long now = Environment.TickCount64;
            bool sameSession = now - lastStreamEnd < SessionGraceMs && now - lastAutoFocus < SessionGraceMs;
            AppLog.Write($"stream started (#{streamSession}{(sameSession ? ", restart of the previous one: no refocus" : "")})");
            _ = OnStreamStartedAsync(streamSession, focus: !sameSession);
        }
        else if (was && !InUse)
        {
            lastStreamEnd = Environment.TickCount64;
            AppLog.Write("stream stopped");
        }
        Changed();
    }

    const int SessionGraceMs = 30_000;
    long lastStreamEnd = -SessionGraceMs * 2L, lastAutoFocus = -SessionGraceMs * 2L;
    int streamSession;
    string lastUsersDesc = "";

    /// <summary>
    /// An app just opened the camera. Apps often reset controls on open, and the AF only runs while
    /// streaming, so: re-apply our settings now and again shortly after, then optionally focus+lock —
    /// but only if the stream is still the same one by then (no stop/start in between).
    /// </summary>
    async Task OnStreamStartedAsync(int session, bool focus)
    {
        var who = string.Join("、", Streamers.Select(s => s.Name).Distinct());
        bool Same() => InUse && session == streamSession;
        ApplyDesired();
        await Task.Delay(1500);
        if (!Same()) return;
        ApplyDesired();
        if (!focus || !Settings.AutoFocusOnStart) return;
        await Task.Delay(800); // let the stream and the ToF settle
        if (!Same()) return;
        await FocusOnceAndLockAsync($"{who} 开始使用摄像头，");
        lastAutoFocus = Environment.TickCount64;
    }

    public void SetAutoFocusOnStart(bool on)
    {
        Settings.AutoFocusOnStart = on;
        SaveSoon();
        Changed();
    }

    /// <summary>Push every desired value to the camera. Returns how many were written.</summary>
    public int ApplyDesired()
    {
        int n = 0;
        foreach (var (key, want) in Settings.Desired)
            if (Controls.ByKey(key) is { } d && Cam.Set(d, want)) n++;
        return n;
    }

    /// <summary>Called every couple of seconds: undo changes made by other apps (or a camera reset).</summary>
    public void GuardTick()
    {
        if (!Settings.KeepApplied || FocusBusy || Settings.Desired.Count == 0) return;
        int fixedNow = 0;
        foreach (var (key, want) in Settings.Desired)
        {
            if (Controls.ByKey(key) is not { } d) continue;
            var cur = Cam.Get(d);
            if (cur == null) return; // camera not connected
            if (!want.IsSatisfiedBy(cur) && Cam.Set(d, want)) fixedNow++;
        }
        if (fixedNow > 0)
        {
            RestoredCount += fixedNow;
            Changed();
        }
    }

    // ---------------- single controls ----------------

    public void SetControl(ControlDef d, ControlValue v, bool markModified = true)
    {
        if (IsBlocked(d)) return;
        if (d == Controls.Focus && !v.Auto) _ = Cam.SetVerifiedAsync(d, v); // firmware may revert focus writes
        else Cam.Set(d, v);
        Settings.Desired[d.Key] = v;
        if (markModified && Settings.ActivePreset != null) Settings.PresetModified = true;
        SaveSoon();
        Changed();
    }

    public void SetKeepApplied(bool on)
    {
        Settings.KeepApplied = on;
        SaveSoon();
        Changed();
    }

    /// <summary>Every supported control back to the camera's default (auto where possible).</summary>
    public void ResetDefaults()
    {
        foreach (var d in Controls.All)
        {
            if (IsBlocked(d) || Cam.GetRange(d) is not { } r) continue;
            var v = new ControlValue { Value = r.Default, Auto = r.CanAuto };
            Cam.Set(d, v);
            Settings.Desired[d.Key] = v;
        }
        Settings.ActivePreset = null;
        Settings.PresetModified = false;
        SaveSoon();
        Changed();
    }

    /// <summary>Snapshot of everything the camera supports, as it is right now.</summary>
    Dictionary<string, ControlValue> Snapshot()
    {
        var snap = new Dictionary<string, ControlValue>();
        foreach (var d in Controls.All)
            if (!IsBlocked(d) && Cam.GetRange(d) != null && Cam.Get(d) is { } v)
                snap[d.Key] = v.Auto ? ControlValue.Automatic() : ControlValue.Manual(v.Value);
        return snap;
    }

    // ---------------- presets ----------------

    public IEnumerable<string> PresetNames => Settings.Presets.Keys.OrderBy(k => k, StringComparer.CurrentCulture);

    public void ApplyPreset(string name)
    {
        if (!Settings.Presets.TryGetValue(name, out var p)) return;
        Settings.Desired = new Dictionary<string, ControlValue>(p);
        Settings.ActivePreset = name;
        Settings.PresetModified = false;
        int n = ApplyDesired();
        SaveSoon();
        Changed();
        Notify?.Invoke(n > 0 ? $"已应用预设「{name}」" : $"预设「{name}」已选中，摄像头连接后会自动应用");
    }

    public bool SavePreset(string name)
    {
        var snap = Snapshot();
        if (snap.Count == 0) { Notify?.Invoke("摄像头未连接，无法保存预设"); return false; }
        Settings.Presets[name] = snap;
        Settings.Desired = new Dictionary<string, ControlValue>(snap);
        Settings.ActivePreset = name;
        Settings.PresetModified = false;
        SaveSoon();
        Changed();
        return true;
    }

    public void DeletePreset(string name)
    {
        Settings.Presets.Remove(name);
        if (Settings.ActivePreset == name) { Settings.ActivePreset = null; Settings.PresetModified = false; }
        SaveSoon();
        Changed();
    }

    // ---------------- focus ----------------

    public string FocusModeText =>
        Settings.Desired.TryGetValue(Controls.Focus.Key, out var f)
            ? (f.Auto ? "自动对焦" : $"已锁定在 {f.Value}")
            : "由摄像头自行决定";

    public void FocusAuto()
    {
        SetControl(Controls.Focus, ControlValue.Automatic());
        Notify?.Invoke("已恢复自动对焦");
    }

    /// <summary>Record a manual focus as desired and write it with read-back verification.</summary>
    async Task<bool> LockFocusAsync(int value)
    {
        var v = ControlValue.Manual(value);
        Settings.Desired[Controls.Focus.Key] = v;
        if (Settings.ActivePreset != null) Settings.PresetModified = true;
        SaveSoon();
        bool ok = await Cam.SetVerifiedAsync(Controls.Focus, v) != null;
        Changed();
        return ok;
    }

    public async void LockFocusCurrent()
    {
        if (Cam.Get(Controls.Focus) is not { } cur) { Notify?.Invoke("摄像头未连接"); return; }
        await LockFocusAsync(cur.Value);
        Notify?.Invoke($"对焦已锁定在 {cur.Value}");
    }

    public async void ApplyDistance(FocusDistance fd)
    {
        await LockFocusAsync(fd.Value);
        Notify?.Invoke($"对焦：{fd.Name}（{fd.Value}）");
    }

    public void SaveDistance(string name)
    {
        if (Cam.Get(Controls.Focus) is not { } cur) { Notify?.Invoke("摄像头未连接"); return; }
        Settings.FocusDistances.RemoveAll(x => x.Name == name);
        Settings.FocusDistances.Add(new FocusDistance { Name = name, Value = cur.Value });
        SaveSoon();
        Changed();
    }

    public void DeleteDistance(string name)
    {
        Settings.FocusDistances.RemoveAll(x => x.Name == name);
        SaveSoon();
        Changed();
    }

    /// <summary>
    /// Let the camera's ToF+contrast AF run, wait until it settles, then lock that position.
    /// From the focus tests: the AF moves 1 step every ~66 ms; up close it cycles every 2–2.5 s
    /// but holds the contrast-preferred value for ~1 s, which is what the stability window catches.
    /// </summary>
    public async Task FocusOnceAndLockAsync(string reason = "")
    {
        if (FocusBusy) return;
        var f = Controls.Focus;
        if (Cam.Get(f) is not { } start) { Notify?.Invoke("摄像头未连接"); return; }
        if (UsageKnown && !InUse && !PreviewActive && !OwnStreaming)
        {
            Notify?.Invoke("现在没有程序在使用摄像头。这个摄像头只在出画面时才会自动对焦，请先打开会议软件或“相机”，再按 Ctrl+Alt+F。");
            return;
        }

        FocusBusy = true;
        Changed();
        try
        {
            const int MinMs = 900, WindowMs = 700, IdleGiveUpMs = 1500, TimeoutMs = 5000;
            Cam.Set(f, ControlValue.Automatic());
            var sw = Stopwatch.StartNew();
            var samples = new List<(long T, int V)>();
            int changes = 0, last = start.Value;

            while (sw.ElapsedMilliseconds < TimeoutMs)
            {
                await Task.Delay(30);
                if (Cam.Get(f) is not { } g) break;
                long t = sw.ElapsedMilliseconds;
                samples.Add((t, g.Value));
                if (g.Value != last) { changes++; last = g.Value; }

                if (t < MinMs) continue;
                var win = samples.Where(s => s.T >= t - WindowMs).Select(s => s.V).ToList();
                bool stable = win.Max() - win.Min() <= 2;
                if (stable && (changes > 0 || t >= IdleGiveUpMs)) break;
            }

            long end = sw.ElapsedMilliseconds;
            var tail = samples.Where(s => s.T >= end - WindowMs).Select(s => s.V).OrderBy(v => v).ToList();
            int lockAt = tail.Count > 0 ? tail[tail.Count / 2] : last;

            await LockFocusAsync(lockAt);
            Notify?.Invoke(reason + (changes == 0
                ? $"对焦位置没有变化（已经对准），已锁定在 {lockAt}"
                : $"已对焦并锁定在 {lockAt}（用时 {end / 1000.0:0.0} 秒）"));
        }
        finally
        {
            FocusBusy = false;
            Changed();
        }
    }

    /// <summary>Our own preview window is streaming (the camera's AF runs then, too).</summary>
    public bool PreviewActive { get; set; }

    /// <summary>The virtual-camera pipeline is streaming from the camera.</summary>
    public bool OwnStreaming { get; set; }

    /// <summary>Software contrast-detect focus on a region of the picture, then lock there.</summary>
    public async Task<PointFocusResult?> FocusAtAsync(FrameSource src, RectangleF roi, IProgress<ScanPoint>? progress = null)
    {
        if (FocusBusy) return null;
        var f = Controls.Focus;
        if (Cam.Get(f) is not { } start) { Notify?.Invoke("摄像头未连接"); return null; }

        FocusBusy = true;
        Changed();
        try
        {
            var r = await PointFocus.RunAsync(p => Cam.SetVerifiedAsync(f, ControlValue.Manual(p)), src, roi, progress);
            if (r.Success) await LockFocusAsync(r.Position);
            else await Cam.SetVerifiedAsync(f, start);
            return r;
        }
        catch (Exception e)
        {
            Cam.Set(f, start);
            Notify?.Invoke("点选对焦失败：" + e.Message);
            return null;
        }
        finally
        {
            FocusBusy = false;
            Changed();
        }
    }

    public void Dispose()
    {
        if (saveDebounce.Enabled) SaveNow();
        saveDebounce.Dispose();
    }
}
