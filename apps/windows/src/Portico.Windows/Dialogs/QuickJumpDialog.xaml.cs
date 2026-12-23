using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class QuickJumpDialog : WpfUi.FluentWindow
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
            var grpText = new TextBlock
            {
                Text = DisplayFormatters.HostDisplayGroup(h),
                FontSize = 11
            };
            grpText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var grpBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = grpText
            };
            grpBadge.SetResourceReference(Border.BackgroundProperty, "SegmentedTrackBgBrush");
            DockPanel.SetDock(grpBadge, Dock.Right);
            dp.Children.Add(grpBadge);

            var icon = new WpfUi.SymbolIcon(WpfUi.SymbolRegular.Server20)
            {
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            icon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
            DockPanel.SetDock(icon, Dock.Left);
            dp.Children.Add(icon);

            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameText = new TextBlock
            {
                Text = h.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            sp.Children.Add(nameText);

            var subText = new TextBlock
            {
                Text = $"{h.Username}@{DisplayFormatters.PrimaryEndpointLabel(h)}",
                FontSize = 11.5
            };
            Typography.SetNumeralAlignment(subText, FontNumeralAlignment.Tabular);
            subText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            sp.Children.Add(subText);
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
