---
type: mindmap
status: active
scope: portico-windows
summary: Portico Windows 原生 Fluent 2 全面重构蓝图（.NET 10 WPF + WPF-UI 4.3.0 满血激活 + macOS 增量齐平 + L3 实机视觉门禁）
source: "docs/prototypes/portico_fluent2_prototype.html"
updated: 2026-12-23
tags:
  - portico
  - windows
  - fluent2
  - wpf-ui
  - blueprint
related:
  - "[[WINDOWS_DESIGN_AND_PARITY]]"
  - "[[DOGFOODING_WINDOWS]]"
  - "[[FUTURE_ROADMAP_AND_TODO]]"
markmap:
  colorFreezeLevel: 2
  maxWidth: 360
  initialExpandLevel: 3
---

# Portico Windows 原生 Fluent 2 全面重构蓝图

## North-Star Goals（不可妥协的结果目标）
- 原生质感: 100% 启用 Windows 11 Mica Alt 云母底座、官方 3 层 Z 轴材质、ControlElevationBorderBrush 顶光立体描边与 WPF-UI 原生过渡动效，彻底告别手搓 Border 与网页后台感
- 视觉纪律: 全应用锁死官方 5 级字阶（20/16/14 Strong/14 Body/12 Caption）与 3 级墨色灰度（灰名亮值），所有数值/IP/速率/指纹绑定 Cascadia Mono + Tabular 数字，硬编码非主题色归零
- 零删减齐平: 100% 留存全部 10 大 Portico 专属业务组件（动态上下文侧栏、主机双视图、主机详情双栏、SFTP 跨机直传、端口转发与嗅探、全屏终端驾驶舱、Docker 检视器、指令编排三子页、AI 双模态零信任审批、Vault/设置与全部弹窗），并补齐 macOS 最新增量
- 工程可维护与 L3 验真: 拆分超标上帝文件至健康体量，每里程碑在 `主 windows` 跑通 `UiAutomationTests` + `--qa-render` 浅/深色 PNG 回传审片

## Non-Goals & Anti-Goals（明确禁做）
- 严禁切换 Electron / Tauri / WinUI 3 全量重写，坚守 `.NET 10` WPF + `WPF-UI 4.3.0` + 零 UAC 轻量部署
- 严禁手搓基础控件模板、用纯实色覆写 WPF-UI 官方分层/卡片画刷、或使用 5 级 Type Ramp 以外的零散 FontSize
- 严禁删减或 mock 任何 Portico 专属业务能力与真实 Named Pipe RPC 接线
- 严禁破坏后台托盘不抢焦点浮窗 `ApprovalPopupWindow` 与 WebView2 ConPTY 终端的可用性

## M1 · Fluent 2 原生底座、设计系统与主壳骨架（`flagship` + `human_gate`）
- Wave 0 · 契约与静态门禁
  - `T-101` 主题与字阶 Tokens 重构: 清理 `LightTheme.xaml`/`DarkTheme.xaml` 实色覆写，恢复官方 `LayerFillColorDefaultBrush`/`CardBackgroundFillColorDefaultBrush`/`ControlElevationBorderBrush`/`TextFillColor*Brush`/`SystemFillColor*BackgroundBrush`，建立 5 级 Type Ramp + Mono/Tabular 样式 + 统一下划线 `Pivot` / 极简 `Segmented` 控件样式；在 `ThemeManager.cs` 启用原生 `WindowBackdropType.Tabbed`（Mica Alt）
  - `T-102` 弹窗宿主与 WebView2 Airspace 协调 + 自动化门禁脚本: 建立统一 `FluentDialogService`（基于主窗 `ui:ContentDialogHost` 挂载 `ui:ContentDialog`，弹窗开关自动联动 `TerminalBridge` 挂起/恢复 WebView2 HWND 防穿透）；编写零依赖静态检查脚本 `scripts/check_win_fluent2_gate.py`（拦非主题十六进制色、拦 5 级外裸 FontSize、拦 TODO/FIXME）与 `scripts/verify_win_remote.py`（通过 Portico CLI 同步 `主 windows` 跑编译/单测/`--qa-render` 并拉回 PNG）
- Wave 1 · 主窗口与动态上下文侧边栏
  - `T-103` `MainWindow` 原生壳改造: `WindowBackdropType="Tabbed"` + 透明底座 + 无十字硬分割线；顶栏手搓 `SearchBoxShell` 换官方 `ui:AutoSuggestBox`（联动 `Ctrl+K` 命令面板 `ContentDialog`）；`NavigationView` 启用 `Transition="FadeInWithSlide"`；全屏终端模式自动折叠 `IsPaneOpen="False"`（Compact 窄轨）
  - `T-104` 动态上下文侧边栏与主壳标题精简: 改造 `SidebarView`，保留主导航/底部 Vault 与设置/中段活跃会话；总览页自动隐藏设备列表防重复，进入主机详情/文件/转发页平滑展开设备快速切换；精简 `MainWindow` 右侧工作区页眉与 `OffscreenRenderer` Mica 离屏底座适配

## M2 · 核心高频工作区翻新与上帝文件拆解（`flagship` + `human_gate`）
- Wave 1 · 并行按页纵切（路径完全不相交）
  - `T-201` 主机状态双视图（卡片墙 & 列表）翻新与 `FleetView` 拆分: 拆出 `FleetCardBuilder` / `FleetListBuilder` 使 `FleetView.xaml.cs` 收敛至 ≤ 600 行；废除大圆环 `MetricRingControl` 改 3–4px Fluent `ProgressBar` + 灰名亮值；累计流量退居 Tertiary 右下角；指纹冲突/待 2FA 主机内嵌 `ui:InfoBar` 修复入口
  - `T-202` 主机详情双栏多模态工作台翻新与 `HostDetailView` 拆分: 拆出资源采样/设备画像/多入口渲染协作者；顶部精简页眉 + `SelectorBar`/下划线页签（`性能概览 | 文件管理 | 端口转发`）；左栏 `ui:CardExpander` 服务器配置 + CPU/GPU(温/显存)/内存/总存储 + 多挂载点条 + 设备画像（工作区一键直达终端 + `ui:InfoBar` 安全禁忌）；右栏双模切换 `服务面板(systemd/Docker)` 与 `分屏 ConPTY 终端`；`HostServicesSectionControl` 改独立 `CardControl` 行卡栈 + 异常 `ui:InfoBar`
  - `T-203` SFTP 文件管理与端口转发页原生升级: `FilesView` 路径栏换官方 `ui:BreadcrumbBar`（支持点空白/`Ctrl+L` 编辑）、保留目录筛选+递归开关、右侧属性检视栏与底部跨主机直连传输条；`TunnelsView` 重构为内联 `-L/-R/-D` 建链卡 + 持久规则(`ToggleSwitch`)/TTL 临时隧道 + 远端监听端口嗅探一键 `-L`
  - `T-204` 全屏终端驾驶舱与内嵌终端升级: 拆解 `TerminalView.xaml.cs`；顶部 `ConPTY · Named Pipe Agent`、多会话标签、双终端分屏、一键 Windows Terminal；底部专属 `CONPTY` 状态栏 + `AI 权限: DEV | STG | PROD | RO` 四档实时切换器；升级 `TerminalHostInfoSidebar` 迷你遥测抽屉（含 AI 权限分级、CPU/内存、GPU 显存与温度条、转发与容器速览）；补齐终端主题自动跟随系统外观

## M3 · 运维控制面、AI 零信任审批、设置与全量弹窗迁移（`flagship`）
- Wave 1 · 运维与 AI 视图翻新
  - `T-301` Docker 跨主机聚合与右侧容器检视器: `ContainersView` 按宿主机分组折叠、行级改为 1 常驻按钮(`Shell`) + 悬停渐显 Subtle 图标 + `ContextMenu`；右侧检视栏按 5 级字阶 + 灰名亮值完整展示复制 JSON、重启策略、磁盘、GPU 显存、启动命令、Compose 路径、端口映射与 RO/RW 挂载卷
  - `T-302` 指令编排三子页与 `CommandsView` 拆解: 拆出原子指令/组合流程/安全策略/批量输出渲染协作者（消灭 1564 行上帝文件）；全部改为独立 `CardControl` 行卡栈；保留右上角主机选择器、多机批量执行、自进化建议横幅，并同步 macOS 指令语义意图说明展示
  - `T-303` AI 接入中心与零信任双模态审批升级: 拆解 `AiCenterView.xaml.cs`；保留 `实时调用与审批 | 本机 Agent`、全局熔断级别、多 Agent 归因流水；生效中 JIT 换官方 `ui:InfoBar`（带急停撤销全部 JIT）；待审批卡片用左侧 3px 语义竖条替代大红框，完整对接 L3 SUDO 内存注入与 STG L2 倒计时 / 15m JIT + Learn-from-Popup
  - `T-304` Vault 密钥库与设置页原生独立行卡改造: `VaultView` 状态横幅换 `ui:InfoBar` + 独立 `CardControl` 密钥行卡（悬停降噪）；`SettingsView` 全部拆分为独立 60–64px `CardControl`/`CardExpander` 行卡栈，保留外观三态、4 档热键、托盘/退出确认/AI 浮窗、6 款终端主题 + 5 档字号 + 外部终端偏好、4 项独立采样频率，并补齐 macOS 增量开关（开机自启、托盘后台常驻、`tmux` 断线自愈）
- Wave 2 · 全量 14 弹窗统一迁原生 `ContentDialog` + 托盘浮窗升级
  - `T-305` 主窗 13 类弹窗迁 `ui:ContentDialog`: 将编辑主机（含多入口并发测速与首行 `ssh user@host -p` 解析）、移除确认、工作区登记、新建原子指令(`{{param}}`)、全局命令面板(`Ctrl+K`)、密钥详情与一次性密码阅后即焚部署、SSH 指纹核验、2FA/TOTP 倒计时、1Password 导入、认证助手、Chmod、跨主机传输、Vault 高级管理全部迁移为 `FluentDialogService` 托管的原生 `ui:ContentDialog`
  - `T-306` 后台托盘 AI 审批浮窗 `ApprovalPopupWindow` 升级: 保留独立 `Topmost`/`ShowActivated="False"` 特性以支持托盘态右下角不抢焦点弹出，同步升级 Mica Alt、5 级字阶、L3 SUDO 内存密码注入（含保存到 Vault）、STG L2 实时倒计时 + 15m JIT + Learn-from-Popup 与批量队列切换

## M4 · 架构收敛、全量回归测试与实机安装验收（`hardening`）
- Wave 1 · 清理旧债务与测试加固
  - `T-401` 死代码清理与 ≤ 600 行收敛: 删除已废弃的 `MetricRingControl` 与残留手搓样式；确认所有改动过的 `.cs` 文件收敛至 ≤ 600 行，静态门禁 0 违规
  - `T-402` 全量 `UiAutomationTests` 与 `OffscreenRenderer` 回归升级: 扩展 `UiAutomationTests` 覆盖动态侧栏上下文切换、全屏终端 Compact 折叠、主机详情 3 子视图切换、全部 `ContentDialog` 开关与 HitTest、`ApprovalPopupWindow` 双模态；更新 `OffscreenRenderer` 覆盖全部 8 路由 + 10 弹窗浅/深色 PNG 验收
  - `T-403` `主 windows` 实机全量验真与安装交付: 跑通 `cargo test --workspace` + `dotnet build -c Release`（0 警告）+ `Portico.Windows.Tests` + `e2e_self_test.ps1` + `install.ps1` 实机部署验证
