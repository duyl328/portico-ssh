using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class HostServicesSectionControl : UserControl
{
    private SecurityPolicyService? _policyService;
    private HostItem? _host;
    private HostServicesReport? _report;
    private string? _error;
    private bool _loading;

    private string? _expandedServiceKey;
    private int _visibleLimit = 30;
    private readonly Dictionary<string, ServiceInspectInfoModel> _inspectCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inspectLoadingKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _inspectErrors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _busyActionKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServiceActionResultModel> _privilegePrompts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _actionErrors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unitFileExpandedKeys = new(StringComparer.Ordinal);

    public event Action? RefreshRequested;
    public event Action<string, string>? OpenTerminalCommandRequested;
    public event Action<string>? StatusMessage;

    public HostServicesSectionControl() => InitializeComponent();

    public void Initialize(SecurityPolicyService policyService) => _policyService = policyService;

    public void SetHost(HostItem host)
    {
        bool changed = _host is null || !string.Equals(_host.Id, host.Id, StringComparison.Ordinal);
        _host = host;
        if (changed)
        {
            _report = null; _error = null; _loading = false; _expandedServiceKey = null;
            _inspectCache.Clear(); _inspectLoadingKeys.Clear(); _inspectErrors.Clear();
            _busyActionKeys.Clear(); _privilegePrompts.Clear(); _actionErrors.Clear();
            _unitFileExpandedKeys.Clear();
            if (SearchBox is not null) SearchBox.Text = "";
        }
        Render();
    }

    public void SetReport(HostServicesReport? report, string? error = null, bool loading = false)
    {
        bool reportChanged = !ReferenceEquals(report, _report) &&
            (report is null || _report is null || !string.Equals(report.SampledAt, _report.SampledAt, StringComparison.Ordinal));
        _report = report; _error = error; _loading = loading;
        if (reportChanged) { _inspectCache.Clear(); _inspectErrors.Clear(); }
        Render();
        if (reportChanged && _expandedServiceKey is not null && _report is not null)
        {
            var expandedSvc = _report.Services.FirstOrDefault(s => ServiceKey(s) == _expandedServiceKey);
            if (expandedSvc is not null) _ = FetchInspectAsync(expandedSvc, force: true);
        }
    }

    private static string ServiceKey(HostServiceEntry svc) => $"{svc.Manager}|{svc.Scope}|{svc.Name}";
    private string CurrentMode() => TabStarting?.IsChecked == true ? "starting" : TabAutostart?.IsChecked == true ? "autostart" : TabAll?.IsChecked == true ? "all" : "active";
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    private void OnFilterChanged(object sender, RoutedEventArgs e) { _visibleLimit = 30; Render(); }
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) { _visibleLimit = 30; Render(); }
    private void OnJumpStartingClick(object sender, RoutedEventArgs e) { _visibleLimit = 30; if (TabStarting is not null) TabStarting.IsChecked = true; Render(); }

    private void Render()
    {
        if (ServicesListPanel is null) return;
        ServicesListPanel.Children.Clear();
        ManagersPanel.Children.Clear();

        BtnRefresh.IsEnabled = !_loading && _host is not null;
        BtnRefresh.Content = _loading ? "检测中…" : (_report is null ? "检测服务" : "刷新");

        if (_report is null)
        {
            TxtSummary.Text = "";
            AlertBanner.Visibility = Visibility.Collapsed;
            TxtWarningNote.Visibility = Visibility.Collapsed;
            string msg = _loading ? "正在检测主机运行服务与开机自启动列表…"
                : (!string.IsNullOrWhiteSpace(_error) ? $"服务检测失败：{_error}" : "点击右上角「检测服务」拉取正在启动/运行的服务及自启动列表。");
            var tb = MakeText(msg, 12, !string.IsNullOrWhiteSpace(_error) ? "BadgeDangerFgBrush" : "TextTertiaryBrush");
            tb.TextWrapping = TextWrapping.Wrap; tb.Margin = new Thickness(0, 6, 0, 6);
            ServicesListPanel.Children.Add(tb);
            return;
        }

        foreach (var mgr in _report.Managers.Distinct(StringComparer.OrdinalIgnoreCase))
            ManagersPanel.Children.Add(BuildPill(FormatManagerLabel(mgr, "system"), "LatencyPillBgBrush", "LatencyPillFgBrush", margin: new Thickness(0, 0, 6, 0)));

        var s = _report.Summary;
        var summaryParts = new List<string> { $"运行 {s.Running}" };
        if (s.Starting > 0) summaryParts.Add($"启动 {s.Starting}");
        if (s.Failed > 0) summaryParts.Add($"异常 {s.Failed}");
        summaryParts.Add($"自启 {s.AutoStartEnabled}");
        TxtSummary.Text = string.Join(" · ", summaryParts);
        RenderAlerts(s);

        string mode = CurrentMode();
        var filtered = _report.Filter(mode, ChkIncludeSystem?.IsChecked == true, SearchBox?.Text);
        if (filtered.Count == 0)
        {
            string emptyMsg = !string.IsNullOrWhiteSpace(SearchBox?.Text) ? $"未找到匹配「{SearchBox.Text.Trim()}」的服务"
                : mode == "starting" ? $"当前没有正在启动或失败的服务（共检测 {s.Total} 项）" : "无匹配服务，可切换筛选页签或勾选「包含系统服务」。";
            var empty = MakeText(emptyMsg, 12, "TextTertiaryBrush");
            empty.Margin = new Thickness(0, 8, 0, 8);
            ServicesListPanel.Children.Add(empty);
            return;
        }

        var visibleItems = filtered.Take(_visibleLimit).ToList();
        for (int i = 0; i < visibleItems.Count; i++)
        {
            if (i > 0) ServicesListPanel.Children.Add(MakeDivider());
            ServicesListPanel.Children.Add(BuildServiceRowContainer(visibleItems[i]));
        }
        if (filtered.Count > visibleItems.Count)
        {
            int remaining = filtered.Count - visibleItems.Count;
            var moreRow = new DockPanel { Margin = new Thickness(0, 8, 0, 2) };
            var btnMore = new WpfUi.Button
            {
                Content = $"加载更多（剩余 {remaining} 项）",
                Appearance = WpfUi.ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5
            };
            btnMore.Click += (_, _) => { _visibleLimit += 40; Render(); };
            DockPanel.SetDock(btnMore, Dock.Right);
            moreRow.Children.Add(btnMore);

            var more = MakeText($"已显示前 {visibleItems.Count} / {filtered.Count} 项（可输入关键词快速筛选）", 11, "TextTertiaryBrush", tabular: true);
            more.VerticalAlignment = VerticalAlignment.Center;
            moreRow.Children.Add(more);
            ServicesListPanel.Children.Add(moreRow);
        }
    }

    private void RenderAlerts(HostServicesSummary s)
    {
        if (s.Starting > 0 || s.Failed > 0 || s.AutoStartInactive > 0)
        {
            var parts = new List<string>();
            if (s.Starting > 0) parts.Add($"{s.Starting} 个服务正在启动");
            if (s.Failed > 0) parts.Add($"{s.Failed} 个服务启动失败");
            if (s.AutoStartInactive > 0) parts.Add($"{s.AutoStartInactive} 个自启动服务当前未运行");
            bool danger = s.Failed > 0;
            AlertBanner.SetResourceReference(Border.BackgroundProperty, danger ? "BadgeDangerBgBrush" : "BadgeWarnBgBrush");
            AlertBanner.SetResourceReference(Border.BorderBrushProperty, danger ? "BadgeDangerFgBrush" : "ActionAmberBrush");
            IconAlert.SetResourceReference(Control.ForegroundProperty, danger ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
            TxtAlert.SetResourceReference(TextBlock.ForegroundProperty, danger ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
            TxtAlert.Text = string.Join(" · ", parts);
            BtnJumpStarting.Visibility = CurrentMode() != "starting" && (s.Starting > 0 || s.Failed > 0) ? Visibility.Visible : Visibility.Collapsed;
            AlertBanner.Visibility = Visibility.Visible;
        }
        else AlertBanner.Visibility = Visibility.Collapsed;

        string? firstWarn = _report?.Warnings.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w));
        TxtWarningNote.Text = firstWarn ?? "";
        TxtWarningNote.Visibility = string.IsNullOrWhiteSpace(firstWarn) ? Visibility.Collapsed : Visibility.Visible;
    }

    private UIElement BuildServiceRowContainer(HostServiceEntry svc)
    {
        bool isExpanded = string.Equals(_expandedServiceKey, ServiceKey(svc), StringComparison.Ordinal);
        var wrapper = new StackPanel();
        var rowBorder = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 7, 6, 7), Cursor = Cursors.Hand };
        rowBorder.MouseEnter += (_, _) => rowBorder.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
        rowBorder.MouseLeave += (_, _) => rowBorder.Background = Brushes.Transparent;
        rowBorder.MouseLeftButtonUp += (_, e) => { if (!IsClickInsideButton(e.OriginalSource as DependencyObject)) ToggleExpand(svc); };

        // Lightweight collapsed row (0 heavy WPF-UI Buttons per row -> 60/120fps smooth scrolling even on 100+ services).
        // Clicking the row opens the inline detail drawer with live logs, error logs, inspect metrics & lifecycle controls.
        var dock = new DockPanel();
        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(rightPanel, Dock.Right);

        if (svc.State == "running") rightPanel.Children.Add(BuildPill(svc.StateLabel, "LatencyPillBgBrush", "LatencyPillFgBrush", "StatusOnlineBrush", new Thickness(0, 0, 6, 0)));
        else if (svc.State is "starting" or "stopping") rightPanel.Children.Add(BuildPill(svc.StateLabel, "BadgeWarnBgBrush", "BadgeWarnFgBrush", null, new Thickness(0, 0, 6, 0)));
        else if (svc.State == "failed") rightPanel.Children.Add(BuildPill(svc.StateLabel, "BadgeDangerBgBrush", "BadgeDangerFgBrush", null, new Thickness(0, 0, 6, 0)));
        else rightPanel.Children.Add(MakeAlignedText(svc.StateLabel, 11, "TextTertiaryBrush", FontWeights.Medium, new Thickness(0, 0, 8, 0)));

        if (svc.IsAutoStartInactive) rightPanel.Children.Add(BuildPill("自启未运行", "BadgeWarnBgBrush", "BadgeWarnFgBrush", null, new Thickness(0, 0, 6, 0)));
        else if (svc.AutoStart) rightPanel.Children.Add(MakeAlignedText(svc.AutoStartLabel, 11, "TextTertiaryBrush", FontWeights.Normal, new Thickness(0, 0, 8, 0)));

        var chevron = MakeAlignedText(isExpanded ? "▾" : "▸", 12, "TextTertiaryBrush", FontWeights.Normal, new Thickness(2, 0, 4, 0));
        rightPanel.Children.Add(chevron);
        dock.Children.Add(rightPanel);

        var leftStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var topLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, StateDotBrushKey(svc.State));
        topLine.Children.Add(dot);

        var nameText = MakeText(svc.Name, 12.5, "TextPrimaryBrush", FontWeights.SemiBold);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis; nameText.VerticalAlignment = VerticalAlignment.Center;
        topLine.Children.Add(nameText);
        topLine.Children.Add(BuildPill(FormatManagerLabel(svc.Manager, svc.Scope), "SegmentedTrackBgBrush", "TextSecondaryBrush", null, new Thickness(8, 0, 0, 0)));
        if (svc.Pid is not null) topLine.Children.Add(MakeAlignedText($"PID {svc.Pid}", 11, "TextTertiaryBrush", FontWeights.Normal, new Thickness(8, 0, 0, 0), tabular: true));
        leftStack.Children.Add(topLine);

        string? sub = svc.Description ?? svc.CommandOrPath;
        if (!string.IsNullOrWhiteSpace(sub))
        {
            var subTxt = MakeText(sub, 11, "TextTertiaryBrush");
            subTxt.TextTrimming = TextTrimming.CharacterEllipsis; subTxt.Margin = new Thickness(17, 2, 12, 0);
            leftStack.Children.Add(subTxt);
        }

        dock.Children.Add(leftStack);
        rowBorder.Child = dock;
        wrapper.Children.Add(rowBorder);
        if (isExpanded) wrapper.Children.Add(BuildDetailDrawer(svc));
        return wrapper;
    }

    private UIElement BuildDetailDrawer(HostServiceEntry svc)
    {
        string key = ServiceKey(svc);
        _inspectCache.TryGetValue(key, out var info);
        bool isInspecting = _inspectLoadingKeys.Contains(key);
        _inspectErrors.TryGetValue(key, out var inspectErr);
        bool isBusy = _busyActionKeys.Contains(key);
        _privilegePrompts.TryGetValue(key, out var privPrompt);
        _actionErrors.TryGetValue(key, out var actionErr);

        var drawer = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(6, 2, 6, 8) };
        drawer.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");
        drawer.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush");

        var content = new StackPanel();
        content.Children.Add(BuildActionToolbar(svc, isInspecting, isBusy));
        if (privPrompt is not null) content.Children.Add(BuildPrivilegeBanner(svc, key, privPrompt));
        if (!string.IsNullOrWhiteSpace(actionErr))
        {
            var errTxt = MakeText(actionErr, 11.5, "BadgeDangerFgBrush");
            errTxt.TextWrapping = TextWrapping.Wrap; errTxt.Margin = new Thickness(0, 0, 0, 8);
            content.Children.Add(errTxt);
        }

        if (isInspecting && info is null) content.Children.Add(MakeText("正在拉取服务运行指标、启动命令、监听端口与最近错误…", 11.5, "TextTertiaryBrush"));
        else if (!string.IsNullOrWhiteSpace(inspectErr) && info is null)
        {
            var errTxt = MakeText($"诊断信息获取失败：{inspectErr}", 11.5, "BadgeDangerFgBrush");
            errTxt.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(errTxt);
        }
        else if (info is not null) AppendDiagnostics(content, svc, key, info);

        drawer.Child = content;
        return drawer;
    }

    private DockPanel BuildActionToolbar(HostServiceEntry svc, bool isInspecting, bool isBusy)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var refreshBtn = new WpfUi.Button
        {
            Content = isInspecting ? "读取中…" : "刷新详情",
            Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.ArrowClockwise20) { FontSize = 12 },
            Appearance = WpfUi.ControlAppearance.Secondary, Padding = new Thickness(8, 3, 8, 3), FontSize = 11,
            IsEnabled = !isInspecting && !isBusy
        };
        refreshBtn.Click += (_, _) => _ = FetchInspectAsync(svc, force: true);
        DockPanel.SetDock(refreshBtn, Dock.Right);
        dock.Children.Add(refreshBtn);

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (svc.SupportsLifecycleActions)
        {
            if (!svc.IsRunning && !svc.IsStarting) wrap.Children.Add(MakeLifecycleBtn("启动", "start", svc, isBusy, WpfUi.ControlAppearance.Primary));
            if (svc.IsRunning || svc.IsStarting)
            {
                wrap.Children.Add(MakeLifecycleBtn("重启", "restart", svc, isBusy, WpfUi.ControlAppearance.Secondary));
                wrap.Children.Add(MakeLifecycleBtn("停止", "stop", svc, isBusy, WpfUi.ControlAppearance.Secondary));
            }
            if (SupportsReload(svc.Manager) && svc.IsRunning) wrap.Children.Add(MakeLifecycleBtn("重载", "reload", svc, isBusy, WpfUi.ControlAppearance.Secondary));
            wrap.Children.Add(MakeLifecycleBtn(svc.AutoStart ? "禁自启" : "设自启", svc.AutoStart ? "disable" : "enable", svc, isBusy, WpfUi.ControlAppearance.Secondary));
            if (svc.IsFailed) wrap.Children.Add(MakeLifecycleBtn("重置失败", "reset_failed", svc, isBusy, WpfUi.ControlAppearance.Secondary));
        }
        else wrap.Children.Add(MakeAlignedText("该服务管理器仅支持只读诊断与日志查看", 11, "TextTertiaryBrush", FontWeights.Normal, new Thickness(0, 0, 8, 0)));

        string? logCmd = GetSuggestedLogCommand(svc);
        if (logCmd is not null && _host is not null)
        {
            var btnLog = new WpfUi.Button
            {
                Content = "实时日志",
                Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.WindowConsole20) { FontSize = 12 },
                Appearance = WpfUi.ControlAppearance.Secondary,
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 4)
            };
            btnLog.Click += (_, _) => OpenTerminalCommandRequested?.Invoke(_host.Id, logCmd);
            wrap.Children.Add(btnLog);
        }
        string? errCmd = GetSuggestedErrorLogCommand(svc);
        if (errCmd is not null && _host is not null)
        {
            var btnErr = new WpfUi.Button
            {
                Content = "错误日志",
                Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.Warning20) { FontSize = 12 },
                Appearance = WpfUi.ControlAppearance.Secondary,
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 4)
            };
            btnErr.Click += (_, _) => OpenTerminalCommandRequested?.Invoke(_host.Id, errCmd);
            wrap.Children.Add(btnErr);
        }

        dock.Children.Add(wrap);
        return dock;
    }

    private Border BuildPrivilegeBanner(HostServiceEntry svc, string key, ServiceActionResultModel privPrompt)
    {
        var banner = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 8) };
        banner.SetResourceReference(Border.BackgroundProperty, "BadgeWarnBgBrush");
        banner.SetResourceReference(Border.BorderBrushProperty, "ActionAmberBrush");

        var bDock = new DockPanel();
        string sudoCmd = !string.IsNullOrWhiteSpace(privPrompt.SuggestedTerminalCommand) ? privPrompt.SuggestedTerminalCommand : BuildFallbackSudoCommand(svc, privPrompt.Action);
        var sudoBtn = new WpfUi.Button
        {
            Content = "在终端使用 sudo 执行",
            Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.WindowConsole20) { FontSize = 12 },
            Appearance = WpfUi.ControlAppearance.Secondary, Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0)
        };
        sudoBtn.Click += (_, _) => { _privilegePrompts.Remove(key); if (_host is not null) OpenTerminalCommandRequested?.Invoke(_host.Id, sudoCmd); Render(); };
        DockPanel.SetDock(sudoBtn, Dock.Right);
        bDock.Children.Add(sudoBtn);

        var msgRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var lockIcon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.Shield20) { FontSize = 14, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        lockIcon.SetResourceReference(Control.ForegroundProperty, "BadgeWarnFgBrush");
        msgRow.Children.Add(lockIcon);
        var msgTxt = MakeText(string.IsNullOrWhiteSpace(privPrompt.Message) ? "此服务操作需要管理员权限（sudo）。" : privPrompt.Message, 11.5, "BadgeWarnFgBrush", FontWeights.Medium);
        msgTxt.TextWrapping = TextWrapping.Wrap; msgTxt.VerticalAlignment = VerticalAlignment.Center;
        msgRow.Children.Add(msgTxt);

        bDock.Children.Add(msgRow);
        banner.Child = bDock;
        return banner;
    }

    private void AppendDiagnostics(StackPanel content, HostServiceEntry svc, string key, ServiceInspectInfoModel info)
    {
        var metricsWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        string stateSummary = FormatInspectStates(info);
        if (!string.IsNullOrEmpty(stateSummary)) metricsWrap.Children.Add(BuildPill($"状态 {stateSummary}", "CardSurfaceBgBrush", "TextSecondaryBrush", null, new Thickness(0, 0, 6, 4), withBorder: true));
        if ((info.MainPid ?? svc.Pid) is uint pid) metricsWrap.Children.Add(BuildPill($"PID {pid}", "CardSurfaceBgBrush", "TextSecondaryBrush", null, new Thickness(0, 0, 6, 4), withBorder: true));
        if (info.MemoryBytes is > 0) metricsWrap.Children.Add(BuildPill($"内存 {DisplayFormatters.FormatBytes(info.MemoryBytes)}", "CardSurfaceBgBrush", "TextSecondaryBrush", null, new Thickness(0, 0, 6, 4), withBorder: true));
        if (info.TasksCurrent is > 0) metricsWrap.Children.Add(BuildPill($"任务 {info.TasksCurrent}", "CardSurfaceBgBrush", "TextSecondaryBrush", null, new Thickness(0, 0, 6, 4), withBorder: true));
        if (info.StartupDurationMs is > 0)
        {
            string dur = info.StartupDurationMs.Value >= 1000 ? $"启动耗时 {info.StartupDurationMs.Value / 1000.0:F2}s" : $"启动耗时 {info.StartupDurationMs.Value}ms";
            metricsWrap.Children.Add(BuildPill(dur, "CardSurfaceBgBrush", info.StartupDurationMs.Value >= 3000 ? "BadgeWarnFgBrush" : "GpuAccentBrush", null, new Thickness(0, 0, 6, 4), withBorder: true));
        }
        if (!string.IsNullOrWhiteSpace(info.ExitCode)) metricsWrap.Children.Add(BuildPill($"退出码 {info.ExitCode}", "BadgeDangerBgBrush", "BadgeDangerFgBrush", null, new Thickness(0, 0, 6, 4)));
        if (metricsWrap.Children.Count > 0) content.Children.Add(metricsWrap);

        if (!string.IsNullOrWhiteSpace(info.ActiveEnterTimestamp)) content.Children.Add(BuildMetaRow("状态变更", info.ActiveEnterTimestamp, mono: false, copyable: false));
        if (!string.IsNullOrWhiteSpace(info.WorkingDir)) content.Children.Add(BuildMetaRow("工作目录", info.WorkingDir, mono: false, copyable: true));
        if (!string.IsNullOrWhiteSpace(info.UnitFilePath)) content.Children.Add(BuildMetaRow("配置文件", info.UnitFilePath, mono: false, copyable: true));
        string? execStart = !string.IsNullOrWhiteSpace(info.ExecStart) ? info.ExecStart : svc.CommandOrPath;
        if (!string.IsNullOrWhiteSpace(execStart)) content.Children.Add(BuildMetaRow("启动命令", execStart, mono: true, copyable: true));

        if (info.ListeningPorts.Count > 0)
        {
            var portsDock = new DockPanel { Margin = new Thickness(0, 2, 0, 6) };
            var lbl = MakeAlignedText("监听端口", 11, "TextTertiaryBrush", FontWeights.Normal, new Thickness(0)); lbl.Width = 64;
            DockPanel.SetDock(lbl, Dock.Left); portsDock.Children.Add(lbl);
            var portsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (ushort port in info.ListeningPorts.Distinct().OrderBy(p => p))
                portsWrap.Children.Add(BuildPill($":{port}", "LatencyPillBgBrush", "StatusOnlineBrush", "StatusOnlineBrush", new Thickness(0, 0, 6, 4)));
            portsDock.Children.Add(portsWrap);
            content.Children.Add(portsDock);
        }

        if (info.RecentErrors.Count > 0)
        {
            var errHeader = MakeText($"最近错误 / 警告（{info.RecentErrors.Count} 条）", 11, "BadgeDangerFgBrush", FontWeights.SemiBold, tabular: true);
            errHeader.Margin = new Thickness(0, 4, 0, 4); content.Children.Add(errHeader);
            var errBox = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 7, 9, 7), Margin = new Thickness(0, 0, 0, 8) };
            errBox.SetResourceReference(Border.BackgroundProperty, "BadgeDangerBgBrush");
            var errLines = new StackPanel();
            foreach (var line in info.RecentErrors.Take(8))
            {
                var lineTxt = MakeText(line, 11, "TextPrimaryBrush", mono: true);
                lineTxt.TextWrapping = TextWrapping.Wrap; lineTxt.Margin = new Thickness(0, 0, 0, 2);
                errLines.Children.Add(lineTxt);
            }
            errBox.Child = errLines;
            content.Children.Add(errBox);
        }

        if (!string.IsNullOrWhiteSpace(info.UnitFileContent))
        {
            bool unitExpanded = _unitFileExpandedKeys.Contains(key);
            var unitBar = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            if (unitExpanded)
            {
                var copyUnitBtn = MakeTransparentBtn("复制全文", WpfUi.SymbolRegular.Copy16);
                copyUnitBtn.Click += (_, _) => { Clipboard.SetText(info.UnitFileContent); StatusMessage?.Invoke($"已复制 {svc.Name} Unit 配置内容"); };
                DockPanel.SetDock(copyUnitBtn, Dock.Right);
                unitBar.Children.Add(copyUnitBtn);
            }
            var toggleBtn = MakeTransparentBtn(unitExpanded ? "收起配置 / Unit 文件" : "查看配置 / Unit 文件",
                unitExpanded ? WpfUi.SymbolRegular.ChevronDown20 : WpfUi.SymbolRegular.ChevronRight20);
            toggleBtn.HorizontalAlignment = HorizontalAlignment.Left;
            toggleBtn.Click += (_, _) => { if (!_unitFileExpandedKeys.Add(key)) _unitFileExpandedKeys.Remove(key); Render(); };
            unitBar.Children.Add(toggleBtn);
            content.Children.Add(unitBar);

            if (unitExpanded)
            {
                var unitViewer = new TextBox
                {
                    Text = info.UnitFileContent, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11, Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(1)
                };
                unitViewer.SetResourceReference(Control.BackgroundProperty, "CardSurfaceBgBrush");
                unitViewer.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
                unitViewer.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");
                content.Children.Add(unitViewer);
            }
        }
    }

    private WpfUi.Button MakeLifecycleBtn(string label, string action, HostServiceEntry svc, bool isBusy, WpfUi.ControlAppearance appearance)
    {
        var btn = new WpfUi.Button { Content = label, Appearance = appearance, Padding = new Thickness(9, 3, 9, 3), FontSize = 11, Margin = new Thickness(0, 0, 6, 4), IsEnabled = !isBusy };
        btn.Click += (_, _) => _ = ExecuteLifecycleActionAsync(svc, action, label);
        return btn;
    }

    private void ToggleExpand(HostServiceEntry svc)
    {
        string key = ServiceKey(svc);
        if (string.Equals(_expandedServiceKey, key, StringComparison.Ordinal)) { _expandedServiceKey = null; Render(); return; }
        _expandedServiceKey = key;
        Render();
        if (!_inspectCache.ContainsKey(key)) _ = FetchInspectAsync(svc, force: false);
    }

    private async Task FetchInspectAsync(HostServiceEntry svc, bool force)
    {
        if (_policyService is null || _host is null) return;
        string key = ServiceKey(svc);
        if (_inspectLoadingKeys.Contains(key) || (!force && _inspectCache.ContainsKey(key))) return;
        string hostId = _host.Id;
        _inspectLoadingKeys.Add(key); _inspectErrors.Remove(key); Render();
        try
        {
            var info = await _policyService.InspectHostServiceAsync(hostId, svc.Name, svc.Manager, svc.Scope);
            if (_host?.Id == hostId) _inspectCache[key] = info;
        }
        catch (Exception ex) { if (_host?.Id == hostId) _inspectErrors[key] = ex.Message; }
        finally { _inspectLoadingKeys.Remove(key); if (_host?.Id == hostId) Render(); }
    }

    private async Task ExecuteLifecycleActionAsync(HostServiceEntry svc, string action, string actionLabel)
    {
        if (_policyService is null || _host is null) return;
        if (action is "stop" or "restart" or "disable")
        {
            if (MessageBox.Show($"确认对主机「{_host.Name}」上的服务「{svc.Name}」执行「{actionLabel}」操作？", "确认服务操作", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        string key = ServiceKey(svc);
        string hostId = _host.Id;
        _busyActionKeys.Add(key); _actionErrors.Remove(key); _privilegePrompts.Remove(key); Render();
        try
        {
            var result = await _policyService.RunHostServiceActionAsync(hostId, svc.Name, svc.Manager, svc.Scope, action);
            if (_host?.Id != hostId) return;
            if (result.RequiresPrivilege) { _privilegePrompts[key] = result; StatusMessage?.Invoke($"服务「{svc.Name}」{actionLabel}需要提权执行"); }
            else if (result.Ok)
            {
                StatusMessage?.Invoke(string.IsNullOrWhiteSpace(result.Message) ? $"已对服务「{svc.Name}」执行{actionLabel}" : result.Message);
                RefreshRequested?.Invoke();
                _ = FetchInspectAsync(svc, force: true);
            }
            else
            {
                string msg = string.IsNullOrWhiteSpace(result.Message) ? $"执行{actionLabel}失败" : result.Message;
                _actionErrors[key] = msg; StatusMessage?.Invoke(msg);
            }
        }
        catch (Exception ex)
        {
            if (_host?.Id == hostId) { _actionErrors[key] = $"操作失败：{ex.Message}"; StatusMessage?.Invoke($"服务「{svc.Name}」{actionLabel}失败：{ex.Message}"); }
        }
        finally { _busyActionKeys.Remove(key); if (_host?.Id == hostId) Render(); }
    }

    private UIElement BuildMetaRow(string label, string value, bool mono, bool copyable)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var k = MakeText(label, 11, "TextTertiaryBrush"); k.Width = 64; k.Margin = new Thickness(0, 2, 0, 0);
        DockPanel.SetDock(k, Dock.Left); dp.Children.Add(k);
        if (copyable)
        {
            var copyBtn = MakeTransparentBtn("", WpfUi.SymbolRegular.Copy16, $"复制{label}");
            copyBtn.Padding = new Thickness(5, 2, 5, 2);
            copyBtn.Click += (_, _) => { Clipboard.SetText(value); StatusMessage?.Invoke($"已复制{label}"); };
            DockPanel.SetDock(copyBtn, Dock.Right); dp.Children.Add(copyBtn);
        }
        var v = MakeText(value, 11.5, "TextPrimaryBrush", mono: mono);
        v.TextWrapping = TextWrapping.Wrap; v.VerticalAlignment = VerticalAlignment.Center;
        dp.Children.Add(v);
        return dp;
    }

    private Border BuildPill(string text, string bgKey, string fgKey, string? dotKey = null, Thickness? margin = null, bool withBorder = false)
    {
        var pill = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2), Margin = margin ?? new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);
        if (withBorder) { pill.BorderThickness = new Thickness(1); pill.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush"); }
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (dotKey is not null)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Margin = new Thickness(0, 0, 4.5, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, dotKey);
            row.Children.Add(dot);
        }
        var tb = MakeText(text, 10.5, fgKey, FontWeights.Medium, tabular: true); tb.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(tb); pill.Child = row;
        return pill;
    }

    private TextBlock MakeText(string text, double size, string fgKey, FontWeight? weight = null, bool mono = false, bool tabular = false)
    {
        var tb = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal };
        if (mono) tb.FontFamily = (FontFamily)FindResource("MonoFont");
        if (tabular) Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        return tb;
    }

    private TextBlock MakeAlignedText(string text, double size, string fgKey, FontWeight weight, Thickness margin, bool tabular = false)
    {
        var tb = MakeText(text, size, fgKey, weight, tabular: tabular);
        tb.Margin = margin; tb.VerticalAlignment = VerticalAlignment.Center;
        return tb;
    }

    private static WpfUi.Button MakeTransparentBtn(string label, WpfUi.SymbolRegular symbol, string? toolTip = null)
    {
        var btn = new WpfUi.Button
        {
            Appearance = WpfUi.ControlAppearance.Transparent, BorderThickness = new Thickness(0),
            Icon = new WpfUi.SymbolIcon(symbol) { FontSize = 12 }, Padding = new Thickness(6, 3, 6, 3),
            FontSize = 11, Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = toolTip
        };
        if (!string.IsNullOrEmpty(label)) btn.Content = label;
        return btn;
    }

    private static Border MakeDivider() { var sep = new Border { Height = 1, Margin = new Thickness(0, 1, 0, 1) }; sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush"); return sep; }

    private static bool IsClickInsideButton(DependencyObject? source)
    {
        for (var cur = source; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is ButtonBase) return true;
        return false;
    }

    private static string StateDotBrushKey(string state) => state switch
    {
        "running" => "StatusOnlineBrush", "starting" or "stopping" => "RingWarnBrush",
        "failed" => "RingDangerBrush", "exited" => "GpuAccentBrush", _ => "TextTertiaryBrush"
    };

    private static bool SupportsReload(string manager) => manager is "systemd" or "systemd_user" or "openrc" or "sysvinit" or "procd";

    private static string FormatInspectStates(ServiceInspectInfoModel info)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.LoadState)) parts.Add(info.LoadState);
        if (!string.IsNullOrWhiteSpace(info.ActiveState)) parts.Add(info.ActiveState);
        string baseStr = string.Join(" / ", parts);
        return string.IsNullOrWhiteSpace(info.SubState) ? baseStr : (string.IsNullOrEmpty(baseStr) ? info.SubState : $"{baseStr} ({info.SubState})");
    }

    private static string FormatManagerLabel(string manager, string scope) => manager switch
    {
        "systemd" => scope == "user" ? "systemd·用户" : "systemd", "systemd_user" => "systemd·用户",
        "launchd" => scope == "system" ? "launchd·系统" : "launchd", "brew" => "Homebrew",
        "openwrt" or "procd" => "OpenWrt", "openrc" => "OpenRC", "sysvinit" or "sysv" => "SysV",
        "windows_service" => "Windows 服务", "windows_startup" => scope == "system" ? "Win 公共启动" : "Win 用户启动",
        "docker" => "Docker", _ => scope == "user" ? $"{manager}(u)" : manager
    };

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "'\\''");

    private static string? GetSuggestedLogCommand(HostServiceEntry svc)
    {
        string safe = EscapeSingleQuotes(svc.Name);
        return svc.Manager switch
        {
            "systemd" => svc.Scope == "user" ? $"journalctl --user -u '{safe}' -n 100 -f --no-pager || systemctl --user status '{safe}' --no-pager" : $"journalctl -u '{safe}' -n 100 -f --no-pager || systemctl status '{safe}' --no-pager",
            "systemd_user" => $"journalctl --user -u '{safe}' -n 100 -f --no-pager || systemctl --user status '{safe}' --no-pager",
            "brew" => $"brew services info '{safe}'",
            "launchd" => $"launchctl list '{safe}' 2>/dev/null || log show --last 15m --predicate 'process CONTAINS[c] \"{svc.Name.Replace("\"", "\\\"")}\"' --style compact | tail -n 80",
            "windows_service" => $"Get-Service -Name '{svc.Name.Replace("'", "''")}' | Format-List *; Get-EventLog -LogName Application -Newest 30 | Where-Object {{ $_.Source -like '*{svc.Name.Replace("'", "''")}*' }}",
            "docker" => $"docker logs --tail 100 -f '{safe}'",
            _ => null
        };
    }

    private static string? GetSuggestedErrorLogCommand(HostServiceEntry svc)
    {
        string safe = EscapeSingleQuotes(svc.Name);
        return svc.Manager switch
        {
            "systemd" => svc.Scope == "user" ? $"journalctl --user -u '{safe}' -p warning..emerg -n 80 --no-pager" : $"journalctl -u '{safe}' -p warning..emerg -n 80 --no-pager",
            "systemd_user" => $"journalctl --user -u '{safe}' -p warning..emerg -n 80 --no-pager",
            "windows_service" => $"Get-EventLog -LogName System,Application -EntryType Error,Warning -Newest 50 | Where-Object {{ $_.Source -like '*{svc.Name.Replace("'", "''")}*' -or $_.Message -like '*{svc.Name.Replace("'", "''")}*' }}",
            _ => null
        };
    }

    private static string BuildFallbackSudoCommand(HostServiceEntry svc, string action)
    {
        string safe = EscapeSingleQuotes(svc.Name);
        string sysAction = action.Replace('_', '-');
        return svc.Manager switch
        {
            "systemd" => $"sudo systemctl {sysAction} '{safe}'", "openrc" => $"sudo rc-service '{safe}' {sysAction}",
            "sysvinit" => $"sudo service '{safe}' {sysAction}", "procd" => $"/etc/init.d/{safe} {sysAction}",
            "launchd" => $"sudo launchctl {sysAction} '{safe}'", _ => $"sudo systemctl {sysAction} '{safe}'"
        };
    }
}
