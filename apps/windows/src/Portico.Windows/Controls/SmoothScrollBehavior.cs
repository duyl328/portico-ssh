using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Portico.Windows.Controls;

/// <summary>
/// Hardware-vsync-locked smooth momentum scrolling for WPF ScrollViewers.
/// Eliminates choppy 3-line jumps, preserves nested bubble-up when a child can't scroll,
/// and adapts smoothly to both high-refresh displays (60/120/144/240Hz) and precision touchpads.
/// </summary>
public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty AnimatorProperty =
        DependencyProperty.RegisterAttached("Animator", typeof(ScrollAnimator), typeof(SmoothScrollBehavior));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    /// <summary>
    /// Snaps a WPF logical scroll offset to the nearest physical device pixel for the active
    /// monitor DPI so scrolled text never rests on fractional pixels (subpixel blur trap at 125%/150%/175%).
    /// </summary>
    public static double SnapOffsetToDevicePixels(double offset, double dpiScale)
    {
        double scale = Math.Max(1.0, dpiScale);
        return Math.Round(offset * scale, MidpointRounding.AwayFromZero) / scale;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;

        if ((bool)e.NewValue)
        {
            if (sv.GetValue(AnimatorProperty) is not ScrollAnimator)
            {
                var animator = new ScrollAnimator(sv);
                sv.SetValue(AnimatorProperty, animator);
            }
        }
        else if (sv.GetValue(AnimatorProperty) is ScrollAnimator existing)
        {
            existing.Detach();
            sv.ClearValue(AnimatorProperty);
        }
    }

    private sealed class ScrollAnimator
    {
        private readonly ScrollViewer _sv;
        private double _targetOffset;
        private double _dpiY = 1.0;
        private bool _animating;
        private long _lastTick;
        private static readonly double TickToSeconds = 1.0 / Stopwatch.Frequency;

        public ScrollAnimator(ScrollViewer sv)
        {
            _sv = sv;
            _sv.PreviewMouseWheel += OnPreviewMouseWheel;
            _sv.ScrollChanged += OnScrollChanged;
            _sv.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            StopAnimation();
            _sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            _sv.ScrollChanged -= OnScrollChanged;
            _sv.Unloaded -= OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => StopAnimation();

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // Keep target synced when user drags scrollbar thumb or scrolls programmatically.
            if (!_animating)
                _targetOffset = _sv.VerticalOffset;
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // Skip single-line TextBox internal hosts or non-scrollable regions so outer page scrolls smoothly.
            if (_sv.ScrollableHeight <= 0.5)
                return;
            if (_sv.TemplatedParent is TextBoxBase tb && !tb.AcceptsReturn)
                return;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                return;

            // Precision trackpad sends small frequent deltas (e.g. 15..40); classic mouse wheel sends 120.
            double detentRatio = e.Delta / 120.0;
            double pixelsPerDetent = Math.Abs(e.Delta) < 60 ? 72.0 : 108.0;
            double deltaPx = -detentRatio * pixelsPerDetent;

            // If already at boundary and scrolling further past it, let outer ScrollViewer take over.
            double currentBase = _animating ? _targetOffset : _sv.VerticalOffset;
            if ((deltaPx < 0 && currentBase <= 0.5) || (deltaPx > 0 && currentBase >= _sv.ScrollableHeight - 0.5))
                return;

            _targetOffset = Math.Clamp(currentBase + deltaPx, 0.0, _sv.ScrollableHeight);
            e.Handled = true;
            StartAnimation();
        }

        private void StartAnimation()
        {
            if (_animating) return;
            _animating = true;
            _dpiY = Math.Max(1.0, VisualTreeHelper.GetDpi(_sv).DpiScaleY);
            _lastTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRenderFrame;
        }

        private void StopAnimation()
        {
            if (!_animating) return;
            _animating = false;
            CompositionTarget.Rendering -= OnRenderFrame;
        }

        private void OnRenderFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - _lastTick) * TickToSeconds, 0.001, 0.05);
            _lastTick = now;

            double current = _sv.VerticalOffset;
            double diff = _targetOffset - current;
            if (Math.Abs(diff) < 0.35)
            {
                _sv.ScrollToVerticalOffset(SnapOffsetToDevicePixels(_targetOffset, _dpiY));
                StopAnimation();
                return;
            }

            // Frame-rate-independent crisp exponential smoothing (snappy ~65ms half-life, zero floaty lag),
            // snapped to physical device pixels to keep ClearType text sharp during & after scrolling.
            double factor = 1.0 - Math.Exp(-18.0 * dt);
            double next = SnapOffsetToDevicePixels(current + diff * factor, _dpiY);
            _sv.ScrollToVerticalOffset(next);
        }
    }
}
