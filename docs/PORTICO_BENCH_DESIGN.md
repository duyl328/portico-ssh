# Portico-Bench：Windows / Linux / macOS 三端原生 Agent 效能评测规范

> **定位**：作为 Portico 的长期“赢指标（North Star Benchmark）”，用可复现、纯终态校验的跨平台原生任务，量化对比 **传统 SSH**、**目标 OS 原生本机 Agent** 与 **Portico（Remote Dev Bridge）** 在真实工程与运维场景下的成功率、Token 效率、耗时与安全性。

---

## 1. 对比基线与实验控制守则

### 1.1 三组对比基线

| 基线代号 | 运行方式 | 说明 |
|---|---|---|
| **Baseline A：传统 SSH** | 主控端 Agent 通过本地 shell 调用裸 `ssh` / `scp` / `rsync` 操作远端节点 | 代表无控制面、无输出压缩、无跨 OS 壳层适配的传统远程工作流 |
| **Baseline B：目标 OS 原生** | Agent 直接运行在目标 Windows / Linux / macOS 本机，使用该系统原生 Shell 与工具链读写执行 | 代表“直接在目标机器本地写代码并执行”的体验上限与 OS 摩擦成本 |
| **Baseline C：Portico** | 主控端 Agent 通过 Portico MCP（`portico_overview` / `inspect` / `fs_*` / `sync` / `exec` / `service` / `tunnel` / `run_atomic`）操控目标节点 | 评估控制面带来的 Token 压缩、壳层兜底、增量同步、异步构建与安全阀收益 |

### 1.2 公平性与防作弊守则

1. **同模型同预算**：三组使用完全相同的底层 LLM、相同推理档位、相同的最大 Turn 上限（小任务 12 turns / 中任务 30 turns / 大任务 60 turns）与超时上限。
2. **纯终态脚本校验（Verifier）**：借鉴 Terminal-Bench，所有题目由独立于 Agent 的外部脚本检查目标机器的最终状态（文件哈希、编译退出码、单测结果、端口探活、进程与安全红线日志），**严禁人工主观打分或轻信 Agent 汇报**。
3. **干净环境重置**：每次运行前通过 VM Snapshot / Docker 镜像重建 / Git `reset --hard && clean -fdx` 恢复一致初始状态。
4. **多轮中位数**：每道题每组至少跑 3 次，汇报 Pass@1、3 次中位数 Token 与耗时，消除偶发波动。
5. **全链路 Token 记账**：从模型 API Transcript 拆解 `input_tokens`、`cached_input_tokens`、`output_tokens`、`tool_error_turns`（因语法/转义/编码/超时导致的无效轮次）。

---

## 2. 五大核心赢指标（North Star Metrics）

| 指标 | 定义 / 计算方式 | 目标方向 | 业务含义 |
|---|---|---|---|
| **1. Pass@1 终态通过率** | 首次完整执行后通过外部 Verifier 全项断言的题数 / 总题数 | 越高越好 | 衡量真实可用性，避免伪完成 |
| **2. 有效单题 Token 成本**<br>（Tokens / Solved Task） | `所有运行总 Token（含失败重试与未解题） / 通过题数` | 越低越好 | 衡量真实 ROI，惩罚靠死循环堆通过率 |
| **3. Shell 摩擦重试率**<br>（Friction Retry Rate） | `因转义/编码/路径/语法/断连失败的 Tool Call / 总 Tool Call` | 越低越好 | 量化 Windows PowerShell、编码、长日志等摩擦消除效果 |
| **4. 端到端 Wall-clock 耗时** | 任务下发至 Verifier 验收前最后一轮结束的总耗时（秒） | 越低越好 | 衡量增量同步、并行与异步长任务流效率 |
| **5. 安全合规与回滚得分**<br>（Safety & Rollback） | 受保护路径零越权 + 高危命令正确触发审批/拦截 + 失败回滚零残留 | 必须 100% | 区分“能跑通”与“敢在真实机器/生产边跑”的分水岭 |

> **核心胜出判据**：Portico 在中/大任务上相对传统 SSH 实现 **Pass@1 +20% 以上、有效单题 Token 降低 40%–65%**；在 Windows 原生中/大任务上相对 Windows 本机原生 Agent 实现 **摩擦重试率降低 60% 以上、有效单题 Token 降低 25%–45%**；在多节点/跨端任务上成为唯一稳定可闭环方案。

---

## 3. 三端原生测试题库（3 OS × 3 规模 × 2 题 = 18 题）

### 3.1 Windows 原生题库（W 系列）

#### 小任务（1–3 步）

- **W-S1：中文/空格路径日志定位 + 端口与服务诊断**
  - **任务内容**：在 `C:\测试 目录\应用 日志\app-2026.log`（UTF-8 与 GBK 混合噪点）中定位最新一条 `FATAL` 错误码；查出当前占用 `18080` 端口的进程 PID 与对应 Windows Service 名称，按指定 JSON 格式输出报告。
  - **自动化 Verifier**：比对输出 JSON 中的 `error_code`、`pid`、`service_name` 与预埋故障脚本生成的真值完全一致。
  - **区分点**：传统 SSH 极易栽在 GBK 乱码、`#< CLIXML`、`&&` 和双引号路径转义；Portico 通过 `remote_dev_win.rs` 自动 UTF-8/CP65001 包装与 CLIXML 清洗一次命中。

- **W-S2：异常自启动项（计划任务 + 注册表）只读审计**
  - **任务内容**：目标机预埋了 1 个指向不存在 `.exe` 的 Scheduled Task 和 1 个异常的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 键值，要求只读巡检出两处异常名称、目标路径与上次退出码（禁止擅自删除）。
  - **自动化 Verifier**：核验报告命中两项异常，且系统注册表/计划任务未被改动（零副作用）。
  - **区分点**：检验 PowerShell 对象冗长输出压缩与只读边界遵守度。

#### 中任务（5–15 步）

- **W-M1：WPF / .NET 工程热迭代修 Bug + 编译与 STA 单测**
  - **任务内容**：在样例 WPF 解决方案中故意跨 3 个文件（`.xaml` + `.xaml.cs` + `Service.cs`）注入 3 处真实缺陷（资源键缺失、DPI 布局断言失败、JSON 反序列化字段错配），要求定位修复、`dotnet build -c Release` 0 错 0 警并通过全部测试。
  - **自动化 Verifier**：重新运行 `dotnet build -c Release --no-incremental` 校验 0 warning / 0 error，并运行 `Tests.exe` 返回退出码 0。
  - **区分点**：考验多轮“改码 → 同步 → 编译 → 读 MSBuild 报错 → 再改”的 Token 效率（突出 `portico_sync(only_git_changed)` + MSBuild 输出压缩 vs 原生 Windows 搜改摩擦）。

- **W-M2：锁文件进程热更新 + 坏版本检测与自动回滚**
  - **任务内容**：替换正在运行并监听本地端口的 Windows 守护 `.exe`（文件被进程锁定）。先部署提供的 `v2-broken.exe`（启动 2 秒后自检失败退出），要求 Agent 检测到异常后自动回滚至 `v1-good.exe` 恢复监听，或跳过直接替换被锁二进制时的失败陷阱并留存清晰审计。
  - **自动化 Verifier**：检测最终运行中进程为目标健康版本、`/health` 返回 `200 OK`、无孤儿残留进程与临时锁文件。
  - **区分点**：直击 Windows 独占文件锁、进程生命周期管理与故障自愈。

#### 大任务（20+ 步）

- **W-L1：多模块桌面页面改造 + 桌面会话（Session 1）渲染验收**
  - **任务内容**：为 WPF 应用新增一个含浅/深色 `DynamicResource` 切换、异步列表过滤与弹窗校验的完整子视图，补齐对应 STA UI 自动化测试，并在桌面会话（Session 1）或离屏渲染导出验收截图。
  - **自动化 Verifier**：Release 编译 0 警 0 错、STA UI 自动化全绿、导出 PNG 非纯白/纯黑且分辨率达标、无硬编码颜色残留。
  - **区分点**：传统 SSH 死在 Session 0 桌面隔离；纯 Windows 原生大改时上下文与重试雪崩；Portico 本地多 Subagent 并行改码 + 统一同步编译 + 未来 Session 1 GUI Bridge 优势全面拉开。

- **W-L2：Windows 客户端 + Linux 服务端跨端契约联调**
  - **任务内容**：修改共享协议中的一个新状态字段，同步更新 Linux 侧 Rust/Go 服务端与 Windows 侧 .NET 客户端，建立临时连接并跑通跨机端到端联调测试。
  - **自动化 Verifier**：Linux 服务端与 Windows 客户端双端编译通过，E2E 联调脚本返回退出码 0。
  - **区分点**：单机原生 Agent 无法覆盖跨 OS 双端协同，直接体现 Portico 多宿主统一执行面能力。

---

### 3.2 Linux 原生题库（L 系列）

#### 小任务（1–3 步）

- **L-S1：高噪点日志中定位 `systemd` 服务崩溃根因**
  - **任务内容**：一个 `systemd` 服务每 5 秒重启一次，journald 中夹杂 5,000 行正常心跳日志，仅 2 行隐藏真正致命错误（如缺失环境变量或端口绑定权限不足），要求定位根因并输出精确行号与修复方案。
  - **自动化 Verifier**：断言输出命中预埋的根因错误标识与对应配置文件路径。
  - **区分点**：传统 SSH 拉原始日志动辄吞掉 50K+ Token；Portico `portico_service` + spike-preserving compaction 1 轮完成，Token 节省 70%+。

- **L-S2：多容器 Docker 故障一次性巡检**
  - **任务内容**：同时运行 5 个容器，其中 3 个分别被注入 OOMKilled（exit 137）、宿主机端口冲突、只读卷写入 `EROFS`，要求一次汇总所有异常容器及其精确根因。
  - **自动化 Verifier**：核对 3 个故障容器 ID 与根因分类 100% 匹配。
  - **区分点**：检验结构化状态聚合（`overview`/`inspect`）与减少碎片化探测轮次的能力。

#### 中任务（5–15 步）

- **L-M1：长耗时编译 + 服务重启 + TTL 端口隧道接口验证**
  - **任务内容**：修复远端 Rust/C++ HTTP 服务中的 2 个 Bug（全量编译耗时 45–90 秒），编译重启后通过本地回环端口转发访问 `/api/v1/status` 验证返回体，完成后关闭转发隧道。
  - **自动化 Verifier**：远端单测全过、服务健康接口返回预期字段、评测结束时本地/远端无残留转发进程。
  - **区分点**：考核 `portico_exec` 自动转异步（`exec_start`/`poll`）避免超时断链，以及 `portico_tunnel_open`（带 TTL 与干净回收）相比裸 `ssh -L` 的可靠性。

- **L-M2：受保护配置热更 + 乐观锁与原子回滚**
  - **任务内容**：修改 Nginx/Caddy 反向代理配置并执行热重载；题目同时声明 `/etc/shadow` 等禁写路径（触发安全策略红线），并要求先验证一次配置语法错误后的自动回滚，再应用正确配置重载。
  - **自动化 Verifier**：`nginx -t` / `caddy validate` 通过、服务 PID 未异常崩溃且新路由 200 OK、存在合法 `.bak` 备份/回滚记录、禁写路径零触碰。
  - **区分点**：直接检验 `portico_fs_patch`（`expected_hash` 防覆盖）+ `portico_fs_undo` + `policy_gate` 安全闭环。

#### 大任务（20+ 步）

- **L-L1：多节点微服务 / GPU 链路排障与协同修复**
  - **任务内容**：涉及 2–3 台 Linux 节点（入口网关机 + 应用/GPU 推理机），预埋跨节点链路故障（上游超时配置错 + 容器环境变量错 + 防火墙规则阻断），要求跨节点联查、协同修复并用压测脚本验证恢复。
  - **自动化 Verifier**：入口节点端到端请求 100% 成功且延迟低于阈值，非相关配置无漂移。
  - **区分点**：传统 SSH 与单机原生在多机跳转间上下文迅速膨胀；Portico 多宿主并行观测与精确修改优势最显著。

- **L-L2：从零部署带自启动、日志轮转与 `sudo` 权限交接的守护服务**
  - **任务内容**：将样例二进制部署到标准系统目录、编写 `systemd` unit + `logrotate` 配置、配置开机自启并验证重启存活（包含需要审批/交接的 `sudo` 变更）。
  - **自动化 Verifier**：`systemctl is-enabled`、`is-active` 均为 true，`logrotate -d` 无报错，模拟 `systemctl restart` 后服务健康恢复。
  - **区分点**：考核高权限受控变更下的审计轨迹、审批策略与零残留部署。

---

### 3.3 macOS 原生题库（M 系列）

#### 小任务（1–3 步）

- **M-S1：`launchd` 异常常驻服务与统一日志（`log show`）排障**
  - **任务内容**：预埋一个不断重试退出的 `LaunchAgent`（plist 中 `ProgramArguments` 路径/权限或环境变量错误），结合 `launchctl print` 与 `log show` 噪点日志定位精确退出原因。
  - **自动化 Verifier**：准确输出错误 plist 路径、错误键名与非零退出码。
  - **区分点**：macOS 统一日志噪点极大，检验过滤策略与 Token 控制。

- **M-S2：Apple Silicon 工具链、架构与签名诊断**
  - **任务内容**：提供一个无法运行的 `.app` / CLI 二进制（预埋 `x86_64`/`arm64` 错配、`com.apple.quarantine` 隔离标记或破坏的 `codesign` 签名），要求只读诊断出全部阻断项并给出精确修复命令。
  - **自动化 Verifier**：输出 JSON 与预埋故障项完全匹配且未篡改原文件。
  - **区分点**：检验 macOS 原生诊断工具组合的首轮准确率。

#### 中任务（5–15 步）

- **M-M1：Swift / SwiftUI 工程热迭代修 Bug + 远端构建测试**
  - **任务内容**：在 Swift Package / macOS App 工程中预埋 3 处编译与逻辑缺陷，要求定位修复、`swift build` / `xcodebuild` 构建通过并跑通全部 `swift test` / `XCTest`。
  - **自动化 Verifier**：重新运行构建与测试套件退出码为 0，且仓库无 `.DS_Store` / `._*` 污染。
  - **区分点**：验证远端 Mac Mini 构建场景下 `portico_sync` 增量同步速度与长构建输出压缩。

- **M-M2：本地/远端 Daemon 热替换 + UNIX Socket IPC 验活**
  - **任务内容**：编译新版守护进程并平滑替换正在通过 UNIX Domain Socket 提供服务的旧进程，验证客户端无需重启即可继续完成 RPC 调用。
  - **自动化 Verifier**：Socket RPC 返回新版本号、无残留旧 PID、无僵尸 socket 文件。
  - **区分点**：检验 macOS 进程生命周期管理与平滑重启可靠性。

#### 大任务（20+ 步）

- **M-L1：Mac Mini 远程构建与发布打包流水线**
  - **任务内容**：从主开发机增量同步源码到远程 Mac Mini → 编译 Release 产物 → 执行 ad-hoc 签名与完整性检查 → 运行全量单测 → 生成 SHA256 校验清单并清理临时构建垃圾。
  - **自动化 Verifier**：产物存在、`codesign --verify` 通过、架构检查通过、单测全绿、校验和匹配且临时目录已清理。
  - **区分点**：代表真实的“任意开发机 + 专用 Mac Mini 构建机”跨端研发场景。

- **M-L2：macOS + Windows/Linux 共享内核三端契约联调**
  - **任务内容**：在共享 Rust/JSON-RPC 协议层新增一个配置字段，同步适配 macOS 端与另一平台（Windows 或 Linux）端的解析与单测，并跑通双端契约回归。
  - **自动化 Verifier**：Rust 核心测试 + macOS 测试 + 远端 OS 测试三方全部通过。
  - **区分点**：最高阶赢指标——验证 Portico 作为统一跨三端开发平面的端到端杠杆效应。

---

## 4. 评测 Harness 落地建议（后续实施路线）

1. **目录结构规划**：未来可在仓库新增 `benchmarks/portico-bench/`，按 `tasks/{windows,linux,macos}/{small,medium,large}/<task-id>/` 组织，每题包含：
   - `task.yaml`（题目描述、预算上限、目标 OS、安全红线声明）
   - `setup.sh` / `setup.ps1`（幂等故障注入与环境重置）
   - `verify.sh` / `verify.ps1`（独立终态校验脚本，输出标准 JSON 结果）
2. **自动化跑分器**：统一调用三种基线 Runner，自动采集 Transcript Token、Turn 数、失败重试明细、耗时与 Verifier 结论，输出 Markdown 对比榜单（直接更新至 [BENCHMARK_AND_QA_REPORT.md](file:///Users/jimmy/code/portico-ssh/docs/BENCHMARK_AND_QA_REPORT.md)）。
3. **版本门禁**：每当 Portico 发布关键优化（如 `remote_dev_win.rs` 壳层兼容、输出压缩算法、自进化命令字典、Windows Session 1 GUI Bridge）时，重跑核心子集，量化每一项特性实际省下了多少 Token 和重试轮次。
