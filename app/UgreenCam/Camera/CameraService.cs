using System.Collections.Concurrent;

namespace UgreenCam.Camera;

/// <summary>
/// Owns the open camera handle: opens it lazily, closes it after a few idle seconds,
/// and drops it on any COM error (e.g. the camera was unplugged) so the next call reopens.
///
/// All DirectShow calls run on a dedicated worker thread and the caller waits at most
/// <see cref="CallTimeoutMs"/>. Measured 2026-12-02: when the Windows Camera app took the camera,
/// a control call blocked cross-process indefinitely and froze the UI ("not responding").
/// On a timeout the stuck worker is abandoned, a fresh one is used, and calls fail fast for
/// <see cref="CooldownMs"/> so the UI never queues up behind a hung device.
/// Public methods are meant for the UI thread (they are synchronous but bounded).
/// </summary>
public sealed class CameraService : IDisposable
{
    public const int CallTimeoutMs = 1500, CooldownMs = 5000;

    readonly System.Windows.Forms.Timer idle = new() { Interval = 5000 };
    readonly Dictionary<string, ControlRange?> ranges = new();
    string deviceName;
    Worker worker;
    long cooldownUntil;

    public CameraService(string deviceName)
    {
        this.deviceName = deviceName;
        worker = new Worker(this);
        idle.Tick += (_, _) => Close();
    }

    public string DeviceName
    {
        get => deviceName;
        set
        {
            if (value == deviceName) return;
            deviceName = value;
            Close();
            ranges.Clear();
        }
    }

    /// <summary>True while calls are being refused because the camera recently stopped answering.</summary>
    public bool Unresponsive => Environment.TickCount64 < cooldownUntil;

    public bool IsConnected => Call(d => d != null, false);

    /// <summary>Drop the handle (and cached ranges) — call after the device was re-plugged.</summary>
    public void Reset()
    {
        Close();
        ranges.Clear();
    }

    void Close()
    {
        idle.Stop();
        worker.Post(w => w.CloseDevice());
    }

    /// <summary>Run <paramref name="f"/> on the worker with the (lazily opened) device.</summary>
    T Call<T>(Func<CameraDevice?, T> f, T fallback)
    {
        if (Unresponsive) return fallback;
        var item = new WorkItem<T>(f);
        worker.Post(w => item.Run(w.Device()));
        if (!item.Done.Wait(CallTimeoutMs))
        {
            AppLog.Write($"camera call timed out after {CallTimeoutMs} ms — abandoning worker, cooling down {CooldownMs} ms");
            cooldownUntil = Environment.TickCount64 + CooldownMs;
            worker.Abandon();
            worker = new Worker(this);
            return fallback;
        }
        idle.Stop(); idle.Start();
        return item.Failed ? fallback : item.Result!;
    }

    public ControlRange? GetRange(ControlDef d)
    {
        if (ranges.TryGetValue(d.Key, out var cached)) return cached;
        bool ok = false;
        var r = Call(x => { if (x == null) return null; var v = x.GetRange(d); ok = true; return v; }, (ControlRange?)null);
        if (ok) ranges[d.Key] = r;
        return r;
    }

    public ControlValue? Get(ControlDef d) => Call(x => x?.Get(d), null);

    /// <summary>Controls that must never be written (see AppSettings.BlockedControls).</summary>
    public Func<ControlDef, bool> IsBlocked { get; set; } = _ => false;

    public bool Set(ControlDef d, ControlValue v)
    {
        if (IsBlocked(d)) return false;
        if (!v.Auto && GetRange(d) is { } r) v = v with { Value = Math.Clamp(v.Value, r.Min, r.Max) };
        return Call(x =>
        {
            if (x == null) return false;
            var val = v;
            if (val.Auto)
            {
                // The value is ignored in auto mode, but pass the current one so nothing jumps.
                var cur = x.Get(d);
                if (cur != null) val = val with { Value = cur.Value };
            }
            return x.Set(d, val);
        }, false);
    }

    /// <summary>
    /// Write a manual value and make sure it sticks. While the camera streams, its firmware sometimes
    /// overwrites a focus write with the previous value 11–16 ms later (measured: 7 of 40 writes;
    /// never while idle). So: write, read back after 30 ms (twice the worst revert time), rewrite if it reverted.
    /// Returns the QPC time (100 ns) of the write that stuck, or null.
    /// </summary>
    public async Task<long?> SetVerifiedAsync(ControlDef d, ControlValue v, int attempts = 5)
    {
        if (v.Auto) return Set(d, v) ? FrameSource.Now : null;
        if (GetRange(d) is { } r) v = v with { Value = Math.Clamp(v.Value, r.Min, r.Max) };
        for (int i = 0; i < attempts; i++)
        {
            long t = FrameSource.Now;
            if (!Set(d, v)) return null;
            await Task.Delay(30);
            if (Get(d) is { } a && v.IsSatisfiedBy(a)) return t;
        }
        return null;
    }

    public void Dispose()
    {
        idle.Stop();
        idle.Dispose();
        worker.Post(w => w.CloseDevice());
        worker.Stop();
    }

    // ---------------------------------------------------------------------------------------

    sealed class WorkItem<T>(Func<CameraDevice?, T> f)
    {
        public readonly ManualResetEventSlim Done = new();
        public T? Result;
        public bool Failed;

        public void Run(CameraDevice? dev)
        {
            try { Result = f(dev); }
            catch { Failed = true; throw; } // the worker drops the handle on errors
            finally { Done.Set(); }
        }
    }

    /// <summary>One thread that owns the DirectShow objects (MTA; the capture filter is free-threaded).</summary>
    sealed class Worker
    {
        readonly CameraService owner;
        readonly BlockingCollection<Action<Worker>> queue = new();
        readonly Thread thread;
        CameraDevice? dev;
        volatile bool abandoned;

        public Worker(CameraService owner)
        {
            this.owner = owner;
            thread = new Thread(Loop) { IsBackground = true, Name = "camera-control" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Post(Action<Worker> a) { try { queue.Add(a); } catch (InvalidOperationException) { } }

        public CameraDevice? Device()
        {
            if (dev == null)
            {
                try { dev = CameraDevice.Open(owner.deviceName); } catch { dev = null; }
            }
            return dev;
        }

        public void CloseDevice()
        {
            try { dev?.Dispose(); } catch { }
            dev = null;
        }

        /// <summary>The thread is stuck in a call: let it finish (or not) on its own and leak its handle.</summary>
        public void Abandon()
        {
            abandoned = true;
            queue.CompleteAdding();
        }

        public void Stop() => queue.CompleteAdding();

        void Loop()
        {
            foreach (var a in queue.GetConsumingEnumerable())
            {
                if (abandoned) break;
                try { a(this); }
                catch { CloseDevice(); }
            }
            if (!abandoned) CloseDevice();
        }
    }
}
