import Foundation
import IOKit
import IOKit.usb
import IOKit.usb.IOUSBLib

public struct UVCDeviceSummary {
    public let vendorID: Int, productID: Int, name: String
}

/// Sends UVC class-specific control requests to the VideoControl interface.
/// No device open/seize is needed, so it works while Zoom/FaceTime/OBS are streaming.
public final class UVCDevice {
    public let vendorID: Int
    public let productID: Int
    public let name: String
    public let interfaceNumber: UInt8
    public let cameraTerminalID: UInt8
    public let processingUnitID: UInt8
    private let iface: COMRef<IOUSBInterfaceInterface190>

    enum Req: UInt8 { case setCur = 0x01, getCur = 0x81, getMin = 0x82, getMax = 0x83, getRes = 0x84, getInfo = 0x86, getDef = 0x87 }

    private init(vid: Int, pid: Int, name: String, ifNum: UInt8, ct: UInt8, pu: UInt8, iface: COMRef<IOUSBInterfaceInterface190>) {
        vendorID = vid; productID = pid; self.name = name
        interfaceNumber = ifNum; cameraTerminalID = ct; processingUnitID = pu; self.iface = iface
    }

    deinit { _ = iface.pointee?.pointee.Release(iface) }

    /// Every USB device that exposes a UVC VideoControl interface.
    public static func list() -> [UVCDeviceSummary] {
        matchingUSBDevices(vendorID: nil, productID: nil).compactMap { dev in
            defer { IOObjectRelease(dev) }
            guard let vc = videoControlInterface(of: dev) else { return nil }
            IOObjectRelease(vc)
            return UVCDeviceSummary(vendorID: intProperty(dev, "idVendor") ?? 0,
                                    productID: intProperty(dev, "idProduct") ?? 0,
                                    name: productName(dev))
        }
    }

    public static func open(vendorID: Int?, productID: Int?) throws -> UVCDevice {
        for dev in matchingUSBDevices(vendorID: vendorID, productID: productID) {
            defer { IOObjectRelease(dev) }
            guard let vc = videoControlInterface(of: dev) else { continue }
            defer { IOObjectRelease(vc) }

            // Defaults match the Linux f_uvc gadget layout (CT=1, PU=2) this camera appears to use.
            var ifNum = UInt8(intProperty(vc, "bInterfaceNumber") ?? 0)
            var ct: UInt8 = 1, pu: UInt8 = 2
            if let ids = try? parseUnitIDs(device: dev) {
                ifNum = ids.ifNum; ct = ids.ct; pu = ids.pu
            }
            let iface: COMRef<IOUSBInterfaceInterface190> =
                try queryPlugin(service: vc, type: USBUUID.interfaceUserClient, iid: USBUUID.interfaceInterface190)
            return UVCDevice(vid: intProperty(dev, "idVendor") ?? 0, pid: intProperty(dev, "idProduct") ?? 0,
                             name: productName(dev), ifNum: ifNum, ct: ct, pu: pu, iface: iface)
        }
        let id = [vendorID, productID].map { $0.map { String(format: "%04X", $0) } ?? "*" }.joined(separator: ":")
        throw UVCError.notFound(id)
    }

    private static func productName(_ dev: io_service_t) -> String {
        stringProperty(dev, "USB Product Name") ?? stringProperty(dev, "kUSBProductString") ?? "USB Camera"
    }

    /// Walk the configuration descriptor to find the VC interface number, Camera Terminal ID and Processing Unit ID.
    private static func parseUnitIDs(device: io_service_t) throws -> (ifNum: UInt8, ct: UInt8, pu: UInt8) {
        let dev: COMRef<IOUSBDeviceInterface> =
            try queryPlugin(service: device, type: USBUUID.deviceUserClient, iid: USBUUID.deviceInterface)
        defer { _ = dev.pointee?.pointee.Release(dev) }

        var cfg: IOUSBConfigurationDescriptorPtr?
        let kr = dev.pointee!.pointee.GetConfigurationDescriptorPtr(dev, 0, &cfg)
        guard kr == KERN_SUCCESS, let cfg else { throw UVCError.io("GetConfigurationDescriptorPtr", kr) }

        let total = Int(UInt16(littleEndian: cfg.pointee.wTotalLength))
        let b = UnsafeBufferPointer(start: UnsafeRawPointer(cfg).assumingMemoryBound(to: UInt8.self), count: total)

        var ifNum: UInt8?, ct: UInt8?, pu: UInt8?
        var inVC = false
        var off = 0
        while off + 2 <= total {
            let len = Int(b[off])
            guard len >= 2, off + len <= total else { break }
            switch b[off + 1] {
            case 0x04 where len >= 7: // INTERFACE
                inVC = b[off + 5] == 0x0E && b[off + 6] == 0x01
                if inVC, ifNum == nil { ifNum = b[off + 2] }
            case 0x24 where inVC && len >= 4: // CS_INTERFACE
                let subtype = b[off + 2]
                if subtype == 0x02, len >= 6, (UInt16(b[off + 4]) | UInt16(b[off + 5]) << 8) == 0x0201 {
                    ct = b[off + 3] // INPUT_TERMINAL, ITT_CAMERA
                } else if subtype == 0x05 {
                    pu = b[off + 3] // PROCESSING_UNIT
                }
            default: break
            }
            off += len
        }
        guard let ifNum, let ct, let pu else { throw UVCError.unsupported("descriptor 中未找到 CT/PU") }
        return (ifNum, ct, pu)
    }

    // MARK: - Raw requests

    private func request(_ req: Req, _ c: UVCControlDef, _ data: inout [UInt8]) throws {
        var r = IOUSBDevRequest()
        r.bmRequestType = req == .setCur ? 0x21 : 0xA1
        r.bRequest = req.rawValue
        r.wValue = UInt16(c.selector) << 8
        r.wIndex = UInt16(c.unit == .camera ? cameraTerminalID : processingUnitID) << 8 | UInt16(interfaceNumber)
        r.wLength = UInt16(data.count)
        let kr: IOReturn = data.withUnsafeMutableBytes { buf in
            r.pData = buf.baseAddress
            return iface.pointee!.pointee.ControlRequest(iface, 0, &r)
        }
        guard kr == KERN_SUCCESS else { throw UVCError.io("\(c.name) \(req)", kr) }
    }

    private func read(_ req: Req, _ c: UVCControlDef) throws -> Int {
        var buf = [UInt8](repeating: 0, count: c.size)
        try request(req, c, &buf)
        var v = 0
        for i in 0..<c.size { v |= Int(buf[i]) << (8 * i) }
        if c.signed, buf[c.size - 1] & 0x80 != 0 { v -= 1 << (8 * c.size) }
        return v
    }

    public func get(_ c: UVCControlDef) throws -> Int { try read(.getCur, c) }

    public func set(_ c: UVCControlDef, _ value: Int) throws {
        var buf = (0..<c.size).map { UInt8(truncatingIfNeeded: value >> (8 * $0)) }
        try request(.setCur, c, &buf)
    }

    /// nil when the camera does not implement the control.
    public func state(_ c: UVCControlDef) -> UVCControlState? {
        var info: [UInt8] = [0]
        guard (try? request(.getInfo, c, &info)) != nil, info[0] & 0x01 != 0 else { return nil }
        guard let cur = try? read(.getCur, c) else { return nil }
        return UVCControlState(def: c,
                               min: (try? read(.getMin, c)) ?? 0,
                               max: (try? read(.getMax, c)) ?? 0,
                               res: (try? read(.getRes, c)) ?? 1,
                               defaultValue: (try? read(.getDef, c)) ?? 0,
                               current: cur,
                               canSet: info[0] & 0x02 != 0)
    }

    public func states() -> [UVCControlState] { UVCControls.all.compactMap(state) }
}
