import AppKit
import Carbon.HIToolbox
import Foundation
import SwiftUI

/// Global app color appearance preference (applies to both AppKit vibrancy/windows and SwiftUI).
enum AppAppearanceMode: String, CaseIterable, Identifiable {
    case system
    case light
    case dark

    var id: String { rawValue }

    var title: String {
        switch self {
        case .system: return "跟随系统"
        case .light: return "浅色"
        case .dark: return "深色"
        }
    }

    var icon: String {
        switch self {
        case .system: return "circle.lefthalf.filled"
        case .light: return "sun.max"
        case .dark: return "moon"
        }
    }

    var colorScheme: ColorScheme? {
        switch self {
        case .system: return nil
        case .light: return .light
        case .dark: return .dark
        }
    }

    @MainActor
    func applyToApp() {
        switch self {
        case .system:
            NSApp.appearance = nil
        case .light:
            NSApp.appearance = NSAppearance(named: .aqua)
        case .dark:
            NSApp.appearance = NSAppearance(named: .darkAqua)
        }
    }

    /// Resolves whether the current effective macOS appearance is dark.
    @MainActor
    var isEffectivelyDark: Bool {
        switch self {
        case .light: return false
        case .dark: return true
        case .system:
            let match = NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua])
            return match == .darkAqua
        }
    }
}

/// Serializable Carbon global hotkey specification (keyCode + Carbon modifier flags).
struct GlobalHotkeySpec: Codable, Equatable, Hashable {
    var keyCode: UInt32
    var carbonModifiers: UInt32

    static let optionSpace = GlobalHotkeySpec(
        keyCode: UInt32(kVK_Space),
        carbonModifiers: UInt32(optionKey)
    )
    static let controlOptionP = GlobalHotkeySpec(
        keyCode: UInt32(kVK_ANSI_P),
        carbonModifiers: UInt32(controlKey | optionKey)
    )
    static let optionGrave = GlobalHotkeySpec(
        keyCode: UInt32(kVK_ANSI_Grave),
        carbonModifiers: UInt32(optionKey)
    )
    static let shiftCommandP = GlobalHotkeySpec(
        keyCode: UInt32(kVK_ANSI_P),
        carbonModifiers: UInt32(shiftKey | cmdKey)
    )

    static let presets: [(label: String, spec: GlobalHotkeySpec)] = [
        ("⌥ Space", .optionSpace),
        ("⌃⌥ P", .controlOptionP),
        ("⌥ `", .optionGrave),
        ("⇧⌘ P", .shiftCommandP),
    ]

    var displayLabel: String {
        var out = ""
        if (carbonModifiers & UInt32(controlKey)) != 0 { out += "⌃" }
        if (carbonModifiers & UInt32(optionKey)) != 0 { out += "⌥" }
        if (carbonModifiers & UInt32(shiftKey)) != 0 { out += "⇧" }
        if (carbonModifiers & UInt32(cmdKey)) != 0 { out += "⌘" }
        out += Self.keyName(for: keyCode)
        return out
    }

    /// Converts an AppKit `NSEvent` keyDown into a valid global hotkey (requires at least one modifier).
    static func from(event: NSEvent) -> GlobalHotkeySpec? {
        let flags = event.modifierFlags.intersection([.command, .option, .control, .shift])
        // Require at least Command, Option, or Control so plain typing or Shift+letter is never hijacked.
        let hasPrimaryModifier = flags.contains(.command) || flags.contains(.option) || flags.contains(.control)
        guard hasPrimaryModifier else { return nil }

        var carbonMods: UInt32 = 0
        if flags.contains(.command) { carbonMods |= UInt32(cmdKey) }
        if flags.contains(.option) { carbonMods |= UInt32(optionKey) }
        if flags.contains(.control) { carbonMods |= UInt32(controlKey) }
        if flags.contains(.shift) { carbonMods |= UInt32(shiftKey) }

        let kc = UInt32(event.keyCode)
        // Ignore pure modifier keys or Escape.
        if kc == UInt32(kVK_Escape) { return nil }
        return GlobalHotkeySpec(keyCode: kc, carbonModifiers: carbonMods)
    }

    private static func keyName(for keyCode: UInt32) -> String {
        switch Int(keyCode) {
        case kVK_Space: return " Space"
        case kVK_Return: return " ↩"
        case kVK_Tab: return " ⇥"
        case kVK_Delete: return " ⌫"
        case kVK_ANSI_Grave: return " `"
        case kVK_ANSI_Minus: return " -"
        case kVK_ANSI_Equal: return " ="
        case kVK_ANSI_LeftBracket: return " ["
        case kVK_ANSI_RightBracket: return " ]"
        case kVK_ANSI_Backslash: return " \\"
        case kVK_ANSI_Semicolon: return " ;"
        case kVK_ANSI_Quote: return " '"
        case kVK_ANSI_Comma: return " ,"
        case kVK_ANSI_Period: return " ."
        case kVK_ANSI_Slash: return " /"
        case kVK_ANSI_A: return " A"
        case kVK_ANSI_B: return " B"
        case kVK_ANSI_C: return " C"
        case kVK_ANSI_D: return " D"
        case kVK_ANSI_E: return " E"
        case kVK_ANSI_F: return " F"
        case kVK_ANSI_G: return " G"
        case kVK_ANSI_H: return " H"
        case kVK_ANSI_I: return " I"
        case kVK_ANSI_J: return " J"
        case kVK_ANSI_K: return " K"
        case kVK_ANSI_L: return " L"
        case kVK_ANSI_M: return " M"
        case kVK_ANSI_N: return " N"
        case kVK_ANSI_O: return " O"
        case kVK_ANSI_P: return " P"
        case kVK_ANSI_Q: return " Q"
        case kVK_ANSI_R: return " R"
        case kVK_ANSI_S: return " S"
        case kVK_ANSI_T: return " T"
        case kVK_ANSI_U: return " U"
        case kVK_ANSI_V: return " V"
        case kVK_ANSI_W: return " W"
        case kVK_ANSI_X: return " X"
        case kVK_ANSI_Y: return " Y"
        case kVK_ANSI_Z: return " Z"
        case kVK_ANSI_0: return " 0"
        case kVK_ANSI_1: return " 1"
        case kVK_ANSI_2: return " 2"
        case kVK_ANSI_3: return " 3"
        case kVK_ANSI_4: return " 4"
        case kVK_ANSI_5: return " 5"
        case kVK_ANSI_6: return " 6"
        case kVK_ANSI_7: return " 7"
        case kVK_ANSI_8: return " 8"
        case kVK_ANSI_9: return " 9"
        case kVK_F1: return " F1"
        case kVK_F2: return " F2"
        case kVK_F3: return " F3"
        case kVK_F4: return " F4"
        case kVK_F5: return " F5"
        case kVK_F6: return " F6"
        case kVK_F7: return " F7"
        case kVK_F8: return " F8"
        case kVK_F9: return " F9"
        case kVK_F10: return " F10"
        case kVK_F11: return " F11"
        case kVK_F12: return " F12"
        default: return " #\(keyCode)"
        }
    }
}

/// Registers a system-wide macOS hotkey via Carbon `RegisterEventHotKey`
/// (requires NO Accessibility permission) to toggle Portico's main window from any app.
@MainActor
final class GlobalHotkeyManager {
    static let shared = GlobalHotkeyManager()

    private var eventHandlerRef: EventHandlerRef?
    private var hotKeyRef: EventHotKeyRef?
    private var onTrigger: (() -> Void)?
    private static let signature: OSType = 0x5054_434F // 'PTCO'
    private static let hotKeyId: UInt32 = 1

    private init() {}

    func configure(enabled: Bool, spec: GlobalHotkeySpec, onTrigger: @escaping () -> Void) -> Bool {
        self.onTrigger = onTrigger
        unregister()
        guard enabled else { return true }

        installHandlerIfNeeded()

        let hkID = EventHotKeyID(signature: Self.signature, id: Self.hotKeyId)
        let status = RegisterEventHotKey(
            spec.keyCode,
            spec.carbonModifiers,
            hkID,
            GetApplicationEventTarget(),
            0,
            &hotKeyRef
        )
        if status != noErr {
            ClientLogger.shared.warn(
                "hotkey",
                "hotkey.register_failed",
                detail: "spec=\(spec.displayLabel) status=\(status)",
                errorCode: "carbon_\(status)"
            )
        }
        return status == noErr
    }

    func unregister() {
        if let ref = hotKeyRef {
            UnregisterEventHotKey(ref)
            hotKeyRef = nil
        }
    }

    private func installHandlerIfNeeded() {
        guard eventHandlerRef == nil else { return }
        var eventSpec = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )
        let callback: EventHandlerUPP = { _, event, _ in
            guard let event else { return OSStatus(eventNotHandledErr) }
            var hkID = EventHotKeyID()
            let err = GetEventParameter(
                event,
                EventParamName(kEventParamDirectObject),
                EventParamType(typeEventHotKeyID),
                nil,
                MemoryLayout<EventHotKeyID>.size,
                nil,
                &hkID
            )
            guard err == noErr, hkID.signature == GlobalHotkeyManager.signature else {
                return OSStatus(eventNotHandledErr)
            }
            Task { @MainActor in
                GlobalHotkeyManager.shared.handleTriggered()
            }
            return noErr
        }

        let installStatus = InstallEventHandler(
            GetApplicationEventTarget(),
            callback,
            1,
            &eventSpec,
            nil,
            &eventHandlerRef
        )
        if installStatus != noErr {
            ClientLogger.shared.warn(
                "hotkey",
                "hotkey.handler_install_failed",
                detail: "status=\(installStatus)",
                errorCode: "carbon_\(installStatus)"
            )
        }
    }

    private func handleTriggered() {
        onTrigger?()
    }

    /// Toggles the main Portico window cleanly: hides back to previous app if currently frontmost,
    /// otherwise activates and brings Portico to the foreground immediately.
    static func toggleMainWindow(preferredWindow: NSWindow?) {
        let window = preferredWindow
            ?? NSApp.windows.first(where: { $0.canBecomeKey && !($0 is NSPanel) })
            ?? NSApp.mainWindow

        if NSApp.isActive, let window, window.isVisible, !window.isMiniaturized {
            window.orderOut(nil)
            NSApp.hide(nil)
        } else {
            NSApp.unhide(nil)
            if let window {
                if window.isMiniaturized {
                    window.deminiaturize(nil)
                }
                window.makeKeyAndOrderFront(nil)
            }
            NSApp.activate(ignoringOtherApps: true)
        }
    }
}

/// Interactive shortcut recorder pill: click to capture any modifier + key combo (Esc cancels).
struct GlobalHotkeyRecorderButton: View {
    @Binding var spec: GlobalHotkeySpec
    let isRegistered: Bool
    var onRecorded: ((GlobalHotkeySpec) -> Void)? = nil

    @State private var isRecording = false
    @State private var monitor: Any?

    var body: some View {
        Button {
            if isRecording {
                stopRecording()
            } else {
                startRecording()
            }
        } label: {
            HStack(spacing: 6) {
                if isRecording {
                    Circle()
                        .fill(PorticoTheme.warn)
                        .frame(width: 6, height: 6)
                    Text("按下组合键… (Esc 取消)")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.warn)
                } else {
                    Image(systemName: "keyboard")
                        .font(.system(size: 11))
                        .foregroundStyle(isRegistered ? PorticoTheme.textSecondary : PorticoTheme.danger)
                    Text(spec.displayLabel)
                        .font(.system(size: 12, weight: .semibold, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("点击录制")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 5.5)
            .background(
                isRecording ? PorticoTheme.warnSoft : PorticoTheme.secondaryBtnBg,
                in: RoundedRectangle(cornerRadius: 7, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .strokeBorder(
                        isRecording
                            ? PorticoTheme.warn.opacity(0.6)
                            : (!isRegistered ? PorticoTheme.danger.opacity(0.6) : PorticoTheme.secondaryBtnBorder),
                        lineWidth: 1
                    )
            )
        }
        .buttonStyle(.plain)
        .onDisappear { stopRecording() }
    }

    private func startRecording() {
        stopRecording()
        isRecording = true
        // Temporarily unregister current hotkey while recording so user can re-record same combo
        GlobalHotkeyManager.shared.unregister()
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            if event.keyCode == UInt16(kVK_Escape) {
                DispatchQueue.main.async {
                    stopRecording()
                }
                return nil
            }
            if let captured = GlobalHotkeySpec.from(event: event) {
                DispatchQueue.main.async {
                    spec = captured
                    onRecorded?(captured)
                    stopRecording()
                }
                return nil
            }
            return event
        }
    }

    private func stopRecording() {
        isRecording = false
        if let monitor {
            NSEvent.removeMonitor(monitor)
            self.monitor = nil
        }
        onRecorded?(spec)
    }
}

