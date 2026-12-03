import Foundation

extension UVCDevice {
    /// Apply `name=value` assignments with friendly semantics:
    ///  - `exposure=auto` / `focus=auto` / `white-balance=auto` flips the matching auto control
    ///  - a numeric value on those switches the auto control to manual first
    ///  - values are clamped to the camera's [min, max]
    ///  - `exposure` also accepts `1/60` (seconds) or `16ms`
    public func apply(_ assignments: [(String, String)], log: (String) -> Void = { print($0) }) throws {
        // Toggles first so later manual values are not overridden by auto mode.
        let ordered = assignments.filter { UVCControls.named($0.0)?.isToggle == true }
                    + assignments.filter { UVCControls.named($0.0)?.isToggle != true }

        for (name, raw) in ordered {
            guard let c = UVCControls.named(name) else { throw UVCError.badValue("未知控制项 \(name)") }
            let value = raw.trimmingCharacters(in: .whitespaces).lowercased()

            if c.isToggle {
                try setToggle(c, auto: try parseToggle(value), log: log)
                continue
            }
            if value == "auto" {
                guard let t = c.autoToggle.flatMap(UVCControls.named) else { throw UVCError.badValue("\(name) 没有自动模式") }
                try setToggle(t, auto: true, log: log)
                continue
            }
            guard let st = state(c) else { log("  - \(name): 摄像头不支持，跳过"); continue }
            if let t = c.autoToggle.flatMap(UVCControls.named), state(t) != nil {
                try setToggle(t, auto: false, log: log)
            }
            let n = try parseNumber(c, value)
            let clamped = Swift.min(Swift.max(n, st.min), st.max)
            if clamped != n { log("  ! \(name)=\(n) 超出范围 [\(st.min), \(st.max)]，已改为 \(clamped)") }
            try set(c, clamped)
            log("  \(name) = \(clamped)")
        }
    }

    /// Current settings as a preset dictionary (round-trips through `apply`).
    public func snapshot() -> [String: Any] {
        var out: [String: Any] = [:]
        let byName = Dictionary(uniqueKeysWithValues: states().map { ($0.def.name, $0) })
        for (name, st) in byName where !st.def.isToggle && st.canSet {
            if let t = st.def.autoToggle, let ts = byName[t], isAuto(ts) {
                out[name] = "auto"
            } else {
                out[name] = st.current
            }
        }
        return out
    }

    // MARK: - helpers

    private func isAuto(_ s: UVCControlState) -> Bool {
        s.def.name == "ae-mode" ? s.current != 1 : s.current != 0
    }

    private func setToggle(_ t: UVCControlDef, auto: Bool, log: (String) -> Void) throws {
        guard let st = state(t) else { return } // camera lacks this auto control: nothing to flip
        let v: Int
        if t.name == "ae-mode" {
            // GET_RES on AE mode is the bitmap of supported modes. Prefer aperture-priority (typical webcam "auto").
            let supported = st.res
            v = auto ? ([8, 2, 4].first { supported & $0 != 0 } ?? 8) : 1
        } else {
            v = auto ? 1 : 0
        }
        if st.current != v {
            try set(t, v)
            log("  \(t.name) = \(v)\(auto ? " (auto)" : " (manual)")")
        }
    }

    private func parseToggle(_ v: String) throws -> Bool {
        switch v {
        case "auto", "on", "1", "true": return true
        case "manual", "off", "0", "false": return false
        default: throw UVCError.badValue(v)
        }
    }

    private func parseNumber(_ c: UVCControlDef, _ v: String) throws -> Int {
        if c.name == "exposure" {
            if v.hasPrefix("1/"), let d = Double(v.dropFirst(2)), d > 0 { return Int((10_000 / d).rounded()) }
            if v.hasSuffix("ms"), let ms = Double(v.dropLast(2)) { return Int((ms * 10).rounded()) }
        }
        guard let n = Int(v) else { throw UVCError.badValue("\(c.name)=\(v)") }
        return n
    }
}

public struct Preset {
    public var vendorID: Int?
    public var productID: Int?
    public var controls: [(String, String)]

    public static func load(_ path: String) throws -> Preset {
        let data = try Data(contentsOf: URL(fileURLWithPath: path))
        guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw UVCError.badValue("preset 不是 JSON 对象")
        }
        var p = Preset(controls: [])
        if let dev = obj["device"] as? String { (p.vendorID, p.productID) = try parseDeviceID(dev) }
        let ctl = obj["controls"] as? [String: Any] ?? [:]
        p.controls = ctl.sorted { $0.key < $1.key }.map { ($0.key, "\($0.value)") }
        return p
    }

    public static func write(_ path: String, vendorID: Int, productID: Int, controls: [String: Any]) throws {
        let obj: [String: Any] = ["device": String(format: "%04X:%04X", vendorID, productID), "controls": controls]
        let data = try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys])
        try data.write(to: URL(fileURLWithPath: path))
    }
}

/// "1D6B:0102" -> (0x1D6B, 0x0102); "any" -> (nil, nil)
public func parseDeviceID(_ s: String) throws -> (Int?, Int?) {
    if s.lowercased() == "any" { return (nil, nil) }
    let parts = s.split(separator: ":").map { Int($0.replacingOccurrences(of: "0x", with: ""), radix: 16) }
    guard parts.count == 2, let v = parts[0], let p = parts[1] else { throw UVCError.badValue("设备 ID 应形如 1D6B:0102") }
    return (v, p)
}
