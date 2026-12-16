// swift-tools-version:6.0
import PackageDescription

let package = Package(
    name: "Bassment",
    platforms: [.macOS(.v15)],
    targets: [
        // The arithmetic shared with the Windows app, in C: see core/include/bassment_core.h.
        .target(
            name: "BassmentCore",
            path: "core",
            exclude: ["presets.json"],
            sources: ["src"],
            publicHeadersPath: "include"
        ),
        .executableTarget(
            name: "Bassment",
            dependencies: ["BassmentCore"],
            path: "Sources/Bassment",
            swiftSettings: [.swiftLanguageMode(.v5)]
        ),
    ]
)
