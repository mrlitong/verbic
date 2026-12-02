// swift-tools-version: 5.9
import PackageDescription

// One dynamic library holds every macOS system call; C# P/Invokes only this library.
let package = Package(
    name: "VerbicNative",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "VerbicNative", type: .dynamic, targets: ["VerbicNative"]),
    ],
    targets: [
        .target(name: "VerbicNative"),
        .testTarget(name: "VerbicNativeTests", dependencies: ["VerbicNative"]),
    ]
)
