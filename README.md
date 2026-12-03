# UgreenCam：绿联 UGREEN Camera 4K 的 Windows 增强工具

[English](README.en.md) | 中文

给 **绿联 UGREEN Camera 4K** USB 摄像头（USB ID `1D6B:0102`）做的 Windows 托盘程序，附带一个虚拟摄像头。
解决这个摄像头开会时最烦人的几个问题：**对焦乱跑、参数被会议软件改掉、偏色、没法裁切和锐化**。

## 为什么要做这个

这个摄像头硬件不错（4K30 / 1080p60，自动对焦），但日常开会用很难受：

| 问题 | 原因（实测） |
|---|---|
| **对焦来回拉，人一动就糊** | 固件的自动对焦只看画面中央，人离得近时 ToF 测距和反差对焦会互相“打架”，大约每 2 秒拉一次焦 |
| **手动设的对焦会被改回去** | 摄像头出流时手动写对焦，约 1/6 的概率会在十几毫秒后被固件悄悄改回旧值 |
| **参数保不住** | Teams、浏览器等会议软件打开摄像头时会重置曝光、白平衡等参数；摄像头重新插拔后也会恢复默认 |
| **偏色** | 白平衡偏冷偏绿，暗部偏黄，蓝色 LED 拍出来发紫 |
| **没有厂商软件** | 绿联没有为它提供 Windows 控制软件，系统设置里能调的项很少 |
| **会议软件里不能裁切、放大、锐化** | 大多数会议软件只能选摄像头，不能做画面处理 |
| **调锐度会让摄像头掉线** | 写入锐度（Sharpness）会让摄像头固件断开 USB 并重启（约 0.6 秒） |

## 它能做什么

- **一键对焦并锁定**：先让摄像头对好焦，再锁定在这个位置，开会期间不再拉焦。
- **点哪里对哪里**：在预览窗口里点一下，程序用软件反差检测对焦到那个位置（约 3 秒），然后锁定。
- **对焦写入有校验**：每次写对焦都会读回检查，被固件改回就重写。
- **保持参数**：曝光、白平衡、亮度等被别的程序改掉后自动改回；摄像头重新插上后自动恢复。
- **会议开始时自动对焦**：检测到会议软件打开摄像头时，自动“对焦一次并锁定”。
- **虚拟摄像头“UGREEN 虚拟摄像头”**：在会议软件里选它，看到的就是处理后的画面。处理包括：
  - 放大（1–3 倍）、平移、镜像，可用 4K 采集让放大后更清晰
  - 锐化（带降噪阈值）
  - 亮度、对比度、饱和度
  - 色温、色调（色温只作用于中高亮度，暗部不会被染色）
- **控制面板**：所有 UVC 硬件参数都能调（锐度除外），可以保存成预设。
- **快捷键**：不用打开窗口就能对焦、锁定。
- 原来的“UGREEN Camera 4K”照常可用。虚拟摄像头使用时，“相机”等其它程序仍然可以同时打开实体摄像头。

## 系统要求

- Windows 11（虚拟摄像头用到 Windows 11 才有的 `MFCreateVirtualCamera`）。只用托盘控制功能的话，Windows 10 也可以。
- [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)（x64，选 “.NET Desktop Runtime”）
- 绿联 UGREEN Camera 4K，**插在 USB 3 口上**

## 安装

1. 编译出 `dist\` 目录（见下文“从源码编译”），或者从 Releases 下载已编译好的版本（如果有）。
2. 把整个 `dist` 文件夹放到任意位置，例如 `D:\Tools\UgreenCam\`。需要的文件：
   ```
   UgreenCam.exe
   vcam\UgreenVCam.dll
   vcam\install-vcam.ps1
   ```
3. 双击 `UgreenCam.exe`，任务栏右下角会出现托盘图标。
4. 要用虚拟摄像头的话：托盘图标右键 → **虚拟摄像头 / 画面处理** → **安装虚拟摄像头组件…**，同意管理员授权。
   这一步会把 DLL 复制到 `C:\Program Files\UgreenCam` 并注册。每台电脑只需要装一次。
5. 想开机自动运行：托盘图标右键 → 勾选 **开机自动启动**。

换电脑时，复制 `dist` 文件夹，再按第 3–5 步做一遍即可。
设置保存在 `%APPDATA%\UgreenCam\settings.json`，要带走设置就把这个文件也复制过去。

## 使用

### 托盘菜单（右键托盘图标）

- **对焦**：对焦一次并锁定 / 锁定当前位置 / 恢复自动对焦 / 按距离预设
- **虚拟摄像头 / 画面处理**：打开处理窗口、安装或卸载虚拟摄像头组件、查看运行状态
- **预设**：应用之前保存的参数组合
- **保持参数**：开启后，被改掉的参数自动改回
- **控制面板**：调整所有硬件参数、保存预设
- **开机自动启动**

### 快捷键

| 快捷键 | 作用 |
|---|---|
| Ctrl+Alt+F | 对焦一次并锁定 |
| Ctrl+Alt+L | 锁定当前对焦位置 |
| Ctrl+Alt+U | 恢复自动对焦 |
| Ctrl+Alt+P | 预览窗口（点选对焦） |
| Ctrl+Alt+V | 画面处理 / 虚拟摄像头 |

### 推荐用法

1. 坐到平时开会的位置，按 **Ctrl+Alt+P** 打开预览，点一下自己的脸，等它对好焦并锁定。
   换了座位或距离以后要重新对焦一次。
2. 按 **Ctrl+Alt+V** 打开画面处理，调构图、锐化和颜色。改动立即生效并自动保存。
3. 在 Teams、Zoom、腾讯会议、浏览器等软件里，摄像头选 **“UGREEN 虚拟摄像头”**。

### 说明

- 虚拟摄像头输出 1920×1080 / 1280×720 / 640×360，30fps。没有程序使用它时，实体摄像头不会被打开。
- 会议软件刚打开虚拟摄像头时，前 0.5–1.5 秒是深灰色画面，之后出现正常画面。
- 预览窗口打开时，OBS、ffmpeg 等 DirectShow 程序打不开实体摄像头。预览空闲 60 秒会自动关闭。
- Teams 设置页里的摄像头预览可能显示不出来，但正式通话里画面正常。

## 从源码编译

需要：
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Visual Studio 2022 Build Tools，并勾选 “使用 C++ 的桌面开发”（编译虚拟摄像头 DLL 用）

```powershell
powershell -ExecutionPolicy Bypass -File vcam\build.ps1          # 编译虚拟摄像头 DLL → vcam\bin\UgreenVCam.dll
powershell -ExecutionPolicy Bypass -File publish.ps1 -Restart    # 发布到 dist\ 并启动（先退出正在运行的托盘程序）
dotnet run --project app\tests\SmokeTest                         # 在真实摄像头上跑冒烟测试
```

## 目录结构

| 路径 | 内容 |
|---|---|
| `app/UgreenCam/` | 托盘程序（C#，WinForms + WinRT Media Capture） |
| `app/UgreenCam/Video/` | 采集、画面处理（NV12）、和虚拟摄像头之间的共享内存 |
| `app/UgreenCam/Focus/` | 点选对焦（软件反差检测） |
| `vcam/` | 虚拟摄像头媒体源（C++，Media Foundation），以及安装脚本 |
| `tools/windows/` | 命令行工具：`uvc-ctl.ps1` 读写 UVC 参数，`focus-test.ps1` 对焦测试 |
| `mac/` | macOS 命令行工具 `uvcctl`（Swift + IOKit），调整 UVC 参数 |
| `presets/` | 参数预设示例 |

## 工作原理

- **硬件控制**：通过 UVC 控制命令读写摄像头参数（DirectShow `IAMCameraControl` / `IAMVideoProcAmp`），在后台线程执行，带超时保护，摄像头卡住时托盘程序不会跟着卡死。
- **虚拟摄像头**：`UgreenVCam.dll` 是一个 Media Foundation 媒体源，通过 `MFCreateVirtualCamera` 注册，由系统的 Frame Server 服务加载。
  托盘程序以共享只读方式打开实体摄像头，取得 NV12 画面，在 CPU 上处理（1080p 约 1–5 ms/帧），
  再通过共享内存 `Global\UgreenCamVirtualCamera` 交给媒体源。
- **色彩**：输出使用全范围（0–255）BT.601 NV12，和实体摄像头一致，所以亮度、对比度和原摄像头相同。
  默认的色温 +7、色调 −3 是用 SpyderCheckr 48 色卡校准得到的。

## 摄像头实测数据

| 项 | 结果 |
|---|---|
| USB ID | `1D6B:0102`（Linux Foundation 的 VID，说明内部是嵌入式 Linux + UVC gadget 固件） |
| 连接 | USB 3 |
| MJPEG | 3840×2160 / 2592×1520 / 2560×1440 / 2048×1536 @ ≤30fps；1920×1080 @ 60fps |
| YUYV | 同样声明到 4K30、1080p60，只有 USB 3 带宽够用 |

| UVC 控制项 | 范围 | 默认 | 自动 |
|---|---|---|---|
| Brightness | 0–100 | 50 | – |
| Contrast | 0–100 | 50 | – |
| Hue | 0–64 | 32 | ✔ |
| Saturation | 0–80 | 40 | – |
| Sharpness | 0–60 | 30 | –（写入会让摄像头重启） |
| Gamma | 0–6 | 4 | – |
| White Balance | 0–64（不是开尔文） | 32 | ✔ |
| Backlight Comp. | 0–80 | 40 | – |
| Gain | 0–80 | 40 | – |
| Zoom（数码） | 100–300 | 100 | – |
| Exposure | −13…−2（log₂ 秒） | −5 | ✔ |
| Focus | 0–128 | 50 | ✔ |
| 抗闪烁 | 0 关 / 1 50Hz / 2 60Hz / 3 自动 | 1 | – |

- 对焦参考值：约 60 cm ≈ 45，约 30 cm ≈ 50–52。
- 手动写对焦后约 145 ms 画面开始变化，200 ms 内稳定。
- 自动对焦只在摄像头出流时工作，空闲时对焦不会动。

## 命令行工具

### Windows

```powershell
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1                                      # 列出所有参数
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1 -Set Exposure=-6,Focus=60,WhiteBalance=40
powershell -ExecutionPolicy Bypass -File tools\windows\uvc-ctl.ps1 -Set Exposure=auto,Focus=auto
```

### macOS（需要 Xcode Command Line Tools）

```sh
cd mac
swift build -c release
.build/release/uvcctl devices
.build/release/uvcctl list
.build/release/uvcctl set exposure=1/60 focus=auto white-balance=40
.build/release/uvcctl save ../presets/my.json
.build/release/uvcctl watch ../presets/ugreen-4k.json      # 插入摄像头时自动应用预设
```

`exposure` 可以写 `auto`、`1/60`、`16ms` 或原始值（100 µs 为单位）。

## 许可证

[MIT](LICENSE)

## 声明

这是个人项目，与绿联（UGREEN）公司无关。“UGREEN” 是其所有者的商标。
