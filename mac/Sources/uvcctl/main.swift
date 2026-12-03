import Foundation
import IOKit
import UVCKit

let usage = """
uvcctl — 在 macOS 上读写 UVC 摄像头参数（曝光/对焦/白平衡/锐度…）

用法:
  uvcctl devices                         列出所有 UVC 摄像头
  uvcctl list                            列出控制项（范围/默认/当前值）
  uvcctl set k=v [k=v ...]               设置，例如:
        uvcctl set exposure=1/60 focus=auto white-balance=40 sharpness=40
  uvcctl save <preset.json>              把当前参数保存为预设
  uvcctl apply <preset.json>             应用预设
  uvcctl watch <preset.json> [--interval 秒]
                                         常驻：摄像头插入时自动应用预设；可选定期重新应用

选项:
  --device VID:PID   默认 1D6B:0102（UGREEN Camera 4K），any 表示第一个 UVC 摄像头

控制项: \(UVCControls.all.map(\.name).joined(separator: ", "))
"""

var args = Array(CommandLine.arguments.dropFirst())

func takeOption(_ name: String) -> String? {
    guard let i = args.firstIndex(of: name), i + 1 < args.count else { return nil }
    let v = args[i + 1]
    args.removeSubrange(i...(i + 1))
    return v
}

func fail(_ msg: String) -> Never {
    FileHandle.standardError.write((msg + "\n").data(using: .utf8)!)
    exit(1)
}

func pad(_ s: String, _ n: Int) -> String { s.count >= n ? s : s + String(repeating: " ", count: n - s.count) }

let deviceArg = takeOption("--device") ?? "1D6B:0102"
let interval = takeOption("--interval").flatMap(Double.init)
let (vid, pid): (Int?, Int?)
do { (vid, pid) = try parseDeviceID(deviceArg) } catch { fail("\(error)") }

func openDevice(_ v: Int?, _ p: Int?) -> UVCDevice {
    do { return try UVCDevice.open(vendorID: v, productID: p) } catch { fail("\(error)") }
}

func printList(_ dev: UVCDevice) {
    print("\(dev.name)  [\(String(format: "%04X:%04X", dev.vendorID, dev.productID))]  VC if=\(dev.interfaceNumber) CT=\(dev.cameraTerminalID) PU=\(dev.processingUnitID)")
    print(pad("control", 20) + pad("min", 8) + pad("max", 8) + pad("step", 6) + pad("def", 8) + pad("cur", 8) + "note")
    for s in dev.states() {
        print(pad(s.def.name, 20) + pad("\(s.min)", 8) + pad("\(s.max)", 8) + pad("\(s.res)", 6)
              + pad("\(s.defaultValue)", 8) + pad("\(s.current)", 8) + (s.canSet ? "" : "[只读] ") + s.def.note)
    }
}

func applyPreset(_ path: String) {
    do {
        let p = try Preset.load(path)
        let dev = openDevice(p.vendorID ?? vid, p.productID ?? pid)
        print("应用预设 \(path) → \(dev.name)")
        try dev.apply(p.controls)
    } catch { print("应用失败: \(error)") }
}

/// Re-applies the preset whenever a matching camera is plugged in.
final class AttachWatcher {
    private let port = IONotificationPortCreate(kIOMainPortDefault)
    private var iterator: io_iterator_t = 0
    private let onAttach: () -> Void

    init(vendorID: Int?, productID: Int?, onAttach: @escaping () -> Void) {
        self.onAttach = onAttach
        let dict = IOServiceMatching("IOUSBHostDevice") as NSMutableDictionary
        if let vendorID { dict["idVendor"] = vendorID }
        if let productID { dict["idProduct"] = productID }
        CFRunLoopAddSource(CFRunLoopGetMain(), IONotificationPortGetRunLoopSource(port).takeUnretainedValue(), .defaultMode)
        let ctx = Unmanaged.passUnretained(self).toOpaque()
        IOServiceAddMatchingNotification(port, kIOFirstMatchNotification, dict as CFDictionary, { refcon, it in
            Unmanaged<AttachWatcher>.fromOpaque(refcon!).takeUnretainedValue().drain(it)
        }, ctx, &iterator)
        drain(iterator) // arms the notification and handles an already-connected camera
    }

    private func drain(_ it: io_iterator_t) {
        var found = false
        while case let s = IOIteratorNext(it), s != 0 { IOObjectRelease(s); found = true }
        // Give the camera's firmware a moment to finish booting before sending controls.
        if found { DispatchQueue.main.asyncAfter(deadline: .now() + 2, execute: onAttach) }
    }
}

switch args.first {
case "devices":
    for d in UVCDevice.list() { print(String(format: "%04X:%04X  ", d.vendorID, d.productID) + d.name) }

case "list", nil:
    printList(openDevice(vid, pid))

case "set":
    let pairs = args.dropFirst().map { a -> (String, String) in
        let kv = a.split(separator: "=", maxSplits: 1).map(String.init)
        guard kv.count == 2 else { fail("参数应为 key=value: \(a)") }
        return (kv[0], kv[1])
    }
    let dev = openDevice(vid, pid)
    do { try dev.apply(pairs) } catch { fail("\(error)") }

case "save":
    guard args.count >= 2 else { fail(usage) }
    let dev = openDevice(vid, pid)
    do {
        try Preset.write(args[1], vendorID: dev.vendorID, productID: dev.productID, controls: dev.snapshot())
        print("已保存到 \(args[1])")
    } catch { fail("\(error)") }

case "apply":
    guard args.count >= 2 else { fail(usage) }
    applyPreset(args[1])

case "watch":
    guard args.count >= 2 else { fail(usage) }
    let path = args[1]
    let p = (try? Preset.load(path)) ?? Preset(controls: [])
    let watcher = AttachWatcher(vendorID: p.vendorID ?? vid, productID: p.productID ?? pid) { applyPreset(path) }
    if let interval, interval > 0 {
        Timer.scheduledTimer(withTimeInterval: interval, repeats: true) { _ in applyPreset(path) }
    }
    print("监听中（Ctrl+C 退出）…")
    withExtendedLifetime(watcher) { CFRunLoopRun() }

default:
    print(usage)
}
