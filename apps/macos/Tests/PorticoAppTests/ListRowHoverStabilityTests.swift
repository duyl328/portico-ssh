import AppKit
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class ListRowHoverStabilityTests: XCTestCase {
    private func measureHeight<V: View>(_ view: V, width: CGFloat) -> CGFloat {
        let hosted = NSHostingView(rootView: view.frame(width: width))
        hosted.frame = NSRect(x: 0, y: 0, width: width, height: 100)
        hosted.layoutSubtreeIfNeeded()
        return hosted.fittingSize.height
    }

    private func makeHost(name: String = "sanbox-linux") -> PorticoHost {
        PorticoHost(
            id: "host-1",
            name: name,
            alias: nil,
            group: "开发",
            tags: [],
            profile: HostProfile(),
            endpoints: [
                Endpoint(
                    id: "ep-1",
                    label: "VPN",
                    address: "10.126.127.104",
                    port: 22,
                    priority: 0,
                    locked: false
                )
            ],
            username: "weiy",
            auth: AuthRef(type: "vault_secret", secret_id: "sec-1", path: nil),
            proxy_jump: nil,
            fingerprint: nil,
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: false),
            created_at: "2026-12-20T00:00:00Z",
            updated_at: "2026-12-20T00:00:00Z"
        )
    }

    private func makeOnlineSnapshot(hostId: String = "host-1") -> HostSnapshot {
        HostSnapshot(
            host_id: hostId,
            reachable: true,
            active_endpoint: EndpointHit(
                endpoint_id: "ep-1",
                label: "VPN",
                address: "10.126.127.104",
                port: 22,
                rtt_ms: 16
            ),
            system_info: nil,
            cpu_percent: 12.8,
            memory: nil,
            disks: [],
            gpus: [],
            network: nil,
            containers: [],
            docker_error: nil,
            error: nil,
            auth_guidance: nil,
            auto_bound_label: nil,
            sampled_at: "2026-12-23T16:30:00Z"
        )
    }

    func testSidebarRowButtonHeightNeverChangesOnHoverOrBadges() {
        let idlePlain = measureHeight(
            SidebarRowButton(
                title: "主机",
                symbol: "server.rack",
                isSelected: false,
                badge: nil,
                dotColor: nil,
                forcedHover: false,
                action: {}
            ),
            width: 210
        )
        let hoveredPlain = measureHeight(
            SidebarRowButton(
                title: "主机",
                symbol: "server.rack",
                isSelected: false,
                badge: nil,
                dotColor: nil,
                forcedHover: true,
                action: {}
            ),
            width: 210
        )
        let hoveredWithBadgeAndDot = measureHeight(
            SidebarRowButton(
                title: "AI 协同",
                symbol: "bolt.circle",
                isSelected: true,
                badge: "221",
                dotColor: PorticoTheme.healthy,
                forcedHover: true,
                action: {}
            ),
            width: 210
        )

        XCTAssertEqual(idlePlain, 30, accuracy: 0.01)
        XCTAssertEqual(idlePlain, hoveredPlain, accuracy: 0.01)
        XCTAssertEqual(idlePlain, hoveredWithBadgeAndDot, accuracy: 0.01)
    }

    func testQuickDeviceRowHeightNeverChangesOnHover() {
        let host = makeHost()
        let onlineSnap = makeOnlineSnapshot()

        let idleOnline = measureHeight(
            QuickDeviceRow(
                host: host,
                snapshot: onlineSnap,
                isSelected: false,
                hasActiveTerminal: true,
                forcedHover: false,
                onInspect: {},
                onConnect: {},
                onExternalConnect: {}
            ),
            width: 210
        )
        let hoveredOnline = measureHeight(
            QuickDeviceRow(
                host: host,
                snapshot: onlineSnap,
                isSelected: false,
                hasActiveTerminal: true,
                forcedHover: true,
                onInspect: {},
                onConnect: {},
                onExternalConnect: {}
            ),
            width: 210
        )
        let idleOffline = measureHeight(
            QuickDeviceRow(
                host: host,
                snapshot: nil,
                isSelected: false,
                hasActiveTerminal: false,
                forcedHover: false,
                onInspect: {},
                onConnect: {},
                onExternalConnect: {}
            ),
            width: 210
        )

        XCTAssertEqual(idleOnline, 28, accuracy: 0.01)
        XCTAssertEqual(idleOnline, hoveredOnline, accuracy: 0.01, "Hovering an online sidebar host row must not change row height")
        XCTAssertEqual(idleOnline, idleOffline, accuracy: 0.01)
    }

    func testTerminalSftpDrawerRowHeightNeverChangesOnHover() {
        let chrome = TerminalChromePalette.resolve(theme: .obsidian, isSystemDark: true)
        let fileEntry = RemoteFileEntry(
            id: "host-1:/var/log/syslog",
            name: "syslog",
            path: "/var/log/syslog",
            isDirectory: false,
            isSymlink: false,
            permissions: "-rw-r--r--",
            sizeBytes: 4096,
            modifiedAt: Date(timeIntervalSince1970: 1_700_000_000),
            owner: "root",
            group: "adm",
            symlinkTarget: nil
        )
        let dirEntry = RemoteFileEntry(
            id: "host-1:/var/log",
            name: "log",
            path: "/var/log",
            isDirectory: true,
            isSymlink: false,
            permissions: "drwxr-xr-x",
            sizeBytes: 4096,
            modifiedAt: Date(timeIntervalSince1970: 1_700_000_000),
            owner: "root",
            group: "root",
            symlinkTarget: nil
        )

        let fileIdle = measureHeight(
            TerminalSftpDrawerRow(
                entry: fileEntry,
                chrome: chrome,
                isHovered: false,
                onHoverChanged: { _ in },
                onTap: {},
                onInsertPath: {},
                onDownload: {}
            ),
            width: 244
        )
        let fileHovered = measureHeight(
            TerminalSftpDrawerRow(
                entry: fileEntry,
                chrome: chrome,
                isHovered: true,
                onHoverChanged: { _ in },
                onTap: {},
                onInsertPath: {},
                onDownload: {}
            ),
            width: 244
        )
        let dirIdle = measureHeight(
            TerminalSftpDrawerRow(
                entry: dirEntry,
                chrome: chrome,
                isHovered: false,
                onHoverChanged: { _ in },
                onTap: {},
                onInsertPath: {},
                onDownload: nil
            ),
            width: 244
        )
        let dirHovered = measureHeight(
            TerminalSftpDrawerRow(
                entry: dirEntry,
                chrome: chrome,
                isHovered: true,
                onHoverChanged: { _ in },
                onTap: {},
                onInsertPath: {},
                onDownload: nil
            ),
            width: 244
        )

        XCTAssertEqual(fileIdle, 28, accuracy: 0.01)
        XCTAssertEqual(fileIdle, fileHovered, accuracy: 0.01, "Hovering an SFTP file row must not change row height")
        XCTAssertEqual(dirIdle, dirHovered, accuracy: 0.01, "Hovering an SFTP folder row must not change row height")
        XCTAssertEqual(fileIdle, dirIdle, accuracy: 0.01)
    }
}
