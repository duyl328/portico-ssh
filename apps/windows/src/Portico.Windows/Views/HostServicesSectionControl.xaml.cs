using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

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
    private readonly HostServiceRowCallbacks _rowCallbacks;

    public event Action? RefreshRequested;
    public event Action<string, string>? OpenTerminalCommandRequested;
    public event Action<string>? StatusMessage;

    public HostServicesSectionControl()
    {
        InitializeComponent();
        _rowCallbacks = new HostServiceRowCallbacks(
            GetServiceKey: ServiceKey,
            FormatManagerLabel: FormatManagerLabel,
            GetSuggestedLogCommand: GetSuggestedLogCommand,
            GetSuggestedErrorLogCommand: GetSuggestedErrorLogCommand,
            BuildFallbackSudoCommand: BuildFallbackSudoCommand,
            SupportsReload: SupportsReload,
            OnToggleExpand: ToggleExpand,
            OnRefreshInspect: svc => _ = FetchInspectAsync(svc, force: true),
            OnLifecycleAction: (svc, action, label) => _ = ExecuteLifecycleActionAsync(svc, action, label),
            OnOpenTerminalCommand: cmd => { if (_host is not null) OpenTerminalCommandRequested?.Invoke(_host.Id, cmd); },
            OnDismissPrivilegePrompt: key => { _privilegePrompts.Remove(key); Render(); },
            OnToggleUnitFileExpanded: key => { if (!_unitFileExpandedKeys.Add(key)) _unitFileExpandedKeys.Remove(key); Render(); },
            OnStatusMessage: msg => StatusMessage?.Invoke(msg));
    }

    public void Initialize(SecurityPolicyService policyService) => _policyService = policyService;

    public void SetHost(HostItem host)
    {
        bool changed = _host is null || !string.Equals(_host.Id, host.Id, StringComparison.Ordinal);
        _host = host;
        if (changed)
        {
            _report = null;
            _error = null;
            _loading = false;
            _expandedServiceKey = null;
            _inspectCache.Clear();
            _inspectLoadingKeys.Clear();
            _inspectErrors.Clear();
            _busyActionKeys.Clear();
            _privilegePrompts.Clear();
            _actionErrors.Clear();
            _unitFileExpandedKeys.Clear();
            if (SearchBox is not null) SearchBox.Text = "";
        }
        Render();
    }

    public void SetReport(HostServicesReport? report, string? error = null, bool loading = false)
    {
        bool reportChanged = !ReferenceEquals(report, _report) &&
            (report is null || _report is null || !string.Equals(report.SampledAt, _report.SampledAt, StringComparison.Ordinal));
        _report = report;
        _error = error;
        _loading = loading;
        if (reportChanged)
        {
            _inspectCache.Clear();
            _inspectErrors.Clear();
        }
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
            SetInfoBarOpen(AlertInfoBar, false);
            TxtWarningNote.Visibility = Visibility.Collapsed;

            if (!string.IsNullOrWhiteSpace(_error))
            {
                ErrorInfoBar.Message = _error!;
                SetInfoBarOpen(ErrorInfoBar, true);
                return;
            }

            SetInfoBarOpen(ErrorInfoBar, false);
            string msg = _loading
                ? "正在检测主机运行服务与开机自启动列表…"
                : "点击右上角「检测服务」拉取正在启动/运行的服务及自启动列表。";
            var emptyCard = new Card
            {
                Padding = new Thickness(14, 12, 14, 12),
                Content = FleetUiPrimitives.CreateCaptionText(msg, muted: true)
            };
            emptyCard.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
            ServicesListPanel.Children.Add(emptyCard);
            return;
        }

        SetInfoBarOpen(ErrorInfoBar, false);
        foreach (var mgr in _report.Managers.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ManagersPanel.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                FormatManagerLabel(mgr, "system"),
                "SubtleFillColorSecondaryBrush",
                "TextFillColorSecondaryBrush"));
        }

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
            string emptyMsg = !string.IsNullOrWhiteSpace(SearchBox?.Text)
                ? $"未找到匹配「{SearchBox.Text.Trim()}」的服务"
                : mode == "starting"
                    ? $"当前没有正在启动或失败的服务（共检测 {s.Total} 项）"
                    : "无匹配服务，可切换筛选页签或勾选「含系统」。";
            var emptyCard = new Card
            {
                Padding = new Thickness(14, 12, 14, 12),
                Content = FleetUiPrimitives.CreateCaptionText(emptyMsg, muted: true)
            };
            emptyCard.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
            ServicesListPanel.Children.Add(emptyCard);
            return;
        }

        var visibleItems = filtered.Take(_visibleLimit).ToList();
        foreach (var svc in visibleItems)
        {
            string key = ServiceKey(svc);
            _inspectCache.TryGetValue(key, out var inspectInfo);
            _inspectErrors.TryGetValue(key, out var inspectErr);
            _privilegePrompts.TryGetValue(key, out var privPrompt);
            _actionErrors.TryGetValue(key, out var actionErr);

            var drawerState = new HostServiceDrawerState(
                IsExpanded: string.Equals(_expandedServiceKey, key, StringComparison.Ordinal),
                InspectInfo: inspectInfo,
                IsInspecting: _inspectLoadingKeys.Contains(key),
                InspectError: inspectErr,
                IsBusy: _busyActionKeys.Contains(key),
                PrivilegePrompt: privPrompt,
                ActionError: actionErr,
                IsUnitFileExpanded: _unitFileExpandedKeys.Contains(key));

            ServicesListPanel.Children.Add(HostServicesRowBuilder.BuildServiceRowContainer(svc, drawerState, _rowCallbacks));
        }

        if (filtered.Count > visibleItems.Count)
        {
            int remaining = filtered.Count - visibleItems.Count;
            var moreRow = new DockPanel { Margin = new Thickness(2, 6, 2, 2) };
            var btnMore = new UiButton
            {
                Content = $"加载更多（剩余 {remaining} 项）",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 12
            };
            btnMore.Click += (_, _) => { _visibleLimit += 40; Render(); };
            DockPanel.SetDock(btnMore, Dock.Right);
            moreRow.Children.Add(btnMore);

            var more = FleetUiPrimitives.CreateCaptionText(
                $"已显示前 {visibleItems.Count} / {filtered.Count} 项（可输入关键词快速筛选）",
                mono: true,
                muted: true);
            moreRow.Children.Add(more);
            ServicesListPanel.Children.Add(moreRow);
        }
    }

    private void RenderAlerts(HostServicesSummary s)
    {
        if (s.Starting > 0 || s.Failed > 0 || s.AutoStartInactive > 0)
        {
            var parts = new List<string>();
            if (s.Failed > 0) parts.Add($"{s.Failed} 个服务启动失败");
            if (s.Starting > 0) parts.Add($"{s.Starting} 个服务正在启动");
            if (s.AutoStartInactive > 0) parts.Add($"{s.AutoStartInactive} 个自启动服务当前未运行");

            AlertInfoBar.Severity = s.Failed > 0 ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
            AlertInfoBar.Title = s.Failed > 0 ? "存在异常服务" : "服务状态提醒";
            AlertInfoBar.Message = string.Join(" · ", parts);
            BtnJumpStarting.Visibility = CurrentMode() != "starting" && (s.Starting > 0 || s.Failed > 0)
                ? Visibility.Visible
                : Visibility.Collapsed;
            SetInfoBarOpen(AlertInfoBar, true);
        }
        else
        {
            SetInfoBarOpen(AlertInfoBar, false);
        }

        string? firstWarn = _report?.Warnings.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w));
        TxtWarningNote.Text = firstWarn ?? "";
        TxtWarningNote.Visibility = string.IsNullOrWhiteSpace(firstWarn) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void SetInfoBarOpen(InfoBar bar, bool open)
    {
        bar.IsOpen = open;
        bar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleExpand(HostServiceEntry svc)
    {
        string key = ServiceKey(svc);
        if (string.Equals(_expandedServiceKey, key, StringComparison.Ordinal))
        {
            _expandedServiceKey = null;
            Render();
            return;
        }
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
        _inspectLoadingKeys.Add(key);
        _inspectErrors.Remove(key);
        Render();
        try
        {
            var info = await _policyService.InspectHostServiceAsync(hostId, svc.Name, svc.Manager, svc.Scope);
            if (_host?.Id == hostId) _inspectCache[key] = info;
        }
        catch (Exception ex)
        {
            if (_host?.Id == hostId) _inspectErrors[key] = ex.Message;
        }
        finally
        {
            _inspectLoadingKeys.Remove(key);
            if (_host?.Id == hostId) Render();
        }
    }

    private async Task ExecuteLifecycleActionAsync(HostServiceEntry svc, string action, string actionLabel)
    {
        if (_policyService is null || _host is null) return;
        if (action is "stop" or "restart" or "disable")
        {
            if (System.Windows.MessageBox.Show(
                    $"确认对主机「{_host.Name}」上的服务「{svc.Name}」执行「{actionLabel}」操作？",
                    "确认服务操作",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
                return;
        }

        string key = ServiceKey(svc);
        string hostId = _host.Id;
        _busyActionKeys.Add(key);
        _actionErrors.Remove(key);
        _privilegePrompts.Remove(key);
        Render();
        try
        {
            var result = await _policyService.RunHostServiceActionAsync(hostId, svc.Name, svc.Manager, svc.Scope, action);
            if (_host?.Id != hostId) return;
            if (result.RequiresPrivilege)
            {
                _privilegePrompts[key] = result;
                _expandedServiceKey = key;
                StatusMessage?.Invoke($"服务「{svc.Name}」{actionLabel}需要提权执行");
            }
            else if (result.Ok)
            {
                StatusMessage?.Invoke(string.IsNullOrWhiteSpace(result.Message) ? $"已对服务「{svc.Name}」执行{actionLabel}" : result.Message);
                RefreshRequested?.Invoke();
                _ = FetchInspectAsync(svc, force: true);
            }
            else
            {
                string msg = string.IsNullOrWhiteSpace(result.Message) ? $"执行{actionLabel}失败" : result.Message;
                _actionErrors[key] = msg;
                _expandedServiceKey = key;
                StatusMessage?.Invoke(msg);
            }
        }
        catch (Exception ex)
        {
            if (_host?.Id == hostId)
            {
                _actionErrors[key] = $"操作失败：{ex.Message}";
                _expandedServiceKey = key;
                StatusMessage?.Invoke($"服务「{svc.Name}」{actionLabel}失败：{ex.Message}");
            }
        }
        finally
        {
            _busyActionKeys.Remove(key);
            if (_host?.Id == hostId) Render();
        }
    }

    private static bool SupportsReload(string manager) => manager is "systemd" or "systemd_user" or "openrc" or "sysvinit" or "procd";

    private static string FormatManagerLabel(string manager, string scope) => manager switch
    {
        "systemd" => scope == "user" ? "systemd·用户" : "systemd",
        "systemd_user" => "systemd·用户",
        "launchd" => scope == "system" ? "launchd·系统" : "launchd",
        "brew" => "Homebrew",
        "openwrt" or "procd" => "OpenWrt",
        "openrc" => "OpenRC",
        "sysvinit" or "sysv" => "SysV",
        "windows_service" => "Windows 服务",
        "windows_startup" => scope == "system" ? "Win 公共启动" : "Win 用户启动",
        "docker" => "Docker",
        _ => scope == "user" ? $"{manager}(u)" : manager
    };

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "'\\''");

    private static string? GetSuggestedLogCommand(HostServiceEntry svc)
    {
        string safe = EscapeSingleQuotes(svc.Name);
        return svc.Manager switch
        {
            "systemd" => svc.Scope == "user"
                ? $"journalctl --user -u '{safe}' -n 100 -f --no-pager || systemctl --user status '{safe}' --no-pager"
                : $"journalctl -u '{safe}' -n 100 -f --no-pager || systemctl status '{safe}' --no-pager",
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
            "systemd" => svc.Scope == "user"
                ? $"journalctl --user -u '{safe}' -p warning..emerg -n 80 --no-pager"
                : $"journalctl -u '{safe}' -p warning..emerg -n 80 --no-pager",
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
            "systemd" => $"sudo systemctl {sysAction} '{safe}'",
            "openrc" => $"sudo rc-service '{safe}' {sysAction}",
            "sysvinit" => $"sudo service '{safe}' {sysAction}",
            "procd" => $"/etc/init.d/{safe} {sysAction}",
            "launchd" => $"sudo launchctl {sysAction} '{safe}'",
            _ => $"sudo systemctl {sysAction} '{safe}'"
        };
    }
}
