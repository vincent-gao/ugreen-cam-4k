using System.Runtime.InteropServices;

namespace UgreenCam.Ui;

/// <summary>Hidden top-level window that receives global hotkeys and device-change broadcasts.</summary>
sealed class MessageWindow : NativeWindow, IDisposable
{
    const int WM_HOTKEY = 0x0312, WM_DEVICECHANGE = 0x0219, DBT_DEVNODES_CHANGED = 0x0007;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    readonly List<int> registered = new();

    public event Action<int>? Hotkey;
    public event Action? DeviceChange;

    public MessageWindow() => CreateHandle(new CreateParams { Caption = "UgreenCam.MessageWindow" });

    /// <summary>Registers Ctrl+Alt+key. Returns false if another program already owns it.</summary>
    public bool RegisterCtrlAlt(int id, Keys key)
    {
        if (!RegisterHotKey(Handle, id, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)key)) return false;
        registered.Add(id);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) Hotkey?.Invoke((int)m.WParam);
        else if (m.Msg == WM_DEVICECHANGE && (int)m.WParam == DBT_DEVNODES_CHANGED) DeviceChange?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (var id in registered) UnregisterHotKey(Handle, id);
        registered.Clear();
        DestroyHandle();
    }
}
