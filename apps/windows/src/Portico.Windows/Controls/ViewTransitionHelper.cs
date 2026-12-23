using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Portico.Windows.Controls;

/// <summary>
/// Lightweight Win11 Fluent 2 page & side-drawer entrance transitions (CubicEase EaseOut).
/// Automatically bypassed when <see cref="SuppressAnimations"/> is true (e.g. headless QA rendering).
/// </summary>
public static class ViewTransitionHelper
{
    public static bool SuppressAnimations { get; set; }

    public static void AnimatePageEnter(FrameworkElement? element, double offsetY = 8.0, int durationMs = 175)
    {
        if (element is null) return;
        if (SuppressAnimations)
        {
            element.Opacity = 1.0;
            if (element.RenderTransform is TranslateTransform existing)
            {
                existing.X = 0;
                existing.Y = 0;
            }
            return;
        }

        var transform = EnsureTranslateTransform(element);
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = ease };
        var slide = new DoubleAnimation(offsetY, 0.0, duration) { EasingFunction = ease };

        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 0;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    public static void AnimateDrawerSlideIn(FrameworkElement? element, double offsetX = 16.0, int durationMs = 185)
    {
        if (element is null) return;
        if (SuppressAnimations)
        {
            element.Opacity = 1.0;
            if (element.RenderTransform is TranslateTransform existing)
            {
                existing.X = 0;
                existing.Y = 0;
            }
            return;
        }

        var transform = EnsureTranslateTransform(element);
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = ease };
        var slide = new DoubleAnimation(offsetX, 0.0, duration) { EasingFunction = ease };

        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = 0;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private static TranslateTransform EnsureTranslateTransform(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
            return tt;
        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }
}
