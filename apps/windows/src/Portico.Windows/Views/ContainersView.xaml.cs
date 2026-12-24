using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class ContainersView : UserControl
{
    private DaemonClient? _client;
    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private readonly HashSet<string> _collapsedHostIds = new();
    private readonly Dictionary<string, ulong> _containerGpuMemoryMb = new(StringComparer.OrdinalIgnoreCase);
    private string _stateFilter = "all";
    private string? _selectedContainerId;
    private string? _lastInspectRawJson;
    private HostItem? _inspectHost;

    public event Action? RefreshHostRequested;
    public event Action<string>? RefreshSingleHostRequested;
    public event Action<string>? ToastRequested;
    public event Action<HostItem, string, string>? OpenContainerTerminalRequested;
    public event Action<HostItem>? OpenHostDetailRequested;
    public event Action<HostItem>? OpenPortForwardRequested;

    public ContainersView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void UpdateData(IReadOnlyList<HostItem> hosts, IReadOnlyDictionary<string, HostSnapshot> snapshots)
    {
        _hosts = hosts.ToList();
        _snapshots = new Dictionary<string, HostSnapshot>(snapshots);

        int totalContainers = 0;
        int runningContainers = 0;
        int dockerHostCount = 0;
        foreach (var h in _hosts)
        {
            if (_snapshots.TryGetValue(h.Id, out var snap) && snap.Containers.Count > 0)
            {
                dockerHostCount++;
                totalContainers += snap.Containers.Count;
                runningContainers += snap.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (_inspectHost is null && !string.IsNullOrWhiteSpace(_selectedContainerId) && !string.IsNullOrWhiteSpace(_lastInspectRawJson))
        {
            _inspectHost = FindHostByContainerId(_selectedContainerId);
            if (_inspectHost is not null && InspectDrawer.Visibility == Visibility.Visible)
                RenderInspectPanel(_lastInspectRawJson);
        }

        TxtHeader.Text = "Docker 容器";
        TxtSub.Text = dockerHostCount > 0
            ? $"跨 {dockerHostCount} 台主机聚合 · 运行中 {runningContainers} / 共 {totalContainers} 个容器"
            : "跨主机 Docker 聚合控制面（支持一键进入 Shell、实时日志与详情检查）";
        RenderList();
    }

    public void UpdateData(HostItem? host, HostSnapshot? snap)
    {
        if (host is null)
        {
            UpdateData(Array.Empty<HostItem>(), new Dictionary<string, HostSnapshot>());
            return;
        }
        var map = new Dictionary<string, HostSnapshot>();
        if (snap is not null) map[host.Id] = snap;
        UpdateData([host], map);
    }

    public void LoadQaInspect(string title, string rawJson)
    {
        TxtInspectTitle.Text = title;
        _lastInspectRawJson = rawJson;
        var parsed = ContainerInspectPanelBuilder.TryParse(rawJson);
        if (parsed is not null)
        {
            if (!string.IsNullOrWhiteSpace(parsed.ContainerId))
                _selectedContainerId = parsed.ContainerId;
            if (parsed.GpuMemoryMb is > 0 && !string.IsNullOrWhiteSpace(parsed.ContainerId))
                _containerGpuMemoryMb[parsed.ContainerId] = parsed.GpuMemoryMb.Value;
        }
        if (_inspectHost is null && !string.IsNullOrWhiteSpace(_selectedContainerId))
            _inspectHost = FindHostByContainerId(_selectedContainerId);

        RenderInspectPanel(rawJson, parsed);
        InspectDrawer.Visibility = Visibility.Visible;
        if (_hosts.Count > 0)
            RenderList();
    }

    public void FilterByHost(string hostName, bool exitedOnly = false)
    {
        if (exitedOnly)
        {
            _stateFilter = "stopped";
            if (RadExited is not null) RadExited.IsChecked = true;
        }
        else
        {
            _stateFilter = "all";
            if (RadAll is not null) RadAll.IsChecked = true;
        }
        if (FilterBox is not null)
            FilterBox.Text = hostName ?? "";
        RenderList();
    }

    public static string BuildDockerExecCommand(string containerName) =>
        $"docker exec -it {ShellSingleQuote(containerName)} sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'";

    public static string BuildDockerLogsCommand(string containerName) =>
        $"docker logs --tail 100 -f {ShellSingleQuote(containerName)}";

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => RenderList();

    private void OnStateFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _stateFilter = tag;
            RenderList();
        }
    }

    private void RenderList()
    {
        ContainersPanel.Children.Clear();
        string q = (FilterBox.Text ?? "").Trim();

        var groups = new List<HostContainerGroup>();
        int rawTotal = 0;

        foreach (var h in _hosts)
        {
            _snapshots.TryGetValue(h.Id, out var snap);
            var list = snap?.Containers ?? [];
            rawTotal += list.Count;
            if (list.Count == 0) continue;

            bool hostMatched = !string.IsNullOrEmpty(q) && (
                h.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Endpoints.Any(e => e.Address.Contains(q, StringComparison.OrdinalIgnoreCase)));

            var filtered = list.Where(c =>
            {
                bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
                if (_stateFilter == "running" && !running) return false;
                if (_stateFilter == "stopped" && running) return false;
                if (string.IsNullOrEmpty(q) || hostMatched) return true;
                return c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Image.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.State.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Status.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Id.Contains(q, StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(x => x.State.Equals("running", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

            if (filtered.Count > 0)
                groups.Add(new HostContainerGroup(h, snap, filtered));
        }

        if (groups.Count == 0)
        {
            ContainersPanel.Children.Add(ContainerRowBuilder.BuildEmptyCard(rawTotal));
            return;
        }

        var rowCallbacks = BuildRowCallbacks();
        foreach (var grp in groups)
        {
            bool collapsed = _collapsedHostIds.Contains(grp.Host.Id);
            ContainersPanel.Children.Add(ContainerRowBuilder.BuildHostGroupSection(
                grp, collapsed, _selectedContainerId, _containerGpuMemoryMb, rowCallbacks));
        }
    }

    private ContainerRowCallbacks BuildRowCallbacks() => new(
        OnToggleHostCollapse: ToggleHostCollapse,
        OnOpenHostDetail: host => OpenHostDetailRequested?.Invoke(host),
        OnRefreshSingleHost: hostId => RefreshSingleHostRequested?.Invoke(hostId),
        OnOpenPortForward: host => OpenPortForwardRequested?.Invoke(host),
        OnOpenShell: OpenContainerShellAsync,
        OnOpenEmbeddedLogs: OpenEmbeddedLogsAsync,
        OnOpenExternalLogs: OpenExternalLogsAsync,
        OnInspect: InspectContainerAsync,
        OnRunAction: RunContainerActionAsync,
        OnCopyText: CopyTextWithToast);

    private void ToggleHostCollapse(string hostId)
    {
        if (!_collapsedHostIds.Add(hostId))
            _collapsedHostIds.Remove(hostId);
        RenderList();
    }

    private void RenderInspectPanel(string rawJson, ContainerInspectInfoModel? parsed = null)
    {
        var inspectCallbacks = new ContainerInspectCallbacks(
            OnCopyText: CopyTextWithToast,
            OnOpenTerminal: (host, cmd, title) => OpenContainerTerminalRequested?.Invoke(host, cmd, title),
            OnOpenPortForward: host => OpenPortForwardRequested?.Invoke(host));

        ContainerInspectPanelBuilder.Populate(InspectContentPanel, rawJson, parsed, _inspectHost, inspectCallbacks);
    }

    private HostItem? FindHostByContainerId(string containerId)
    {
        foreach (var h in _hosts)
        {
            if (_snapshots.TryGetValue(h.Id, out var snap)
                && snap.Containers.Any(c =>
                    string.Equals(c.Id, containerId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Name, containerId, StringComparison.OrdinalIgnoreCase)))
                return h;
        }
        return null;
    }

    private void CopyTextWithToast(string text, string toastMessage)
    {
        Clipboard.SetText(text);
        ToastRequested?.Invoke(toastMessage);
    }

    private static string ShellSingleQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private Task OpenContainerShellAsync(HostItem host, ContainerSummary c)
    {
        OpenContainerTerminalRequested?.Invoke(host, BuildDockerExecCommand(c.Name), $"{c.Name} · shell");
        return Task.CompletedTask;
    }

    private Task OpenEmbeddedLogsAsync(HostItem host, ContainerSummary c)
    {
        OpenContainerTerminalRequested?.Invoke(host, BuildDockerLogsCommand(c.Name), $"{c.Name} · logs");
        return Task.CompletedTask;
    }

    private async Task InspectContainerAsync(HostItem host, ContainerSummary c)
    {
        if (_client is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("docker.inspect", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id
            });
            string raw = res?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
            _inspectHost = host;
            _selectedContainerId = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id;
            TxtInspectTitle.Text = $"容器详情 · {c.Name} ({host.Name})";
            _lastInspectRawJson = raw;

            var parsed = ContainerInspectPanelBuilder.TryParse(raw);
            if (parsed?.GpuMemoryMb is > 0)
            {
                if (!string.IsNullOrWhiteSpace(c.Id)) _containerGpuMemoryMb[c.Id] = parsed.GpuMemoryMb.Value;
                if (!string.IsNullOrWhiteSpace(c.Name)) _containerGpuMemoryMb[c.Name] = parsed.GpuMemoryMb.Value;
            }

            RenderInspectPanel(raw, parsed);
            InspectDrawer.Visibility = Visibility.Visible;
            RenderList();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"获取容器详情失败: {ex.Message}"); }
    }

    private async Task RunContainerActionAsync(HostItem host, ContainerSummary c, string action)
    {
        if (_client is null) return;
        string verbCn = action switch { "start" => "启动", "stop" => "停止", "restart" => "重启", _ => action };
        try
        {
            await _client.CallRawAsync("docker.action", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id,
                ["action"] = action
            });
            ToastRequested?.Invoke($"[{host.Name}] 容器「{c.Name}」已{verbCn}");
            RefreshSingleHostRequested?.Invoke(host.Id);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"容器{verbCn}失败: {ex.Message}"); }
    }

    private async Task OpenExternalLogsAsync(HostItem host, ContainerSummary c)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("host.launch_terminal", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["terminal"] = "windows_terminal",
                ["remote_command"] = BuildDockerLogsCommand(c.Name)
            });
            ToastRequested?.Invoke($"已在外部终端打开 {c.Name} 实时日志");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"打开容器日志失败: {ex.Message}"); }
    }

    private void OnCopyInspectJsonClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastInspectRawJson))
            CopyTextWithToast(_lastInspectRawJson, "已复制容器 Inspect JSON");
    }

    private void OnCloseInspectClick(object sender, RoutedEventArgs e)
    {
        InspectDrawer.Visibility = Visibility.Collapsed;
        _selectedContainerId = null;
        RenderList();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshHostRequested?.Invoke();
}
