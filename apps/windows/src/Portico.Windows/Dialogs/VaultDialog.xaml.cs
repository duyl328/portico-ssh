using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class VaultDialog : Window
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

    private async Task RefreshAsync()
    {
        try
        {
            JsonNode? st = await _client.CallRawAsync("vault.status");
            _initialized = st?["initialized"]?.GetValue<bool>() == true;
            bool unlocked = st?["unlocked"]?.GetValue<bool>() == true;
            int count = st?["secret_count"]?.GetValue<int>() ?? 0;
            TxtVaultState.Text = !_initialized
                ? "Not initialized yet · Click DPAPI Auto or enter a passphrase to initialize"
                : unlocked
                    ? $"Unlocked · {count} stored secret(s) · Protected by Argon2id + XChaCha20-Poly1305"
                    : "Locked · Unlock to access managed keys & passwords";
            BtnUnlock.Content = _initialized ? "Unlock" : "Initialize";
            await RefreshSecretsAsync(unlocked);
        }
        catch (Exception ex)
        {
            TxtVaultState.Text = $"Status error: {ex.Message}";
        }
    }

    private async Task RefreshSecretsAsync(bool unlocked)
    {
        SecretsPanel.Children.Clear();
        if (!unlocked)
        {
            SecretsPanel.Children.Add(new TextBlock
            {
                Text = "Vault is locked.",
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
                    Text = "No secrets stored yet.",
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12
                });
                return;
            }

            foreach (var item in items)
            {
                string id = item?["id"]?.GetValue<string>() ?? "";
                string name = item?["name"]?.GetValue<string>() ?? "Secret";
                string kind = item?["kind"]?.GetValue<string>() ?? "key";

                var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var btnDel = new Button
                {
                    Content = "Remove",
                    Style = (Style)FindResource("DangerButton"),
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11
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
                SecretsPanel.Children.Add(dp);
            }
        }
        catch { }
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        string pw = PassBox.Password;
        if (string.IsNullOrEmpty(pw))
        {
            MessageBox.Show("Enter a passphrase or click DPAPI Auto.", "Vault");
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
            MessageBox.Show(ex.Message, "Vault Error");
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
            MessageBox.Show(ex.Message, "DPAPI Unlock Error");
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
            MessageBox.Show(ex.Message, "Vault Lock Error");
        }
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Portico Backup (*.portico.backup.json)|*.json", FileName = "portico-backup.json" };
        if (dlg.ShowDialog() != true) return;
        var pwDlg = new TextPromptDialog("Export Backup", "Passphrase to encrypt portable backup:");
        if (pwDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(pwDlg.Value)) return;
        try
        {
            await _client.CallRawAsync("vault.export_backup", new Dictionary<string, object?>
            {
                ["path"] = dlg.FileName,
                ["passphrase"] = pwDlg.Value
            });
            MessageBox.Show($"Exported backup to {dlg.FileName}", "Vault Backup");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Export Error");
        }
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Portico Backup (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        var pwDlg = new TextPromptDialog("Import Backup", "Backup decryption passphrase:");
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
            MessageBox.Show(ex.Message, "Import Error");
        }
    }
}
