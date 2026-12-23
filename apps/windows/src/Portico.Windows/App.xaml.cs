using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.QA;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;

namespace Portico.Windows;

public partial class App : Application
{
    private ClientLogger? _logger;
    private TelemetryTracker? _telemetry;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless STA visual QA rendering mode: `Portico.exe --qa-render <output-dir>`
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i].Equals("--qa-render", StringComparison.OrdinalIgnoreCase))
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string outDir = (i + 1 < e.Args.Length)
                    ? e.Args[i + 1]
                    : Path.Combine(Path.GetTempPath(), "portico-win-qa");
                try
                {
                    OffscreenRenderer.RenderAll(outDir, this);
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    Directory.CreateDirectory(outDir);
                    File.WriteAllText(Path.Combine(outDir, "qa-error.log"), ex.ToString());
                    Shutdown(1);
                }
                return;
            }
        }

        bool agentOnly = e.Args.Any(a =>
            a.Equals("--agent-only", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        var client = new DaemonClient();
        _logger = new ClientLogger(client.DataDir, client.PipeEndpoint);
        client.AttachLogger(_logger);
        _telemetry = new TelemetryTracker(client, _logger);

        DispatcherUnhandledException += (_, args) =>
            _telemetry?.RecordCrash(args.Exception, "DispatcherUnhandledException");

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                _telemetry?.RecordCrash(ex, args.IsTerminating ? "AppDomain.UnhandledException.Terminating" : "AppDomain.UnhandledException");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _telemetry?.RecordCrash(args.Exception, "TaskScheduler.UnobservedTaskException");
            args.SetObserved();
        };

        Exit += (_, exitArgs) =>
            _logger?.Info("lifecycle", "app.exit", $"exit_code={exitArgs.ApplicationExitCode}");

        string argsSummary = e.Args.Length == 0 ? "(none)" : string.Join(" ", e.Args);
        string envSummary = "";
        try
        {
            envSummary = JsonSerializer.Serialize(_logger.CollectEnvironmentSnapshot(), PorticoJson.Options);
        }
        catch { }
        _logger.Info("lifecycle", "app.startup", $"args=[{argsSummary}] env={envSummary}");

        var prefs = UiPreferencesStore.Load(client.DataDir);
        ThemeManager.ApplyPreference(prefs.Appearance, this);

        var mainWindow = new MainWindow(client, prefs, offlineDemoMode: false, telemetry: _telemetry, startMinimizedToTray: agentOnly);
        MainWindow = mainWindow;
        if (agentOnly)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.ShowInTaskbar = false;
            mainWindow.Show();
            mainWindow.Hide();
            mainWindow.ShowInTaskbar = true;
        }
        else
        {
            mainWindow.Show();
        }
    }
}
