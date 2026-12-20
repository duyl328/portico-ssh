import SwiftUI

struct ContainersView: View {
    @ObservedObject var store: AppStore
    @State private var filter: ContainerFilter = .all

    enum ContainerFilter: String, CaseIterable, Identifiable {
        case all = "全部"
        case running = "运行中"
        case stopped = "异常 / 已停止"
        var id: String { rawValue }
    }

    private var groupedContainers: [(Host, [ContainerSummary])] {
        store.filteredHosts.compactMap { host in
            guard let snap = store.snapshots[host.id], !snap.containers.isEmpty else { return nil }
            let filtered = snap.containers.filter { c in
                switch filter {
                case .all: return true
                case .running: return c.state == "running"
                case .stopped: return c.state != "running"
                }
            }
            return filtered.isEmpty ? nil : (host, filtered)
        }
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                // Filter pill strip
                HStack(spacing: 8) {
                    ForEach(ContainerFilter.allCases) { f in
                        Button(f.rawValue) {
                            filter = f
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(filter == f ? PorticoTheme.primaryBtnFg : PorticoTheme.textPrimary)
                        .padding(.horizontal, 13)
                        .padding(.vertical, 6)
                        .background(
                            filter == f ? PorticoTheme.primaryBtnBg : PorticoTheme.secondaryBtnBg,
                            in: Capsule()
                        )
                        .overlay(
                            Capsule().strokeBorder(
                                filter == f ? Color.clear : PorticoTheme.secondaryBtnBorder,
                                lineWidth: 1
                            )
                        )
                    }
                    Spacer()
                }

                if groupedContainers.isEmpty {
                    VStack(spacing: 12) {
                        Spacer().frame(height: 60)
                        Image(systemName: "square.stack.3d.up")
                            .font(.system(size: 28, weight: .light))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Text("暂无匹配的 Docker 容器")
                            .font(.system(size: 14, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text("刷新主机状态后，各设备运行中与已停止的容器将按主机汇聚展示。")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        Button("立即刷新全部主机") {
                            Task { await store.probeAllHosts() }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle())
                        .padding(.top, 4)
                    }
                    .frame(maxWidth: .infinity)
                    .porticoCard(cornerRadius: 16, padding: 28)
                } else {
                    ForEach(groupedContainers, id: \.0.id) { host, containers in
                        VStack(alignment: .leading, spacing: 12) {
                            HStack {
                                Text(host.name)
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                Text("\(containers.count) 个容器")
                                    .font(.system(size: 12))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                Spacer()
                                Button {
                                    Task { await store.launchTerminal(for: host, workingDir: host.profile.work_dir) }
                                } label: {
                                    HStack(spacing: 5) {
                                        Image(systemName: "apple.terminal").font(.system(size: 11))
                                        Text("终端")
                                    }
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            }

                            VStack(spacing: 0) {
                                ForEach(Array(containers.enumerated()), id: \.element.id) { idx, c in
                                    if idx > 0 {
                                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                                    }
                                    HStack(spacing: 12) {
                                        Circle()
                                            .fill(c.state == "running" ? PorticoTheme.healthy : PorticoTheme.warn)
                                            .frame(width: 7, height: 7)

                                        VStack(alignment: .leading, spacing: 2) {
                                            Text(c.name)
                                                .font(.system(size: 13, weight: .medium))
                                                .foregroundStyle(PorticoTheme.textPrimary)
                                            Text("\(c.image) · \(c.status)")
                                                .font(PorticoTheme.monoSmall)
                                                .foregroundStyle(PorticoTheme.textTertiary)
                                                .lineLimit(1)
                                        }

                                        Spacer()

                                        if let cpu = c.cpu_percent, let mem = c.memory_used_bytes {
                                            Text("\(String(format: "%.1f%%", cpu)) / \(formatBytes(mem))")
                                                .font(PorticoTheme.monoSmall)
                                                .foregroundStyle(PorticoTheme.textSecondary)
                                        }

                                        Button("实时日志") {
                                            Task {
                                                await store.launchTerminal(
                                                    for: host,
                                                    remoteCommand: "docker logs --tail 100 -f \(c.name)",
                                                    titleOverride: "\(host.name) · \(c.name)"
                                                )
                                            }
                                        }
                                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                    }
                                    .padding(.vertical, 10)
                                }
                            }
                        }
                        .porticoCard(cornerRadius: 16, padding: 20)
                    }
                }
            }
            .padding(.horizontal, 24)
            .padding(.top, 6)
            .padding(.bottom, 28)
        }
    }
}
