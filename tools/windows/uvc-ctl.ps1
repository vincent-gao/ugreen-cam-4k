<#
.SYNOPSIS
  List / set UVC controls (exposure, focus, white balance, sharpness...) of a webcam on Windows via DirectShow.
.EXAMPLE
  .\uvc-ctl.ps1                                   # list all controls of "UGREEN Camera 4K"
  .\uvc-ctl.ps1 -Set Exposure=-6,WhiteBalance=4600,Sharpness=3
  .\uvc-ctl.ps1 -Set Exposure=auto,WhiteBalance=auto
#>
param(
    [string]$Device = 'UGREEN Camera 4K',
    [string[]]$Set
)

$src = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace UvcCtl {
  [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface ICreateDevEnum { [PreserveSig] int CreateClassEnumerator([In] ref Guid cls, out IEnumMoniker e, int flags); }

  [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IPropertyBag {
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object val, IntPtr log);
    [PreserveSig] int Write(string name, ref object val);
  }

  [ComImport, Guid("C6E13360-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IAMVideoProcAmp {
    [PreserveSig] int GetRange(int p, out int min, out int max, out int step, out int def, out int caps);
    [PreserveSig] int Set(int p, int v, int flags);
    [PreserveSig] int Get(int p, out int v, out int flags);
  }

  [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IAMCameraControl {
    [PreserveSig] int GetRange(int p, out int min, out int max, out int step, out int def, out int caps);
    [PreserveSig] int Set(int p, int v, int flags);
    [PreserveSig] int Get(int p, out int v, out int flags);
  }

  public class Ctl {
    public string Group, Name; public int Id, Min, Max, Step, Def, Caps, Value, Flags;
    public string Mode { get { return (Flags & 1) != 0 ? "auto" : "manual"; } }
    public string CanAuto { get { return (Caps & 1) != 0 ? "yes" : "no"; } }
  }

  public static class Cam {
    static readonly string[] ProcAmp = { "Brightness","Contrast","Hue","Saturation","Sharpness","Gamma","ColorEnable","WhiteBalance","BacklightCompensation","Gain","DigitalMultiplier","DigitalMultiplierLimit","WhiteBalanceComponent","PowerLineFrequency" };
    static readonly string[] CamCtl  = { "Pan","Tilt","Roll","Zoom","Exposure","Iris","Focus" };

    static object Open(string name) {
      Type t = Type.GetTypeFromCLSID(new Guid("62BE5D10-60EB-11d0-BD3B-00A0C911CE86"));
      var de = (ICreateDevEnum)Activator.CreateInstance(t);
      Guid cat = new Guid("860BB310-5D01-11d0-BD3B-00A0C911CE86");
      IEnumMoniker em; if (de.CreateClassEnumerator(ref cat, out em, 0) != 0 || em == null) throw new Exception("No video devices");
      var m = new IMoniker[1];
      while (em.Next(1, m, IntPtr.Zero) == 0) {
        object bagObj; Guid bagId = typeof(IPropertyBag).GUID;
        m[0].BindToStorage(null, null, ref bagId, out bagObj);
        object fn; ((IPropertyBag)bagObj).Read("FriendlyName", out fn, IntPtr.Zero);
        if (string.Equals((string)fn, name, StringComparison.OrdinalIgnoreCase)) {
          Guid bf = new Guid("56a86895-0ad4-11ce-b03a-0020af0ba770"); object f;
          m[0].BindToObject(null, null, ref bf, out f); return f;
        }
      }
      throw new Exception("Device not found: " + name);
    }

    public static List<Ctl> List(string name) {
      var f = Open(name); var r = new List<Ctl>();
      var pa = f as IAMVideoProcAmp; var cc = f as IAMCameraControl;
      for (int i = 0; pa != null && i < ProcAmp.Length; i++) {
        var c = new Ctl { Group = "ProcAmp", Name = ProcAmp[i], Id = i };
        if (pa.GetRange(i, out c.Min, out c.Max, out c.Step, out c.Def, out c.Caps) == 0) { pa.Get(i, out c.Value, out c.Flags); r.Add(c); }
      }
      for (int i = 0; cc != null && i < CamCtl.Length; i++) {
        var c = new Ctl { Group = "Camera", Name = CamCtl[i], Id = i };
        if (cc.GetRange(i, out c.Min, out c.Max, out c.Step, out c.Def, out c.Caps) == 0) { cc.Get(i, out c.Value, out c.Flags); r.Add(c); }
      }
      Marshal.ReleaseComObject(f); return r;
    }

    // value: integer, or "auto"
    public static void Set(string name, string ctl, string value) {
      if (ctl.Equals("Sharpness", StringComparison.OrdinalIgnoreCase))
        throw new Exception("Sharpness is blocked: writing it reboots the UGREEN Camera 4K (see README)");
      var f = Open(name);
      try {
        int pi = Array.FindIndex(ProcAmp, s => s.Equals(ctl, StringComparison.OrdinalIgnoreCase));
        int ci = Array.FindIndex(CamCtl,  s => s.Equals(ctl, StringComparison.OrdinalIgnoreCase));
        bool auto = value.Equals("auto", StringComparison.OrdinalIgnoreCase);
        int hr;
        if (pi >= 0) {
          var pa = (IAMVideoProcAmp)f; int v, fl;
          if (auto) { pa.Get(pi, out v, out fl); hr = pa.Set(pi, v, 1); } else hr = pa.Set(pi, int.Parse(value), 2);
        } else if (ci >= 0) {
          var cc = (IAMCameraControl)f; int v, fl;
          if (auto) { cc.Get(ci, out v, out fl); hr = cc.Set(ci, v, 1); } else hr = cc.Set(ci, int.Parse(value), 2);
        } else throw new Exception("Unknown control: " + ctl);
        if (hr != 0) throw new Exception(string.Format("Set {0}={1} failed, HRESULT 0x{2:X8}", ctl, value, hr));
      } finally { Marshal.ReleaseComObject(f); }
    }
  }
}
'@

if (-not ('UvcCtl.Cam' -as [type])) { Add-Type -TypeDefinition $src -Language CSharp }

foreach ($kv in ($Set -join ',' -split ',' | Where-Object { $_ })) {
    $k, $v = $kv -split '=', 2
    [UvcCtl.Cam]::Set($Device, $k.Trim(), $v.Trim())
    Write-Host "set $k = $v"
}

[UvcCtl.Cam]::List($Device) |
    Format-Table Group, Name, Min, Max, Step, Def, Value, Mode, CanAuto -AutoSize
