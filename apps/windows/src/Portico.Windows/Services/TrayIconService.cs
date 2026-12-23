using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Portico.Windows.Services;

/// <summary>
/// Lightweight Win32 Shell_NotifyIconW tray icon service with zero WinForms dependency.
/// Keeps background ConPTY terminals and port forwards alive when the main window is hidden,
/// and provides macOS Menu Bar Companion parity (live host online summary, pending approvals/2FA,
/// active JIT status, and emergency Revoke-All JIT).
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
    private MenuItem? _itemStatusHeader;
    private MenuItem? _itemPendingSummary;
    private MenuItem? _itemActiveJit;
    private MenuItem? _itemRevokeAllJit;
    private Action? _onOpenRequested;
    private Action? _onQuickJumpRequested;
    private Action? _onExitRequested;
    private ClientLogger? _logger;

    private int _onlineHosts;
    private int _totalHosts;
    private int _pendingApprovals;
    private int _pendingKbi;
    private int _activeJitCount;
    private bool _hasCompanionStatus;

    public bool IsAttached => _added;

    public event Action? ShowMainWindowRequested;
    public event Action? QuickJumpRequested;
    public event Action? RefreshRequested;
    public event Action? ExitRequested;
    public event Action? RevokeAllJitRequested;
    public event Action? OpenAiCenterRequested;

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

        var data = CreateNotifyIconData(BuildCompanionTooltip());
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

    public void UpdateStatus(string statusLine)
    {
        UpdateTooltip(string.IsNullOrWhiteSpace(statusLine) ? "Portico — SSH Control Plane" : statusLine);
        if (_menu is null || _itemStatusHeader is null) return;
        RunOnMenuThread(() =>
        {
            if (_itemStatusHeader is not null && !string.IsNullOrWhiteSpace(statusLine))
                _itemStatusHeader.Header = statusLine;
        });
    }

    public void UpdateCompanionStatus(
        int onlineHosts,
        int totalHosts,
        int pendingApprovals,
        int pendingKbi,
        int activeJitCount)
    {
        _onlineHosts = Math.Max(0, onlineHosts);
        _totalHosts = Math.Max(0, totalHosts);
        _pendingApprovals = Math.Max(0, pendingApprovals);
        _pendingKbi = Math.Max(0, pendingKbi);
        _activeJitCount = Math.Max(0, activeJitCount);
        _hasCompanionStatus = true;

        UpdateTooltip(BuildCompanionTooltip());
        RunOnMenuThread(SyncCompanionMenuItems);
    }

    private string BuildCompanionTooltip()
    {
        if (!_hasCompanionStatus)
            return "Portico — SSH Control Plane";

        var parts = new List<string> { "Portico" };
        if (_totalHosts > 0)
            parts.Add($"{_onlineHosts}/{_totalHosts} 在线");
        if (_pendingApprovals > 0)
            parts.Add($"{_pendingApprovals} 待审批");
        if (_pendingKbi > 0)
            parts.Add($"{_pendingKbi} 2FA");
        if (_activeJitCount > 0)
            parts.Add($"{_activeJitCount} JIT");

        return parts.Count == 1 ? "Portico — SSH Control Plane" : string.Join(" · ", parts);
    }

    private void SyncCompanionMenuItems()
    {
        if (_itemStatusHeader is not null)
        {
            _itemStatusHeader.Header = _hasCompanionStatus
                ? $"在线主机: {_onlineHosts}/{_totalHosts}"
                : "在线主机: 正在检测…";
        }

        if (_itemPendingSummary is not null)
        {
            if (_pendingApprovals > 0 && _pendingKbi > 0)
            {
                _itemPendingSummary.Header = $"待审批: {_pendingApprovals} · 2FA 验证: {_pendingKbi}";
                _itemPendingSummary.IsEnabled = true;
            }
            else if (_pendingApprovals > 0)
            {
                _itemPendingSummary.Header = $"待审批: {_pendingApprovals}";
                _itemPendingSummary.IsEnabled = true;
            }
            else if (_pendingKbi > 0)
            {
                _itemPendingSummary.Header = $"2FA 验证: {_pendingKbi}";
                _itemPendingSummary.IsEnabled = true;
            }
            else
            {
                _itemPendingSummary.Header = "待审批: 0 · 2FA 验证: 0";
                _itemPendingSummary.IsEnabled = false;
            }
        }

        if (_itemActiveJit is not null)
            _itemActiveJit.Header = $"活跃 JIT 免审: {_activeJitCount}";

        if (_itemRevokeAllJit is not null)
            _itemRevokeAllJit.IsEnabled = _activeJitCount > 0;
    }

    private void RunOnMenuThread(Action action)
    {
        if (_menu is null) return;
        if (_menu.Dispatcher.CheckAccess())
            action();
        else
            _menu.Dispatcher.BeginInvoke(action);
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();

        _itemStatusHeader = new MenuItem { Header = "在线主机: 正在检测…", IsEnabled = false };

        _itemPendingSummary = new MenuItem { Header = "待审批: 0 · 2FA 验证: 0", IsEnabled = false };
        _itemPendingSummary.Click += (_, _) =>
        {
            if (_pendingApprovals > 0 && OpenAiCenterRequested is not null)
            {
                OpenAiCenterRequested.Invoke();
            }
            else
            {
                InvokeShowMainWindow();
            }
        };

        _itemActiveJit = new MenuItem { Header = "活跃 JIT 免审: 0", IsEnabled = false };

        _itemRevokeAllJit = new MenuItem { Header = "急停：撤销全部 JIT", IsEnabled = false };
        _itemRevokeAllJit.Click += (_, _) => RevokeAllJitRequested?.Invoke();

        var itemOpen = new MenuItem { Header = "打开 Portico 主窗口" };
        itemOpen.Click += (_, _) => InvokeShowMainWindow();

        var itemAiCenter = new MenuItem { Header = "AI 接入与安全审批" };
        itemAiCenter.Click += (_, _) =>
        {
            if (OpenAiCenterRequested is not null)
                OpenAiCenterRequested.Invoke();
            else
                InvokeShowMainWindow();
        };

        var itemJump = new MenuItem { Header = "快速跳转主机 (Ctrl+K)" };
        itemJump.Click += (_, _) =>
        {
            _onQuickJumpRequested?.Invoke();
            QuickJumpRequested?.Invoke();
        };

        var itemRefresh = new MenuItem { Header = "刷新主机状态" };
        itemRefresh.Click += (_, _) => RefreshRequested?.Invoke();

        var itemExit = new MenuItem { Header = "退出 Portico" };
        itemExit.Click += (_, _) =>
        {
            _onExitRequested?.Invoke();
            ExitRequested?.Invoke();
        };

        menu.Items.Add(_itemStatusHeader);
        menu.Items.Add(_itemPendingSummary);
        menu.Items.Add(_itemActiveJit);
        menu.Items.Add(_itemRevokeAllJit);
        menu.Items.Add(new Separator());
        menu.Items.Add(itemOpen);
        menu.Items.Add(itemAiCenter);
        menu.Items.Add(itemJump);
        menu.Items.Add(itemRefresh);
        menu.Items.Add(new Separator());
        menu.Items.Add(itemExit);

        SyncCompanionMenuItems();
        return menu;
    }

    private void InvokeShowMainWindow()
    {
        _onOpenRequested?.Invoke();
        ShowMainWindowRequested?.Invoke();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmTrayCallback) return IntPtr.Zero;
        int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
        if (mouseMsg == WmLButtonUp || mouseMsg == WmLButtonDblClk)
        {
            InvokeShowMainWindow();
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
