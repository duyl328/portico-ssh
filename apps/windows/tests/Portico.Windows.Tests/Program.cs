using Portico.Windows.Tests;

int passed = 0;
int failed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"Assertion failed: {message}");
}

async Task RunTest(string name, Func<Task> body)
{
    try
    {
        await body();
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        failed++;
    }
}

Console.WriteLine("Running Portico.Windows unit, DPAPI, ConPTY, Named Pipe IPC & STA UI Automation tests...");

await CoreProtocolAndStorageTests.RunAllAsync(RunTest, Assert);
await ModelsDecompositionAndLineLimitTests.RunAllAsync(RunTest, Assert);
await DaemonSchemaAndSecurityTests.RunAllAsync(RunTest, Assert);
await FluentDialogAndOverlayTests.RunAllAsync(RunTest, Assert);
await CoreDialogsTests.RunUnitTestsAsync(RunTest, Assert);
await FileAndVaultDialogsTests.RunUnitTestsAsync(RunTest, Assert);
await MainShellContentDialogWiringTests.RunUnitTestsAsync(RunTest, Assert);
await FilesCommandsDialogAndQaRenderTests.RunUnitTestsAsync(RunTest, Assert);
await FullPageHitTestAndFlowTests.RunUnitTestsAsync(RunTest, Assert);

await RunTest("WPF STA CardRow narrow truncation (Grid Auto/*/Auto) & read-only service single log button", () =>
{
    CardRowTruncationAndActionTests.RunAll(Assert);
    return Task.CompletedTask;
});

await RunTest("WPF STA UI Automation: Full-page HitTest, dynamic sidebar, Compact rail, SelectorBar, SFTP, Docker, ContentDialog Airspace & QA renders", () =>
{
    UiAutomationTests.RunAll(Assert);
    return Task.CompletedTask;
});

Console.WriteLine($"\nResult: {passed} passed, {failed} failed.");
Environment.Exit(failed == 0 ? 0 : 1);
