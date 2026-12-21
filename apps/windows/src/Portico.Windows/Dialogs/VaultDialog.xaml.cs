using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class VaultDialog : Wpf.Ui.Controls.FluentWindow
{
    private readonly DaemonClient _client;
    private readonly WindowsKeyStore _keyStore;
    private bool _initialized;

    public VaultDialog(DaemonClient client, WindowsKeyStore keyStore)
    {
        InitializeComponent();
        _client = client;
        _keyStore = keyStore;
        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await RefreshAsync();
        };
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private async Task RefreshAsync()
    {
        try
        {
            JsonNode? st = await _client.CallRawAsync("vault.status");
            _initialized = st?["initialized"]?.GetValue<bool>() == true;
            bool unlocked = st?["unlocked"]?.GetValue<bool>() == true;
            int count = st?["secret_count"]?.GetValue<int>() ?? 0;
            TxtVaultState.Text = !_initialized
                ? "尚未初始化 · 点击「DPAPI 自动」或输入主密码完成初始化"
                : unlocked
                    ? $"已解锁 · 共保存 {count} 条加密凭据 · Argon2id + XChaCha20-Poly1305 保护"
                    : "已锁定 · 解锁后可管理托管密钥与密码";
            BtnUnlock.Content = _initialized ? "解锁" : "初始化";
            await RefreshSecretsAsync(unlocked);
        }
        catch (Exception ex)
        {
            TxtVaultState.Text = $"状态读取失败：{ex.Message}";
        }
    }

    private async Task RefreshSecretsAsync(bool unlocked)
    {
        SecretsPanel.Children.Clear();
        if (!unlocked)
        {
            SecretsPanel.Children.Add(new TextBlock
            {
                Text = "密钥库当前处于锁定状态。",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12
            });
            return;
        }
        try
        {
            JsonNode? arr = await _client.CallRawAsync("vault.list");
            var items = arr?.AsArray();
            if (items is null || items.Count == 0)
            {
                SecretsPanel.Children.Add(new TextBlock
                {
                    Text = "尚未保存任何密钥或凭据。",
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12
                });
                return;
            }

            foreach (var item in items)
            {
                string id = item?["id"]?.GetValue<string>() ?? "";
                string name = item?["name"]?.GetValue<string>() ?? "凭据";
                string kind = item?["kind"]?.GetValue<string>() ?? "key";

                var rowBorder = new Border
                {
                    BorderBrush = (Brush)FindResource("BorderSubtleBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(2, 7, 2, 7)
                };
                var dp = new DockPanel();
                var btnDel = new Button
                {
                    Content = "删除",
                    Style = (Style)FindResource("DangerButton"),
                    Padding = new Thickness(9, 2.5, 9, 2.5),
                    FontSize = 11.5
                };
                btnDel.Click += async (_, _) =>
                {
                    await _client.CallRawAsync("vault.delete_secret", new Dictionary<string, object?> { ["id"] = id });
                    await RefreshAsync();
                };
                DockPanel.SetDock(btnDel, Dock.Right);
                dp.Children.Add(btnDel);

                dp.Children.Add(new TextBlock
                {
                    Text = $"{name}  ({kind})",
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("TextPrimaryBrush")
                });
                rowBorder.Child = dp;
                SecretsPanel.Children.Add(rowBorder);
            }
        }
        catch { }
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        string pw = PassBox.Password;
        if (string.IsNullOrEmpty(pw))
        {
            ConfirmDialog.ShowInfo(this, "凭据密钥库", "请输入主密码，或点击「DPAPI 自动」。");
            return;
        }
        try
        {
            string method = _initialized ? "vault.unlock" : "vault.init";
            await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = pw });
            PassBox.Clear();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "密钥库错误", ex.Message);
        }
    }

    private async void OnDpapiClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (key, _) = _keyStore.LoadOrCreateKey();
            string method = _initialized ? "vault.unlock" : "vault.init";
            await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = key });
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "DPAPI 解锁失败", ex.Message);
        }
    }

    private async void OnLockClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _client.CallRawAsync("vault.lock");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "锁定失败", ex.Message);
        }
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Portico 加密备份 (*.portico.backup.json)|*.json", FileName = "portico-backup.json" };
        if (dlg.ShowDialog() != true) return;
        var pwDlg = new TextPromptDialog("导出加密备份", "请输入用于加密迁移备份文件的密码：") { Owner = this };
        if (pwDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(pwDlg.Value)) return;
        try
        {
            await _client.CallRawAsync("vault.export_backup", new Dictionary<string, object?>
            {
                ["path"] = dlg.FileName,
                ["passphrase"] = pwDlg.Value
            });
            ConfirmDialog.ShowInfo(this, "密钥库备份", $"已导出加密备份至：\n{dlg.FileName}");
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "导出失败", ex.Message);
        }
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Portico 加密备份 (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        var pwDlg = new TextPromptDialog("导入加密备份", "请输入该备份文件的解密密码：") { Owner = this };
        if (pwDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(pwDlg.Value)) return;
        try
        {
            await _client.CallRawAsync("vault.import_backup", new Dictionary<string, object?>
            {
                ["path"] = dlg.FileName,
                ["passphrase"] = pwDlg.Value
            });
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "导入失败", ex.Message);
        }
    }
}
