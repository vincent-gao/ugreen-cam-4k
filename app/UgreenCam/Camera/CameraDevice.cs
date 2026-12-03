using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace UgreenCam.Camera;

[ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICreateDevEnum
{
    [PreserveSig] int CreateClassEnumerator([In] ref Guid cls, out IEnumMoniker? e, int flags);
}

[ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyBag
{
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object val, IntPtr log);
    [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] ref object val);
}

[ComImport, Guid("C6E13360-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAMVideoProcAmp
{
    [PreserveSig] int GetRange(int p, out int min, out int max, out int step, out int def, out int caps);
    [PreserveSig] int Set(int p, int v, int flags);
    [PreserveSig] int Get(int p, out int v, out int flags);
}

[ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAMCameraControl
{
    [PreserveSig] int GetRange(int p, out int min, out int max, out int step, out int def, out int caps);
    [PreserveSig] int Set(int p, int v, int flags);
    [PreserveSig] int Get(int p, out int v, out int flags);
}

/// <summary>
/// An instantiated DirectShow capture filter, used only for its control interfaces.
/// It does not start streaming, so other apps can use the camera at the same time.
/// </summary>
public sealed class CameraDevice : IDisposable
{
    const int FlagAuto = 1, FlagManual = 2;
    static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
    static readonly Guid VideoInputCategory = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");
    static readonly Guid IidBaseFilter = new("56a86895-0ad4-11ce-b03a-0020af0ba770");

    readonly object filter;
    readonly IAMVideoProcAmp? procAmp;
    readonly IAMCameraControl? camCtl;

    public string Name { get; }

    CameraDevice(string name, object filter)
    {
        Name = name;
        this.filter = filter;
        procAmp = filter as IAMVideoProcAmp;
        camCtl = filter as IAMCameraControl;
    }

    static IEnumerable<(string Name, IMoniker Moniker)> Enumerate()
    {
        var type = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum)!;
        var devEnum = (ICreateDevEnum)Activator.CreateInstance(type)!;
        var cat = VideoInputCategory;
        if (devEnum.CreateClassEnumerator(ref cat, out var em, 0) != 0 || em is null) yield break;

        var one = new IMoniker[1];
        while (em.Next(1, one, IntPtr.Zero) == 0)
        {
            var name = ReadFriendlyName(one[0]);
            if (name != null) yield return (name, one[0]);
        }
    }

    static string? ReadFriendlyName(IMoniker m)
    {
        try
        {
            var iid = typeof(IPropertyBag).GUID;
            m.BindToStorage(null!, null, ref iid, out var bag);
            return ((IPropertyBag)bag).Read("FriendlyName", out var v, IntPtr.Zero) == 0 ? v as string : null;
        }
        catch { return null; }
    }

    public static List<string> ListNames() => Enumerate().Select(x => x.Name).Distinct().ToList();

    public static CameraDevice? Open(string name)
    {
        foreach (var (n, m) in Enumerate())
        {
            if (!string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) continue;
            var iid = IidBaseFilter;
            m.BindToObject(null!, null, ref iid, out var f);
            return new CameraDevice(n, f);
        }
        return null;
    }

    public ControlRange? GetRange(ControlDef d)
    {
        int hr, min, max, step, def, caps;
        if (d.Kind == CtlKind.ProcAmp)
        {
            if (procAmp is null) return null;
            hr = procAmp.GetRange(d.Id, out min, out max, out step, out def, out caps);
        }
        else
        {
            if (camCtl is null) return null;
            hr = camCtl.GetRange(d.Id, out min, out max, out step, out def, out caps);
        }
        if (hr != 0 || max < min) return null;
        // Some drivers report caps = 0 for settable controls (e.g. power-line frequency).
        return new ControlRange(min, max, Math.Max(1, step), def, (caps & FlagAuto) != 0, (caps & FlagManual) != 0 || caps == 0);
    }

    public ControlValue? Get(ControlDef d)
    {
        int hr, v, flags;
        if (d.Kind == CtlKind.ProcAmp)
        {
            if (procAmp is null) return null;
            hr = procAmp.Get(d.Id, out v, out flags);
        }
        else
        {
            if (camCtl is null) return null;
            hr = camCtl.Get(d.Id, out v, out flags);
        }
        return hr == 0 ? new ControlValue { Value = v, Auto = (flags & FlagAuto) != 0 } : null;
    }

    /// <summary>HRESULT of the last Set call (for diagnostics).</summary>
    public int LastSetHr { get; private set; }

    public bool Set(ControlDef d, ControlValue value)
    {
        int flags = value.Auto ? FlagAuto : FlagManual;
        int hr = d.Kind == CtlKind.ProcAmp
            ? procAmp?.Set(d.Id, value.Value, flags) ?? -1
            : camCtl?.Set(d.Id, value.Value, flags) ?? -1;
        LastSetHr = hr;
        return hr == 0;
    }

    public void Dispose()
    {
        try { Marshal.FinalReleaseComObject(filter); } catch { }
    }
}
