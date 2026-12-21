# Portico for Linux (Native GTK4 + Libadwaita)

A native, browser-free Linux desktop shell for **Portico SSH Control Plane**, built with **GTK4 + Libadwaita** (GNOME HIG) and backed by the shared cross-platform Rust `porticod` daemon over a local Unix Domain Socket.

## Why GTK4 + Libadwaita (PyGObject)?

- **100% Native, Zero Browser Kernel**: Binds directly to system `libgtk-4`, `libadwaita-1`, `libsecret-1`, and optional `libvte-2.91-gtk4` (`Vte 3.91`). No Electron, no Tauri WebView.
- **Zero `-dev` Headers Needed on Ubuntu / Fedora / Arch Desktops**: Standard GNOME desktops already ship `python3-gi`, `gir1.2-gtk-4.0`, `gir1.2-adw-1`, and `gir1.2-secret-1`.
- **Same Local Control Plane as macOS**: Talks to Rust `porticod` over line-delimited JSON-RPC (`$XDG_DATA_HOME/portico/porticod.sock`), sharing SSH connection pooling, encrypted Vault, SFTP transfers, port forwarding, and AI safety approvals with `portico` CLI & MCP.

## Prerequisites (Ubuntu / Debian)

Pre-installed on Ubuntu 24.04+ / 26.04 Desktop:

```bash
# Already present on standard GNOME Desktop; install on minimal/server images:
sudo apt install python3-gi gir1.2-gtk-4.0 gir1.2-adw-1 gir1.2-secret-1
# Optional: enables native embedded VTE4 terminal tab (otherwise uses external terminal + quick shell)
sudo apt install gir1.2-vte-3.91
```

## Build & Run from Source

```bash
# 1. Build the Rust control plane
cargo build --release -p portico-daemon -p portico-cli

# 2. Launch the GTK4 app directly
./apps/linux/portico-linux
```

## User-Space Desktop Installation (No `sudo`)

```bash
./apps/linux/install.sh
```

Installs `porticod`, `portico`, `portico-linux`, desktop icon, and `.desktop` launcher into `~/.local/`.

## Headless / Remote Visual Preview (Broadway)

```bash
gtk4-broadwayd :5 --port 8085 &
GDK_BACKEND=broadway BROADWAY_DISPLAY=:5 ./apps/linux/portico-linux
```

## Keyboard Shortcuts

- `Ctrl+K` — Quick Jump fuzzy host launcher (`Enter` opens terminal)
- `Ctrl+R` / `F5` — Refresh active host telemetry / files / tunnels / AI center
- `Ctrl+N` — Add Host
- `Ctrl+I` — Import `~/.ssh/config`
- `Ctrl+T` — Open Terminal for selected host
- `Ctrl+,` — Preferences (Light/Dark theme, Keyring, AI Agent Skill/MCP installer)
