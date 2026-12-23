# Portico 终极产品定位、边界与未来演进 TODO（Backlog）

> 文档状态：v1.1（基于 2026-12 社区深度调研：GitHub / V2EX / NodeSeek / LINUX DO，对标 Netcatty、Motty、OxideTerm、OmnySSH、OneSSH、Veilway、agent-ssh-cli、classfang/ssh-mcp-server、flotilla-mcp；2026-12-23 补充 macOS PRD 完成度审计收口项与 Mac → Windows/Linux 跨端对齐清单）  
> 说明：本文件作为 Portico 仓库内的演进路线图与 TODO 真源，配合 [PRD.md](PRD.md)（v3.0）持续维护。

---

## 一、最终产品定位（North Star）

### 一句话定义
> **本地优先的 SSH 控制面与 AI 安全执行层（Local-First SSH Control Plane & Safe Execution Layer for AI Agents & Humans）**

### 对外传播一句话
> **一个 15MB 常驻你电脑上的原生 SSH 控制面：管好你的服务器、算力机与边缘硬件，同时一键无感接入 Claude Code / Codex / Cursor / Antigravity —— 省 80% Token、主机/路径/指令分级拦截、防中转站泄密、Touch ID 放行 `sudo`。**

### 最终产品形态（一体三面，共享同一个 ~15MB `porticod` 内核）
1. **纯无头内核（Headless Core）**：`porticod` + `portico` / `pssh` CLI + 一键无感注入的 `SKILL.md` / 标准 MCP + 纯终端 `portico approval watch`，无需 GUI 即可满血运行。
2. **平时 80% 时间形态（无感伴侣 · 对标 1Password / Little Snitch）**：顶部菜单栏安静常驻（不开主窗、不占 Dock），AI 触发 L2 变更时右上角滑出不抢焦点的 5 秒倒计时悬浮卡片（可 1 秒拦截或点 15m JIT），L3 高危或 `sudo` 停住等待确认 / Touch ID 放行 / 一键转交本地终端。
3. **按需形态（有头原生驾驶舱 · SwiftUI / WPF / GTK4）**：热键 0.2 秒唤出浮岛工作台，查看全机实时硬件/GPU/Jetson/Docker/服务态势、拖拽与跨机互传文件、管理端口隧道、一键拉起外部专业终端（Ghostty / iTerm2 / WT）或内嵌终端、配置主机分级与策略，用完即隐藏。

### 三大核心主打场景
1. **AI 远程算力与异构编译桥（Remote Compute & Build Bridge）**：本机轻薄本写代码 + 本地 Coding Agent 指挥远端 5090 Linux / 编译机 / Mac Studio 增量同步脏代码、跑异步编译/训练、原子改文件、映射端口预览（替代沉重的 VS Code Remote-SSH，规避海外远端机直接跑 Agent 封号/缺环境风险）。
2. **无屏物理硬件与边缘集群调试台（Robotics / Jetson / Edge Fleet）**：覆盖机器狗、机械臂、Jetson Nano/Orin、树莓派、工控机、HomeLab/OpenWrt，提供多入口并发测速择优（有线/Wi-Fi/VPN/公网）、`HostKeyAlias` 防 DHCP 漂移错认、Jetson/GPU 零 Agent 探针、设备禁忌自动注入与物理高危 L3 硬阻断。
3. **多机 / VPS 零侵入安全执行层**：不向远端植入常驻监控 Agent，人机共用同一份主机与密钥真源，凭据与真实公网 IP 不落入模型与中转站日志。

---

## 二、明确不做（Anti-Goals / 战略防线）

- [x] **不做内置 AI 聊天框 / 多模型 API 聚合**：全部推理与对话交给用户已有的最强 Coding Agent（Claude Code / Codex / Cursor / Antigravity），保持极简复杂度与零中转站绑定。
- [x] **不做异构协议扩张**：不做 MySQL/PostgreSQL/Redis 数据库客户端、不做 RDP/VNC/SPICE 远程桌面、不做串口/ADB（聚焦 SSH 作为唯一协议真源）。
- [x] **不做中心化 Docker 服务端架构 / 企业 OIDC / 官方云账号订阅**：坚持本地优先、零运维部署、零收费墙与零云锁定。
- [x] **不向远端植入常驻监控 Agent**：坚持本地按需只读白名单探针。
- [x] **短期不做移动端 App**：优先把桌面 + 无头 + AI 控制面闭环打穿。

---

## 三、下一阶段演进 TODO 清单（按优先级）

### P0 · macOS PRD 收口与体验打磨（跨端迁移前收尾）
- [ ] **开机自启 & 后台常驻可配置开关（独立保存用户偏好，不强制开启）**
  - **开机自启选项**：在 macOS `SettingsView.swift` 增加「登录时自动启动（`SMAppService` / Login Item）」持久化开关，并支持搭配下方后台常驻模式决定开机是否仅静默启动到菜单栏；CLI 层同步补齐 `portico daemon install / uninstall`（macOS `launchd` LaunchAgent / Linux `systemd --user` / Windows 计划任务）。
  - **后台常驻选项**：在 macOS `SettingsView.swift` 增加「后台常驻（纯菜单栏无头伴侣 `.accessory` / `--agent-only`）」持久化偏好开关，与现有「关闭主窗口时仅隐藏不退出（`hideWindowOnClose`）」统一收口管理，让用户可自由选择“常驻菜单栏后台守护”或“常规桌面窗口关闭即退出”。
- [ ] **`⌘K` 全局快搜 + 回车直连主机**
  - 为 `apps/macos/Sources/PorticoApp/Views/MainView.swift` 的 `⌘K` 侧栏搜索框补充 `.onSubmit` 回车直连首台命中主机（或提供独立 QuickJump 浮层，对齐 Windows 端 `QuickJumpDialog`），打通“全局热键唤出 → 模糊快搜 → 回车秒连终端”的键盘优先闭环。
- [ ] **菜单栏待处理 2FA/OTP（KBI）条目可点击重新唤起浮窗**
  - 修复 `apps/macos/Sources/PorticoApp/MenuBarAgentController.swift` 中 `pendingKbiLine` 当前 `action: nil`、`isEnabled = false` 不可点击的问题；当用户临时关闭自动弹出的 2FA 输入浮窗后，可从菜单栏一键点击重新拉起 `KbiChallengeSheet`。
- [ ] **macOS UI 补齐“本机 → 远端 `-R` 反向端口映射”新建入口**
  - 底层 `porticod` 与 `portico tunnel add --kind remote` 已支持持久 `-R` 规则且 UI 已可启停已有规则，在 `apps/macos/Sources/PorticoApp/Views/PortForwardSheet.swift` 补齐“本机端口 → 远端暴露（`-R`）”的可视化创建表单入口。
- [ ] **AI 协同页 Agent 接入（Skill / MCP）更新状态反馈明确化**
  - 优化 AI 协同页点击「更新 / 同步接入」后的状态展示：清晰区分「本次已更新（含更新项摘要）」「已是最新（无需写入）」「更新失败」，并直观展示当前各 Agent 绑定的二进制路径、Skill 版本/最后同步时间，以及是否需要重载 MCP 生效，避免用户反复点击却不确定是否成功。
- [ ] **macOS 发行兼容性与安装渠道收口**
  - 评估放宽 `apps/macos/scripts/bundle-app.sh` 中写死的 `LSMinimumSystemVersion = 26.0` 最低系统版本门槛；按需补齐 Intel（`x86_64` / Universal）构建与 Homebrew Cask / `curl | sh` 一键安装。

### P0 · AI 零泄密隐私边界与主机准入控制
- [ ] **面向 AI 隐藏真实 IP 与输出自动脱敏（Zero-Leak Redaction）**
  - 在 `OutputCompactor` 中增加可选隐私脱敏层（`Prod` 默认开启，`Dev` 可按主机配置）：
  - 自动将已登记主机的真实公网 IP / 域名替换为稳定代号占位符（如 `<IP:jp-vps>`），确保 AI 全程只见代号不见真 IP；
  - 自动剥离/脱敏命令输出中的私钥块、`Bearer` Token、`sk-*` API Key、常见连接串密码（替换为 `[REDACTED]`），防中转站日志泄密；
  - 保留 `127.0.0.1`、端口号及内网拓扑语义，不影响网络与 Nginx/端口映射排错。
- [ ] **主机三态 AI 准入开关（`ai_access`）与首次会话敲门审批**
  - 为每台主机增加 `ai_access: Hidden | Enabled | AskOnSession`：
    - `Hidden`：未授权主机在 `overview` / `inspect` 中对 AI **完全隐身**；
    - `Enabled`：日常开发机 / 5090 无感直连，不弹连接审批，仅按指令/路径规则拦写操作与高危命令；
    - `AskOnSession`：`Prod` 生产机 / `Hardware` 物理设备在 Agent 本会话**首次接入**时弹窗审批（如限时 30 分钟有效、可选「仅只读放行 / 受控放行 / 拒绝」），到期或点击菜单栏急停立刻收回接入权。

### P0 · 生态转化与公开发布门面
- [ ] **BYOS 去中心化加密同步**：复用现有 Argon2id + XChaCha20-Poly1305 Vault 加密信封，支持 WebDAV（兼容 AList/OpenList 302 与 ETag 并发锁）、S3、Git 私有仓库、GitHub Gist 自动加密同步（不设官方云账号）。
- [ ] **主流客户端一键迁移导入**：在现有 `~/.ssh/config` 基础上补齐 Termius、FinalShell、Xshell、Tabby、WindTerm 导入器（带导入前预览与冲突处理）。
- [ ] **开源发布门面与零摩擦安装**：
  - 编写根目录中英双语 `README.md`（首屏量化 Benchmark：省 87.7% 巡检 Token、14.5MB 常驻内存 + 15 秒核心交互 GIF）；
  - 提供 `AI_INSTALL.md`（一句话口令让 Claude Code / Codex 自助完成 CLI + `SKILL.md` 安装）；
  - 补齐 `brew` / `curl | sh` / `winget` 与 `portico daemon install/uninstall`（macOS `launchd` / Linux `systemd --user` / Windows 后台任务开机常驻）。

### P1 · Mac → Windows / Linux 跨端功能对齐
- [ ] **Windows（WPF）增量对齐 macOS 最新 `main` 体验**
  - 补齐最新一轮 macOS 已落地能力：AI 权限预设精简（宽松/平衡/严格/只读）、Learn-from-Popup、多 Agent 会话归因与意图说明页、内联 `sudo` 密码与 Windows Hello 受控 `sudo`、远端 `tmux` 断线自愈开关，以及**开机自启与托盘后台常驻可保存选项**。
- [ ] **Linux（GTK4）全量对齐 PRD v3.0 控制面**
  - 同步落地主机安全分级与路径边界面板、L2 倒计时 / 15m JIT 悬浮审批、2FA/OTP KBI 动态问答弹窗、`BastionShell` 堡垒机菜单编辑器、托盘无头伴侣与急停全撤、自进化命令词典、多 Agent 归因、Polkit 生物/身份确认 `sudo`，以及**开机自启与后台常驻可保存选项**。

### P1 · 多机协同与日常运维提效
- [ ] **一键借本机代理给无网远端机（`local_proxy_start`）**：复用现有 `-R` 反向隧道，将本机 `127.0.0.1` HTTP/SOCKS5 代理安全暴露到远端回环口，返回即用环境变量与清理指令（解决内网 5090 / Jetson / 机器狗拉依赖、下模型痛点）。
- [ ] **舰队级批量执行与跨机比对（`fleet exec` / `fleet diff`）**：支持 `group:` / `tag:` 目标表达式、并行/滚动执行（命中 `Prod` 默认 rolling + 失败熔断）与多机输出/文件摘要分组比对。
- [ ] **上下文逐层披露（Progressive Disclosure · 多机防上下文膨胀）**：
  - 面向「1 个 Agent × 10+ 台异构主机/多项目」场景，将工具上下文严格拆为三层按需加载（详见 [HOST_DOSSIER_AND_PROGRESSIVE_DISCLOSURE.md](HOST_DOSSIER_AND_PROGRESSIVE_DISCLOSURE.md)）：
    - **Tier 1（舰队薄索引）**：`portico_overview` 每机仅暴露在线状态、核心指标与一句话定位；
    - **Tier 2（单机活体画像）**：`portico_inspect(host)` 返回当前主机的活体档案（定位、架构链路与 Why、项目路径、硬件/操作红线）与命中当前主机的 Top-K（≤ 5 条）指令索引；
    - **Tier 3（按需深读）**：仅在具体排错或执行时按需读取输出分页（`output_ref`）、完整模板或单条指令排错注记。
- [ ] **每台主机的活体 `AGENTS.md`（AI 自主维护主机档案 / Host Memory Loop）**：
  - 将现有 `HostProfile`（`purpose` / `architecture` / `key_services` / `workspaces` / `cautions` / `notes`）演进为每台机器一份轻量的活体档案（≤ 40 行，本地持久化、可跨机当复现蓝图）；
  - 监听 8 类“信息增长瞬间”（空白机摸底、网关/反代架构变动、Docker/容器、系统服务、安装/下载工具模型、新项目发现、硬件红线、排错收尾），通过轻量 `hint` 引导 Agent 零提示词自动沉淀与更新，同时保护人工编辑字段不被覆盖。
- [ ] **大文件 `.part` 断点续传与原子 `rename`**：面向模型权重、镜像等大文件 SFTP 上传/下载提供断点续传与校验后原子落盘。
- [ ] **隐私演播模式（Streamer / Demo Mode）**：桌面端一键脱敏遮蔽界面上的公网 IP、域名与用户名，方便社区发帖截图与录屏演示。

### P2 · 中长期自然延伸（待桌面+无头闭环验证后评估）
- [ ] **本机计算节点统一纳管**：将本机 Docker 容器、OrbStack / Lima 虚拟机、Windows WSL2 抽象为统一 Target 节点，复用同一套省 Token 压缩、分级策略与审批控制面。
- [ ] **可选受控 Streamable HTTP MCP 入口**：默认关闭，仅在用户显式启用（配合 `127.0.0.1` / Tailscale + Bearer Token + 强审批策略）时供远程/手机/机器人 Agent 安全回连。
