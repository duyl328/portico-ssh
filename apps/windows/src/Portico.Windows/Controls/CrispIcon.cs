using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Portico.Windows.Controls;

/// <summary>
/// Pure WPF vector Geometry icon (24x24 Lucide/SF-Symbols style) rendered via DirectX vector AA.
/// Eliminates icon-font hinting artifacts, GDI sawtooths, and ClearType color fringing at any HiDPI scale (125%-250%).
/// </summary>
public sealed class CrispIcon : ContentControl
{
    public static readonly DependencyProperty KindProperty =
        DependencyProperty.Register(nameof(Kind), typeof(string), typeof(CrispIcon),
            new FrameworkPropertyMetadata("Terminal", OnVisualChanged));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(nameof(IconSize), typeof(double), typeof(CrispIcon),
            new FrameworkPropertyMetadata(15.0, OnVisualChanged));

    public static readonly DependencyProperty StrokeThicknessProperty =
        DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(CrispIcon),
            new FrameworkPropertyMetadata(1.75, OnVisualChanged));

    public static readonly DependencyProperty IsFilledProperty =
        DependencyProperty.Register(nameof(IsFilled), typeof(bool), typeof(CrispIcon),
            new FrameworkPropertyMetadata(false, OnVisualChanged));

    public string Kind
    {
        get => (string)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool IsFilled
    {
        get => (bool)GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public CrispIcon()
    {
        Focusable = false;
        IsHitTestVisible = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Rebuild();
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CrispIcon icon) icon.Rebuild();
    }

    private void Rebuild()
    {
        Width = IconSize;
        Height = IconSize;

        string data = GetPathData(Kind);
        var path = new Path
        {
            Data = Geometry.Parse(data),
            Stretch = Stretch.Uniform,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };

        if (IsFilled)
        {
            path.SetBinding(Shape.FillProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
        }
        else
        {
            path.StrokeThickness = StrokeThickness;
            path.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
        }

        // Fixed 24x24 vector canvas scaled smoothly via Viewbox
        var canvas = new Canvas { Width = 24, Height = 24 };
        path.Width = 24;
        path.Height = 24;
        path.Stretch = Stretch.None;
        canvas.Children.Add(path);

        Content = new Viewbox
        {
            Width = IconSize,
            Height = IconSize,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    public static CrispIcon Create(string kind, double size = 15, Brush? foreground = null, double stroke = 1.75, bool filled = false)
    {
        var icon = new CrispIcon { Kind = kind, IconSize = size, StrokeThickness = stroke, IsFilled = filled };
        if (foreground is not null) icon.Foreground = foreground;
        return icon;
    }

    private static string GetPathData(string kind) => kind switch
    {
        // Navigation & Chrome
        "Menu" => "M4 7 H20 M4 12 H20 M4 17 H20",
        "Minus" => "M5 12 H19",
        "Square" => "M5.5 5.5 H18.5 V18.5 H5.5 Z",
        "Restore" => "M8 5 H18.5 V15.5 M5.5 8.5 H15.5 V18.5 H5.5 Z",
        "Sun" => "M12 8 A4 4 0 1 0 12 16 A4 4 0 1 0 12 8 Z M12 2 V4.5 M12 19.5 V22 M4.9 4.9 L6.7 6.7 M17.3 17.3 L19.1 19.1 M2 12 H4.5 M19.5 12 H22 M4.9 19.1 L6.7 17.3 M17.3 6.7 L19.1 4.9",
        "Moon" => "M20 14.5 A8 8 0 1 1 9.5 4 A6.5 6.5 0 0 0 20 14.5 Z",
        "Terminal" => "M4 17 L10 11 L4 5 M12 19 L20 19",
        "Sidebar" => "M3 5 A2 2 0 0 1 5 3 H19 A2 2 0 0 1 21 5 V19 A2 2 0 0 1 19 21 H5 A2 2 0 0 1 3 19 Z M9 3 V21",
        "SidebarRight" => "M3 5 A2 2 0 0 1 5 3 H19 A2 2 0 0 1 21 5 V19 A2 2 0 0 1 19 21 H5 A2 2 0 0 1 3 19 Z M15 3 V21",
        "Grid" => "M3 4.5 A1.5 1.5 0 0 1 4.5 3 H9.5 A1.5 1.5 0 0 1 11 4.5 V9.5 A1.5 1.5 0 0 1 9.5 11 H4.5 A1.5 1.5 0 0 1 3 9.5 Z M13 4.5 A1.5 1.5 0 0 1 14.5 3 H19.5 A1.5 1.5 0 0 1 21 4.5 V9.5 A1.5 1.5 0 0 1 19.5 11 H14.5 A1.5 1.5 0 0 1 13 9.5 Z M3 14.5 A1.5 1.5 0 0 1 4.5 13 H9.5 A1.5 1.5 0 0 1 11 14.5 V19.5 A1.5 1.5 0 0 1 9.5 21 H4.5 A1.5 1.5 0 0 1 3 19.5 Z M13 14.5 A1.5 1.5 0 0 1 14.5 13 H19.5 A1.5 1.5 0 0 1 21 14.5 V19.5 A1.5 1.5 0 0 1 19.5 21 H14.5 A1.5 1.5 0 0 1 13 19.5 Z",
        "List" => "M8 6 H21 M8 12 H21 M8 18 H21 M3.5 6 H3.6 M3.5 12 H3.6 M3.5 18 H3.6",
        "Box" => "M21 8 A2 2 0 0 0 20 6.27 L13 2.27 A2 2 0 0 0 11 2.27 L4 6.27 A2 2 0 0 0 3 8 V16 A2 2 0 0 0 4 17.73 L11 21.73 A2 2 0 0 0 13 21.73 L20 17.73 A2 2 0 0 0 21 16 Z M3.3 7 L12 12 L20.7 7 M12 22 V12",
        "Code" => "M8 7 L3 12 L8 17 M16 7 L21 12 L16 17 M14 4 L10 20",
        "Sparkle" => "M12 3 L14.2 9.2 L20.5 11.5 L14.2 13.8 L12 20 L9.8 13.8 L3.5 11.5 L9.8 9.2 Z",
        "Shield" => "M12 2 L19 5 V11 C19 16 15.8 19.8 12 21.5 C8.2 19.8 5 16 5 11 V5 Z M9.5 12 L11.3 13.8 L15 9.8",
        "Lock" => "M5 11 H19 A2 2 0 0 1 21 13 V19 A2 2 0 0 1 19 21 H5 A2 2 0 0 1 3 19 V13 A2 2 0 0 1 5 11 Z M7 11 V7 A5 5 0 0 1 17 7 V11",
        "LockOpen" => "M5 11 H19 A2 2 0 0 1 21 13 V19 A2 2 0 0 1 19 21 H5 A2 2 0 0 1 3 19 V13 A2 2 0 0 1 5 11 Z M7 11 V7 A5 5 0 0 1 16.5 4.8",
        "Settings" => "M12 8.5 A3.5 3.5 0 1 0 12 15.5 A3.5 3.5 0 1 0 12 8.5 Z M19.4 15 A1.65 1.65 0 0 0 19.73 16.82 L19.8 16.9 A2 2 0 1 1 16.97 19.73 L16.9 19.66 A1.65 1.65 0 0 0 15.08 19.33 A1.65 1.65 0 0 0 14 20.84 V21 A2 2 0 1 1 10 21 V20.9 A1.65 1.65 0 0 0 9 19.39 A1.65 1.65 0 0 0 7.18 19.72 L7.1 19.8 A2 2 0 1 1 4.27 16.97 L4.34 16.9 A1.65 1.65 0 0 0 4.67 15.08 A1.65 1.65 0 0 0 3.16 14 H3 A2 2 0 1 1 3 10 H3.1 A1.65 1.65 0 0 0 4.61 9 A1.65 1.65 0 0 0 4.28 7.18 L4.2 7.1 A2 2 0 1 1 7.03 4.27 L7.1 4.34 A1.65 1.65 0 0 0 8.92 4.67 A1.65 1.65 0 0 0 10 3.16 V3 A2 2 0 1 1 14 3 V3.1 A1.65 1.65 0 0 0 15 4.61 A1.65 1.65 0 0 0 16.82 4.28 L16.9 4.2 A2 2 0 1 1 19.73 7.03 L19.66 7.1 A1.65 1.65 0 0 0 19.33 8.92 A1.65 1.65 0 0 0 20.84 10 H21 A2 2 0 1 1 21 14 H20.9 A1.65 1.65 0 0 0 19.4 15 Z",

        // Actions
        "Search" => "M11 4 A7 7 0 1 0 11 18 A7 7 0 1 0 11 4 Z M20 20 L16 16",
        "Refresh" => "M20 11 A8 8 0 1 0 18.3 16 M20 4 V11 H13",
        "Plus" => "M12 5 V19 M5 12 H19",
        "Download" => "M12 4 V15 M7 10 L12 15 L17 10 M4 19 H20",
        "Upload" => "M12 16 V5 M7 10 L12 5 L17 10 M4 19 H20",
        "Copy" => "M9 9 H19 A2 2 0 0 1 21 11 V19 A2 2 0 0 1 19 21 H9 A2 2 0 0 1 7 19 V11 A2 2 0 0 1 9 9 Z M5 15 H4 A2 2 0 0 1 2 13 V5 A2 2 0 0 1 4 3 H12 A2 2 0 0 1 14 5 V6",
        "More" => "M5 12 A1.2 1.2 0 1 0 5.01 12 Z M12 12 A1.2 1.2 0 1 0 12.01 12 Z M19 12 A1.2 1.2 0 1 0 19.01 12 Z",
        "Close" => "M6 6 L18 18 M18 6 L6 18",
        "ChevronLeft" => "M15 6 L9 12 L15 18",
        "ChevronRight" => "M9 6 L15 12 L9 18",
        "ChevronDown" => "M6 9 L12 15 L18 9",
        "ChevronUp" => "M6 15 L12 9 L18 15",
        "ArrowDown" => "M12 5 V19 M6.5 13.5 L12 19 L17.5 13.5",
        "ArrowUp" => "M12 19 V5 M6.5 10.5 L12 5 L17.5 10.5",
        "Network" => "M12 3 A9 9 0 1 0 12 21 A9 9 0 1 0 12 3 Z M3.5 12 H20.5 M12 3 C14.8 6 15.8 9 15.8 12 C15.8 15 14.8 18 12 21 C9.2 18 8.2 15 8.2 12 C8.2 9 9.2 6 12 3 Z",
        "Bookmark" => "M6 4 A1.5 1.5 0 0 1 7.5 2.5 H16.5 A1.5 1.5 0 0 1 18 4 V21 L12 17 L6 21 Z",
        "BarChart" => "M5 20 V13 M12 20 V5 M19 20 V9",
        "Eye" => "M2 12 C4.5 7 8 5 12 5 C16 5 19.5 7 22 12 C19.5 17 16 19 12 19 C8 19 4.5 17 2 12 Z M12 9 A3 3 0 1 0 12 15 A3 3 0 1 0 12 9 Z",
        "EyeOff" => "M3 3 L21 21 M10.6 10.6 A3 3 0 0 0 13.4 13.4 M6.5 6.8 C4.5 8 3 9.8 2 12 C4.5 17 8 19 12 19 C14 19 15.8 18.4 17.4 17.3 M9.9 5.2 C10.6 5.1 11.3 5 12 5 C16 5 19.5 7 22 12 C21.3 13.4 20.5 14.6 19.5 15.6",
        "Key" => "M8 15 A4.5 4.5 0 1 1 11.7 8.4 L21 8.4 V12 H18 V15 H15 V12 H12.4 A4.5 4.5 0 0 1 8 15 Z",
        "Pencil" => "M16.5 3.5 A2.1 2.1 0 0 1 19.5 6.5 L8 18 L3 20 L5 15 Z",

        // Devices & OS
        "Server" => "M3 4 A2 2 0 0 1 5 2 H19 A2 2 0 0 1 21 4 V8 A2 2 0 0 1 19 10 H5 A2 2 0 0 1 3 8 Z M3 14 A2 2 0 0 1 5 12 H19 A2 2 0 0 1 21 14 V18 A2 2 0 0 1 19 20 H5 A2 2 0 0 1 3 18 Z M7 6 H7.1 M7 16 H7.1",
        "Window" => "M3 4 H11 V11 H3 Z M13 4 H21 V11 H13 Z M3 13 H11 V20 H3 Z M13 13 H21 V20 H13 Z",
        "Desktop" => "M3 5 A2 2 0 0 1 5 3 H19 A2 2 0 0 1 21 5 V15 A2 2 0 0 1 19 17 H5 A2 2 0 0 1 3 15 Z M8 21 H16 M12 17 V21",
        "Router" => "M4 14 H20 A2 2 0 0 1 22 16 V19 A2 2 0 0 1 20 21 H4 A2 2 0 0 1 2 19 V16 A2 2 0 0 1 4 14 Z M6 14 V9 M18 14 V9 M9 7 A4.5 4.5 0 0 1 15 7 M7 17.5 H7.1 M11 17.5 H11.1",

        // Files & Semantic File Types
        "Folder" => "M3 7 A2 2 0 0 1 5 5 H9.5 L11.5 7.5 H19 A2 2 0 0 1 21 9.5 V18 A2 2 0 0 1 19 20 H5 A2 2 0 0 1 3 18 Z",
        "FolderFill" => "M3 7 A2 2 0 0 1 5 5 H9.5 L11.5 7.5 H19 A2 2 0 0 1 21 9.5 V18 A2 2 0 0 1 19 20 H5 A2 2 0 0 1 3 18 Z",
        "File" => "M6 3 H14 L19 8 V19 A2 2 0 0 1 17 21 H6 A2 2 0 0 1 4 19 V5 A2 2 0 0 1 6 3 Z M14 3 V8 H19",
        "FileText" => "M6 3 H14 L19 8 V19 A2 2 0 0 1 17 21 H6 A2 2 0 0 1 4 19 V5 A2 2 0 0 1 6 3 Z M14 3 V8 H19 M8 13 H15 M8 17 H13",
        "Archive" => "M3 6 A2 2 0 0 1 5 4 H19 A2 2 0 0 1 21 6 V8 H3 Z M4 8 H20 V18 A2 2 0 0 1 18 20 H6 A2 2 0 0 1 4 18 Z M10 12 H14",
        "Image" => "M4 5 A2 2 0 0 1 6 3 H18 A2 2 0 0 1 20 5 V19 A2 2 0 0 1 18 21 H6 A2 2 0 0 1 4 19 Z M9 9 A1.5 1.5 0 1 0 9.01 9 Z M20 15 L15 10 L6 19",
        "Cpu" => "M6 6 H18 V18 H6 Z M9 2 V6 M15 2 V6 M9 18 V22 M15 18 V22 M2 9 H6 M2 15 H6 M18 9 H22 M18 15 H22",
        "Database" => "M4 6 C4 4 8 3 12 3 C16 3 20 4 20 6 C20 8 16 9 12 9 C8 9 4 8 4 6 Z M4 6 V18 C4 20 8 21 12 21 C16 21 20 20 20 18 V6 M4 12 C4 14 8 15 12 15 C16 15 20 14 20 12",
        "Link" => "M10 14 L14 10 M7.5 11.5 L5.5 13.5 A3.5 3.5 0 1 0 10.5 18.5 L12.5 16.5 M16.5 12.5 L18.5 10.5 A3.5 3.5 0 1 0 13.5 5.5 L11.5 7.5",
        "HardDrive" => "M22 12 H2 M5.45 5.11 L2 12 V18 A2 2 0 0 0 4 20 H20 A2 2 0 0 0 22 18 V12 L18.55 5.11 A2 2 0 0 0 16.76 4 H7.24 A2 2 0 0 0 5.45 5.11 Z M6 16 H6.01 M10 16 H10.01",
        "Move" => "M5 9 L2 12 L5 15 M9 5 L12 2 L15 5 M15 19 L12 22 L9 19 M19 9 L22 12 L19 15 M2 12 H22 M12 2 V22",
        "Sliders" => "M4 7 H10 M14 7 H20 M12 5 A2 2 0 1 0 12 9 A2 2 0 1 0 12 5 Z M4 17 H14 M18 17 H20 M16 15 A2 2 0 1 0 16 19 A2 2 0 1 0 16 15 Z",
        _ => "M12 4 A8 8 0 1 0 12 20 A8 8 0 1 0 12 4 Z"
    };
}
