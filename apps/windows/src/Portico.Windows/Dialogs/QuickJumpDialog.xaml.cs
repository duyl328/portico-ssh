using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class QuickJumpDialog : Wpf.Ui.Controls.FluentWindow
{
    private readonly List<HostItem> _hosts;
    private List<HostItem> _filtered = new();

    public HostItem? ChosenHost { get; private set; }
    public bool OpenTerminal { get; private set; } = true;

    public QuickJumpDialog(List<HostItem> hosts)
    {
        InitializeComponent();
        _hosts = hosts;
        RenderResults();
        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            RenderResults();
            QueryBox.Focus();
        };
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox)
            DragMove();
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        TxtPlaceholder.Visibility = string.IsNullOrEmpty(QueryBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderResults();
    }

    private void RenderResults()
    {
        _filtered = _hosts.Where(h => DisplayFormatters.HostMatchesQuery(h, QueryBox.Text)).ToList();
        ResultsList.Items.Clear();
        TxtCount.Text = $"{_filtered.Count} 台主机";

        foreach (var h in _filtered)
        {
            var dp = new DockPanel();
            var grpBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Background = (Brush)FindResource("SurfaceAltBgBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = DisplayFormatters.HostDisplayGroup(h),
                    FontSize = 11,
                    Foreground = (Brush)FindResource("TextSecondaryBrush")
                }
            };
            DockPanel.SetDock(grpBadge, Dock.Right);
            dp.Children.Add(grpBadge);

            var icon = CrispIcon.Create("Server", 14, (Brush)FindResource("TextSecondaryBrush"));
            icon.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            dp.Children.Add(icon);

            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = h.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"{h.Username}@{DisplayFormatters.PrimaryEndpointLabel(h)}",
                FontSize = 11.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            dp.Children.Add(sp);

            ResultsList.Items.Add(new ListBoxItem { Content = dp, Tag = h });
        }
        if (ResultsList.Items.Count > 0)
            ResultsList.SelectedIndex = 0;
    }

    private void ConfirmSelection(bool openTerminal)
    {
        if (ResultsList.SelectedItem is ListBoxItem item && item.Tag is HostItem host)
        {
            ChosenHost = host;
            OpenTerminal = openTerminal;
            DialogResult = true;
            Close();
        }
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ConfirmSelection(!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e) => ConfirmSelection(true);
}
