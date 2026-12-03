import Foundation

public enum UVCUnit { case camera, processing }

/// One UVC 1.1/1.5 control (Camera Terminal or Processing Unit).
public struct UVCControlDef {
    public let name: String
    public let unit: UVCUnit
    public let selector: UInt8
    public let size: Int
    public let signed: Bool
    public let note: String
    /// Name of the auto-mode control that must be switched to manual before this value takes effect.
    public let autoToggle: String?

    public var isToggle: Bool { UVCControls.all.contains { $0.autoToggle == name } }
}

public enum UVCControls {
    public static let all: [UVCControlDef] = [
        // Camera Terminal
        .init(name: "ae-mode", unit: .camera, selector: 0x02, size: 1, signed: false, note: "1=manual 2=auto 4=shutter-prio 8=aperture-prio", autoToggle: nil),
        .init(name: "ae-priority", unit: .camera, selector: 0x03, size: 1, signed: false, note: "0=constant fps 1=may drop fps", autoToggle: nil),
        .init(name: "exposure", unit: .camera, selector: 0x04, size: 4, signed: false, note: "单位 100µs；可写 1/60 或 16ms", autoToggle: "ae-mode"),
        .init(name: "focus-auto", unit: .camera, selector: 0x08, size: 1, signed: false, note: "0/1", autoToggle: nil),
        .init(name: "focus", unit: .camera, selector: 0x06, size: 2, signed: false, note: "", autoToggle: "focus-auto"),
        .init(name: "zoom", unit: .camera, selector: 0x0B, size: 2, signed: false, note: "数码变焦", autoToggle: nil),
        // Processing Unit
        .init(name: "brightness", unit: .processing, selector: 0x02, size: 2, signed: true, note: "", autoToggle: nil),
        .init(name: "contrast", unit: .processing, selector: 0x03, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "hue-auto", unit: .processing, selector: 0x10, size: 1, signed: false, note: "0/1", autoToggle: nil),
        .init(name: "hue", unit: .processing, selector: 0x06, size: 2, signed: true, note: "", autoToggle: "hue-auto"),
        .init(name: "saturation", unit: .processing, selector: 0x07, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "sharpness", unit: .processing, selector: 0x08, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "gamma", unit: .processing, selector: 0x09, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "white-balance-auto", unit: .processing, selector: 0x0B, size: 1, signed: false, note: "0/1", autoToggle: nil),
        .init(name: "white-balance", unit: .processing, selector: 0x0A, size: 2, signed: false, note: "", autoToggle: "white-balance-auto"),
        .init(name: "backlight", unit: .processing, selector: 0x01, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "gain", unit: .processing, selector: 0x04, size: 2, signed: false, note: "", autoToggle: nil),
        .init(name: "power-line", unit: .processing, selector: 0x05, size: 1, signed: false, note: "0=off 1=50Hz 2=60Hz", autoToggle: nil),
    ]

    public static func named(_ n: String) -> UVCControlDef? {
        all.first { $0.name.caseInsensitiveCompare(n) == .orderedSame }
    }
}

public struct UVCControlState {
    public let def: UVCControlDef
    public let min: Int, max: Int, res: Int, defaultValue: Int, current: Int
    public let canSet: Bool
}
