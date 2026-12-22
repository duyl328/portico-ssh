<div align="center">

# Portico

**Local-First SSH Control Plane & Token-Smart AI Safe Execution Layer**

Headless 15 MB Rust Daemon (`porticod`) · Native Desktop Cockpits (SwiftUI / WPF / GTK4) · Zero Browser Engine · Zero Remote Agent

[![CI](https://github.com/duyl328/portico-ssh/actions/workflows/ci.yml/badge.svg)](https://github.com/duyl328/portico-ssh/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/duyl328/portico-ssh?label=release)](https://github.com/duyl328/portico-ssh/releases)
[![License](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/platform-macOS%20%7C%20Windows%20%7C%20Linux-blue)](#install)

English | [简体中文](README.zh-CN.md)

</div>

---

## What is Portico?

Portico is a **local-first SSH control plane** that unifies how **humans** and **AI coding agents** (Codex, Cursor, OpenCode, Antigravity, etc.) connect to remote Linux servers, GPU compute boxes (RTX 5090 / Mac Studio), and headless edge hardware (Jetson, Raspberry Pi, robots).

Instead of juggling a 400 MB Electron terminal plus brittle JSON-configured SSH MCP scripts that burn 50k tokens and expose raw private keys, Portico runs a single **~14.5 MB Rust daemon (`porticod`)** on your machine:

- **Headless-first & Headed-when-you-want**: Run pure CLI (`portico` / `pssh` / `portico approval watch`) + `SKILL.md` / MCP, keep a quiet **macOS Menu Bar companion (`.accessory`, no Dock icon)** for floating approvals, or summon the native SwiftUI / WPF / GTK4 fleet cockpit in milliseconds.
- **Zero-friction AI integration**: One command (`portico agent install`) injects a tiny ~40-token `SKILL.md` / MCP entry for your installed agents—zero manual JSON editing, zero per-host credential copying.
- **Built for AI Remote Compute & Edge Fleets**: Incremental dirty-only code sync, cursor-based async builds (`exec_start` / `exec_poll`), optimistic-locked `fs_patch`, multi-endpoint latency routing (LAN / Wi-Fi / VPN / Public) with `HostKeyAlias` anti-DHCP-spoofing, and zero-agent GPU/Jetson/Docker probes.

---

## Quantitative Benchmark (Real Host Verification)

Measured against a real Ubuntu + NVIDIA RTX 5090 host ([full QA report](docs/BENCHMARK_AND_QA_REPORT.md)):

| Metric | Raw SSH / Typical SSH MCP | **Portico** | Improvement |
|---|---|---|---|
| **Single-host full inspection** | ~1,101 tokens (5 round-trips) | **~135 tokens (1 round `ai inspect`)** | **-87.7% tokens**, 5× fewer turns |
| **Verbose build / test log compression** | 74 lines (~1,153 tokens) | **29 lines (~387 tokens)** | **-66.4% tokens**, zero false alarms |
| **Long-running builds / training** | Truncates or blocks on timeout | **`exec_start` + cursor `exec_poll`** (27 ms first chunk, exact exit code) | Zero duplicate tokens, no hangs |
| **Security policy adversarial suite** | 0% intercept or high false positives | **10/10 bypasses blocked (100% recall)**, **0/10 dev commands misclassified (0% FPR)** | Safe without daily friction |
| **Resident daemon memory (RSS)** | 300–500 MB (Electron clients) | **`porticod` 14.48 MB RSS** (zero WebView/Electron) | **20×–30× lighter** |

---

## Key Capabilities

### 1. Host × Command × Path 3D Policy Gate & 4-Tier Auto-Approval
All AI and automated mutation channels (`exec`, `exec_start`, `run_atomic`, `fs_patch`, `remote_sync`, SFTP write/delete, `tunnel.open`) pass through `porticod`'s deterministic middle-interception gate:
- **5 Host Security Tiers**: `DEV` · `STG` · `PROD` · `HW` (physical hardware/robots) · `RO` (read-only).
- **Scoped Rules & Path Sandbox**: Rules scoped by `Global / Tier / Group / Tag / Host` with `Allow / CountdownAuto / Ask / HandoverOnly / Deny` effects; system paths (`/etc`, `/boot`, `~/.ssh`) are protected by default.
- **4-Tier Progressive Auto-Approval**:
  1. Rule & tier allowlists (`DEV` L2 silent pass);
  2. **L2 Countdown Auto-Approve** (non-activating floating HUD card with cancelable countdown bar);
  3. **15-minute JIT Grants** (with one-click panic revoke from menu bar or CLI);
  4. **Sliding-window write rate-limit fuse** (halts runaway agent loops).
- **Hard Safety Floor**: `L3` high-risk commands and `sudo` are **never** eligible for silent or countdown auto-approval. On macOS, explicitly enabled hosts support **Touch ID gated `sudo -S`** (memory-only password injection with immediate `zeroize`, never exposed to AI, logs, or argv) or one-click **Terminal Handover**.

### 2. Headless + Headed Dual Mode
- **macOS Menu Bar Companion**: Runs in `.accessory` mode (`--agent-only` or when main window is closed) with non-activating top-right `NSPanel` approval cards, 2FA OTP prompts, and Touch ID verification.
- **Headless CLI Watcher**: `portico approval watch` streams pending approvals, countdowns, and 2FA challenges right in your terminal with single-key actions (`a` approve / `j` 15m JIT / `h` handover / `r` reject).
- **Native Three-Platform Cockpits**: SwiftUI + `SwiftTerm` (macOS), WPF Fluent 2 + ConPTY (Windows), GTK4 + Libadwaita + VTE4 (Linux)—plus one-click launch into your favorite external terminal (Ghostty / iTerm2 / Terminal.app / Windows Terminal).

### 3. Real-World SSH & Fleet Reliability
- **Multi-Endpoint Routing & Anti-Misidentification**: Attach LAN / Wi-Fi / VPN / Public endpoints to one logical host; concurrent RTT probing selects the fastest reachable route while `HostKeyAlias` catches DHCP IP swaps.
- **Full 2FA (`keyboard-interactive`) & Bastion Support**: Interactive OTP/2FA challenge routing to desktop HUD or CLI watcher, plus isolated `BastionShell` (`expect/send` menu login + randomized sentinel framing).
- **Cross-Host File Transfer & Port Tunnels**: 12-deep pipelined SFTP, local-edit auto-sync with conflict checks, Server-A ⇄ Server-B transfer (ephemeral direct transfer with local streaming fallback), and `-L` / `-R` / `-D` auto-healing tunnels.

---

## Install & Quick Start

### Download Prebuilt Releases
Grab the latest signed macOS `.dmg`, Windows `.zip`, Linux GTK4 package, or headless CLI tarball from [**GitHub Releases**](https://github.com/duyl328/portico-ssh/releases).

### Build from Source
```bash
# 1. Build Rust control plane (porticod + portico + pssh)
cargo build --release --workspace

# 2. Import existing ~/.ssh/config and start daemon
./target/release/portico host import
./target/release/portico overview

# 3. Auto-detect and install Skill / MCP for your local coding agents
./target/release/portico agent detect
./target/release/portico agent install

# 4. Run headless approval watcher (or launch native macOS/Windows/Linux app)
./target/release/portico approval watch
```

#### Build Native macOS App
```bash
./apps/macos/scripts/bundle-app.sh
open dist/Portico.app
# Or launch in headless menu-bar companion mode:
open dist/Portico.app --args --agent-only
```

---

## Documentation
- [PRD (v3.0)](docs/PRD.md)
- [Architecture & Protocol Contracts](docs/ARCHITECTURE.md)
- [AI Token Economics & Safety Protocol](docs/AI_PROTOCOL.md)
- [Benchmark & QA Report](docs/BENCHMARK_AND_QA_REPORT.md)
- [Future Roadmap & Backlog](docs/FUTURE_ROADMAP_AND_TODO.md)

## License
Portico is licensed under **MITNC-1.0** (`LicenseRef-MITNC-1.0`). See [LICENSE](LICENSE) for full terms.
