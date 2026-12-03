using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using UgreenCam.Video;

namespace UgreenCam.Ui;

/// <summary>Software picture processing for the virtual camera, with a live preview of the result.</summary>
sealed class ProcessingForm : Form
{
    readonly CamController ctl;
    readonly VideoService video;
    readonly PreviewBox view = new() { Dock = DockStyle.Fill, MinimumSize = new Size(480, 270) };
    readonly Label status = new() { AutoSize = true, Margin = new Padding(3, 7, 3, 0) };
    readonly Button installBtn = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 1, 6, 1) };
    readonly CheckBox enableBox = new() { Text = "启用虚拟摄像头", AutoSize = true, Margin = new Padding(12, 6, 3, 0) };
    readonly System.Windows.Forms.Timer tick = new() { Interval = 500 };
    readonly List<Action> refreshers = new();
    readonly object frameLock = new();
    byte[] bgra = [];
    int bw, bh, framePending;
    bool loading;

    ProcessingSettings P => ctl.Settings.Processing;

    public ProcessingForm(CamController ctl, VideoService video)
    {
        this.ctl = ctl;
        this.video = video;
        Text = "UGREEN 摄像头 — 画面处理（虚拟摄像头）";
        Icon = AppIcon.Instance;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1180, 640);
        MinimumSize = new Size(900, 520);
        StartPosition = FormStartPosition.CenterScreen;

        var top = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(6, 4, 6, 0) };
        top.Controls.AddRange([status, installBtn, enableBox]);
        installBtn.Click += async (_, _) => await InstallAsync();
        enableBox.CheckedChanged += async (_, _) =>
        {
            if (loading) return;
            ctl.Settings.VirtualCameraEnabled = enableBox.Checked;
            ctl.SaveSoon();
            await video.EnsureVcamAsync();
        };

        var side = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoScroll = true, Padding = new Padding(6, 4, 12, 4) };
        side.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        side.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        side.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        Header(side, "构图");
        Slider(side, "放大", 100, 300, () => (int)Math.Round(P.Zoom * 100), v => P.Zoom = v / 100.0, v => $"{v / 100.0:0.00}×", 100);
        Slider(side, "左右位置", -100, 100, () => (int)Math.Round(P.PanX * 100), v => P.PanX = v / 100.0, v => v == 0 ? "居中" : v < 0 ? $"左 {-v}" : $"右 {v}", 0);
        Slider(side, "上下位置", -100, 100, () => (int)Math.Round(P.PanY * 100), v => P.PanY = v / 100.0, v => v == 0 ? "居中" : v < 0 ? $"上 {-v}" : $"下 {v}", 0);
        Check(side, "镜像（左右翻转）", () => P.Mirror, v => P.Mirror = v);
        Check(side, "4K 采集（放大时更清晰，CPU 占用更高）", () => P.Capture4K, v => P.Capture4K = v);

        Header(side, "清晰度");
        Slider(side, "锐化", 0, 100, () => P.Sharpen, v => P.Sharpen = v, v => v.ToString(), 0);

        Header(side, "颜色与亮度");
        Slider(side, "亮度", -50, 50, () => P.Brightness, v => P.Brightness = v, Signed, 0);
        Slider(side, "对比度", -50, 50, () => P.Contrast, v => P.Contrast = v, Signed, 0);
        Slider(side, "饱和度", -100, 100, () => P.Saturation, v => P.Saturation = v, Signed, 0);
        Slider(side, "色温", -50, 50, () => P.Warmth, v => P.Warmth = v, v => v == 0 ? "0" : v < 0 ? $"冷 {-v}" : $"暖 {v}", 0);
        Slider(side, "色调", -50, 50, () => P.Tint, v => P.Tint = v, v => v == 0 ? "0" : v < 0 ? $"偏绿 {-v}" : $"偏品红 {v}", 0);

        var reset = new Button { Text = "全部恢复原样", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 1, 6, 1), Margin = new Padding(3, 12, 3, 3) };
        reset.Click += (_, _) =>
        {
            bool k4 = P.Capture4K;
            ctl.Settings.Processing = new ProcessingSettings { Capture4K = k4 };
            Changed();
            RefreshAll();
        };
        side.Controls.Add(reset, 0, side.RowCount++);
        side.SetColumnSpan(reset, 3);
        var hint = new Label
        {
            AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 10, 3, 3),
            Text = $"这些处理只作用于“{VirtualCamera.FriendlyName}”。在 Zoom、Teams、浏览器会议里把摄像头选成它即可；" +
                   "原来的“UGREEN Camera 4K”保持原样。硬件参数（曝光、对焦、白平衡）仍在控制面板里调，两者叠加生效。",
        };
        side.Controls.Add(hint, 0, side.RowCount++);
        side.SetColumnSpan(hint, 3);

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        split.Controls.Add(view, 0, 0);
        split.Controls.Add(side, 1, 0);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); // never wider than the window
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(top, 0, 0);
        layout.Controls.Add(split, 0, 1);
        Controls.Add(layout);

        tick.Tick += (_, _) => UpdateStatus();
        video.Changed += UpdateStatus;
        RefreshAll();
    }

    static string Signed(int v) => v > 0 ? $"+{v}" : v.ToString();

    void Changed()
    {
        if (loading) return;
        video.ProcessingChanged();
        ctl.SaveSoon();
    }

    void RefreshAll()
    {
        loading = true;
        try { foreach (var r in refreshers) r(); enableBox.Checked = ctl.Settings.VirtualCameraEnabled; }
        finally { loading = false; }
        UpdateStatus();
    }

    static void Header(TableLayoutPanel t, string text)
    {
        var l = new Label { Text = text, AutoSize = true, Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), Margin = new Padding(3, 10, 3, 2) };
        t.Controls.Add(l, 0, t.RowCount++);
        t.SetColumnSpan(l, 3);
    }

    void Slider(TableLayoutPanel t, string label, int min, int max, Func<int> get, Action<int> set, Func<int, string> fmt, int def)
    {
        var name = new Label { Text = label, AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
        var bar = new TrackBar { Minimum = min, Maximum = max, TickStyle = TickStyle.None, Dock = DockStyle.Fill, SmallChange = 1, LargeChange = Math.Max(1, (max - min) / 20) };
        var val = new Label { AutoSize = true, MinimumSize = new Size(70, 0), Margin = new Padding(3, 8, 3, 0) };
        var tip = new ToolTip();
        tip.SetToolTip(bar, "双击恢复默认");
        bar.ValueChanged += (_, _) =>
        {
            val.Text = fmt(bar.Value);
            if (loading) return;
            set(bar.Value);
            Changed();
        };
        bar.DoubleClick += (_, _) => bar.Value = def;
        refreshers.Add(() => { bar.Value = Math.Clamp(get(), min, max); val.Text = fmt(bar.Value); });
        int row = t.RowCount++;
        t.Controls.Add(name, 0, row);
        t.Controls.Add(bar, 1, row);
        t.Controls.Add(val, 2, row);
    }

    void Check(TableLayoutPanel t, string label, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { Text = label, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
        box.CheckedChanged += (_, _) => { if (loading) return; set(box.Checked); Changed(); };
        refreshers.Add(() => box.Checked = get());
        int row = t.RowCount++;
        t.Controls.Add(box, 0, row);
        t.SetColumnSpan(box, 3);
    }

    async Task InstallAsync()
    {
        bool update = VirtualCamera.IsInstalled;
        installBtn.Enabled = false;
        status.Text = "正在安装虚拟摄像头组件（请在弹出的授权窗口点“是”）…";
        bool ok;
        try { ok = await VirtualCamera.InstallAsync(); }
        catch (Exception e) { ok = false; status.Text = "安装失败：" + e.Message; }
        installBtn.Enabled = true;
        if (ok) await video.EnsureVcamAsync();
        else if (!status.Text.StartsWith("安装失败")) status.Text = "安装没有完成（可能取消了授权）。";
        UpdateStatus();
        if (ok) MessageBox.Show(this, update ? "虚拟摄像头组件已更新。" : $"安装完成。现在可以在会议软件里选择“{VirtualCamera.FriendlyName}”。",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void UpdateStatus()
    {
        if (IsDisposed) return;
        if (installBtn.Enabled)
        {
            status.Text = video.StatusText + (video.Pipeline.Running ? $"    采集 {video.Pipeline.FormatText}" : "");
        }
        bool installed = VirtualCamera.IsInstalled;
        installBtn.Visible = VirtualCamera.IsSupported && (!installed || VirtualCamera.IsOutdated);
        installBtn.Text = installed ? "更新组件…" : "安装虚拟摄像头组件…";
        enableBox.Visible = installed;
        view.Overlay = video.Pipeline.Running
            ? $"处理后效果  {video.Pipeline.Fps:0} fps  {video.Pipeline.ProcessMs:0.0} ms/帧"
            : video.Pipeline.Error is { } e ? "无法打开摄像头：" + e : "正在打开摄像头…";
        view.Invalidate();
    }

    // ---- preview frames (worker thread → UI) ----

    void OnProcessed(Nv12 f)
    {
        lock (frameLock)
        {
            int need = f.Width / 2 * (f.Height / 2) * 4;
            if (bgra.Length != need) bgra = new byte[need];
            FrameProcessor.ToBgraHalf(f, bgra, out bw, out bh);
        }
        if (Interlocked.Exchange(ref framePending, 1) == 1) return;
        try { BeginInvoke(() => { try { lock (frameLock) view.SetFrame(bgra, bw, bh); view.Invalidate(); } finally { framePending = 0; } }); }
        catch { framePending = 0; }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        video.Pipeline.Processed += OnProcessed;
        video.AddPreviewUser();
        tick.Start();
        UpdateStatus();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        tick.Stop();
        video.Changed -= UpdateStatus;
        video.Pipeline.Processed -= OnProcessed;
        video.RemovePreviewUser();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { tick.Dispose(); view.Dispose(); }
        base.Dispose(disposing);
    }

    sealed class PreviewBox : Control
    {
        Bitmap? frame;
        public string Overlay = "";

        public PreviewBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
        }

        public unsafe void SetFrame(byte[] bgra, int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            if (frame == null || frame.Width != w || frame.Height != h)
            {
                frame?.Dispose();
                frame = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            }
            var data = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                fixed (byte* p = bgra)
                    for (int y = 0; y < h; y++)
                        Buffer.MemoryCopy(p + y * w * 4, (byte*)data.Scan0 + y * data.Stride, data.Stride, w * 4);
            }
            finally { frame.UnlockBits(data); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.Black);
            var vr = ClientRectangle;
            if (frame != null)
            {
                float scale = Math.Min((float)Width / frame.Width, (float)Height / frame.Height);
                var r = new RectangleF((Width - frame.Width * scale) / 2, (Height - frame.Height * scale) / 2, frame.Width * scale, frame.Height * scale);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(frame, r);
                vr = Rectangle.Round(r);
            }
            using var bg = new SolidBrush(Color.FromArgb(150, 0, 0, 0));
            var size = TextRenderer.MeasureText(Overlay, Font);
            g.FillRectangle(bg, vr.X + 8, vr.Y + 8, size.Width + 12, size.Height + 8);
            TextRenderer.DrawText(g, Overlay, Font, new Point(vr.X + 14, vr.Y + 12), Color.White);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) frame?.Dispose();
            base.Dispose(disposing);
        }
    }
}
