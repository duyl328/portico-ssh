# 系统架构与核心契约设计：Portico

> 文档状态：v1.0（Phase 1 Core + macOS 落地基线）
> 仓库：`portico-ssh` ｜ 产品与 Crate 前缀：`portico`

## 1. 设计目标与架构原则

1. **核心与界面彻底解耦**：所有 SSH 编排、加密托管、只读探针、文件/跨机传输、原子指令与 AI 安全策略全部收敛在单一跨平台 **Rust Core** 中；各桌面端（macOS SwiftUI / Windows WPF / Linux GTK4）仅作为极薄的原生交互壳，**严禁引入任何浏览器内核**。
2. **本地常驻控制面（Daemon）优先**：以 `porticod` 本地守护进程作为统一控制中心，同时服务原生 UI、CLI、外部终端凭证注入以及 AI（MCP），共享同一套内存加密会话与 SSH 长连接池。
3. **零明文私钥落盘**：私钥在加密 Vault 中持久化，仅在解锁后驻留于 `porticod` 内存中，通过本地 SSH Agent Socket 与 Askpass 回调注入外部终端。
4. **模块化反臃肿**：严格按领域职责拆分 Crate 与子模块，领域核心绝不反向依赖任何 OS UI 框架；单个运行时源文件保持紧凑聚焦，避免大泥球。

---

## 2. 仓库与 Workspace 布局

```text
portico-ssh/
├── docs/
│   ├── PRD.md                  # 产品需求文档
│   └── ARCHITECTURE.md         # 本文件：架构与接口契约
├── Cargo.toml                  # Rust Workspace 根配置
├── crates/
│   ├── portico-protocol/       # 纯数据模型、IPC JSON-RPC 协议、事件定义（无 IO 依赖）
│   ├── portico-core/           # 领域核心（Vault、主机/画像、多入口探测、连接池、探针、指令/策略引擎）
│   ├── portico-daemon/         # 本地守护进程 porticod（IPC Server、内置 SSH Agent、后台调度、MCP 宿主）
│   └── portico-cli/            # 轻量命令行 portico（开发调试、Askpass 助手、外部终端辅助、AI CLI 入口）
└── apps/
    ├── macos/                  # Phase 1 优先：SwiftUI 原生壳（通过 Unix Socket 连接 porticod）
    ├── windows/                # 后续：WPF 原生壳（通过 Named Pipe 连接 porticod）
    └── linux/                  # 后续：GTK4 原生壳（通过 Unix Socket 连接 porticod）
```

---

## 3. 运行时拓扑

```mermaid
flowchart LR
    subgraph Clients["薄客户端层（零核心逻辑）"]
        UI["原生桌面壳\nSwiftUI / WPF / GTK4"]
        CLI["portico CLI"]
        AI["本地 AI Agent\nClaude Code / Cursor / Codex"]
        Term["外部系统终端\nTerminal.app / Ghostty / WT"]
    end

    subgraph Daemon["porticod 本地控制面守护进程 (Rust)"]
        IPC["Local IPC Server\nUnix Socket / Named Pipe"]
        Vault["加密 Vault\nOS Keychain + 内存密钥"]
        Agent["内置 SSH Agent\n按主机隔离 Socket"]
        Pool["SSH 长连接复用池\n(russh)"]
        Probe["白名单只读探针引擎\nLinux / GPU / Jetson / Docker"]
        Gate["AI 压缩网关 & 三级安全策略\n(L1 / L2 / L3)"]
    end

    subgraph Remote["远端无头设备（零远端 Agent）"]
        VPS["多地 VPS / 内网服务器"]
        Edge["Jetson Nano / 树莓派 / 机器狗"]
    end

    UI <-->|"JSON-RPC + 事件流"| IPC
    CLI <-->|"JSON-RPC"| IPC
    AI <-->|"MCP (stdio) / CLI"| Gate
    Gate <-->|"L2/L3 弹窗审批事件"| IPC
    Term -.->|"SSH_AUTH_SOCK / ASKPASS"| Agent
    Term ==>|"系统 ssh 直连最优入口"| Remote
    Vault --> Agent
    Vault --> Pool
    Pool --> Probe
    Pool ==>|"单连接复用 exec / sftp"| VPS
    Pool ==>|"单连接复用 exec / sftp"| Edge
```

### 为什么选“本地 Daemon + Local IPC”而不是把 Rust 编译成动态库直接嵌入 UI？
* **连接与解密状态共享**：UI 窗口关掉时，`porticod` 仍可保持 Vault 解锁态、端口转发隧道与外部终端的 SSH Agent 服务不断开。
* **多客户端天然同源**：SwiftUI、WPF、GTK4、`portico` CLI、MCP Server 全部走同一套本地 JSON-RPC 协议，**零 FFI 内存安全胶水代码**，三端 UI 开发门槛骤降。
* **天然支撑 AI 桌面审批**：AI 通过 MCP 发起 L2/L3 操作时，`porticod` 挂起请求并向已连接的桌面 UI 推送 `ApprovalRequest` 事件，用户点确认后即刻继续执行。

---

## 4. 核心链路设计

### 4.1 本地加密存储与零落盘凭证注入
* **Vault 存储**：
  * 配置元信息（主机列表、分组、设备画像、原子指令、策略规则）与敏感凭证（私钥、密码）分离存储；
  * 敏感 Vault 使用标准强加密（Argon2id + XChaCha20-Poly1305），主密钥默认托管在操作系统原生凭据库（macOS Keychain / Windows DPAPI / Linux Secret Service），无凭据库环境自动降级为主密码解锁；
  * 导出包采用开放可审计格式，支持跨平台导入与手动同步，保证离线独立可恢复。
* **外部终端注入链路**：
  1. 用户双击主机 → `porticod` 确定当前最优入口 IP/端口，并为该主机暴露**仅包含目标主机单把密钥**的隔离 SSH Agent Socket（彻底避免 `Too many authentication failures`）；
  2. 唤起外部终端执行 `ssh`，通过环境变量注入 `SSH_AUTH_SOCK`（以及首次/纯密码场景下的 `SSH_ASKPASS=portico askpass` + `SSH_ASKPASS_REQUIRE=force`），同时携带 `-o HostKeyAlias=portico-<host_id>` 与 `-o IdentitiesOnly=yes`；
  3. 私钥全程不落盘，签名请求经过 `porticod` 时可准确捕获硬件密钥触摸等待状态并回显至 UI。
* **首次密码登录自动建钥闭环**：
  * 首次以密码连入新设备后，触发“一键绑定专属密钥”：本地生成 Ed25519 密钥对 → 通过已有连接按远端系统安全部署公钥 → **后台用新密钥实测免密登录成功** → 将该主机切换为密钥认证托管（验证不通过绝不修改远端密码策略）。

### 4.2 多入口自动选路与设备防错认
* 每个逻辑主机支持配置多个有序入口（如 `LAN`、`Wired`、`VPN`、`Public`），同时支持从 `~/.ssh/config` 无损导入。
* 选路策略：对候选入口并发执行短超时 TCP + SSH Banner 探活，按优先级与实测 RTT 选择最快可达入口，在界面呈现当前命中入口与延迟（如 `LAN · 2ms`），并支持手动锁定入口。
* 防错认机制：同一逻辑主机在不同网络入口间共享同一 `HostKeyAlias` 与主机公钥指纹；当某局域网 DHCP 地址发生漂移被其他机器狗/树莓派占用时，指纹校验会立即拦截并提示异常，杜绝张冠李戴。

### 4.3 白名单只读实时探针（零远端 Agent）
* **复用机制**：对处于活跃探测状态的主机，`porticod` 通过 `russh` 维持单条 SSH 长连接，按需在其上开启轻量 `exec` 通道，避免频繁 TCP/SSH 握手开销与触发远端 `fail2ban`。
* **严格白名单指令**：
  * **标准 Linux 基础指标**：读取 `/proc/stat`、`/proc/meminfo`、`/proc/uptime` 及 `df -P`，单次复合命令毫秒级返回；
  * **GPU 探测**：自动检测独立显卡（`nvidia-smi --query-gpu=...`）或嵌入式 ARM/Jetson 平台（读取 `/sys/devices/gpu.0/load` 与 `/sys/class/thermal/thermal_zone*/temp`）；
  * **Docker 容器视图**：按需执行 `docker ps` 与 `docker stats --no-stream` 获取容器状态与资源占用；
  * **系统分级**：标准 Linux 完整支持；OpenWrt / macOS / Windows 等非标远端按能力降级为低频基础探活或仅延迟检测。
* **刷新策略**：每台主机可独立配置 `FocusAuto`（窗口聚焦时按间隔刷新）/ `Manual`（仅手动）/ `Off`（关闭探测）；窗口隐藏或系统休眠时自动暂停，唤醒后自动重建失效连接。

### 4.4 原子指令、AI 省 Token 网关与安全策略（Core 预留契约，Phase 2 启用）
* **原子指令与组合编排**：`AtomicCommand` 定义命令模板、命名参数、风险等级（L1/L2/L3）与自然语言描述；`Playbook` 将多个原子指令串联为顺序步骤。人和 AI 共享同一份注册表。
* **省 Token 压缩管道（`OutputCompactor`）**：
  * 提供结构化 `HostSnapshot` 与 `FleetOverview` 供 AI 首轮速览；
  * 远端命令输出在 `porticod` 本地自动剥离 ANSI 控制码、折叠连续重复行、优先提取错误与尾部关键段；完整文本缓存于内存缓冲区并返回 `output_id`，支持 AI 按行号区间精准分页读取；
  * 对流式输出（如 `docker logs -f`）强制支持 `sample_seconds` / `max_lines` 自动收口截断。
* **三级指令策略与词法校验**：
  * 本地对命令进行基础词法/管道/重定向拆解，避免 `ls; rm -rf` 或管道执行绕过白名单；
  * `L1` 只读白名单自动放行；`L2` 受控变更推桌面轻确认（支持会话级单机信任）；`L3` 高危命令与用户自定义黑名单强制弹窗高亮显示**目标主机名 + 设备画像标签 + 完整命令**，支持一键转交外部终端人工接管。

---

## 5. 核心数据模型概要（`portico-protocol`）

```text
Host
├── id: HostId (UUID)
├── name: String                        # 展示名称（如 "Go2-03号机器狗" / "日本 VPS"）
├── group: Option<String>               # 分组（如 "实验室" / "个人 VPS"）
├── tags: Vec<String>                   # 标签（如 ["jetson-nano", "docker"]）
├── profile: HostProfile                # 设备画像（用途、硬件、关键目录、注意事项/禁忌）
├── endpoints: Vec<Endpoint>            # 多网络入口（label, host, port, priority, locked）
├── username: String
├── auth: AuthRef                       # 指向加密 Vault 中的密钥或密码条目 ID
├── fingerprint: Option<String>         # 逻辑主机强绑定公钥指纹
└── probe_policy: ProbePolicy           # FocusAuto / Manual / Off + 刷新间隔

HostSnapshot（实时内存态，Phase 1 不强制持久化历史）
├── host_id: HostId
├── reachable: bool
├── active_endpoint: Option<EndpointHit> # 命中入口标签 + RTT(ms)
├── cpu_percent: Option<f32>
├── memory: Option<UsageBytes>
├── disks: Vec<DiskUsage>
├── gpus: Vec<GpuUsage>                 # 兼容独立显卡与 Jetson 负载/温度
├── containers: Vec<ContainerSummary>   # Docker 容器名、状态、CPU/内存
└── sampled_at: Timestamp

AtomicCommand / Playbook（Phase 2 完整激活，数据结构一期预留）
├── id, name, description, risk_level (L1/L2/L3)
├── command_template, params: Vec<ParamSpec>
└── target_tags: Vec<String>            # 适用设备标签（如仅限 jetson / docker）
```

---

## 6. 执行里程碑（先 Core，后 macOS，再结合团队调研迭代）

| 里程碑 | 目标范围 | 验收方式 |
| --- | --- | --- |
| **M1：Workspace 与基础模型** | 初始化 Rust Workspace（`protocol / core / daemon / cli`）；实现主机/设备画像持久化、导入 `~/.ssh/config`、Vault 加密读写与基础 IPC 通道 | `portico host list / import / add` 跑通，Vault 加密落盘并通过单元测试 |
| **M2：连接编排闭环** | 多入口并发选路 + 指纹校验；内置隔离 SSH Agent + Askpass 助手；`portico connect <host>` 零落盘拉起 macOS 外部终端；首次密码一键建钥部署与验证 | 实测直连真实 VPS / Linux 主机，免敲密码且无明文私钥文件生成 |
| **M3：本地白名单实时探针** | `russh` 长连接复用池；Linux CPU/内存/磁盘 + GPU/Jetson + Docker 只读探针解析；`portico status` 输出结构化实时快照 | 实测并发探测多台机器，毫秒级输出清晰健康指标与容器列表 |
| **M4：macOS SwiftUI 原生壳** | 建立 `apps/macos`，通过 Unix Socket 接入 `porticod`；实现设备列表、实时状态/Docker/设备画像面板、全局快搜回车直连终端、首次建钥交互 | 你本人可在 macOS 上彻底切换日常使用，验证真实体感并结合实验室同事调研进入 Phase 2 |
