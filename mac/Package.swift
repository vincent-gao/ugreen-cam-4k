// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "CamTools",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "UVCKit", targets: ["UVCKit"]),
        .executable(name: "uvcctl", targets: ["uvcctl"]),
    ],
    targets: [
        .target(
            name: "UVCKit",
            linkerSettings: [.linkedFramework("IOKit"), .linkedFramework("CoreFoundation")]
        ),
        .executableTarget(name: "uvcctl", dependencies: ["UVCKit"]),
    ]
)
