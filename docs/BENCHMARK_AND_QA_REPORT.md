# Portico 双端全量自测与定量对比评测报告（macOS + Linux 5090）

> 评测日期：2026-12-21  
> 评测脚本：[scripts/benchmark_vs_ssh.py](../scripts/benchmark_vs_ssh.py) ｜ 真实守护进程与 MCP 自测：[apps/linux/scripts/e2e_self_test.py](../apps/linux/scripts/e2e_self_test.py)  
> 测试目标机：`5090`（Ubuntu 26.04.1 LTS · x86_64 · NVIDIA GeForce RTX 5090 · 60 GiB RAM · RTT ~24ms）

---

## 1. 定量基准评测：Portico vs 裸 SSH / 常见 SSH MCP / Electron 客户端

以下全部为本轮针对真实 5090 主机的实测数据（经 `porticod` v0.1.0 / protocol `0.2` 跑出）：

| 评测维度 | 裸 SSH / 常见无压缩 MCP | **Portico（本轮优化后实测）** | 提升 / 结论 |
|---|---|---|---|
| **单机全景巡检（Token 消耗）** | 4,360 B（~1,101 tokens，常规需 5 轮命令） | **538 B（~135 tokens，1 轮 `ai inspect`）** | **节省 87.7% Token，轮次降为 1/5** |
| **Verbose 构建/单测输出压缩** | 74 行（~1,153 tokens） | **29 行（~387 tokens）** | **节省 66.4% Token**，`0 failed` 零误报 |
| **长任务执行体验** | 裸 SSH 易截断或阻塞；旧版 60s 静默上限 | **`ai.exec_start` + 游标 `exec_poll`**（首包 27ms，增量零重复 Token，精确回传 `exit_code`） | 彻底解决长编译/训练黑盒超时问题 |
| **SFTP 2 MiB 往返吞吐（SHA-256 校验）** | 优化前单包停等 ~0.4–0.5 MB/s；≥256 KiB 曾直接断连 | **上传 1.09 MB/s / 下载 1.31 MB/s（多文件峰值 3.5 MB/s）**，12 并发流水线 + 自动保留 `+x` + `--exclude` | 吞吐提升 **2.2×–7×**，零断连 |
| **AI 安全策略对抗测试（20 用例）** | 裸 SSH 0% 拦截；简单正则高误报 | **10/10 高危绕过拦截（Recall 100%）**，**0/10 正常研发复合命令误杀（FPR 0%）** | 兼顾安全兜底与零日常打扰 |
| **MCP 规模与 Schema 上下文税** | 许多综合 MCP 动辄 40+ 工具、8k–15k tokens | **19 个高密度带注解工具 = 7,619 B（~1,905 tokens）**，引导语 141 tokens | 完整覆盖运维+远程 IDE+异步构建 |
| **常驻控制面内存占用（RSS）** | Electron 类 SSH 客户端通常 300–500 MB | **`porticod` 仅 14.48 MB RSS**（零浏览器内核） | **内存轻量 20×–30×** |

---

## 2. 本轮发现并消灭的短板与真实 Bug（逐项闭环）

通过“用 Portico 开发 Portico + 真实守护进程 E2E 自测 + 10 屏 GTK4 视觉审查”，本轮共定位并彻底修复了 **10 项关键问题**：

1. **SFTP ≥ 256 KiB 上传断连（P0）**：`CHUNK_SIZE` 从 256 KiB 降至 64 KiB 并升级为 **12 深度并发流水线**（[pipeline.rs](../crates/portico-core/src/transfer/pipeline.rs)）。
2. **目录上传丢 `+x` 权限、无 `--exclude`**：上传自动同步可执行权限位，下载恢复远端权限，新增 `portico cp --exclude` 并缓存目录创建。
3. **`portico fs rm` 与 `fs ls` CLI 不一致**：`fs rm` 现同时兼容 `5090:/path` 与旧式 `5090 /path`；`fs ls` 默认目录优先字典序排序并显式标注隐藏文件数。
4. **旧版 `porticod` 占 socket 无感知**：协议升级至 `0.2` 并暴露 `capabilities` + `binary_path`；CLI 遇 `unknown method` 直接指明旧进程 PID/路径，macOS `DaemonClient` 自动重启缺少新能力的旧守护进程。
5. **`ai.exec` 60 秒硬截断与无流式输出**：放宽同步上限至 300s，并新增 **`ai.exec_start` / `ai.exec_poll` / `ai.exec_cancel`** 异步增量流式作业（同步暴露给 CLI 与 MCP），且修复了 `ChannelMsg::Eof` 早于 `ExitStatus` 导致 `exit_code=None` 的隐蔽 Bug。
6. **`ai.policy` `pipes_to_shell` 误杀复合命令**：修复为仅检查单 `|` 管道符右侧目标，补 20 用例对抗回归锁。
7. **`OutputCompactor` 误报 `0 failed` 与源码 `timeout`**：`ai.fs_read` 退出码 0 时禁用错误抓取；错误检测器排除 `0 failed`、`... ok`、Git 模式行与单文件名。
8. **`ai.fs_patch` 污染 Git 工作树**：备份迁至远端 `~/.portico/backups/<hash>.portico.bak`，`fs_undo` 兼容旧路径回退。
9. **真实守护进程自测抓出的 2 个隐藏协议 Bug**：
   - `Endpoint.id` 缺省值导致外部/Linux 客户端 `host.add` 不传 UUID 时报错 → 已补 `#[serde(default = "Uuid::new_v4")]` 并双侧修复；
   - Linux Vault 弹窗备份导出/导入参数与 `porticod` 的 `envelope_json` + `passphrase` 契约不一致 → 已对齐并经真机 E2E 跑通。
10. **macOS 与 Linux 双端功能缺口补齐**：
    - **Linux GTK4 + Libadwaita**：补齐 Fleet 多机总览网格、智能认证与密码一键建钥弹窗、Vault 管理与跨端加密备份弹窗、容器 Inspect、SFTP 搜索/重命名/本地编辑自动回传/传输队列控制、原子指令快捷执行与 7 日遥测节省统计；顶栏改 `Adw.ViewSwitcherPolicy.NARROW` 解决 7 标签零截断。
    - **macOS SwiftUI**：补齐 `HostProfile.workspaces` 展示与一键在工作区开终端、AI 面板“原子指令”标签页（人机共享指令库一键执行）及能力级守护进程自愈重启。

---

## 3. 双端全页面与全功能自测矩阵

### 3.1 Linux 端（5090 Ubuntu 26.04 原生验证）
| 层级 | 覆盖范围 | 执行入口 | 结果 |
|---|---|---|---|
| **L1 Rust Workspace** | `protocol / core / daemon / cli / sftp-helper` 全量单元 + Mock SSH + UDS Agent + 隧道 + 异步作业 E2E | `cargo test --workspace` | **57/57 通过** |
| **L2 Linux 应用单测** | 格式化、过滤、目录排序、`0600` KeyStore、Unix Socket IPC、本地编辑自动回传 Watcher | `python3 -m unittest discover -s apps/linux/tests -v` | **7/7 通过** |
| **L3 真实 `porticod` + `portico mcp` E2E** | 协议能力握手、Host CRUD/Workspace/Lock、Vault 全生命周期 + 备份导出导入、原子指令、真实 MCP stdio 19 工具 roundtrip、`host show` 输出 | `python3 apps/linux/scripts/e2e_self_test.py` | **7/7 阶段全绿** |
| **L4 GTK4 + Libadwaita 10 屏视觉回归** | Fleet 浅/深、Host 总览、Shell、Docker、Files、Ports、AI（审批+遥测+原子指令+活动）、Vault/Auth 弹窗 | `python3 apps/linux/scripts/qa-render.py`（5090 `gtk4-broadwayd` + `Gsk.CairoRenderer`） | **10/10 渲染成功并人工逐屏审查通过** |
| **L5 桌面安装校验** | 用户态 `install.sh`（零 `sudo`）+ `desktop-file-validate` | `PORTICO_PREFIX=... ./apps/linux/install.sh` | **通过** |

### 3.2 macOS 端（Apple Silicon 本地验证）
| 层级 | 覆盖范围 | 执行入口 | 结果 |
|---|---|---|---|
| **L1 Rust Workspace** | 全量 57 项 Rust 单元与 E2E 测试 | `cargo test --workspace` | **57/57 通过** |
| **L2 真实守护进程 + MCP E2E** | 完整 `porticod` + `portico mcp` 19 工具端到端协议校验 | `python3 apps/linux/scripts/e2e_self_test.py` | **7/7 阶段全绿** |
| **L3 macOS SwiftUI 测试** | 4 级智能认证级联、RemoteFiles UI（11 项）、全页面协议与导航覆盖（DaemonStatus 能力、Workspaces、原子指令、AI 活动、Sidebar 全分区切换） | `cd apps/macos && swift test` | **20/20 通过** |

---

## 4. 后续迭代建议（剩余非阻断打磨项）
1. **Linux 原生内嵌 VTE4 终端实机验证**：在桌面机安装 `gir1.2-vte-3.91` 或提供 Flatpak（自带 GNOME Runtime + VTE4）后，即可无降级直接启用原生内嵌终端标签页。
2. **远程目录增量同步命令（`portico sync`）**：在现有 12 并发 SFTP 流水线基础上增加基于 mtime/size/hash 的增量差异比对与 `.gitignore` 感知，将代码目录同步从秒级压到毫秒级。
3. **跨机与本地端口转发规则持久化**：在 Linux `Ports` 页补齐 `-R`（远程暴露）与 `-D`（SOCKS5 动态代理）表单与规则持久化，和 macOS `PortForwardSheet` 完全一致。
