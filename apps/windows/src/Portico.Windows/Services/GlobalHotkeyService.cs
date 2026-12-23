using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Portico.Windows.Services;

/// <summary>
/// Registers a system-wide Win32 global hotkey (<c>RegisterHotKey</c>) so users can summon or
/// hide Portico from any Windows application with a single chord (e.g. Ctrl+Alt+P).
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0x5054; // 'PT'
    private const int WmHotkey = 0x0312;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    public static readonly IReadOnlyList<string> Presets =
    [
        "Ctrl+Alt+P",
        "Ctrl+Shift+P",
        "Alt+Space",
        "Ctrl+Alt+T"
    ];

    private HwndSource? _source;
    private IntPtr _hwnd;
    private Action? _callback;
    private ClientLogger? _logger;
    private bool _registered;

    public bool IsRegistered => _registered;

    public void Attach(Window window, Action onTriggered, ClientLogger? logger = null)
    {
        _logger = logger;
        _callback = onTriggered;
        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            _logger?.Warn("hotkey", "attach.no_hwnd", "MainWindow HWND is zero; global hotkey disabled");
            return;
        }
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    public bool Configure(bool enabled, string preset)
    {
        Unregister();
        if (!enabled || _hwnd == IntPtr.Zero)
            return true;

        var (mods, vk) = ParsePreset(preset);
        _registered = RegisterHotKey(_hwnd, HotkeyId, mods | ModNoRepeat, vk);
        if (_registered)
            _logger?.Info("hotkey", "registered", $"preset={preset}");
        else
            _logger?.Warn("hotkey", "register_failed", $"preset={preset} win32_err={Marshal.GetLastWin32Error()}");
        return _registered;
    }

    public static (uint Modifiers, uint VirtualKey) ParsePreset(string preset)
    {
        return (preset ?? "").Trim().ToUpperInvariant() switch
        {
            "CTRL+SHIFT+P" => (ModControl | ModShift, 0x50),
            "ALT+SPACE" => (ModAlt, 0x20),
            "CTRL+ALT+T" => (ModControl | ModAlt, 0x54),
            _ => (ModControl | ModAlt, 0x50) // Ctrl+Alt+P
        };
    }

    public static void ToggleWindow(Window window)
    {
        if (window.IsVisible && window.IsActive && window.WindowState != WindowState.Minimized)
        {
            window.Hide();
            return;
        }
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _callback?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotkeyId);
            _registered = false;
        }
    }

    public void Dispose()
    {
        Unregister();
        _source?.RemoveHook(WndProc);
        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
