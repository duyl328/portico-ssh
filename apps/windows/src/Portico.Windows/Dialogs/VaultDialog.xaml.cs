using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class VaultDialog : WpfUi.FluentWindow
{
    private readonly DaemonClient _client;
    private readonly WindowsKeyStore _keyStore;
    private bool _initialized;
    private bool _unlocked;
    private string? _revealedPlaintext;
    private bool _revealUnmasked;

    public VaultDialog(DaemonClient client, WindowsKeyStore keyStore, bool openAddForm = false)
    {
        InitializeComponent();
        _client = client;
        _keyStore = keyStore;
        if (openAddForm)
            AddSecretCard.Visibility = Visibility.Visible;
        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await RefreshAsync();
        };
    }

    public void LoadQaFixture()
    {
        _initialized = true;
        _unlocked = true;
        TxtVaultState.Text = "已解锁 · 共保存 3 条加密凭据 · Argon2id + XChaCha20-Poly1305 保护";
        BtnUnlock.Content = "解锁";
        BtnShowAddForm.IsEnabled = true;
        SecretsPanel.Children.Clear();
        var samples = new (string Name, string Kind)[]
        {
            ("portico-5090-ed25519", "SSH 私钥"),
            ("portico-win11-ed25519", "SSH 私钥"),
            ("router-root-pwd", "密码")
        };
        foreach (var (name, kindLabel) in samples)
        {
            SecretsPanel.Children.Add(BuildSecretRow(name, kindLabel, null, null));
        }
    }

    private static Border BuildSecretRow(string name, string kindLabel, RoutedEventHandler? onReveal, RoutedEventHandler? onDelete)
    {
        var rowBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(2, 8, 2, 8)
        };
        rowBorder.SetResourceReference(Border.BorderBrushProperty, "CardDividerBrush");

        var dp = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnReveal = new WpfUi.Button
        {
            Content = "查看",
            Appearance = WpfUi.ControlAppearance.Secondary,
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0)
        };
        if (onReveal is not null) btnReveal.Click += onReveal;
        btns.Children.Add(btnReveal);

        var btnDel = new WpfUi.Button
        {
            Content = "删除",
            Appearance = WpfUi.ControlAppearance.Danger,
            Foreground = Brushes.White,
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11.5
        };
        if (onDelete is not null) btnDel.Click += onDelete;
        btns.Children.Add(btnDel);

        DockPanel.SetDock(btns, Dock.Right);
        dp.Children.Add(btns);

        var infoPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        infoPanel.Children.Add(nameText);

        var kindText = new TextBlock
        {
            Text = kindLabel,
            FontSize = 11
        };
        kindText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var kindBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = kindText
        };
        kindBadge.SetResourceReference(Border.BackgroundProperty, "SegmentedTrackBgBrush");
        infoPanel.Children.Add(kindBadge);

        dp.Children.Add(infoPanel);
        rowBorder.Child = dp;
        return rowBorder;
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
            _unlocked = st?["unlocked"]?.GetValue<bool>() == true;
            int count = st?["secret_count"]?.GetValue<int>() ?? 0;
            TxtVaultState.Text = !_initialized
                ? "尚未初始化 · 点击「DPAPI 自动」或输入主密码完成初始化"
                : _unlocked
                    ? $"已解锁 · 共保存 {count} 条加密凭据 · Argon2id + XChaCha20-Poly1305 保护"
                    : "已锁定 · 解锁后可管理托管密钥与密码";
            BtnUnlock.Content = _initialized ? "解锁" : "初始化";
            BtnShowAddForm.IsEnabled = _unlocked;
            if (!_unlocked)
            {
                AddSecretCard.Visibility = Visibility.Collapsed;
                ClearRevealState();
            }
            await RefreshSecretsAsync(_unlocked);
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
            var lockedMsg = new TextBlock
            {
                Text = "密钥库当前处于锁定状态。",
                FontSize = 12
            };
            lockedMsg.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            SecretsPanel.Children.Add(lockedMsg);
            return;
        }
        try
        {
            JsonNode? arr = await _client.CallRawAsync("vault.list");
            var items = arr?.AsArray();
            if (items is null || items.Count == 0)
            {
                var emptyMsg = new TextBlock
                {
                    Text = "尚未保存任何密钥或凭据。点击右上角「新增 / 导入凭据」添加。",
                    FontSize = 12
                };
                emptyMsg.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                SecretsPanel.Children.Add(emptyMsg);
                return;
            }

            foreach (var item in items)
            {
                string id = item?["id"]?.GetValue<string>() ?? "";
                string name = item?["name"]?.GetValue<string>() ?? "凭据";
                string kind = item?["kind"]?.GetValue<string>() ?? "ssh_private_key";
                string kindLabel = kind == "password" ? "密码" : "SSH 私钥";

                var rowBorder = BuildSecretRow(
                    name,
                    kindLabel,
                    async (_, _) => await RevealSecretAsync(id, name),
                    async (_, _) =>
                    {
                        if (!ConfirmDialog.ShowConfirm(this, "删除凭据",
                                $"确定从加密密钥库永久删除「{name}」？",
                                confirmLabel: "确认删除", isDestructive: true))
                            return;
                        try
                        {
                            await _client.CallRawAsync("vault.delete_secret", new Dictionary<string, object?> { ["query"] = id });
                            ClearRevealState();
                            await RefreshAsync();
                        }
                        catch (Exception ex) { ConfirmDialog.ShowInfo(this, "删除失败", ex.Message); }
                    });
                SecretsPanel.Children.Add(rowBorder);
            }
        }
        catch { }
    }

    private async Task RevealSecretAsync(string id, string name)
    {
        if (!ConfirmDialog.ShowConfirm(this, "安全查看凭据",
                $"确定解密并查看「{name}」的敏感内容？\n（默认遮罩显示，关闭窗口后自动清空内存引用）",
                confirmLabel: "解密查看"))
            return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("vault.reveal_secret", new Dictionary<string, object?> { ["query"] = id });
            var payload = res?["payload"];
            string? kind = payload?["kind"]?.GetValue<string>();
            _revealedPlaintext = kind == "password"
                ? payload?["password"]?.GetValue<string>() ?? ""
                : payload?["private_key_pem"]?.GetValue<string>() ?? "";
            _revealUnmasked = false;
            TxtRevealTitle.Text = $"已解密凭据 · {name}（{(kind == "password" ? "登录密码" : "SSH 私钥")}）";
            UpdateRevealText();
            RevealCard.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "查看凭据失败", ex.Message);
        }
    }

    private void UpdateRevealText()
    {
        if (string.IsNullOrEmpty(_revealedPlaintext))
        {
            RevealValueBox.Text = "";
            return;
        }
        RevealValueBox.Text = _revealUnmasked
            ? _revealedPlaintext
            : new string('•', Math.Clamp(_revealedPlaintext.Length, 12, 48));
        BtnRevealToggleMask.Content = _revealUnmasked ? "隐藏明文" : "显示明文";
    }

    private void ClearRevealState()
    {
        _revealedPlaintext = null;
        _revealUnmasked = false;
        RevealValueBox.Text = "";
        RevealCard.Visibility = Visibility.Collapsed;
    }

    private void OnToggleRevealMaskClick(object sender, RoutedEventArgs e)
    {
        _revealUnmasked = !_revealUnmasked;
        UpdateRevealText();
    }

    private void OnCopyRevealedClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_revealedPlaintext))
        {
            Clipboard.SetText(_revealedPlaintext);
            ConfirmDialog.ShowInfo(this, "已复制到剪贴板", "凭据明文已复制，请在使用后及时清理剪贴板历史。");
        }
    }

    private void OnCloseRevealClick(object sender, RoutedEventArgs e) => ClearRevealState();

    private void OnToggleAddFormClick(object sender, RoutedEventArgs e)
    {
        if (!_unlocked && AddSecretCard.Visibility != Visibility.Visible)
        {
            ConfirmDialog.ShowInfo(this, "密钥库已锁定", "请先解锁密钥库后再新增或导入凭据。");
            return;
        }
        AddSecretCard.Visibility = AddSecretCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnNewSecretKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NewKeyInputs is null || NewPasswordInputs is null) return;
        string kind = (NewSecretKindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ssh_private_key";
        NewKeyInputs.Visibility = kind == "ssh_private_key" ? Visibility.Visible : Visibility.Collapsed;
        NewPasswordInputs.Visibility = kind == "password" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLoadKeyFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择本地 SSH 私钥文件",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            NewKeyPemBox.Text = File.ReadAllText(dlg.FileName);
            if (string.IsNullOrWhiteSpace(NewSecretNameBox.Text))
                NewSecretNameBox.Text = Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "读取私钥文件失败", ex.Message);
        }
    }

    private async void OnSaveSecretClick(object sender, RoutedEventArgs e)
    {
        string name = NewSecretNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            ConfirmDialog.ShowInfo(this, "缺少名称", "请先填写凭据名称。");
            return;
        }

        string kind = (NewSecretKindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ssh_private_key";
        Dictionary<string, object?> payload;
        if (kind == "password")
        {
            string pwd = NewPasswordBox.Password;
            if (string.IsNullOrEmpty(pwd))
            {
                ConfirmDialog.ShowInfo(this, "缺少密码", "请输入要保存的登录密码。");
                return;
            }
            payload = new Dictionary<string, object?> { ["kind"] = "password", ["password"] = pwd };
        }
        else
        {
            string pem = NewKeyPemBox.Text.Trim();
            if (string.IsNullOrEmpty(pem))
            {
                ConfirmDialog.ShowInfo(this, "缺少私钥内容", "请粘贴 SSH 私钥 PEM 内容或点击「从私钥文件读取…」。");
                return;
            }
            payload = new Dictionary<string, object?> { ["kind"] = "ssh_private_key", ["private_key_pem"] = pem };
            if (!string.IsNullOrEmpty(NewKeyPassphraseBox.Password))
                payload["passphrase"] = NewKeyPassphraseBox.Password;
        }

        BtnSaveSecret.IsEnabled = false;
        try
        {
            await _client.CallRawAsync("vault.put_secret", new Dictionary<string, object?>
            {
                ["name"] = name,
                ["payload"] = payload
            });
            NewSecretNameBox.Clear();
            NewKeyPemBox.Clear();
            NewKeyPassphraseBox.Clear();
            NewPasswordBox.Clear();
            AddSecretCard.Visibility = Visibility.Collapsed;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ConfirmDialog.ShowInfo(this, "保存凭据失败", ex.Message);
        }
        finally
        {
            BtnSaveSecret.IsEnabled = true;
        }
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
