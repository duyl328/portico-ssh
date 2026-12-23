using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Microsoft.Win32;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class HostFormDialog : WpfUi.FluentWindow
{
    private sealed class EndpointRow
    {
        public string? Id { get; init; }
        public required WpfUi.TextBox LabelBox { get; init; }
        public required WpfUi.TextBox AddressBox { get; init; }
        public required WpfUi.TextBox PortBox { get; init; }
        public required WpfUi.Button LockButton { get; init; }
        public required Grid Container { get; init; }
        public bool Locked { get; set; }
    }

    private readonly DaemonClient _client;
    private readonly HostItem? _existing;
    private readonly List<EndpointRow> _endpointRows = new();
    private bool _parsingQuickSsh;
    private string? _initialVaultSecretId;

    public HostFormDialog(DaemonClient client, HostItem? existing = null)
    {
        InitializeComponent();
        _client = client;
        _existing = existing;
        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await LoadVaultSecretsAsync();
        };

        if (existing is not null)
        {
            DlgTitleBar.Title = $"编辑主机 · {existing.Name}";
            NameBox.Text = existing.Name;
            GroupBox.Text = existing.Group ?? "";
            UserBox.Text = existing.Username;
            WorkDirBox.Text = existing.Profile.WorkDir ?? "";
            ProxyJumpBox.Text = existing.ProxyJump ?? "";
            TagsBox.Text = string.Join(", ", existing.Tags);
            PurposeBox.Text = existing.Profile.Purpose ?? "";
            ArchitectureBox.Text = existing.Profile.Architecture ?? "";
            HardwareBox.Text = existing.Profile.Hardware ?? "";
            CautionsBox.Text = string.Join(Environment.NewLine, existing.Profile.Cautions);

            if (existing.Auth is not null)
            {
                SelectAuthMode(existing.Auth.Type);
                if (existing.Auth.Type == "vault_secret") _initialVaultSecretId = existing.Auth.SecretId;
                if (existing.Auth.Type == "external_key_file") ExternalKeyPathBox.Text = existing.Auth.Path ?? "";
            }

            foreach (var ep in existing.Endpoints.OrderBy(e => e.Priority))
                AddEndpointRow(ep.Id, ep.Label, ep.Address, ep.Port, ep.Locked);
        }

        if (_endpointRows.Count == 0)
            AddEndpointRow(null, "LAN", "", 22, false);
        UpdateAuthPanels();
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void SelectAuthMode(string mode)
    {
        for (int i = 0; i < AuthModeCombo.Items.Count; i++)
        {
            if (AuthModeCombo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
            {
                AuthModeCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private string CurrentAuthMode() => (AuthModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "agent_or_default";

    private void UpdateAuthPanels()
    {
        if (!IsInitialized || AuthVaultPanel is null || AuthKeyFilePanel is null) return;
        string mode = CurrentAuthMode();
        AuthVaultPanel.Visibility = mode == "vault_secret" ? Visibility.Visible : Visibility.Collapsed;
        AuthKeyFilePanel.Visibility = mode == "external_key_file" ? Visibility.Visible : Visibility.Collapsed;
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

    private async Task LoadVaultSecretsAsync()
    {
        try
        {
            var items = await _client.CallAsync<List<System.Text.Json.Nodes.JsonObject>>("vault.list");
            VaultSecretCombo.Items.Clear();
            int matchIdx = -1;
            foreach (var it in items)
            {
                string id = it["id"]?.GetValue<string>() ?? "";
                string label = it["label"]?.GetValue<string>() ?? id;
                string kind = it["kind"]?.GetValue<string>() ?? "";
                VaultSecretCombo.Items.Add(new ComboBoxItem { Content = $"{label} ({kind})", Tag = id });
                if (!string.IsNullOrWhiteSpace(_initialVaultSecretId) && string.Equals(id, _initialVaultSecretId, StringComparison.OrdinalIgnoreCase))
                    matchIdx = VaultSecretCombo.Items.Count - 1;
            }
            if (matchIdx >= 0) VaultSecretCombo.SelectedIndex = matchIdx;
            else if (VaultSecretCombo.Items.Count > 0) VaultSecretCombo.SelectedIndex = 0;
        }
        catch { }
    }

    private void AddEndpointRow(string? id, string label, string address, int port, bool locked)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lblBox = new WpfUi.TextBox
        {
            Text = label,
            PlaceholderText = "标签",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "标签（如 LAN / Tailscale / 公网）"
        };
        var addrBox = new WpfUi.TextBox
        {
            Text = address,
            PlaceholderText = "IP 或域名",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "IP、域名或粘贴 ssh user@host -p 2222"
        };
        Typography.SetNumeralAlignment(addrBox, FontNumeralAlignment.Tabular);
        var portBox = new WpfUi.TextBox
        {
            Text = port.ToString(),
            PlaceholderText = "22",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "SSH 端口"
        };
        Typography.SetNumeralAlignment(portBox, FontNumeralAlignment.Tabular);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnUp = new WpfUi.Button
        {
            Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.ArrowUp16),
            Appearance = WpfUi.ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "提高优先级"
        };
        btnUp.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");

        var btnDown = new WpfUi.Button
        {
            Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.ArrowDown16),
            Appearance = WpfUi.ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "降低优先级"
        };
        btnDown.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");

        var btnLock = new WpfUi.Button
        {
            Content = locked ? "已锁" : "自动",
            Appearance = locked ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Secondary,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 11.5,
            Height = 30,
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "锁定优先走此入口"
        };

        var btnDel = new WpfUi.Button
        {
            Icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.Dismiss16),
            Appearance = WpfUi.ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            ToolTip = "移除入口"
        };
        btnDel.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");

        actions.Children.Add(btnUp);
        actions.Children.Add(btnDown);
        actions.Children.Add(btnLock);
        actions.Children.Add(btnDel);

        var row = new EndpointRow { Id = id, LabelBox = lblBox, AddressBox = addrBox, PortBox = portBox, LockButton = btnLock, Container = grid, Locked = locked };
        addrBox.TextChanged += (_, _) => TryParseQuickSsh(row);

        Grid.SetColumn(lblBox, 0);
        Grid.SetColumn(addrBox, 2);
        Grid.SetColumn(portBox, 4);
        Grid.SetColumn(actions, 6);
        grid.Children.Add(lblBox);
        grid.Children.Add(addrBox);
        grid.Children.Add(portBox);
        grid.Children.Add(actions);

        btnUp.Click += (_, _) => MoveEndpointRow(row, -1);
        btnDown.Click += (_, _) => MoveEndpointRow(row, +1);
        btnLock.Click += (_, _) =>
        {
            bool next = !row.Locked;
            foreach (var r in _endpointRows)
            {
                r.Locked = false;
                r.LockButton.Content = "自动";
                r.LockButton.Appearance = WpfUi.ControlAppearance.Secondary;
            }
            row.Locked = next;
            row.LockButton.Content = next ? "已锁" : "自动";
            row.LockButton.Appearance = next ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Secondary;
        };
        btnDel.Click += (_, _) =>
        {
            if (_endpointRows.Count <= 1) return;
            _endpointRows.Remove(row);
            EndpointsEditorPanel.Children.Remove(grid);
        };

        _endpointRows.Add(row);
        EndpointsEditorPanel.Children.Add(grid);
    }

    private void MoveEndpointRow(EndpointRow row, int delta)
    {
        int idx = _endpointRows.IndexOf(row);
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= _endpointRows.Count) return;
        _endpointRows.RemoveAt(idx);
        _endpointRows.Insert(next, row);
        EndpointsEditorPanel.Children.Clear();
        foreach (var r in _endpointRows)
            EndpointsEditorPanel.Children.Add(r.Container);
    }

    private async void OnTestEndpointsClick(object sender, RoutedEventArgs e)
    {
        var targets = _endpointRows
            .Select((r, i) => (
                Label: string.IsNullOrWhiteSpace(r.LabelBox.Text) ? $"EP-{i + 1}" : r.LabelBox.Text.Trim(),
                Address: r.AddressBox.Text.Trim(),
                Port: int.TryParse(r.PortBox.Text.Trim(), out int p) ? p : 22))
            .Where(t => !string.IsNullOrWhiteSpace(t.Address))
            .ToList();

        if (targets.Count == 0)
        {
            TxtProbeResult.Text = "请先填写至少一个入口地址后再测试。";
            TxtProbeResult.Visibility = Visibility.Visible;
            return;
        }

        BtnTestEndpoints.IsEnabled = false;
        TxtProbeResult.Text = $"正在并发探测 {targets.Count} 个入口的 TCP 与 SSH Banner…";
        TxtProbeResult.Visibility = Visibility.Visible;
        try
        {
            var results = await Task.WhenAll(targets.Select(t => ProbeTcpBannerAsync(t.Label, t.Address, t.Port)));
            int ok = results.Count(r => r.Reachable);
            TxtProbeResult.Text = $"探测完成：{ok}/{results.Length} 可达\n" + string.Join("\n", results.Select(r => r.Summary));
        }
        finally
        {
            BtnTestEndpoints.IsEnabled = true;
        }
    }

    private static async Task<(bool Reachable, string Summary)> ProbeTcpBannerAsync(string label, string host, int port)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200));
            await tcp.ConnectAsync(host, port, cts.Token);
            long ms = sw.ElapsedMilliseconds;
            string banner = "";
            try
            {
                using var stream = tcp.GetStream();
                var buf = new byte[128];
                using var readCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                int n = await stream.ReadAsync(buf, readCts.Token);
                if (n > 0) banner = Encoding.ASCII.GetString(buf, 0, n).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            }
            catch { }
            return (true, $"  [OK] {label} ({host}:{port}) · {ms}ms{(string.IsNullOrEmpty(banner) ? "" : $" · {banner}")}");
        }
        catch (Exception ex)
        {
            return (false, $"  [失败] {label} ({host}:{port}) · {ex.Message}");
        }
    }

    private void TryParseQuickSsh(EndpointRow row)
    {
        if (_parsingQuickSsh) return;
        string raw = row.AddressBox.Text;
        if (string.IsNullOrWhiteSpace(raw)) return;
        bool singleColonHostPort = raw.Count(c => c == ':') == 1
            && raw.Split(':') is [var left, var right]
            && !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && right.All(char.IsDigit);
        if (!raw.Contains(' ') && !raw.Contains('@') && !raw.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) && !singleColonHostPort)
            return;

        string trimmed = raw.Trim().Replace("ssh://", "", StringComparison.OrdinalIgnoreCase);
        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? parsedPort = null;
        string? parsedUser = null;
        string? parsedHost = null;
        string? parsedJump = null;

        int idx = 0;
        while (idx < tokens.Length)
        {
            string tok = tokens[idx];
            if (tok == "-p" && idx + 1 < tokens.Length)
            {
                parsedPort = tokens[idx + 1];
                idx += 2;
                continue;
            }
            if (tok.StartsWith("-p", StringComparison.Ordinal) && tok.Length > 2 && tok[2..].All(char.IsDigit))
            {
                parsedPort = tok[2..];
                idx++;
                continue;
            }
            if (tok == "-J" && idx + 1 < tokens.Length)
            {
                parsedJump = tokens[idx + 1];
                idx += 2;
                continue;
            }
            if (tok == "-i" && idx + 1 < tokens.Length)
            {
                idx += 2;
                continue;
            }
            if (!tok.StartsWith('-') && !tok.Equals("ssh", StringComparison.OrdinalIgnoreCase))
            {
                string hostPart = tok;
                int at = tok.IndexOf('@');
                if (at > 0 && at < tok.Length - 1)
                {
                    parsedUser = tok[..at];
                    hostPart = tok[(at + 1)..];
                }
                if (hostPart.Count(c => c == ':') == 1)
                {
                    var hp = hostPart.Split(':', 2);
                    if (hp.Length == 2 && !string.IsNullOrEmpty(hp[1]) && hp[1].All(char.IsDigit))
                    {
                        hostPart = hp[0];
                        parsedPort = hp[1];
                    }
                }
                parsedHost = hostPart;
            }
            idx++;
        }

        if (parsedHost is null) return;
        _parsingQuickSsh = true;
        try
        {
            row.AddressBox.Text = parsedHost;
            if (!string.IsNullOrEmpty(parsedPort) && int.TryParse(parsedPort, out int p) && p is >= 1 and <= 65535)
                row.PortBox.Text = p.ToString();
            if (!string.IsNullOrEmpty(parsedUser))
                UserBox.Text = parsedUser;
            if (!string.IsNullOrEmpty(parsedJump))
                ProxyJumpBox.Text = parsedJump;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
                NameBox.Text = parsedHost;
        }
        finally
        {
            _parsingQuickSsh = false;
        }
    }

    private void OnAddEndpointRowClick(object sender, RoutedEventArgs e)
    {
        string defaultLbl = _endpointRows.Count == 1 ? "Tailscale" : "Public";
        AddEndpointRow(null, defaultLbl, "", 22, false);
    }

    private void ShowValidation(string? msg)
    {
        ValidationInfoBar.Message = msg ?? "";
        ValidationInfoBar.IsOpen = !string.IsNullOrWhiteSpace(msg);
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        string user = UserBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(user))
        {
            ShowValidation("主机名称和用户名不能为空。");
            return;
        }

        var endpoints = new List<Dictionary<string, object?>>();
        for (int i = 0; i < _endpointRows.Count; i++)
        {
            var r = _endpointRows[i];
            string addr = r.AddressBox.Text.Trim();
            if (string.IsNullOrEmpty(addr)) continue;
            if (!int.TryParse(r.PortBox.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                ShowValidation($"入口 #{i + 1}：端口必须在 1–65535 之间。");
                return;
            }
            var ep = new Dictionary<string, object?>
            {
                ["label"] = string.IsNullOrWhiteSpace(r.LabelBox.Text) ? $"EP-{i + 1}" : r.LabelBox.Text.Trim(),
                ["address"] = addr,
                ["port"] = port,
                ["priority"] = i,
                ["locked"] = r.Locked
            };
            if (!string.IsNullOrWhiteSpace(r.Id)) ep["id"] = r.Id;
            endpoints.Add(ep);
        }

        if (endpoints.Count == 0)
        {
            ShowValidation("至少需要填写一个有效的网络入口地址。");
            return;
        }

        var tags = TagsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var cautions = CautionsBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string? purpose = string.IsNullOrWhiteSpace(PurposeBox.Text) ? null : PurposeBox.Text.Trim();
        string? architecture = string.IsNullOrWhiteSpace(ArchitectureBox.Text) ? null : ArchitectureBox.Text.Trim();
        string? hardware = string.IsNullOrWhiteSpace(HardwareBox.Text) ? null : HardwareBox.Text.Trim();
        string? workDir = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? null : WorkDirBox.Text.Trim();
        string? proxyJump = string.IsNullOrWhiteSpace(ProxyJumpBox.Text) ? null : ProxyJumpBox.Text.Trim();

        string authMode = CurrentAuthMode();
        Dictionary<string, object?> authObj = authMode switch
        {
            "vault_secret" => new() { ["type"] = "vault_secret", ["secret_id"] = (VaultSecretCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "" },
            "external_key_file" => new() { ["type"] = "external_key_file", ["path"] = ExternalKeyPathBox.Text.Trim() },
            _ => new() { ["type"] = "agent_or_default" }
        };
        if (authMode == "vault_secret" && string.IsNullOrWhiteSpace(authObj["secret_id"]?.ToString()))
        {
            ShowValidation("请选择一个密钥库凭证，或改用自动匹配模式。");
            return;
        }
        if (authMode == "external_key_file" && string.IsNullOrWhiteSpace(authObj["path"]?.ToString()))
        {
            ShowValidation("请填写或选择本地私钥文件路径。");
            return;
        }

        BtnSave.IsEnabled = false;
        ShowValidation(null);
        try
        {
            if (_existing is not null)
            {
                await _client.CallRawAsync("host.update", new Dictionary<string, object?>
                {
                    ["host"] = _existing.Id,
                    ["name"] = name,
                    ["group"] = string.IsNullOrWhiteSpace(GroupBox.Text) ? null : GroupBox.Text.Trim(),
                    ["username"] = user,
                    ["tags"] = tags,
                    ["endpoints"] = endpoints,
                    ["proxy_jump"] = proxyJump,
                    ["auth"] = authObj
                });
                await _client.CallRawAsync("host.update_profile", new Dictionary<string, object?>
                {
                    ["host"] = _existing.Id,
                    ["purpose"] = purpose,
                    ["architecture"] = architecture,
                    ["hardware"] = hardware,
                    ["work_dir"] = workDir,
                    ["cautions"] = cautions
                });
            }
            else
            {
                await _client.CallRawAsync("host.add", new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["group"] = string.IsNullOrWhiteSpace(GroupBox.Text) ? null : GroupBox.Text.Trim(),
                    ["username"] = user,
                    ["tags"] = tags,
                    ["endpoints"] = endpoints,
                    ["proxy_jump"] = proxyJump,
                    ["auth"] = authObj,
                    ["profile"] = new Dictionary<string, object?>
                    {
                        ["purpose"] = purpose,
                        ["architecture"] = architecture,
                        ["hardware"] = hardware,
                        ["work_dir"] = workDir,
                        ["cautions"] = cautions
                    }
                });
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowValidation(ex.Message);
            BtnSave.IsEnabled = true;
        }
    }
}
