import AppKit
import SwiftUI

enum AiActivityFeedMode: String, CaseIterable, Identifiable {
    case groupedBySession = "按会话"
    case timeline = "时间线"

    var id: String { rawValue }
}

struct AiAgentVisualStyle {
    let accent: Color
    let icon: String

    static func forKind(_ kind: String) -> AiAgentVisualStyle {
        switch AiAgentIdentity.normalize(kind) {
        case "antigravity":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.34, green: 0.39, blue: 0.94, alpha: 1)), icon: "sparkles")
        case "codex":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.06, green: 0.64, blue: 0.50, alpha: 1)), icon: "terminal")
        case "claude-code":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.85, green: 0.45, blue: 0.16, alpha: 1)), icon: "cpu")
        case "cursor":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.06, green: 0.55, blue: 0.82, alpha: 1)), icon: "cursorarrow.rays")
        case "gemini-cli":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.52, green: 0.33, blue: 0.90, alpha: 1)), icon: "wand.and.stars")
        case "windsurf":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.04, green: 0.66, blue: 0.64, alpha: 1)), icon: "wind")
        case "zed":
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.25, green: 0.47, blue: 0.78, alpha: 1)), icon: "bolt.horizontal")
        case "cli":
            return AiAgentVisualStyle(accent: PorticoTheme.textSecondary, icon: "apple.terminal")
        default:
            return AiAgentVisualStyle(accent: Color(nsColor: NSColor(red: 0.48, green: 0.44, blue: 0.68, alpha: 1)), icon: "link")
        }
    }
}

struct AiActivitySessionSummary: Identifiable, Equatable {
    let key: String
    let agentKind: String
    let displayName: String
    let sessionLabel: String?
    let sessionId: String?
    let transport: String?
    let isOnline: Bool
    let lastHost: String?
    let callCount: Int
    let latestTimestamp: String

    var id: String { key }

    var pillTitle: String {
        if let tag = sessionLabel, !tag.isEmpty {
            return "\(displayName) · \(tag)"
        }
        return displayName
    }
}

struct AiActivityDisplayItem: Identifiable, Equatable {
    let primary: AiActivityEntryModel
    let repeatCount: Int
    let totalDurationMs: UInt64

    var id: String { primary.id }
}

struct AiActivitySessionGroup: Identifiable, Equatable {
    let summary: AiActivitySessionSummary
    let items: [AiActivityDisplayItem]

    var id: String { summary.key }
}

struct AiActivityOrganizedResult: Equatable {
    let sessions: [AiActivitySessionSummary]
    let hosts: [String]
    let timelineItems: [AiActivityDisplayItem]
    let groups: [AiActivitySessionGroup]
}

enum AiActivityOrganizer {
    static func organize(
        snapshot: AiActivitySnapshotModel,
        selectedSessionKey: String?,
        selectedHost: String?,
        collapsePolls: Bool = true
    ) -> AiActivityOrganizedResult {
        var sessionMap: [String: AiActivitySessionSummary] = [:]
        var sessionOrder: [String] = []

        for sess in snapshot.active_sessions {
            let key = "sess:\(sess.session_id)"
            sessionMap[key] = AiActivitySessionSummary(
                key: key,
                agentKind: sess.resolvedAgentKind,
                displayName: sess.agentDisplayName,
                sessionLabel: sess.resolvedSessionTag,
                sessionId: sess.session_id,
                transport: sess.transport,
                isOnline: true,
                lastHost: sess.last_host,
                callCount: Int(sess.call_count),
                latestTimestamp: sess.last_seen_at
            )
            sessionOrder.append(key)
        }

        var eventCountsByKey: [String: Int] = [:]
        var hostSet: Set<String> = []

        for ev in snapshot.recent_events {
            if let host = ev.host, !host.isEmpty {
                hostSet.insert(host)
            }
            let key = ev.sessionGroupKey
            eventCountsByKey[key, default: 0] += 1
            if sessionMap[key] == nil {
                sessionMap[key] = AiActivitySessionSummary(
                    key: key,
                    agentKind: ev.resolvedAgentKind,
                    displayName: ev.agentDisplayName,
                    sessionLabel: ev.resolvedSessionTag,
                    sessionId: ev.session_id,
                    transport: nil,
                    isOnline: false,
                    lastHost: ev.host,
                    callCount: 0,
                    latestTimestamp: ev.timestamp
                )
                sessionOrder.append(key)
            }
        }

        let sessions: [AiActivitySessionSummary] = sessionOrder.compactMap { key in
            guard let base = sessionMap[key] else { return nil }
            let count = max(base.callCount, eventCountsByKey[key] ?? 0)
            return AiActivitySessionSummary(
                key: base.key,
                agentKind: base.agentKind,
                displayName: base.displayName,
                sessionLabel: base.sessionLabel,
                sessionId: base.sessionId,
                transport: base.transport,
                isOnline: base.isOnline,
                lastHost: base.lastHost,
                callCount: count,
                latestTimestamp: base.latestTimestamp
            )
        }.sorted { lhs, rhs in
            if lhs.isOnline != rhs.isOnline {
                return lhs.isOnline && !rhs.isOnline
            }
            return lhs.latestTimestamp > rhs.latestTimestamp
        }

        let filteredEvents = snapshot.recent_events.filter { ev in
            if let sessionKey = selectedSessionKey, ev.sessionGroupKey != sessionKey {
                return false
            }
            if let host = selectedHost, ev.host != host {
                return false
            }
            return true
        }

        let timelineItems = collapseItems(filteredEvents, enabled: collapsePolls)

        var groupedEvents: [String: [AiActivityEntryModel]] = [:]
        var groupKeysInOrder: [String] = []
        for ev in filteredEvents {
            let key = ev.sessionGroupKey
            if groupedEvents[key] == nil {
                groupKeysInOrder.append(key)
            }
            groupedEvents[key, default: []].append(ev)
        }

        let groups: [AiActivitySessionGroup] = groupKeysInOrder.compactMap { key in
            guard let events = groupedEvents[key], !events.isEmpty else { return nil }
            let summary = sessions.first(where: { $0.key == key }) ?? AiActivitySessionSummary(
                key: key,
                agentKind: events[0].resolvedAgentKind,
                displayName: events[0].agentDisplayName,
                sessionLabel: events[0].resolvedSessionTag,
                sessionId: events[0].session_id,
                transport: nil,
                isOnline: false,
                lastHost: events[0].host,
                callCount: events.count,
                latestTimestamp: events[0].timestamp
            )
            return AiActivitySessionGroup(
                summary: summary,
                items: collapseItems(events, enabled: collapsePolls)
            )
        }

        return AiActivityOrganizedResult(
            sessions: sessions,
            hosts: hostSet.sorted(),
            timelineItems: timelineItems,
            groups: groups
        )
    }

    private static func isCollapsiblePoll(_ ev: AiActivityEntryModel) -> Bool {
        let act = ev.action.lowercased()
        return act == "exec_poll" || act == "exec.poll" || act == "ai.exec_poll"
            || act == "read_output" || act == "exec.read_output" || act == "ai.read_output"
    }

    private static func collapseItems(
        _ events: [AiActivityEntryModel],
        enabled: Bool
    ) -> [AiActivityDisplayItem] {
        guard enabled else {
            return events.map { AiActivityDisplayItem(primary: $0, repeatCount: 1, totalDurationMs: $0.duration_ms) }
        }
        var out: [AiActivityDisplayItem] = []
        for ev in events {
            if let last = out.last,
               isCollapsiblePoll(ev),
               isCollapsiblePoll(last.primary),
               ev.sessionGroupKey == last.primary.sessionGroupKey,
               ev.action == last.primary.action,
               ev.command == last.primary.command,
               ev.host == last.primary.host,
               ev.status == last.primary.status
            {
                out[out.count - 1] = AiActivityDisplayItem(
                    primary: last.primary,
                    repeatCount: last.repeatCount + 1,
                    totalDurationMs: last.totalDurationMs + ev.duration_ms
                )
            } else {
                out.append(AiActivityDisplayItem(primary: ev, repeatCount: 1, totalDurationMs: ev.duration_ms))
            }
        }
        return out
    }
}

struct AiAgentBadgePill: View {
    let agentKind: String
    let displayName: String
    var sessionLabel: String? = nil
    var isOnline: Bool = false
    var compact: Bool = true

    var body: some View {
        let style = AiAgentVisualStyle.forKind(agentKind)
        HStack(spacing: compact ? 4 : 5) {
            if isOnline {
                Circle()
                    .fill(PorticoTheme.healthy)
                    .frame(width: 5.5, height: 5.5)
            } else {
                Image(systemName: style.icon)
                    .font(.system(size: compact ? 9 : 10, weight: .semibold))
                    .foregroundStyle(style.accent)
            }
            Text(displayName)
                .font(.system(size: compact ? 10 : 11, weight: .semibold))
                .foregroundStyle(style.accent)
            if let tag = sessionLabel, !tag.isEmpty {
                Text(tag)
                    .font(.system(size: compact ? 9.5 : 10.5, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(1)
            }
        }
        .padding(.horizontal, compact ? 6 : 8)
        .padding(.vertical, compact ? 2 : 3)
        .background(style.accent.opacity(0.11), in: Capsule())
        .overlay(Capsule().strokeBorder(style.accent.opacity(0.24), lineWidth: 0.75))
    }
}

struct AiSessionFilterBar: View {
    let sessions: [AiActivitySessionSummary]
    let hosts: [String]
    let totalCalls: Int
    @Binding var selectedSessionKey: String?
    @Binding var selectedHost: String?
    @Binding var feedMode: AiActivityFeedMode
    let pendingCount: Int
    let hasEvents: Bool
    let onOpenApprovals: () -> Void
    let onClearLog: () -> Void

    var body: some View {
        VStack(spacing: 8) {
            HStack(spacing: 10) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        filterChip(
                            title: "全部",
                            subtitle: totalCalls > 0 ? "\(totalCalls)" : nil,
                            accent: PorticoTheme.textPrimary,
                            isOnline: false,
                            icon: "square.stack.3d.up",
                            selected: selectedSessionKey == nil
                        ) {
                            selectedSessionKey = nil
                        }

                        if sessions.isEmpty {
                            HStack(spacing: 5) {
                                Circle()
                                    .fill(PorticoTheme.textTertiary.opacity(0.45))
                                    .frame(width: 6, height: 6)
                                Text("等待 Agent 连接或调用")
                                    .font(.system(size: 11))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .padding(.leading, 4)
                        } else {
                            ForEach(sessions) { sess in
                                let style = AiAgentVisualStyle.forKind(sess.agentKind)
                                filterChip(
                                    title: sess.pillTitle,
                                    subtitle: "\(sess.callCount)",
                                    accent: style.accent,
                                    isOnline: sess.isOnline,
                                    icon: style.icon,
                                    selected: selectedSessionKey == sess.key
                                ) {
                                    selectedSessionKey = (selectedSessionKey == sess.key) ? nil : sess.key
                                }
                            }
                        }
                    }
                }

                Spacer(minLength: 4)

                if hosts.count > 1 {
                    Menu {
                        Button("全部主机") { selectedHost = nil }
                        Divider()
                        ForEach(hosts, id: \.self) { host in
                            Button(host) { selectedHost = host }
                        }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "server.rack")
                                .font(.system(size: 10))
                            Text(selectedHost ?? "全部主机")
                                .font(.system(size: 11, weight: .medium))
                        }
                        .foregroundStyle(selectedHost == nil ? PorticoTheme.textSecondary : PorticoTheme.textPrimary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
                        )
                    }
                    .menuStyle(.borderlessButton)
                    .fixedSize()
                }

                Picker("", selection: $feedMode) {
                    ForEach(AiActivityFeedMode.allCases) { mode in
                        Text(mode.rawValue).tag(mode)
                    }
                }
                .labelsHidden()
                .pickerStyle(.segmented)
                .frame(width: 132)

                if pendingCount > 0 {
                    Button {
                        onOpenApprovals()
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "shield.lefthalf.filled")
                                .font(.system(size: 11))
                            Text("待审批 (\(pendingCount))")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                }

                if hasEvents {
                    Button("清空") {
                        onClearLog()
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
            }
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 10)
        .background(PorticoTheme.subBg.opacity(0.55))
    }

    private func filterChip(
        title: String,
        subtitle: String?,
        accent: Color,
        isOnline: Bool,
        icon: String,
        selected: Bool,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            HStack(spacing: 5) {
                if isOnline {
                    Circle()
                        .fill(PorticoTheme.healthy)
                        .frame(width: 6, height: 6)
                } else {
                    Image(systemName: icon)
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(selected ? accent : PorticoTheme.textSecondary)
                }
                Text(title)
                    .font(.system(size: 11.5, weight: selected ? .semibold : .medium))
                    .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                    .lineLimit(1)
                if let subtitle {
                    Text(subtitle)
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(selected ? accent : PorticoTheme.textTertiary)
                        .padding(.horizontal, 4)
                        .padding(.vertical, 1)
                        .background(
                            (selected ? accent.opacity(0.14) : PorticoTheme.divider.opacity(0.5)),
                            in: Capsule()
                        )
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 5)
            .background(
                selected ? PorticoTheme.cardBg : PorticoTheme.subBg.opacity(0.9),
                in: Capsule()
            )
            .overlay(
                Capsule().strokeBorder(
                    selected ? accent.opacity(0.55) : (isOnline ? PorticoTheme.healthy.opacity(0.35) : PorticoTheme.divider),
                    lineWidth: selected ? 1.25 : 1
                )
            )
        }
        .buttonStyle(.plain)
    }
}

struct AiActivityRowCard: View {
    let displayItem: AiActivityDisplayItem
    let isSelected: Bool
    let showAgentBadge: Bool
    let statusColor: Color
    let timeText: String
    let onSelect: () -> Void

    var body: some View {
        let item = displayItem.primary
        Button(action: onSelect) {
            VStack(alignment: .leading, spacing: 5) {
                if showAgentBadge {
                    HStack(spacing: 6) {
                        AiAgentBadgePill(
                            agentKind: item.resolvedAgentKind,
                            displayName: item.agentDisplayName,
                            sessionLabel: item.resolvedSessionTag,
                            compact: true
                        )
                        Spacer()
                        Text(timeText)
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }

                HStack(spacing: 6) {
                    Circle()
                        .fill(statusColor)
                        .frame(width: 6.5, height: 6.5)
                    Text(item.actionDisplayLabel)
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .help(item.action)
                    if displayItem.repeatCount > 1 {
                        Text("×\(displayItem.repeatCount)")
                            .font(.system(size: 9.5, weight: .semibold, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 5)
                            .padding(.vertical, 1)
                            .background(PorticoTheme.divider.opacity(0.65), in: Capsule())
                    }
                    if let host = item.host {
                        Text(host)
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)
                    }
                    Spacer()
                    if !showAgentBadge {
                        Text(timeText)
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    Text("\(displayItem.totalDurationMs)ms")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }

                if let task = item.cleanTask {
                    Text(task)
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary.opacity(0.88))
                        .lineLimit(1)
                }

                Text(item.command)
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(1)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(
                isSelected ? PorticoTheme.navActive : Color.clear,
                in: RoundedRectangle(cornerRadius: 8, style: .continuous)
            )
            .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
        }
        .buttonStyle(.plain)
    }
}
