using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using UgreenCam.Camera;
using UgreenCam.Focus;
using CamControls = UgreenCam.Camera.Controls;

namespace UgreenCam.Ui;

/// <summary>Live preview; click anywhere to focus on that spot (software contrast-detect AF).</summary>
sealed class PreviewForm : Form
{
    const int IdleCloseSeconds = 60;

    readonly CamController ctl;
    readonly FrameSource src = new(1280, 720);
    readonly VideoView view = new() { Dock = DockStyle.Fill };
    readonly Label banner = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 5, 8, 5), Visible = false,
        BackColor = Color.FromArgb(255, 244, 206), ForeColor = Color.FromArgb(120, 80, 0),
    };
    readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4) };
    readonly ComboBox roiSize = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90, Margin = new Padding(3, 5, 3, 0) };
    readonly System.Windows.Forms.Timer tick = new() { Interval = 500 };
    DateTime lastInteraction = DateTime.Now;
    int framePending;
    int frames;

    public PreviewForm(CamController ctl)
    {
        this.ctl = ctl;
        Text = "UGREEN 摄像头 — 预览与点选对焦";
        Icon = AppIcon.Instance;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1000, 660);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        roiSize.Items.AddRange(["小区域", "中区域", "大区域"]);
        roiSize.SelectedIndex = 1;

        var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Padding = new Padding(4) };
        bar.Controls.AddRange([
            Btn("中央对焦", (_, _) => _ = FocusAt(new PointF(0.5f, 0.5f))),
            Btn("摄像头自带对焦并锁定  Ctrl+Alt+F", (_, _) => _ = ctl.FocusOnceAndLockAsync()),
            Btn("恢复自动对焦", (_, _) => ctl.FocusAuto()),
            new Label { Text = "对焦范围", AutoSize = true, Margin = new Padding(12, 8, 0, 0) },
            roiSize,
            new Label { Text = "提示：直接点击画面中想看清的地方", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(12, 8, 0, 0) },
        ]);

        // One column sized to the window (the default column style is AutoSize, which let the long
        // hint/banner text widen the layout past the window edge).
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(banner, 0, 1);
        layout.Controls.Add(view, 0, 2);
        layout.Controls.Add(status, 0, 3);
        Controls.Add(layout);

        // Wrap long text at the window width instead of growing.
        void FitText()
        {
            int w = Math.Max(200, layout.ClientSize.Width - 8);
            banner.MaximumSize = new Size(w, 0);
            status.MaximumSize = new Size(w, 0);
        }
        layout.Resize += (_, _) => FitText();
        FitText();

        view.Clicked += p => _ = FocusAt(p);
        view.MouseMove += (_, _) => lastInteraction = DateTime.Now;
        src.FrameArrived += OnFrame;
        tick.Tick += (_, _) => OnTick();
        ctl.StateChanged += OnStateChanged;
    }

    static Button Btn(string text, EventHandler h)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 1, 6, 1) };
        b.Click += h;
        return b;
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        status.Text = "正在打开摄像头…";
        if (await src.StartAsync(ctl.Settings.DeviceName))
        {
            ctl.PreviewActive = true;
            status.Text = "点击画面任意位置，对焦到那里并锁定。";
        }
        else status.Text = "无法打开摄像头：" + src.Error;
        lastInteraction = DateTime.Now;
        tick.Start();
        OnTick();
    }

    // ---------------- frames ----------------

    void OnFrame(FrameInfo fi)
    {
        Interlocked.Increment(ref frames);
        if (Interlocked.Exchange(ref framePending, 1) == 1) return; // UI still busy with the previous one
        if (!IsHandleCreated || IsDisposed) { framePending = 0; return; }
        try { BeginInvoke(ShowLatestFrame); } catch { framePending = 0; }
    }

    void ShowLatestFrame()
    {
        try
        {
            if (IsDisposed) return;
            src.WithLatest((pixels, f) =>
            {
                view.CopyFrame(pixels, f);
                if (view.Roi is { } roi) view.LiveScore = Sharpness.Measure(pixels, f, roi);
                return true;
            });
            view.Invalidate();
        }
        finally { framePending = 0; }
    }

    // ---------------- focus ----------------

    RectangleF RoiAround(PointF p)
    {
        float size = roiSize.SelectedIndex switch { 0 => 0.10f, 2 => 0.26f, _ => 0.16f };
        float w = size, h = size * 16f / 9f; // square on screen
        float x = Math.Clamp(p.X - w / 2, 0, 1 - w), y = Math.Clamp(p.Y - h / 2, 0, 1 - h);
        return new RectangleF(x, y, w, h);
    }

    async Task FocusAt(PointF p)
    {
        lastInteraction = DateTime.Now;
        if (ctl.FocusBusy) { status.Text = "正在对焦，请稍候…"; return; }
        if (!src.Running) { status.Text = "预览没有画面，无法点选对焦。"; return; }
        var roi = RoiAround(p);
        view.Roi = roi;
        view.Scan.Clear();
        view.Invalidate();
        status.Text = "正在扫描对焦…（请保持画面不动）";
        var progress = new Progress<ScanPoint>(pt => { view.Scan.Add(pt); view.Invalidate(); });
        var r = await ctl.FocusAtAsync(src, roi, progress);
        if (IsDisposed) return;
        status.Text = r?.Message ?? status.Text;
        view.ResultPosition = r is { Success: true } ? r.Position : null;
        lastInteraction = DateTime.Now;
        view.Invalidate();
    }

    // ---------------- status / idle close ----------------

    void OnStateChanged() { if (!IsDisposed) OnTick(); }

    void OnTick()
    {
        if (IsDisposed) return;
        var fv = ctl.Cam.Get(CamControls.Focus);
        view.Overlay = fv == null ? "摄像头未连接"
            : $"对焦 {fv.Value}{(fv.Auto ? "（自动）" : "（锁定）")}    {(ctl.FocusBusy ? "正在对焦…" : "")}";
        int fps = Interlocked.Exchange(ref frames, 0) * 1000 / tick.Interval;
        view.Fps = fps;

        bool alone = src.Running && !ctl.InUse;
        int left = IdleCloseSeconds - (int)(DateTime.Now - lastInteraction).TotalSeconds;
        if (alone && !ctl.FocusBusy)
        {
            banner.Text = $"预览正在单独使用摄像头：此时 OBS、部分 Zoom 版本等软件可能打不开摄像头。" +
                          $"{Math.Max(left, 0)} 秒无操作后自动关闭预览。（Teams、浏览器会议、Windows 相机不受影响）";
            banner.Visible = true;
            if (left <= 0) { Close(); return; }
        }
        else
        {
            banner.Visible = false;
            if (!alone) lastInteraction = DateTime.Now;
        }
        view.Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        lastInteraction = DateTime.Now;
        if (e.KeyCode == Keys.Escape) Close();
        base.OnKeyDown(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        tick.Stop();
        ctl.StateChanged -= OnStateChanged;
        src.FrameArrived -= OnFrame;
        ctl.PreviewActive = false;
        _ = src.StopAsync();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { tick.Dispose(); view.Dispose(); }
        base.Dispose(disposing);
    }

    /// <summary>Letterboxed video with ROI box, overlay text and the focus-scan curve.</summary>
    sealed class VideoView : Control
    {
        Bitmap? frame;
        public RectangleF? Roi;
        public double LiveScore;
        public string Overlay = "";
        public int Fps;
        public int? ResultPosition;
        public readonly List<ScanPoint> Scan = new();
        public event Action<PointF>? Clicked;

        public VideoView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
            Cursor = Cursors.Cross;
        }

        public unsafe void CopyFrame(ReadOnlySpan<byte> bgra, FrameInfo f)
        {
            if (frame == null || frame.Width != f.Width || frame.Height != f.Height)
            {
                frame?.Dispose();
                frame = new Bitmap(f.Width, f.Height, PixelFormat.Format32bppRgb);
            }
            var data = frame.LockBits(new Rectangle(0, 0, f.Width, f.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                fixed (byte* srcPtr = bgra)
                {
                    for (int y = 0; y < f.Height; y++)
                        Buffer.MemoryCopy(srcPtr + y * f.Stride, (byte*)data.Scan0 + y * data.Stride, data.Stride, Math.Min(f.Stride, data.Stride));
                }
            }
            finally { frame.UnlockBits(data); }
        }

        RectangleF VideoRect()
        {
            if (frame == null) return ClientRectangle;
            float scale = Math.Min((float)Width / frame.Width, (float)Height / frame.Height);
            float w = frame.Width * scale, h = frame.Height * scale;
            return new RectangleF((Width - w) / 2, (Height - h) / 2, w, h);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            var r = VideoRect();
            if (frame == null || !r.Contains(e.Location)) return;
            Clicked?.Invoke(new PointF((e.X - r.X) / r.Width, (e.Y - r.Y) / r.Height));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.Black);
            var vr = VideoRect();
            if (frame != null)
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(frame, vr);
            }
            else
            {
                TextRenderer.DrawText(g, "等待画面…", Font, ClientRectangle, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (Roi is { } roi)
            {
                var rr = new RectangleF(vr.X + roi.X * vr.Width, vr.Y + roi.Y * vr.Height, roi.Width * vr.Width, roi.Height * vr.Height);
                using var pen = new Pen(Color.FromArgb(0, 220, 150), 2);
                g.DrawRectangle(pen, rr.X, rr.Y, rr.Width, rr.Height);
                TextRenderer.DrawText(g, $"清晰度 {LiveScore:0.0}", Font, new Point((int)rr.X, (int)rr.Bottom + 4), Color.FromArgb(0, 220, 150));
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
            {
                var text = $"{Overlay}   {Fps} fps";
                var size = TextRenderer.MeasureText(text, Font);
                g.FillRectangle(bg, vr.X + 8, vr.Y + 8, size.Width + 12, size.Height + 8);
                TextRenderer.DrawText(g, text, Font, new Point((int)vr.X + 14, (int)vr.Y + 12), Color.White);
            }
            if (Scan.Count > 0) DrawCurve(g, vr);
        }

        void DrawCurve(Graphics g, RectangleF vr)
        {
            var box = new RectangleF(vr.X + 8, vr.Bottom - 118, 260, 110);
            using var bg = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
            g.FillRectangle(bg, box);
            double max = Math.Max(Scan.Max(p => p.Score), 1e-6);
            int lo = PointFocus.RangeMin - 2, hi = PointFocus.RangeMax + 2;
            PointF Pt(ScanPoint p) => new(
                box.X + 10 + (float)(p.Position - lo) / (hi - lo) * (box.Width - 20),
                box.Bottom - 22 - (float)(p.Score / max) * (box.Height - 34));
            using var dot = new SolidBrush(Color.FromArgb(0, 220, 150));
            foreach (var p in Scan) { var c = Pt(p); g.FillEllipse(dot, c.X - 3, c.Y - 3, 6, 6); }
            var sorted = Scan.GroupBy(p => p.Position).Select(x => x.Last()).OrderBy(p => p.Position).Select(Pt).ToArray();
            if (sorted.Length > 1) { using var pen = new Pen(Color.FromArgb(120, 0, 220, 150), 1.5f); g.DrawLines(pen, sorted); }
            if (ResultPosition is { } rp)
            {
                float x = box.X + 10 + (float)(rp - lo) / (hi - lo) * (box.Width - 20);
                using var pen = new Pen(Color.Orange, 1.5f) { DashStyle = DashStyle.Dash };
                g.DrawLine(pen, x, box.Y + 6, x, box.Bottom - 20);
            }
            TextRenderer.DrawText(g, $"对焦扫描  {lo}–{hi}{(ResultPosition is { } r ? $"   → {r}" : "")}", Font,
                new Point((int)box.X + 8, (int)box.Bottom - 20), Color.White);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) frame?.Dispose();
            base.Dispose(disposing);
        }
    }
}
