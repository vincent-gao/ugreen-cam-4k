# UgreenCam: a Windows companion for the UGREEN Camera 4K

English | [中文](README.md)

A Windows tray app plus a virtual camera for the **UGREEN Camera 4K** USB webcam (USB ID `1D6B:0102`).
It fixes the things that make this camera annoying in video calls: **focus hunting, settings reset by meeting apps,
color casts, and no way to crop or sharpen**.

## Why

The hardware is good (4K30 / 1080p60, autofocus), but everyday use in meetings is frustrating:

| Problem | Cause (measured) |
|---|---|
| **Focus keeps hunting; you blur whenever you move** | The firmware autofocus only looks at the center of the frame. At close range its ToF ranging and contrast detection fight each other, pulling focus roughly every 2 seconds |
| **Manual focus gets reverted** | While streaming, about 1 in 6 manual focus writes is silently reverted by the firmware a few milliseconds later |
| **Settings don't stick** | Teams, browsers and other meeting apps reset exposure, white balance etc. when they open the camera; replugging restores defaults |
| **Color casts** | White balance is cool and greenish, shadows turn yellow, blue LEDs look purple |
| **No vendor software** | UGREEN ships no Windows control app; Windows settings expose only a few controls |
| **No crop, zoom or sharpening in meeting apps** | Most meeting apps only let you pick a camera |
| **Changing sharpness disconnects the camera** | Writing the Sharpness control makes the firmware drop off USB and reboot (~0.6 s) |

## Features

- **Focus once and lock**: let the camera focus, then lock it there so it stops hunting during the call.
- **Click to focus**: click anywhere in the preview window. The app focuses on that spot with software contrast detection (~3 s), then locks.
- **Verified focus writes**: every focus write is read back and rewritten if the firmware reverts it.
- **Keep settings**: exposure, white balance, brightness etc. are restored automatically when another app changes them, and reapplied when the camera is replugged.
- **Auto-focus when a meeting starts**: when a meeting app opens the camera, the app can run "focus once and lock" automatically.
- **Virtual camera "UGREEN 虚拟摄像头"** (UGREEN Virtual Camera): select it in your meeting app to get the processed image. Processing:
  - Zoom (1–3×), pan, mirror; optional 4K capture for sharper zoom
  - Sharpening with a noise threshold
  - Brightness, contrast, saturation
  - Color temperature and tint (applied to mid-tones and highlights only, so shadows stay neutral)
- **Control panel**: every UVC hardware control (except sharpness), with savable presets.
- **Global hotkeys** for focus without opening any window.
- The original "UGREEN Camera 4K" keeps working. While the virtual camera is in use, other apps such as Windows Camera can still open the physical camera.

The UI is in Chinese.

## Requirements

- Windows 11 (the virtual camera uses `MFCreateVirtualCamera`, which is Windows 11 only). The tray controls alone also run on Windows 10.
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64)
- UGREEN Camera 4K **on a USB 3 port**

## Install

1. Build the `dist\` folder (see "Build from source"), or download a prebuilt release if one is available.
2. Put the `dist` folder anywhere, e.g. `D:\Tools\UgreenCam\`. It needs:
   ```
   UgreenCam.exe
   vcam\UgreenVCam.dll
   vcam\install-vcam.ps1
   ```
3. Run `UgreenCam.exe`. A tray icon appears in the notification area.
4. For the virtual camera: right-click the tray icon → **虚拟摄像头 / 画面处理** (Virtual camera / Processing) →
   **安装虚拟摄像头组件…** (Install virtual camera component) and accept the admin prompt.
   This copies the DLL to `C:\Program Files\UgreenCam` and registers it. Once per PC.
5. To start with Windows: right-click the tray icon → tick **开机自动启动** (Start with Windows).

To move to another PC, copy the `dist` folder and repeat steps 3–5.
Settings live in `%APPDATA%\UgreenCam\settings.json`; copy that file too to keep them.

## Usage

### Tray menu (right-click the tray icon)

- **对焦 (Focus)**: focus once and lock / lock current position / back to autofocus / distance presets
- **虚拟摄像头 / 画面处理 (Virtual camera / Processing)**: open the processing window, install or remove the virtual camera, status
- **预设 (Presets)**: apply a saved set of settings
- **保持参数 (Keep settings)**: restore settings changed by other apps
- **控制面板 (Control panel)**: all hardware controls, save presets
- **开机自动启动 (Start with Windows)**

### Hotkeys

| Hotkey | Action |
|---|---|
| Ctrl+Alt+F | Focus once and lock |
| Ctrl+Alt+L | Lock current focus position |
| Ctrl+Alt+U | Back to autofocus |
| Ctrl+Alt+P | Preview window (click to focus) |
| Ctrl+Alt+V | Processing / virtual camera |

### Suggested workflow

1. Sit where you usually sit for calls, press **Ctrl+Alt+P**, click your face and wait for it to focus and lock.
   Refocus after changing seat or distance.
2. Press **Ctrl+Alt+V** and adjust framing, sharpening and color. Changes apply immediately and are saved.
3. In Teams, Zoom, browsers etc., select **"UGREEN 虚拟摄像头"** as the camera.

### Notes

- The virtual camera outputs 1920×1080 / 1280×720 / 640×360 at 30 fps. The physical camera is opened only while something uses the virtual camera.
- For the first 0.5–1.5 s after a meeting app opens the virtual camera it shows dark grey, then the live image.
- While the preview window is open, DirectShow apps (OBS, ffmpeg) cannot open the physical camera. The preview closes after 60 s idle.
- The camera preview on Teams' settings page may stay blank; video in actual calls works.

## Build from source

Requires:
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Visual Studio 2022 Build Tools with "Desktop development with C++" (for the virtual camera DLL)

```powershell
powershell -ExecutionPolicy Bypass -File vcam\build.ps1          # build the virtual camera DLL -> vcam\bin\UgreenVCam.dll
powershell -ExecutionPolicy Bypass -File publish.ps1 -Restart    # publish to dist\ and start it (quit the running tray app first)
dotnet run --project app\tests\SmokeTest                         # smoke test against the real camera
```

## Layout

| Path | Contents |
|---|---|
| `app/UgreenCam/` | Tray app (C#, WinForms + WinRT Media Capture) |
| `app/UgreenCam/Video/` | Capture, NV12 processing, shared memory to the virtual camera |
| `app/UgreenCam/Focus/` | Click-to-focus (software contrast detection) |
| `vcam/` | Virtual camera media source (C++, Media Foundation) and installer script |
| `tools/windows/` | CLI tools: `uvc-ctl.ps1` reads/writes UVC controls, `focus-test.ps1` focus tests |
| `mac/` | macOS CLI `uvcctl` (Swift + IOKit) for UVC controls |
| `presets/` | Example preset |

## How it works

- **Hardware controls**: UVC controls via DirectShow `IAMCameraControl` / `IAMVideoProcAmp`, on a worker thread with timeouts so a stuck camera can't freeze the tray app.
- **Virtual camera**: `UgreenVCam.dll` is a Media Foundation media source registered with `MFCreateVirtualCamera` and loaded by the Windows Frame Server.
  The tray app opens the physical camera in shared read-only mode, gets NV12 frames, processes them on the CPU (~1–5 ms per 1080p frame),
  and hands them to the media source through the shared memory section `Global\UgreenCamVirtualCamera`.
- **Color**: output is full-range (0–255) BT.601 NV12, the same as the physical camera, so brightness and contrast match it.
  The default color temperature +7 / tint −3 came from a calibration against a SpyderCheckr 48 chart.

## Camera measurements

| Item | Result |
|---|---|
| USB ID | `1D6B:0102` (the Linux Foundation vendor ID: the camera runs embedded Linux with a UVC gadget) |
| Link | USB 3 |
| MJPEG | 3840×2160 / 2592×1520 / 2560×1440 / 2048×1536 @ ≤30 fps; 1920×1080 @ 60 fps |
| YUYV | Also declared up to 4K30 and 1080p60; only USB 3 has the bandwidth |

| UVC control | Range | Default | Auto |
|---|---|---|---|
| Brightness | 0–100 | 50 | – |
| Contrast | 0–100 | 50 | – |
| Hue | 0–64 | 32 | ✔ |
| Saturation | 0–80 | 40 | – |
| Sharpness | 0–60 | 30 | – (writing it reboots the camera) |
| Gamma | 0–6 | 4 | – |
| White Balance | 0–64 (not Kelvin) | 32 | ✔ |
| Backlight Comp. | 0–80 | 40 | – |
| Gain | 0–80 | 40 | – |
| Zoom (digital) | 100–300 | 100 | – |
| Exposure | −13…−2 (log₂ seconds) | −5 | ✔ |
| Focus | 0–128 | 50 | ✔ |
| Power line frequency | 0 off / 1 50 Hz / 2 60 Hz / 3 auto | 1 | – |

- Focus reference: ~60 cm ≈ 45, ~30 cm ≈ 50–52.
- After a manual focus write the image starts changing after ~145 ms and settles within 200 ms.
- Autofocus only runs while the camera is streaming.

## Command-line tools

### Windows

```powershell
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1                                      # list all controls
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1 -Set Exposure=-6,Focus=60,WhiteBalance=40
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1 -Set Exposure=auto,Focus=auto
```

### macOS (needs Xcode Command Line Tools)

```sh
cd mac
swift build -c release
.build/release/uvcctl devices
.build/release/uvcctl list
.build/release/uvcctl set exposure=1/60 focus=auto white-balance=40
.build/release/uvcctl save ../presets/my.json
.build/release/uvcctl watch ../presets/ugreen-4k.json      # apply the preset whenever the camera is plugged in
```

`exposure` accepts `auto`, `1/60`, `16ms` or a raw value in 100 µs units.

## License

[MIT](LICENSE)

## Disclaimer

Personal project, not affiliated with UGREEN. "UGREEN" is a trademark of its owner.
