using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

internal static class FluentDialogAndOverlayTests
{
    public static async Task RunAllAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("FluentDialogService serializes concurrent dialogs FIFO and coordinates WebView2 Airspace without flicker", async () =>
        {
            var events = new List<string>();
            var tcs1 = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs2 = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int callIndex = 0;

            var svc = new FluentDialogService(async (opts, _, ct) =>
            {
                int idx = Interlocked.Increment(ref callIndex);
                events.Add($"open:{idx}:{opts?.Title}");
                if (idx == 1)
                {
                    dialog1Started.TrySetResult();
                    return await tcs1.Task.WaitAsync(ct);
                }

                dialog2Started.TrySetResult();
                return await tcs2.Task.WaitAsync(ct);
            });

            using var bridge = new TerminalBridge();
            using var sub = svc.RegisterTerminalBridge(bridge);
            bridge.OverlaySuspensionChanged += s => events.Add($"bridge:{(s ? "suspend" : "resume")}");

            var task1 = svc.ShowConfirmAsync("Delete Host", "Are you sure?", isDestructive: true);
            await dialog1Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            assert(svc.HasActiveDialog, "dialog 1 should be active");
            assert(svc.IsOverlaySuspended, "overlay should be suspended while dialog 1 is open");
            assert(bridge.IsSuspendedForOverlay, "TerminalBridge should be suspended while dialog 1 is open");

            // Queue a second dialog concurrently before dialog 1 closes.
            var task2 = svc.ShowCustomDialogAsync(
                new FluentDialogOptions { Title = "Edit Host", PrimaryButtonText = "Save" },
                res => res == ContentDialogResult.Primary ? "saved-payload" : null);

            await Task.Delay(30);
            assert(!dialog2Started.Task.IsCompleted, "dialog 2 must wait in FIFO queue while dialog 1 is open");

            tcs1.SetResult(ContentDialogResult.Primary);
            bool confirmed1 = await task1.WaitAsync(TimeSpan.FromSeconds(3));
            assert(confirmed1, "dialog 1 confirm result should be true");

            await dialog2Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            assert(svc.IsOverlaySuspended, "overlay must stay continuously suspended across queued dialogs");
            assert(bridge.IsSuspendedForOverlay, "TerminalBridge must not flicker resume between queued dialogs");

            tcs2.SetResult(ContentDialogResult.Primary);
            var result2 = await task2.WaitAsync(TimeSpan.FromSeconds(3));
            assert(result2.IsConfirmed && result2.Value == "saved-payload", "custom dialog typed result");

            assert(!svc.HasActiveDialog, "no dialog should be active after queue drains");
            assert(!svc.IsOverlaySuspended, "overlay must resume after all dialogs close");
            assert(!bridge.IsSuspendedForOverlay, "TerminalBridge must resume after all dialogs close");

            // Verify exact sequence: suspend once before dialog 1, resume once after dialog 2.
            assert(events.Count(e => e == "bridge:suspend") == 1, $"expected 1 suspend transition, got: {string.Join(",", events)}");
            assert(events.Count(e => e == "bridge:resume") == 1, $"expected 1 resume transition, got: {string.Join(",", events)}");
        });

        await runTest("FluentDialogService restores overlay on cancellation and exception", async () =>
        {
            var svc = new FluentDialogService((_, _, ct) =>
            {
                if (ct.IsCancellationRequested)
                    return Task.FromCanceled<ContentDialogResult>(ct);
                throw new InvalidOperationException("simulated presenter error");
            });

            using var bridge = new TerminalBridge();
            using var sub = svc.RegisterTerminalBridge(bridge);

            bool threw = false;
            try
            {
                await svc.ShowConfirmAsync("Fail Test", "Should recover overlay");
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            assert(threw, "presenter exception should propagate");
            assert(!svc.HasActiveDialog, "active dialog count must reset on error");
            assert(!svc.IsOverlaySuspended, "overlay must resume on error");
            assert(!bridge.IsSuspendedForOverlay, "TerminalBridge must resume on error");

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool canceled = false;
            try
            {
                await svc.ShowConfirmAsync("Canceled", "Pre-canceled", cancellationToken: cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            assert(canceled, "pre-canceled token should throw OperationCanceledException");
            assert(!svc.IsOverlaySuspended && !bridge.IsSuspendedForOverlay, "pre-canceled call must not suspend overlay");
        });

        await runTest("TerminalBridge.SuspendForOverlay toggles state idempotently without destroying session or xterm state", () =>
        {
            using var bridge = new TerminalBridge();
            int transitions = 0;
            bridge.OverlaySuspensionChanged += _ => transitions++;

            assert(!bridge.IsSuspendedForOverlay, "initial suspended state should be false");
            bridge.SuspendForOverlay(true);
            bridge.SuspendForOverlay(true); // idempotent no-op
            assert(bridge.IsSuspendedForOverlay, "should be suspended");
            assert(transitions == 1, $"duplicate suspend should not re-fire event (got {transitions})");

            // Verify protocol/state remains usable while suspended.
            bridge.HandleWebMessageJson("""{"type":"ready","cols":132,"rows":40}""");
            assert(bridge.IsReady && bridge.Cols == 132 && bridge.Rows == 40, "SuspendForOverlay must preserve xterm ready/dimensions");

            bridge.SuspendForOverlay(false);
            bridge.SuspendForOverlay(false); // idempotent no-op
            assert(!bridge.IsSuspendedForOverlay, "should be resumed");
            assert(transitions == 2, $"expected 2 transitions total (got {transitions})");
            assert(bridge.IsReady && bridge.Cols == 132 && bridge.Rows == 40, "resume must preserve xterm ready/dimensions");
            return Task.CompletedTask;
        });

        await runTest("FluentDialogService attaches real WPF ContentDialogHost on STA thread", () =>
        {
            Exception? staError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var host = new ContentDialogHost();
                    var svc = new FluentDialogService();
                    assert(!svc.IsHostAttached, "unattached initially");
                    svc.AttachHost(host);
                    assert(svc.IsHostAttached, "host should be attached");

                    var hostGrid = new Grid();
                    using var bridge = new TerminalBridge();
                    using var sub = svc.RegisterTerminalBridge(bridge);
                    bridge.SuspendForOverlay(true);
                    assert(bridge.IsSuspendedForOverlay, "STA bridge suspend");
                    bridge.SuspendForOverlay(false);
                    assert(!bridge.IsSuspendedForOverlay, "STA bridge resume");
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(10));
            if (staError is not null)
                throw staError;
            return Task.CompletedTask;
        });

        await runTest("T-305b Security & Auth dialogs route native ContentDialog through FluentDialogService with WebView2 Airspace sync",
            () => SecurityAuthDialogsTests.VerifyFluentDialogServiceIntegrationAsync(assert));
    }
}
