using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

/// <summary>
/// Restrained, collapsible WPF-UI Fluent 2 banner for Track-B pending command suggestions.
/// Visible only when at least one pending suggestion exists.
/// </summary>
public partial class CommandSuggestionsBanner : UserControl
{
    private DaemonClient? _client;
    private List<CommandSuggestionItem> _suggestions = new();
    private CommandSuggestionExportResult? _activeExport;
    private bool _isExpanded = true;

    public event Action<string>? ToastRequested;
    public event Func<Task>? SuggestionAccepted;

    public CommandSuggestionsBanner()
    {
        InitializeComponent();
    }

    public int PendingCount => _suggestions.Count;
    public bool IsExpanded => _isExpanded;

    public void Attach(DaemonClient client) => _client = client;

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        try
        {
            var items = await _client.CallAsync<List<CommandSuggestionItem>>(
                "cmd.suggestion_list",
                new Dictionary<string, object?> { ["status"] = "pending" });
            SetSuggestions(items);
        }
        catch
        {
            // Keep existing UI state on transient IPC errors.
        }
    }

    public void SetSuggestions(List<CommandSuggestionItem>? items)
    {
        _suggestions = (items ?? new List<CommandSuggestionItem>())
            .Where(s => string.Equals(s.Status, "pending", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.FrictionScore)
            .ToList();
        Render();
    }

    private void Render()
    {
        if (!IsInitialized) return;
        SuggestionsListPanel.Children.Clear();

        if (_suggestions.Count == 0)
        {
            Visibility = Visibility.Collapsed;
            ExportPreviewCard.Visibility = Visibility.Collapsed;
            _activeExport = null;
            return;
        }

        Visibility = Visibility.Visible;
        TxtPendingCount.Text = $"{_suggestions.Count} 条待确认";
        SuggestionsBody.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleExpand.Content = _isExpanded ? "收起" : "展开";
        BtnToggleExpand.Icon = new SymbolIcon(_isExpanded ? SymbolRegular.ArrowUp16 : SymbolRegular.ArrowDown16);

        for (int i = 0; i < _suggestions.Count; i++)
        {
            var item = _suggestions[i];
            SuggestionsListPanel.Children.Add(BuildSuggestionCard(item, i == _suggestions.Count - 1));
        }
    }

    private Card BuildSuggestionCard(CommandSuggestionItem item, bool isLast)
    {
        var card = new Card
        {
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 8),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Control.BackgroundProperty, "AppSurfaceBgBrush");
        card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");
        card.MouseEnter += (_, _) => card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineHoverBrush");
        card.MouseLeave += (_, _) => card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");

        var dock = new DockPanel();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btnAccept = new Wpf.Ui.Controls.Button
        {
            Content = "确认入库为原子指令",
            Appearance = ControlAppearance.Primary,
            Padding = new Thickness(11, 4, 11, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnAccept.Click += async (_, _) => await AcceptSuggestionAsync(item);

        var btnExport = new Wpf.Ui.Controls.Button
        {
            Content = "导出脚本",
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnExport.Click += async (_, _) => await ExportSuggestionAsync(item);

        var btnDismiss = new Wpf.Ui.Controls.Button
        {
            Content = "忽略",
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5
        };
        btnDismiss.Click += async (_, _) => await DismissSuggestionAsync(item);

        actions.Children.Add(btnAccept);
        actions.Children.Add(btnExport);
        actions.Children.Add(btnDismiss);
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        var headerRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var nameText = new System.Windows.Controls.TextBlock
        {
            Text = item.SuggestedName,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        headerRow.Children.Add(nameText);
        headerRow.Children.Add(BuildRiskBadge(item.InferredRisk));

        var metricsText = new System.Windows.Controls.TextBlock
        {
            Text = item.MetricsSummary,
            FontSize = 11.5,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(metricsText, FontNumeralAlignment.Tabular);
        metricsText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        headerRow.Children.Add(metricsText);
        left.Children.Add(headerRow);

        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            var purposeText = new System.Windows.Controls.TextBlock
            {
                Text = item.Description,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            purposeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            left.Children.Add(purposeText);
        }

        var templateText = new System.Windows.Controls.TextBlock
        {
            Text = item.SkeletonTemplate,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.SkeletonTemplate
        };
        templateText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        left.Children.Add(templateText);

        if (item.InferredParams.Count > 0)
        {
            var paramWrap = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            foreach (var p in item.InferredParams)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                pill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
                var lbl = new System.Windows.Controls.TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(p.DefaultValue)
                        ? $"参数 {p.Name}"
                        : $"参数 {p.Name} = {p.DefaultValue}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium
                };
                lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "LatencyPillFgBrush");
                pill.Child = lbl;
                paramWrap.Children.Add(pill);
            }
            left.Children.Add(paramWrap);
        }

        dock.Children.Add(left);
        card.Content = dock;
        return card;
    }

    private static Border BuildRiskBadge(string risk)
    {
        bool isHigh = string.Equals(risk, "high_risk", StringComparison.OrdinalIgnoreCase);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, isHigh ? "BadgeDangerBgBrush" : "BadgeWarnBgBrush");

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = isHigh ? "L3 高危" : "L2 受控",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, isHigh ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
        pill.Child = lbl;
        return pill;
    }

    private async Task AcceptSuggestionAsync(CommandSuggestionItem item)
    {
        if (_client is null) return;
        var dlg = AtomicCommandDialog.ForSuggestion(item);
        dlg.Owner = Window.GetWindow(this);
        if (dlg.ShowDialog() != true) return;

        var paramSpecs = item.InferredParams.Select(p => new Dictionary<string, object?>
        {
            ["name"] = p.Name,
            ["description"] = p.Description,
            ["required"] = p.Required,
            ["default_value"] = p.DefaultValue
        }).ToList();

        var tags = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.OsFamily))
            tags.Add(item.OsFamily);
        if (!string.IsNullOrWhiteSpace(item.HostName))
            tags.Add($"host:{item.HostName}");

        try
        {
            await _client.CallRawAsync("cmd.suggestion_accept", new Dictionary<string, object?>
            {
                ["id"] = item.Id,
                ["name"] = dlg.CommandName,
                ["description"] = dlg.CommandDescription,
                ["command_template"] = dlg.CommandTemplate,
                ["risk_level"] = dlg.RiskLevel,
                ["params"] = paramSpecs,
                ["target_tags"] = tags
            });
            ToastRequested?.Invoke($"已确认固化为原子指令「{dlg.CommandName}」");
            if (SuggestionAccepted is not null)
                await SuggestionAccepted.Invoke();
            else
                await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"固化指令失败: {ex.Message}");
        }
    }

    private async Task ExportSuggestionAsync(CommandSuggestionItem item)
    {
        if (_client is null) return;
        try
        {
            _activeExport = await _client.CallAsync<CommandSuggestionExportResult>(
                "cmd.suggestion_export_script",
                new Dictionary<string, object?> { ["id"] = item.Id });
            TxtExportTitle.Text = $"导出脚本 · {_activeExport.Filename}";
            ExportScriptBox.Text = _activeExport.ScriptContent;
            TxtExportWrapper.Text = _activeExport.AtomicCommand is not null
                ? $"原子指令封装入口：{_activeExport.AtomicCommand.CommandTemplate}"
                : "";
            ExportPreviewCard.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"导出脚本失败: {ex.Message}");
        }
    }

    private async Task DismissSuggestionAsync(CommandSuggestionItem item)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.suggestion_dismiss", new Dictionary<string, object?> { ["id"] = item.Id });
            _suggestions.RemoveAll(s => s.Id == item.Id);
            if (_activeExport?.SuggestionId == item.Id)
            {
                _activeExport = null;
                ExportPreviewCard.Visibility = Visibility.Collapsed;
            }
            Render();
            ToastRequested?.Invoke("已忽略该建议，同骨架命令将不再重复提醒");
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"忽略建议失败: {ex.Message}");
        }
    }

    private void OnToggleExpandClick(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        Render();
    }

    private void OnCopyExportedScriptClick(object sender, RoutedEventArgs e)
    {
        if (_activeExport is null) return;
        Clipboard.SetText(_activeExport.ScriptContent);
        ToastRequested?.Invoke("已复制导出脚本内容");
    }

    private void OnSaveExportedScriptClick(object sender, RoutedEventArgs e)
    {
        if (_activeExport is null) return;
        var dlg = new SaveFileDialog
        {
            FileName = Path.GetFileName(_activeExport.Filename),
            Filter = _activeExport.Shell == "ps1"
                ? "PowerShell Script (*.ps1)|*.ps1|All files (*.*)|*.*"
                : "Shell Script (*.sh)|*.sh|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            File.WriteAllText(dlg.FileName, _activeExport.ScriptContent);
            ToastRequested?.Invoke($"已导出脚本至 {Path.GetFileName(dlg.FileName)}");
        }
    }

    private void OnCloseExportPreviewClick(object sender, RoutedEventArgs e)
    {
        _activeExport = null;
        ExportPreviewCard.Visibility = Visibility.Collapsed;
    }
}
