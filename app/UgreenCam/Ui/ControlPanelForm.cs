using UgreenCam.Camera;
using CamControls = UgreenCam.Camera.Controls;

namespace UgreenCam.Ui;

/// <summary>Sliders for every hardware control, presets, and focus actions.</summary>
sealed class ControlPanelForm : Form
{
    sealed class Row
    {
        public required ControlDef Def;
        public required ControlRange Range;
        public CheckBox? Auto;
        public required TrackBar Bar;
        public required NumericUpDown Num;
        public required Label Desc;
        public DateTime LastUserEdit;
        public bool Blocked;
    }

    readonly ToolTip tip = new();

    readonly CamController ctl;
    readonly CameraService cam;
    readonly AppSettings s;
    readonly List<Row> rows = new();

    readonly ComboBox deviceBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly Label deviceStatus = Lbl("");
    readonly Label usageStatus = Lbl("");
    readonly CheckBox autoFocusBox = new() { Text = "会议软件打开摄像头时，自动对焦并锁定", AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
    readonly ComboBox presetBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    readonly Label presetStatus = Lbl("");
    readonly CheckBox keepBox = new() { Text = "保持参数（被其它程序改动后自动恢复）", AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
    readonly TableLayoutPanel table = new() { ColumnCount = 6, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    readonly Label focusStatus = Lbl("");
    readonly Button focusOnceBtn;
    readonly ComboBox distanceBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly Label footer = Lbl("");
    readonly System.Windows.Forms.Timer refresh = new() { Interval = 300 };
    bool updating;
    bool exiting;

    public ControlPanelForm(CamController ctl, Action openPreview, Action openProcessing)
    {
        this.ctl = ctl;
        cam = ctl.Cam;
        s = ctl.Settings;

        Text = "UGREEN 摄像头 — 控制面板";
        Icon = AppIcon.Instance;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12) };
        Controls.Add(root);

        // Device
        deviceBox.SelectionChangeCommitted += (_, _) =>
        {
            if (deviceBox.SelectedItem is string name) { ctl.ChangeDevice(name); BuildRows(); }
        };
        root.Controls.Add(Flow(Lbl("摄像头", 60), deviceBox, Btn("刷新", (_, _) => { cam.Reset(); LoadDevices(); BuildRows(); }), deviceStatus, usageStatus));

        // Presets
        keepBox.Checked = s.KeepApplied;
        keepBox.CheckedChanged += (_, _) => { if (!updating) ctl.SetKeepApplied(keepBox.Checked); };
        root.Controls.Add(Flow(Lbl("预设", 60), presetBox,
            Btn("应用", (_, _) => { if (presetBox.SelectedItem is string n) ctl.ApplyPreset(n); }),
            Btn("保存为…", (_, _) => SavePresetAs()),
            Btn("删除", (_, _) => DeletePreset()),
            presetStatus));
        root.Controls.Add(Flow(Lbl("", 60), keepBox));

        // Image controls
        root.Controls.Add(Header("硬件参数（直接写入摄像头，所有程序都会生效）"));
        root.Controls.Add(table);
        root.Controls.Add(Hint("拖动滑块会自动切换到手动；勾选“自动”交给摄像头自己调。白平衡是摄像头自己的 0–64 刻度（不是色温）。\n" +
                               "* 锐度：写入会让这个摄像头断开重启，已禁用（第二版用软件锐化代替）。"));

        // Focus
        root.Controls.Add(Header("对焦"));
        focusOnceBtn = Btn("对焦一次并锁定  Ctrl+Alt+F", (_, _) => _ = ctl.FocusOnceAndLockAsync());
        root.Controls.Add(Flow(Btn("预览，点哪里对焦哪里…  Ctrl+Alt+P", (_, _) => openPreview()),
                               Btn("画面处理 / 虚拟摄像头…  Ctrl+Alt+V", (_, _) => openProcessing())));
        root.Controls.Add(Flow(focusOnceBtn,
            Btn("锁定当前位置  Ctrl+Alt+L", (_, _) => ctl.LockFocusCurrent()),
            Btn("自动对焦  Ctrl+Alt+U", (_, _) => ctl.FocusAuto()),
            focusStatus));
        root.Controls.Add(Flow(Lbl("距离预设", 60), distanceBox,
            Btn("应用", (_, _) => { if (SelectedDistance() is { } d) ctl.ApplyDistance(d); }),
            Btn("把当前位置存为…", (_, _) => SaveDistance()),
            Btn("删除", (_, _) => { if (SelectedDistance() is { } d) ctl.DeleteDistance(d.Name); })));
        autoFocusBox.CheckedChanged += (_, _) => { if (!updating) ctl.SetAutoFocusOnStart(autoFocusBox.Checked); };
        if (ctl.UsageKnown) root.Controls.Add(Flow(Lbl("", 60), autoFocusBox));
        root.Controls.Add(Hint("这个摄像头只看画面中央对焦；人离镜头很近时自动对焦会来回“呼吸”，用“对焦一次并锁定”最稳。"));

        // Footer
        root.Controls.Add(Flow(Btn("全部恢复默认", (_, _) => ResetAll()), footer));

        ctl.StateChanged += RefreshMeta;
        refresh.Tick += (_, _) => RefreshValues();

        LoadDevices();
        BuildRows();
        RefreshMeta();
    }

    // ---------------- layout helpers ----------------

    static Label Lbl(string text, int width = 0) => new()
    {
        Text = text,
        AutoSize = width == 0,
        Width = width == 0 ? 0 : width,
        Margin = new Padding(3, 7, 3, 0),
    };

    static Label Header(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
        Margin = new Padding(0, 12, 0, 4),
    };

    static Label Hint(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(820, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(3, 2, 3, 4),
    };

    static Button Btn(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 1, 6, 1) };
        b.Click += onClick;
        return b;
    }

    static FlowLayoutPanel Flow(params Control[] cs)
    {
        var f = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
        f.Controls.AddRange(cs);
        return f;
    }

    // ---------------- devices & rows ----------------

    void LoadDevices()
    {
        List<string> names;
        try { names = CameraDevice.ListNames(); } catch { names = new(); }
        if (!names.Contains(s.DeviceName)) names.Insert(0, s.DeviceName);
        deviceBox.Items.Clear();
        deviceBox.Items.AddRange(names.Cast<object>().ToArray());
        deviceBox.SelectedItem = s.DeviceName;
    }

    void BuildRows()
    {
        table.SuspendLayout();
        foreach (Control c in table.Controls.Cast<Control>().ToList()) c.Dispose();
        table.Controls.Clear();
        table.RowCount = 0;
        rows.Clear();

        int r = 0;
        foreach (var def in CamControls.All)
        {
            if (cam.GetRange(def) is not { } range) continue;

            var bar = new TrackBar
            {
                Minimum = range.Min,
                Maximum = range.Max,
                SmallChange = range.Step,
                LargeChange = Math.Max(range.Step, (range.Max - range.Min) / 10),
                TickStyle = TickStyle.None,
                AutoSize = false,
                Width = 320,
                Height = 28,
            };
            var num = new NumericUpDown { Minimum = range.Min, Maximum = range.Max, Increment = range.Step, Width = 70, Margin = new Padding(3, 4, 3, 0) };
            var row = new Row
            {
                Def = def,
                Range = range,
                Bar = bar,
                Num = num,
                Desc = Lbl("", 110),
                Auto = range.CanAuto ? new CheckBox { Text = "自动", AutoSize = true, Margin = new Padding(3, 6, 3, 0) } : null,
            };
            rows.Add(row);

            bar.ValueChanged += (_, _) => { if (!updating) OnUserValue(row, bar.Value); };
            num.ValueChanged += (_, _) => { if (!updating) OnUserValue(row, (int)num.Value); };
            if (row.Auto != null)
                row.Auto.CheckedChanged += (_, _) =>
                {
                    if (updating) return;
                    row.LastUserEdit = DateTime.Now;
                    ctl.SetControl(def, row.Auto.Checked ? ControlValue.Automatic() : ControlValue.Manual(bar.Value));
                };
            var reset = Btn("默认", (_, _) =>
            {
                row.LastUserEdit = DateTime.MinValue;
                ctl.SetControl(def, new ControlValue { Value = range.Default, Auto = range.CanAuto });
                RefreshValues();
            });

            if (ctl.IsBlocked(def))
            {
                // Writing it reboots this camera's firmware; show the value read-only.
                bar.Enabled = num.Enabled = reset.Enabled = false;
                if (row.Auto != null) row.Auto.Enabled = false;
                row.Blocked = true;
                row.Desc.Text = "已禁用*";
                row.Desc.ForeColor = Color.Firebrick;
                tip.SetToolTip(row.Desc, "写入这个参数会让摄像头断开并重启，所以已禁用。第二版会用软件锐化代替。");
            }

            table.Controls.Add(Lbl(def.Label), 0, r); // auto-size: a fixed width clipped "背光补偿"/"数码变焦" at high DPI
            table.Controls.Add(row.Auto ?? (Control)Lbl("", 50), 1, r);
            table.Controls.Add(bar, 2, r);
            table.Controls.Add(num, 3, r);
            table.Controls.Add(row.Desc, 4, r);
            table.Controls.Add(reset, 5, r);
            r++;
        }
        table.RowCount = r;
        if (r == 0) table.Controls.Add(Lbl("摄像头未连接，或不支持任何可调参数。插上后点“刷新”。"), 0, 0);
        table.ResumeLayout();
        RefreshValues();
    }

    void OnUserValue(Row row, int v)
    {
        row.LastUserEdit = DateTime.Now;
        updating = true;
        try
        {
            if (row.Bar.Value != v) row.Bar.Value = v;
            if ((int)row.Num.Value != v) row.Num.Value = v;
            if (row.Auto != null) row.Auto.Checked = false; // moving a slider means manual
            row.Desc.Text = CamControls.Describe(row.Def, v);
        }
        finally { updating = false; }
        ctl.SetControl(row.Def, ControlValue.Manual(v));
    }

    /// <summary>Poll the camera so auto-controlled values (exposure, focus, WB) move live.</summary>
    void RefreshValues()
    {
        bool connected = false;
        updating = true;
        try
        {
            foreach (var row in rows)
            {
                if ((DateTime.Now - row.LastUserEdit).TotalSeconds < 1.0) { connected = true; continue; }
                if (cam.Get(row.Def) is not { } v) continue;
                connected = true;
                int val = Math.Clamp(v.Value, row.Range.Min, row.Range.Max);
                if (row.Bar.Value != val) row.Bar.Value = val;
                if ((int)row.Num.Value != val) row.Num.Value = val;
                if (row.Auto != null && row.Auto.Checked != v.Auto) row.Auto.Checked = v.Auto;
                if (!row.Blocked) row.Desc.Text = CamControls.Describe(row.Def, val);
            }
        }
        finally { updating = false; }
        deviceStatus.Text = connected ? "● 已连接" : "○ 未连接";
        deviceStatus.ForeColor = connected ? Color.SeaGreen : Color.Firebrick;
    }

    // ---------------- presets / distances ----------------

    void RefreshMeta()
    {
        if (IsDisposed) return;
        updating = true;
        try
        {
            var names = ctl.PresetNames.ToList();
            presetBox.Items.Clear();
            presetBox.Items.AddRange(names.Cast<object>().ToArray());
            if (s.ActivePreset != null && names.Contains(s.ActivePreset)) presetBox.SelectedItem = s.ActivePreset;
            presetStatus.Text = s.ActivePreset == null ? "当前：未使用预设"
                : $"当前：{s.ActivePreset}{(s.PresetModified ? "（已修改，未保存）" : "")}";

            var prevDistance = SelectedDistance()?.Name;
            distanceBox.Items.Clear();
            foreach (var d in s.FocusDistances) distanceBox.Items.Add($"{d.Name}（{d.Value}）");
            int idx = s.FocusDistances.FindIndex(d => d.Name == prevDistance);
            if (idx >= 0) distanceBox.SelectedIndex = idx;
            else if (distanceBox.Items.Count > 0) distanceBox.SelectedIndex = 0;

            keepBox.Checked = s.KeepApplied;
            autoFocusBox.Checked = s.AutoFocusOnStart;
            usageStatus.Text = ctl.UsageText;
            usageStatus.ForeColor = ctl.InUse ? Color.DarkOrange : SystemColors.GrayText;
            focusStatus.Text = ctl.FocusBusy ? "正在对焦…" : "当前：" + ctl.FocusModeText;
            focusOnceBtn.Enabled = !ctl.FocusBusy;
            footer.Text = s.KeepApplied ? $"保持参数：已自动恢复 {ctl.RestoredCount} 次" : "保持参数：关闭";
        }
        finally { updating = false; }
    }

    FocusDistance? SelectedDistance()
    {
        int i = distanceBox.SelectedIndex;
        return i >= 0 && i < s.FocusDistances.Count ? s.FocusDistances[i] : null;
    }

    void SavePresetAs()
    {
        var name = InputBox.Show(this, "保存预设", "预设名称（例如：会议、拍文件、夜间）：", s.ActivePreset ?? "");
        if (name == null) return;
        if (s.Presets.ContainsKey(name) &&
            MessageBox.Show(this, $"预设「{name}」已存在，要覆盖吗？", "保存预设", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        ctl.SavePreset(name);
    }

    void DeletePreset()
    {
        if (presetBox.SelectedItem is not string name) return;
        if (MessageBox.Show(this, $"删除预设「{name}」？", "删除预设", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            ctl.DeletePreset(name);
    }

    void SaveDistance()
    {
        int cur = cam.Get(CamControls.Focus)?.Value ?? -1;
        if (cur < 0) { MessageBox.Show(this, "摄像头未连接。", "距离预设"); return; }
        var name = InputBox.Show(this, "距离预设", $"当前对焦位置是 {cur}。给它起个名字（例如：拍文件 约25cm）：");
        if (name != null) ctl.SaveDistance(name);
    }

    void ResetAll()
    {
        if (MessageBox.Show(this, "把所有参数恢复为摄像头默认值（曝光、对焦、白平衡为自动）？", "恢复默认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var r in rows) r.LastUserEdit = DateTime.MinValue;
        ctl.ResetDefaults();
        RefreshValues();
    }

    // ---------------- lifecycle ----------------

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) { RefreshValues(); RefreshMeta(); refresh.Start(); }
        else refresh.Stop();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window just hides it; the app keeps running in the tray.
        if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        base.OnFormClosing(e);
    }

    public void CloseForExit()
    {
        exiting = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ctl.StateChanged -= RefreshMeta;
            refresh.Dispose();
        }
        base.Dispose(disposing);
    }
}
