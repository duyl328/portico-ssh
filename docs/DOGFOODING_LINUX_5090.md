# Portico 实战 Dogfooding 评估报告：通过 Portico 连接 5090 开发 Linux 版

> 实测日期：2026-12-20  
> 控制端：macOS（Portico Rust Daemon + CLI）  
> 目标机：`5090`（内网 Linux 工作站，Ubuntu 26.04.1 LTS / Kernel 7.0 / x86_64 / RTX 5090 / 60 GiB RAM，RTT ~24–40ms）  
> 远端开发目录：`~/src/portico-linux`（已注册为 Portico Workspace `portico-linux`）

---

## 1. 结论：路线是否可行？

**完全可行，而且极具价值。**

全流程（环境巡检、创建目录、源码上传、解压、安装用户态 Rust、远端编译与测试、单行 Patch、GTK4 界面渲染截图、截图回传、隧道验证）**100% 通过 Portico 自身命令**（`ai inspect / exec / fs-read / fs-patch / fs-search / repo-status / read-output / tunnel-open`，`fs mkdir / ls / stat / chmod / unpack / rm`，`cp`，`host workspace-set`）完成，**全程零裸 `ssh`/`scp`，零 `sudo`**。

更关键的是，这种“用 Portico 开发 Portico Linux 版”的真实高压 Dogfooding 直接暴露了 **10 类极具价值的真实问题**——包括 1 个会直接阻断所有 ≥ 256 KiB 文件上传的 **P0 协议级 Bug**（已在实战中定位、修复并补上回归测试锁）。

---

## 2. 本次在 5090 上落地的 Linux 成果

1. **共享 Rust 控制面原生验证通过**：
   - 在 5090 上零 `sudo` 安装用户态 `rustup`（`rustc 1.100.1`），全量编译 `portico-protocol / core / daemon / cli / sftp-helper`（dev 19s、release 31s），**52/52 单元与 E2E 测试全部通过**。
   - 升级 Linux 外部终端启动器（`crates/portico-core/src/ssh/terminal.rs`），支持 `ptyxis`（Ubuntu 24.10+/26.04 默认）、`kgx`、`ghostty`、`kitty`、`wezterm`、`foot`、`gnome-terminal`、`konsole`、`xfce4-terminal`、`alacritty`、`x-terminal-emulator`、`xterm`，并尊重 `preferred` 偏好。
2. **原生 Linux 桌面壳（`apps/linux/`，GTK4 + Libadwaita，零浏览器内核）**：
   - 遵循 `docs/ARCHITECTURE.md` / `docs/PRD.md` 与 GNOME HIG，采用 **GTK4 + Libadwaita（PyGObject）** 作为极薄原生 UI 壳，经本地 Unix Domain Socket JSON-RPC 直连 Rust `porticod`：
     - `Adw.NavigationSplitView` 响应式分组主机侧边栏 + 实时在线点 / RTT 徽章 / 快速过滤 + `Ctrl+K` 键盘快搜；
     - Host 总览仪表盘（CPU / 内存 / 磁盘 / GPU 实时指标卡、存储卷、多入口列表、HostProfile、安全禁忌与 Workspace）；
     - 终端页：自动检测原生 `Vte 3.91`（VTE4）内嵌终端（通过 `host.connect_plan` 零落盘注入 `SSH_AUTH_SOCK` / `ASKPASS`），未装 VTE4 typelib 时优雅降级为一键外部终端 + Portico 快速命令面板；
     - Docker 容器控制面（搜索、启停/重启、一键终端看日志）；
     - SFTP 远程文件浏览器（目录优先排序、隐藏文件开关、新建目录、上传/下载并用 `xdg-open` 打开、删除、传输进度条）；
     - 端口发现与本地回环隧道工作台（`host.listening_ports` + `ai.tunnel_open/list/close`）；
     - AI 活动与 L2/L3 安全审批中心（待审批红点提示 + Approve/Reject + 三档策略切换 + 实时调用审计）；
     - Linux 钥匙串接入（`libsecret` / Freedesktop Secret Service，自动降级 `0600` `.device_key`）+ 用户态 `install.sh`（`.desktop` + SVG 图标）。
   - 在 5090 上通过 `gtk4-broadwayd` + `Gsk.CairoRenderer` 真实渲染了浅色/深色共 5 张 1220×780 界面截图，并通过 `portico cp` 拉回 macOS 完成逐屏视觉审查与 5 项 UI 细节打磨。

---

## 3. 实战中暴露的问题与不便清单（按优先级排序）

### P0 · 阻断级缺陷

| # | 问题现象 | 根因定位 | 状态与调整建议 |
|---|---|---|---|
| **F1** | **`portico cp` 上传 441 KB 源码压缩包在 0% 直接失败**（`SFTP channel closed unexpectedly`，远端残留 0B `.portico.part`） | `crates/portico-core/src/transfer/cross_host.rs` 中 `CHUNK_SIZE = 256 * 1024`。OpenSSH `sftp-server` 规定整包上限 `SFTP_MAX_MSG_LENGTH = 256 KiB`（含包头 + handle + offset + payload），256 KiB payload 导致帧总长超限（262,169 B > 262,144 B），服务端直接断开通道。 | **已就地修复**：将 `CHUNK_SIZE` 降为 `64 * 1024`，在 `SftpClient::write_chunk` 内强制分片 ≤ 64 KiB，并补充回归单元测试；复测 441 KB 上传与 562 KB 下载均一次成功。 |
| **F2** | **新 CLI 连上旧版 `porticod` 时静默版本漂移，报错晦涩**（`unknown method 'ai.overview'`） | 另一个工作树启动的旧 `porticod` 占用了默认 socket，但 `daemon.status` 仅返回静态 `v0.1.0 (protocol 0.1)`，无构建指纹或能力声明，CLI 无法感知服务端过旧。 | **建议调整**：在 `DaemonStatus` 增加 `build_hash` 与 `capabilities`（如 `["ai","sftp","bridge"]`），CLI 遇 `unknown method` 或版本不一致时明确提示当前占用 socket 的 PID/路径及重启指引。 |

### P1 · 严重影响远程研发效率的痛点

| # | 问题现象 | 根因定位 | 状态与调整建议 |
|---|---|---|---|
| **F3** | **`ai.exec` 的 `--sample-secs` 被静默限制在 60 秒，且长任务期间完全无流式进度** | `crates/portico-daemon/src/ai_dispatch.rs:768` 将超时硬 clamp 到 `clamp(1, 60)`；远程跑 `rustup` / `cargo build --release` 期间几十秒完全静默，超时则直接中断。 | **已局部修复**：上限已放宽至 `300s`。**长期建议**：为远程研发新增异步长任务原语（`ai.exec_start` + `ai.exec_poll` / 增量 tail），支持长时间编译、训练与日志流。 |
| **F4** | **安全策略 `pipes_to_shell` 误把普通复合命令判为 L3 高危拦截** | `crates/portico-core/src/ai/policy.rs:388` 对 `;`、`&&`、`||`、`|` 统一切片，导致 `ls \| grep Gtk; python3 -c ...` 或 `cd /app && python3 test.py` 被误报 `pipes output directly into a shell interpreter`。 | **已就地修复**：改用 `split_command_segments_with_ops` 仅对紧跟单管道符 `\|` 的命令段触发检查（并兼容前导环境变量如 `curl \| FOO=1 bash`），补全正反例回归测试。 |
| **F5** | **`portico cp` 传输吞吐偏低、不支持 `--exclude`、且不保留 `+x` 权限位** | (1) `upload_single_file` 采用单包同步停等（1 个 64 KB 包等 1 次 24ms RTT），441 KB 仅 ~0.5 MB/s；(2) 目录递归上传逐文件串行执行 `mkdir_all` + `stat` + `open` + `write` + `close` + `rename`，18 个小文件（137 KB）耗时 ~12s；(3) 未同步 `st_mode` 可执行位；(4) 无忽略规则导致 `__pycache__/*.pyc` 被一并上传。 | **建议调整**：(1) SFTP 读写引入 8–16 深度请求流水线（Pipelining）+ 目录创建缓存，吞吐预计提升 5–10×；(2) 传输完成后同步 POSIX 权限位；(3) 增加 `--exclude` 或面向研发的 `portico sync`（增量 + `.gitignore` 感知）。 |
| **F6** | **`portico fs` 子命令语法不一致且 `fs ls` 输出体验欠佳** | `ls/stat/mkdir/chmod/unpack` 均为 `<HOST>:<PATH>`，唯独 `fs rm` 要求 `<HOST> <PATHS>...`（空格分隔）；`fs ls` 未排序且标题显示 `(67 items)` 却静默隐藏点文件。 | **建议调整**：`fs rm` 兼容 `<HOST>:<PATH>` 写法；`fs ls` 默认按目录优先字典序排列，并明确标注 `(29 shown, 38 hidden)` 或提供 `-a` 选项。 |

### P2 · 中等体验摩擦与细节打磨

| # | 问题现象 | 根因定位 | 状态与调整建议 |
|---|---|---|---|
| **F7** | **`ai.fs_patch` 在 Git 仓库内原地生成 `.portico.bak` 污染工作树** | 备份文件直接写在目标文件同级目录，仓库 `.gitignore` 也未忽略 `*.portico.bak`。 | **已补 `.gitignore`**；**建议调整**：将 `.portico.bak` 统一迁移到远端 `~/.portico/backups/`（按路径哈希索引），避免污染任何用户的 Git 仓库。 |
| **F8** | **`OutputCompactor` 过度误报 `"errors"` 且 `--raw` 仍受 28 行截断约束** | (1) `ai.fs_read` 读源码时也会跑错误关键词匹配，把含 `timeout` 变量的 Rust 代码标进 `errors`；(2) `cargo test` 的 `0 failed`、`ls /usr/bin` 的 `choom`/`timeout` 均被误判为 `errors`；(3) `--raw` 只关折叠，仍截断到 28 行被迫二次调用 `read-output`。 | **建议调整**：`fs-read` 禁止走日志错误提取；错误匹配排除 `0 failed` 与纯文件名；为 `--raw` 提高默认行数或提供 `--full`。 |
| **F9** | **`host workspace-set` 回显不展示已注册的 Workspace** | `workspace-set` 复用普通主机摘要打印函数，未输出 `profile.workspaces`。 | **建议调整**：在 `host show` 和 `host workspace-set` 的人类可读输出中直接列出 `Workspaces:`。 |
| **F10** | **Linux 外部终端覆盖不全 & GTK4 技术栈打包权衡** | (1) 原 `launch_linux_terminal` 未适配 Ubuntu 24.10+/26.04 默认的 `ptyxis` 与主流现代终端（**已修复**）；(2) 标准 Ubuntu 桌面自带 `python3-gi` + `GTK4/Adw/Secret` typelib，但**无 `-dev` 头文件**且**默认无 `gir1.2-vte-3.91`**。 | **架构评估**：开发期选 **PyGObject (GTK4+Libadwaita) + Rust `porticod`** 可实现零 `sudo`、零编译开销、100% 原生控件；面向公开发行时推荐提供 **Flatpak**（自带 GNOME Runtime + VTE4，开箱即有原生内嵌终端），并视社区反馈决定是否长期维持 PyGObject 或额外评估 `gtk4-rs`。 |

---

## 4. 下一阶段优先级建议

1. **立刻收益最高（远程研发刚需）**：SFTP 流水线提速 + `cp` 保留权限位/`--exclude` + `fs rm` 语法统一 + `ai.fs_patch` 备份移出 Git 树。
2. **AI 远程开发闭环升级**：`ai.exec` 异步长任务（支持实时进度/日志流）+ `OutputCompactor` 去误报 + `porticod` 能力版本握手。
3. **Linux 桌面端打磨**：接入 `gir1.2-vte-3.91` 实测原生 VTE4 终端标签页、增加 Flatpak manifest 打包、补齐本地编辑远程文件自动回传（`LocalEditWatcher` 对应 `inotify` 实现）。
