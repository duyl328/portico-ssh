using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class QuickJumpDialog : Window
{
    private readonly List<HostItem> _hosts;
    private List<HostItem> _filtered = new();

    public HostItem? ChosenHost { get; private set; }
    public bool OpenTerminal { get; private set; } = true;

    public QuickJumpDialog(List<HostItem> hosts)
    {
        InitializeComponent();
        _hosts = hosts;
        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            RenderResults();
            QueryBox.Focus();
        };
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e) => RenderResults();

    private void RenderResults()
    {
        _filtered = _hosts.Where(h => DisplayFormatters.HostMatchesQuery(h, QueryBox.Text)).ToList();
        ResultsList.Items.Clear();
        foreach (var h in _filtered)
        {
            var sp = new StackPanel { Margin = new Thickness(4, 3, 4, 3) };
            sp.Children.Add(new TextBlock
            {
                Text = h.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"{h.Username}@{DisplayFormatters.PrimaryEndpointLabel(h)} · {DisplayFormatters.HostDisplayGroup(h)}",
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            ResultsList.Items.Add(new ListBoxItem { Content = sp, Tag = h });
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
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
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
