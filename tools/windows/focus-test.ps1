<#
.SYNOPSIS
  自动对焦测试：高频轮询对焦位置；默认按时间线一步步引导测试动作，并按步骤统计。
.EXAMPLE
  .\focus-test.ps1                   # 引导模式：每步前有 10 秒阅读时间
  .\focus-test.ps1 -ReadSeconds 15   # 阅读时间改成 15 秒
  .\focus-test.ps1 -Free -Seconds 30 # 自由模式，不提示动作
  .\focus-test.ps1 -NoPreview        # 已有其它程序在用摄像头时
#>
param(
    [string]$Device = 'UGREEN Camera 4K',
    [double]$ReadSeconds = 10,
    [switch]$Free,
    [double]$Seconds = 30,
    [int]$IntervalMs = 5,
    [switch]$NoPreview,
    [double]$TimeScale = 1    # 仅用于快速自检：把时间线按比例缩短
)

# 引导步骤：d = 动作持续秒数（不含阅读时间）
$steps = @(
    @{ d = 8;  title = '准备';               hint = '正常坐好：脸离镜头约 50-70cm、在画面中间。看着预览窗口，保持不动。' }
    @{ d = 15; title = '静止基线';           hint = '完全不动、不说话，不要有任何东西进出画面。（测它静止时会不会自己来回调）' }
    @{ d = 8;  title = '手掌挡在正中间';     hint = '张开手掌，放在镜头正前方约 15cm，挡住画面中央。整段保持不动。' }
    @{ d = 10; title = '拿开手';             hint = '迅速把手完全移出画面，然后保持不动。' }
    @{ d = 8;  title = '手掌放在画面左边缘'; hint = '手掌离镜头约 15cm，只出现在画面最左侧 1/4（看预览确认），不要挡中间和脸。整段保持不动。' }
    @{ d = 8;  title = '拿开手';             hint = '把手移出画面，保持不动。' }
    @{ d = 10; title = '身体前倾靠近';       hint = '身体前倾，脸离镜头约 30cm（脸几乎占满画面）。整段保持不动。' }
    @{ d = 10; title = '坐回原位';           hint = '坐回正常位置（和第 1 步一样），保持不动。' }
    @{ d = 10; title = '手快速划过中间';     hint = '手在镜头前约 20cm，从左到右快速划过画面中央，每秒一次，整段一直重复。' }
    @{ d = 10; title = '结束静止';           hint = '手移出画面，保持不动直到结束。' }
)

$src = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;

namespace FocusTest3 {
  [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface ICreateDevEnum { [PreserveSig] int CreateClassEnumerator([In] ref Guid cls, out IEnumMoniker e, int flags); }

  [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IPropertyBag {
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object val, IntPtr log);
    [PreserveSig] int Write(string name, ref object val);
  }

  [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IAMCameraControl {
    [PreserveSig] int GetRange(int p, out int min, out int max, out int step, out int def, out int caps);
    [PreserveSig] int Set(int p, int v, int flags);
    [PreserveSig] int Get(int p, out int v, out int flags);
  }

  public class Sample { public double T; public int V; public double CallMs; public int Step; public bool Reading; }

  public static class Runner {
    const int FOCUS = 6;
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint p);

    static object Open(string name) {
      var de = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("62BE5D10-60EB-11d0-BD3B-00A0C911CE86")));
      Guid cat = new Guid("860BB310-5D01-11d0-BD3B-00A0C911CE86");
      IEnumMoniker em;
      if (de.CreateClassEnumerator(ref cat, out em, 0) != 0 || em == null) throw new Exception("没有视频设备");
      var m = new IMoniker[1];
      while (em.Next(1, m, IntPtr.Zero) == 0) {
        object bag; Guid bid = typeof(IPropertyBag).GUID;
        m[0].BindToStorage(null, null, ref bid, out bag);
        object fn; ((IPropertyBag)bag).Read("FriendlyName", out fn, IntPtr.Zero);
        if (string.Equals((string)fn, name, StringComparison.OrdinalIgnoreCase)) {
          Guid bf = new Guid("56a86895-0ad4-11ce-b03a-0020af0ba770"); object f;
          m[0].BindToObject(null, null, ref bf, out f); return f;
        }
      }
      throw new Exception("找不到设备: " + name);
    }

    static string Bar(int v, int max) {
      int w = 40, pos = max > 0 ? (int)Math.Round((double)v / max * w) : 0;
      return "|" + new string('-', pos) + "#" + new string('-', Math.Max(0, w - pos)) + "|";
    }

    static void Say(ConsoleColor c, string s) { Console.ForegroundColor = c; Console.WriteLine(s); Console.ResetColor(); }
    static void TryClear() { try { Console.Clear(); } catch { } }

    // durations == null → 自由模式，持续 freeSeconds 秒
    public static List<Sample> Poll(string name, int intervalMs, double[] durations, double readSec,
                                    string[] titles, string[] hints, double freeSeconds) {
      // 时间线：每步 = [阅读 readSec] + [动作 durations[i]]
      var segStart = new List<double>(); var segStep = new List<int>(); var segRead = new List<bool>();
      int n = durations == null ? 0 : durations.Length;
      double t = 0;
      if (n == 0) { segStart.Add(0); segStep.Add(0); segRead.Add(false); t = freeSeconds; }
      for (int i = 0; i < n; i++) {
        if (readSec > 0) { segStart.Add(t); segStep.Add(i); segRead.Add(true); t += readSec; }
        segStart.Add(t); segStep.Add(i); segRead.Add(false); t += durations[i];
      }
      double total = t;

      var f = Open(name);
      var cc = (IAMCameraControl)f;
      int min, max, step, def, caps, v = 0, fl = 0;
      cc.GetRange(FOCUS, out min, out max, out step, out def, out caps);
      cc.Get(FOCUS, out v, out fl);
      cc.Set(FOCUS, v, 1); // 1 = auto

      var list = new List<Sample>();
      var sw = Stopwatch.StartNew();
      int seg = -1;
      double lastDraw = -1e9;
      timeBeginPeriod(1);
      try {
        while (true) {
          double t0 = sw.Elapsed.TotalMilliseconds;
          if (t0 >= total * 1000) break;

          int s = seg;
          while (s + 1 < segStart.Count && t0 >= segStart[s + 1] * 1000) s++;
          if (s != seg) {
            seg = s;
            int i = segStep[seg];
            if (n > 0 && segRead[seg]) {
              TryClear();
              SystemSounds.Asterisk.Play();
              Say(ConsoleColor.DarkGray, string.Format("自动对焦测试   总时长约 {0:F0} 秒   （不要关闭预览窗口，不要按 Ctrl+C）", total));
              Say(ConsoleColor.Yellow, string.Format("\n  下一步：第 {0}/{1} 步  【{2}】   持续 {3:F0} 秒", i + 1, n, titles[i], durations[i]));
              Say(ConsoleColor.Cyan, "\n  要做的动作：" + hints[i]);
              if (i > 0) Say(ConsoleColor.Gray, "\n  阅读期间：继续保持上一步的姿势（上一步是来回划手的话，可以停下把手移出画面）。");
              Say(ConsoleColor.Gray, "  倒计时结束时会响一声，听到后立刻开始这一步的动作。\n");
            } else if (n > 0) {
              SystemSounds.Exclamation.Play();
              Console.WriteLine();
              Say(ConsoleColor.Green, string.Format("  >>> 开始！第 {0} 步【{1}】：现在做动作，保持到倒计时结束。", i + 1, titles[i]));
            } else {
              Console.WriteLine("对焦范围 {0}..{1}，已切到自动。记录 {2:F0} 秒。", min, max, total);
            }
            lastDraw = -1e9;
          }

          int hr = cc.Get(FOCUS, out v, out fl);
          double t1 = sw.Elapsed.TotalMilliseconds;
          if (hr == 0) {
            bool reading = segRead[seg];
            int stepIdx = reading ? segStep[seg] - 1 : segStep[seg];
            list.Add(new Sample { T = t0, V = v, CallMs = t1 - t0, Step = stepIdx, Reading = reading });
          }

          if (t0 - lastDraw >= 100) {
            lastDraw = t0;
            double segEnd = seg + 1 < segStart.Count ? segStart[seg + 1] : total;
            int remain = (int)Math.Ceiling(segEnd - t0 / 1000);
            string label = segRead[seg] ? "距离开始还有" : "本步剩余    ";
            Console.Write("\r  {0} {1,3} 秒    对焦值 {2,3} {3}{4}   ", label, remain, v, Bar(v, max), (fl & 1) != 0 ? "" : " [手动!]");
          }

          double next = t0 + intervalMs;
          while (sw.Elapsed.TotalMilliseconds < next) {
            if (next - sw.Elapsed.TotalMilliseconds > 1.5) Thread.Sleep(1); else Thread.SpinWait(50);
          }
        }
      } finally {
        timeEndPeriod(1);
        Marshal.ReleaseComObject(f);
        Console.WriteLine();
      }
      return list;
    }
  }
}
'@

[Console]::OutputEncoding = [Text.Encoding]::UTF8
if (-not ('FocusTest3.Runner' -as [type])) { Add-Type -TypeDefinition $src -Language CSharp }

if ($Free) {
    $durations = $null; $titles = $null; $hints = $null
} else {
    $durations = [double[]]($steps | ForEach-Object { $_.d * $TimeScale })
    $titles = [string[]]($steps | ForEach-Object { $_.title })
    $hints = [string[]]($steps | ForEach-Object { $_.hint })
}

# 预览：摄像头必须在出流，自动对焦才会运行
$preview = $null
if (-not $NoPreview) {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'User') + ';' + [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $ffplay = (Get-Command ffplay -ErrorAction SilentlyContinue).Source
    if ($ffplay) {
        $errLog = Join-Path $env:TEMP 'focus-test-ffplay.txt'
        $preview = Start-Process $ffplay -PassThru -RedirectStandardError $errLog -ArgumentList @(
            '-hide_banner', '-loglevel', 'error', '-alwaysontop', '-window_title', '"focus-test preview"',
            '-f', 'dshow', '-rtbufsize', '256M', '-vcodec', 'mjpeg', '-video_size', '1920x1080', '-framerate', '30',
            '-i', "video=`"$Device`"", '-vf', 'scale=960:-1')
        Start-Sleep -Milliseconds 2500
        if ($preview.HasExited) {
            Write-Warning "预览启动失败：$(Get-Content $errLog -Raw)"
            Write-Warning '请先关闭占用摄像头的程序，或用 -NoPreview 并自己打开“相机”App。'
            $preview = $null
        }
    } else {
        Write-Warning '找不到 ffplay，请先打开任意使用该摄像头的程序，或安装 FFmpeg。'
    }
}

try {
    $samples = [FocusTest3.Runner]::Poll($Device, $IntervalMs, $durations, $ReadSeconds * $TimeScale, $titles, $hints, $Seconds)
} finally {
    if ($preview -and -not $preview.HasExited) { Stop-Process -Id $preview.Id -Force }
}

# ---------------- 统计（只统计动作时间，不含阅读时间） ----------------
function Get-Median($xs) { $s = @($xs | Sort-Object); if ($s.Count) { $s[[int][math]::Floor($s.Count / 2)] } }

$calls = $samples | ForEach-Object CallMs
Write-Host ''
Write-Host ('测试完成。采样 {0} 次；读取耗时 中位 {1:F2} ms；总时长 {2:F1} s' -f $samples.Count, (Get-Median $calls), ($samples[-1].T / 1000)) -ForegroundColor Green

$stepNames = if ($Free) { @('全部') } else { $titles }
$rows = for ($p = 0; $p -lt $stepNames.Count; $p++) {
    $s = @($samples | Where-Object { $_.Step -eq $p -and -not $_.Reading })
    if ($s.Count -lt 2) { continue }
    $t0 = $s[0].T
    $tEnd = $s[-1].T
    $changes = 0; $jumps = 0; $firstChange = $null; $lastT = $t0; $maxHold = 0
    for ($i = 1; $i -lt $s.Count; $i++) {
        $dv = $s[$i].V - $s[$i - 1].V
        if ($dv -ne 0) {
            $changes++
            if ([math]::Abs($dv) -ge 4) { $jumps++ }
            if ($null -eq $firstChange) { $firstChange = $s[$i].T - $t0 }
            $maxHold = [math]::Max($maxHold, $s[$i].T - $lastT); $lastT = $s[$i].T
        }
    }
    $maxHold = [math]::Max($maxHold, $tEnd - $lastT)
    $final = Get-Median ($s | Where-Object { $_.T -ge $tEnd - 2000 } | ForEach-Object V)
    $off = @($s | Where-Object { [math]::Abs($_.V - $final) -gt 2 })
    $settle = if ($off.Count) { $off[-1].T - $t0 } else { 0 }
    $vals = $s | ForEach-Object V | Measure-Object -Minimum -Maximum
    [pscustomobject]@{
        '#'            = $p + 1
        '步骤'         = $stepNames[$p]
        '开始值'       = $s[0].V
        '最终值'       = $final
        '范围'         = "$($vals.Minimum)..$($vals.Maximum)"
        '变化次数'     = $changes
        '大跳(≥4)'     = $jumps
        '首次变化(ms)' = if ($null -ne $firstChange) { [math]::Round($firstChange) } else { '-' }
        '稳定用时(ms)' = [math]::Round($settle)
        '最长静止(ms)' = [math]::Round($maxHold)
    }
}
$rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
Write-Host '说明：只统计每步的动作时间。首次变化 = 动作开始后对焦值第一次变化；稳定用时 = 之后不再偏离最终值 ±2 的时间点。'

$logDir = Join-Path $PSScriptRoot '..\..\logs'
New-Item -ItemType Directory -Force $logDir | Out-Null
$csv = Join-Path $logDir ('focus-{0:yyyyMMdd-HHmmss}.csv' -f (Get-Date))
$samples | Select-Object @{n = 'ms'; e = { [math]::Round($_.T, 2) } }, @{n = 'focus'; e = { $_.V } },
    @{n = 'step'; e = { $_.Step + 1 } }, @{n = 'reading'; e = { [int]$_.Reading } } |
    Export-Csv -NoTypeInformation -Encoding UTF8 $csv
Write-Host "原始数据: $((Resolve-Path $csv).Path)"
