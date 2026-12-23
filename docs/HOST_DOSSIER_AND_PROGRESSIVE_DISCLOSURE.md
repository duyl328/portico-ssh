# Portico 主机活体档案（Host Dossier）与上下文逐层披露：决策备忘与实施计划

> 文档状态：v1.0（已确立新主线，取代“基于纯频次的全局命令自动沉淀”）  
> 关联路线图：[FUTURE_ROADMAP_AND_TODO.md](FUTURE_ROADMAP_AND_TODO.md) · 核心协议：[host.rs](../crates/portico-protocol/src/host.rs)

---

## 一、决策备忘（讨论了什么 · 放弃了什么 · 要做什么 · 为什么）

### 1. 我们讨论并验证了什么
- **真实多机痛点（1 个 Agent × 10+ 台异构环境）**：
  - **跨时间架构失忆与跨机复现难**：例如美国 VPS 上的 `Nginx + Caddy + 3x-ui` 代理与反代链路，配置文件只记录了“现在长什么样”，没有记录“当初为什么这么串（Why）”；过半年后链路出故障或要在第二台 VPS 复现时，人不得不重新回忆心路历程、再向新会话的 AI 从头讲一遍。
  - **异构硬件/环境红线怕漏说**：例如机器狗（Jetson Nano）算力与内存很弱，不能跑重编译或高负载探测；每次开新会话都要靠人肉复读叮嘱，漏说一句就可能踩坑。
  - **零手工维护现实**：让人每次折腾完手写运维文档必然烂尾，信息必须由 Agent 在日常干活过程中**无感沉淀与保鲜**，用户无需写一行提示词或填表。
- **行业省 Token 方案调研结论（2025–2026）**：
  - **RTK / Context Mode** 省 60%–98% Token 靠的是**终端/工具输出压缩与按需分页检索**（Portico 的 `compactor` + `output_ref` 已具备同款能力）；
  - **Claude-Mem / Agent Skills Progressive Disclosure** 省跨会话探索 Token 靠的是**分层渐进式披露**（Tier 1 极薄索引 → Tier 2 单机/单项目上下文 → Tier 3 按需深读），而非把几百条历史命令铺成扁平字典；
  - **Caveman Skill** 优化的是 Agent 对话输出废话，不属于控制面层。

### 2. 明确放弃了什么（以及为什么）
| 放弃项 | 放弃原因 |
|---|---|
| **Daemon 端“只读命令跑 2 次即静默写入 `atomic_commands`”** | 频次 ≠ 私有价值；`df -h && free -h`、`docker ps`、`systemctl status` 等通用常识大模型天生就会，且与 `portico_inspect`/`portico_service` 重叠，多主机下会迅速污染上下文。 |
| **仅靠 SSH 退出码猜“Agent 踩坑了”** | SSH 执行器看不到 Agent 思考过程与 Token 消耗，也分不清正常 TDD 红测与真实环境坑；谁最清楚哪些信息值得留，是拥有完整上下文的 **Agent 自己**。 |
| **桌面端指令页的「智能建议固化」待审核横幅 &「最近 AI 执行记录一键收藏」** | 把人变成“命令收藏审核员”违背零打扰理念；AI 流水审计应专归「AI 协同页」，指令页应回归纯净的人工快捷按钮、Playbook 与安全策略。 |
| **无作用域的全局大杂烩命令字典** | 非默认参数、私有路径、特定环境强绑定到具体 `(host, workspace)`，跨机混列反而误导 Agent。 |

### 3. 要做什么（核心目标）
以 **「每台机器的活体 `AGENTS.md`（Host Dossier / 主机档案）」** 为核心主角，配合 **「上下文逐层披露（Progressive Disclosure）」** 与 **「零提示词信息增长瞬间触发飞轮」**：
1. **每台机器一份活体档案（本地持久、跟机不丢、可跨机当复现蓝图）**：
   - 基于现有 `HostProfile`（`purpose` / `hardware` / `os_hint` / `work_dir` / `key_services` / `workspaces` / `cautions` / `notes`）增量扩展 `dossier` 元数据（`architecture` 链路与设计意图、最近更新时间、来源与人工锁定保护），单机严格控制篇幅（如 ≤ 40 行 / ~1600 字），逼迫提炼覆盖而非堆砌流水账。
2. **零用户输入飞轮（探针打底 + 高信号瞬间轻推 Agent 更新）**：
   - 探针冷启动自动填充硬件/OS/低内存边缘特征底稿；
   - MCP 提供 L1 本地元数据工具 `portico_update_host_dossier`（只写本机档案、强制脱敏、绝不覆盖人手工锁定项、零审批弹窗打扰）；
   - Daemon 在检测到 **8 类“信息增长瞬间”** 时，仅通过返回体中一句极短 `dossier_hint`（带冷却防噪）轻推 Agent 顺手更新档案。
3. **上下文逐层披露（Progressive Disclosure）**：
   - **Tier 1（`portico_overview`）**：每机 1 行极薄目录（在线状态、核心指标 + 一句话 `purpose`）；
   - **Tier 2（`portico_inspect(host)`）**：返回当前主机的完整活体档案（硬件红线 `cautions`、架构链路、项目路径 `workspaces`、核心服务）+ 仅命中当前主机的 **Top-K（≤ 5 条）** 精简指令索引；
   - **Tier 3（按需深读）**：输出分页 `portico_read_output`、单条指令模板详情与排错注记、容器全量列表按需拉取。
4. **桌面端做减法 + 聚焦展示**：
   - 指令页撤掉“待审核建议横幅”与“最近执行记录一键收藏”，恢复清爽；
   - 主机详情页清晰展示该主机的「AI 活体档案（定位 / 架构与路径 / 红线禁忌）」，人拥有最高编辑权与锁定权。

---

## 二、「信息增长瞬间（High-Signal Moments）」触发体系

Daemon 后台静默监测 AI 操作，**平时普通只读查询（`ls`、`cat`、`git status`、`ps`）完全静音**；仅当命中以下 8 类高信息增量信号（且不在同一 `(session, host)` 冷却窗口内）时，附带一句极短的 `dossier_hint` 引导 Agent 顺手沉淀：

| 编号 | 信息增长瞬间 | 判定信号示例 | 引导 Agent 记录什么 |
|---|---|---|---|
| **M1** | **空白机器冷启动摸底** | 目标主机 `purpose`/`notes`/`architecture` 均为空，且本会话已完成 ≥ 3 次探索（读/列/搜/服务/执行） | 机器定位、主要用途、发现的项目路径与基础红线 |
| **M2** | **网关 / 反代 / 网络架构变动** | 改动或执行涉及 `nginx`、`caddy`、`traefik`、`haproxy`、`3x-ui`、`xray`、`sing-box`、`wireguard`、`tailscale`、`iptables`、`nftables`、`ufw`、`firewalld`、`frp`、SSL 证书或端口转发 | 服务入口链路（谁占 443、怎么转发）、设计原因（Why）与核心配置路径 |
| **M3** | **Docker / 容器栈变更** | `docker run`、`docker build`、`docker compose up/down`、新建/修改 `docker-compose.yml` / `Dockerfile` | 新增或变更的容器栈角色、依赖顺序、端口与挂载目录 |
| **M4** | **系统服务与自启变更** | `systemctl enable/disable/daemon-reload`、增改 `/etc/systemd/system/*`、`launchd` plist、Windows Service、cron | 关键常驻服务名、启停/重载方式与依赖说明 |
| **M5** | **软件安装 / 工具链 / 模型下载** | `apt/yum/dnf/brew/winget/choco/pip/uv/conda/npm/cargo install`、`git clone`、`ollama pull`、`huggingface-cli`、`wget`/`curl -o` 下载工具或权重 | 机器上新装了什么关键工具链/模型/环境及存放路径 |
| **M6** | **新项目目录 / 仓库发现** | 首次在未登记进 `workspaces` 的目录执行 `repo_status` 或源码构建/测试 | 新项目的 `workspace` 名称、根路径、用途 |
| **M7** | **硬件 / 性能 / 环境红线信号** | 探针识别低内存边缘设备（ARM/Tegra/RAM ≤ 8GB）或执行遇到 OOM / 磁盘告警 / 壳层权限环境坑 | 写入 `cautions`（如“Jetson Nano 4G 禁机上重编译”） |
| **M8** | **重要配置修改或故障修复收尾** | 连续修改系统/项目关键配置文件，或经历失败重试后最终修通 | 根因总结、易踩坑点与避坑备忘 |

**防噪守则**：
- 每个 `(session_id, host)` 在发出一次 `dossier_hint` 后进入冷却（默认 5 分钟或 8 次调用内不再重复提示）；
- Agent 一旦调用 `portico_update_host_dossier`，立即重置该主机的待提示信号。

---

## 三、分阶段实施计划

### Phase 1 · 止血与数据模型升级（本轮立即实施）
1. **停用噪声自动入库**：关闭 `activity_hook` 中“轨道 A 跑 2 次自动写入 `atomic_commands`”与“轨道 B 自动堆建议队列”，将 `activity_hook` 升级为 **High-Signal Moment 检测器（`host_dossier.rs`）**。
2. **升级 `HostProfile` 为活体 `Host Dossier`**（向后 100% 兼容）：
   - 在 `HostProfile` 新增可选字段：`architecture: Option<String>`（链路与设计 Why）、`dossier_updated_at: Option<DateTime<Utc>>`、`dossier_updated_by: Option<String>`（`"human"` / `"agent:..."`）、`human_locked_fields: Vec<String>`（保护人工编辑字段不被 AI 覆盖）；
   - 实现 `HostStore::merge_agent_dossier`：自动脱敏校验（禁密钥/密码/PEM）、强制篇幅上限（≤ 40 行 / 1600 字符）、绝不覆盖人工锁定项。
3. **新增 RPC 与 MCP 工具**：
   - Daemon 新增 `host.dossier_update`（本地元数据更新，无需远端 SSH、零审批打扰）；
   - MCP 新增 `portico_update_host_dossier` 并在 `SKILL.md` / `MCP_INSTRUCTIONS` 写入极简引导；
   - 在 `ai.exec` / `ai.fs_patch` / `ai.fs_write` / `ai.repo_status` / `ai.inspect` 命中 M1–M8 信号时按冷却策略注入轻量 `action_hint`（`dossier_hint`）。

### Phase 2 · 上下文逐层披露（本轮立即实施）
1. **Tier 1 (`portico_overview`)**：`AiHostBrief` 新增可选极简字段 `purpose`（截断至 ~60 字），让 Agent 第一眼区分 10 台机器各自角色。
2. **Tier 2 (`portico_inspect`)**：
   - 探针冷启动若识别低内存边缘硬件（如 ARM/Tegra/RAM ≤ 8GB）且 `cautions` 为空，自动给出硬件感知提示；
   - `atomic_commands` 按当前主机/Tag/OS 过滤后硬限制 **Top 5**（人类手工优先），避免上下文膨胀；
   - 返回清晰紧凑的 `profile`（含 `architecture`、`cautions`、`key_services`、`workspaces`、`notes`）。

### Phase 3 · 桌面端 UI 减法与主机档案呈现（本轮立即实施）
1. **指令页做减法（macOS & Windows）**：
   - 移除 `CommandsView` / `AiCommandsRegistryView` 顶部的「智能建议固化」待审核横幅；
   - 移除 macOS 指令页底部「最近 AI 执行记录（一键收藏）」整块（流水统一归「AI 协同页」）。
2. **主机详情页展示活体档案（macOS & Windows）**：
   - 在主机详情页展示可读的「主机画像 / AI 档案」（定位、架构链路与 Why、关键服务、硬件/操作红线、更新时间与维护者标），支持用户随时编辑接管（人工编辑自动加锁保护）。
3. **跨设备变更自愈闭环（Drift Detection + 删减纠偏）**：
   - `portico_update_host_dossier` 支持 `remove_key_services` / `remove_cautions` 与同服务名原地替换，彻底消除“只增不减”的幽灵条目；
   - `host.inspect` 内置零额外 SSH 开销的漂移检测器（`dossier_drift.rs`），自动比对实况容器与档案（检测已停/已消失的 Docker 服务、新增未建档运行容器、或超过 30 天未刷新），并在 `SKILL.md` 中明确“档案是索引、实况是真源，冲突即纠偏并更新档案”。

### Phase 4 · 后续迭代（记入 Backlog）
- 单条正式指令附带轻量排错注记（`notes` 滚动最近 3–5 条失败/避坑反馈）；
- 隐私零泄密脱敏（隐藏真实公网 IP）与 `ai_access` 主机三态准入开关（见 `FUTURE_ROADMAP_AND_TODO.md` P0）。
