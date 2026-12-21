# Portico for Windows (Native WPF · .NET 10 · Zero Browser Kernel)

A 100% native, browser-free Windows 11 desktop workbench for **Portico SSH Control Plane**, built with **`.NET 10` WPF + Win32 Native Integrations** and backed by the shared cross-platform Rust `porticod.exe` daemon over Windows Named Pipes (`\\.\pipe\portico-daemon-<fnv1a64>`).

See [docs/WINDOWS_DESIGN_AND_PARITY.md](../../docs/WINDOWS_DESIGN_AND_PARITY.md) for the UI architecture specification, framework evaluation (WPF vs WinUI 3 / Avalonia / Rust GUI), and full feature parity matrix.

## Why Native WPF (.NET 10)?

- **100% Native, Zero Browser Kernel**: Direct DirectX/DirectWrite WPF rendering + Windows 11 DWM Mica backdrop & dark/light titlebar (`DwmSetWindowAttribute`), zero Electron, zero WebView2.
- **Ultra-Lightweight & Offline-Buildable**: **~557 KB** managed shell (`Portico.exe` 158 KB + `Portico.dll` 399 KB), **zero external NuGet dependencies**, builds offline in ~5 seconds.
- **Native Win32 System Integrations**:
  - **DPAPI (`crypt32.dll`)** `CurrentUser` machine-bound Vault key storage;
  - **ConPTY (`CreatePseudoConsole`)** multi-tab interactive SSH terminal hosting real `ssh.exe` with zero-disk Named Pipe SSH Agent (`SSH_AUTH_SOCK=\\.\pipe\portico-ag-...`) & Askpass injection;
  - **Global Hotkey (`RegisterHotKey`)** summon/hide from any Windows app (`Ctrl+Alt+P` and presets);
  - **Sleep/Wake Self-Heal** (`PowerModeChanged` Resume -> `daemon.reset_pool` + re-probe).

## Full Feature Parity (9 Workspaces + Native Popups)

1. **Fleet Overview**: Grid / Compact List layout toggle, live KPI strip, RTT & GPU/Docker badges, Probe All.
2. **Host Detail**: Live CPU/Mem/Disk/GPU (steel-teal) cards, storage volumes, multi-endpoint Lock/Probe, smart **Fingerprint Conflict Card** (switch to sibling / clone isolated host / trust new key), inline Workspaces CRUD, Safety Cautions.
3. **Terminal (ConPTY)**: Multi-tab interactive ConPTY SSH sessions, 6 curated color palettes (`Follow Theme`, `Obsidian Night`, `Midnight Ink`, `Nord Frost`, `Paper Light`, `Solarized Sand`), configurable font size, Ctrl+C, Quick Exec fallback, and 1-click handover to external Windows Terminal (`wt.exe`).
4. **Docker Control Plane**: All / Running / Stopped filter pills, search, Start / Stop / Restart, Logs in Terminal, and on-demand **Container Inspect** drawer (`docker.inspect`).
5. **Remote Files (SFTP)**: Breadcrumb/path bar, remote search (`sftp.search`), drag-and-drop upload, New File/Folder, Rename, `chmod`, Compress/Extract, Copy Path, double-click open with Windows default app + **`LocalEditWatcher` auto-sync on save**, **Cross-Host Server-to-Server transfer** (`transfer.cross_host`), transfer Pause/Resume/Cancel, and static SFTP Helper status/injection.
6. **Ports & Tunnels**: Live remote listening port discovery (`host.listening_ports` with Docker/process labels) + local loopback `127.0.0.1` tunnel management.
7. **Commands & Policy Rules**: Atomic Commands (`cmd.list/add/remove` + parameterized `ai.run_atomic`), Playbooks (`cmd.playbook_list`), and custom L1/L2/L3 Safety Policy Rules (`cmd.policy_list/add`).
8. **AI Safety & Activity Center**: 3-mode approval policy (`guard_high_risk` / `strict` / `delegate_to_agent`), live connected AI Clients strip, audit feed, and high-priority `ApprovalPopupWindow` (Approve / Terminal Handover / Reject).
9. **Settings & Diagnostics**: System/Light/Dark 3-mode appearance, Global Hotkey presets, Terminal theme swatches & font sizes, Connection & Network Policy (`config.network.get/set` + Reset SSH Pool), DPAPI Vault & Backup, AI Agent Skill/MCP 1-click installer, and live structured log viewer + 1-click Diagnostic Bundle export.

## Prerequisites (Windows 10 / 11 x64)

- Rust MSVC toolchain (`rustup` + Visual Studio Build Tools MSVC — zero NASM or CMake required; `russh` uses `ring`)
- `.NET 10 SDK` (`Microsoft.WindowsDesktop.App` for WPF)
- OpenSSH Client (`ssh.exe`, built into Windows 10/11) and optional Windows Terminal (`wt.exe`)

## Build, Install & Verify

```powershell
# 1. Build the shared Rust control plane
cargo build --release -p portico-daemon -p portico-cli

# 2. Build & run the native WPF app
dotnet run --project apps\windows\src\Portico.Windows\Portico.Windows.csproj -c Release

# 3. Zero-UAC User-Space Installer (%LOCALAPPDATA%\Portico + User PATH + Start Menu shortcut)
.\apps\windows\scripts\install.ps1

# 4. Full verification suite on Windows
cargo test --workspace
dotnet run --project apps\windows\tests\Portico.Windows.Tests\Portico.Windows.Tests.csproj -c Release
.\apps\windows\scripts\e2e_self_test.ps1
.\apps\windows\src\Portico.Windows\bin\Release\net10.0-windows\Portico.exe --qa-render .\qa-shots
```

## Keyboard Shortcuts

- `Ctrl+Alt+P` (customizable global hotkey) — Summon / hide Portico from anywhere on Windows
- `Ctrl+K` — Quick Jump fuzzy host launcher (`Enter` opens ConPTY SSH tab, `Shift+Enter` inspects host)
- `Ctrl+Alt+S` — Collapse / expand sidebar
- `Ctrl+T` — Open new ConPTY SSH tab for selected host
- `Ctrl+R` / `F5` — Refresh active view
- `Ctrl+N` — Add Host (with multi-endpoint editor)
- `Ctrl+I` — Import `~/.ssh/config`
- `Ctrl+0` — Fleet Overview
- `Ctrl+,` — Settings & Diagnostics
