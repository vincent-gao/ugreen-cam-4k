namespace UgreenCam;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\UgreenCam.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("UGREEN 摄像头工具已经在运行。\n请在任务栏右下角的托盘图标上右键或双击。", "UGREEN 摄像头",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportError(e.ExceptionObject as Exception);

        // TrayApp's constructor already posts callbacks (camera activity), so make sure the UI context exists.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Application.Run(new TrayApp(startHidden: args.Contains("--tray")));
    }

    static void ReportError(Exception? e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.AppendAllText(Path.Combine(AppSettings.Folder, "error.log"), $"[{DateTime.Now:s}] {e}\n\n");
        }
        catch { }
        MessageBox.Show(e?.Message ?? "未知错误", "UGREEN 摄像头 — 出错了", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
