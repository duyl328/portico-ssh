using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Portico.Windows.Themes;

namespace Portico.Windows.Controls;

/// <summary>
/// Modern luminous single or dual concentric telemetry ring:
/// - 3.5px crisp strokes on ultra-light #EEF2F6 (Light) / #2A3446 (Dark) track
/// - Modern emerald (#10B981), amber (#F59E0B >=80%), dual teal (#14B8A6) + sky blue (#0EA5E9)
/// - Center percentage color-matched to the primary ring's deeper hue
/// - Clean light-gray dashed empty ring (#CBD5E1) when unauthenticated / no data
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
            new FrameworkPropertyMetadata(50.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropChanged));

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

    public Brush ResolveUsageBrush(double ratio, bool isSecondary, bool isDual)
    {
        double clamped = Math.Clamp(ratio, 0, 1);
        double warnAt = 0.80;
        double dangerAt = 0.92;
        if (clamped >= dangerAt) return TryBrush("RingDangerBrush", Brushes.Crimson);
        if (clamped >= warnAt) return TryBrush("RingWarnBrush", Brushes.DarkOrange);
        if (isDual)
        {
            return isSecondary
                ? TryBrush("RingDualOuterBrush", Brushes.DeepSkyBlue)
                : TryBrush("RingDualInnerBrush", Brushes.LightSeaGreen);
        }
        return TryBrush("RingNormalBrush", Brushes.MediumSeaGreen);
    }

    private Brush ResolveCenterTextBrush(double ratio, bool isDual)
    {
        double clamped = Math.Clamp(ratio, 0, 1);
        if (clamped >= 0.92) return TryBrush("RingDangerTextBrush", Brushes.Crimson);
        if (clamped >= 0.80) return TryBrush("RingWarnTextBrush", Brushes.DarkOrange);
        return TryBrush("TextPrimaryBrush", Brushes.Black);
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
            Brush trackBrush = TryBrush("RingTrackBrush", new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xF6)));
            Brush emptyDashBrush = TryBrush("RingEmptyDashBrush", new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)));
            Brush textTertiary = TryBrush("TextTertiaryBrush", Brushes.Gray);

            bool hasPrimary = PrimaryProgress.HasValue;
            bool hasDual = SecondaryProgress.HasValue;

            if (!hasPrimary && !hasDual)
            {
                // Clean dashed empty ring for unauthenticated / offline hosts
                double stroke = 2.0;
                double radius = (size - 3.5) / 2.0 - 0.8;
                var dashPen = new Pen(emptyDashBrush, stroke)
                {
                    DashStyle = new DashStyle([2.8, 2.4], 0),
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dashPen.Freeze();
                dc.DrawEllipse(null, dashPen, center, radius, radius);
            }
            else if (hasDual)
            {
                double outerStroke = 3.5;
                double outerRadius = (size - outerStroke) / 2.0 - 0.8;
                dc.DrawEllipse(null, FrozenPen(trackBrush, outerStroke), center, outerRadius, outerRadius);
                DrawArc(dc, center, outerRadius, outerStroke, SecondaryProgress!.Value,
                    ResolveUsageBrush(SecondaryProgress.Value, isSecondary: true, isDual: true));

                double innerStroke = 3.2;
                double innerRadius = outerRadius - 5.4;
                dc.DrawEllipse(null, FrozenPen(trackBrush, innerStroke), center, innerRadius, innerRadius);
                if (hasPrimary)
                {
                    DrawArc(dc, center, innerRadius, innerStroke, PrimaryProgress!.Value,
                        ResolveUsageBrush(PrimaryProgress.Value, isSecondary: false, isDual: true));
                }
            }
            else
            {
                double stroke = 3.5;
                double radius = (size - stroke) / 2.0 - 0.8;
                dc.DrawEllipse(null, FrozenPen(trackBrush, stroke), center, radius, radius);
                DrawArc(dc, center, radius, stroke, PrimaryProgress!.Value,
                    ResolveUsageBrush(PrimaryProgress.Value, isSecondary: false, isDual: false));
            }

            string label = hasPrimary
                ? $"{Math.Round(Math.Clamp(PrimaryProgress!.Value, 0, 1) * 100):F0}%"
                : "—";
            Brush labelBrush = hasPrimary ? ResolveCenterTextBrush(PrimaryProgress!.Value, hasDual) : textTertiary;
            double fontSize = hasDual ? 10.5 : 11.5;
            var typeface = new Typeface(
                TryFindResource("DisplayFont") as FontFamily ?? new FontFamily("Segoe UI Variable Display, Segoe UI"),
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
