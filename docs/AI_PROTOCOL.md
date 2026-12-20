# Portico AI 协同与 Agent 接入协议（Phase 2）

> 目标：让本机所有主流 AI Agent（Codex、Claude Code、Antigravity、Cursor、OpenCode 等）**自动发现 Portico、极度省 Token 地感知与排查远程设备、复用用户个人习惯（设备画像 + 原子指令），并严格受三级安全闸门与人工审批保护**。

---

## 1. 通用标准接入：Skill + 一等 CLI + 标准 MCP

Portico 采用双通道同构设计，底层全部复用 `porticod` 本地守护进程：

1. **Agent Skill（`agentskills.io` 开放标准）**：
   * 平时仅在 Agent 启动上下文占用 ~40 Token（`name` + `description`），仅在用户提及远程主机、VPS、Jetson/机器人、Docker、SSH 时按需展开全文；
   * 一份标准 `SKILL.md` 通吃 Codex、Claude Code、Antigravity、Cursor、OpenCode、GitHub Copilot。
2. **一等 CLI（`portico ai ...`）**：
   * 面向具备 Shell 能力的 Coding Agent（Codex / Claude Code / Antigravity / OpenCode）的首选低耗通道，零常驻 MCP Schema 上下文税，默认输出紧凑单行 JSON。
3. **标准 MCP Server（`portico mcp`，stdio JSON-RPC 2.0）**：
   * 面向无 Shell 客户端（如 Claude Desktop）或强 MCP 工作流；
   * 严格控制在 **8 个高密度工具以内**，附带内置 `instructions` 引导 AI 遵守省 Token 铁律。

### 自动扫描与严格增量安装（`portico agent detect / install / uninstall`）
* 自动检测本机实际存在的目录（不向未安装工具乱建目录）：
  * `~/.agents/skills/portico/SKILL.md`（跨 Agent 开放标准目录）
  * `~/.codex/`（Codex Skill + `~/.codex/config.toml` 增量合并 `[mcp_servers.portico]`）
  * `~/.claude/`（Claude Code Skill + `~/.claude.json` 增量合并 `mcpServers.portico`）
  * `~/.cursor/`（Cursor Skill + `~/.cursor/mcp.json` 增量合并）
  * `~/.gemini/config/`（Antigravity Skill）
  * `~/.config/opencode/`（OpenCode Skill）
* **严格增量与可逆**：所有 TOML/JSON 修改只增删 `portico` 单一条目，不覆盖用户原有配置；支持幂等更新与一键干净卸载。

---

## 2. 能力边界：哪些命令给人类，哪些暴露给 AI

* **仅人类 CLI / 桌面端（禁止暴露给 AI）**：`daemon start/stop`、`vault init/unlock/lock/export/import`、`host remove`、`enroll-key`。
* **暴露给 AI 的高密度动词（CLI `portico ai` 与 MCP 完全同构）**：
  1. `overview`：一次拉取全部主机在线态、命中入口/延迟、核心指标与异常告警摘要（~120 Token）。
  2. `inspect <host>`：拉取单机实时快照 + 完整 **设备画像（含操作禁忌）** + 适用该主机的 **原子指令 / Playbook 列表**。
  3. `service <host> <name>`：一次聚合检查目标机器上的 Docker 容器 / systemd / launchd / brew / 进程状态及最近异常日志。
  4. `fs-list <host> [path]` / `fs-read <host> <path> [--lines A..B]`：轻量只读浏览目录与按行读配置/日志。
  5. `run-atomic <host> <cmd_name_or_id> [--param k=v]`：直接执行用户沉淀的原子指令或 Playbook 组合。
  6. `exec <host> <command> [--sample-secs N]`：受控命令执行（词法拆解 + L1/L2/L3 策略 + 输出压缩分页 + 流式超时自动收口）。
  7. `read-output <output_ref> [--start N] [--count M]`：按行号区间精准翻页查看被折叠的长输出。
  8. `open-terminal <host>`：应用户要求在桌面直接弹出免密连好的外部终端，AI 后台继续协同。

---

## 3. 五层省 Token 工程架构（Token Economics）

针对多轮对话里“输入历史平方膨胀”的本质，Portico 从常驻税、轮次数、数据密度、日志熵和纠错循环五个层面系统压缩：

1. **第 1 层 · 常驻上下文零/极低税（Discovery Budget）**：
   * Coding Agent 优先走 `agentskills.io` 开放标准唯一真源 `~/.agents/skills/portico/SKILL.md`（平时 ~40 Token，触发才展开 ~230 Token），**自动清理 `~/.codex/skills/portico` / `~/.cursor/skills/portico` 历史重复目录，杜绝双份加载**；
   * MCP 仅暴露 9 个超短 Schema 动词（单次 `tools/list` 总计 < 600 Token）。
2. **第 2 层 · 意图级单轮聚合（Turn Reduction）**：
   * `overview`、`inspect`、`service` 在 `porticod` 单次长连接内完成全部探测，1 轮替代传统裸 SSH 的 4～6 轮试探；
   * 远端命令自动注入 macOS/Homebrew/Docker/OrbStack 常见 `PATH`，消除“找不到 `docker` → AI 猜路径重试”的多余轮次。
3. **第 3 层 · 异常优先的结构化视图（Signal-First Payload）**：
   * 紧凑单行 JSON（无缩进、无 UUID、省略默认 `"imported"` 组和空字段）；
   * `inspect` 默认只完整展开**异常/退出容器**（`unhealthy_containers`），将几十个健康容器折叠为极简名称数组（`running_containers`），容器密集型主机（如 22 个容器的 Mac Mini）单次直降 ~65% Token。
4. **第 4 层 · 模板归一化日志压缩 + 硬预算闸门（Drain-lite `OutputCompactor`）**：
   * 剥离 ANSI/回车刷屏后，对每行提取模板签名（将时间戳、临时随机端口 `:45614`、耗时 `0.5ms`、纯数字、长 hex ID 归一化），不仅折叠连续重复行，还**全局归并周期心跳（如每 30 秒一次的 `/api/healthz`、`PING DATABASE`）与端口爆破扫描刷屏为单条代表行 + `(xN)`**；
   * 严格执行硬预算上限（默认 28 行 / 1,500 字节 ≈ 380 Token），原始完整清洗日志暂存 `porticod` 内存并返回 `output_ref` 供精确按行翻页。
5. **第 5 层 · 自愈型错误提示与边界保护（Zero Retry Loops）**：
   * 流式命令强制带 `sample_secs` 超时收口；所有错误附带明确 `action_hint`（如 `vault_locked` / `rejected_by_user`），消灭 AI 盲目重试烧 Token 的死循环。

---

## 4. 三级指令策略与审批协议

所有 AI 发起的远端命令先经本地 Shell 词法拆解（检查 `;`、`&&`、`||`、`|`、重定向 `>` / `>>`、命令替换 `$()` / `` `` ``），取所有子片段的**最高风险等级**：
* **L1 `read_only`**：严格只读白名单（无写重定向、无危险管道），自动静默放行；
* **L2 `controlled`**：常规变更（容器重启、配置修改、一般脚本等），挂起并生成 `ApprovalRequest` 等待人工确认（支持桌面 UI 弹窗或 `portico approval approve/reject`）；
* **L3 `high_risk`**：破坏性指令（`rm`、`dd`、`mkfs`、`reboot`、`shutdown`、`sudo`、`chmod -R`、`iptables`、`kill -9`）及用户自定义黑名单（如机器人电机/固件脚本），强制显眼强确认，标注目标设备名、设备禁忌与完整指令。
