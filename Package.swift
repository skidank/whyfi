// swift-tools-version: 6.2
import PackageDescription

// WhyFiCore is Foundation-only and builds anywhere Swift does (the Windows CI job
// tests it). The scanner and app need CoreWLAN, CoreLocation and SwiftUI, so they
// exist only when the package is built on macOS.
var targets: [Target] = [
    .target(name: "WhyFiCore"),
    .testTarget(name: "WhyFiCoreTests", dependencies: ["WhyFiCore"]),
]
#if os(macOS)
targets += [
    .target(name: "WhyFiScan", dependencies: ["WhyFiCore"],
            linkerSettings: [.linkedFramework("CoreWLAN"), .linkedFramework("CoreLocation")]),
    .executableTarget(name: "WhyFiApp", dependencies: ["WhyFiCore", "WhyFiScan"],
                      resources: [.copy("Resources/oui.tsv")]),
]
#endif

let package = Package(
    name: "WhyFi",
    platforms: [.macOS(.v26)],
    targets: targets
)
