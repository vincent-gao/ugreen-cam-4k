// Hardware smoke test for the tray app's core logic. Run with the camera plugged in:
//   dotnet run --project app/tests/SmokeTest
// Does NOT touch the user's settings.json (uses an in-memory AppSettings and never disposes the controller).
using UgreenCam;
using UgreenCam.Camera;

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

const string Name = "UGREEN Camera 4K";
Console.WriteLine("devices: " + string.Join(", ", CameraDevice.ListNames()));

var settings = new AppSettings { DeviceName = Name };
var cam = new CameraService(Name);
var ctl = new CamController(cam, settings);
Check(cam.IsConnected, "camera opens");

foreach (var d in Controls.All)
{
    var r = cam.GetRange(d);
    var v = cam.Get(d);
    Console.WriteLine($"  {d.Label,-6} range={(r is { } x ? $"{x.Min}..{x.Max} def {x.Default} auto={x.CanAuto}" : "-")}  cur={v}");
}
Check(cam.GetRange(Controls.PowerLine) != null, "power-line frequency is exposed");

// Sharpness is blocked (writing it reboots the camera) — make sure nothing writes it
Check(!cam.Set(Controls.Sharpness, ControlValue.Manual(31)), "sharpness write is refused by CameraService");
await Task.Delay(500);
Check(cam.IsConnected && cam.Get(Controls.Brightness) != null, "camera still connected after refused sharpness write");

// Round trip
var sharp = Controls.Brightness;
var orig = cam.Get(sharp)!;
cam.Set(sharp, ControlValue.Manual(41));
Check(cam.Get(sharp)?.Value == 41, "set/get brightness");

// Guard: desired 41, someone else sets 30 → GuardTick puts it back
ctl.SetControl(sharp, ControlValue.Manual(41));
cam.Set(sharp, ControlValue.Manual(30));
ctl.GuardTick();
Check(cam.Get(sharp)?.Value == 41 && ctl.RestoredCount == 1, "guard restores a value changed by another app");
cam.Set(sharp, orig);
settings.Desired.Clear();

// Exposure auto/manual via desired state
var exp = Controls.Exposure;
var expOrig = cam.Get(exp)!;
ctl.SetControl(exp, ControlValue.Manual(-7));
Check(cam.Get(exp) is { Auto: false, Value: -7 }, "exposure manual -7");
ctl.SetControl(exp, ControlValue.Automatic());
Check(cam.Get(exp) is { Auto: true }, "exposure back to auto");
cam.Set(exp, expOrig);
settings.Desired.Clear();

// Focus once & lock — the camera only runs AF while streaming, so stream to nowhere with ffmpeg.
var ffmpeg = Environment.GetEnvironmentVariable("FFMPEG") ?? "ffmpeg";
using var stream = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
    $"-hide_banner -loglevel error -f dshow -vcodec mjpeg -video_size 1920x1080 -framerate 30 -i video=\"{Name}\" -f null -")
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
await Task.Delay(2500);
var focusOrig = cam.Get(Controls.Focus)!;
cam.Set(Controls.Focus, ControlValue.Manual(70)); // knock it out of focus first
await Task.Delay(300);
string? note = null;
ctl.Notify += m => note = m;
var sw = System.Diagnostics.Stopwatch.StartNew();
await ctl.FocusOnceAndLockAsync();
var locked = cam.Get(Controls.Focus);
Console.WriteLine($"  focus-once: {sw.ElapsedMilliseconds} ms, result={locked}, message=\"{note}\"");
Check(locked is { Auto: false } && locked.Value != 70, "focus-once moved off 70 and locked (manual)");
Check(settings.Desired.TryGetValue("Focus", out var fd) && fd == locked, "locked focus recorded as desired");

// Guard re-locks focus if something flips it back to auto
cam.Set(Controls.Focus, ControlValue.Automatic());
ctl.GuardTick();
Check(cam.Get(Controls.Focus) is { Auto: false } f2 && f2.Value == locked!.Value, "guard re-locks focus");

cam.Set(Controls.Focus, focusOrig.Auto ? ControlValue.Automatic() : focusOrig);
try { stream.StandardInput.Write('q'); stream.WaitForExit(3000); } catch { }
if (!stream.HasExited) stream.Kill();

// ---- Camera usage detection + auto focus-and-lock when an app starts streaming ----
await Task.Delay(1500);
using var monitor = new SensorActivityMonitor();
monitor.Changed += ctl.OnActivity;
ctl.UsageKnown = monitor.Start();
Check(ctl.UsageKnown, "sensor activity monitor starts");
await Task.Delay(1000);
Check(!ctl.InUse, $"idle before stream (usage: \"{ctl.UsageText}\")");

note = null;
await ctl.FocusOnceAndLockAsync();
Check(note != null && note.Contains("没有程序在使用"), "focus-once refused while camera idle");

settings.AutoFocusOnStart = true;
cam.Set(Controls.Focus, ControlValue.Manual(75)); // out of focus; auto-focus-on-start should fix it
note = null;
using var meeting = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
    $"-hide_banner -loglevel error -f dshow -vcodec mjpeg -video_size 1920x1080 -framerate 30 -i video=\"{Name}\" -t 9 -f null -")
    { UseShellExecute = false, CreateNoWindow = true })!;
await Task.Delay(1500);
Check(ctl.InUse && ctl.Streamers.Any(u => u.Name == "ffmpeg"), $"detects ffmpeg streaming (usage: \"{ctl.UsageText}\")");
for (int i = 0; i < 60 && note == null; i++) await Task.Delay(100); // auto focus runs ~2.3 s after start
var af = cam.Get(Controls.Focus);
Console.WriteLine($"  auto-focus-on-start: result={af}, message=\"{note}\"");
Check(note != null && note.StartsWith("ffmpeg 开始使用摄像头") && af is { Auto: false } && af.Value != 75, "auto focus-and-lock when an app starts the camera");
meeting.WaitForExit(15000);
await Task.Delay(1500);
Check(!ctl.InUse, "back to idle after the app closes the camera");
cam.Set(Controls.Focus, ControlValue.Automatic());

// ---- Software point focus (preview frames, contrast detect) vs. the camera's own AF ----
await Task.Delay(1500);
await using (var frames = new FrameSource())
{
    Check(await frames.StartAsync(Name), $"frame source starts (shared read-only) {frames.Error}");
    ctl.PreviewActive = true;
    await Task.Delay(1500);
    var center = new RectangleF(0.42f, 0.36f, 0.16f, 0.28f);
    cam.Set(Controls.Focus, ControlValue.Manual(70));
    var pts = new List<UgreenCam.Focus.ScanPoint>();
    var res = await ctl.FocusAtAsync(frames, center, new Progress<UgreenCam.Focus.ScanPoint>(pts.Add));
    Console.WriteLine($"  point focus (center): {res?.Message}  peak={res?.Peak:0.0} floor={res?.Floor:0.0}");
    Console.WriteLine("  scan: " + string.Join(" ", (res?.Points ?? []).Select(p => $"{p.Position}:{p.Score:0.0}")));
    Check(res is { Success: true } && cam.Get(Controls.Focus) is { Auto: false } lf && lf.Value == res.Position, "point focus succeeds and locks");

    note = null;
    await ctl.FocusOnceAndLockAsync();
    var camAf = cam.Get(Controls.Focus)!.Value;
    Console.WriteLine($"  camera AF on the same scene: {camAf}");
    Check(res != null && Math.Abs(camAf - res.Position) <= 4, $"software center focus ({res?.Position}) agrees with camera AF ({camAf}) within 4");
    ctl.PreviewActive = false;
}
cam.Set(Controls.Focus, ControlValue.Automatic());

Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures;
