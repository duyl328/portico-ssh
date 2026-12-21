import AppKit
import SwiftUI
import XCTest
@testable import PorticoApp

final class HostFormSupportTests: XCTestCase {

    func testQuickSshParserHandlesCommandsHostPortAndBracketedIPv6() {
        let cmd = QuickSshCommandParser.parse("ssh -p 2222 -i ~/.ssh/id_macmini jimmy@192.168.8.167")
        XCTAssertEqual(cmd?.username, "jimmy")
        XCTAssertEqual(cmd?.address, "192.168.8.167")
        XCTAssertEqual(cmd?.port, "2222")
        XCTAssertEqual(cmd?.identityFile, "~/.ssh/id_macmini")

        let hostPort = QuickSshCommandParser.parse("100.64.0.12:2200")
        XCTAssertEqual(hostPort?.address, "100.64.0.12")
        XCTAssertEqual(hostPort?.port, "2200")
        XCTAssertNil(hostPort?.username)

        let ipv6WithPort = QuickSshCommandParser.parse("root@[2001:db8::1]:2222")
        XCTAssertEqual(ipv6WithPort?.username, "root")
        XCTAssertEqual(ipv6WithPort?.address, "2001:db8::1")
        XCTAssertEqual(ipv6WithPort?.port, "2222")

        XCTAssertFalse(QuickSshCommandParser.shouldAutoParseOnEdit("192.168.8.167"))
        XCTAssertFalse(QuickSshCommandParser.shouldAutoParseOnEdit("2001:db8::1"))
        XCTAssertTrue(QuickSshCommandParser.shouldAutoParseOnEdit("192.168.8.167:2222"))
        XCTAssertTrue(QuickSshCommandParser.shouldAutoParseOnEdit("ssh jimmy@192.168.8.167"))
    }

    func testEndpointDraftHelperPicksUnusedLabelMovesPriorityAndFiltersValidTargets() {
        var drafts = [
            EndpointDraft(label: "LAN", address: "192.168.8.167", port: "22"),
            EndpointDraft(label: "Tailscale", address: "100.88.1.9", port: "2222"),
            EndpointDraft(label: "公网", address: "   ", port: "22")
        ]

        let next = EndpointDraftHelper.nextLabel(
            existing: drafts,
            remembered: ["LAN", "EasyTier", "Tailscale", "公网"]
        )
        XCTAssertEqual(next, "EasyTier")

        let moved = EndpointDraftHelper.moveUp(id: drafts[1].id, in: &drafts)
        XCTAssertTrue(moved)
        XCTAssertEqual(drafts.map(\.label), ["Tailscale", "LAN", "公网"])

        XCTAssertFalse(EndpointDraftHelper.moveUp(id: drafts[0].id, in: &drafts))

        let targets = EndpointDraftHelper.validTargets(from: drafts)
        XCTAssertEqual(targets.count, 2)
        XCTAssertEqual(targets[0].label, "Tailscale")
        XCTAssertEqual(targets[0].port, 2222)
        XCTAssertEqual(targets[1].label, "LAN")
        XCTAssertEqual(targets[1].port, 22)
    }

    func testMultiEndpointProbeSummaryHighlightsPreferredReachableRouteAndFailure() {
        let lan = HostProbeTarget(id: UUID(), label: "LAN", address: "192.168.8.167", port: 22)
        let ts = HostProbeTarget(id: UUID(), label: "Tailscale", address: "100.88.1.9", port: 22)

        let singleOk = HostEndpointProbe.summarize([
            HostEndpointProbeOutcome(target: lan, rttMs: 3, banner: "SSH-2.0-OpenSSH_9.9", error: nil)
        ])
        if case .success(let summary, let detail) = singleOk {
            XCTAssertEqual(summary, "可达 · 3ms")
            XCTAssertTrue(detail?.contains("SSH-2.0-OpenSSH_9.9") == true)
        } else {
            XCTFail("Expected single endpoint success")
        }

        let fallbackOk = HostEndpointProbe.summarize([
            HostEndpointProbeOutcome(target: lan, rttMs: nil, banner: nil, error: "连接超时"),
            HostEndpointProbeOutcome(target: ts, rttMs: 18, banner: nil, error: nil)
        ])
        if case .success(let summary, let detail) = fallbackOk {
            XCTAssertEqual(summary, "1/2 可达 · Tailscale 18ms")
            XCTAssertTrue(detail?.contains("LAN (192.168.8.167:22): 连接超时") == true)
            XCTAssertTrue(detail?.contains("Tailscale (100.88.1.9:22): 可达 18ms") == true)
        } else {
            XCTFail("Expected fallback endpoint success")
        }

        let allFailed = HostEndpointProbe.summarize([
            HostEndpointProbeOutcome(target: lan, rttMs: nil, banner: nil, error: "连接超时"),
            HostEndpointProbeOutcome(target: ts, rttMs: nil, banner: nil, error: "端口拒绝连接")
        ])
        if case .failed(let summary, _) = allFailed {
            XCTAssertEqual(summary, "全部不可达（连接超时）")
        } else {
            XCTFail("Expected all-failed state")
        }
    }

    @MainActor
    func testHostFormSheetRendersSingleAndMultiEndpointLayoutsCleanly() throws {
        let store = AppStore()
        let multiHost = Host(
            id: "11111111-1111-1111-1111-111111111111",
            name: "macmini",
            alias: nil,
            group: "家里",
            tags: [],
            profile: HostProfile(),
            endpoints: [
                Endpoint(
                    id: "22222222-2222-2222-2222-222222222222",
                    label: "LAN",
                    address: "192.168.8.167",
                    port: 22,
                    priority: 0,
                    locked: false
                ),
                Endpoint(
                    id: "33333333-3333-3333-3333-333333333333",
                    label: "Tailscale",
                    address: "100.88.12.34",
                    port: 22,
                    priority: 1,
                    locked: false
                )
            ],
            username: "devuser",
            auth: AuthRef(type: "external_key_file", secret_id: nil, path: "~/.ssh/id_ed25519_macmini"),
            proxy_jump: nil,
            fingerprint: nil,
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: true),
            created_at: "2026-12-21T00:00:00Z",
            updated_at: "2026-12-21T00:00:00Z"
        )

        let multiPng = try renderOffscreenPng(
            HostFormSheet(store: store, editingHost: multiHost),
            size: NSSize(width: 540, height: 548)
        )
        XCTAssertGreaterThan(multiPng.count, 1000)

        let singlePng = try renderOffscreenPng(
            HostFormSheet(store: store, editingHost: nil),
            size: NSSize(width: 540, height: 486)
        )
        XCTAssertGreaterThan(singlePng.count, 1000)

        if let outDir = ProcessInfo.processInfo.environment["PORTICO_RENDER_SNAPSHOT_DIR"], !outDir.isEmpty {
            let dirUrl = URL(fileURLWithPath: outDir, isDirectory: true)
            try FileManager.default.createDirectory(at: dirUrl, withIntermediateDirectories: true)
            try multiPng.write(to: dirUrl.appendingPathComponent("host_form_multi_endpoint.png"))
            try singlePng.write(to: dirUrl.appendingPathComponent("host_form_single_endpoint.png"))
        }
    }

    @MainActor
    private func renderOffscreenPng<V: View>(_ view: V, size: NSSize) throws -> Data {
        let app = NSApplication.shared
        app.setActivationPolicy(.prohibited)

        let root = view
            .environment(\.colorScheme, .light)
            .frame(width: size.width, height: size.height)
            .clipShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .strokeBorder(Color.black.opacity(0.08), lineWidth: 1)
            )
        let hosting = NSHostingView(rootView: root)
        hosting.appearance = NSAppearance(named: .aqua)
        hosting.frame = NSRect(origin: .zero, size: size)

        let window = NSWindow(
            contentRect: NSRect(origin: NSPoint(x: -10000, y: -10000), size: size),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        window.appearance = NSAppearance(named: .aqua)
        window.backgroundColor = .clear
        window.isOpaque = false
        window.contentView = hosting
        window.displayIfNeeded()

        hosting.layoutSubtreeIfNeeded()
        RunLoop.current.run(until: Date().addingTimeInterval(0.08))
        hosting.layoutSubtreeIfNeeded()

        let scale: CGFloat = 2.0
        let pixelsW = Int(size.width * scale)
        let pixelsH = Int(size.height * scale)
        guard let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: pixelsW,
            pixelsHigh: pixelsH,
            bitsPerSample: 8,
            samplesPerPixel: 4,
            hasAlpha: true,
            isPlanar: false,
            colorSpaceName: .deviceRGB,
            bytesPerRow: 0,
            bitsPerPixel: 0
        ) else {
            throw NSError(domain: "HostFormSupportTests", code: 1)
        }
        rep.size = size
        hosting.cacheDisplay(in: hosting.bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else {
            throw NSError(domain: "HostFormSupportTests", code: 2)
        }
        window.orderOut(nil)
        return png
    }
}
