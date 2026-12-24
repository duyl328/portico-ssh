using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

/// <summary>
/// Restrained, collapsible WPF-UI Fluent 2 banner for Track-B pending command suggestions.
/// Visible only when at least one pending suggestion exists.
/// Renders each suggestion as an independent 60-64px <see cref="CardControl"/> row with
/// macOS-parity semantic intent, sample command toggle, strictly scoped MonoFont template
/// blocks, max 1 frameless right ghost action, hover-reveal secondary actions, and ContextMenu.
/// </summary>
public partial class CommandSuggestionsBanner : UserControl
{
    private DaemonClient? _client;
    private IFluentDialogService? _dialogService;
    private List<CommandSuggestionItem> _suggestions = new();
    private readonly HashSet<string> _expandedSampleIds = new(StringComparer.Ordinal);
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
    internal IFluentDialogService? DialogServiceOverride { get => _dialogService; set => _dialogService = value; }

    public void Attach(DaemonClient client, IFluentDialogService? dialogService = null)
    {
        _client = client;
        if (dialogService is not null)
            _dialogService = dialogService;
    }

    internal Task AcceptSuggestionForTestingAsync(CommandSuggestionItem item) => AcceptSuggestionAsync(item);

    private IFluentDialogService? ResolveDialogService()
    {
        var service = _dialogService
            ?? (Window.GetWindow(this) as MainWindow)?.DialogService
            ?? (Application.Current?.MainWindow as MainWindow)?.DialogService;
        if (service is null)
            ToastRequested?.Invoke("无法定位主窗口对话框宿主，请稍后重试");
        return service;
    }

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
        var validIds = _suggestions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        _expandedSampleIds.RemoveWhere(id => !validIds.Contains(id));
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
            SuggestionsListPanel.Children.Add(BuildSuggestionCard(_suggestions[i], i == _suggestions.Count - 1));
    }

    private CardControl BuildSuggestionCard(CommandSuggestionItem item, bool isLast)
    {
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        // Line 1: Constrained Grid (Star name + Auto risk badge & tabular metrics)
        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = FleetUiPrimitives.CreateBodyStrongText(item.SuggestedName);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.ToolTip = item.SuggestedName;
        Grid.SetColumn(nameText, 0);
        titleRow.Children.Add(nameText);

        var trailing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        trailing.Children.Add(CommandsAtomicRenderer.BuildRiskPill(item.InferredRisk));

        var metricsText = FleetUiPrimitives.CreateCaptionText(item.MetricsSummary, mono: false, muted: false, tabular: true);
        metricsText.Margin = new Thickness(8, 0, 0, 0);
        trailing.Children.Add(metricsText);

        Grid.SetColumn(trailing, 1);
        titleRow.Children.Add(trailing);
        left.Children.Add(titleRow);

        // Line 2: macOS-parity semantic intent description (falls back to ResolveCommandPurpose)
        string purpose = ResolveSuggestionPurpose(item);
        var purposeText = FleetUiPrimitives.CreateCaptionText(purpose, mono: false, muted: false);
        purposeText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        purposeText.FontWeight = FontWeights.Medium;
        purposeText.Margin = new Thickness(0, 3, 0, 0);
        purposeText.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(purposeText, $"SuggestionPurpose_{item.Id}");
        left.Children.Add(purposeText);

        // Line 3: Recessed Shell skeleton template code block (MonoFont)
        left.Children.Add(CommandsAtomicRenderer.BuildCommandCodeBlock(item.SkeletonTemplate, $"SuggestionTemplate_{item.Id}"));

        // Line 4: Quiet parameter tags + optional sample commands toggle
        if (item.InferredParams.Count > 0 || item.SampleCommands.Count > 0)
        {
            var metaWrap = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            foreach (var p in item.InferredParams)
            {
                string label = string.IsNullOrWhiteSpace(p.DefaultValue)
                    ? $"参数 {p.Name}"
                    : $"参数 {p.Name} = {p.DefaultValue}";
                var pill = FleetUiPrimitives.CreateSubtleTag(
                    label,
                    bgKey: "QuietTierBgBrush",
                    fgKey: "TextFillColorSecondaryBrush",
                    borderBrushKey: "QuietTierBorderBrush",
                    tabular: true);
                pill.Margin = new Thickness(0, 0, 6, 2);
                metaWrap.Children.Add(pill);
            }

            if (item.SampleCommands.Count > 0)
            {
                bool samplesOpen = _expandedSampleIds.Contains(item.Id);
                var btnSamples = new UiButton
                {
                    Content = samplesOpen ? "收起执行样本" : $"查看样本 ({item.SampleCommands.Count})",
                    Appearance = ControlAppearance.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(6, 1, 6, 1),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                btnSamples.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
                AutomationProperties.SetAutomationId(btnSamples, $"BtnSuggestionSamples_{item.Id}");
                btnSamples.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!_expandedSampleIds.Add(item.Id))
                        _expandedSampleIds.Remove(item.Id);
                    Render();
                };
                metaWrap.Children.Add(btnSamples);
            }

            left.Children.Add(metaWrap);
        }

        if (_expandedSampleIds.Contains(item.Id) && item.SampleCommands.Count > 0)
        {
            var samplesPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            int sampleIdx = 0;
            foreach (string sample in item.SampleCommands.Take(3))
            {
                var sampleLine = FleetUiPrimitives.CreateCaptionText($"• {sample}", mono: true, muted: true);
                sampleLine.TextTrimming = TextTrimming.CharacterEllipsis;
                sampleLine.ToolTip = sample;
                AutomationProperties.SetAutomationId(sampleLine, $"SuggestionSample_{item.Id}_{sampleIdx++}");
                samplesPanel.Children.Add(sampleLine);
            }
            left.Children.Add(samplesPanel);
        }

        headerGrid.Children.Add(left);

        // Right column: strictly max 1 lightweight frameless ghost primary button
        var btnAccept = CommandsAtomicRenderer.BuildGhostPrimaryButton(
            "确认入库",
            $"BtnSuggestionAccept_{item.Id}",
            "确认固化为原子指令",
            () => AcceptSuggestionAsync(item));

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnAccept,
            MinHeight = 62,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 4),
            ContextMenu = BuildSuggestionContextMenu(item)
        };
        AutomationProperties.SetAutomationId(card, $"SuggestionCard_{item.Id}");

        // Zero-footprint hover-reveal secondary actions (export script / dismiss)
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        hoverTools.Children.Add(CommandsAtomicRenderer.BuildHoverSubtleButton(
            "导出脚本",
            $"BtnSuggestionExport_{item.Id}",
            $"导出 {item.SuggestedName} 独立脚本",
            danger: false,
            () => ExportSuggestionAsync(item)));
        hoverTools.Children.Add(CommandsAtomicRenderer.BuildHoverSubtleButton(
            "忽略",
            $"BtnSuggestionDismiss_{item.Id}",
            "忽略该建议，同骨架命令不再提醒",
            danger: false,
            () => DismissSuggestionAsync(item)));

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(overlay, $"SuggestionHoverOverlay_{item.Id}");
        headerGrid.Children.Add(overlay);

        return card;
    }

    public static string ResolveSuggestionPurpose(CommandSuggestionItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Description))
            return item.Description.Trim();
        return CommandSuggestionItem.ResolveCommandPurpose(item.SkeletonTemplate);
    }

    private ContextMenu BuildSuggestionContextMenu(CommandSuggestionItem item)
    {
        var menu = new ContextMenu();
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "确认入库为原子指令", SymbolRegular.Add20, () => _ = AcceptSuggestionAsync(item)));
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "导出独立脚本", SymbolRegular.Document20, () => _ = ExportSuggestionAsync(item)));
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "复制命令骨架", SymbolRegular.Copy16, () =>
            {
                try
                {
                    Clipboard.SetText(item.SkeletonTemplate);
                    ToastRequested?.Invoke($"已复制命令骨架「{item.SuggestedName}」");
                }
                catch { }
            }));
        menu.Items.Add(new Separator());
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "忽略此建议", SymbolRegular.Dismiss16, () => _ = DismissSuggestionAsync(item)));
        return menu;
    }

    private async Task AcceptSuggestionAsync(CommandSuggestionItem item)
    {
        if (_client is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;
        var draft = await AtomicCommandDialog.ShowForSuggestionAsync(dialogService, item);
        if (draft is null) return;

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
                ["name"] = draft.Name,
                ["description"] = draft.Description,
                ["command_template"] = draft.CommandTemplate,
                ["risk_level"] = draft.RiskLevel,
                ["params"] = paramSpecs,
                ["target_tags"] = tags
            });
            ToastRequested?.Invoke($"已确认固化为原子指令「{draft.Name}」");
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
            _expandedSampleIds.Remove(item.Id);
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
