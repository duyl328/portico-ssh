using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Portico.Windows.Themes;

namespace Portico.Windows.Controls;

/// <summary>
/// Portico signature single or dual concentric telemetry ring matching macOS MetricRingView.
/// Caches DrawingGroup / Pen / Geometry between layout passes so scrolling stays locked at 120fps,
/// and invalidates automatically on Per-Monitor DPI changes with pixel-snapped center typography.
/// </summary>
public sealed class MetricRingControl : FrameworkElement
{
    public MetricRingControl()
    {
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
    }
    public static readonly DependencyProperty PrimaryProgressProperty =
        DependencyProperty.Register(nameof(PrimaryProgress), typeof(double?), typeof(MetricRingControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropChanged));

    public static readonly DependencyProperty SecondaryProgressProperty =
        DependencyProperty.Register(nameof(SecondaryProgress), typeof(double?), typeof(MetricRingControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropChanged));

    public static readonly DependencyProperty IsDiskProperty =
        DependencyProperty.Register(nameof(IsDisk), typeof(bool), typeof(MetricRingControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropChanged));

    public static readonly DependencyProperty RingSizeProperty =
        DependencyProperty.Register(nameof(RingSize), typeof(double), typeof(MetricRingControl),
            new FrameworkPropertyMetadata(52.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropChanged));

    private DrawingGroup? _cachedDrawing;
    private double _cachedDpi;
    private object? _cachedThemeBrush;

    public double? PrimaryProgress
    {
        get => (double?)GetValue(PrimaryProgressProperty);
        set => SetValue(PrimaryProgressProperty, value);
    }

    public double? SecondaryProgress
    {
        get => (double?)GetValue(SecondaryProgressProperty);
        set => SetValue(SecondaryProgressProperty, value);
    }

    public bool IsDisk
    {
        get => (bool)GetValue(IsDiskProperty);
        set => SetValue(IsDiskProperty, value);
    }

    public double RingSize
    {
        get => (double)GetValue(RingSizeProperty);
        set => SetValue(RingSizeProperty, value);
    }

    private static void OnVisualPropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MetricRingControl c)
            c._cachedDrawing = null;
    }

    protected override Size MeasureOverride(Size availableSize) => new(RingSize, RingSize);

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedDrawing = null;
        InvalidateVisual();
    }

    public Brush ResolveUsageBrush(double ratio, bool isSecondary)
    {
        double clamped = Math.Clamp(ratio, 0, 1);
        double warnAt = IsDisk ? 0.80 : 0.70;
        double dangerAt = IsDisk ? 0.90 : 0.88;
        if (clamped >= dangerAt) return TryBrush("DangerBrush", Brushes.Crimson);
        if (clamped >= warnAt) return TryBrush("WarningBrush", Brushes.DarkOrange);
        return isSecondary
            ? TryBrush("GpuAccentBrush", Brushes.Teal)
            : TryBrush("SuccessBrush", Brushes.MediumSeaGreen);
    }

    private Brush TryBrush(string key, Brush fallback)
        => TryFindResource(key) as Brush ?? fallback;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        object? themeBrush = TryFindResource("TextPrimaryBrush");

        if (_cachedDrawing is null || Math.Abs(_cachedDpi - dpi) > 0.01 || !ReferenceEquals(_cachedThemeBrush, themeBrush))
        {
            _cachedDpi = dpi;
            _cachedThemeBrush = themeBrush;
            _cachedDrawing = BuildDrawing(dpi);
        }

        dc.DrawDrawing(_cachedDrawing);
    }

    private DrawingGroup BuildDrawing(double dpi)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            double size = RingSize;
            var center = new Point(size / 2.0, size / 2.0);
            Brush trackBrush = TryBrush("RingTrackBrush", new SolidColorBrush(Color.FromArgb(24, 128, 128, 128)));
            Brush textPrimary = TryBrush("TextPrimaryBrush", Brushes.Black);
            Brush textMuted = TryBrush("TextMutedBrush", Brushes.Gray);

            bool hasDual = SecondaryProgress.HasValue;

            if (hasDual)
            {
                double outerStroke = 4.6;
                double outerRadius = (size - outerStroke) / 2.0 - 1.0;
                dc.DrawEllipse(null, FrozenPen(trackBrush, outerStroke), center, outerRadius, outerRadius);
                DrawArc(dc, center, outerRadius, outerStroke, SecondaryProgress!.Value, ResolveUsageBrush(SecondaryProgress.Value, isSecondary: true));

                double innerStroke = 4.2;
                double innerRadius = outerRadius - 6.8;
                dc.DrawEllipse(null, FrozenPen(trackBrush, innerStroke), center, innerRadius, innerRadius);
                if (PrimaryProgress.HasValue)
                    DrawArc(dc, center, innerRadius, innerStroke, PrimaryProgress.Value, ResolveUsageBrush(PrimaryProgress.Value, isSecondary: false));
            }
            else
            {
                double stroke = 5.0;
                double radius = (size - stroke) / 2.0 - 1.0;
                dc.DrawEllipse(null, FrozenPen(trackBrush, stroke), center, radius, radius);
                if (PrimaryProgress.HasValue)
                    DrawArc(dc, center, radius, stroke, PrimaryProgress.Value, ResolveUsageBrush(PrimaryProgress.Value, isSecondary: false));
            }

            string label = PrimaryProgress.HasValue
                ? $"{Math.Round(Math.Clamp(PrimaryProgress.Value, 0, 1) * 100):F0}%"
                : "-";
            Brush labelBrush = PrimaryProgress.HasValue ? CenterLabelBrush(PrimaryProgress.Value, textPrimary) : textMuted;
            double fontSize = hasDual ? 10.5 : 12.0;
            var typeface = new Typeface(
                TryFindResource("UiFont") as FontFamily ?? new FontFamily("Segoe UI"),
                FontStyles.Normal,
                FontWeights.SemiBold,
                FontStretches.Normal);

            var fmtMode = ThemeManager.ResolveTextFormattingMode(dpi);
            var formatted = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, labelBrush, null, fmtMode, dpi);
            double textX = Math.Round((center.X - formatted.Width / 2.0) * dpi) / dpi;
            double textY = Math.Round((center.Y - formatted.Height / 2.0) * dpi) / dpi;
            dc.DrawText(formatted, new Point(textX, textY));
        }

        if (group.CanFreeze)
            group.Freeze();
        return group;
    }

    private Brush CenterLabelBrush(double ratio, Brush normal)
    {
        double warnAt = IsDisk ? 0.80 : 0.70;
        double dangerAt = IsDisk ? 0.90 : 0.88;
        if (ratio >= dangerAt) return TryBrush("DangerBrush", normal);
        if (ratio >= warnAt) return TryBrush("WarningBrush", normal);
        return normal;
    }

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static void DrawArc(DrawingContext dc, Point center, double radius, double thickness, double progress, Brush brush)
    {
        double clamped = Math.Clamp(progress, 0.02, 0.9999);
        double startRad = -Math.PI / 2.0;
        double sweepRad = clamped * 2.0 * Math.PI;
        double endRad = startRad + sweepRad;

        var startPt = new Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var endPt = new Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));
        bool isLargeArc = clamped > 0.5;

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        geom.Freeze();
        dc.DrawGeometry(null, FrozenPen(brush, thickness), geom);
    }
}
