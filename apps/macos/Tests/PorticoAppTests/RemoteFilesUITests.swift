import Foundation
import XCTest
@testable import PorticoApp

final class RemoteFilesUITests: XCTestCase {
    private func makeEntry(
        name: String,
        path: String? = nil,
        isDirectory: Bool = false,
        isSymlink: Bool = false,
        permissions: String = "-rw-r--r--",
        sizeBytes: UInt64 = 128
    ) -> RemoteFileEntry {
        RemoteFileEntry(
            id: "host:\(path ?? "/\(name)")",
            name: name,
            path: path ?? "/\(name)",
            isDirectory: isDirectory,
            isSymlink: isSymlink,
            permissions: permissions,
            sizeBytes: sizeBytes,
            modifiedAt: Date(timeIntervalSince1970: 1_700_000_000),
            owner: "root",
            group: "root",
            symlinkTarget: isSymlink ? "target" : nil
        )
    }

    func testToolbarPathBarMetricsStayCompactAndGenerous() {
        XCTAssertGreaterThanOrEqual(RemoteFilesToolbarLayout.pathBarMinWidth, 240)
        XCTAssertLessThanOrEqual(RemoteFilesToolbarLayout.pathBarSegmentHorizontalPadding, 4)
        XCTAssertLessThanOrEqual(RemoteFilesToolbarLayout.pathBarLeadingInset, 5)
    }

    func testLocalOpenWithRegistryPersistsPerExtensionPreference() {
        let suite = "io.portico.tests.openwith.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }

        let registry = LocalOpenWithRegistry(defaults: defaults)
        XCTAssertEqual(LocalOpenWithRegistry.extensionKey(forFileName: "fw4_func.SH"), "sh")
        XCTAssertEqual(LocalOpenWithRegistry.extensionKey(forFileName: "Dockerfile"), "__noext__")
        XCTAssertNil(registry.preferredAppURL(forFileName: "fw4_func.sh"))

        let textEdit = URL(fileURLWithPath: "/System/Applications/TextEdit.app")
        registry.setPreferredApp(textEdit, forFileName: "fw4_func.sh")
        XCTAssertEqual(registry.preferredAppURL(forFileName: "other_script.sh")?.path, textEdit.path)
        XCTAssertNil(registry.preferredAppURL(forFileName: "config.json"))

        registry.setPreferredApp(nil, forFileName: "fw4_func.sh")
        XCTAssertNil(registry.preferredAppURL(forFileName: "fw4_func.sh"))

        XCTAssertFalse(registry.candidateApps(forFileName: "fw4_func.sh").isEmpty)
    }

    func testRemotePathCommandFormatterHandlesPortsSpacesAndQuotes() {
        XCTAssertEqual(
            RemotePathCommandFormatter.scpDownloadCommand(
                user: "root",
                address: "192.168.8.1",
                port: 22,
                remotePath: "/lib/functions/vpn_func/fw4_func.sh",
                isDirectory: false
            ),
            "scp root@192.168.8.1:'/lib/functions/vpn_func/fw4_func.sh' ."
        )
        XCTAssertEqual(
            RemotePathCommandFormatter.scpDownloadCommand(
                user: "git",
                address: "192.168.8.167",
                port: 2222,
                remotePath: "/srv/my repo/it's here",
                isDirectory: true
            ),
            "scp -P 2222 -r git@192.168.8.167:'/srv/my repo/it'\"'\"'s here' ."
        )
        XCTAssertEqual(
            RemotePathCommandFormatter.sshRemotePath(user: "root", address: "192.168.8.1", remotePath: "/etc/hosts"),
            "root@192.168.8.1:/etc/hosts"
        )
        XCTAssertEqual(
            RemotePathCommandFormatter.shellCdCommand(dir: "/var/log/my app"),
            "cd '/var/log/my app'"
        )
    }

    func testToolbarSearchFieldWidthProvidesRoomForPlaceholder() {
        XCTAssertGreaterThanOrEqual(RemoteFilesToolbarLayout.searchFieldIdleWidth, 130)
        XCTAssertGreaterThanOrEqual(
            RemoteFilesToolbarLayout.searchFieldExpandedWidth,
            RemoteFilesToolbarLayout.searchFieldIdleWidth
        )
        XCTAssertEqual(RemoteFilesToolbarLayout.controlHeight, 26)
    }

    func testRemotePathNormalizationAndParentResolution() {
        XCTAssertEqual(normalizeRemotePath(""), "/")
        XCTAssertEqual(normalizeRemotePath("/"), "/")
        XCTAssertEqual(normalizeRemotePath("/etc//nginx/./sites-enabled/.."), "/etc/nginx")
        XCTAssertEqual(normalizeRemotePath("/../../etc/"), "/etc")
        XCTAssertEqual(joinRemotePath("/", "etc"), "/etc")
        XCTAssertEqual(joinRemotePath("/etc/", "hosts"), "/etc/hosts")
        XCTAssertEqual(parentRemotePath("/"), "/")
        XCTAssertEqual(parentRemotePath("/etc"), "/")
        XCTAssertEqual(parentRemotePath("/etc/nginx/conf.d"), "/etc/nginx")

        // Windows OpenSSH SFTP drive paths
        XCTAssertEqual(normalizeRemotePath(#"C:\Users\alice"#), "/C:/Users/alice")
        XCTAssertEqual(normalizeRemotePath(#"/C:\Users\alice\..\Public"#), "/C:/Users/Public")
        XCTAssertEqual(parentRemotePath("/C:/Users/alice"), "/C:/Users")
        XCTAssertEqual(parentRemotePath("/C:/Users"), "/C:")
        XCTAssertEqual(parentRemotePath("/C:"), "/")
        XCTAssertEqual(joinRemotePath("/", "C:"), "/C:")
        XCTAssertEqual(joinRemotePath("/C:", "Users"), "/C:/Users")
    }

    func testSemanticFileIconsAvoidDoubleBadgeOnSymlinkFolders() {
        let symlinkDir = makeEntry(name: "lib64", isDirectory: true, isSymlink: true, permissions: "lrwxrwxrwx")
        let dirSpec = SemanticFileIconSpec.resolve(for: symlinkDir)
        XCTAssertEqual(dirSpec.symbol, "folder.fill", "Symlinked folders must use clean folder.fill so only the symlink arrow badge renders")
        XCTAssertNil(dirSpec.badgeText)

        let htmlSpec = SemanticFileIconSpec.resolve(for: makeEntry(name: "index.html"))
        XCTAssertEqual(htmlSpec.symbol, "globe")
        XCTAssertEqual(htmlSpec.badgeText, "HTML")

        let rustSpec = SemanticFileIconSpec.resolve(for: makeEntry(name: "main.rs"))
        XCTAssertEqual(rustSpec.badgeText, "RS")

        let dockerSpec = SemanticFileIconSpec.resolve(for: makeEntry(name: "Dockerfile"))
        XCTAssertEqual(dockerSpec.badgeText, "DOCKER")
    }

    func testPosixPermissionCodecRoundTrip() {
        XCTAssertEqual(PosixPermissionCodec.toOctal("drwxr-xr-x"), "755")
        XCTAssertEqual(PosixPermissionCodec.toOctal("-rw-r--r--"), "644")
        XCTAssertEqual(PosixPermissionCodec.toOctal("-rw-------"), "600")
        XCTAssertEqual(PosixPermissionCodec.toSymbolic(octal: "755", isDirectory: true), "drwxr-xr-x")
        XCTAssertEqual(PosixPermissionCodec.toSymbolic(octal: "644", isDirectory: false), "-rw-r--r--")
        XCTAssertNil(PosixPermissionCodec.toSymbolic(octal: "999", isDirectory: false))
    }

    @MainActor
    func testSearchMatchingHandlesPlainAndRegexSafely() {
        let entry = makeEntry(name: "docker-compose.prod.yml")

        let plainHit = RemoteFilesCoordinator.matchesSearch(entry: entry, query: "COMPOSE", useRegex: false)
        XCTAssertTrue(plainHit.matched)

        let regexHit = RemoteFilesCoordinator.matchesSearch(entry: entry, query: "^docker.*\\.yml$", useRegex: true)
        XCTAssertTrue(regexHit.matched)

        let invalidRegex = RemoteFilesCoordinator.matchesSearch(entry: entry, query: "[unclosed", useRegex: true)
        XCTAssertFalse(invalidRegex.regexValid)
        XCTAssertTrue(invalidRegex.matched, "Invalid in-progress regex should keep rows visible while signaling red border")
    }

    func testReturningToParentFolderHighlightsExitedSubfolder() {
        XCTAssertEqual(childPathToHighlightWhenReturning(from: "/etc", to: "/"), "/etc")
        XCTAssertEqual(childPathToHighlightWhenReturning(from: "/etc/nginx/conf.d", to: "/"), "/etc")
        XCTAssertEqual(childPathToHighlightWhenReturning(from: "/etc/nginx", to: "/etc"), "/etc/nginx")
        XCTAssertEqual(childPathToHighlightWhenReturning(from: "/etc/nginx/conf.d", to: "/etc"), "/etc/nginx")
        XCTAssertNil(childPathToHighlightWhenReturning(from: "/", to: "/etc"))
        XCTAssertNil(childPathToHighlightWhenReturning(from: "/var", to: "/etc"))
        XCTAssertNil(childPathToHighlightWhenReturning(from: "/etc", to: "/etc"))
    }

    func testCustomizableListColumnsEncodeDecode() {
        let defaults = RemoteFilesListColumn.decodeVisible(RemoteFilesListColumn.defaultStorageValue)
        XCTAssertTrue(defaults.contains(.permissions))
        XCTAssertTrue(defaults.contains(.size))
        XCTAssertTrue(defaults.contains(.modified))
        XCTAssertTrue(defaults.contains(.kind))
        XCTAssertFalse(defaults.contains(.owner))

        var custom = defaults
        custom.insert(.owner)
        custom.remove(.kind)
        let encoded = RemoteFilesListColumn.encodeVisible(custom)
        let decoded = RemoteFilesListColumn.decodeVisible(encoded)
        XCTAssertEqual(decoded, custom)

        let noneEncoded = RemoteFilesListColumn.encodeVisible([])
        XCTAssertTrue(RemoteFilesListColumn.decodeVisible(noneEncoded).isEmpty)
    }

    func testListLayoutAutoFitsAndRespectsLeftOwnerResizing() {
        let visible = RemoteFilesListColumn.decodeVisible(RemoteFilesListColumn.defaultStorageValue)
        let widths: [RemoteFilesListColumn: CGFloat] = [
            .permissions: 98,
            .size: 88,
            .modified: 108,
            .kind: 92
        ]
        // Auto-fit when storedNameWidth == 0 spans viewport cleanly
        let autoName = RemoteFilesListLayout.effectiveNameWidth(
            storedNameWidth: 0,
            viewportWidth: 1080,
            visibleColumns: visible,
            widths: widths
        )
        XCTAssertGreaterThan(autoName, 400)

        // Explicit resized Name width is honored and clamped
        let shrunkName = RemoteFilesListLayout.effectiveNameWidth(
            storedNameWidth: 240,
            viewportWidth: 1080,
            visibleColumns: visible,
            widths: widths
        )
        XCTAssertEqual(shrunkName, 240)

        let totalW = RemoteFilesListLayout.totalContentWidth(
            nameWidth: shrunkName,
            viewportWidth: 1080,
            visibleColumns: visible,
            widths: widths
        )
        XCTAssertGreaterThanOrEqual(totalW, 1080)
    }

    func testCompactSplitFilesToolbarSwitchesBelowThreshold() {
        XCTAssertTrue(RemoteFilesToolbarLayout.usesCompactTwoRowToolbar(forWidth: 420))
        XCTAssertTrue(RemoteFilesToolbarLayout.usesCompactTwoRowToolbar(forWidth: 520))
        XCTAssertFalse(RemoteFilesToolbarLayout.usesCompactTwoRowToolbar(forWidth: 720))
        XCTAssertLessThanOrEqual(RemoteFilesToolbarLayout.compactPathBarMinWidth, 80)
    }
}
