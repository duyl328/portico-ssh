# Portico Windows 原生版：产品目标、UI 视觉规范与全量功能对齐矩阵

> 文档状态：v1.0（已确立执行基线）  
> 目标分支：`feat/windows`  
> 参考基准：`apps/macos/`（macOS SwiftUI 旗舰版）、`apps/linux/`（Linux GTK4 版）、`crates/portico-daemon/`（Rust 控制面真源）

---

## 1. Windows UI 技术选型结论（WPF vs 竞品方案）

严格遵循 `docs/PRD.md` 与 `docs/ARCHITECTURE.md` 的核心红线（**零浏览器内核、极致轻量、键盘优先、原生输入法/无障碍、共享本地 Rust `porticod` 控制面**），对 Windows 主流原生方案做了横向对比：

| 方案 | 渲染与原生感 | 体积 / 冷启 / 内存 | 编译与部署体验 | 中文 IME / 高 DPI / ConPTY 互操作 | 综合评价 |
|---|---|---|---|---|---|
| **WPF (`.NET 10`) + Win32 DWM Mica** | DirectX GPU 加速 + 原生 DirectWrite 字体 + `DWMWA_SYSTEMBACKDROP_TYPE` / 深色标题栏 | **~413 KB** 托管程序（依赖系统 `.NET 10` Desktop Runtime），冷启 < 250ms | **零 NuGet、零 MSIX、零 UAC**，3–5s 离线构建 | 极成熟：原生 Win32 HWND、完美中文输入法、原生 `CreatePseudoConsole` 与 `RegisterHotKey` | **推荐首选（最终方案）** |
| **WinUI 3 (Windows App SDK)** | 官方 Fluent 2 控件最全 | 需附带 60–100 MB WindowsAppSDK C++/WinRT 运行时，内存偏高 | 依赖 MSIX 或复杂 unpackaged bootstrapper，SSH 无头 CI 易受 PRI/XAML 编译器影响 | 良好，但包体与启动开销违背 Portico 极轻定位 | 仅适合未来需要上架 Microsoft Store MSIX 时再评估 |
| **Avalonia UI** | 自绘 Skia（跨平台 XAML） | 中等（25–45 MB 自包含） | 需 NuGet 恢复 | Skia 字体渲染与 Windows IME 细节略逊原生 DirectWrite；且 macOS/Linux 已有原生 SwiftUI/GTK4，无须跨端 UI 复用 | 不推荐 |
| **Rust GUI (Slint / iced / egui / GPUI)** | 单二进制，内存极低 | 极小 | 纯 Cargo 构建 | Windows 中文 IME、原生文件对话框、复杂数据表与无障碍支持仍显著落后于 WPF | 暂不适合复杂桌面工作台 |
| **Electron / Tauri** | WebView / Chromium | 80–200 MB+ | — | 违反 PRD「严禁引入浏览器内核」红线 | 明确排除 |

**最终定型**：采用 **`.NET 10` 原生 WPF + Win32 原生增强层**（`dwmapi.dll` Windows 11 Mica/圆角/深色标题栏、`crypt32.dll` DPAPI CurrentUser 钥匙串、`user32.dll` 全局热键、`kernel32.dll` ConPTY 伪终端），实现 **零浏览器内核、零外部 NuGet、零管理员安装**。

---

## 2. Windows 整体 UI 视觉与交互风格规范

全面对齐 macOS 旗舰版（Norn 风格克制美学）并融合 Windows 11 Fluent 工艺：

1. **浮岛工作区架构（Floating Workspace Card）**：
   - 外层窗口采用低饱和中性底色（配合 Windows 11 DWM Mica / 深浅色标题栏自适应）；
   - 左侧可拖拽缩放（`200–360px`）且支持 `Ctrl+Alt+S` 一键收起的侧边栏，内置主机搜索、分组状态点、实时 RTT 徽章与活跃内嵌终端会话切换；
   - 右侧单一圆角浮岛工作区卡片（`CornerRadius=12`，1px 极细描边），顶部极简导航栏 + 底部胶囊状浮层（待审批 AI 提醒胶囊 + 操作 Toast）。
2. **中性高对比色彩体系（拒绝刺眼霓虹蓝）**：
   - **外观三模式**：`System`（跟随 Windows 11 注册表 `AppsUseLightTheme` 实时切换）/ `Light` / `Dark`；
   - **主操作按钮**：浅色模式近墨黑底白字（`#181A1F` / `#FFFFFF`），深色模式柔和象牙白底墨字（`#F1F2F5` / `#111318`），克制耐看且达到 AAA 对比度；
   - **语义色**：Healthy 翡翠绿（`#10B981` / `#34D399`）、GPU 钢青色（`#138A93` / `#38C8C3`）、Warn 琥珀黄（`#D97706` / `#F59E0B`）、Danger 柔红（`#DC2626` / `#F87171`）；
   - **排版**：正文 `Segoe UI Variable Text` + `Microsoft YaHei UI`，所有数值、IP、指纹、命令、文件大小统一 `Cascadia Mono` / `Consolas` 等宽防抖。
3. **键盘优先与系统级体验**：
   - 全局快捷键（Win32 `RegisterHotKey`，默认 `Ctrl+Alt+P`）在任意应用一键唤出/隐藏窗口；
   - `Ctrl+K` 模糊快搜回车直连终端、`Ctrl+T` 打开终端、`Ctrl+Alt+S` 切换侧边栏、`Ctrl+R`/`F5` 刷新；
   - 监听 Windows 休眠唤醒（`PowerModeChanged` Resume），自动调用 `daemon.reset_pool` 清理僵尸连接并重探主机。

---

## 3. 全量功能完成度盘点与对齐矩阵

| 功能域 | Rust `porticod` 能力 | macOS SwiftUI | Windows WPF 目标状态（本轮全部落地） |
|---|---|---|---|
| **窗口与视觉系统** | — | 浮岛卡片、可缩放/收起侧栏、System/Light/Dark、全局热键、唤醒自愈 | **100% 对齐**：浮岛卡片、可缩放/收起侧栏、System/Light/Dark、DWM Mica/圆角、Win32 全局热键、休眠唤醒自愈、UI 偏好持久化 |
| **主机与多入口管理** | `host.list/add/update/remove/lock_endpoint/probe_endpoints/import_ssh_config/workspace_set/remove` | Fleet 网格/列表双视图、多入口编辑、Workspace 管理、指纹冲突智能引导卡 | **100% 对齐**：Fleet 网格/列表切换、多入口增删编辑、Workspace 内联增删、`FingerprintConflictCard`（识别同 IP 已登记兄弟机 / 另存新设备 / 信任新指纹） |
| **内嵌终端 & 外部终端** | `host.connect_plan`、`host.launch_terminal`、Windows Named Pipe 单钥 Agent | 多标签内嵌终端、6 套终端配色主题、字号调节、外部终端接管 | **100% 对齐**：Win32 **ConPTY (`CreatePseudoConsole`) 多会话内嵌 SSH 终端标签页**（零落盘注入 `SSH_AUTH_SOCK` + `SSH_ASKPASS`）+ 6 套终端配色 + 字号 + 一键弹出 Windows Terminal |
| **Docker 容器控制面** | `docker.action`、`docker.inspect` | 状态过滤、启停/重启、实时日志、容器详情 Inspect（挂载/端口/显存） | **100% 对齐**：全部/运行/停止筛选、启停/重启、终端看日志、容器详情 Inspect 面板 |
| **SFTP 远程文件与跨机互传** | 全套 `sftp.*` + `transfer.*`（含 `cross_host`、暂停/恢复/取消、内置 SFTP Helper） | 导航、搜索、新建文件/目录、重命名、Chmod、压缩/解压、复制路径、拖拽上传、编辑自动回传、跨机互传、SFTP Helper 注入 | **100% 对齐**：全部 SFTP 操作 + 拖拽上传 + 跨机互传弹窗 + 传输队列暂停/恢复/取消 + SFTP Helper 状态与一键注入/移除 + `LocalEditWatcher` 保存自动回传 |
| **端口发现与隧道** | `host.listening_ports`、`ai.tunnel_open/list/close` | 远端监听端口发现（含容器关联）、回环隧道开关、一键浏览器预览与复制地址 | **100% 对齐**：端口自动发现 + 容器/进程标签 + TTL 选择 + 一键转发/浏览器打开/复制 |
| **原子指令与策略规则** | `cmd.list/add/remove`、`cmd.playbook_list`、`cmd.policy_list/add`、`ai.run_atomic` | 原子指令库、参数化执行、Playbook、高危策略黑名单 | **100% 对齐**：独立 `Commands` 工作区（原子指令增删与一键执行、Playbook 视图、自定义安全策略规则增查） |
| **AI 安全中心与实时弹窗** | `config.ai_approval.get/set`、`approval.*`、`ai.activity`（活跃会话 + 审计） | 三档审批策略、活跃 AI 会话监控、审批队列、后台自动弹出审批窗口 | **100% 对齐**：三档策略（`guard_high_risk`/`strict`/`delegate_to_agent`）、活跃 AI 会话条、审计日志、独立高优 `ApprovalPopupWindow` 审批弹窗 |
| **全功能设置与诊断中心** | `config.network.get/set`、`daemon.reset_pool`、`telemetry.*`、`agent.*`、`vault.*` | 独立 Settings 页（外观/热键/终端/网络策略/SFTP Helper/Vault/日志与埋点/一键导出诊断包/AI Agent 安装） | **100% 对齐**：独立全页 `SettingsView`（覆盖上述全部 8 张设置卡片与实时结构化日志查看器） |
