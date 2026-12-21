import SwiftUI

struct FingerprintMismatchInfo: Equatable {
    let expected: String
    let actual: String

    /// Parses daemon error: `host fingerprint mismatch for '<name>': expected <A>, got <B>`.
    static func parse(from error: String) -> FingerprintMismatchInfo? {
        guard error.lowercased().contains("fingerprint mismatch"),
              let expRange = error.range(of: "expected "),
              let gotRange = error.range(of: ", got ", range: expRange.upperBound..<error.endIndex)
        else {
            return nil
        }
        let expected = String(error[expRange.upperBound..<gotRange.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
        let actual = String(error[gotRange.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !expected.isEmpty, !actual.isEmpty else { return nil }
        return FingerprintMismatchInfo(expected: expected, actual: actual)
    }
}

/// Smart guidance banner when two physical devices share the same LAN IP (e.g. office & home routers
/// both at `192.168.8.1`), distinguishing them cleanly by SSH host-key fingerprint.
struct FingerprintConflictCard: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    let host: Host
    let primaryAddress: String
    let mismatch: FingerprintMismatchInfo

    @State private var newHostName: String
    @State private var busy = false

    init(
        store: AppStore,
        nav: WindowNavigationState,
        host: Host,
        primaryAddress: String,
        mismatch: FingerprintMismatchInfo
    ) {
        self.store = store
        self.nav = nav
        self.host = host
        self.primaryAddress = primaryAddress
        self.mismatch = mismatch
        _newHostName = State(initialValue: "\(host.name)-2")
    }

    /// Checks whether another already-registered host owns the live fingerprint we just saw.
    private var matchedSiblingHost: Host? {
        store.hosts.first {
            $0.id != host.id
                && ($0.fingerprint?.caseInsensitiveCompare(mismatch.actual) == .orderedSame)
        }
    }

    var body: some View {
        if let sibling = matchedSiblingHost {
            sameIpKnownSiblingCard(sibling)
        } else {
            unregisteredDeviceCard
        }
    }

    private func sameIpKnownSiblingCard(_ sibling: Host) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 8) {
                Image(systemName: "arrow.triangle.branch")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                Text("当前网段的 \(primaryAddress) 是另一台已登记设备「\(sibling.name)」")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                Button {
                    nav.activeSection = .status
                    nav.inspectingHostId = sibling.id
                    store.selectedHostId = sibling.id
                    store.inspectingHostId = sibling.id
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "arrow.right.circle.fill").font(.system(size: 11))
                        Text("切换到 \(sibling.name)")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            }

            Text("当前网段在线的是「\(sibling.name)」，与「\(host.name)」已按 SSH 指纹隔离。")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private var unregisteredDeviceCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 8) {
                Image(systemName: "network.badge.shield.half.filled")
                    .font(.system(size: 13))
                    .foregroundStyle(PorticoTheme.warn)
                Text("检测到同 IP（\(primaryAddress)）上的另一台设备")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)
                Spacer()
            }

            Text("同 IP 的不同设备（如公司/家里路由器）可直接另存为独立设备；若是同一设备重装系统，请信任新指纹。")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)
                .help("另存后 Portico 会按 SSH 指纹自动区分并在终端隔离 known_hosts")

            VStack(alignment: .leading, spacing: 3) {
                Text("已登记指纹：\(mismatch.expected)")
                Text("当前新指纹：\(mismatch.actual)")
            }
            .font(.system(size: 10.5, design: .monospaced))
            .foregroundStyle(PorticoTheme.textTertiary)
            .textSelection(.enabled)

            HStack(spacing: 8) {
                TextField("新设备名称（如 \(host.name)-公司）", text: $newHostName)
                    .porticoInputField()
                    .frame(maxWidth: 220)

                Button {
                    let targetName = newHostName.trimmingCharacters(in: .whitespacesAndNewlines)
                    guard !targetName.isEmpty else { return }
                    busy = true
                    Task {
                        if let created = await store.cloneHostForFingerprint(
                            sourceHost: host,
                            newName: targetName,
                            fingerprint: mismatch.actual
                        ) {
                            nav.activeSection = .status
                            nav.inspectingHostId = created.id
                            store.selectedHostId = created.id
                            store.inspectingHostId = created.id
                        }
                        busy = false
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "plus.rectangle.on.rectangle").font(.system(size: 11))
                        Text("另存为新设备并连接")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(busy || newHostName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)

                Button("重装系统，信任新指纹") {
                    busy = true
                    Task {
                        await store.trustHostFingerprint(host: host, fingerprint: mismatch.actual)
                        busy = false
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(busy)
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }
}
