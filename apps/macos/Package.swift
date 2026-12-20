// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "PorticoApp",
    platforms: [
        .macOS(.v26)
    ],
    products: [
        .executable(name: "PorticoApp", targets: ["PorticoApp"])
    ],
    dependencies: [
        .package(url: "https://github.com/migueldeicaza/SwiftTerm.git", from: "1.2.0")
    ],
    targets: [
        .executableTarget(
            name: "PorticoApp",
            dependencies: [
                .product(name: "SwiftTerm", package: "SwiftTerm")
            ],
            path: "Sources/PorticoApp",
            swiftSettings: [
                .swiftLanguageMode(.v5)
            ]
        ),
        .testTarget(
            name: "PorticoAppTests",
            dependencies: ["PorticoApp"],
            path: "Tests/PorticoAppTests",
            swiftSettings: [
                .swiftLanguageMode(.v5)
            ]
        )
    ]
)
