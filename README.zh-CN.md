<div align="center">

# Portico

**本地优先的 SSH 控制面与省 Token AI 安全执行层**

15 MB 无头 Rust 常驻引擎（`porticod`）· 三端真原生驾驶舱（SwiftUI / WPF / GTK4）· 零浏览器内核 · 零远端 Agent

[![CI](https://github.com/duyl328/portico-ssh/actions/workflows/ci.yml/badge.svg)](https://github.com/duyl328/portico-ssh/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/duyl328/portico-ssh?label=release)](https://github.com/duyl328/portico-ssh/releases)
[![License](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/platform-macOS%20%7C%20Windows%20%7C%20Linux-blue)](#安装与快速上手)

[English](README.md) | 简体中文

</div>

---

## Portico 是什么？

Portico 是一款**长在你自己电脑上的本地 SSH 控制面与 AI 安全执行层**，专门打通**人类**与**本地 AI Coding Agent**（Codex、Cursor、OpenCode、Antigravity 等）操控多台 Linux 服务器、本地 GPU 算力机（RTX 5090 / Mac Studio）以及无屏边缘硬件（Jetson、树莓派、机器狗/机械臂）的最后一公里。

告别 400 MB 吃内存的 Electron 终端，也告别手改 JSON、狂烧 5 万 Token 且暴露私钥的裸 SSH MCP——Portico 用一个 **~14.5 MB 的本地 Rust 守护进程（`porticod`）** 统一承载一切：

- **有头 + 无头双形态自由切换**：纯命令行（`portico` / `pssh` / `portico approval watch`）即可满血跑；平时在 macOS 以**纯菜单栏无头伴侣（`.accessory`，不占 Dock）**静默常驻并弹出右上角非激活审批浮窗；想亲自动手时 0.2 秒唤出原生 SwiftUI / WPF / GTK4 工作台。
- **一键无感接入本机全部 AI 工具**：运行 `portico agent install` 自动探测并注入极简 `SKILL.md` / MCP（平时仅 ~40 Token），免去手写配置与重复复制密钥。
- **天生契合 AI 远程算力编译 & 边缘硬件联调**：Git 脏文件增量同步、游标增量异步构建（`exec_start` / `exec_poll`）、乐观锁 `fs_patch`、多入口并发测速择优（有线 / Wi-Fi / VPN / 公网）+ `HostKeyAlias` 防 DHCP 换 IP 错认、零远端 Agent 的 CPU/内存/磁盘/GPU/Jetson/Docker 实时探针。

---

## 真实主机量化实测对比

在真实 Ubuntu + NVIDIA RTX 5090 主机上跑出的定量基准（详见 [评测与自测报告](docs/BENCHMARK_AND_QA_REPORT.md)）：

| 评测维度 | 裸 SSH / 常见无压缩 SSH MCP | **Portico 实测** | 提升 |
|---|---|---|---|
| **单机全景巡检（Token 消耗）** | ~1,101 tokens（需 5 轮命令） | **~135 tokens（1 轮 `ai inspect`）** | **节省 87.7% Token，轮次降为 1/5** |
| **Verbose 构建/单测日志压缩** | 74 行（~1,153 tokens） | **29 行（~387 tokens）** | **节省 66.4% Token**，`0 failed` 零误报 |
| **长编译 / 训练任务** | 极易超时截断或卡死 | **`exec_start` + 游标 `exec_poll`**（首包 27 ms，精准回传退出码） | 零重复 Token、永不黑盒阻塞 |
| **安全策略对抗评测（20 用例）** | 0% 拦截或高频误杀 | **10/10 高危绕过拦截（100% Recall）**，**0/10 正常研发命令误杀（0% FPR）** | 安全兜底且不打扰日常开发 |
| **常驻控制面内存（RSS）** | 300–500 MB（Electron 类） | **`porticod` 仅 14.48 MB RSS**（零 WebView/Electron） | **轻量 20×–30×** |

---

## 核心能力亮点

### 1. 主机 × 指令 × 路径三维策略阻断 & 四层渐进式自动审批
所有 AI 与自动化写入通道（`exec`、`exec_start`、`run_atomic`、`fs_patch`、`remote_sync`、SFTP 写删、`tunnel.open`）全部经过 `porticod` 确定性中间拦截：
- **5 档主机安全分级**：`DEV`（开发）· `STG`（预发）· `PROD`（生产）· `HW`（物理硬件/真机）· `RO`（只读）。
- **作用域规则与路径沙箱**：支持按 `Global / Tier / Group / Tag / Host` 配置 `Allow / CountdownAuto / Ask / HandoverOnly / Deny`，默认保护 `/etc`、`/boot`、`~/.ssh` 等敏感路径。
- **四层渐进自动审批**：
  1. 按主机分级/白名单静默放行（如 `DEV` 常规 L2）；
  2. **L2 倒计时软拦截**（右上角非激活悬浮卡片带倒计时进度条，随时 1 秒取消/接管）；
  3. **15 分钟 JIT 临时免批**（菜单栏或 CLI 一键急停全部撤销）；
  4. **写操作滑动窗口频率熔断**（防 Agent 死循环跑飞）。
- **不可逾越的安全底线**：`L3` 高危指令与 `sudo` **永不进入静默或倒计时自动放行**。macOS 端对显式开启的主机支持 **Touch ID 门控 `sudo -S`**（仅内存写入一次并立即 `zeroize` 擦除，密码绝不进入 AI 上下文、日志或命令行参数），也可一键转交本机原生终端人工接管。

### 2. 复杂网络、2FA 与堡垒机原生支持
- **一机多入口并发择优 + 指纹防错认**：同一逻辑主机挂载有线/Wi-Fi/VPN/公网多个入口，并发测速选路；`HostKeyAlias` 防止 DHCP 漂移张冠李戴。
- **完整 `keyboard-interactive` 2FA/OTP 动态问答**：认证遇到动态验证码自动推送至悬浮窗或无头 `watch` 终端输入回传。
- **隔离态堡垒机（`BastionShell`）**：支持 `expect/send` 菜单跳转（严禁在明文菜单写密码/OTP）与随机边界哨兵输出切分，无缝复用 Drain-lite 压缩与策略阻断。
- **跨机文件互传与断网自愈隧道**：12 并发流水线 SFTP、本地默认软件编辑自动冲突检测回传、服务器 A ⇄ B 跨机互传（短期直连优先 / 本机内存流式回退）、以及休眠唤醒自愈的 `-L` / `-R` / `-D` 端口转发。

---

## 安装与快速上手

### 直接下载预编译安装包
前往 [**GitHub Releases**](https://github.com/duyl328/portico-ssh/releases) 下载 macOS `.dmg`、Windows `.zip`、Linux GTK4 包或纯无头 CLI 压缩包。

### 源码构建与运行
```bash
# 1. 编译 Rust 控制面（porticod + portico + pssh）
cargo build --release --workspace

# 2. 无损导入 ~/.ssh/config 并查看全局态势
./target/release/portico host import
./target/release/portico overview

# 3. 自动探测并一键注入本机已安装的 Coding Agent
./target/release/portico agent detect
./target/release/portico agent install

# 4. 启动纯无头终端审批哨兵（或打开原生桌面端）
./target/release/portico approval watch
```

#### 构建 macOS 原生应用
```bash
./apps/macos/scripts/bundle-app.sh
open dist/Portico.app
# 或直接以纯菜单栏无头伴侣模式启动：
open dist/Portico.app --args --agent-only
```

---

## 相关文档
- [产品需求文档 PRD v3.0](docs/PRD.md)
- [系统架构与核心契约](docs/ARCHITECTURE.md)
- [AI 省 Token 协议与安全设计](docs/AI_PROTOCOL.md)
- [实机定量基准与自测报告](docs/BENCHMARK_AND_QA_REPORT.md)
- [下一阶段路线图与 TODO Backlog](docs/FUTURE_ROADMAP_AND_TODO.md)

## 开源协议
本项目采用 **MITNC-1.0**（`LicenseRef-MITNC-1.0`）协议发布，完整条款见 [LICENSE](LICENSE)。
