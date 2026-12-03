using UgreenCam.Camera;
using UgreenCam.Ui;
using UgreenCam.Video;

namespace UgreenCam;

/// <summary>The tray icon and its menu; owns everything else.</summary>
sealed class TrayApp : ApplicationContext
{
    const int HkFocusOnce = 1, HkLock = 2, HkAuto = 3, HkPreview = 4, HkProcessing = 5;

    readonly AppSettings settings;
    readonly CameraService cam;
    readonly CamController ctl;
    readonly NotifyIcon icon;
    readonly ContextMenuStrip menu = new();
    readonly MessageWindow msg = new();
    readonly System.Windows.Forms.Timer guard = new() { Interval = GuardIdleMs };
    readonly System.Windows.Forms.Timer replugDebounce = new() { Interval = 1500 };
    readonly SensorActivityMonitor activity;
    readonly VideoService video;
    ControlPanelForm? panel;
    bool cameraPresent;

    // Check often while an app streams (they tend to reset controls on open), rarely when idle.
    const int GuardActiveMs = 1000, GuardIdleMs = 5000;

    public TrayApp(bool startHidden)
    {
        settings = AppSettings.Load();
        cam = new CameraService(settings.DeviceName);
        ctl = new CamController(cam, settings);
        ctl.VirtualCameraName = VirtualCamera.FriendlyName;
        video = new VideoService(ctl);
        video.Changed += UpdateTrayState;

        icon = new NotifyIcon { Icon = AppIcon.Instance, Text = "UGREEN 摄像头", Visible = true, ContextMenuStrip = menu };
        menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        icon.DoubleClick += (_, _) => ShowPanel();
        BuildMenu();

        ctl.Notify += m => { AppLog.Write("notify: " + m); icon.ShowBalloonTip(2500, "UGREEN 摄像头", m, ToolTipIcon.Info); };
        AppLog.Write($"started v{Application.ProductVersion}");
        ctl.StateChanged += UpdateTrayState;

        // Global hotkeys
        msg.Hotkey += OnHotkey;
        var failed = new List<string>();
        if (!msg.RegisterCtrlAlt(HkFocusOnce, Keys.F)) failed.Add("Ctrl+Alt+F");
        if (!msg.RegisterCtrlAlt(HkLock, Keys.L)) failed.Add("Ctrl+Alt+L");
        if (!msg.RegisterCtrlAlt(HkAuto, Keys.U)) failed.Add("Ctrl+Alt+U");
        if (!msg.RegisterCtrlAlt(HkPreview, Keys.P)) failed.Add("Ctrl+Alt+P");
        if (!msg.RegisterCtrlAlt(HkProcessing, Keys.V)) failed.Add("Ctrl+Alt+V");

        // Camera plugged in again → it boots with factory values, so push ours back.
        // DBT_DEVNODES_CHANGED fires for any USB device, so only act when our camera (re)appears.
        cameraPresent = IsCameraPresent();
        msg.DeviceChange += () => { replugDebounce.Stop(); replugDebounce.Start(); };
        replugDebounce.Tick += (_, _) =>
        {
            replugDebounce.Stop();
            bool present = IsCameraPresent();
            if (present && !cameraPresent)
            {
                cam.Reset();
                ctl.ApplyDesired();
            }
            cameraPresent = present;
            UpdateTrayState();
        };

        // Which apps use the camera (Windows 10 2004+).
        activity = new SensorActivityMonitor();
        activity.Changed += ctl.OnActivity;
        ctl.UsageKnown = activity.Start();

        guard.Tick += (_, _) => ctl.GuardTick();
        guard.Start();

        ctl.ApplyDesired();
        UpdateTrayState();

        if (failed.Count > 0)
            icon.ShowBalloonTip(4000, "UGREEN 摄像头", $"快捷键 {string.Join("、", failed)} 被其它程序占用，暂不可用。", ToolTipIcon.Warning);
        if (!startHidden) ShowPanel();
        _ = StartVideoAsync();
    }

    async Task StartVideoAsync()
    {
        await video.StartAsync();
        if (!VirtualCamera.IsSupported) return;
        if (!VirtualCamera.IsInstalled && settings.VirtualCameraEnabled)
            icon.ShowBalloonTip(5000, "UGREEN 摄像头", "虚拟摄像头组件还没有安装：右键托盘图标 → 虚拟摄像头 → 安装。", ToolTipIcon.Info);
        else if (VirtualCamera.IsOutdated)
            icon.ShowBalloonTip(5000, "UGREEN 摄像头", "虚拟摄像头组件有新版本：右键托盘图标 → 虚拟摄像头 → 更新组件。", ToolTipIcon.Info);
        else if (video.VcamError != null)
            icon.ShowBalloonTip(5000, "UGREEN 摄像头", "虚拟摄像头启动失败：" + video.VcamError, ToolTipIcon.Warning);
    }

    ProcessingForm? processing;

    void ShowProcessing()
    {
        if (processing == null || processing.IsDisposed) processing = new ProcessingForm(ctl, video);
        processing.Show();
        if (processing.WindowState == FormWindowState.Minimized) processing.WindowState = FormWindowState.Normal;
        processing.Activate();
    }

    async Task InstallVcamAsync(bool uninstall)
    {
        bool ok = await VirtualCamera.InstallAsync(uninstall);
        if (ok) await video.EnsureVcamAsync();
        icon.ShowBalloonTip(3000, "UGREEN 摄像头",
            ok ? (uninstall ? "虚拟摄像头组件已卸载。" : $"虚拟摄像头已就绪：在会议软件里选择“{VirtualCamera.FriendlyName}”。")
               : "没有完成（可能取消了管理员授权）。", ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    void OnHotkey(int id)
    {
        switch (id)
        {
            case HkFocusOnce: _ = ctl.FocusOnceAndLockAsync(); break;
            case HkLock: ctl.LockFocusCurrent(); break;
            case HkAuto: ctl.FocusAuto(); break;
            case HkPreview: ShowPreview(); break;
            case HkProcessing: ShowProcessing(); break;
        }
    }

    PreviewForm? preview;

    void ShowPreview()
    {
        if (preview == null || preview.IsDisposed) preview = new PreviewForm(ctl);
        preview.Show();
        if (preview.WindowState == FormWindowState.Minimized) preview.WindowState = FormWindowState.Normal;
        preview.Activate();
    }

    bool IsCameraPresent()
    {
        try { return CameraDevice.ListNames().Contains(settings.DeviceName, StringComparer.OrdinalIgnoreCase); }
        catch { return false; }
    }

    void UpdateTrayState()
    {
        icon.Icon = ctl.FocusBusy ? AppIcon.Busy : AppIcon.Instance;
        int interval = ctl.InUse ? GuardActiveMs : GuardIdleMs;
        if (guard.Interval != interval) guard.Interval = interval;
        var preset = settings.ActivePreset is { } p ? $"预设：{p}{(settings.PresetModified ? "*" : "")}" : "无预设";
        var usage = ctl.UsageText is { Length: > 0 } u ? u + "\n" : "";
        var text = $"UGREEN 摄像头\n{usage}{ctl.FocusModeText}\n{preset}";
        icon.Text = text.Length > 127 ? text[..127] : text; // NotifyIcon limit
    }

    void BuildMenu()
    {
        menu.Items.Clear();
        bool connected = cam.IsConnected;
        menu.Items.Add(new ToolStripMenuItem($"{settings.DeviceName} — {(connected ? "已连接" : "未连接")}") { Enabled = false });
        if (connected && ctl.UsageText.Length > 0) menu.Items.Add(new ToolStripMenuItem(ctl.UsageText) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        // Focus
        var focus = new ToolStripMenuItem($"对焦（{ctl.FocusModeText}）");
        focus.DropDownItems.Add(Item("预览，点哪里对焦哪里…", (_, _) => ShowPreview(), "Ctrl+Alt+P"));
        focus.DropDownItems.Add(new ToolStripSeparator());
        focus.DropDownItems.Add(Item("对焦一次并锁定", (_, _) => _ = ctl.FocusOnceAndLockAsync(), "Ctrl+Alt+F", enabled: !ctl.FocusBusy));
        focus.DropDownItems.Add(Item("锁定当前位置", (_, _) => ctl.LockFocusCurrent(), "Ctrl+Alt+L"));
        bool focusAuto = settings.Desired.TryGetValue(Controls.Focus.Key, out var fv) && fv.Auto;
        focus.DropDownItems.Add(Item("自动对焦", (_, _) => ctl.FocusAuto(), "Ctrl+Alt+U", check: focusAuto));
        if (ctl.UsageKnown)
        {
            focus.DropDownItems.Add(new ToolStripSeparator());
            focus.DropDownItems.Add(Item("会议软件打开摄像头时，自动对焦并锁定", (_, _) => ctl.SetAutoFocusOnStart(!settings.AutoFocusOnStart),
                check: settings.AutoFocusOnStart));
        }
        if (settings.FocusDistances.Count > 0)
        {
            focus.DropDownItems.Add(new ToolStripSeparator());
            foreach (var d in settings.FocusDistances)
            {
                bool on = fv is { Auto: false } && fv.Value == d.Value;
                focus.DropDownItems.Add(Item($"{d.Name}（{d.Value}）", (_, _) => ctl.ApplyDistance(d), check: on));
            }
        }
        menu.Items.Add(focus);

        // Virtual camera + software processing
        var vc = new ToolStripMenuItem("虚拟摄像头 / 画面处理");
        vc.DropDownItems.Add(new ToolStripMenuItem(video.StatusText) { Enabled = false });
        vc.DropDownItems.Add(new ToolStripSeparator());
        vc.DropDownItems.Add(Item("画面处理（裁切、锐化、调色）…", (_, _) => ShowProcessing(), "Ctrl+Alt+V"));
        if (VirtualCamera.IsSupported)
        {
            bool installed = VirtualCamera.IsInstalled;
            if (installed)
            {
                vc.DropDownItems.Add(Item("启用虚拟摄像头", async (_, _) =>
                {
                    settings.VirtualCameraEnabled = !settings.VirtualCameraEnabled;
                    ctl.SaveSoon();
                    await video.EnsureVcamAsync();
                }, check: settings.VirtualCameraEnabled));
                if (VirtualCamera.IsOutdated) vc.DropDownItems.Add(Item("更新虚拟摄像头组件…（需要管理员授权）", async (_, _) => await InstallVcamAsync(false)));
                vc.DropDownItems.Add(Item("卸载虚拟摄像头组件…", async (_, _) => await InstallVcamAsync(true)));
            }
            else vc.DropDownItems.Add(Item("安装虚拟摄像头组件…（需要管理员授权）", async (_, _) => await InstallVcamAsync(false)));
        }
        menu.Items.Add(vc);

        // Presets
        var presets = new ToolStripMenuItem("预设");
        foreach (var name in ctl.PresetNames)
            presets.DropDownItems.Add(Item(name, (_, _) => ctl.ApplyPreset(name), check: name == settings.ActivePreset));
        if (presets.DropDownItems.Count == 0)
            presets.DropDownItems.Add(new ToolStripMenuItem("（还没有预设，请在控制面板里保存）") { Enabled = false });
        menu.Items.Add(presets);

        menu.Items.Add(Item("保持参数（被其它程序改动后自动恢复）", (_, _) => ctl.SetKeepApplied(!settings.KeepApplied), check: settings.KeepApplied));
        menu.Items.Add(new ToolStripSeparator());

        var open = Item("打开控制面板…", (_, _) => ShowPanel());
        open.Font = new Font(open.Font, FontStyle.Bold);
        menu.Items.Add(open);
        menu.Items.Add(Item("开机自动启动", (_, _) => ToggleAutostart(), check: SafeAutostart()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("退出", (_, _) => ExitThread()));
    }

    static ToolStripMenuItem Item(string text, EventHandler onClick, string? keys = null, bool check = false, bool enabled = true)
    {
        var i = new ToolStripMenuItem(text, null, onClick) { Checked = check, Enabled = enabled };
        if (keys != null) i.ShortcutKeyDisplayString = keys;
        return i;
    }

    static bool SafeAutostart() { try { return Autostart.Enabled; } catch { return false; } }

    void ToggleAutostart()
    {
        try { Autostart.Enabled = !Autostart.Enabled; }
        catch (Exception e) { icon.ShowBalloonTip(3000, "UGREEN 摄像头", "设置开机启动失败：" + e.Message, ToolTipIcon.Error); }
    }

    void ShowPanel()
    {
        if (panel == null || panel.IsDisposed) panel = new ControlPanelForm(ctl, ShowPreview, ShowProcessing);
        panel.Show();
        if (panel.WindowState == FormWindowState.Minimized) panel.WindowState = FormWindowState.Normal;
        panel.Activate();
    }

    protected override void ExitThreadCore()
    {
        guard.Stop();
        replugDebounce.Stop();
        activity.Dispose();
        icon.Visible = false;
        panel?.CloseForExit();
        if (preview is { IsDisposed: false }) preview.Close();
        if (processing is { IsDisposed: false }) processing.Close();
        video.Dispose();
        msg.Dispose();
        ctl.Dispose();
        cam.Dispose();
        icon.Dispose();
        base.ExitThreadCore();
    }
}
