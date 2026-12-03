import Foundation
import IOKit
import IOKit.usb
import IOKit.usb.IOUSBLib

public enum UVCError: Error, CustomStringConvertible {
    case notFound(String)
    case io(String, Int32)
    case unsupported(String)
    case badValue(String)

    public var description: String {
        switch self {
        case .notFound(let s): return "未找到设备: \(s)"
        case .io(let op, let code): return "\(op) 失败 (0x\(String(UInt32(bitPattern: code), radix: 16)))"
        case .unsupported(let s): return "设备不支持该控制项: \(s)"
        case .badValue(let s): return "无效的值: \(s)"
        }
    }
}

/// The IOUSBLib UUIDs are C macros that Swift does not import, so they are rebuilt here.
enum USBUUID {
    static let cfPlugIn = CFUUIDCreateFromString(nil, "C244E858-109C-11D4-91D4-0050E4C6426F" as CFString)!
    static let deviceUserClient = CFUUIDCreateFromString(nil, "9DC7B780-9EC0-11D4-A54F-000A27052861" as CFString)!
    static let interfaceUserClient = CFUUIDCreateFromString(nil, "2D9786C6-9EF3-11D4-AD51-000A27052861" as CFString)!
    static let deviceInterface = CFUUIDCreateFromString(nil, "5C8187D0-9EF3-11D4-8B45-000A27052861" as CFString)!
    static let interfaceInterface190 = CFUUIDCreateFromString(nil, "8FDB8455-74A6-11D6-97B1-003065D3608E" as CFString)!
}

typealias COMRef<T> = UnsafeMutablePointer<UnsafeMutablePointer<T>?>

/// Create an IOKit CFPlugIn for `service` and QueryInterface it to `T`.
func queryPlugin<T>(service: io_service_t, type: CFUUID, iid: CFUUID) throws -> COMRef<T> {
    var plug: COMRef<IOCFPlugInInterface>?
    var score: Int32 = 0
    let kr = IOCreatePlugInInterfaceForService(service, type, USBUUID.cfPlugIn, &plug, &score)
    guard kr == KERN_SUCCESS, let plug, let plugIn = plug.pointee?.pointee else {
        throw UVCError.io("IOCreatePlugInInterfaceForService", kr)
    }
    defer { _ = plugIn.Release(plug) }

    var out: COMRef<T>?
    let hr = withUnsafeMutablePointer(to: &out) {
        $0.withMemoryRebound(to: Optional<LPVOID>.self, capacity: 1) {
            plugIn.QueryInterface(plug, CFUUIDGetUUIDBytes(iid), $0)
        }
    }
    guard hr == 0, let out else { throw UVCError.io("QueryInterface", hr) }
    return out
}

func intProperty(_ entry: io_registry_entry_t, _ key: String) -> Int? {
    let v = IORegistryEntryCreateCFProperty(entry, key as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue()
    return (v as? NSNumber)?.intValue
}

func stringProperty(_ entry: io_registry_entry_t, _ key: String) -> String? {
    let v = IORegistryEntryCreateCFProperty(entry, key as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue()
    return v as? String
}

/// All USB devices (optionally filtered by VID/PID). Caller releases the returned services.
func matchingUSBDevices(vendorID: Int?, productID: Int?) -> [io_service_t] {
    var result: [io_service_t] = []
    for cls in ["IOUSBHostDevice", "IOUSBDevice"] {
        guard let dict = IOServiceMatching(cls) as NSMutableDictionary? else { continue }
        if let vendorID { dict["idVendor"] = vendorID }
        if let productID { dict["idProduct"] = productID }
        var it: io_iterator_t = 0
        guard IOServiceGetMatchingServices(kIOMainPortDefault, dict as CFDictionary, &it) == KERN_SUCCESS else { continue }
        defer { IOObjectRelease(it) }
        while case let s = IOIteratorNext(it), s != 0 { result.append(s) }
        if !result.isEmpty { break }
    }
    return result
}

/// Finds the UVC VideoControl interface (class 0x0E, subclass 0x01) below a USB device.
func videoControlInterface(of device: io_service_t) -> io_service_t? {
    var it: io_iterator_t = 0
    guard IORegistryEntryCreateIterator(device, kIOServicePlane, IOOptionBits(kIORegistryIterateRecursively), &it) == KERN_SUCCESS else { return nil }
    defer { IOObjectRelease(it) }
    while case let e = IOIteratorNext(it), e != 0 {
        if intProperty(e, "bInterfaceClass") == 0x0E, intProperty(e, "bInterfaceSubClass") == 0x01 { return e }
        IOObjectRelease(e)
    }
    return nil
}
