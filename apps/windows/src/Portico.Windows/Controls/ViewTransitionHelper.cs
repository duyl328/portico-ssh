using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Wpf.Ui.Animations;
using Wpf.Ui.Controls;

namespace Portico.Windows.Controls;

/// <summary>
/// Lightweight Win11 Fluent 2 page, drawer, and contextual-section transitions (CubicEase EaseOut).
/// Automatically bypassed when <see cref="SuppressAnimations"/> is true (e.g. headless QA rendering),
/// when OS client-area animations are disabled, or when an enclosing WPF-UI <see cref="NavigationView"/>
/// content presenter is already driving a native transition (preventing double flicker).
/// </summary>
public static class ViewTransitionHelper
{
    public static bool SuppressAnimations { get; set; }

    public static void Reset(FrameworkElement? element)
    {
        if (element is null) return;

        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;

        if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
        {
            existing.BeginAnimation(TranslateTransform.XProperty, null);
            existing.BeginAnimation(TranslateTransform.YProperty, null);
            existing.X = 0;
            existing.Y = 0;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="element"/> is hosted inside a WPF-UI
    /// <see cref="NavigationViewContentPresenter"/> whose native transition is active,
    /// so custom page-enter animations yield instead of causing double flicker.
    /// </summary>
    public static bool IsNativeNavigationTransitionActive(FrameworkElement? element)
    {
        if (element is null) return false;

        bool insideContentPresenter = false;
        DependencyObject? cur = element;
        while (cur is not null)
        {
            if (cur is NavigationViewContentPresenter presenter)
            {
                insideContentPresenter = true;
                if (presenter.Transition != Transition.None)
                    return true;
            }
            else if (cur is NavigationView navView && insideContentPresenter)
            {
                return navView.Transition != Transition.None;
            }

            cur = GetParent(cur);
        }

        return false;
    }

    public static bool AnimateNativeTransition(
        FrameworkElement? element,
        Transition transition = Transition.FadeInWithSlide,
        int durationMs = 175)
    {
        if (element is null) return false;
        if (ShouldBypassAnimation(element, durationMs) || transition == Transition.None)
        {
            Reset(element);
            return false;
        }

        return TransitionAnimationProvider.ApplyTransition(element, transition, durationMs);
    }

    public static void AnimatePageEnter(FrameworkElement? element, double offsetY = 8.0, int durationMs = 175)
    {
        if (element is null) return;
        if (ShouldBypassAnimation(element, durationMs) || IsNativeNavigationTransitionActive(element))
        {
            Reset(element);
            return;
        }

        RunSlideFade(element, fromX: 0.0, fromY: offsetY, fromOpacity: 0.25, durationMs: durationMs);
    }

    public static void AnimateDrawerSlideIn(FrameworkElement? element, double offsetX = 16.0, int durationMs = 185)
    {
        if (element is null) return;
        if (ShouldBypassAnimation(element, durationMs))
        {
            Reset(element);
            return;
        }

        RunSlideFade(element, fromX: offsetX, fromY: 0.0, fromOpacity: 0.25, durationMs: durationMs);
    }

    public static void AnimateSectionReveal(FrameworkElement? element, double offsetY = -4.0, int durationMs = 150)
    {
        if (element is null) return;
        if (ShouldBypassAnimation(element, durationMs))
        {
            Reset(element);
            return;
        }

        RunSlideFade(element, fromX: 0.0, fromY: offsetY, fromOpacity: 0.2, durationMs: durationMs);
    }

    private static bool ShouldBypassAnimation(FrameworkElement element, int durationMs)
        => SuppressAnimations
           || durationMs <= 0
           || element.Visibility != Visibility.Visible
           || !SystemParameters.ClientAreaAnimation;

    private static void RunSlideFade(
        FrameworkElement element,
        double fromX,
        double fromY,
        double fromOpacity,
        int durationMs)
    {
        var transform = EnsureTranslateTransform(element);
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(fromOpacity, 1.0, duration) { EasingFunction = ease };
        element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        if (Math.Abs(fromX) > 0.01)
        {
            var slideX = new DoubleAnimation(fromX, 0.0, duration) { EasingFunction = ease };
            transform.BeginAnimation(TranslateTransform.XProperty, slideX, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        if (Math.Abs(fromY) > 0.01)
        {
            var slideY = new DoubleAnimation(fromY, 0.0, duration) { EasingFunction = ease };
            transform.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        }
    }

    private static TranslateTransform EnsureTranslateTransform(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
            return tt;
        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }

    private static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
                return visualParent;
        }

        return LogicalTreeHelper.GetParent(node);
    }
}
