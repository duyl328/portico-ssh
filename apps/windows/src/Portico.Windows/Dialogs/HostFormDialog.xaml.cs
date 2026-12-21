using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class HostFormDialog : Window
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

    public HostFormDialog(DaemonClient client, HostItem? existing = null)
    {
        InitializeComponent();
        _client = client;
        _existing = existing;
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);

        if (existing is not null)
        {
            TxtHeading.Text = $"Edit Host · {existing.Name}";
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

        var lblBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = label, ToolTip = "Label (e.g. LAN / Tailscale / Public)" };
        var addrBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = address, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), ToolTip = "IP or hostname" };
        var portBox = new TextBox { Style = (Style)FindResource("ModernTextBox"), Text = port.ToString(), FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), ToolTip = "SSH port" };
        var btnDel = new Button { Content = "×", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(8, 3, 8, 3) };

        Grid.SetColumn(lblBox, 0);
        Grid.SetColumn(addrBox, 2);
        Grid.SetColumn(portBox, 4);
        Grid.SetColumn(btnDel, 6);
        grid.Children.Add(lblBox);
        grid.Children.Add(addrBox);
        grid.Children.Add(portBox);
        grid.Children.Add(btnDel);

        var row = new EndpointRow { Id = id, LabelBox = lblBox, AddressBox = addrBox, PortBox = portBox, Container = grid, Locked = locked };
        btnDel.Click += (_, _) =>
        {
            if (_endpointRows.Count <= 1) return;
            _endpointRows.Remove(row);
            EndpointsEditorPanel.Children.Remove(grid);
        };

        _endpointRows.Add(row);
        EndpointsEditorPanel.Children.Add(grid);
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
            TxtValidation.Text = "Host Name and Username are required.";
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
                TxtValidation.Text = $"Endpoint #{i + 1}: port must be 1–65535.";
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
            TxtValidation.Text = "At least one valid endpoint address is required.";
            return;
        }

        var tags = TagsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var cautions = CautionsBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string? purpose = string.IsNullOrWhiteSpace(PurposeBox.Text) ? null : PurposeBox.Text.Trim();
        string? hardware = string.IsNullOrWhiteSpace(HardwareBox.Text) ? null : HardwareBox.Text.Trim();
        string? proxyJump = string.IsNullOrWhiteSpace(ProxyJumpBox.Text) ? null : ProxyJumpBox.Text.Trim();

        BtnSave.IsEnabled = false;
        TxtValidation.Text = "";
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
            BtnSave.IsEnabled = true;
        }
    }
}
