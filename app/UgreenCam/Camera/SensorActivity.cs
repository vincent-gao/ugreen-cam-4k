using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UgreenCam.Camera;

/// <summary>One process that has the camera open.</summary>
public readonly record struct CameraUser(int Pid, string Name, bool Streaming);

/// <summary>
/// Watches which processes use which camera via Media Foundation's sensor activity monitor
/// (the same source as Windows' "camera in use" indicator). Covers both Media Foundation and
/// DirectShow apps (verified with ffmpeg/dshow, Windows Camera). Windows 10 2004+ / 11.
/// The report objects are walked through their vtables (order from the mfidl.h docs) so only
/// the callback interface's IID matters.
/// </summary>
public sealed class SensorActivityMonitor : IDisposable
{
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfsensorgroup.dll")]
    static extern int MFCreateSensorActivityMonitor([MarshalAs(UnmanagedType.Interface)] IMFSensorActivitiesReportCallback cb, out IntPtr monitor);

    const uint MF_VERSION = 0x00020070;

    readonly SynchronizationContext? ui;
    readonly Callback callback;
    IntPtr monitor;
    bool mfStarted;

    /// <summary>Raised on the UI thread: device friendly name → processes using it (excluding this app).</summary>
    public event Action<IReadOnlyDictionary<string, List<CameraUser>>>? Changed;

    public bool Available => monitor != IntPtr.Zero;

    public SensorActivityMonitor()
    {
        ui = SynchronizationContext.Current;
        callback = new Callback(this);
    }

    public bool Start()
    {
        try
        {
            mfStarted = MFStartup(MF_VERSION, 0) == 0;
            if (MFCreateSensorActivityMonitor(callback, out monitor) != 0) { monitor = IntPtr.Zero; return false; }
            unsafe
            {
                var vt = *(IntPtr**)monitor;
                return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vt[3])(monitor) == 0; // Start()
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            monitor = IntPtr.Zero; // older Windows: feature simply unavailable
            return false;
        }
    }

    void Publish(Dictionary<string, List<CameraUser>> report)
    {
        if (ui != null) ui.Post(_ => Changed?.Invoke(report), null);
        else Changed?.Invoke(report);
    }

    public void Dispose()
    {
        if (monitor != IntPtr.Zero)
        {
            unsafe
            {
                var vt = *(IntPtr**)monitor;
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)vt[4])(monitor);  // Stop()
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[2])(monitor); // Release()
            }
            monitor = IntPtr.Zero;
        }
        if (mfStarted) { MFShutdown(); mfStarted = false; }
    }

    [ComImport, Guid("de5072ee-dbe3-46dc-8a87-b6f631194751"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorActivitiesReportCallback
    {
        [PreserveSig] int OnActivitiesReport(IntPtr report);
    }

    sealed class Callback(SensorActivityMonitor owner) : IMFSensorActivitiesReportCallback
    {
        static readonly int OwnPid = Environment.ProcessId;

        static unsafe string ReadString(IntPtr obj, int slot)
        {
            var vt = *(IntPtr**)obj;
            var buf = stackalloc char[512];
            uint written = 0;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, uint, uint*, int>)vt[slot])(obj, buf, 512, &written);
            return hr == 0 ? new string(buf) : "";
        }

        static string ProcessName(uint pid)
        {
            try { return Process.GetProcessById((int)pid).ProcessName; } catch { return $"pid {pid}"; }
        }

        public unsafe int OnActivitiesReport(IntPtr report)
        {
            var result = new Dictionary<string, List<CameraUser>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var vt = *(IntPtr**)report;
                uint count = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)vt[3])(report, &count);           // GetCount
                for (uint i = 0; i < count; i++)
                {
                    IntPtr act;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vt[4])(report, i, &act) != 0) continue; // GetActivityReport
                    var avt = *(IntPtr**)act;
                    var users = new List<CameraUser>();
                    uint procs = 0;
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)avt[5])(act, &procs);         // GetProcessCount
                    for (uint j = 0; j < procs; j++)
                    {
                        IntPtr p;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)avt[6])(act, j, &p) != 0) continue; // GetProcessActivity
                        var pvt = *(IntPtr**)p;
                        uint pid = 0; int streaming = 0;
                        ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)pvt[3])(p, &pid);         // GetProcessId
                        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)pvt[4])(p, &streaming);    // GetStreamingState
                        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)pvt[2])(p);                     // Release
                        if (pid != OwnPid) users.Add(new CameraUser((int)pid, ProcessName(pid), streaming != 0));
                    }
                    result[ReadString(act, 3)] = users;                                               // GetFriendlyName
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint>)avt[2])(act);
                }
            }
            catch { /* never let an exception cross back into Media Foundation */ }
            owner.Publish(result);
            return 0;
        }
    }
}
