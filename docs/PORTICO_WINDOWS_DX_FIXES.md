# Portico 远端 Windows 实战暴露问题与专项优化记录 (`fix/portico-dx`)

> 记录日期：2026-12-21  
> 来源：旁路全量监控 Windows 原生版开发主会话（45 分钟、55 次 Portico CLI 调用）+ 本机 `porticod-2026-12-21.jsonl` 实时遥测日志核验  
> 分支：`fix/portico-dx`（基于 `main @ cd5170e`）

---

## 1. 背景与内网实测澄清

核对 `porticod-2026-12-21.jsonl` 真实 RPC 耗时确认：**内网 `主 windows`（RTT ~4ms）本身连接非常稳定快速**（轻量 `ai.exec` 实测 `301–614ms`，`ai.exec_poll` `0ms`，SFTP 目录拉取 `4.8–5.9 MB/s`，整个开发窗口零 SSH 断连）。

实战过程中出现的重试与绕路均源于 **Portico 工具链自身的 8 项协议、CLI 与桌面端缺陷**，现已逐项定位源码根因并完成修复与回归测试锁。

---

## 2. 已修复的 8 项 Portico 专项问题

| 优先级 | 问题 | 根因定位 | 修复落位 | 回归保护 |
|---|---|---|---|---|
| **P0** | **1. `PorticoApp` 启动无条件强杀运行中 `porticod`，冲掉在途 `ai.exec_start` 异步作业** | `DaemonClient.swift` 按 `mtime` 判定旧进程后直接 `SIGTERM`，未检查是否有活跃异步任务或传输；`async_exec.rs` 报错仅提示 `not found` | `DaemonStatus` 新增 `active_async_jobs` / `active_transfers`（`portico-protocol/src/ipc.rs`、`portico-daemon/src/state.rs`、`async_exec.rs`、`transfer/manager.rs`）；`DaemonClient.swift` 在 `hasActiveBackgroundWork` 时跳过非兼容性重启；`async_exec.rs` `not_found` 提示补充重启原因 | `cargo test --workspace` + `swift test` |
| **P1** | **2. Windows `ai.exec` 包装层缺 `-OutputFormat Text` 且强塞 `SilentlyContinue`，导致静默失败 + CLIXML 污染** | `remote_dev_win.rs` 统一使用带 `$ErrorActionPreference='SilentlyContinue'` 的 `encode_powershell`，且漏传 `-OutputFormat Text`；`ai.inspect` 未告知远端默认壳类型 | 内部 helper 与 probe 脚本补充 `-OutputFormat Text`；新增 `encode_powershell_user_command`（不吞错）用于 `ai.exec`；新增 `strip_powershell_clixml` 清洗任何残留 CLIXML；`AiHostInspect` 新增 `remote_shell` 字段提示 | `remote_dev_win::tests::{encodes_powershell_commands_as_pure_ascii_base64, user_command_wrapper_does_not_suppress_errors, strips_powershell_clixml_to_plain_text}` |
| **P1** | **3. `ai.exec` 超时清空全部中间输出，且误报 `"Host unreachable"` + 缓存会话超时后静默重跑风险** | `ssh/client.rs` 在 `tokio::time::timeout` 内局部持有 `stdout`/`stderr` 超时即丢弃，且 `exec_on_host` 对超时错误也触发重连重试；`ai_dispatch.rs::build_error_hint` 将 `timed out` 与 `unreachable` 混判 | `ssh/client.rs` 新增 `run_exec_on_handle_partial` / `exec_on_host_partial_timeout` 保留超时前已采集的全部 stdout/stderr，并禁止对已超时命令静默重跑；`ai_dispatch.rs` 超时时返回局部输出与 `output_ref`，并拆分 `command timed out` 与 `host unreachable` 提示 | `ai_dispatch::error_hint_tests::*` |
| **P1** | **4. `portico cp` 单文件上传无条件把远端目标当目录创建嵌套文件夹** | `cp.rs` 上传固定传 `remote_dir`，`transfer/manager.rs` 无条件 `join_remote_path(remote_dir, name)` | `cp.rs` 对单文件且目标不以 `/` 或 `\` 结尾时传 `scp_semantics: true`；`transfer/manager.rs` 通过 `sftp.stat` 判断目标是否为已有目录，非目录则直接按目标文件路径写入（完全对齐 `scp` 语义） | `transfer::manager::tests::scp_upload_target_avoids_nested_dir_for_single_file` |
| **P1** | **5. `ai read-output` 分页参数名黑盒（与 `ai exec-poll` 不统一）且 `action_hint` 无用法示例** | `ReadOutput` 参数名为 `--count`，`ExecPoll` 为 `--max-lines`；`action_hint` 未包含具体命令模板 | 双向互加 `aliases`（`--count` / `--max-lines` / `--limit` / `--lines` 全部兼容）；`ai_dispatch.rs` 截断提示改为直接可复制的 `portico ai read-output <ref> --start 1 --count 80` | `commands::ai::tests::read_output_accepts_count_max_lines_limit_and_lines_aliases` |
| **P2** | **6. `OutputCompactor` 滤空行导致 5 行短输出误标 `truncated: true` + `--raw` 截断 JSON** | `compactor.rs` 滤空行后用 `candidate_lines.len() < total_lines` 判 `folded_was_reduced`；`--raw` 上限偏小（120 行 / `limit * 140` 字节） | 改为与 `non_empty_total` 比较避免空行触发误截断；`--raw` 上限放宽至 400 行（默认 240 行）、字节预算 `limit * 240` | `ai::compactor::tests::{short_output_with_blank_lines_is_not_marked_truncated, raw_mode_preserves_structured_json_up_to_400_lines}` |
| **P2** | **7. `ai exec` 远端失败时本地 CLI 退出 `0` 穿透 `&&` 链** | JSON 协议模式下 RPC 成功即退出 `0`，脚本链式调用不便 | 新增 `portico ai exec --propagate-exit-code` 与 `CliError::SilentExit(i32)`，打印 JSON 后透传远端非 0 退出码 | `commands::ai::tests::exec_parses_propagate_exit_code_flag` |
| **P2** | **8. macOS Desktop 启动盲目预加载离线主机 `sftp.list` + 高频轮询 `approval.list`** | `RemoteFilesCoordinator.preloadHosts` 在快照为空时默认返回 `true`（致当日 50/112 次 `sftp.list` 报错）；`AppStore+Approvals` 固定 1.2s 轮询（占当日 RPC 83% / 6,049 次） | 预加载严格限定仅对已确认 `reachable && error == nil` 的主机触发；审批轮询改为自适应（有待审批或活跃 AI 会话保持 `1.2s`，空闲自动退避至 `5.0s`） | `swift test` |
