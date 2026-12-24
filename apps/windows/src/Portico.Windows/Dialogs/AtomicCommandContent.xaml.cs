using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Portico.Windows.Models;

namespace Portico.Windows.Dialogs;

public sealed record AtomicCommandDraft(
    string Name,
    string CommandTemplate,
    string Description,
    string RiskLevel);

/// <summary>
/// Reusable Fluent 2 form body for creating or editing atomic commands with
/// live <c>{{param}}</c> extraction and risk-tier feedback.
/// </summary>
public partial class AtomicCommandContent : UserControl
{
    private static readonly Regex ParamPlaceholderRegex =
        new(@"\{\{\s*([A-Za-z_][A-Za-z0-9_.-]*)\s*\}\}", RegexOptions.Compiled);

    private readonly List<string> _detectedParameters = new();

    public string CommandName => NameBox.Text.Trim();
    public string CommandTemplate => TemplateBox.Text.Trim();
    public string CommandDescription => DescBox.Text.Trim();
    public string RiskLevel => (RiskCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "read_only";
    public IReadOnlyList<string> DetectedParameters => _detectedParameters;

    public AtomicCommandContent(AtomicCommandItem? existing = null)
    {
        InitializeComponent();

        if (existing is not null)
        {
            NameBox.Text = existing.Name;
            TemplateBox.Text = existing.CommandTemplate;
            DescBox.Text = existing.Description;
            SelectRiskLevel(existing.RiskLevel);
        }

        RefreshRiskBadge();
        RefreshDetectedParameters();
    }

    public static List<string> ExtractParameters(string? template)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(template))
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ParamPlaceholderRegex.Matches(template))
        {
            string name = m.Groups[1].Value;
            if (seen.Add(name))
                result.Add(name);
        }
        return result;
    }

    public static AtomicCommandItem BuildDraftFromSuggestion(CommandSuggestionItem suggestion)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        string defaultDesc = !string.IsNullOrWhiteSpace(suggestion.Description)
            ? suggestion.Description.Trim()
            : $"固化自 {suggestion.DisplayHost}（成功 {suggestion.SuccessCount} 次{(suggestion.PreventedRetries > 0 ? $" · 曾重试 {suggestion.PreventedRetries} 次" : "")}）";

        return new AtomicCommandItem
        {
            Name = suggestion.SuggestedName,
            CommandTemplate = suggestion.SkeletonTemplate,
            Description = defaultDesc,
            RiskLevel = string.Equals(suggestion.InferredRisk, "high_risk", StringComparison.OrdinalIgnoreCase)
                ? "high_risk"
                : "controlled"
        };
    }

    public void FocusPrimaryInput()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    public bool TryValidate(out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(CommandName))
        {
            errorMessage = "请输入原子指令名称。";
            ShowValidation(errorMessage);
            NameBox.Focus();
            return false;
        }
        if (string.IsNullOrWhiteSpace(CommandTemplate))
        {
            errorMessage = "请输入 Shell 命令模板。";
            ShowValidation(errorMessage);
            TemplateBox.Focus();
            return false;
        }

        errorMessage = null;
        ShowValidation(null);
        return true;
    }

    public AtomicCommandDraft ToDraft() =>
        new(CommandName, CommandTemplate, CommandDescription, RiskLevel);

    private void SelectRiskLevel(string? risk)
    {
        if (string.IsNullOrWhiteSpace(risk))
            return;
        foreach (ComboBoxItem item in RiskCombo.Items)
        {
            if (string.Equals(item.Tag as string, risk, StringComparison.OrdinalIgnoreCase))
            {
                RiskCombo.SelectedItem = item;
                return;
            }
        }
    }

    private void RefreshRiskBadge()
    {
        if (!IsInitialized || RiskPreviewBadge is null)
            return;

        switch (RiskLevel)
        {
            case "high_risk":
                RiskQuietDot.Visibility = Visibility.Collapsed;
                TxtRiskPreview.Text = "L3 高危";
                TxtRiskPreview.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
                RiskPreviewBadge.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
                RiskPreviewBadge.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
                break;

            case "controlled":
                RiskQuietDot.Visibility = Visibility.Collapsed;
                TxtRiskPreview.Text = "L2 受控";
                TxtRiskPreview.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
                RiskPreviewBadge.SetResourceReference(Border.BackgroundProperty, "StatusWarnBgBrush");
                RiskPreviewBadge.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
                break;

            default:
                // Phase 2 Healthy State is Quiet: L1 read_only uses neutral quiet pill + 6px online dot
                RiskQuietDot.Visibility = Visibility.Visible;
                TxtRiskPreview.Text = "L1 只读";
                TxtRiskPreview.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                RiskPreviewBadge.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
                RiskPreviewBadge.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
                break;
        }
    }

    private void RefreshDetectedParameters()
    {
        if (!IsInitialized || ParamChipsPanel is null)
            return;

        _detectedParameters.Clear();
        _detectedParameters.AddRange(ExtractParameters(TemplateBox.Text));
        ParamChipsPanel.Children.Clear();

        if (_detectedParameters.Count == 0)
        {
            ParamChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var prefix = new TextBlock
        {
            Text = "检测到参数：",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 6, 2)
        };
        prefix.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
        ParamChipsPanel.Children.Add(prefix);

        foreach (string param in _detectedParameters)
        {
            var tb = new TextBlock
            {
                Text = $"{{{{{param}}}}}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = tb
            };
            chip.SetResourceReference(Border.BackgroundProperty, "QuietTierBgBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
            ParamChipsPanel.Children.Add(chip);
        }

        ParamChipsPanel.Visibility = Visibility.Visible;
    }

    private void ShowValidation(string? message)
    {
        bool open = !string.IsNullOrWhiteSpace(message);
        ValidationInfoBar.Message = message ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ValidationInfoBar.IsOpen)
            ShowValidation(null);
    }

    private void OnTemplateTextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshDetectedParameters();
        if (ValidationInfoBar.IsOpen)
            ShowValidation(null);
    }

    private void OnRiskSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshRiskBadge();
}
