using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Services;

namespace Portico.Windows.Dialogs;

public partial class OnePasswordImportDialogBody : UserControl
{
    private readonly DaemonClient _daemon;
    private readonly List<OnePasswordKeyItem> _items = new();
    private readonly Dictionary<string, CheckBox> _checkBoxes = new(StringComparer.Ordinal);
    private readonly bool _autoScan;
    private string? _opPath;
    private bool _vaultUnlocked = true;
    private bool _busy;
    private bool _hasScanned;

    public int ImportedCount { get; private set; }
    public bool IsBusy => _busy;
    public bool CanImport => !_busy && _vaultUnlocked && _opPath is not null && GetSelectedItems().Count > 0;

    public bool ShowInlineHeader
    {
        get => InlineTitleText.Visibility == Visibility.Visible;
        set => InlineTitleText.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool ShowInlineStatusFooter
    {
        get => _showInlineStatusFooter;
        set
        {
            _showInlineStatusFooter = value;
            UpdateFooterStatusText(_footerStatus);
        }
    }

    private bool _showInlineStatusFooter = true;
    private string _footerStatus = "";

    public event Action<bool, string>? PrimaryActionStateChanged;
    public event Action<string>? FooterStatusChanged;
    public event Action? ImportCompletedCloseRequested;

    public OnePasswordImportDialogBody(DaemonClient daemon, bool autoScan = true)
    {
        InitializeComponent();
        _daemon = daemon;
        _autoScan = autoScan;
        Loaded += async (_, _) =>
        {
            if (_autoScan && !_hasScanned)
                await CheckAndScanAsync();
        };
    }

    public string GetPrimaryButtonText()
    {
        int selectedCount = GetSelectedItems().Count;
        return selectedCount > 0
            ? $"导入选中项到 Portico 密钥库（{selectedCount}）"
            : "导入选中项到 Portico 密钥库";
    }

    public async Task CheckAndScanAsync()
    {
        if (_busy)
            return;
        _hasScanned = true;
        _busy = true;
        ShowLoading("正在检测 1Password CLI 并扫描 SSH 密钥…");
        ImportFeedbackInfoBar.IsOpen = false;
        TxtGuidanceNotice.Text = "";
        UpdateImportButtonState();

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
            UpdateFooterStatusText($"1Password CLI {versionOrError}");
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

    /// <summary>
    /// Deterministic QA/STA fixture loader to preview and test discovered keys without live op.exe.
    /// </summary>
    public void LoadQaFixture(
        IReadOnlyList<OnePasswordKeyItem>? items = null,
        bool vaultUnlocked = true,
        string cliVersion = "2.30.0")
    {
        _hasScanned = true;
        _busy = false;
        _opPath = "op.exe";
        _vaultUnlocked = vaultUnlocked;
        VaultLockedInfoBar.IsOpen = !_vaultUnlocked;
        ImportFeedbackInfoBar.IsOpen = false;
        UpdateFooterStatusText($"1Password CLI {cliVersion}");

        _items.Clear();
        if (items is not null)
        {
            _items.AddRange(items);
        }
        else
        {
            _items.Add(new OnePasswordKeyItem
            {
                Id = "1p-k1",
                Title = "portico-prod-ed25519",
                VaultName = "Infrastructure",
                Fingerprint = "SHA256:9fA4kLxQ2pR8vC7eT1nW0zH5mJ3yB6dU4sE8gK2wN1o",
                PublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI9fA4kLxQ2pR8vC7eT1nW portico-prod",
                KeyType = "Ed25519"
            });
            _items.Add(new OnePasswordKeyItem
            {
                Id = "1p-k2",
                Title = "gpu-cluster-deploy",
                VaultName = "Engineering",
                Fingerprint = "SHA256:3cD7pQ1vN8wX2rK5mB9fT4hJ6yL0sV8eU2gA7nM4zP",
                PublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI3cD7pQ1vN8wX2rK5mB9f gpu-cluster",
                KeyType = "Ed25519"
            });
        }

        RenderDiscoveredKeys();
    }

    public void LoadGuidanceQaFixture(string title, string? detail)
    {
        _hasScanned = true;
        _busy = false;
        _opPath = null;
        ShowGuidance(title, detail);
        UpdateImportButtonState();
    }

    public async Task<bool> ImportSelectedAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_opPath))
            return false;

        var targets = GetSelectedItems();
        if (targets.Count == 0)
            return false;

        _busy = true;
        ImportFeedbackInfoBar.IsOpen = false;
        UpdateImportButtonState();

        int success = 0;
        var failures = new List<string>();

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var item = targets[i];
                UpdateFooterStatusText($"正在导入 {i + 1}/{targets.Count}：{item.Title}…");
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
            UpdateFooterStatusText($"已成功导入 {success} 把 SSH 密钥");
            ImportCompletedCloseRequested?.Invoke();
            return true;
        }

        ImportFeedbackInfoBar.Message = success > 0
            ? $"已成功导入 {success} 把密钥，另有 {failures.Count} 项失败：{string.Join("；", failures)}"
            : $"导入失败：{string.Join("；", failures)}";
        ImportFeedbackInfoBar.IsOpen = true;
        UpdateFooterStatusText(success > 0 ? $"部分导入完成（成功 {success} / 失败 {failures.Count}）" : "导入未完成");
        return false;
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
        VaultLockedInfoBar.IsOpen = !_vaultUnlocked;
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
        GuidanceInfoBar.Title = title;
        GuidanceInfoBar.Message = string.IsNullOrWhiteSpace(detail)
            ? "请按以下步骤安装并启用 1Password CLI 桌面端集成。"
            : detail;
        GuidanceInfoBar.IsOpen = true;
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
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 18, 4, 18)
            };
            empty.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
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
                sep.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
                KeysListPanel.Children.Add(sep);
            }

            var row = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(4, 10, 4, 10)
            };

            var cb = new CheckBox
            {
                IsChecked = true,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            cb.Checked += (_, _) => UpdateImportButtonState();
            cb.Unchecked += (_, _) => UpdateImportButtonState();

            var body = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var titleTxt = new TextBlock
            {
                Text = item.Title,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentBodyStrongStyle");
            topLine.Children.Add(titleTxt);

            if (!string.IsNullOrWhiteSpace(item.VaultName))
            {
                var vaultPill = SecurityAuthDialogFactory.CreateNeutralPill(item.VaultName);
                vaultPill.Margin = new Thickness(8, 0, 0, 0);
                topLine.Children.Add(vaultPill);
            }

            body.Children.Add(topLine);

            if (!string.IsNullOrWhiteSpace(item.Fingerprint))
            {
                var fpTxt = new TextBlock
                {
                    Text = item.Fingerprint,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 3, 0, 0)
                };
                fpTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentMonoCaptionMutedStyle");
                body.Children.Add(fpTxt);
            }
            else if (!string.IsNullOrWhiteSpace(item.KeyType))
            {
                var typeTxt = new TextBlock
                {
                    Text = item.KeyType,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                typeTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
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
        PrimaryActionStateChanged?.Invoke(CanImport, GetPrimaryButtonText());
    }

    private void UpdateFooterStatusText(string text)
    {
        _footerStatus = text ?? "";
        TxtInlineFooterStatus.Text = _footerStatus;
        TxtInlineFooterStatus.Visibility = _showInlineStatusFooter && !string.IsNullOrWhiteSpace(_footerStatus)
            ? Visibility.Visible
            : Visibility.Collapsed;
        FooterStatusChanged?.Invoke(_footerStatus);
    }

    public void SelectAll()
    {
        foreach (var cb in _checkBoxes.Values)
            cb.IsChecked = true;
        UpdateImportButtonState();
    }

    public void SelectNone()
    {
        foreach (var cb in _checkBoxes.Values)
            cb.IsChecked = false;
        UpdateImportButtonState();
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => SelectAll();
    private void OnSelectNoneClick(object sender, RoutedEventArgs e) => SelectNone();

    private void OnCopyInstallCmdClick(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(TxtInstallCmd.Text);
        TxtGuidanceNotice.Text = "已复制安装命令";
    }

    private async void OnRecheckClick(object sender, RoutedEventArgs e) => await CheckAndScanAsync();
}
