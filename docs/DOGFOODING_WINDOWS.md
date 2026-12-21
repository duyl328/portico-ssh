# Portico 实战 Dogfooding 评估报告：通过 Portico 连接 Windows 11 开发 Windows 原生版

> 实测日期：2026-12-21  
> 控制端：macOS（Portico Rust Daemon + CLI）  
> 目标机：`主 windows`（内网 Windows 11 专业版 / AMD64 / 32 GiB RAM / RTX 5060 Laptop GPU / 2560×1600@180Hz + 2560×1440@144Hz / RTT ~4ms）  
> 远端开发目录：`C:\Users\<user>\src\portico-windows`（已注册为 Portico Workspace `portico-windows`）  
> 工作树分支：`feat/windows`

---

## 1. 结论：路线是否可行？

**完全可行，零管理员权限（零 UAC）、零浏览器内核、纯原生体验。**

全流程（环境巡检、创建并注册远端 Workspace、源码打包上传、解压、原生 Windows MSVC `cargo test` & `cargo build --release`、`.NET 10` WPF Release 编译与单测、真实 `porticod.exe` + Named Pipe + `portico.exe` + MCP stdio E2E、无头离屏浅/深色 PNG 视觉回归截图生成与回传、以及交互式桌面 `Session 1` 实机部署与验证）**100% 通过 Portico 自身命令完成，全程零裸 `ssh`/`scp`**。

更关键的是，本次在真实中文 Windows 11（GBK 代码页 936 + 双高分高刷 HiDPI 屏 + Session 0 SSH）上的实战开发不仅就地修复了 **Windows 跨平台阻断/核心缺陷（W1–W4、W9–W11）**，也通过旁路诊断推动落地了 `fix/portico-dx` 分支上的 **8 项 Portico 远端 Windows 专项体验修复（覆盖原 W5–W8 及 macOS 桌面轮询/重启保护）**，详见 [PORTICO_WINDOWS_DX_FIXES.md](PORTICO_WINDOWS_DX_FIXES.md)。

---

## 2. 本次落地的 Windows 原生版成果

### 2.1 共享 Rust 控制面 Windows 一等公民化（`crates/`）

1. **零 NASM / 零 CMake / 零代码页冲突编译**：将 workspace `russh` 默认加密后端从 `aws-lc-rs` 切换为 `ring`（保留全部算法特性），彻底解决中文 Windows（代码页 936）下 `aws-lc-sys` 编译因缺失 NASM 与 `warning C4819` 失败的阻断问题。
2. **跨语言确定性 Named Pipe 寻址**：`crates/portico-core/src/paths.rs` 将 `stable_path_hash` 从 Rust 内部 `DefaultHasher` 升级为确定性 **FNV-1a 64-bit**，确保 Rust (`porticod.exe`/`portico.exe`) 与 C# WPF 客户端独立推导出完全一致的 `\\.\pipe\portico-daemon-<16hex>` 管道名（双端单元测试锁定相同测试向量 `0xb4cb36e7764c8cd0`）。
3. **Windows 隔离单密钥 Named Pipe SSH Agent**：`crates/portico-core/src/ssh/agent.rs` 补齐 `#[cfg(windows)]` 实现，基于 `tokio::net::windows::named_pipe` + `russh::keys::agent::server::serve` 暴露 `\\.\pipe\portico-ag-<pid>-<slot>`，加载单把私钥后立即封存写入，实现与 macOS/Linux 一致的**零明文私钥落盘**外部终端认证（原生 Windows 单元测试已实测通过）。
4. **Windows Terminal / 外部终端零落盘注入**：`crates/portico-core/src/ssh/terminal.rs` 升级 `launch_windows_terminal`，生成自清理 `.cmd` 启动脚本注入 `SSH_AUTH_SOCK` / `PORTICO_ASKPASS_TOKEN` / `SSH_ASKPASS` / `SSH_ASKPASS_REQUIRE=force`，确保即使复用到已运行的 `wt.exe` 窗口新标签页也能完整传递环境变量；支持 `wt.exe`（自动探测 `%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe`）、`wezterm`、`alacritty`、`cmd.exe` 优雅降级。
5. **Windows 生态细节补全**：
   - `crates/portico-cli/src/client.rs`：Named Pipe 客户端加入 `ERROR_PIPE_BUSY (231)` 退避重试。
   - `crates/portico-core/src/paths.rs`：`atomic_write_file` 增加 Windows 杀软/索引临时占用的 `PermissionDenied` 短重试。
   - `crates/portico-core/src/ai/native_prompt.rs`：新增 Windows 原生三键审批弹窗（`Yes`=批准 / `No`=终端接管 / `Cancel`=拒绝），无桌面会话自动降级 TTY。
   - `crates/portico-core/src/telemetry/mod.rs`：新增 Windows `current_process_rss_mb()`（`CREATE_NO_WINDOW` 无闪窗）。
   - `crates/portico-sftp-helper/src/main.rs`：去除无条件 `std::os::unix` 依赖，使全 Workspace 在 Windows 下 0 警告编译通过。
   - `crates/portico-core/src/ssh_config.rs`：修复 Windows verbatim 路径（`\\?\C:\...`）下 `Include config.d/*` 与 `~\` 展开失败。
   - `crates/portico-daemon/src/transport.rs`：新增 `#[cfg(all(test, windows))]` 真实 Named Pipe IPC E2E 测试。

### 2.2 原生 Windows 11 WPF 桌面壳（`apps/windows/`，`.NET 10` WPF + `WPF-UI 4.3.0`）

- **Norn Windows 架构 + macOS Portico 视觉语言融合**：
  - **Norn 38px 通栏标题栏与自定义纯矢量窗口控制按钮**：左侧汉堡菜单（新增主机、导入 SSH Config、刷新、明暗主题、Vault、设置、窗口操作）+ 侧边栏折叠（`Ctrl+Alt+S`）+ Portico 品牌徽章；居中快捷搜索胶囊（`Ctrl+K`）；右侧快捷操作 + 自绘 `46×38px` 最小化 / 最大化还原 / `#C42B1C` 红底悬停关闭按钮，彻底解决深色标题栏对比度与按钮拥挤问题。
  - **Norn “New IDEA” 不透明双卡片浮动框架**：`WindowBackdropType="None"` 安静中性灰底框（浅色 `#EDEEF2` / 深色 `#111317`）承载左右两张 `10px` 圆角不透明细边框卡片（SidebarCard + WorkspaceCard，中间 `7px` 可拖拽分栏缝隙），规避 Windows 半透明合成导致的文字模糊。
- **HiDPI 锐利渲染与 180Hz 丝滑滚动**：
  - `app.manifest` 声明 `PerMonitorV2` 感知；全局启用 DirectWrite `TextFormattingMode="Ideal"` + `TextRenderingMode="Grayscale"` + `Segoe UI, Microsoft YaHei UI`，消除 2.5K/4K 屏上的 GDI 锯齿与彩边；
  - 全面以纯 DirectX 矢量 `Path`（`CrispIcon`、`FileIconFactory`、`OsBadgeFactory`、冻结缓存的 `MetricRingControl`）替代位图/字体图标；
  - 内置 `SmoothScrollBehavior`（`CompositionTarget.Rendering` 阻尼惯性滚动）适配 144Hz/180Hz 高刷屏。
- **功能全量对标 macOS / Linux**：
  - **状态总览（FleetView）**：4 项 KPI + 卡片/列表双视图切换 + 一键 Probe All / Terminal；
  - **主机详情（HostDetailView）**：CPU / 内存 / 磁盘 / GPU 实时指标环与多存储卷进度条、多入口 Lock/Probe、HostProfile、安全禁忌与 Workspace；
  - **内嵌 ConPTY 终端（TerminalView）**：多标签真实 ConPTY 终端 + 多套终端配色方案 + 一键外置 Windows Terminal；
  - **macOS Finder 级远程文件管理器（FilesView）**：单行 Finder 工具栏（后退/最近路径下拉、可点击/可编辑面包屑路径栏、列表/网格切换、行内筛选 + 递归远端搜索、新建、上传、隐藏文件开关、`Ctrl+I` 右侧 Quick Inspector）、5 列可排序视图 + IDEA 语义文件图标、双击下载并用系统默认软件打开（`LocalEditWatcher` 保存自动回传）、底部可展开断点续传队列条与跨主机传输弹窗；
  - **容器 / 端口与隧道 / 快捷命令 / Vault / AI 审批中心 / 设置中心**：完整支持 Docker 容器操控、`127.0.0.1` 隧道与 SOCKS5、命令与 Playbook 模板、DPAPI 托管 Vault（`crypt32.dll` `CurrentUser` 自动解锁 + 跨端加密备份导入导出）、L2/L3 审批弹窗与实时审计、浅/深色主题与本地 AI Skill/MCP 一键安装及诊断包导出。
- **零 UAC 用户态安装脚本与无头视觉 QA**：
  - `apps/windows/scripts/install.ps1` 自动停止旧进程并分目录部署（`$AppDir` 仅放 WPF GUI `Portico.exe`，`$BinDir` 专放 Rust `portico.exe` + `porticod.exe`），配置 User `PATH` 与开始菜单快捷方式；
  - 内置 `Portico.exe --qa-render <dir>`（强制 `RenderMode.SoftwareOnly` 兼容 OpenSSH Session 0）输出浅/深色全页面回归截图。

---

## 3. 实测验证结果（最终版）

| 验证项 | 运行环境 | 结果 |
|---|---|---|
| `cargo test --workspace` | Windows 11 MSVC (`rustc 1.96.1`) | **60/60 通过**（含 Named Pipe IPC E2E 与 Windows 隔离 SSH Agent 测试），0 警告 |
| `cargo build --release -p portico-daemon -p portico-cli` | Windows 11 MSVC | 通过（`porticod.exe` ~12.7 MB / `portico.exe` ~16.4 MB） |
| `dotnet build apps\windows\Portico.Windows.sln -c Release` | Windows 11 `.NET 10.0.301` (`WPF-UI 4.3.0`) | 通过，**0 警告 0 错误** |
| `Portico.Windows.Tests` | Windows 11 `.NET 10` | **6/6 通过**（Rust FNV-1a 哈希一致、Formatter、DPAPI 加解密、真实 Named Pipe JSON-RPC、UI 偏好与辅助断言） |
| `apps/windows/scripts/e2e_self_test.ps1` | Windows 11 真实 `porticod.exe` + `portico.exe` | **6/6 通过**（Named Pipe `daemon.status` / `host.add` / `vault.init` / `ai.overview` / MCP stdio / `daemon.stop`） |
| `Portico.exe --qa-render` 视觉回归（v10 Norn 最终版） | Windows 11 离屏 STA 渲染 -> macOS 目检 | 退出码 `0`；浅/深色总览页、Finder 文件管理页、38px Norn 标题栏与自定义纯矢量窗口按钮全部验收通过 |
| 实机交互式桌面运行（`Session 1`） | Windows 11 双 2.5K 高刷屏 | `Portico.exe` + `porticod.exe` 启动正常、响应流畅、字体/矢量图标清晰无毛刺 |

---

## 4. 实战暴露的问题与闭环清单

### 已在 `feat/windows` 就地修复的 Windows 端问题

| # | 问题现象 | 根因 | 修复 |
|---|---|---|---|
| **W1** | 中文 Windows（代码页 936）下 `cargo build` 失败于 `aws-lc-sys`（缺 NASM + `C4819`） | `russh` 默认启用依赖 C/NASM 构建的 `aws-lc-rs` | 改用 `russh` 的 `ring` 后端，全平台零 NASM/CMake 即可编译 |
| **W2** | `portico-sftp-helper` 在 Windows 上编译报错 | 无条件 `use std::os::unix::fs::{MetadataExt, PermissionsExt, symlink}` | 抽离 `#[cfg(unix)]`/`#[cfg(not(unix))]` 跨平台元数据与权限适配 |
| **W3** | `ssh_config::tests::parses_include_directory` 在 Windows 上失败 | `canonicalize()` 返回 `\\?\` verbatim 路径与 `Include config.d/*` 正斜杠拼接不兼容 | Windows 下统一规范分隔符并同时兼容 `/*` 与 `\*` 及 `~\` |
| **W4** | C# WPF 无法稳定推导 Rust `DefaultHasher` 生成的 Named Pipe 名 | `DefaultHasher` 为 Rust 私有 SipHash 实现且不承诺跨版本稳定 | 替换为跨语言确定性 FNV-1a 64-bit 并加双端一致测试 |
| **W9** | 首次通过 `install.ps1` 安装并实机拉起 `Portico.exe` 时立刻退出（exit code 2） | Windows NTFS 大小写不敏感，`install.ps1` 将 Rust CLI `portico.exe` 复制到 `$AppDir` 覆盖了 WPF GUI `Portico.exe` | 彻底分离目录：`$AppDir` 仅放 WPF GUI `Portico.exe`，`$BinDir` 专放 `portico.exe` + `porticod.exe`，并在 `ResolvePorticoCliPath()` 排除自身进程路径；升级前自动停止旧进程防文件锁 |
| **W10** | 2560×1600@180Hz HiDPI 下文字/图标边缘发虚有毛刺、滚轮卡顿 | `TextFormattingMode="Display"` + `ClearType` 在高分屏叠加 `SymbolIcon` 字体渲染产生 GDI 锯齿与彩边；半透明窗口合成加剧模糊；WPF 默认离散滚轮未适配高刷 | `app.manifest` 声明 `PerMonitorV2`，切换 DirectWrite `Ideal` + `Grayscale` + `Segoe UI, Microsoft YaHei UI`，全面改为纯矢量 `CrispIcon` 与 Norn 不透明双卡片框架，新增 `SmoothScrollBehavior` 惯性滚动 |
| **W11** | `MetricRingControl` 离屏/实机初始化抛 `InvalidOperationException` | `using var dc = group.Open()` 作用域未提前结束就调用 `group.Freeze()` | 显式块作用域关闭 `DrawingContext` 后再冻结，并强制每次 UI 改动后执行 `--qa-render` 退出码校验 |

### 已在 `fix/portico-dx` 闭环的 Portico 远端 Windows 体验项（原 W5–W8）

| # | 观察到的摩擦点 | 闭环状态（`fix/portico-dx`） |
|---|---|---|
| **W5** | `portico cp` 单文件上传将远端文件路径误当目录创建嵌套文件夹 | **已修复**：新增 `scp_semantics` 探测，非已有目录直接按目标文件路径写入 |
| **W6** | `ai.exec` 超时清空中间输出且误报 `"Host unreachable"` | **已修复**：新增局部输出采集与 `output_ref` 返回，区分超时与不可达并禁止超时重跑 |
| **W7** | `ai.exec-start` 异步任务中途报 `not_found`（`PorticoApp` 启动误杀 `porticod`） | **已修复**：`DaemonStatus` 暴露 `active_async_jobs`/`active_transfers`，有活跃作业时跳过非必要重启并在 `not_found` 提示原因 |
| **W8** | Windows PowerShell 5.1 非交互 SSH 会话输出 CLIXML 且强塞 `SilentlyContinue` 吞错 | **已修复**：补齐 `-OutputFormat Text`、区分用户命令不吞错封装、新增 `strip_powershell_clixml` 与 `remote_shell` 字段提示 |
