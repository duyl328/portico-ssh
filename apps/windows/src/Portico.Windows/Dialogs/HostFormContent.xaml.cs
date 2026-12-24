using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Reusable Fluent 2 form body for adding/editing SSH hosts with multi-endpoint concurrent
/// probing &amp; latency selection, pasted SSH command auto-parsing, ProxyJump, auth selection,
/// hardware/purpose metadata, and AI safety cautions.
/// </summary>
public partial class HostFormContent : UserControl
{
    private readonly DaemonClient _client;
    private readonly HostItem? _existing;
    private readonly HostEndpointListEditor _endpoints;
    private string? _initialVaultSecretId;

    internal Func<string, string, int, Task<EndpointProbeResult>>? ProbeOverrideForTesting { get; set; }
    internal HostEndpointListEditor EndpointEditor => _endpoints;

    public HostFormContent(DaemonClient client, HostItem? existing = null)
    {
        InitializeComponent();
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _existing = existing;
        _endpoints = new HostEndpointListEditor(EndpointsEditorPanel, ApplyParsedSshSpec);

        if (existing is not null)
        {
            NameBox.Text = existing.Name;
            GroupBox.Text = existing.Group ?? string.Empty;
            UserBox.Text = existing.Username;
            WorkDirBox.Text = existing.Profile.WorkDir ?? string.Empty;
            ProxyJumpBox.Text = existing.ProxyJump ?? string.Empty;
            TagsBox.Text = string.Join(", ", existing.Tags);
            PurposeBox.Text = existing.Profile.Purpose ?? string.Empty;
            ArchitectureBox.Text = existing.Profile.Architecture ?? string.Empty;
            HardwareBox.Text = existing.Profile.Hardware ?? string.Empty;
            CautionsBox.Text = string.Join(Environment.NewLine, existing.Profile.Cautions);

            if (existing.Auth is not null)
            {
                SelectAuthMode(existing.Auth.Type);
                if (existing.Auth.Type == "vault_secret")
                    _initialVaultSecretId = existing.Auth.SecretId;
                if (existing.Auth.Type == "external_key_file")
                    ExternalKeyPathBox.Text = existing.Auth.Path ?? string.Empty;
            }

            foreach (var ep in existing.Endpoints.OrderBy(e => e.Priority))
                _endpoints.AddRow(ep.Id, ep.Label, ep.Address, ep.Port, ep.Locked);
        }

        if (_endpoints.Count == 0)
            _endpoints.AddRow(null, "LAN", string.Empty, 22, false);

        UpdateAuthPanels();
    }

    public void FocusPrimaryInput()
    {
        NameBox.Focus();
    }

    public void LoadVaultSecrets(
        IEnumerable<(string Id, string Label, string Kind)> secrets,
        string? selectedSecretId = null)
    {
        VaultSecretCombo.Items.Clear();
        string? targetId = !string.IsNullOrWhiteSpace(selectedSecretId)
            ? selectedSecretId
            : _initialVaultSecretId;

        int matchIdx = -1;
        foreach (var (id, label, kind) in secrets)
        {
            string display = string.IsNullOrWhiteSpace(kind) ? label : $"{label} ({kind})";
            VaultSecretCombo.Items.Add(new ComboBoxItem { Content = display, Tag = id });
            if (!string.IsNullOrWhiteSpace(targetId)
                && string.Equals(id, targetId, StringComparison.OrdinalIgnoreCase))
            {
                matchIdx = VaultSecretCombo.Items.Count - 1;
            }
        }

        if (matchIdx >= 0) VaultSecretCombo.SelectedIndex = matchIdx;
        else if (VaultSecretCombo.Items.Count > 0) VaultSecretCombo.SelectedIndex = 0;
    }

    public async Task LoadVaultSecretsAsync()
    {
        try
        {
            var items = await _client.CallAsync<List<System.Text.Json.Nodes.JsonObject>>("vault.list");
            var secrets = items.Select(it =>
            {
                string id = it["id"]?.GetValue<string>() ?? string.Empty;
                string label = it["label"]?.GetValue<string>() ?? id;
                string kind = it["kind"]?.GetValue<string>() ?? string.Empty;
                return (id, label, kind);
            });
            LoadVaultSecrets(secrets);
        }
        catch { }
    }

    public async Task<EndpointProbeBatchSummary?> RunEndpointProbeAsync()
    {
        BtnTestEndpoints.IsEnabled = false;
        BtnApplyFastestOrder.Visibility = Visibility.Collapsed;
        TxtProbeResult.Text = $"正在并发探测 {_endpoints.Count} 个入口的 TCP 与 SSH Banner…";
        ProbeResultBanner.Visibility = Visibility.Visible;
        try
        {
            var summary = await _endpoints.ProbeAllAsync(ProbeOverrideForTesting);
            if (summary is null)
            {
                TxtProbeResult.Text = "请先填写至少一个入口地址后再测试。";
                return null;
            }

            TxtProbeResult.Text = summary.SummaryText;
            BtnApplyFastestOrder.Visibility = summary.CanOptimizeOrder
                ? Visibility.Visible
                : Visibility.Collapsed;
            return summary;
        }
        finally
        {
            BtnTestEndpoints.IsEnabled = true;
        }
    }

    public bool ApplyOptimalEndpointOrder()
    {
        bool reordered = _endpoints.ApplyOptimalEndpointOrder();
        BtnApplyFastestOrder.Visibility = Visibility.Collapsed;
        if (reordered)
        {
            TxtProbeResult.Text = $"{TxtProbeResult.Text}\n  已按并发测速结果完成择优排序（锁定入口保持优先）。";
            ProbeResultBanner.Visibility = Visibility.Visible;
        }
        return reordered;
    }

    public bool TryValidate(out string? errorMessage)
    {
        return TryBuildSaveRequest(out _, out errorMessage);
    }

    public async Task<bool> SaveAsync()
    {
        if (!TryBuildSaveRequest(out var req, out string? error) || req is null)
        {
            ShowValidation(error);
            return false;
        }

        ShowValidation(null);
        try
        {
            if (_existing is not null)
            {
                await _client.CallRawAsync("host.update", new Dictionary<string, object?>
                {
                    ["host"] = _existing.Id,
                    ["name"] = req.Name,
                    ["group"] = req.Group,
                    ["username"] = req.Username,
                    ["tags"] = req.Tags,
                    ["endpoints"] = req.Endpoints,
                    ["proxy_jump"] = req.ProxyJump,
                    ["auth"] = req.Auth
                });
                await _client.CallRawAsync("host.update_profile", new Dictionary<string, object?>
                {
                    ["host"] = _existing.Id,
                    ["purpose"] = req.Purpose,
                    ["architecture"] = req.Architecture,
                    ["hardware"] = req.Hardware,
                    ["work_dir"] = req.WorkDir,
                    ["cautions"] = req.Cautions
                });
            }
            else
            {
                await _client.CallRawAsync("host.add", new Dictionary<string, object?>
                {
                    ["name"] = req.Name,
                    ["group"] = req.Group,
                    ["username"] = req.Username,
                    ["tags"] = req.Tags,
                    ["endpoints"] = req.Endpoints,
                    ["proxy_jump"] = req.ProxyJump,
                    ["auth"] = req.Auth,
                    ["profile"] = new Dictionary<string, object?>
                    {
                        ["purpose"] = req.Purpose,
                        ["architecture"] = req.Architecture,
                        ["hardware"] = req.Hardware,
                        ["work_dir"] = req.WorkDir,
                        ["cautions"] = req.Cautions
                    }
                });
            }
            return true;
        }
        catch (Exception ex)
        {
            ShowValidation(ex.Message);
            return false;
        }
    }

    private sealed record HostSaveRequest(
        string Name,
        string? Group,
        string Username,
        List<string> Tags,
        List<Dictionary<string, object?>> Endpoints,
        string? ProxyJump,
        Dictionary<string, object?> Auth,
        string? Purpose,
        string? Architecture,
        string? Hardware,
        string? WorkDir,
        List<string> Cautions);

    private bool TryBuildSaveRequest(out HostSaveRequest? request, out string? errorMessage)
    {
        request = null;
        string name = NameBox.Text.Trim();
        string user = UserBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(user))
        {
            errorMessage = "主机名称和用户名不能为空。";
            ShowValidation(errorMessage);
            return false;
        }

        if (!_endpoints.TryCollectRpcEndpoints(out var endpoints, out string? epError))
        {
            errorMessage = epError;
            ShowValidation(errorMessage);
            return false;
        }

        string authMode = CurrentAuthMode();
        Dictionary<string, object?> authObj = authMode switch
        {
            "vault_secret" => new()
            {
                ["type"] = "vault_secret",
                ["secret_id"] = (VaultSecretCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty
            },
            "external_key_file" => new()
            {
                ["type"] = "external_key_file",
                ["path"] = ExternalKeyPathBox.Text.Trim()
            },
            _ => new() { ["type"] = "agent_or_default" }
        };

        if (authMode == "vault_secret" && string.IsNullOrWhiteSpace(authObj["secret_id"]?.ToString()))
        {
            errorMessage = "请选择一个密钥库凭证，或改用自动匹配模式。";
            ShowValidation(errorMessage);
            return false;
        }
        if (authMode == "external_key_file" && string.IsNullOrWhiteSpace(authObj["path"]?.ToString()))
        {
            errorMessage = "请填写或选择本地私钥文件路径。";
            ShowValidation(errorMessage);
            return false;
        }

        var tags = TagsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var cautions = CautionsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string? group = string.IsNullOrWhiteSpace(GroupBox.Text) ? null : GroupBox.Text.Trim();
        string? purpose = string.IsNullOrWhiteSpace(PurposeBox.Text) ? null : PurposeBox.Text.Trim();
        string? architecture = string.IsNullOrWhiteSpace(ArchitectureBox.Text) ? null : ArchitectureBox.Text.Trim();
        string? hardware = string.IsNullOrWhiteSpace(HardwareBox.Text) ? null : HardwareBox.Text.Trim();
        string? workDir = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? null : WorkDirBox.Text.Trim();
        string? proxyJump = string.IsNullOrWhiteSpace(ProxyJumpBox.Text) ? null : ProxyJumpBox.Text.Trim();

        errorMessage = null;
        request = new HostSaveRequest(name, group, user, tags, endpoints, proxyJump, authObj, purpose, architecture, hardware, workDir, cautions);
        return true;
    }

    private void ApplyParsedSshSpec(ParsedSshSpec parsed)
    {
        if (!string.IsNullOrEmpty(parsed.Username))
            UserBox.Text = parsed.Username;
        if (!string.IsNullOrEmpty(parsed.ProxyJump))
            ProxyJumpBox.Text = parsed.ProxyJump;
        if (string.IsNullOrWhiteSpace(NameBox.Text))
            NameBox.Text = parsed.Host;
    }

    private void SelectAuthMode(string mode)
    {
        for (int i = 0; i < AuthModeCombo.Items.Count; i++)
        {
            if (AuthModeCombo.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
            {
                AuthModeCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private string CurrentAuthMode() =>
        (AuthModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "agent_or_default";

    private void UpdateAuthPanels()
    {
        if (!IsInitialized || AuthVaultPanel is null || AuthKeyFilePanel is null) return;
        string mode = CurrentAuthMode();
        AuthVaultPanel.Visibility = mode == "vault_secret" ? Visibility.Visible : Visibility.Collapsed;
        AuthKeyFilePanel.Visibility = mode == "external_key_file" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowValidation(string? msg)
    {
        bool open = !string.IsNullOrWhiteSpace(msg);
        ValidationInfoBar.Message = msg ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAuthModeChanged(object sender, SelectionChangedEventArgs e) => UpdateAuthPanels();

    private void OnBrowseKeyFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 SSH 私钥文件",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
        };
        if (dlg.ShowDialog() == true)
            ExternalKeyPathBox.Text = dlg.FileName;
    }

    private void OnAddEndpointRowClick(object sender, RoutedEventArgs e) => _endpoints.AddDefaultNextRow();

    private async void OnTestEndpointsClick(object sender, RoutedEventArgs e) => await RunEndpointProbeAsync();

    private void OnApplyFastestOrderClick(object sender, RoutedEventArgs e) => ApplyOptimalEndpointOrder();
}
