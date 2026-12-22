---
type: blueprint
status: draft
scope: project
summary: Portico v2 有头+无头双形态控制面、主机×指令分级自动审批、2FA/堡垒机与 macOS 菜单栏伴侣实施蓝图
source: "docs/PRD.md"
updated: 2026-12-22
tags:
  - portico
  - blueprint
  - macos
  - security
  - headless
markmap:
  colorFreezeLevel: 2
  maxWidth: 360
  initialExpandLevel: 3
---

# Portico v2 · 有头+无头控制面与分级审批蓝图

## 北极星核心目标（North-Star Goals）
- 主机 × 指令 × 路径三维分级阻断落地：覆盖 `exec` / `exec_start` / `fs_patch` / `sync` / `sftp` 写删 / `tunnel` 全链路，零绕过
- 四层渐进式自动审批上线：按主机分级静默放行、L2 倒计时自动放行、15m JIT 免批与写频熔断，L3 与 `sudo` 永不自动放行
- macOS 有头 + 无头双形态打通：无主窗纯菜单栏常驻 + 右上角悬浮审批卡片（倒计时 / JIT / Touch ID `sudo`）+ 纯终端 `portico approval watch`
- 复杂连接补齐：完整 `keyboard-interactive` 2FA/OTP 动态问答 + 隔离态 `BastionShell` 堡垒机 `expect/send` 菜单登录

## 明确禁做（Anti-Goals）
- 不在本轮硬做 HTTP/SOCKS5 出站代理分流（Surge/TUN 已覆盖，避免增加冗余心智）
- 不替用户隐式代输 `sudo` 或把 `sudo` 加入自动审批/倒计时放行
- 不在堡垒机明文菜单步骤里存放密码或 OTP 验证码
- 不在本轮同步改造 Windows/Linux UI（先在 macOS 实机验证闭环）
- 不向超过 1200 行的存量门面文件直接堆塞新逻辑（先拆协作者或用扩展文件隔离）

## M1 · 分级策略引擎、自动审批与无头监听（Rust Core + Daemon + CLI）
- **T-001（Wave 0）**：协议契约（`HostTier` / `PolicyScope` / `PolicyEffect` / `PathBoundary` / `JitGrant` / `TransportMode` / `KbiChallenge`）+ `ai_dispatch.rs` 瘦身 + 只读契约测试骨架
- **T-002（Wave 1）**：`policy_matrix.rs` 四维策略评估、L2 倒计时自动放行、15m JIT 与写频熔断引擎
- **T-003（Wave 1）**：`sudo_exec.rs` 受控 `sudo -S -p <nonce>` 内存即用即擦执行器与单机显式开关
- **T-004（Wave 1）**：`portico approval watch` 纯无头终端审批台 + `host tier/paths` / `policy` / `jit` CLI
- **T-005（Wave 2）**：`policy_gate.rs` 全链路中间阻断接线（exec / async / fs_patch / sync / sftp / tunnel）+ 监听端心跳与安全降级

## M2 · 连接能力补强（2FA + 堡垒机）
- **T-006（Wave 0）**：`client.rs` 认证抽薄 + `kbi_challenge.rs` / `kbi_dispatch.rs` 完整 2FA/OTP 动态问答通道与 Mock SSH E2E
- **T-007（Wave 1）**：`bastion.rs` 隔离态 `BastionShell`（`expect/send` 菜单状态机 + 随机边界哨兵输出切分 + 复用 Drain-lite 压缩）

## M3 · macOS 菜单栏无头伴侣与审批驾驶舱（SwiftUI）
- **T-008（Wave 0）**：`MenuBarAgentController`（`.accessory` 不占 Dock 纯状态栏模式 + 急停全撤）+ `TouchIdAuthenticator` + 独立模型/Store 扩展
- **T-009（Wave 1）**：升级悬浮 `NSPanel` 审批卡片（主机等级色标 + L2 倒计时条 + 15m JIT + Touch ID `sudo`）+ 2FA 验证码输入浮窗
- **T-010（Wave 1）**：有头驾驶舱主机安全策略配置面板（等级/路径白名单/单机规则/堡垒机菜单/Touch ID `sudo` 开关）+ 同步更新 `docs/PRD.md`
