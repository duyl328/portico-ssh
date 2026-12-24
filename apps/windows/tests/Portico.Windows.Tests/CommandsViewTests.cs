using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Tests;

/// <summary>
/// STA regression suite for T-302 Fluent 2 Phase 2 CommandsView + CommandSuggestionsBanner:
/// - Independent 60-64px ui:CardControl row stacks (4px vertical spacing) across Atomic, Playbooks &amp; Policies tabs
/// - Max 1 lightweight frameless ghost primary button on right + zero-footprint hover-reveal secondary actions + ContextMenu
/// - macOS-parity semantic intent (purpose/description) rendered for atomic commands &amp; pending suggestions
/// - Multi-host batch selector bar &amp; 5-level scoped policy quick-add bar
/// - Strict 5-level Type Ramp (12/14/16/20) &amp; Phase 2 Font Purity (MonoFont strictly limited to Shell command templates/patterns)
/// </summary>
internal static class CommandsViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        var view = new CommandsView { Width = 1080, Height = 760 };

        var hosts = new List<HostItem>
        {
            new() { Id = "h-gpu", Name = "5090-gpu-lab", Tier = "prod", Username = "jimmy" },
            new() { Id = "h-stg", Name = "stg-web-01", Tier = "staging", Username = "ops" }
        };
        view.SetHosts(hosts, hosts[0]);

        string longCmdName = "very-long-atomic-command-name-for-narrow-card-truncation-verification-1234567890-abcdef";
        var commands = new List<AtomicCommandItem>
        {
            new()
            {
                Id = "cmd-1",
                Name = "gpu-telemetry",
                Description = "",
                RiskLevel = "read_only",
                CommandTemplate = "nvidia-smi --query-gpu=name,utilization.gpu,memory.used --format=csv",
                TargetTags = ["linux", "gpu"]
            },
            new()
            {
                Id = "cmd-2",
                Name = longCmdName,
                Description = "重启推理网关并校验健康端口",
                RiskLevel = "controlled",
                CommandTemplate = "docker compose restart {{service}}",
                Params = [new AtomicParamSpec { Name = "service", Required = true, DefaultValue = "vllm" }],
                TargetTags = ["docker"]
            },
            new()
            {
                Id = "cmd-3",
                Name = "purge-cache",
                Description = "高危清理推理模型缓存目录",
                RiskLevel = "high_risk",
                CommandTemplate = "rm -rf /tmp/vllm-cache/*"
            }
        };

        var playbooks = new List<PlaybookItem>
        {
            new()
            {
                Id = "pb-1",
                Name = "daily-gpu-check",
                Description = "每日巡检 GPU 状态与服务健康度",
                Steps =
                [
                    new PlaybookStepItem { CommandId = "cmd-1", StopOnError = true },
                    new PlaybookStepItem { CommandId = "cmd-2", StopOnError = false }
                ]
            }
        };

        var policies = new List<PolicyRuleItem>
        {
            new()
            {
                Id = "pol-1",
                Pattern = "rm -rf /",
                RiskLevel = "high_risk",
                Effect = PolicyEffectHelper.Deny,
                Reason = "严禁递归清理根目录",
                Scope = PolicyScopeModel.Global()
            },
            new()
            {
                Id = "pol-2",
                Pattern = "nvidia-smi",
                RiskLevel = "read_only",
                Effect = PolicyEffectHelper.Allow,
                Reason = "只读遥测查询自动放行",
                Scope = PolicyScopeModel.ForHost("5090-gpu-lab")
            }
        };

        var suggestions = new List<CommandSuggestionItem>
        {
            new()
            {
                Id = "sug-1",
                SuggestedName = "dotnet-release-build",
                Description = "",
                HostName = "主 windows",
                OsFamily = "windows",
                SkeletonTemplate = "dotnet build {{project}} -c Release",
                InferredRisk = "controlled",
                SuccessCount = 5,
                PreventedRetries = 2,
                FrictionScore = 24,
                InferredParams = [new InferredParamSpecItem { Name = "project", DefaultValue = "Portico.Windows.sln" }],
                SampleCommands = ["dotnet build apps/windows/Portico.Windows.sln -c Release"],
                Status = "pending"
            }
        };

        view.LoadFixture(commands, playbooks, policies);
        view.LoadSuggestionsFixture(suggestions);

        var win = new Window
        {
            Width = 1080,
            Height = 760,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = view
        };

        win.Show();
        FlushDispatcher(win);

        try
        {
            // 1. Atomic Commands tab: independent CardControl rows (60-64px, 4px margin), semantic purpose, quiet L1 pill, single right ghost button, hover overlay & ContextMenu
            var gpuCard = FindByAutomationId<CardControl>(view, "AtomicCommandCard_gpu-telemetry");
            var longCard = FindByAutomationId<CardControl>(view, $"AtomicCommandCard_{longCmdName}");
            var highCard = FindByAutomationId<CardControl>(view, "AtomicCommandCard_purge-cache");
            assert(gpuCard is not null && longCard is not null && highCard is not null,
                "All 3 atomic commands must render as independent ui:CardControl row cards");
            assert(gpuCard!.MinHeight >= 60 && gpuCard.MinHeight <= 64 && Math.Abs(gpuCard.Margin.Bottom - 4.0) < 0.1,
                $"Atomic CardControl must be 60-64px tall with 4px bottom spacing (got MinHeight={gpuCard.MinHeight}, Margin={gpuCard.Margin})");

            // macOS-parity semantic intent: fallback ResolveCommandPurpose when Description is blank
            var gpuPurpose = FindByAutomationId<TextBlock>(gpuCard, "AtomicPurpose_gpu-telemetry");
            assert(gpuPurpose is not null && gpuPurpose!.Text.Contains("NVIDIA GPU", StringComparison.Ordinal),
                $"Atomic command without explicit Description must surface inferred semantic purpose, got '{gpuPurpose?.Text}'");

            var longPurpose = FindByAutomationId<TextBlock>(longCard!, $"AtomicPurpose_{longCmdName}");
            assert(longPurpose is not null && longPurpose!.Text == "重启推理网关并校验健康端口",
                "Atomic command with explicit Description must surface its semantic purpose text");

            // Quiet L1 read-only pill uses single 6px dot; right action is single frameless Transparent ghost button
            var gpuDots = CollectDescendants<Ellipse>(gpuCard).ToList();
            assert(gpuDots.Count == 1 && Math.Abs(gpuDots[0].Width - 6.0) < 0.1,
                $"L1 read-only atomic card should use quiet pill with single 6px dot, got {gpuDots.Count}");

            var runBtn = FindByAutomationId<UiButton>(gpuCard, "BtnAtomicRun_gpu-telemetry");
            assert(runBtn is not null
                   && runBtn.Content?.ToString() == "执行"
                   && runBtn.Appearance == ControlAppearance.Transparent
                   && runBtn.BorderThickness == new Thickness(0),
                "Atomic card right action must be a single frameless Transparent '执行' ghost button");

            var atomicOverlay = FindByAutomationId<Border>(gpuCard, "AtomicHoverOverlay_gpu-telemetry");
            assert(atomicOverlay is not null && atomicOverlay.Opacity == 0.0 && !atomicOverlay.IsHitTestVisible,
                "Atomic card secondary hover overlay (编辑/删除) must stay hidden at rest");
            assert(gpuCard.ContextMenu is not null && gpuCard.ContextMenu.Items.Count >= 4,
                "Atomic card must expose full ContextMenu actions");

            // 2. CommandSuggestionsBanner: CardControl row, semantic purpose fallback, sample toggle, single right ghost button
            var sugCard = FindByAutomationId<CardControl>(view, "SuggestionCard_sug-1");
            assert(sugCard is not null && sugCard.MinHeight >= 60 && sugCard.MinHeight <= 64,
                "Pending suggestion must render as an independent 60-64px ui:CardControl row");
            var sugPurpose = FindByAutomationId<TextBlock>(sugCard!, "SuggestionPurpose_sug-1");
            assert(sugPurpose is not null && sugPurpose!.Text.Contains(".NET", StringComparison.Ordinal),
                $"Suggestion without explicit Description must resolve semantic purpose, got '{sugPurpose?.Text}'");
            var sugAcceptBtn = FindByAutomationId<UiButton>(sugCard!, "BtnSuggestionAccept_sug-1");
            assert(sugAcceptBtn is not null && sugAcceptBtn.Appearance == ControlAppearance.Transparent && sugAcceptBtn.BorderThickness == new Thickness(0),
                "Suggestion card right action must be a single frameless Transparent ghost button");

            // Expand sample commands toggle
            var sampleToggle = FindByAutomationId<UiButton>(sugCard!, "BtnSuggestionSamples_sug-1");
            assert(sampleToggle is not null, "Suggestion with sample commands must expose sample toggle button");
            sampleToggle!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, sampleToggle));
            FlushDispatcher(win);
            assert(CollectDescendants<TextBlock>(view).Any(t => t.Text.Contains("Portico.Windows.sln", StringComparison.Ordinal)),
                "Clicking sample toggle must reveal sample command text");

            // 3. Multi-host batch selector toggle & select-all
            var batchBtn = view.FindName("BtnBatchHostToggle") as ButtonBase;
            var batchBar = view.FindName("BatchHostBar") as UIElement;
            assert(batchBtn is not null && batchBar is not null && batchBar!.Visibility == Visibility.Collapsed,
                "BatchHostBar must start Collapsed");
            batchBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, batchBtn));
            FlushDispatcher(win);
            assert(batchBar!.Visibility == Visibility.Visible, "Clicking BtnBatchHostToggle must expand BatchHostBar");
            var selectAllBtn = view.FindName("BtnBatchSelectAll") as ButtonBase;
            selectAllBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, selectAllBtn));
            FlushDispatcher(win);
            var batchSummary = view.FindName("TxtBatchSummary") as TextBlock;
            assert(batchSummary is not null && batchSummary!.Text.Contains("2/2", StringComparison.Ordinal),
                $"Select-all in batch bar must update summary to 2/2, got '{batchSummary?.Text}'");

            // Verify Type Ramp + Font Purity on Atomic Commands tab
            VerifyTypeRampAndFontPurity(view, assert, "Atomic Commands");

            // 4. Playbooks tab: independent CardControl row, quiet step count, single right ghost button, zero MonoFont
            var tabPlaybooks = view.FindName("TabPlaybooks") as RadioButton;
            tabPlaybooks!.IsChecked = true;
            FlushDispatcher(win);

            var pbCard = FindByAutomationId<CardControl>(view, "PlaybookCard_daily-gpu-check");
            assert(pbCard is not null && pbCard.MinHeight >= 60 && pbCard.MinHeight <= 64 && Math.Abs(pbCard.Margin.Bottom - 4.0) < 0.1,
                "Playbook must render as an independent 60-64px ui:CardControl row with 4px spacing");
            var pbRunBtn = FindByAutomationId<UiButton>(pbCard!, "BtnPlaybookRun_daily-gpu-check");
            assert(pbRunBtn is not null && pbRunBtn.Appearance == ControlAppearance.Transparent && pbRunBtn.BorderThickness == new Thickness(0),
                "Playbook card right action must be a single frameless Transparent ghost button");
            VerifyTypeRampAndFontPurity(view, assert, "Playbooks");

            // 5. Security Policies tab: independent CardControl rows, quick-add bar visible, specificity sort, MonoFont ONLY on pattern
            var tabPolicies = view.FindName("TabPolicies") as RadioButton;
            tabPolicies!.IsChecked = true;
            FlushDispatcher(win);

            var policyQuickAdd = view.FindName("PolicyQuickAddBar") as UIElement;
            assert(policyQuickAdd is not null && policyQuickAdd!.Visibility == Visibility.Visible,
                "PolicyQuickAddBar must be Visible on Policies tab");
            assert(batchBar!.Visibility == Visibility.Collapsed,
                "BatchHostBar must hide on Policies tab");

            var pol1 = FindByAutomationId<CardControl>(view, "PolicyCard_pol-1");
            var pol2 = FindByAutomationId<CardControl>(view, "PolicyCard_pol-2");
            assert(pol1 is not null && pol2 is not null && pol1!.MinHeight >= 60 && Math.Abs(pol1.Margin.Bottom - 4.0) < 0.1,
                "Policy rules must render as independent 60-64px ui:CardControl rows with 4px spacing");

            var policiesPanel = view.FindName("PoliciesPanel") as Panel;
            assert(policiesPanel is not null && ReferenceEquals(policiesPanel!.Children[0], pol2),
                "Policies must remain ordered by descending scope specificity (host rule before global rule)");

            VerifyTypeRampAndFontPurity(view, assert, "Policies");

            // 6. Verify CommandsBatchOutputRenderer structured output cards obey quiet healthy state & Phase 2 Font Purity
            var outputCard = view.FindName("OutputCard") as UIElement;
            var batchPanel = view.FindName("BatchResultsPanel") as Panel;
            assert(outputCard is not null && batchPanel is not null, "OutputCard and BatchResultsPanel must exist");
            batchPanel!.Children.Clear();
            batchPanel.Children.Add(CommandsBatchOutputRenderer.BuildHostExecResultCard(
                new HostExecResult(hosts[0], "ok", true, 0, 42, "RTX 5090, 12%, 4096 MiB"),
                expandedByDefault: true));
            var (pbHostCard, _) = CommandsBatchOutputRenderer.BuildPlaybookHostCard(
                hosts[1], playbooks[0], ["gpu-telemetry", longCmdName]);
            batchPanel.Children.Add(pbHostCard);
            outputCard!.Visibility = Visibility.Visible;
            FlushDispatcher(win);

            VerifyTypeRampAndFontPurity(outputCard, assert, "BatchOutput");
            var outputMonoBoxes = CollectDescendants<TextBox>(outputCard).Where(b => IsMonoFont(b.FontFamily)).ToList();
            assert(outputMonoBoxes.Count >= 1 && outputMonoBoxes.All(b => Math.Abs(b.FontSize - 12.0) < 0.1),
                "Execution output terminal boxes must use MonoFont at locked Caption 12px size");
        }
        finally
        {
            win.Close();
        }
    }

    private static void VerifyTypeRampAndFontPurity(DependencyObject root, Action<bool, string> assert, string tabLabel)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;

            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.1),
                $"[{tabLabel}] TextBlock '{tb.Text}' violates locked 5-level Type Ramp with FontSize={tb.FontSize}");

            if (IsMonoFont(tb.FontFamily))
            {
                string aid = AutomationProperties.GetAutomationId(tb) ?? "";
                bool allowedMono = aid.StartsWith("AtomicTemplate_", StringComparison.Ordinal)
                                   || aid.StartsWith("PolicyPattern_", StringComparison.Ordinal)
                                   || aid.StartsWith("SuggestionTemplate_", StringComparison.Ordinal)
                                   || aid.StartsWith("SuggestionSample_", StringComparison.Ordinal)
                                   || IsInsideNamedElement(tb, "PolicyPatternBox")
                                   || IsInsideNamedElement(tb, "ExportScriptBox");
                assert(allowedMono,
                    $"[{tabLabel}] Phase 2 Font Purity violation: MonoFont is allowed only for Shell command templates/patterns, but '{tb.Text}' (aid='{aid}') used '{tb.FontFamily?.Source}'");
            }
        }
    }

    private static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
                return visualParent;
        }
        return LogicalTreeHelper.GetParent(node);
    }

    private static bool IsInsideNamedElement(DependencyObject node, string elementName)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is FrameworkElement fe && string.Equals(fe.Name, elementName, StringComparison.Ordinal))
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static bool IsEffectivelyVisible(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
                return false;
            cur = GetParent(cur);
        }
        return true;
    }

    private static bool IsInsideIconElement(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is SymbolIcon or FontIcon or IconElement)
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static bool IsMonoFont(FontFamily? family)
    {
        string src = family?.Source ?? "";
        return src.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
               || src.Contains("Consolas", StringComparison.OrdinalIgnoreCase);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject =>
        CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static IEnumerable<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && !ReferenceEquals(cur, root))
                yield return match;

            if (cur is Visual or Visual3D)
            {
                int vCount = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < vCount; i++)
                {
                    var child = VisualTreeHelper.GetChild(cur, i);
                    if (child is not null && visited.Add(child)) queue.Enqueue(child);
                }
            }

            foreach (var logicalChild in LogicalTreeHelper.GetChildren(cur))
            {
                if (logicalChild is DependencyObject dep && visited.Add(dep))
                    queue.Enqueue(dep);
            }
        }
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
