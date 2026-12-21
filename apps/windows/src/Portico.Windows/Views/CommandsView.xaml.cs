using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class CommandsView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;

    public event Action<string>? ToastRequested;

    public CommandsView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void SetHost(HostItem? host)
    {
        _host = host;
        TxtHeader.Text = host is null ? "Atomic Commands & Policy Rules" : $"Commands · {host.Name}";
    }

    public void LoadFixture(List<AtomicCommandItem> cmds, List<PlaybookItem> playbooks, List<PolicyRuleItem> rules)
    {
        RenderCommands(cmds);
        RenderPlaybooks(playbooks);
        RenderPolicies(rules);
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        try
        {
            var cmds = await _client.CallAsync<List<AtomicCommandItem>>("cmd.list");
            RenderCommands(cmds);
        }
        catch { }

        try
        {
            var pbs = await _client.CallAsync<List<PlaybookItem>>("cmd.playbook_list");
            RenderPlaybooks(pbs);
        }
        catch { }

        try
        {
            var rules = await _client.CallAsync<List<PolicyRuleItem>>("cmd.policy_list");
            RenderPolicies(rules);
        }
        catch { }
    }

    private void RenderCommands(List<AtomicCommandItem> cmds)
    {
        CommandsPanel.Children.Clear();
        TxtCmdTitle.Text = $"ATOMIC COMMANDS ({cmds.Count})";
        if (cmds.Count == 0)
        {
            CommandsPanel.Children.Add(new TextBlock
            {
                Text = "No atomic commands saved yet. Add reusable operational recipes shared with AI agents.",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var cmd in cmds)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var dock = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnRun = new Button { Content = "Run", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(10, 3.5, 10, 3.5), FontSize = 11, Margin = new Thickness(0, 0, 6, 0) };
            btnRun.Click += async (_, _) => await RunAtomicAsync(cmd);
            var btnDel = new Button { Content = "Remove", Style = (Style)FindResource("DangerButton"), Padding = new Thickness(8, 3.5, 8, 3.5), FontSize = 11 };
            btnDel.Click += async (_, _) => await RemoveCommandAsync(cmd);
            btns.Children.Add(btnRun);
            btns.Children.Add(btnDel);
            DockPanel.SetDock(btns, Dock.Right);
            dock.Children.Add(btns);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            top.Children.Add(new TextBlock
            {
                Text = cmd.Name, FontWeight = FontWeights.SemiBold, FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            string riskBg = cmd.RiskLevel.Contains("high", StringComparison.OrdinalIgnoreCase) ? "DangerSoftBrush"
                : cmd.RiskLevel.Contains("read", StringComparison.OrdinalIgnoreCase) ? "SuccessSoftBrush" : "WarningSoftBrush";
            string riskFg = cmd.RiskLevel.Contains("high", StringComparison.OrdinalIgnoreCase) ? "DangerBrush"
                : cmd.RiskLevel.Contains("read", StringComparison.OrdinalIgnoreCase) ? "SuccessBrush" : "WarningBrush";
            top.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(8, 0, 0, 0),
                Background = (Brush)FindResource(riskBg),
                Child = new TextBlock { Text = cmd.RiskLevel.ToUpperInvariant(), FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource(riskFg) }
            });
            sp.Children.Add(top);
            sp.Children.Add(new TextBlock
            {
                Text = cmd.CommandTemplate, FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11, Foreground = (Brush)FindResource("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 2)
            });
            if (!string.IsNullOrWhiteSpace(cmd.Description))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = cmd.Description, FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            dock.Children.Add(sp);
            row.Child = dock;
            CommandsPanel.Children.Add(row);
        }
    }

    private void RenderPlaybooks(List<PlaybookItem> playbooks)
    {
        PlaybooksPanel.Children.Clear();
        if (playbooks.Count == 0)
        {
            PlaybooksPanel.Children.Add(new TextBlock
            {
                Text = "No playbooks configured yet (create via `portico cmd playbook-add`).",
                Foreground = (Brush)FindResource("TextMutedBrush"), FontSize = 12, TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        foreach (var pb in playbooks)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = $"{pb.Name} ({pb.Steps.Count} steps)", FontWeight = FontWeights.SemiBold, FontSize = 12.5, Foreground = (Brush)FindResource("TextPrimaryBrush") });
            if (!string.IsNullOrWhiteSpace(pb.Description))
                sp.Children.Add(new TextBlock { Text = pb.Description, FontSize = 11.5, Foreground = (Brush)FindResource("TextMutedBrush") });
            row.Child = sp;
            PlaybooksPanel.Children.Add(row);
        }
    }

    private void RenderPolicies(List<PolicyRuleItem> rules)
    {
        PoliciesPanel.Children.Clear();
        if (rules.Count == 0)
        {
            PoliciesPanel.Children.Add(new TextBlock
            {
                Text = "No custom policy rules. Built-in L1/L2/L3 safety analyzer is active.",
                Foreground = (Brush)FindResource("TextMutedBrush"), FontSize = 12, TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        foreach (var r in rules)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = $"[{r.RiskLevel.ToUpperInvariant()}] {r.Pattern}",
                FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            if (!string.IsNullOrWhiteSpace(r.Reason))
                sp.Children.Add(new TextBlock { Text = r.Reason, FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush") });
            row.Child = sp;
            PoliciesPanel.Children.Add(row);
        }
    }

    private async Task RunAtomicAsync(AtomicCommandItem cmd)
    {
        if (_client is null || _host is null)
        {
            ToastRequested?.Invoke("Select a host first to run an atomic command");
            return;
        }
        var paramMap = new Dictionary<string, string>();
        foreach (var p in cmd.Params)
        {
            var dlg = new TextPromptDialog($"Param: {p.Name}", p.Description ?? $"Value for {p.Name}:", p.DefaultValue ?? "");
            if (dlg.ShowDialog() != true) return;
            paramMap[p.Name] = dlg.Value.Trim();
        }
        try
        {
            JsonNode? res = await _client.CallRawAsync("ai.run_atomic", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["name"] = cmd.Name,
                ["params"] = paramMap
            }, TimeSpan.FromSeconds(45));
            TxtOutputTitle.Text = $"OUTPUT · {cmd.Name} @ {_host.Name}";
            var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
            RunOutputBox.Text = string.Join("\r\n", lines);
            OutputCard.Visibility = Visibility.Visible;
            ToastRequested?.Invoke($"Ran '{cmd.Name}' on {_host.Name}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Run failed: {ex.Message}"); }
    }

    private async Task RemoveCommandAsync(AtomicCommandItem cmd)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.remove", new Dictionary<string, object?> { ["query"] = cmd.Name });
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Remove failed: {ex.Message}"); }
    }

    private async void OnAddCommandClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        var nameDlg = new TextPromptDialog("New Atomic Command", "Command name (e.g. gpu-check):");
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        var tplDlg = new TextPromptDialog("Command Template", "Shell template (use {{param}} for placeholders):", "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu --format=csv");
        if (tplDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(tplDlg.Value)) return;
        var descDlg = new TextPromptDialog("Description", "Short description for humans & AI:", "Check GPU load and temperature");
        if (descDlg.ShowDialog() != true) return;

        try
        {
            await _client.CallRawAsync("cmd.add", new Dictionary<string, object?>
            {
                ["name"] = nameDlg.Value.Trim(),
                ["command_template"] = tplDlg.Value.Trim(),
                ["description"] = descDlg.Value.Trim(),
                ["risk_level"] = "read_only"
            });
            ToastRequested?.Invoke($"Saved atomic command '{nameDlg.Value.Trim()}'");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Add command failed: {ex.Message}"); }
    }

    private async void OnAddPolicyClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        var patDlg = new TextPromptDialog("New Safety Policy Rule", "Command prefix / regex pattern to guard (e.g. ros2 topic pub):");
        if (patDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(patDlg.Value)) return;
        var reasonDlg = new TextPromptDialog("Reason", "Why this command requires approval:", "Hardware / production safety guard");
        if (reasonDlg.ShowDialog() != true) return;

        try
        {
            await _client.CallRawAsync("cmd.policy_add", new Dictionary<string, object?>
            {
                ["pattern"] = patDlg.Value.Trim(),
                ["risk_level"] = "high_risk",
                ["reason"] = reasonDlg.Value.Trim()
            });
            ToastRequested?.Invoke("Added high-risk policy rule");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Add rule failed: {ex.Message}"); }
    }

    private void OnHideOutputClick(object sender, RoutedEventArgs e) => OutputCard.Visibility = Visibility.Collapsed;
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
