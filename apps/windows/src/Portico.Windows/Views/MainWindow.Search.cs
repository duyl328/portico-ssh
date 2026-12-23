using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class MainWindow
{
    internal sealed record HostSearchSuggestion(HostItem Host, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private List<HostSearchSuggestion> _searchSuggestions = new();
    private bool _suppressNextSearchSubmit;

    private void SyncSearchSuggestions()
    {
        _searchSuggestions = _hosts
            .Select(BuildSearchSuggestion)
            .ToList();

        string currentQuery = (TitleSearchBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(currentQuery))
        {
            var filtered = FilterSearchSuggestions(currentQuery);
            TitleSearchBox.ItemsSource = filtered;
        }
    }

    private static HostSearchSuggestion BuildSearchSuggestion(HostItem host)
    {
        string ep = DisplayFormatters.PrimaryEndpointLabel(host);
        string tags = host.Tags.Count > 0 ? $" · #{string.Join(" #", host.Tags.Take(2))}" : string.Empty;
        return new HostSearchSuggestion(host, $"{host.Name} · {ep}{tags}");
    }

    private List<HostSearchSuggestion> FilterSearchSuggestions(string query)
    {
        return _hosts
            .Where(h => DisplayFormatters.HostMatchesQuery(h, query))
            .Take(8)
            .Select(BuildSearchSuggestion)
            .ToList();
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        string query = (args.Text ?? sender.Text ?? string.Empty).Trim();
        SearchShortcutHint.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        FleetView.SetSearchQuery(query);

        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        if (string.IsNullOrEmpty(query) || query.StartsWith('>'))
        {
            sender.ItemsSource = Array.Empty<HostSearchSuggestion>();
            sender.IsSuggestionListOpen = false;
            return;
        }

        var matches = FilterSearchSuggestions(query);
        sender.ItemsSource = matches;
        sender.IsSuggestionListOpen = matches.Count > 0;
    }

    private void OnSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not HostSearchSuggestion chosen)
            return;

        bool openDetail = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        MarkSearchSubmitSuppressed();
        CommitSearchSelection(chosen.Host.Name, chosen.Host, openTerminal: !openDetail);
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_suppressNextSearchSubmit)
        {
            _suppressNextSearchSubmit = false;
            return;
        }

        bool openDetail = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        CommitSearchSelection(args.QueryText ?? sender.Text ?? string.Empty, chosenHost: null, openTerminal: !openDetail);
    }

    private void OnSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ResetSearchBoxState();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.K && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ResetSearchBoxState();
            OpenQuickJump();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            string query = (TitleSearchBox.Text ?? string.Empty).Trim();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                HostItem? highlighted = TryGetHighlightedSuggestionHost();
                MarkSearchSubmitSuppressed();
                CommitSearchSelection(query, chosenHost: highlighted, openTerminal: false);
                e.Handled = true;
                return;
            }

            if (string.IsNullOrEmpty(query) || query.StartsWith('>'))
            {
                MarkSearchSubmitSuppressed();
                ResetSearchBoxState();
                OpenQuickJump();
                e.Handled = true;
            }
        }
    }

    private HostItem? TryGetHighlightedSuggestionHost()
    {
        if (TitleSearchBox.Template?.FindName("PART_SuggestionsList", TitleSearchBox) is Selector selector
            && selector.SelectedItem is HostSearchSuggestion suggestion)
        {
            return suggestion.Host;
        }
        return null;
    }

    private void MarkSearchSubmitSuppressed()
    {
        _suppressNextSearchSubmit = true;
        Dispatcher.BeginInvoke(() => _suppressNextSearchSubmit = false, DispatcherPriority.Background);
    }

    private void ResetSearchBoxState()
    {
        TitleSearchBox.IsSuggestionListOpen = false;
        TitleSearchBox.Text = string.Empty;
        SearchShortcutHint.Visibility = Visibility.Visible;
        FleetView.SetSearchQuery(string.Empty);
        Keyboard.ClearFocus();
    }

    internal HostItem? ResolveSearchTarget(string query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        var exact = _searchSuggestions.FirstOrDefault(s =>
            s.DisplayText.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
            || s.Host.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact.Host;

        return _hosts.FirstOrDefault(h => DisplayFormatters.HostMatchesQuery(h, trimmed));
    }

    private void CommitSearchSelection(string query, HostItem? chosenHost, bool openTerminal)
    {
        string trimmed = (query ?? string.Empty).Trim();
        HostItem? matched = chosenHost ?? ResolveSearchTarget(trimmed);

        ResetSearchBoxState();

        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('>'))
        {
            OpenQuickJump();
            return;
        }

        if (matched is not null)
        {
            if (openTerminal)
                _ = OpenDockedTerminalForHostAsync(matched);
            else
                OpenHostDetail(matched.Id, "overview");
        }
        else
        {
            ShowToast($"未找到匹配「{trimmed}」的主机");
        }
    }
}
