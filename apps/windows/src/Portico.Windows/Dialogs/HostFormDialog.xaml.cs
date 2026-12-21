using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class HostFormDialog : Wpf.Ui.Controls.FluentWindow
{
    private sealed class EndpointRow
    {
        public string? Id { get; init; }
        public required TextBox LabelBox { get; init; }
        public required TextBox AddressBox { get; init; }
        public required TextBox PortBox { get; init; }
        public required Grid Container { get; init; }
        public bool Locked { get; init; }
    }

    private readonly DaemonClient _client;
    private readonly HostItem? _existing;
    private readonly List<EndpointRow> _endpointRows = new();
    private bool _parsingQuickSsh;

    public HostFormDialog(DaemonClient client, HostItem? existing = null)
    {
        InitializeComponent();
        _client = client;
        _existing = existing;
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);

        if (existing is not null)
        {
            TxtHeading.Text = $"编辑主机 · {existing.Name}";
            NameBox.Text = existing.Name;
            GroupBox.Text = existing.Group ?? "";
            UserBox.Text = existing.Username;
            ProxyJumpBox.Text = existing.ProxyJump ?? "";
            TagsBox.Text = string.Join(", ", existing.Tags);
            PurposeBox.Text = existing.Profile.Purpose ?? "";
            HardwareBox.Text = existing.Profile.Hardware ?? "";
            CautionsBox.Text = string.Join(Environment.NewLine, existing.Profile.Cautions);

            foreach (var ep in existing.Endpoints.OrderBy(e => e.Priority))
                AddEndpointRow(ep.Id, ep.Label, ep.Address, ep.Port, ep.Locked);
        }

        if (_endpointRows.Count == 0)
            AddEndpointRow(null, "LAN", "", 22, false);
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void AddEndpointRow(string? id, string label, string address, int port, bool locked)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lblBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = label, ToolTip = "标签（如 LAN / Tailscale / 公网）" };
        var addrBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = address, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), ToolTip = "IP、域名或粘贴 ssh user@host -p 2222" };
        var portBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = port.ToString(), FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), ToolTip = "SSH 端口" };
        var btnDel = new Button { Content = "×", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(8, 3, 8, 3) };

        var row = new EndpointRow { Id = id, LabelBox = lblBox, AddressBox = addrBox, PortBox = portBox, Container = grid, Locked = locked };
        addrBox.TextChanged += (_, _) => TryParseQuickSsh(row);

        Grid.SetColumn(lblBox, 0);
        Grid.SetColumn(addrBox, 2);
        Grid.SetColumn(portBox, 4);
        Grid.SetColumn(btnDel, 6);
        grid.Children.Add(lblBox);
        grid.Children.Add(addrBox);
        grid.Children.Add(portBox);
        grid.Children.Add(btnDel);

        btnDel.Click += (_, _) =>
        {
            if (_endpointRows.Count <= 1) return;
            _endpointRows.Remove(row);
            EndpointsEditorPanel.Children.Remove(grid);
        };

        _endpointRows.Add(row);
        EndpointsEditorPanel.Children.Add(grid);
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

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        string user = UserBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(user))
        {
            TxtValidation.Text = "主机名称和用户名不能为空。";
            TxtValidation.Visibility = Visibility.Visible;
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
                TxtValidation.Text = $"入口 #{i + 1}：端口必须在 1–65535 之间。";
                TxtValidation.Visibility = Visibility.Visible;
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
            TxtValidation.Text = "至少需要填写一个有效的网络入口地址。";
            TxtValidation.Visibility = Visibility.Visible;
            return;
        }

        var tags = TagsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var cautions = CautionsBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string? purpose = string.IsNullOrWhiteSpace(PurposeBox.Text) ? null : PurposeBox.Text.Trim();
        string? hardware = string.IsNullOrWhiteSpace(HardwareBox.Text) ? null : HardwareBox.Text.Trim();
        string? proxyJump = string.IsNullOrWhiteSpace(ProxyJumpBox.Text) ? null : ProxyJumpBox.Text.Trim();

        BtnSave.IsEnabled = false;
        TxtValidation.Text = "";
        TxtValidation.Visibility = Visibility.Collapsed;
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
                    ["proxy_jump"] = proxyJump
                });
                await _client.CallRawAsync("host.update_profile", new Dictionary<string, object?>
                {
                    ["host"] = _existing.Id,
                    ["purpose"] = purpose,
                    ["hardware"] = hardware,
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
                    ["profile"] = new Dictionary<string, object?>
                    {
                        ["purpose"] = purpose,
                        ["hardware"] = hardware,
                        ["cautions"] = cautions
                    }
                });
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtValidation.Text = ex.Message;
            TxtValidation.Visibility = Visibility.Visible;
            BtnSave.IsEnabled = true;
        }
    }
}
