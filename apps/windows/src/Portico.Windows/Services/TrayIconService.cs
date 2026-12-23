using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Portico.Windows.Services;

/// <summary>
/// Lightweight Win32 Shell_NotifyIconW tray icon service with zero WinForms dependency.
/// Keeps background ConPTY terminals and port forwards alive when the main window is hidden.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayCallback = WmUser + 0x51;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint IdTrayIcon = 0x5054;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _iconHandle;
    private bool _added;
    private ContextMenu? _menu;
    private Action? _onOpenRequested;
    private Action? _onQuickJumpRequested;
    private Action? _onExitRequested;
    private ClientLogger? _logger;

    public bool IsAttached => _added;

    public void Attach(Window owner, Action onOpenRequested, Action onQuickJumpRequested, Action onExitRequested, ClientLogger? logger = null)
    {
        if (_added) return;
        _logger = logger;
        _onOpenRequested = onOpenRequested;
        _onQuickJumpRequested = onQuickJumpRequested;
        _onExitRequested = onExitRequested;

        _hwnd = new WindowInteropHelper(owner).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            _logger?.Warn("tray", "attach.no_hwnd", "MainWindow HWND is zero; tray icon skipped");
            return;
        }

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        _iconHandle = LoadAppIcon();
        _menu = BuildMenu();

        var data = CreateNotifyIconData("Portico — SSH Control Plane");
        _added = Shell_NotifyIconW(NimAdd, ref data);
        if (_added)
            _logger?.Info("tray", "attached", "System tray icon registered");
        else
            _logger?.Warn("tray", "attach.failed", $"Shell_NotifyIconW(NIM_ADD) failed win32_err={Marshal.GetLastWin32Error()}");
    }

    public void UpdateTooltip(string tip)
    {
        if (!_added || _hwnd == IntPtr.Zero) return;
        var data = CreateNotifyIconData(tip);
        if (!Shell_NotifyIconW(NimModify, ref data))
            _logger?.Debug("tray", "tooltip_update_failed", $"win32_err={Marshal.GetLastWin32Error()}");
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        var itemOpen = new MenuItem { Header = "打开 Portico 主窗口" };
        itemOpen.Click += (_, _) => _onOpenRequested?.Invoke();

        var itemJump = new MenuItem { Header = "快速跳转主机 (Ctrl+K)" };
        itemJump.Click += (_, _) => _onQuickJumpRequested?.Invoke();

        var itemExit = new MenuItem { Header = "退出 Portico" };
        itemExit.Click += (_, _) => _onExitRequested?.Invoke();

        menu.Items.Add(itemOpen);
        menu.Items.Add(itemJump);
        menu.Items.Add(new Separator());
        menu.Items.Add(itemExit);
        return menu;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmTrayCallback) return IntPtr.Zero;
        int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
        if (mouseMsg == WmLButtonUp || mouseMsg == WmLButtonDblClk)
        {
            _onOpenRequested?.Invoke();
            handled = true;
        }
        else if (mouseMsg == WmRButtonUp || mouseMsg == WmContextMenu)
        {
            if (_menu is not null)
            {
                SetForegroundWindow(_hwnd);
                _menu.IsOpen = true;
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    private NotifyIconData CreateNotifyIconData(string tip)
    {
        string safeTip = tip.Length > 120 ? tip[..120] : tip;
        return new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = IdTrayIcon,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _iconHandle,
            szTip = safeTip
        };
    }

    private static IntPtr LoadAppIcon()
    {
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            IntPtr hIcon = ExtractIconW(IntPtr.Zero, exePath, 0);
            if (hIcon != IntPtr.Zero && hIcon != new IntPtr(1))
                return hIcon;
        }
        return LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION fallback
    }

    public void Dispose()
    {
        if (_added && _hwnd != IntPtr.Zero)
        {
            var data = CreateNotifyIconData("");
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
