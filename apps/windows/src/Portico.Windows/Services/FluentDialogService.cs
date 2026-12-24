using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui;
using Wpf.Ui.Controls;

[assembly: InternalsVisibleTo("Portico.Windows.Tests")]

namespace Portico.Windows.Services;

/// <summary>Configuration for presenting a Fluent 2 <see cref="ContentDialog"/> via <see cref="IFluentDialogService"/>.</summary>
public sealed class FluentDialogOptions
{
    public string Title { get; init; } = string.Empty;
    public object? Content { get; init; }
    public string PrimaryButtonText { get; init; } = "确定";
    public string SecondaryButtonText { get; init; } = string.Empty;
    public string CloseButtonText { get; init; } = "取消";
    public ControlAppearance PrimaryButtonAppearance { get; init; } = ControlAppearance.Primary;
    public ControlAppearance SecondaryButtonAppearance { get; init; } = ControlAppearance.Secondary;
    public ControlAppearance CloseButtonAppearance { get; init; } = ControlAppearance.Secondary;
    public ContentDialogButton DefaultButton { get; init; } = ContentDialogButton.Primary;
    public bool IsPrimaryButtonEnabled { get; init; } = true;
    public bool IsSecondaryButtonEnabled { get; init; } = true;
    public bool IsFooterVisible { get; init; } = true;
    public bool AllowEscapeCancel { get; init; } = true;
    public double DialogMaxWidth { get; init; } = 560;
    public double DialogMaxHeight { get; init; } = 720;

    /// <summary>Optional synchronous validation callback invoked on <see cref="ContentDialog.Closing"/>; return false to cancel.</summary>
    public Func<ContentDialog, ContentDialogResult, bool>? ValidateBeforeClose { get; init; }
}

/// <summary>Configuration for presenting a standard confirmation <see cref="ContentDialog"/>.</summary>
public sealed class FluentConfirmOptions
{
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string ConfirmButtonText { get; init; } = "确定";
    public string CancelButtonText { get; init; } = "取消";
    public bool IsDestructive { get; init; }
    public bool AllowEscapeCancel { get; init; } = true;
    public double DialogMaxWidth { get; init; } = 440;
}

/// <summary>Typed outcome returned by <see cref="IFluentDialogService.ShowCustomDialogAsync{T}"/>.</summary>
public sealed record FluentCustomDialogResult<T>(ContentDialogResult ButtonResult, T? Value)
{
    public bool IsConfirmed => ButtonResult == ContentDialogResult.Primary;
}

/// <summary>
/// Unified async Fluent 2 dialog presentation contract backed by WPF-UI 4.3.0
/// <see cref="ContentDialogHost"/> / <see cref="IContentDialogService"/>,
/// with serialized FIFO queuing, Esc cancellation, single-ScrollViewer normalization, and WebView2 Airspace coordination.
/// </summary>
public interface IFluentDialogService
{
    bool IsHostAttached { get; }
    bool HasActiveDialog { get; }
    bool IsOverlaySuspended { get; }

    event Action<bool>? OverlaySuspensionChanged;

    void AttachHost(ContentDialogHost dialogHost);
    IDisposable RegisterOverlayParticipant(Action<bool> onOverlaySuspendedChanged);
    IDisposable RegisterTerminalBridge(TerminalBridge bridge);

    Task<ContentDialogResult> ShowDialogAsync(FluentDialogOptions options, CancellationToken cancellationToken = default);
    Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, bool allowEscapeCancel = true, CancellationToken cancellationToken = default);

    Task<bool> ShowConfirmAsync(string title, string message, string confirmText = "确定", string cancelText = "取消", bool isDestructive = false, CancellationToken cancellationToken = default);
    Task<bool> ShowConfirmAsync(FluentConfirmOptions options, CancellationToken cancellationToken = default);
    Task<FluentCustomDialogResult<T>> ShowCustomDialogAsync<T>(FluentDialogOptions options, Func<ContentDialogResult, T?> resultSelector, CancellationToken cancellationToken = default);
    Task<ContentDialogResult> ShowCustomDialogAsync(string title, object content, string primaryButtonText = "确定", string closeButtonText = "取消", string secondaryButtonText = "", bool isFooterVisible = true, double maxWidth = 560, double maxHeight = 720, bool allowEscapeCancel = true, CancellationToken cancellationToken = default);
    bool TryDismissActiveDialog(ContentDialogResult result = ContentDialogResult.None);
}

/// <summary>
/// Thread-safe Fluent 2 dialog coordinator managing a single <see cref="ContentDialogHost"/>
/// with FIFO concurrency serialization, Esc cancellation, and automatic WebView2 HWND suspension.
/// </summary>
public sealed class FluentDialogService : IFluentDialogService
{
    internal const double ScrollBarSafeRightPadding = 16.0;
    private static readonly Geometry EmptyClip = CreateEmptyClip();

    private static Geometry CreateEmptyClip()
    {
        var g = new RectangleGeometry(new Rect(0, 0, 0, 0));
        g.Freeze();
        return g;
    }

    private readonly IContentDialogService _contentDialogService;
    private readonly Func<FluentDialogOptions?, ContentDialog?, CancellationToken, Task<ContentDialogResult>>? _testPresenter;
    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<Action<bool>> _overlayParticipants = new();

    private Dispatcher? _hostDispatcher;
    private ContentDialogHost? _dialogHost;
    private FrameworkElement? _hostContainer;
    private bool _hostAttached;
    private int _waitingDialogs;
    private int _activeDialogs;
    private bool _isOverlaySuspended;
    private ContentDialog? _currentDialog;

    public FluentDialogService() : this(new ContentDialogService()) { }

    public FluentDialogService(IContentDialogService contentDialogService)
    {
        _contentDialogService = contentDialogService ?? throw new ArgumentNullException(nameof(contentDialogService));
    }

    /// <summary>Testability seam for deterministic queue, cancellation, and Airspace coordination unit tests.</summary>
    internal FluentDialogService(Func<FluentDialogOptions?, ContentDialog?, CancellationToken, Task<ContentDialogResult>> testPresenter)
    {
        _contentDialogService = new ContentDialogService();
        _testPresenter = testPresenter ?? throw new ArgumentNullException(nameof(testPresenter));
        _hostAttached = true;
    }

    public bool IsHostAttached { get { lock (_stateLock) return _hostAttached; } }
    public bool HasActiveDialog { get { lock (_stateLock) return _activeDialogs > 0; } }
    public bool IsOverlaySuspended { get { lock (_stateLock) return _isOverlaySuspended; } }

    public event Action<bool>? OverlaySuspensionChanged;

    public void AttachHost(ContentDialogHost dialogHost)
    {
        ArgumentNullException.ThrowIfNull(dialogHost);
        _contentDialogService.SetDialogHost(dialogHost);
        var container = dialogHost.Parent is FrameworkElement parentFe && parentFe.Name == "RootContentDialogContainer"
            ? parentFe
            : null;
        SetHostVisibility(container, dialogHost, visible: false);
        lock (_stateLock)
        {
            _dialogHost = dialogHost;
            _hostContainer = container;
            _hostDispatcher = dialogHost.Dispatcher;
            _hostAttached = true;
        }
    }

    public IDisposable RegisterOverlayParticipant(Action<bool> onOverlaySuspendedChanged)
    {
        ArgumentNullException.ThrowIfNull(onOverlaySuspendedChanged);
        bool alreadySuspended;
        lock (_stateLock)
        {
            _overlayParticipants.Add(onOverlaySuspendedChanged);
            alreadySuspended = _isOverlaySuspended;
        }
        if (alreadySuspended) SafeInvokeParticipant(onOverlaySuspendedChanged, true);
        return new OverlayParticipantRegistration(this, onOverlaySuspendedChanged);
    }

    public IDisposable RegisterTerminalBridge(TerminalBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        return RegisterOverlayParticipant(bridge.SuspendForOverlay);
    }

    public Task<ContentDialogResult> ShowDialogAsync(FluentDialogOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ExecuteSerializedAsync(
            ct => _testPresenter is not null
                ? _testPresenter(options, null, ct)
                : InvokeOnHostDispatcherAsync(() => PresentConfiguredDialogAsync(options, ct)),
            cancellationToken);
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, bool allowEscapeCancel = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return ExecuteSerializedAsync(
            ct => _testPresenter is not null
                ? _testPresenter(null, dialog, ct)
                : InvokeOnHostDispatcherAsync(() => PresentDialogInstanceAsync(dialog, allowEscapeCancel, validateBeforeClose: null, ct)),
            cancellationToken);
    }

    public Task<bool> ShowConfirmAsync(
        string title, string message, string confirmText = "确定", string cancelText = "取消",
        bool isDestructive = false, CancellationToken cancellationToken = default) =>
        ShowConfirmAsync(new FluentConfirmOptions
        {
            Title = title,
            Message = message,
            ConfirmButtonText = confirmText,
            CancelButtonText = cancelText,
            IsDestructive = isDestructive
        }, cancellationToken);

    public async Task<bool> ShowConfirmAsync(FluentConfirmOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialogOptions = new FluentDialogOptions
        {
            Title = options.Title, Content = options.Message,
            PrimaryButtonText = options.ConfirmButtonText, CloseButtonText = options.CancelButtonText,
            PrimaryButtonAppearance = options.IsDestructive ? ControlAppearance.Danger : ControlAppearance.Primary,
            DefaultButton = options.IsDestructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
            AllowEscapeCancel = options.AllowEscapeCancel, DialogMaxWidth = options.DialogMaxWidth
        };
        return await ShowDialogAsync(dialogOptions, cancellationToken).ConfigureAwait(false) == ContentDialogResult.Primary;
    }

    public async Task<FluentCustomDialogResult<T>> ShowCustomDialogAsync<T>(
        FluentDialogOptions options, Func<ContentDialogResult, T?> resultSelector, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(resultSelector);
        ContentDialogResult buttonResult = await ShowDialogAsync(options, cancellationToken).ConfigureAwait(false);
        return new FluentCustomDialogResult<T>(buttonResult, resultSelector(buttonResult));
    }

    public Task<ContentDialogResult> ShowCustomDialogAsync(
        string title, object content, string primaryButtonText = "确定", string closeButtonText = "取消",
        string secondaryButtonText = "", bool isFooterVisible = true, double maxWidth = 560, double maxHeight = 720,
        bool allowEscapeCancel = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return ShowDialogAsync(new FluentDialogOptions
        {
            Title = title, Content = content, PrimaryButtonText = primaryButtonText,
            SecondaryButtonText = secondaryButtonText, CloseButtonText = closeButtonText,
            IsFooterVisible = isFooterVisible, DialogMaxWidth = maxWidth, DialogMaxHeight = maxHeight,
            AllowEscapeCancel = allowEscapeCancel
        }, cancellationToken);
    }

    public bool TryDismissActiveDialog(ContentDialogResult result = ContentDialogResult.None)
    {
        ContentDialog? active;
        Dispatcher? dispatcher;
        lock (_stateLock)
        {
            active = _currentDialog;
            dispatcher = _hostDispatcher;
        }
        if (active is null) return false;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.Invoke(() => active.Hide(result));
        else
            active.Hide(result);
        return true;
    }

    /// <summary>
    /// Ensures WPF-UI 4.3.0 ContentDialog's built-in ContentScrollViewer is the sole vertical scroll host:
    /// unwraps redundant top-level ScrollViewer wrappers (e.g. HostFormDialog, VaultDialog) and disables
    /// redundant root ScrollViewers inside UserControl dialog bodies without changing Content identity.
    /// </summary>
    internal static void NormalizeDialogScrollHost(ContentDialog dialog)
    {
        if (dialog.Content is ScrollViewer topScrollViewer)
        {
            object? innerContent = topScrollViewer.Content;
            topScrollViewer.Content = null;
            dialog.Content = innerContent;
        }

        if (dialog.Content is UserControl bodyControl && bodyControl.Content is ScrollViewer bodyScrollViewer)
        {
            bodyScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            bodyScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            bodyScrollViewer.MaxHeight = double.PositiveInfinity;
        }
    }

    /// <summary>
    /// Reserves right-side gutter clearance when ContentDialog's built-in ScrollViewer displays a vertical
    /// scrollbar so WPF-UI's overlay ScrollBar never overlaps or clips input/card right borders.
    /// </summary>
    internal static void SyncDialogScrollBarClearance(ContentDialog dialog)
    {
        if (dialog.Content is not FrameworkElement contentFe)
            return;

        var outerScrollViewer = FindContentDialogScrollViewer(dialog);
        if (outerScrollViewer is null || outerScrollViewer.ComputedVerticalScrollBarVisibility != Visibility.Visible)
            return;

        double currentPaddingRight = contentFe is Control ctrl ? ctrl.Padding.Right : 0;
        double effectiveRight = contentFe.Margin.Right + currentPaddingRight;
        if (effectiveRight < ScrollBarSafeRightPadding)
        {
            double neededMarginRight = ScrollBarSafeRightPadding - currentPaddingRight;
            var m = contentFe.Margin;
            contentFe.Margin = new Thickness(m.Left, m.Top, neededMarginRight, m.Bottom);
        }
    }

    internal static ScrollViewer? FindContentDialogScrollViewer(ContentDialog dialog)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(dialog);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is ScrollViewer sv && ReferenceEquals(sv.TemplatedParent, dialog))
                return sv;
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    internal static int CountVisibleDialogScrollViewers(ContentDialog dialog)
    {
        int visibleCount = 0;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(dialog);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is ScrollViewer sv
                && sv.TemplatedParent is not TextBoxBase
                && sv.TemplatedParent is not Selector
                && sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
                && sv.ComputedVerticalScrollBarVisibility == Visibility.Visible)
            {
                visibleCount++;
            }
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return visibleCount;
    }

    private async Task<ContentDialogResult> ExecuteSerializedAsync(
        Func<CancellationToken, Task<ContentDialogResult>> showAction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsHostAttached)
            throw new InvalidOperationException(
                "FluentDialogService has no attached ContentDialogHost. Call AttachHost(RootContentDialogHost) during MainWindow initialization.");

        lock (_stateLock) { _waitingDialogs++; }

        bool gateAcquired = false;
        try
        {
            await _queueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            bool shouldNotifySuspend = false;
            lock (_stateLock)
            {
                _waitingDialogs--;
                _activeDialogs++;
                if (!_isOverlaySuspended)
                {
                    _isOverlaySuspended = true;
                    shouldNotifySuspend = true;
                }
            }
            if (shouldNotifySuspend) NotifyOverlaySuspension(true);

            return await showAction(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            bool shouldNotifyResume = false;
            lock (_stateLock)
            {
                if (gateAcquired) _activeDialogs--;
                else _waitingDialogs--;

                if (_activeDialogs == 0 && _waitingDialogs == 0 && _isOverlaySuspended)
                {
                    _isOverlaySuspended = false;
                    shouldNotifyResume = true;
                }
            }
            if (gateAcquired) _queueGate.Release();
            if (shouldNotifyResume) NotifyOverlaySuspension(false);
        }
    }

    private void RunOnHostDispatcher(Action action)
    {
        Dispatcher? dispatcher;
        lock (_stateLock) dispatcher = _hostDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }

    private Task<ContentDialogResult> InvokeOnHostDispatcherAsync(Func<Task<ContentDialogResult>> action)
    {
        Dispatcher? dispatcher;
        lock (_stateLock) dispatcher = _hostDispatcher;
        return dispatcher is null || dispatcher.CheckAccess()
            ? action()
            : dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private Task<ContentDialogResult> PresentConfiguredDialogAsync(FluentDialogOptions options, CancellationToken cancellationToken)
    {
        object? dialogContent = options.Content is string messageText
            ? new System.Windows.Controls.TextBlock
            {
                Text = messageText,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                LineHeight = 20
            }
            : options.Content;

        var dialog = new ContentDialog
        {
            Title = options.Title, Content = dialogContent,
            PrimaryButtonText = options.PrimaryButtonText, SecondaryButtonText = options.SecondaryButtonText,
            CloseButtonText = options.CloseButtonText, PrimaryButtonAppearance = options.PrimaryButtonAppearance,
            SecondaryButtonAppearance = options.SecondaryButtonAppearance, CloseButtonAppearance = options.CloseButtonAppearance,
            DefaultButton = options.DefaultButton, IsPrimaryButtonEnabled = options.IsPrimaryButtonEnabled,
            IsSecondaryButtonEnabled = options.IsSecondaryButtonEnabled, IsFooterVisible = options.IsFooterVisible,
            DialogMaxWidth = options.DialogMaxWidth, DialogMaxHeight = options.DialogMaxHeight
        };

        return PresentDialogInstanceAsync(dialog, options.AllowEscapeCancel, options.ValidateBeforeClose, cancellationToken);
    }

    private async Task<ContentDialogResult> PresentDialogInstanceAsync(
        ContentDialog dialog,
        bool allowEscapeCancel,
        Func<ContentDialog, ContentDialogResult, bool>? validateBeforeClose,
        CancellationToken cancellationToken)
    {
        NormalizeDialogScrollHost(dialog);

        ScrollViewer? hookedScrollViewer = null;
        ScrollChangedEventHandler scrollChangedHandler = (_, _) => SyncDialogScrollBarClearance(dialog);
        RoutedEventHandler loadedHandler = (_, _) =>
        {
            var sv = FindContentDialogScrollViewer(dialog);
            if (sv is not null && !ReferenceEquals(sv, hookedScrollViewer))
            {
                if (hookedScrollViewer is not null)
                    hookedScrollViewer.ScrollChanged -= scrollChangedHandler;
                hookedScrollViewer = sv;
                hookedScrollViewer.ScrollChanged += scrollChangedHandler;
            }
            SyncDialogScrollBarClearance(dialog);
        };
        SizeChangedEventHandler sizeChangedHandler = (_, _) => SyncDialogScrollBarClearance(dialog);
        dialog.Loaded += loadedHandler;
        dialog.SizeChanged += sizeChangedHandler;

        KeyEventHandler? keyDownHandler = null;
        if (allowEscapeCancel)
        {
            keyDownHandler = (_, e) =>
            {
                if (e.Key == Key.Escape && !e.Handled)
                {
                    e.Handled = true;
                    dialog.Hide(ContentDialogResult.None);
                }
            };
            dialog.KeyDown += keyDownHandler;
        }

        TypedEventHandler<ContentDialog, ContentDialogClosingEventArgs>? closingHandler = null;
        if (validateBeforeClose is not null)
        {
            closingHandler = (sender, args) =>
            {
                if (args.Result != ContentDialogResult.None && !validateBeforeClose(sender, args.Result))
                    args.Cancel = true;
            };
            dialog.Closing += closingHandler;
        }

        lock (_stateLock) { _currentDialog = dialog; }

        SetHostVisibility(_hostContainer, _dialogHost, visible: true);
        _hostContainer?.UpdateLayout();

        try
        {
            return await _contentDialogService.ShowAsync(dialog, cancellationToken);
        }
        finally
        {
            RunOnHostDispatcher(() =>
            {
                SetHostVisibility(_hostContainer, _dialogHost, visible: false);
                dialog.Loaded -= loadedHandler;
                dialog.SizeChanged -= sizeChangedHandler;
                if (hookedScrollViewer is not null)
                    hookedScrollViewer.ScrollChanged -= scrollChangedHandler;
                if (keyDownHandler is not null) dialog.KeyDown -= keyDownHandler;
                if (closingHandler is not null) dialog.Closing -= closingHandler;
            });

            lock (_stateLock)
            {
                if (ReferenceEquals(_currentDialog, dialog))
                    _currentDialog = null;
            }
        }
    }

    private static void SetHostVisibility(FrameworkElement? container, ContentDialogHost? host, bool visible)
    {
        FrameworkElement? target = container ?? host;
        if (target is null) return;
        target.Clip = visible ? null : EmptyClip;
        target.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        target.IsHitTestVisible = visible;
    }

    private void NotifyOverlaySuspension(bool suspended)
    {
        Action<bool>[] snapshot;
        Action<bool>? eventHandlers;
        lock (_stateLock)
        {
            snapshot = _overlayParticipants.ToArray();
            eventHandlers = OverlaySuspensionChanged;
        }
        foreach (var participant in snapshot) SafeInvokeParticipant(participant, suspended);
        if (eventHandlers is not null)
        {
            foreach (Delegate handler in eventHandlers.GetInvocationList())
                if (handler is Action<bool> action) SafeInvokeParticipant(action, suspended);
        }
    }

    private static void SafeInvokeParticipant(Action<bool> callback, bool suspended)
    {
        try { callback(suspended); }
        catch { }
    }

    private void UnregisterOverlayParticipant(Action<bool> callback)
    {
        lock (_stateLock) { _overlayParticipants.Remove(callback); }
    }

    private sealed class OverlayParticipantRegistration(FluentDialogService owner, Action<bool> callback) : IDisposable
    {
        private FluentDialogService? _owner = owner;
        private Action<bool>? _callback = callback;

        public void Dispose()
        {
            var o = Interlocked.Exchange(ref _owner, null);
            var c = Interlocked.Exchange(ref _callback, null);
            if (o is not null && c is not null) o.UnregisterOverlayParticipant(c);
        }
    }
}
