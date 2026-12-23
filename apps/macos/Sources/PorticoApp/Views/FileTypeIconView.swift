import AppKit
import SwiftUI

/// JetBrains IDEA-inspired semantic file-type descriptor (distinct icon + calm refined accent color + badge).
struct SemanticFileIconSpec {
    let symbol: String
    let tint: Color
    let badgeText: String?

    static func resolve(for entry: RemoteFileEntry) -> SemanticFileIconSpec {
        if entry.isDirectory {
            return SemanticFileIconSpec(
                symbol: "folder.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.45, green: 0.67, blue: 0.92, alpha: 1.0)),
                badgeText: nil
            )
        }

        let lowerName = entry.name.lowercased()
        let ext = entry.fileExtension

        // Special filenames (Dockerfile, Makefile, .gitignore, docker-compose, etc.)
        if lowerName == "dockerfile" || lowerName.hasPrefix("dockerfile.") || lowerName.hasPrefix("docker-compose") || lowerName == "compose.yml" || lowerName == "compose.yaml" {
            return SemanticFileIconSpec(
                symbol: "shippingbox.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.27, green: 0.65, blue: 0.95, alpha: 1.0)),
                badgeText: "DOCKER"
            )
        }
        if lowerName == "makefile" || lowerName == "cmakelists.txt" || lowerName == "justfile" {
            return SemanticFileIconSpec(
                symbol: "hammer.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.62, green: 0.67, blue: 0.74, alpha: 1.0)),
                badgeText: "BUILD"
            )
        }
        if lowerName == ".gitignore" || lowerName == ".gitmodules" || lowerName == ".gitattributes" {
            return SemanticFileIconSpec(
                symbol: "arrow.triangle.branch",
                tint: Color(nsColor: NSColor(calibratedRed: 0.92, green: 0.44, blue: 0.28, alpha: 1.0)),
                badgeText: "GIT"
            )
        }
        if lowerName == ".env" || lowerName.hasPrefix(".env.") {
            return SemanticFileIconSpec(
                symbol: "key.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.91, green: 0.72, blue: 0.28, alpha: 1.0)),
                badgeText: "ENV"
            )
        }

        switch ext {
        // Web & Frontend
        case "html", "htm":
            return SemanticFileIconSpec(
                symbol: "globe",
                tint: Color(nsColor: NSColor(calibratedRed: 0.93, green: 0.47, blue: 0.25, alpha: 1.0)),
                badgeText: "HTML"
            )
        case "css", "scss", "sass", "less":
            return SemanticFileIconSpec(
                symbol: "paintbrush.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.32, green: 0.62, blue: 0.95, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "js", "mjs", "cjs":
            return SemanticFileIconSpec(
                symbol: "curlybraces",
                tint: Color(nsColor: NSColor(calibratedRed: 0.95, green: 0.78, blue: 0.26, alpha: 1.0)),
                badgeText: "JS"
            )
        case "ts", "mts", "cts":
            return SemanticFileIconSpec(
                symbol: "curlybraces.square.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.30, green: 0.60, blue: 0.94, alpha: 1.0)),
                badgeText: "TS"
            )
        case "jsx", "tsx":
            return SemanticFileIconSpec(
                symbol: "atom",
                tint: Color(nsColor: NSColor(calibratedRed: 0.38, green: 0.80, blue: 0.94, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "vue":
            return SemanticFileIconSpec(
                symbol: "chevron.down.square.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.28, green: 0.76, blue: 0.54, alpha: 1.0)),
                badgeText: "VUE"
            )

        // Languages
        case "rs":
            return SemanticFileIconSpec(
                symbol: "gearshape.2.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.89, green: 0.48, blue: 0.29, alpha: 1.0)),
                badgeText: "RS"
            )
        case "swift":
            return SemanticFileIconSpec(
                symbol: "swift",
                tint: Color(nsColor: NSColor(calibratedRed: 0.94, green: 0.42, blue: 0.27, alpha: 1.0)),
                badgeText: "SWIFT"
            )
        case "py", "pyi":
            return SemanticFileIconSpec(
                symbol: "chevron.left.forwardslash.chevron.right",
                tint: Color(nsColor: NSColor(calibratedRed: 0.35, green: 0.65, blue: 0.92, alpha: 1.0)),
                badgeText: "PY"
            )
        case "go":
            return SemanticFileIconSpec(
                symbol: "bolt.horizontal.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.30, green: 0.78, blue: 0.88, alpha: 1.0)),
                badgeText: "GO"
            )
        case "c", "h":
            return SemanticFileIconSpec(
                symbol: "c.square.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.46, green: 0.58, blue: 0.92, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "cpp", "cc", "cxx", "hpp":
            return SemanticFileIconSpec(
                symbol: "plus.forwardslash.minus",
                tint: Color(nsColor: NSColor(calibratedRed: 0.48, green: 0.56, blue: 0.94, alpha: 1.0)),
                badgeText: "C++"
            )
        case "java", "kt", "kts":
            return SemanticFileIconSpec(
                symbol: "cup.and.saucer.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.88, green: 0.54, blue: 0.28, alpha: 1.0)),
                badgeText: ext == "java" ? "JAVA" : "KT"
            )
        case "lua":
            return SemanticFileIconSpec(
                symbol: "moon.circle.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.38, green: 0.54, blue: 0.94, alpha: 1.0)),
                badgeText: "LUA"
            )
        case "sh", "bash", "zsh", "fish":
            return SemanticFileIconSpec(
                symbol: "terminal.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.34, green: 0.78, blue: 0.48, alpha: 1.0)),
                badgeText: "SH"
            )

        // Config & Structured Data
        case "json", "jsonc", "jsonl":
            return SemanticFileIconSpec(
                symbol: "curlybraces",
                tint: Color(nsColor: NSColor(calibratedRed: 0.90, green: 0.72, blue: 0.28, alpha: 1.0)),
                badgeText: "JSON"
            )
        case "yaml", "yml":
            return SemanticFileIconSpec(
                symbol: "list.bullet.indent",
                tint: Color(nsColor: NSColor(calibratedRed: 0.88, green: 0.42, blue: 0.56, alpha: 1.0)),
                badgeText: "YAML"
            )
        case "toml", "ini", "conf", "cfg", "properties", "service":
            return SemanticFileIconSpec(
                symbol: "slider.horizontal.3",
                tint: Color(nsColor: NSColor(calibratedRed: 0.62, green: 0.68, blue: 0.78, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "xml", "plist", "xacro", "urdf", "launch":
            return SemanticFileIconSpec(
                symbol: "chevron.left.forwardslash.chevron.right",
                tint: Color(nsColor: NSColor(calibratedRed: 0.90, green: 0.56, blue: 0.28, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "sql", "db", "sqlite", "sqlite3":
            return SemanticFileIconSpec(
                symbol: "cylinder.split.1x2.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.35, green: 0.66, blue: 0.94, alpha: 1.0)),
                badgeText: "SQL"
            )
        case "csv", "tsv":
            return SemanticFileIconSpec(
                symbol: "tablecells.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.34, green: 0.76, blue: 0.50, alpha: 1.0)),
                badgeText: ext.uppercased()
            )

        // Docs & Text
        case "md", "mdx", "markdown":
            return SemanticFileIconSpec(
                symbol: "doc.richtext.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.42, green: 0.72, blue: 0.96, alpha: 1.0)),
                badgeText: "MD"
            )
        case "txt", "rst":
            return SemanticFileIconSpec(
                symbol: "doc.text.fill",
                tint: PorticoTheme.textSecondary,
                badgeText: "TXT"
            )
        case "pdf":
            return SemanticFileIconSpec(
                symbol: "doc.text.magnifyingglass",
                tint: Color(nsColor: NSColor(calibratedRed: 0.90, green: 0.34, blue: 0.34, alpha: 1.0)),
                badgeText: "PDF"
            )
        case "log", "err", "out":
            return SemanticFileIconSpec(
                symbol: "text.alignleft",
                tint: Color(nsColor: NSColor(calibratedRed: 0.64, green: 0.66, blue: 0.70, alpha: 1.0)),
                badgeText: "LOG"
            )

        // Media
        case "png", "jpg", "jpeg", "gif", "webp", "heic", "bmp", "ico", "svg":
            return SemanticFileIconSpec(
                symbol: "photo.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.32, green: 0.76, blue: 0.72, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "mp4", "mov", "mkv", "avi", "webm":
            return SemanticFileIconSpec(
                symbol: "film.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.68, green: 0.48, blue: 0.94, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "mp3", "wav", "flac", "aac", "ogg":
            return SemanticFileIconSpec(
                symbol: "waveform",
                tint: Color(nsColor: NSColor(calibratedRed: 0.90, green: 0.45, blue: 0.68, alpha: 1.0)),
                badgeText: ext.uppercased()
            )

        // Archives & Packages
        case "gz", "tgz", "zip", "tar", "xz", "bz2", "zst", "7z", "rar", "ipk", "deb", "rpm", "dmg":
            return SemanticFileIconSpec(
                symbol: "archivebox.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.84, green: 0.62, blue: 0.34, alpha: 1.0)),
                badgeText: ext.uppercased()
            )

        // Security & Keys
        case "pem", "key", "pub", "crt", "cer", "p12":
            return SemanticFileIconSpec(
                symbol: "key.horizontal.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.92, green: 0.72, blue: 0.28, alpha: 1.0)),
                badgeText: ext.uppercased()
            )

        // AI Models / Binary / Robotics
        case "onnx", "trt", "engine", "pt", "pth", "safetensors", "gguf", "bin", "so", "dylib":
            return SemanticFileIconSpec(
                symbol: "cpu.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.70, green: 0.50, blue: 0.94, alpha: 1.0)),
                badgeText: ext.uppercased()
            )
        case "mcap", "bag", "db3", "pcd", "ply":
            return SemanticFileIconSpec(
                symbol: "cube.transparent.fill",
                tint: Color(nsColor: NSColor(calibratedRed: 0.34, green: 0.74, blue: 0.86, alpha: 1.0)),
                badgeText: ext.uppercased()
            )

        default:
            return SemanticFileIconSpec(
                symbol: entry.isSymlink ? "link" : "doc.fill",
                tint: PorticoTheme.textTertiary,
                badgeText: ext.isEmpty ? nil : String(ext.uppercased().prefix(5))
            )
        }
    }
}

/// Compact row icon (List / Miller Columns) or rich large icon with IDEA-style extension badge (Grid / Inspector).
struct FileTypeIconView: View {
    let entry: RemoteFileEntry
    var size: CGFloat = 15
    var showLargeBadge: Bool = false

    private var spec: SemanticFileIconSpec {
        SemanticFileIconSpec.resolve(for: entry)
    }

    var body: some View {
        if showLargeBadge {
            ZStack(alignment: .bottomTrailing) {
                RoundedRectangle(cornerRadius: size * 0.24, style: .continuous)
                    .fill(spec.tint.opacity(0.12))
                    .frame(width: size, height: size)
                    .overlay(
                        RoundedRectangle(cornerRadius: size * 0.24, style: .continuous)
                            .strokeBorder(spec.tint.opacity(0.24), lineWidth: 1)
                    )
                    .overlay {
                        Image(systemName: spec.symbol)
                            .font(.system(size: size * 0.44, weight: .medium))
                            .foregroundStyle(spec.tint)
                    }

                if entry.isSymlink {
                    Image(systemName: "arrow.uturn.forward")
                        .font(.system(size: max(8, size * 0.16), weight: .bold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(3)
                        .background(PorticoTheme.cardBg, in: Circle())
                        .overlay(Circle().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                        .offset(x: 3, y: 3)
                } else if let badge = spec.badgeText {
                    Text(badge)
                        .font(.system(size: max(7.5, size * 0.145), weight: .bold, design: .monospaced))
                        .foregroundStyle(Color.white)
                        .padding(.horizontal, 4)
                        .padding(.vertical, 1.5)
                        .background(spec.tint.opacity(0.9), in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                        .offset(x: 4, y: 3)
                }
            }
        } else {
            ZStack(alignment: .bottomTrailing) {
                Image(systemName: spec.symbol)
                    .font(.system(size: size, weight: entry.isDirectory ? .medium : .regular))
                    .foregroundStyle(spec.tint)
                    .frame(width: size + 3, height: size + 3, alignment: .center)

                if entry.isSymlink {
                    Image(systemName: "arrow.up.right")
                        .font(.system(size: 6.5, weight: .bold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(1.5)
                        .background(PorticoTheme.cardBg, in: Circle())
                        .offset(x: 2, y: 2)
                }
            }
        }
    }
}

/// Interactive horizontal drag handle for resizing Miller Columns and List View columns smoothly.
struct ColumnResizeHandle: View {
    @Binding var width: CGFloat
    let minWidth: CGFloat
    let maxWidth: CGFloat
    let defaultWidth: CGFloat
    /// Set to `-1` when dragging left widens a trailing-anchored column (e.g. List view right columns).
    var direction: CGFloat = 1
    var visibleHeight: CGFloat? = nil

    @State private var dragStartWidth: CGFloat?
    @State private var isHovered = false
    @State private var didPushCursor = false

    private func updateCursorState() {
        let shouldShow = isHovered || dragStartWidth != nil
        if shouldShow && !didPushCursor {
            NSCursor.resizeLeftRight.push()
            didPushCursor = true
        } else if !shouldShow && didPushCursor {
            NSCursor.pop()
            didPushCursor = false
        }
    }

    var body: some View {
        ZStack {
            Color.clear
                .frame(width: 7)
                .frame(maxHeight: visibleHeight ?? .infinity)
            Rectangle()
                .fill(isHovered || dragStartWidth != nil ? PorticoTheme.textSecondary.opacity(0.75) : PorticoTheme.divider)
                .frame(width: isHovered || dragStartWidth != nil ? 1.5 : 1)
                .frame(maxHeight: visibleHeight ?? .infinity)
        }
        .contentShape(Rectangle())
        .onHover { hovering in
            isHovered = hovering
            updateCursorState()
        }
        .onDisappear {
            if didPushCursor {
                NSCursor.pop()
                didPushCursor = false
            }
        }
        .gesture(
            DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged { value in
                    if dragStartWidth == nil {
                        dragStartWidth = width
                        updateCursorState()
                    }
                    let proposed = (dragStartWidth ?? width) + value.translation.width * direction
                    width = min(max(proposed, minWidth), maxWidth).rounded()
                }
                .onEnded { _ in
                    dragStartWidth = nil
                    updateCursorState()
                }
        )
        .onTapGesture(count: 2) {
            withAnimation(.spring(response: 0.22, dampingFraction: 0.88)) {
                width = defaultWidth
            }
        }
    }
}
