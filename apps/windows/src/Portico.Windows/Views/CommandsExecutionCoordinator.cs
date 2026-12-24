using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Views;

internal sealed record ExecutionOutputTargets(
    Dispatcher Dispatcher,
    UIElement OutputCard,
    UIElement LegacyOutputBorder,
    UIElement BatchResultsScroll,
    Panel BatchResultsPanel,
    TextBlock OutputTitle,
    TextBox RunOutputBox,
    Action<string> EmitToast);

/// <summary>
/// Orchestrates single/multi-host atomic command runs and step-by-step playbook runs
/// over real <see cref="DaemonClient"/> RPC (<c>ai.run_atomic</c>), streaming structured
/// progress into <see cref="CommandsBatchOutputRenderer"/> cards.
/// </summary>
internal static class CommandsExecutionCoordinator
{
    public static async Task RunAtomicAsync(
        DaemonClient? client,
        IReadOnlyList<HostItem> targets,
        AtomicCommandItem cmd,
        ExecutionOutputTargets ui,
        IFluentDialogService? dialogService = null)
    {
        if (client is null || targets.Count == 0)
        {
            ui.EmitToast("请先在右上角选择要执行的主机");
            return;
        }

        var paramMap = new Dictionary<string, string>();
        if (cmd.Params.Count > 0)
        {
            var resolvedDialogService = ResolveDialogService(ui, dialogService);
            if (resolvedDialogService is null)
            {
                ui.EmitToast("无法定位主窗口对话框宿主，请稍后重试");
                return;
            }

            foreach (var p in cmd.Params)
            {
                string? value = await TextPromptDialog.ShowAsync(
                    resolvedDialogService,
                    $"参数：{p.Name}",
                    p.Description ?? $"请输入 {p.Name} 的值:",
                    p.DefaultValue ?? "");
                if (value is null) return;
                paramMap[p.Name] = value.Trim();
            }
        }

        ui.BatchResultsPanel.Children.Clear();
        ui.LegacyOutputBorder.Visibility = Visibility.Collapsed;
        ui.BatchResultsScroll.Visibility = Visibility.Visible;
        ui.OutputCard.Visibility = Visibility.Visible;

        bool isBatch = targets.Count > 1;
        ui.OutputTitle.Text = isBatch
            ? $"批量执行 · {cmd.Name} · 进行中 (0/{targets.Count})…"
            : $"执行输出 · {cmd.Name} @ {targets[0].Name} · 执行中…";

        var results = new HostExecResult?[targets.Count];
        int completed = 0;

        using var sem = new SemaphoreSlim(4);
        var tasks = targets.Select(async (target, idx) =>
        {
            await sem.WaitAsync();
            var sw = Stopwatch.StartNew();
            try
            {
                JsonNode? res = await client.CallRawAsync(
                    "ai.run_atomic",
                    CommandsView.BuildAtomicRunPayload(target.Id, cmd.Name, paramMap),
                    TimeSpan.FromSeconds(45));
                sw.Stop();

                string status = res?["status"]?.GetValue<string>() ?? "ok";
                int? exitCode = res?["exit_code"]?.GetValue<int?>();
                long durationMs = res?["duration_ms"]?.GetValue<long?>() ?? sw.ElapsedMilliseconds;
                var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
                string body = string.Join("\r\n", lines);
                if (string.IsNullOrWhiteSpace(body) && status is "pending_approval" or "handed_over" or "rejected" or "error" or "failed")
                    body = $"[{DisplayFormatters.FormatAiStatusLabel(status)}] {res?["error"]?.GetValue<string>() ?? "已转入安全审批/终端处理流程"}";
                else if (string.IsNullOrWhiteSpace(body))
                    body = "(无标准输出)";

                bool ok = status.Equals("ok", StringComparison.OrdinalIgnoreCase) && (exitCode is null || exitCode == 0);
                results[idx] = new HostExecResult(target, status, ok, exitCode, durationMs, body);
            }
            catch (Exception ex)
            {
                sw.Stop();
                results[idx] = new HostExecResult(target, "error", false, null, sw.ElapsedMilliseconds, ex.Message);
            }
            finally
            {
                sem.Release();
                int done = Interlocked.Increment(ref completed);
                ui.Dispatcher.Invoke(() =>
                {
                    if (isBatch)
                        ui.OutputTitle.Text = $"批量执行 · {cmd.Name} · 进行中 ({done}/{targets.Count})…";
                });
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        var finalResults = results.Where(r => r is not null).Cast<HostExecResult>().ToList();
        int okCount = finalResults.Count(r => r.IsSuccess);
        bool defaultExpanded = finalResults.Count <= 3;

        ui.BatchResultsPanel.Children.Clear();
        foreach (var r in finalResults)
            ui.BatchResultsPanel.Children.Add(CommandsBatchOutputRenderer.BuildHostExecResultCard(r, defaultExpanded || !r.IsSuccess));

        if (isBatch)
        {
            ui.OutputTitle.Text = $"批量执行 · {cmd.Name} · 成功 {okCount}/{finalResults.Count}";
            ui.EmitToast($"批量执行「{cmd.Name}」完成：成功 {okCount}/{finalResults.Count}");
        }
        else if (finalResults.Count == 1)
        {
            var single = finalResults[0];
            ui.RunOutputBox.Text = single.Output;
            ui.OutputTitle.Text = $"执行输出 · {cmd.Name} @ {single.Host.Name} · {DisplayFormatters.FormatAiStatusLabel(single.Status)}";
            ui.EmitToast($"已在 {single.Host.Name} 执行「{cmd.Name}」（{DisplayFormatters.FormatAiStatusLabel(single.Status)}）");
        }
    }

    public static async Task RunPlaybookAsync(
        DaemonClient? client,
        IReadOnlyList<HostItem> targets,
        IReadOnlyList<AtomicCommandItem> commands,
        PlaybookItem pb,
        ExecutionOutputTargets ui)
    {
        if (client is null || targets.Count == 0)
        {
            ui.EmitToast("请先在右上角选择要执行的主机");
            return;
        }
        if (pb.Steps.Count == 0)
        {
            ui.EmitToast("该组合流程暂无步骤");
            return;
        }

        ui.BatchResultsPanel.Children.Clear();
        ui.LegacyOutputBorder.Visibility = Visibility.Collapsed;
        ui.BatchResultsScroll.Visibility = Visibility.Visible;
        ui.OutputCard.Visibility = Visibility.Visible;

        bool isBatch = targets.Count > 1;
        ui.OutputTitle.Text = isBatch
            ? $"组合流程 · {pb.Name} · {targets.Count} 台主机（{pb.Steps.Count} 步）· 执行中…"
            : $"组合流程 · {pb.Name} @ {targets[0].Name}（{pb.Steps.Count} 步）· 执行中…";

        var stepRefs = pb.Steps
            .Select(s => commands.FirstOrDefault(c => c.Id == s.CommandId || c.Name == s.CommandId)?.Name ?? s.CommandId)
            .ToList();

        var hostStepUis = new Dictionary<string, PlaybookHostProgressUi>();
        foreach (var target in targets)
        {
            var (cardElement, progressUi) = CommandsBatchOutputRenderer.BuildPlaybookHostCard(target, pb, stepRefs);
            ui.BatchResultsPanel.Children.Add(cardElement);
            hostStepUis[target.Id] = progressUi;
        }

        int succeededHosts = 0;
        using var sem = new SemaphoreSlim(4);
        var hostTasks = targets.Select(async target =>
        {
            await sem.WaitAsync();
            try
            {
                var progressUi = hostStepUis[target.Id];
                bool hostFailed = false;
                int finishedSteps = 0;

                for (int i = 0; i < pb.Steps.Count; i++)
                {
                    var step = pb.Steps[i];
                    var rowUi = progressUi.Steps[i];
                    string cmdRef = stepRefs[i];

                    ui.Dispatcher.Invoke(() =>
                        rowUi.StatusPillHost.Child = CommandsBatchOutputRenderer.BuildStatusPill("执行中…", "warning"));

                    var sw = Stopwatch.StartNew();
                    try
                    {
                        JsonNode? res = await client.CallRawAsync(
                            "ai.run_atomic",
                            CommandsView.BuildAtomicRunPayload(target.Id, cmdRef, new Dictionary<string, string>()),
                            TimeSpan.FromSeconds(45));
                        sw.Stop();

                        string status = res?["status"]?.GetValue<string>() ?? "ok";
                        int? rc = res?["exit_code"]?.GetValue<int?>();
                        long dur = res?["duration_ms"]?.GetValue<long?>() ?? sw.ElapsedMilliseconds;
                        var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
                        string output = string.Join("\r\n", lines);
                        bool stepOk = status.Equals("ok", StringComparison.OrdinalIgnoreCase) && (rc is null || rc == 0);
                        if (string.IsNullOrWhiteSpace(output))
                            output = stepOk ? "(无标准输出)" : (res?["error"]?.GetValue<string>() ?? $"[{DisplayFormatters.FormatAiStatusLabel(status)}]");

                        finishedSteps++;
                        ui.Dispatcher.Invoke(() =>
                        {
                            string lbl = stepOk ? "成功" : DisplayFormatters.FormatAiStatusLabel(status);
                            string tone = stepOk ? "success" : DisplayFormatters.ResolveAiStatusTone(status);
                            if (!stepOk && tone == "success") tone = "danger";
                            rowUi.StatusPillHost.Child = CommandsBatchOutputRenderer.BuildStatusPill(lbl, tone);
                            rowUi.MetaText.Text = rc is not null ? $"exit {rc} · {dur}ms" : $"{dur}ms";
                            rowUi.OutputBox.Text = output;
                            rowUi.ToggleIcon.Visibility = Visibility.Visible;
                            bool autoExpand = !stepOk || (!isBatch && pb.Steps.Count <= 3);
                            rowUi.OutputBorder.Visibility = autoExpand ? Visibility.Visible : Visibility.Collapsed;
                            rowUi.ToggleIcon.Symbol = autoExpand ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;
                            progressUi.HostSummary.Text = $"{finishedSteps}/{pb.Steps.Count} 步完成";
                        });

                        if (!stepOk)
                        {
                            hostFailed = true;
                            if (step.StopOnError)
                            {
                                MarkSkippedSteps(ui.Dispatcher, progressUi.Steps, i + 1);
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        hostFailed = true;
                        ui.Dispatcher.Invoke(() =>
                        {
                            rowUi.StatusPillHost.Child = CommandsBatchOutputRenderer.BuildStatusPill("失败", "danger");
                            rowUi.MetaText.Text = $"{sw.ElapsedMilliseconds}ms";
                            rowUi.OutputBox.Text = ex.Message;
                            rowUi.ToggleIcon.Visibility = Visibility.Visible;
                            rowUi.OutputBorder.Visibility = Visibility.Visible;
                            rowUi.ToggleIcon.Symbol = SymbolRegular.ChevronDown20;
                        });
                        if (step.StopOnError)
                        {
                            MarkSkippedSteps(ui.Dispatcher, progressUi.Steps, i + 1);
                            break;
                        }
                    }
                }

                if (!hostFailed)
                    Interlocked.Increment(ref succeededHosts);
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(hostTasks);

        ui.OutputTitle.Text = isBatch
            ? $"组合流程 · {pb.Name} · 成功 {succeededHosts}/{targets.Count} 台主机"
            : $"组合流程 · {pb.Name} @ {targets[0].Name} · {(succeededHosts == 1 ? "全部成功" : "存在失败步骤")}";
        ui.EmitToast(isBatch
            ? $"组合流程「{pb.Name}」批量执行完成（成功 {succeededHosts}/{targets.Count}）"
            : $"组合流程「{pb.Name}」执行完成");
    }

    private static IFluentDialogService? ResolveDialogService(
        ExecutionOutputTargets ui,
        IFluentDialogService? explicitService) =>
        explicitService
        ?? (Window.GetWindow(ui.OutputCard) as MainWindow)?.DialogService
        ?? (Application.Current?.MainWindow as MainWindow)?.DialogService;

    private static void MarkSkippedSteps(Dispatcher dispatcher, IReadOnlyList<PlaybookStepRowUi> rows, int startIndex)
    {
        for (int k = startIndex; k < rows.Count; k++)
        {
            var skippedUi = rows[k];
            dispatcher.Invoke(() =>
            {
                skippedUi.StatusPillHost.Child = CommandsBatchOutputRenderer.BuildStatusPill("已跳过", "muted");
                skippedUi.MetaText.Text = "stop_on_error";
            });
        }
    }
}
