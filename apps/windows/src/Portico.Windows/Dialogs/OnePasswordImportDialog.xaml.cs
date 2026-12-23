using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class OnePasswordImportDialog : WpfUi.FluentWindow
{
    private readonly DaemonClient _daemon;
    private readonly List<OnePasswordKeyItem> _items = new();
    private readonly Dictionary<string, CheckBox> _checkBoxes = new(StringComparer.Ordinal);
    private string? _opPath;
    private bool _vaultUnlocked = true;
    private bool _busy;

    public int ImportedCount { get; private set; }

    public OnePasswordImportDialog(DaemonClient daemon)
    {
        InitializeComponent();
        _daemon = daemon;
        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await CheckAndScanAsync();
        };
    }

    private async Task CheckAndScanAsync()
    {
        if (_busy) return;
        _busy = true;
        ShowLoading("正在检测 1Password CLI 并扫描 SSH 密钥…");
        TxtImportFeedback.Visibility = Visibility.Collapsed;
        TxtGuidanceNotice.Text = "";

        try
        {
            await RefreshVaultStatusAsync();

            var (available, opPath, versionOrError) = await WindowsDiscoveryService.CheckOpCliAsync();
            if (!available || string.IsNullOrWhiteSpace(opPath))
            {
                _opPath = null;
                ShowGuidance(
                    "尚未检测到可用的 1Password CLI（op.exe）",
                    versionOrError);
                return;
            }

            _opPath = opPath;
            TxtFooterStatus.Text = $"1Password CLI {versionOrError}";
            ShowLoading("正在从 1Password 读取 SSH 密钥列表（如弹出授权请点击允许）…");

            var found = await WindowsDiscoveryService.ListOnePasswordSshKeysAsync(opPath);
            _items.Clear();
            _items.AddRange(found);
            RenderDiscoveredKeys();
        }
        catch (Exception ex)
        {
            ShowGuidance(
                "无法读取 1Password SSH 密钥列表",
                ex.Message);
        }
        finally
        {
            _busy = false;
            UpdateImportButtonState();
        }
    }

    private async Task RefreshVaultStatusAsync()
    {
        try
        {
            var status = await _daemon.CallRawAsync("vault.status");
            _vaultUnlocked = status?["unlocked"]?.GetValue<bool>() == true;
        }
        catch
        {
            _vaultUnlocked = true;
        }
        VaultLockedBanner.Visibility = _vaultUnlocked ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowLoading(string message)
    {
        TxtLoadingStatus.Text = message;
        LoadingPanel.Visibility = Visibility.Visible;
        GuidancePanel.Visibility = Visibility.Collapsed;
        KeysCard.Visibility = Visibility.Collapsed;
    }

    private void ShowGuidance(string title, string? detail)
    {
        TxtGuidanceTitle.Text = title;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            TxtGuidanceError.Text = detail;
            TxtGuidanceError.Visibility = Visibility.Visible;
        }
        else
        {
            TxtGuidanceError.Visibility = Visibility.Collapsed;
        }
        LoadingPanel.Visibility = Visibility.Collapsed;
        KeysCard.Visibility = Visibility.Collapsed;
        GuidancePanel.Visibility = Visibility.Visible;
    }

    private void RenderDiscoveredKeys()
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        GuidancePanel.Visibility = Visibility.Collapsed;
        KeysCard.Visibility = Visibility.Visible;

        KeysListPanel.Children.Clear();
        _checkBoxes.Clear();
        TxtDiscoveredHeader.Text = $"已发现 {_items.Count} 把 SSH 密钥";

        if (_items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "1Password 已连通，但未找到类型为「SSH Key」的条目。请确认密钥已保存为 SSH Key 类别后点击右上角刷新。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 18, 4, 18)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            KeysListPanel.Children.Add(empty);
            UpdateImportButtonState();
            return;
        }

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (i > 0)
            {
                var sep = new Border { Height = 1 };
                sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                KeysListPanel.Children.Add(sep);
            }

            var row = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(4, 9, 4, 9)
            };

            var cb = new CheckBox
            {
                IsChecked = true,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            cb.Checked += (_, _) => UpdateImportButtonState();
            cb.Unchecked += (_, _) => UpdateImportButtonState();

            var body = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var titleTxt = new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            topLine.Children.Add(titleTxt);

            if (!string.IsNullOrWhiteSpace(item.VaultName))
            {
                var vaultPill = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                vaultPill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
                var vaultTxt = new TextBlock
                {
                    Text = item.VaultName,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium
                };
                vaultTxt.SetResourceReference(TextBlock.ForegroundProperty, "LatencyPillFgBrush");
                vaultPill.Child = vaultTxt;
                topLine.Children.Add(vaultPill);
            }

            body.Children.Add(topLine);

            if (!string.IsNullOrWhiteSpace(item.Fingerprint))
            {
                var fpTxt = new TextBlock
                {
                    Text = item.Fingerprint,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 3, 0, 0)
                };
                fpTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                body.Children.Add(fpTxt);
            }
            else if (!string.IsNullOrWhiteSpace(item.KeyType))
            {
                var typeTxt = new TextBlock
                {
                    Text = item.KeyType,
                    FontSize = 11,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                typeTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                body.Children.Add(typeTxt);
            }

            cb.Content = body;
            _checkBoxes[item.Id] = cb;
            row.Child = cb;
            KeysListPanel.Children.Add(row);
        }

        UpdateImportButtonState();
    }

    private List<OnePasswordKeyItem> GetSelectedItems() =>
        _items.Where(item => _checkBoxes.TryGetValue(item.Id, out var cb) && cb.IsChecked == true).ToList();

    private void UpdateImportButtonState()
    {
        int selectedCount = GetSelectedItems().Count;
        bool canImport = !_busy && _vaultUnlocked && _opPath is not null && selectedCount > 0;
        BtnImportSelected.IsEnabled = canImport;
        BtnImportSelected.Content = selectedCount > 0
            ? $"导入选中项到 Portico 密钥库（{selectedCount}）"
            : "导入选中项到 Portico 密钥库";
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var cb in _checkBoxes.Values)
            cb.IsChecked = true;
        UpdateImportButtonState();
    }

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        foreach (var cb in _checkBoxes.Values)
            cb.IsChecked = false;
        UpdateImportButtonState();
    }

    private void OnCopyInstallCmdClick(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(TxtInstallCmd.Text);
        TxtGuidanceNotice.Text = "已复制安装命令";
    }

    private async void OnRecheckClick(object sender, RoutedEventArgs e) => await CheckAndScanAsync();

    private async void OnImportSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_busy || string.IsNullOrWhiteSpace(_opPath)) return;
        var targets = GetSelectedItems();
        if (targets.Count == 0) return;

        _busy = true;
        BtnImportSelected.IsEnabled = false;
        TxtImportFeedback.Visibility = Visibility.Collapsed;

        int success = 0;
        var failures = new List<string>();

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var item = targets[i];
                TxtFooterStatus.Text = $"正在导入 {i + 1}/{targets.Count}：{item.Title}…";
                try
                {
                    var (privateKeyPem, publicKey) = await WindowsDiscoveryService.ReadOnePasswordSshKeyAsync(_opPath, item.Id);

                    var payload = new Dictionary<string, object?>
                    {
                        ["kind"] = "ssh_private_key",
                        ["private_key_pem"] = privateKeyPem
                    };
                    string? effectivePub = !string.IsNullOrWhiteSpace(publicKey) ? publicKey : item.PublicKey;
                    if (!string.IsNullOrWhiteSpace(effectivePub))
                        payload["public_key"] = effectivePub.Trim();

                    string secretName = string.IsNullOrWhiteSpace(item.Title) ? $"1p-{item.Id}" : item.Title.Trim();
                    await _daemon.CallRawAsync("vault.put_secret", new Dictionary<string, object?>
                    {
                        ["name"] = secretName,
                        ["payload"] = payload
                    });

                    success++;
                    ImportedCount++;
                }
                catch (Exception ex)
                {
                    failures.Add($"{item.Title}: {ex.Message}");
                }
            }
        }
        finally
        {
            _busy = false;
            UpdateImportButtonState();
        }

        if (failures.Count == 0 && success > 0)
        {
            TxtFooterStatus.Text = $"已成功导入 {success} 把 SSH 密钥";
            DialogResult = true;
            Close();
            return;
        }

        TxtImportFeedback.Text = success > 0
            ? $"已成功导入 {success} 把密钥，另有 {failures.Count} 项失败：{string.Join("；", failures)}"
            : $"导入失败：{string.Join("；", failures)}";
        TxtImportFeedback.SetResourceReference(TextBlock.ForegroundProperty, "BadgeDangerFgBrush");
        TxtImportFeedback.Visibility = Visibility.Visible;
        TxtFooterStatus.Text = success > 0 ? $"部分导入完成（成功 {success} / 失败 {failures.Count}）" : "导入未完成";
    }
}
