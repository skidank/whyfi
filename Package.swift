// swift-tools-version: 6.2
import PackageDescription

// WhyFiCore is Foundation-only and builds anywhere Swift does (the Windows CI job
// tests it). WhyFiBridge wraps it in a C interface for the Windows app, which loads
// it as WhyFiBridge.dll; it builds everywhere so its tests also run on the Mac.
// The scanner and app need CoreWLAN, CoreLocation and SwiftUI, so they exist only
// when the package is built on macOS.
var targets: [Target] = [
    .target(name: "WhyFiCore"),
    .target(name: "WhyFiBridge", dependencies: ["WhyFiCore"]),
    .testTarget(name: "WhyFiCoreTests", dependencies: ["WhyFiCore"]),
    .testTarget(name: "WhyFiBridgeTests", dependencies: ["WhyFiBridge"]),
]
var products: [Product] = []
#if os(Windows)
products += [.library(name: "WhyFiBridge", type: .dynamic, targets: ["WhyFiBridge"])]
#endif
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
    products: products,
    targets: targets
)
