using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace UgreenCam.Video;

/// <summary>
/// Registers our media source (vcam/UgreenVCam.dll) as a virtual camera for this session with
/// MFCreateVirtualCamera (Windows 11). Session lifetime: the camera disappears when this app exits.
/// </summary>
public sealed class VirtualCamera : IDisposable
{
    public const string FriendlyName = "UGREEN 虚拟摄像头";
    public const string Clsid = "{6B1E4C2A-9D37-4F85-B0A2-7C3E5D19F604}";

    nint vcam; // IMFVirtualCamera*

    public bool Started => vcam != 0;
    public string? Error { get; private set; }

    public static bool IsSupported => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>The media source DLL is registered in HKLM and the file exists.</summary>
    public static bool IsInstalled
    {
        get
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"Software\Classes\CLSID\{Clsid}\InprocServer32");
            return k?.GetValue(null) is string path && File.Exists(path);
        }
    }

    /// <summary>Installed DLL differs from the one shipped next to the app (needs re-install).</summary>
    public static bool IsOutdated
    {
        get
        {
            if (Environment.TickCount64 - outdatedAt < 10_000) return outdated;
            outdatedAt = Environment.TickCount64;
            try { return outdated = CompareInstalled(); } catch { return outdated = false; }
        }
    }
    static bool outdated;
    static long outdatedAt = -100_000;

    static bool CompareInstalled()
    {
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"Software\Classes\CLSID\{Clsid}\InprocServer32");
            if (k?.GetValue(null) is not string path || !File.Exists(path) || !File.Exists(ShippedDll)) return false;
            return !File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(ShippedDll));
        }
    }

    static string ShippedDir => Path.Combine(AppContext.BaseDirectory, "vcam");
    static string ShippedDll => Path.Combine(ShippedDir, "UgreenVCam.dll");

    /// <summary>Run the installer elevated (UAC prompt). Returns true on success.</summary>
    public static async Task<bool> InstallAsync(bool uninstall = false)
    {
        var script = Path.Combine(ShippedDir, "install-vcam.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("找不到安装脚本", script);
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"" + (uninstall ? " -Uninstall" : ""))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            outdatedAt = -100_000;
            return p.ExitCode == 0 && (uninstall ? !IsInstalled : IsInstalled);
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // UAC declined
    }

    [DllImport("mfsensorgroup.dll", ExactSpelling = true)]
    static extern int MFCreateVirtualCamera(int type, int lifetime, int access,
        [MarshalAs(UnmanagedType.LPWStr)] string friendlyName, [MarshalAs(UnmanagedType.LPWStr)] string sourceId,
        nint categories, uint categoryCount, out nint virtualCamera);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFStartup(int version, int flags);

    // IMFVirtualCamera vtable: IUnknown 0..2, IMFAttributes 3..32, then
    // AddDeviceSourceInfo 33, AddProperty 34, AddRegistryEntry 35, Start 36, Stop 37, Remove 38, ...
    const int SlotRelease = 2, SlotStart = 36, SlotRemove = 38;

    static unsafe nint Slot(nint obj, int i) => (*(nint**)obj)[i];

    /// <summary>Create and start the virtual camera. Runs on a thread-pool (MTA) thread.</summary>
    public Task<bool> StartAsync() => Task.Run(StartCore);

    unsafe bool StartCore()
    {
        if (vcam != 0) return true;
        Error = null;
        MFStartup(0x20070, 0);
        int hr = MFCreateVirtualCamera(0 /* SoftwareCameraSource */, 0 /* Session */, 0 /* CurrentUser */,
                                       FriendlyName, Clsid, 0, 0, out var p);
        if (hr < 0) { Error = $"MFCreateVirtualCamera 0x{hr:X8}"; return false; }
        hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(p, SlotStart))(p, 0);
        if (hr < 0)
        {
            Error = $"IMFVirtualCamera.Start 0x{hr:X8}";
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(p, SlotRelease))(p);
            return false;
        }
        vcam = p;
        return true;
    }

    public unsafe void Dispose()
    {
        var p = vcam; vcam = 0;
        if (p == 0) return;
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, int>)Slot(p, SlotRemove))(p);
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(p, SlotRelease))(p);
        }
        catch { }
    }
}
