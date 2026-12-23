using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Themes;

namespace Portico.Windows.Services;

/// <summary>
/// Bridges raw ConPTY byte streams with an offline xterm.js WebView2 instance,
/// while retaining static framing helpers for bounded VT scrollback replay,
/// ANSI 16-color theme payloads, and in-terminal buffer search.
/// </summary>
public sealed class TerminalBridge : IDisposable
{
    public const int DefaultMaxRawBytes = 256 * 1024;
    public const int DefaultKeepRawBytes = 192 * 1024;

    private static Task<CoreWebView2Environment>? _sharedEnvironmentTask;

    private WebView2? _webView;
    private Panel? _hostContainer;
    private Border? _overlayBackdrop;
    private Color _backdropColor = Color.FromRgb(0x15, 0x17, 0x1C);
    private bool _isSuspendedForOverlay;
    private bool _initStarted;
    private bool _ready;
    private bool _failed;
    private bool _disposed;
    private short _cols = 120;
    private short _rows = 32;

    public WebView2? WebView => _webView;
    public Border? OverlayBackdrop => _overlayBackdrop;
    public bool IsReady => _ready;
    public bool IsFailed => _failed;
    public bool IsSuspendedForOverlay => _isSuspendedForOverlay;
    public short Cols => _cols;
    public short Rows => _rows;

    public event Action<short, short>? Ready;
    public event Action<string>? InputReceived;
    public event Action<short, short>? Resized;
    public event Action<int, int>? SearchResultChanged;
    public event Action? OpenSearchRequested;
    public event Action? InitFailed;
    public event Action<bool>? OverlaySuspensionChanged;

    public async Task EnsureInitializedAsync(Panel hostContainer, TerminalPaletteSpec initialPalette)
    {
        if (_disposed || _failed || _initStarted)
            return;

        string assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Terminal");
        if (!File.Exists(Path.Combine(assetsDir, "terminal.html")))
        {
            _failed = true;
            InitFailed?.Invoke();
            return;
        }

        _initStarted = true;
        _hostContainer = hostContainer;
        _backdropColor = initialPalette.Background;
        try
        {
            var backdrop = CreateBackdropBorder(_backdropColor);
            var wv = new WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(
                    initialPalette.Background.R,
                    initialPalette.Background.G,
                    initialPalette.Background.B)
            };
            Panel.SetZIndex(backdrop, 0);
            Panel.SetZIndex(wv, 1);

            _overlayBackdrop = backdrop;
            _webView = wv;
            hostContainer.Children.Clear();
            hostContainer.Children.Add(backdrop);
            hostContainer.Children.Add(wv);
            hostContainer.Visibility = Visibility.Visible;
            ApplyOverlayVisibility();

            var env = await GetOrCreateEnvironmentAsync();
            if (_disposed)
                return;

            await wv.EnsureCoreWebView2Async(env);
            if (_disposed || wv.CoreWebView2 is null)
                return;

            wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
            wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
            wv.CoreWebView2.Settings.IsZoomControlEnabled = false;

            wv.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "portico.local",
                assetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            wv.CoreWebView2.Navigate("https://portico.local/terminal.html");
        }
        catch
        {
            _failed = true;
            _ready = false;
            InitFailed?.Invoke();
        }
    }

    private static Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync()
    {
        if (_sharedEnvironmentTask is not null && !_sharedEnvironmentTask.IsFaulted && !_sharedEnvironmentTask.IsCanceled)
            return _sharedEnvironmentTask;

        string userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Portico", "webview2");
        Directory.CreateDirectory(userDataDir);
        _sharedEnvironmentTask = CoreWebView2Environment.CreateAsync(null, userDataDir);
        return _sharedEnvironmentTask;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed)
            return;
        HandleWebMessageJson(e.WebMessageAsJson);
    }

    public void HandleWebMessageJson(string webMessageJson)
    {
        try
        {
            var msg = JsonNode.Parse(webMessageJson);
            string? type = msg?["type"]?.GetValue<string>();
            if (string.IsNullOrEmpty(type))
                return;

            switch (type)
            {
                case "ready":
                    _ready = true;
                    _cols = (short)Math.Clamp(msg?["cols"]?.GetValue<int>() ?? 120, 20, 400);
                    _rows = (short)Math.Clamp(msg?["rows"]?.GetValue<int>() ?? 32, 6, 150);
                    Ready?.Invoke(_cols, _rows);
                    break;

                case "input":
                    string? data = msg?["data"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(data))
                        InputReceived?.Invoke(data);
                    break;

                case "resize":
                    _cols = (short)Math.Clamp(msg?["cols"]?.GetValue<int>() ?? _cols, 20, 400);
                    _rows = (short)Math.Clamp(msg?["rows"]?.GetValue<int>() ?? _rows, 6, 150);
                    Resized?.Invoke(_cols, _rows);
                    break;

                case "search_result":
                    int matchIndex = msg?["matchIndex"]?.GetValue<int>() ?? 0;
                    int totalMatches = msg?["totalMatches"]?.GetValue<int>() ?? 0;
                    SearchResultChanged?.Invoke(matchIndex, totalMatches);
                    break;

                case "open_search":
                    OpenSearchRequested?.Invoke();
                    break;
            }
        }
        catch { }
    }

    public void PostMessage(string jsonMessage)
    {
        if (_disposed || !_ready || _webView?.CoreWebView2 is null)
            return;
        try
        {
            _webView.CoreWebView2.PostWebMessageAsJson(jsonMessage);
        }
        catch { }
    }

    public void Write(byte[] rawBytes) => PostMessage(BuildWriteMessage(rawBytes));

    public void ResetAndWrite(byte[] rawBytes) => PostMessage(BuildResetAndWriteMessage(rawBytes));

    public void Clear() => PostMessage(BuildClearMessage());

    public void Focus() => PostMessage(BuildFocusMessage());

    public void Fit() => PostMessage(BuildFitMessage());

    public void ApplyTheme(TerminalPaletteSpec palette, double fontSize)
    {
        _backdropColor = palette.Background;
        if (_overlayBackdrop is not null)
        {
            RunOnUiThread(_overlayBackdrop, () =>
            {
                if (_overlayBackdrop is not null)
                    _overlayBackdrop.Background = CreateFrozenBrush(_backdropColor);
            });
        }
        if (_webView is not null)
        {
            _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(
                palette.Background.R,
                palette.Background.G,
                palette.Background.B);
        }
        if (_ready)
            PostMessage(BuildThemeMessage(palette, fontSize));
    }

    /// <summary>
    /// Lightweight Airspace coordination for modal WPF overlays (e.g. Fluent 2 ContentDialog).
    /// Hides or restores only the native WebView2 HWND while keeping the ConPTY session and xterm.js
    /// state completely intact behind a flicker-free dark placeholder backdrop.
    /// </summary>
    public void SuspendForOverlay(bool suspended)
    {
        if (_disposed || _isSuspendedForOverlay == suspended)
            return;

        _isSuspendedForOverlay = suspended;

        if (_webView is not null)
        {
            RunOnUiThread(_webView, ApplyOverlayVisibility);
        }
        else if (_overlayBackdrop is not null)
        {
            RunOnUiThread(_overlayBackdrop, ApplyOverlayVisibility);
        }

        OverlaySuspensionChanged?.Invoke(suspended);
    }

    private void ApplyOverlayVisibility()
    {
        if (_disposed)
            return;

        bool isGridHost = _hostContainer is Grid;

        if (_overlayBackdrop is not null)
        {
            _overlayBackdrop.Background = CreateFrozenBrush(_backdropColor);
            _overlayBackdrop.Visibility = isGridHost || _isSuspendedForOverlay
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_webView is not null)
        {
            _webView.Visibility = _isSuspendedForOverlay
                ? (isGridHost ? Visibility.Hidden : Visibility.Collapsed)
                : Visibility.Visible;
        }
    }

    private static Border CreateBackdropBorder(Color color)
    {
        return new Border
        {
            Background = CreateFrozenBrush(color),
            IsHitTestVisible = false,
            Visibility = Visibility.Visible
        };
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void RunOnUiThread(DependencyObject target, Action action)
    {
        var dispatcher = target.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }

    public void Search(string query, bool backward = false, bool caseSensitive = false)
        => PostMessage(BuildSearchMessage(query, backward, caseSensitive));

    public void ClearSearch()
        => PostMessage(BuildClearSearchMessage());

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _ready = false;
        _isSuspendedForOverlay = false;
        try
        {
            if (_webView?.CoreWebView2 is not null)
                _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            _webView?.Dispose();
        }
        catch { }
        _webView = null;
        _overlayBackdrop = null;
        _hostContainer = null;
    }

    // -------------------------------------------------------------------------
    // Static Protocol & Buffer Helpers (preserved for direct usage & unit tests)
    // -------------------------------------------------------------------------

    public static string BuildWriteMessage(byte[] rawBytes)
        => JsonSerializer.Serialize(new { type = "write", data = Convert.ToBase64String(rawBytes) });

    public static string BuildWriteTextMessage(string text)
        => BuildWriteMessage(Encoding.UTF8.GetBytes(text));

    public static string BuildResetAndWriteMessage(byte[] rawBytes)
        => JsonSerializer.Serialize(new { type = "reset_and_write", data = Convert.ToBase64String(rawBytes) });

    public static string BuildClearMessage() => """{"type":"clear"}""";

    public static string BuildFocusMessage() => """{"type":"focus"}""";

    public static string BuildFitMessage() => """{"type":"fit"}""";

    public static string BuildSearchMessage(string query, bool backward = false, bool caseSensitive = false)
        => JsonSerializer.Serialize(new
        {
            type = "search",
            query = query ?? "",
            direction = backward ? "prev" : "next",
            caseSensitive
        });

    public static string BuildClearSearchMessage() => """{"type":"search_clear"}""";

    public static string BuildThemeMessage(TerminalPaletteSpec palette, double fontSize)
    {
        var theme = palette.IsLight
            ? new Dictionary<string, string>
            {
                ["background"] = ToHex(palette.Background),
                ["foreground"] = ToHex(palette.Foreground),
                ["cursor"] = ToHex(palette.Caret),
                ["cursorAccent"] = ToHex(palette.Background),
                ["selectionBackground"] = "rgba(14, 116, 144, 0.22)",
                ["black"] = "#1E2430",
                ["red"] = "#C53030",
                ["green"] = "#059669",
                ["yellow"] = "#B7791F",
                ["blue"] = "#2563EB",
                ["magenta"] = "#9333EA",
                ["cyan"] = "#0E7490",
                ["white"] = "#CBD5E1",
                ["brightBlack"] = "#64748B",
                ["brightRed"] = "#DC2626",
                ["brightGreen"] = "#10B981",
                ["brightYellow"] = "#D97706",
                ["brightBlue"] = "#3B82F6",
                ["brightMagenta"] = "#A855F7",
                ["brightCyan"] = "#06B6D4",
                ["brightWhite"] = "#0F172A"
            }
            : new Dictionary<string, string>
            {
                ["background"] = ToHex(palette.Background),
                ["foreground"] = ToHex(palette.Foreground),
                ["cursor"] = ToHex(palette.Caret),
                ["cursorAccent"] = ToHex(palette.Background),
                ["selectionBackground"] = "rgba(115, 204, 199, 0.28)",
                ["black"] = "#1E293B",
                ["red"] = "#F87171",
                ["green"] = "#34D399",
                ["yellow"] = "#FBBF24",
                ["blue"] = "#60A5FA",
                ["magenta"] = "#C084FC",
                ["cyan"] = "#22D3EE",
                ["white"] = "#E2E8F0",
                ["brightBlack"] = "#64748B",
                ["brightRed"] = "#FCA5A5",
                ["brightGreen"] = "#6EE7B7",
                ["brightYellow"] = "#FDE68A",
                ["brightBlue"] = "#93C5FD",
                ["brightMagenta"] = "#D8B4FE",
                ["brightCyan"] = "#67E8F9",
                ["brightWhite"] = "#F8FAFC"
            };

        return JsonSerializer.Serialize(new
        {
            type = "theme",
            fontSize = Math.Clamp(fontSize, 10, 24),
            theme
        });
    }

    public static void AppendBoundedBytes(List<byte> buffer, ReadOnlySpan<byte> chunk, int maxBytes = DefaultMaxRawBytes, int keepBytes = DefaultKeepRawBytes)
    {
        if (chunk.Length == 0) return;
        for (int i = 0; i < chunk.Length; i++)
            buffer.Add(chunk[i]);
        if (buffer.Count > maxBytes)
        {
            int removeCount = buffer.Count - Math.Min(keepBytes, maxBytes);
            if (removeCount > 0)
                buffer.RemoveRange(0, removeCount);
        }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static List<int> FindPlainTextMatches(string? text, string? query)
    {
        var hits = new List<int>();
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
            return hits;
        int idx = 0;
        int step = Math.Max(1, query.Length);
        while (idx <= text.Length - query.Length)
        {
            int found = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;
            hits.Add(found);
            idx = found + step;
        }
        return hits;
    }

    public static string ResolvePorticoCliPath()
    {
        string? selfPath = Environment.ProcessPath;
        bool IsSafeCli(string path) =>
            File.Exists(path) &&
            (selfPath is null || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase));

        string? daemon = DaemonClient.FindDaemonBinary();
        if (daemon is not null)
        {
            string sibling = Path.Combine(Path.GetDirectoryName(daemon) ?? "", "portico.exe");
            if (IsSafeCli(sibling)) return sibling;
        }

        string relBin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "bin", "portico.exe"));
        if (IsSafeCli(relBin)) return relBin;

        string localBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Portico", "bin", "portico.exe");
        if (IsSafeCli(localBin)) return localBin;

        return "portico.exe";
    }
}
