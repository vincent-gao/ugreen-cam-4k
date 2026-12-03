// UGREEN virtual camera - Media Foundation media source for MFCreateVirtualCamera (Windows 11).
//
// Loaded by the Windows Frame Server service (and Frame Server Monitor, and camera client apps).
// It does no image work itself: the tray app (app/UgreenCam, Video/FrameBridge.cs) captures the real camera,
// processes the picture and writes NV12 frames into shared memory; this source hands the latest frame to
// whoever opened the virtual camera. Keep the shared-memory layout in sync with FrameBridge.cs.
//
// Must be registered in HKLM (regsvr32 as admin) and the DLL must be readable by LocalService.

#include <windows.h>
#include <sddl.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mfobjects.h>
#include <mftransform.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <atomic>
#include <condition_variable>
#include <deque>
#include <thread>
#include <mutex>
#include <vector>
#include <cstdio>

using namespace Microsoft::WRL;

// {6B1E4C2A-9D37-4F85-B0A2-7C3E5D19F604}
static const GUID CLSID_UgreenVCam = { 0x6b1e4c2a, 0x9d37, 0x4f85, { 0xb0, 0xa2, 0x7c, 0x3e, 0x5d, 0x19, 0xf6, 0x04 } };
static const wchar_t* CLSID_String = L"{6B1E4C2A-9D37-4F85-B0A2-7C3E5D19F604}";

static HMODULE g_module;
static std::atomic<long> g_objects{ 0 };

// ---------------------------------------------------------------------------------------------
// Logging (best effort, C:\ProgramData\UgreenCam\vcam.log; the installer creates the folder)
// ---------------------------------------------------------------------------------------------
static void Log(const char* fmt, ...)
{
    static std::mutex m;
    char msg[512];
    va_list ap; va_start(ap, fmt); vsnprintf(msg, sizeof msg, fmt, ap); va_end(ap);
    SYSTEMTIME t; GetLocalTime(&t);
    char line[640];
    snprintf(line, sizeof line, "%02d:%02d:%02d.%03d [%lu] %s\r\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, GetCurrentProcessId(), msg);
    OutputDebugStringA(line);
    std::lock_guard<std::mutex> g(m);
    HANDLE f = CreateFileW(L"C:\\ProgramData\\UgreenCam\\vcam.log", FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    LARGE_INTEGER size; GetFileSizeEx(f, &size);
    if (size.QuadPart < 4 * 1024 * 1024) { DWORD w; WriteFile(f, line, (DWORD)strlen(line), &w, nullptr); }
    CloseHandle(f);
}

// ---------------------------------------------------------------------------------------------
// Shared memory (see FrameBridge.cs)
// ---------------------------------------------------------------------------------------------
namespace Bridge
{
    constexpr UINT32 Magic = 0x43564755; // 'UGVC'
    constexpr UINT32 Version = 1;
    constexpr int HeaderSize = 64, SlotHeader = 64, SlotCount = 3;
    constexpr int MaxWidth = 1920, MaxHeight = 1080;
    constexpr int SlotStride = SlotHeader + MaxWidth * MaxHeight * 3 / 2;
    constexpr UINT64 TotalSize = HeaderSize + (UINT64)SlotCount * SlotStride;

    struct Header
    {
        UINT32 magic, version;
        volatile INT64 sourceHeartbeat;
        volatile UINT32 reqWidth, reqHeight;
        volatile UINT32 streaming, reserved;
        volatile INT64 writerHeartbeat;
        volatile INT64 frameSeq;
    };

    static std::mutex lock;
    static HANDLE mapping;
    static BYTE* view;

    static Header* Get()
    {
        std::lock_guard<std::mutex> g(lock);
        if (view) return (Header*)view;
        // Everyone authenticated may read/write; low integrity label so sandboxed hosts could too.
        PSECURITY_DESCRIPTOR sd = nullptr;
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;AU)S:(ML;;NW;;;LW)", SDDL_REVISION_1, &sd, nullptr);
        SECURITY_ATTRIBUTES sa{ sizeof sa, sd, FALSE };
        HANDLE h = CreateFileMappingW(INVALID_HANDLE_VALUE, sd ? &sa : nullptr, PAGE_READWRITE,
                                      (DWORD)(TotalSize >> 32), (DWORD)TotalSize, L"Global\\UgreenCamVirtualCamera");
        bool created = h && GetLastError() != ERROR_ALREADY_EXISTS;
        DWORD createErr = h ? 0 : GetLastError();
        if (sd) LocalFree(sd);
        if (!h) h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, L"Global\\UgreenCamVirtualCamera");
        if (!h) { Log("shared memory unavailable (create err %lu, open err %lu)", createErr, GetLastError()); return nullptr; }
        BYTE* v = (BYTE*)MapViewOfFile(h, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, (SIZE_T)TotalSize);
        if (!v) { Log("MapViewOfFile failed %lu", GetLastError()); CloseHandle(h); return nullptr; }
        auto hd = (Header*)v;
        if (created || hd->magic != Magic)
        {
            ZeroMemory(v, HeaderSize);
            hd->version = Version;
            hd->reqWidth = 1280; hd->reqHeight = 720;
            MemoryBarrier();
            hd->magic = Magic;
        }
        Log("shared memory %s", created ? "created" : "opened");
        mapping = h; view = v; // kept for the life of the process (the app may open it at any time)
        return hd;
    }

    // Signalled by the app after each published frame (auto-reset).
    static HANDLE frameEvent;

    static HANDLE FrameEvent()
    {
        std::lock_guard<std::mutex> g(lock);
        if (frameEvent) return frameEvent;
        PSECURITY_DESCRIPTOR sd = nullptr;
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GA;;;AU)S:(ML;;NW;;;LW)", SDDL_REVISION_1, &sd, nullptr);
        SECURITY_ATTRIBUTES sa{ sizeof sa, sd, FALSE };
        HANDLE h = CreateEventW(sd ? &sa : nullptr, FALSE, FALSE, L"Global\\UgreenCamVirtualCameraFrame");
        if (sd) LocalFree(sd);
        if (!h) h = OpenEventW(SYNCHRONIZE | EVENT_MODIFY_STATE, FALSE, L"Global\\UgreenCamVirtualCameraFrame");
        frameEvent = h;
        return h;
    }

    // Sequence number of the newest frame if the app is delivering, else -1.
    static INT64 FreshSeq()
    {
        Header* hd = Get();
        if (!hd || (INT64)GetTickCount64() - hd->writerHeartbeat > 1000) return -1;
        return InterlockedCompareExchange64(&hd->frameSeq, 0, 0);
    }

    // Copy the newest frame if it matches w x h and is fresh. Returns false -> caller draws a placeholder.
    static bool ReadLatest(UINT32 w, UINT32 h, BYTE* dstY, LONG pitch, BYTE* dstUV, INT64* gotSeq)
    {
        Header* hd = Get();
        if (!hd) return false;
        INT64 now = (INT64)GetTickCount64();
        hd->reqWidth = w; hd->reqHeight = h;
        hd->streaming = 1;
        InterlockedExchange64(&hd->sourceHeartbeat, now);
        if (now - hd->writerHeartbeat > 1000) return false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            INT64 seq = InterlockedCompareExchange64(&hd->frameSeq, 0, 0);
            *gotSeq = seq;
            if (seq <= 0) return false;
            BYTE* slot = view + HeaderSize + (seq % SlotCount) * (INT64)SlotStride;
            volatile INT64* slotSeq = (volatile INT64*)slot;
            if (*slotSeq != seq) continue;
            if (*(UINT32*)(slot + 8) != w || *(UINT32*)(slot + 12) != h) return false;
            const BYTE* src = slot + SlotHeader;
            for (UINT32 y = 0; y < h; y++) memcpy(dstY + (INT64)y * pitch, src + (INT64)y * w, w);
            src += (INT64)w * h;
            for (UINT32 y = 0; y < h / 2; y++) memcpy(dstUV + (INT64)y * pitch, src + (INT64)y * w, w);
            MemoryBarrier();
            if (*slotSeq == seq) return true; // not overwritten while copying
        }
        return false;
    }

    static void SetStreaming(bool on)
    {
        if (Header* hd = Get()) { hd->streaming = on ? 1 : 0; if (on) hd->sourceHeartbeat = (INT64)GetTickCount64(); }
    }
}

// ---------------------------------------------------------------------------------------------
// IMFAttributes forwarding
// ---------------------------------------------------------------------------------------------
#define FORWARD_ATTRIBUTES(a) \
    STDMETHODIMP GetItem(REFGUID k, PROPVARIANT* v) override { return a->GetItem(k, v); } \
    STDMETHODIMP GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) override { return a->GetItemType(k, t); } \
    STDMETHODIMP CompareItem(REFGUID k, REFPROPVARIANT v, BOOL* r) override { return a->CompareItem(k, v, r); } \
    STDMETHODIMP Compare(IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE m, BOOL* r) override { return a->Compare(o, m, r); } \
    STDMETHODIMP GetUINT32(REFGUID k, UINT32* v) override { return a->GetUINT32(k, v); } \
    STDMETHODIMP GetUINT64(REFGUID k, UINT64* v) override { return a->GetUINT64(k, v); } \
    STDMETHODIMP GetDouble(REFGUID k, double* v) override { return a->GetDouble(k, v); } \
    STDMETHODIMP GetGUID(REFGUID k, GUID* v) override { return a->GetGUID(k, v); } \
    STDMETHODIMP GetStringLength(REFGUID k, UINT32* v) override { return a->GetStringLength(k, v); } \
    STDMETHODIMP GetString(REFGUID k, LPWSTR v, UINT32 c, UINT32* l) override { return a->GetString(k, v, c, l); } \
    STDMETHODIMP GetAllocatedString(REFGUID k, LPWSTR* v, UINT32* l) override { return a->GetAllocatedString(k, v, l); } \
    STDMETHODIMP GetBlobSize(REFGUID k, UINT32* v) override { return a->GetBlobSize(k, v); } \
    STDMETHODIMP GetBlob(REFGUID k, UINT8* b, UINT32 c, UINT32* s) override { return a->GetBlob(k, b, c, s); } \
    STDMETHODIMP GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* s) override { return a->GetAllocatedBlob(k, b, s); } \
    STDMETHODIMP GetUnknown(REFGUID k, REFIID r, LPVOID* p) override { return a->GetUnknown(k, r, p); } \
    STDMETHODIMP SetItem(REFGUID k, REFPROPVARIANT v) override { return a->SetItem(k, v); } \
    STDMETHODIMP DeleteItem(REFGUID k) override { return a->DeleteItem(k); } \
    STDMETHODIMP DeleteAllItems() override { return a->DeleteAllItems(); } \
    STDMETHODIMP SetUINT32(REFGUID k, UINT32 v) override { return a->SetUINT32(k, v); } \
    STDMETHODIMP SetUINT64(REFGUID k, UINT64 v) override { return a->SetUINT64(k, v); } \
    STDMETHODIMP SetDouble(REFGUID k, double v) override { return a->SetDouble(k, v); } \
    STDMETHODIMP SetGUID(REFGUID k, REFGUID v) override { return a->SetGUID(k, v); } \
    STDMETHODIMP SetString(REFGUID k, LPCWSTR v) override { return a->SetString(k, v); } \
    STDMETHODIMP SetBlob(REFGUID k, const UINT8* b, UINT32 c) override { return a->SetBlob(k, b, c); } \
    STDMETHODIMP SetUnknown(REFGUID k, IUnknown* u) override { return a->SetUnknown(k, u); } \
    STDMETHODIMP LockStore() override { return a->LockStore(); } \
    STDMETHODIMP UnlockStore() override { return a->UnlockStore(); } \
    STDMETHODIMP GetCount(UINT32* c) override { return a->GetCount(c); } \
    STDMETHODIMP GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) override { return a->GetItemByIndex(i, k, v); } \
    STDMETHODIMP CopyAllItems(IMFAttributes* d) override { return a->CopyAllItems(d); }

#define RETURN_IF_FAILED(x) do { HRESULT _hr = (x); if (FAILED(_hr)) { Log("%s failed 0x%08lx (line %d)", #x, _hr, __LINE__); return _hr; } } while (0)

struct ObjectCounter { ObjectCounter() { g_objects++; } ~ObjectCounter() { g_objects--; } };

class MediaSource;

// ---------------------------------------------------------------------------------------------
// Stream
// ---------------------------------------------------------------------------------------------
struct Format { UINT32 w, h; };
static const Format Formats[] = { { 1920, 1080 }, { 1280, 720 }, { 640, 360 } };
constexpr UINT32 Fps = 30;

class MediaStream : public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator>, IMFAttributes, IKsControl>
{
    ObjectCounter counter;
    std::mutex m;
    ComPtr<IMFAttributes> attr;
    ComPtr<IMFMediaEventQueue> queue;
    ComPtr<IMFStreamDescriptor> descriptor;
    ComPtr<IMFVideoSampleAllocatorEx> allocator;
    IMFMediaSource* source = nullptr; // weak: the source owns us
    MF_STREAM_STATE state = MF_STREAM_STATE_STOPPED;
    UINT32 width = 1280, height = 720;
    bool shutdown = false;
    UINT64 frames = 0, live = 0;

public:
    HRESULT Initialize(IMFMediaSource* src)
    {
        source = src;
        RETURN_IF_FAILED(MFCreateAttributes(&attr, 8));
        RETURN_IF_FAILED(attr->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE));
        RETURN_IF_FAILED(attr->SetUINT32(MF_DEVICESTREAM_STREAM_ID, 0));
        RETURN_IF_FAILED(attr->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1));
        RETURN_IF_FAILED(attr->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color));
        RETURN_IF_FAILED(MFCreateEventQueue(&queue));

        std::vector<ComPtr<IMFMediaType>> types;
        std::vector<IMFMediaType*> raw;
        for (auto& f : Formats)
        {
            ComPtr<IMFMediaType> t;
            RETURN_IF_FAILED(MFCreateMediaType(&t));
            t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
            MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, f.w, f.h);
            MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, Fps, 1);
            MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
            t->SetUINT32(MF_MT_DEFAULT_STRIDE, f.w);
            t->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE);
            t->SetUINT32(MF_MT_SAMPLE_SIZE, f.w * f.h * 3 / 2);
            t->SetUINT32(MF_MT_AVG_BITRATE, f.w * f.h * 3 / 2 * 8 * Fps);
            // Same tags as the physical camera's NV12 (frame-server MJPEG decode): full range, BT.601 matrix,
            // BT.709 primaries. The app writes full-range frames. (Was 16-235: looked darker than the real camera.)
            t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_0_255);
            t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT601);
            t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
            types.push_back(t);
            raw.push_back(t.Get());
        }
        RETURN_IF_FAILED(MFCreateStreamDescriptor(0, (DWORD)raw.size(), raw.data(), &descriptor));
        ComPtr<IMFMediaTypeHandler> handler;
        RETURN_IF_FAILED(descriptor->GetMediaTypeHandler(&handler));
        RETURN_IF_FAILED(handler->SetCurrentMediaType(raw[0]));
        attr->CopyAllItems(descriptor.Get());
        return S_OK;
    }

    IMFStreamDescriptor* Descriptor() { return descriptor.Get(); }
    bool IsRunning() { std::lock_guard<std::mutex> g(m); return state == MF_STREAM_STATE_RUNNING; }

    void SetAllocator(IUnknown* a)
    {
        std::lock_guard<std::mutex> g(m);
        allocator.Reset();
        if (a) a->QueryInterface(IID_PPV_ARGS(&allocator));
        Log("allocator %s", allocator ? "set" : "cleared");
    }

    ~MediaStream() { StopWorker(); }

    HRESULT Start(IMFMediaType* type)
    {
        StopWorker(); // restart with the (possibly new) format
        {
            std::lock_guard<std::mutex> g(m);
            if (shutdown) return MF_E_SHUTDOWN;
            ComPtr<IMFMediaType> t = type;
            if (!t)
            {
                ComPtr<IMFMediaTypeHandler> handler;
                descriptor->GetMediaTypeHandler(&handler);
                handler->GetCurrentMediaType(&t);
            }
            if (t) MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &width, &height);
            if (allocator && t)
            {
                HRESULT hr = allocator->InitializeSampleAllocator(8, t.Get());
                if (FAILED(hr)) Log("InitializeSampleAllocator 0x%08lx", hr);
            }
            state = MF_STREAM_STATE_RUNNING;
            frames = live = 0;
            running = true;
            worker = std::thread([this] { Run(); });
        }
        Bridge::SetStreaming(true);
        Log("stream start %ux%u", width, height);
        return queue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr);
    }

    HRESULT Stop()
    {
        {
            std::lock_guard<std::mutex> g(m);
            if (shutdown) return MF_E_SHUTDOWN;
            if (state == MF_STREAM_STATE_RUNNING) Log("stream stop after %llu frames (%llu live)", frames, live);
            state = MF_STREAM_STATE_STOPPED;
        }
        StopWorker();
        {
            std::lock_guard<std::mutex> g(m);
            if (allocator) allocator->UninitializeSampleAllocator();
        }
        Bridge::SetStreaming(false);
        return queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
    }

    void Shutdown()
    {
        StopWorker();
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return;
        shutdown = true;
        if (state == MF_STREAM_STATE_RUNNING) Bridge::SetStreaming(false);
        state = MF_STREAM_STATE_STOPPED;
        if (queue) queue->Shutdown();
        if (allocator) allocator->UninitializeSampleAllocator();
        allocator.Reset();
        source = nullptr;
    }

private:
    // Samples are delivered from a worker thread: a request is answered when the app publishes a new
    // frame (signalled through the frame event), so the consumer gets the camera's real 30 fps instead of
    // as many copies as it can pull. Without the app, a dark placeholder is paced at ~30 fps.
    std::thread worker;
    std::condition_variable cv;
    std::deque<ComPtr<IUnknown>> requests;
    std::atomic<bool> running{ false };

    void StopWorker()
    {
        {
            std::lock_guard<std::mutex> g(m);
            running = false;
            requests.clear();
        }
        cv.notify_all();
        if (worker.joinable() && worker.get_id() != std::this_thread::get_id()) worker.join();
    }

    void Run()
    {
        INT64 lastSeq = -1;
        ULONGLONG lastAt = 0;
        HANDLE ev = Bridge::FrameEvent();
        while (running)
        {
            ComPtr<IUnknown> token;
            {
                std::unique_lock<std::mutex> l(m);
                cv.wait(l, [&] { return !running || !requests.empty(); });
                if (!running) return;
                token = requests.front();
                requests.pop_front();
            }
            for (;;)
            {
                if (!running) return;
                INT64 seq = Bridge::FreshSeq();
                ULONGLONG now = GetTickCount64();
                if (seq > 0 && seq != lastSeq) break;               // a new frame is ready
                ULONGLONG limit = seq > 0 ? 100 : 33;                // app slow: repeat; no app: placeholder
                if (now - lastAt >= limit) break;
                DWORD wait = (DWORD)(limit - (now - lastAt));
                if (ev) WaitForSingleObject(ev, wait); else Sleep(wait < 5 ? wait : 5);
            }
            lastAt = GetTickCount64();
            std::lock_guard<std::mutex> g(m);
            if (!running || shutdown) return;
            HRESULT hr = Deliver(token.Get(), &lastSeq);
            if (FAILED(hr)) Log("deliver failed 0x%08lx", hr);
        }
    }

public:

    // IMFMediaEventGenerator - GetEvent may block, so never hold the lock while calling the queue.
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback* cb, IUnknown* st) override { auto q = Queue(); return q ? q->BeginGetEvent(cb, st) : MF_E_SHUTDOWN; }
    STDMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) override { auto q = Queue(); return q ? q->EndGetEvent(r, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP GetEvent(DWORD f, IMFMediaEvent** e) override { auto q = Queue(); return q ? q->GetEvent(f, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT s, const PROPVARIANT* v) override { auto q = Queue(); return q ? q->QueueEventParamVar(t, g, s, v) : MF_E_SHUTDOWN; }

    ComPtr<IMFMediaEventQueue> Queue() { std::lock_guard<std::mutex> g(m); return shutdown ? nullptr : queue; }

    // IMFMediaStream
    STDMETHODIMP GetMediaSource(IMFMediaSource** s) override
    {
        if (!s) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        if (shutdown || !source) return MF_E_SHUTDOWN;
        *s = source; source->AddRef();
        return S_OK;
    }
    STDMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** d) override
    {
        if (!d) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        return descriptor.CopyTo(d);
    }

    STDMETHODIMP RequestSample(IUnknown* token) override
    {
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        if (state != MF_STREAM_STATE_RUNNING) return MF_E_MEDIA_SOURCE_WRONGSTATE;
        requests.push_back(token);
        cv.notify_one();
        return S_OK;
    }

    // Called with the lock held, from the worker.
    HRESULT Deliver(IUnknown* token, INT64* lastSeq)
    {
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buffer;
        if (allocator && SUCCEEDED(allocator->AllocateSample(&sample)))
        {
            RETURN_IF_FAILED(sample->GetBufferByIndex(0, &buffer));
        }
        else
        {
            RETURN_IF_FAILED(MFCreateSample(&sample));
            RETURN_IF_FAILED(MFCreate2DMediaBuffer(width, height, MFVideoFormat_NV12.Data1, FALSE, &buffer));
            RETURN_IF_FAILED(sample->AddBuffer(buffer.Get()));
        }

        ComPtr<IMF2DBuffer2> b2;
        BYTE* scan0 = nullptr; LONG pitch = 0; BYTE* start = nullptr; DWORD len = 0;
        if (SUCCEEDED(buffer.As(&b2)) && SUCCEEDED(b2->Lock2DSize(MF2DBuffer_LockFlags_Write, &scan0, &pitch, &start, &len)))
        {
            BYTE* uv = scan0 + (INT64)pitch * height;
            if (Bridge::ReadLatest(width, height, scan0, pitch, uv, lastSeq)) live++;
            else
            {
                // No picture from the app (not running / still starting): dark grey.
                for (UINT32 y = 0; y < height; y++) memset(scan0 + (INT64)y * pitch, 28, width);
                for (UINT32 y = 0; y < height / 2; y++) memset(uv + (INT64)y * pitch, 128, width);
            }
            b2->Unlock2D();
        }
        else
        {
            BYTE* p = nullptr; DWORD max = 0;
            RETURN_IF_FAILED(buffer->Lock(&p, &max, nullptr));
            if (!Bridge::ReadLatest(width, height, p, width, p + (INT64)width * height, lastSeq))
            {
                memset(p, 28, (size_t)width * height);
                memset(p + (size_t)width * height, 128, (size_t)width * height / 2);
            }
            else live++;
            buffer->Unlock();
        }
        buffer->SetCurrentLength(width * height * 3 / 2);

        sample->SetSampleTime(MFGetSystemTime());
        sample->SetSampleDuration(10'000'000 / Fps);
        if (token) sample->SetUnknown(MFSampleExtension_Token, token);
        frames++;
        if (frames == 1 || frames % 900 == 0) Log("frames %llu (live %llu) %ux%u", frames, live, width, height);
        return queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get());
    }

    // IMFMediaStream2
    STDMETHODIMP SetStreamState(MF_STREAM_STATE value) override
    {
        MF_STREAM_STATE cur;
        { std::lock_guard<std::mutex> g(m); if (shutdown) return MF_E_SHUTDOWN; cur = state; }
        if (cur == value) return S_OK;
        switch (value)
        {
        case MF_STREAM_STATE_RUNNING: return Start(nullptr);
        case MF_STREAM_STATE_STOPPED: return Stop();
        case MF_STREAM_STATE_PAUSED: return MF_E_INVALID_STATE_TRANSITION;
        default: return E_INVALIDARG;
        }
    }
    STDMETHODIMP GetStreamState(MF_STREAM_STATE* v) override
    {
        if (!v) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        *v = state;
        return S_OK;
    }

    // IKsControl - no controls exposed.
    STDMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

    FORWARD_ATTRIBUTES(attr)
};

// ---------------------------------------------------------------------------------------------
// Source
// ---------------------------------------------------------------------------------------------
class MediaSource : public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFMediaSourceEx, IMFMediaSource, IMFMediaEventGenerator>,
                                        IMFGetService, IKsControl, IMFSampleAllocatorControl, IMFAttributes>
{
    ObjectCounter counter;
    std::mutex m;
    ComPtr<IMFAttributes> attr;
    ComPtr<IMFMediaEventQueue> queue;
    ComPtr<IMFPresentationDescriptor> descriptor;
    ComPtr<MediaStream> stream;
    bool shutdown = false;

public:
    HRESULT Initialize(IMFAttributes* from)
    {
        RETURN_IF_FAILED(MFCreateAttributes(&attr, 8));
        if (from) from->CopyAllItems(attr.Get());

        ComPtr<IMFSensorProfileCollection> profiles;
        if (SUCCEEDED(MFCreateSensorProfileCollection(&profiles)))
        {
            ComPtr<IMFSensorProfile> legacy;
            if (SUCCEEDED(MFCreateSensorProfile(KSCAMERAPROFILE_Legacy, 0, nullptr, &legacy)))
            {
                legacy->AddProfileFilter(0, L"((RES==;FRT<=30,1;SUT==))");
                profiles->AddProfile(legacy.Get());
            }
            attr->SetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, profiles.Get());
        }

        RETURN_IF_FAILED(MFCreateEventQueue(&queue));
        stream = Make<MediaStream>();
        if (!stream) return E_OUTOFMEMORY;
        RETURN_IF_FAILED(stream->Initialize(this));
        IMFStreamDescriptor* sds[] = { stream->Descriptor() };
        RETURN_IF_FAILED(MFCreatePresentationDescriptor(1, sds, &descriptor));
        Bridge::Get(); // create the shared memory and frame event early so the app can find them
        Bridge::FrameEvent();
        Log("source created");
        return S_OK;
    }

    ~MediaSource() { Log("source destroyed"); }

    // IMFMediaEventGenerator
    ComPtr<IMFMediaEventQueue> Queue() { std::lock_guard<std::mutex> g(m); return shutdown ? nullptr : queue; }
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback* cb, IUnknown* st) override { auto q = Queue(); return q ? q->BeginGetEvent(cb, st) : MF_E_SHUTDOWN; }
    STDMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) override { auto q = Queue(); return q ? q->EndGetEvent(r, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP GetEvent(DWORD f, IMFMediaEvent** e) override { auto q = Queue(); return q ? q->GetEvent(f, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT s, const PROPVARIANT* v) override { auto q = Queue(); return q ? q->QueueEventParamVar(t, g, s, v) : MF_E_SHUTDOWN; }

    // IMFMediaSource
    STDMETHODIMP GetCharacteristics(DWORD* c) override
    {
        if (!c) return E_POINTER;
        *c = MFMEDIASOURCE_IS_LIVE;
        return S_OK;
    }
    STDMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** pd) override
    {
        if (!pd) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        return descriptor->Clone(pd);
    }
    STDMETHODIMP Start(IMFPresentationDescriptor* pd, const GUID* timeFormat, const PROPVARIANT*) override
    {
        if (!pd) return E_INVALIDARG;
        if (timeFormat && *timeFormat != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;

        DWORD count = 0;
        RETURN_IF_FAILED(pd->GetStreamDescriptorCount(&count));
        for (DWORD i = 0; i < count; i++)
        {
            BOOL selected = FALSE;
            ComPtr<IMFStreamDescriptor> sd;
            RETURN_IF_FAILED(pd->GetStreamDescriptorByIndex(i, &selected, &sd));
            DWORD id = 0; sd->GetStreamIdentifier(&id);
            if (id != 0) return MF_E_INVALIDSTREAMNUMBER;
            bool wasRunning = stream->IsRunning();
            if (selected)
            {
                descriptor->SelectStream(0);
                ComPtr<IMFMediaTypeHandler> handler;
                ComPtr<IMFMediaType> type;
                RETURN_IF_FAILED(sd->GetMediaTypeHandler(&handler));
                RETURN_IF_FAILED(handler->GetCurrentMediaType(&type));
                ComPtr<IUnknown> unk;
                stream.As(&unk);
                RETURN_IF_FAILED(queue->QueueEventParamUnk(wasRunning ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, unk.Get()));
                RETURN_IF_FAILED(stream->Start(type.Get()));
            }
            else
            {
                descriptor->DeselectStream(0);
                if (wasRunning) stream->Stop();
            }
        }
        PROPVARIANT t; PropVariantInit(&t);
        t.vt = VT_I8; t.hVal.QuadPart = MFGetSystemTime();
        HRESULT hr = queue->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &t);
        PropVariantClear(&t);
        return hr;
    }
    STDMETHODIMP Stop() override
    {
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        if (stream->IsRunning()) stream->Stop();
        descriptor->DeselectStream(0);
        return queue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
    }
    STDMETHODIMP Pause() override { return MF_E_INVALID_STATE_TRANSITION; }
    STDMETHODIMP Shutdown() override
    {
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return S_OK;
        shutdown = true;
        if (stream) stream->Shutdown();
        if (queue) queue->Shutdown();
        Log("source shutdown");
        return S_OK;
    }

    // IMFMediaSourceEx
    STDMETHODIMP GetSourceAttributes(IMFAttributes** a) override
    {
        if (!a) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        return QueryInterface(IID_PPV_ARGS(a));
    }
    STDMETHODIMP GetStreamAttributes(DWORD id, IMFAttributes** a) override
    {
        if (!a) return E_POINTER;
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        if (id != 0) return MF_E_INVALIDSTREAMNUMBER;
        return stream.CopyTo(a);
    }
    STDMETHODIMP SetD3DManager(IUnknown*) override { return S_OK; } // CPU samples only

    // IMFGetService
    STDMETHODIMP GetService(REFGUID, REFIID, LPVOID* p) override { if (p) *p = nullptr; return MF_E_UNSUPPORTED_SERVICE; }

    // IMFSampleAllocatorControl
    STDMETHODIMP SetDefaultAllocator(DWORD id, IUnknown* a) override
    {
        std::lock_guard<std::mutex> g(m);
        if (shutdown) return MF_E_SHUTDOWN;
        if (id != 0) return MF_E_INVALIDSTREAMNUMBER;
        stream->SetAllocator(a);
        return S_OK;
    }
    STDMETHODIMP GetAllocatorUsage(DWORD outId, DWORD* inId, MFSampleAllocatorUsage* usage) override
    {
        if (!inId || !usage) return E_POINTER;
        if (outId != 0) return MF_E_INVALIDSTREAMNUMBER;
        *inId = outId;
        *usage = MFSampleAllocatorUsage_UsesProvidedAllocator;
        return S_OK;
    }

    // IKsControl - no controls exposed.
    STDMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

    FORWARD_ATTRIBUTES(attr)
};

// ---------------------------------------------------------------------------------------------
// Activator (what the CLSID creates) and class factory
// ---------------------------------------------------------------------------------------------
class Activator : public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFActivate, IMFAttributes>>
{
    ObjectCounter counter;
    std::mutex m;
    ComPtr<IMFAttributes> attr;
    ComPtr<MediaSource> source;

public:
    HRESULT Initialize()
    {
        RETURN_IF_FAILED(MFCreateAttributes(&attr, 4));
        return attr->SetGUID(MFT_TRANSFORM_CLSID_Attribute, CLSID_UgreenVCam);
    }

    STDMETHODIMP ActivateObject(REFIID riid, void** ppv) override
    {
        std::lock_guard<std::mutex> g(m);
        if (!source)
        {
            Log("activate");
            auto s = Make<MediaSource>();
            if (!s) return E_OUTOFMEMORY;
            RETURN_IF_FAILED(s->Initialize(attr.Get()));
            source = s;
        }
        return source.CopyTo(riid, ppv);
    }
    STDMETHODIMP ShutdownObject() override { return S_OK; }
    STDMETHODIMP DetachObject() override { std::lock_guard<std::mutex> g(m); source.Reset(); return S_OK; }

    FORWARD_ATTRIBUTES(attr)
};

class ClassFactory : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IClassFactory>
{
public:
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto a = Make<Activator>();
        if (!a) return E_OUTOFMEMORY;
        RETURN_IF_FAILED(a->Initialize());
        return a.CopyTo(riid, ppv);
    }
    STDMETHODIMP LockServer(BOOL lock) override { if (lock) g_objects++; else g_objects--; return S_OK; }
};

// ---------------------------------------------------------------------------------------------
// DLL exports
// ---------------------------------------------------------------------------------------------
BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) { g_module = module; DisableThreadLibraryCalls(module); }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, LPVOID* ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (clsid != CLSID_UgreenVCam) return CLASS_E_CLASSNOTAVAILABLE;
    auto f = Make<ClassFactory>();
    if (!f) return E_OUTOFMEMORY;
    return f.CopyTo(riid, ppv);
}

STDAPI DllCanUnloadNow() { return g_objects == 0 ? S_OK : S_FALSE; }

STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_module, path, MAX_PATH)) return HRESULT_FROM_WIN32(GetLastError());
    wchar_t key[128];
    swprintf_s(key, L"Software\\Classes\\CLSID\\%s\\InprocServer32", CLSID_String);
    HKEY h;
    LSTATUS s = RegCreateKeyExW(HKEY_LOCAL_MACHINE, key, 0, nullptr, 0, KEY_WRITE, nullptr, &h, nullptr);
    if (s != ERROR_SUCCESS) return HRESULT_FROM_WIN32(s);
    s = RegSetValueExW(h, nullptr, 0, REG_SZ, (const BYTE*)path, (DWORD)((wcslen(path) + 1) * sizeof(wchar_t)));
    if (s == ERROR_SUCCESS)
        s = RegSetValueExW(h, L"ThreadingModel", 0, REG_SZ, (const BYTE*)L"Both", (DWORD)(5 * sizeof(wchar_t)));
    RegCloseKey(h);
    if (s == ERROR_SUCCESS)
    {
        wchar_t clsKey[128];
        swprintf_s(clsKey, L"Software\\Classes\\CLSID\\%s", CLSID_String);
        RegSetKeyValueW(HKEY_LOCAL_MACHINE, clsKey, nullptr, REG_SZ, L"UGREEN Virtual Camera", (DWORD)(22 * sizeof(wchar_t)));
    }
    return HRESULT_FROM_WIN32(s);
}

STDAPI DllUnregisterServer()
{
    wchar_t key[128];
    swprintf_s(key, L"Software\\Classes\\CLSID\\%s", CLSID_String);
    LSTATUS s = RegDeleteTreeW(HKEY_LOCAL_MACHINE, key);
    return s == ERROR_SUCCESS || s == ERROR_FILE_NOT_FOUND ? S_OK : HRESULT_FROM_WIN32(s);
}
