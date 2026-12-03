using System.IO.MemoryMappedFiles;

namespace UgreenCam.Video;

/// <summary>
/// App side of the shared memory between this app and the virtual camera media source
/// (vcam/UgreenVCam.cpp — keep the layout in sync). The media source runs inside the Windows
/// Frame Server service, which creates the mapping (a normal user process may not create Global\ objects).
///
/// Layout: 64-byte header, then 3 slots of (64-byte slot header + NV12 data, packed, stride = width).
///   header: +0 magic 'UGVC'  +4 version  +8 sourceHeartbeat(ms, GetTickCount64)  +16 reqWidth  +20 reqHeight
///           +24 streaming  +32 writerHeartbeat(ms)  +40 frameSeq (latest published; slot = seq % 3)
///   slot:   +0 seq (−1 while being written)  +8 width  +12 height
/// </summary>
public sealed unsafe class FrameBridge : IDisposable
{
    public const string MapName = @"Global\UgreenCamVirtualCamera";
    public const uint Magic = 0x43564755; // 'UGVC'
    public const int Version = 1;
    public const int HeaderSize = 64, SlotHeader = 64, SlotCount = 3;
    public const int MaxWidth = 1920, MaxHeight = 1080;
    public const int SlotStride = SlotHeader + MaxWidth * MaxHeight * 3 / 2;
    public const long TotalSize = HeaderSize + (long)SlotCount * SlotStride;

    /// <summary>Auto-reset event the media source waits on; set after each published frame.</summary>
    public const string EventName = @"Global\UgreenCamVirtualCameraFrame";

    EventWaitHandle? frameEvent;
    MemoryMappedFile? map;
    MemoryMappedViewAccessor? view;
    byte* basePtr;
    long pendingSeq;

    public bool IsOpen => basePtr != null;

    /// <summary>Open the mapping if the media source has created it. Cheap to call repeatedly.</summary>
    public bool TryOpen()
    {
        if (IsOpen) return true;
        try
        {
            map = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.ReadWrite);
            view = map.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            p += view.PointerOffset;
            if (*(uint*)p != Magic || *(int*)(p + 4) != Version) { Close(); return false; }
            basePtr = p;
            try { frameEvent = EventWaitHandle.OpenExisting(EventName); } catch { frameEvent = null; }
            return true;
        }
        catch { Close(); return false; }
    }

    public readonly record struct Consumer(bool Active, int Width, int Height);

    /// <summary>Is an app currently pulling frames from the virtual camera, and at what size?</summary>
    public Consumer ReadConsumer()
    {
        if (!IsOpen) return default;
        long hb = Volatile.Read(ref *(long*)(basePtr + 8));
        int w = *(int*)(basePtr + 16), h = *(int*)(basePtr + 20);
        bool streaming = Volatile.Read(ref *(int*)(basePtr + 24)) != 0;
        bool fresh = Environment.TickCount64 - hb < 2000;
        bool valid = w > 0 && h > 0 && w <= MaxWidth && h <= MaxHeight;
        return new Consumer(streaming && fresh && valid, valid ? w : 1280, valid ? h : 720);
    }

    /// <summary>Get the next slot to write a <paramref name="w"/>×<paramref name="h"/> NV12 frame into.</summary>
    public Nv12 BeginFrame(int w, int h)
    {
        if (!IsOpen) throw new InvalidOperationException("bridge not open");
        long seq = Volatile.Read(ref *(long*)(basePtr + 40)) + 1;
        byte* slot = basePtr + HeaderSize + (seq % SlotCount) * SlotStride;
        Volatile.Write(ref *(long*)slot, -1);
        *(int*)(slot + 8) = w;
        *(int*)(slot + 12) = h;
        pendingSeq = seq;
        return Nv12.Packed((nint)(slot + SlotHeader), w, h);
    }

    public void EndFrame()
    {
        long seq = pendingSeq;
        byte* slot = basePtr + HeaderSize + (seq % SlotCount) * SlotStride;
        Volatile.Write(ref *(long*)slot, seq);
        Volatile.Write(ref *(long*)(basePtr + 40), seq);
        Volatile.Write(ref *(long*)(basePtr + 32), Environment.TickCount64);
        if (frameEvent == null && seq % 30 == 0)
            try { frameEvent = EventWaitHandle.OpenExisting(EventName); } catch { }
        try { frameEvent?.Set(); } catch { }
    }

    public void Close()
    {
        if (view != null && basePtr != null) view.SafeMemoryMappedViewHandle.ReleasePointer();
        basePtr = null;
        frameEvent?.Dispose(); frameEvent = null;
        view?.Dispose(); view = null;
        map?.Dispose(); map = null;
    }

    public void Dispose() => Close();
}
