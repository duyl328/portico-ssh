using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class VaultContent
{
    public void BeginExportBackup()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Portico 加密备份 (*.portico.backup.json)|*.json",
            FileName = "portico-backup.json"
        };
        if (dlg.ShowDialog() != true) return;
        ShowBackupPrompt(BackupMode.Export, dlg.FileName);
    }

    public void BeginImportBackup()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Portico 加密备份 (*.json)|*.json"
        };
        if (dlg.ShowDialog() != true) return;
        ShowBackupPrompt(BackupMode.Import, dlg.FileName);
    }

    private void PromptRevealSecret(VaultDialogSecretItem item)
    {
        _pendingAction = PendingActionKind.Reveal;
        _pendingSecret = item;
        PendingActionInfoBar.Severity = WpfUi.InfoBarSeverity.Warning;
        PendingActionInfoBar.Title = $"确认解密查看「{item.Name}」？";
        PendingActionInfoBar.Message = "默认遮罩显示，关闭弹窗后自动清空内存引用。";
        PendingActionBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
        PendingActionBanner.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
        BtnConfirmPendingAction.Content = "解密查看";
        BtnConfirmPendingAction.Appearance = WpfUi.ControlAppearance.Primary;
        PendingActionBanner.Visibility = Visibility.Visible;
    }

    private void PromptDeleteSecret(VaultDialogSecretItem item)
    {
        _pendingAction = PendingActionKind.Delete;
        _pendingSecret = item;
        PendingActionInfoBar.Severity = WpfUi.InfoBarSeverity.Error;
        PendingActionInfoBar.Title = $"确认永久删除「{item.Name}」？";
        PendingActionInfoBar.Message = "此操作不可撤销，关联主机将无法继续使用该凭据。";
        PendingActionBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCriticalBackgroundBrush");
        PendingActionBanner.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
        BtnConfirmPendingAction.Content = "确认删除";
        BtnConfirmPendingAction.Appearance = WpfUi.ControlAppearance.Danger;
        PendingActionBanner.Visibility = Visibility.Visible;
    }

    private void ClearPendingAction()
    {
        _pendingAction = PendingActionKind.None;
        _pendingSecret = null;
        PendingActionBanner.Visibility = Visibility.Collapsed;
    }

    private void OnCancelPendingActionClick(object sender, RoutedEventArgs e) => ClearPendingAction();

    private async void OnConfirmPendingActionClick(object sender, RoutedEventArgs e)
    {
        var action = _pendingAction;
        var secret = _pendingSecret;
        ClearPendingAction();
        if (secret is null) return;

        if (action == PendingActionKind.Reveal)
        {
            await ExecuteRevealSecretAsync(secret.Id, secret.Name);
        }
        else if (action == PendingActionKind.Delete)
        {
            await ExecuteDeleteSecretAsync(secret.Id, secret.Name);
        }
    }

    private async Task ExecuteRevealSecretAsync(string id, string name)
    {
        try
        {
            JsonNode? res = await _client.CallRawAsync("vault.reveal_secret", new Dictionary<string, object?> { ["query"] = id });
            var payload = res?["payload"];
            string kind = payload?["kind"]?.GetValue<string>() ?? "ssh_private_key";
            _revealedKind = kind;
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
            ShowFeedback($"查看凭据失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private async Task ExecuteDeleteSecretAsync(string id, string name)
    {
        try
        {
            await _client.CallRawAsync("vault.delete_secret", new Dictionary<string, object?> { ["query"] = id });
            ClearRevealState();
            ShowFeedback($"已永久删除凭据「{name}」。", WpfUi.InfoBarSeverity.Success);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback($"删除失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private void UpdateRevealText()
    {
        if (string.IsNullOrEmpty(_revealedPlaintext))
        {
            RevealValueBox.Text = "";
            RevealValueBox.SetResourceReference(Control.FontFamilyProperty, "UiFont");
            return;
        }

        bool useMono = _revealUnmasked && !string.Equals(_revealedKind, "password", StringComparison.OrdinalIgnoreCase);
        RevealValueBox.SetResourceReference(Control.FontFamilyProperty, useMono ? "MonoFont" : "UiFont");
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
        RevealValueBox.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        RevealCard.Visibility = Visibility.Collapsed;
    }

    private void ShowBackupPrompt(BackupMode mode, string filePath)
    {
        _backupMode = mode;
        _backupFilePath = filePath;
        TxtBackupTitle.Text = mode == BackupMode.Export ? "导出加密备份 · 设置保护密码" : "导入加密备份 · 输入解密密码";
        TxtBackupPath.Text = filePath;
        TxtBackupPath.ToolTip = filePath;
        BtnConfirmBackup.Content = mode == BackupMode.Export ? "加密导出" : "解密导入";
        BackupPassBox.Clear();
        BackupCard.Visibility = Visibility.Visible;
        BackupPassBox.Focus();
    }

    private void ClearBackupPrompt()
    {
        _backupMode = BackupMode.None;
        _backupFilePath = null;
        BackupPassBox.Clear();
        BackupCard.Visibility = Visibility.Collapsed;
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
            ShowFeedback("凭据明文已复制到剪贴板，请在使用后及时清理剪贴板历史。", WpfUi.InfoBarSeverity.Informational);
        }
    }

    private void OnCloseRevealClick(object sender, RoutedEventArgs e) => ClearRevealState();

    private void OnToggleAddFormClick(object sender, RoutedEventArgs e)
    {
        if (!_unlocked && AddSecretCard.Visibility != Visibility.Visible)
        {
            ShowFeedback("密钥库已锁定，请先解锁后再新增或导入凭据。", WpfUi.InfoBarSeverity.Warning);
            return;
        }

        AddSecretCard.Visibility = AddSecretCard.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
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
            ShowFeedback($"读取私钥文件失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private async void OnSaveSecretClick(object sender, RoutedEventArgs e)
    {
        string name = NewSecretNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            ShowFeedback("请先填写凭据名称。", WpfUi.InfoBarSeverity.Error);
            NewSecretNameBox.Focus();
            return;
        }

        string kind = (NewSecretKindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ssh_private_key";
        Dictionary<string, object?> payload;
        if (kind == "password")
        {
            string pwd = NewPasswordBox.Password;
            if (string.IsNullOrEmpty(pwd))
            {
                ShowFeedback("请输入要保存的登录密码。", WpfUi.InfoBarSeverity.Error);
                NewPasswordBox.Focus();
                return;
            }
            payload = new Dictionary<string, object?> { ["kind"] = "password", ["password"] = pwd };
        }
        else
        {
            string pem = NewKeyPemBox.Text.Trim();
            if (string.IsNullOrEmpty(pem))
            {
                ShowFeedback("请粘贴 SSH 私钥内容或点击「从私钥文件读取…」。", WpfUi.InfoBarSeverity.Error);
                NewKeyPemBox.Focus();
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
            ShowFeedback($"已加密保存凭据「{name}」至本地 Vault。", WpfUi.InfoBarSeverity.Success);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback($"保存凭据失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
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
            ShowFeedback("请输入主密码，或点击「DPAPI 自动」。", WpfUi.InfoBarSeverity.Warning);
            PassBox.Focus();
            return;
        }

        try
        {
            string method = _initialized ? "vault.unlock" : "vault.init";
            await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = pw });
            PassBox.Clear();
            ShowFeedback(_initialized ? "密钥库已解锁。" : "密钥库已完成初始化并解锁。", WpfUi.InfoBarSeverity.Success);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback($"密钥库错误：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private async void OnDpapiClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (key, _) = _keyStore.LoadOrCreateKey();
            string method = _initialized ? "vault.unlock" : "vault.init";
            await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = key });
            ShowFeedback("已通过 Windows DPAPI 完成密钥库解锁。", WpfUi.InfoBarSeverity.Success);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback($"DPAPI 解锁失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private async void OnLockClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _client.CallRawAsync("vault.lock");
            ClearSensitiveState();
            ShowFeedback("密钥库已手动锁定（内存密钥已清零）。", WpfUi.InfoBarSeverity.Informational);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback($"锁定失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private void OnExportClick(object sender, RoutedEventArgs e) => BeginExportBackup();

    private void OnImportClick(object sender, RoutedEventArgs e) => BeginImportBackup();

    private void OnCancelBackupClick(object sender, RoutedEventArgs e) => ClearBackupPrompt();

    private async void OnConfirmBackupClick(object sender, RoutedEventArgs e)
    {
        string passphrase = BackupPassBox.Password;
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            ShowFeedback("请输入用于备份文件加解密的有效密码。", WpfUi.InfoBarSeverity.Error);
            BackupPassBox.Focus();
            return;
        }

        var mode = _backupMode;
        var path = _backupFilePath;
        if (string.IsNullOrWhiteSpace(path) || mode == BackupMode.None)
            return;

        BtnConfirmBackup.IsEnabled = false;
        try
        {
            string rpcMethod = mode == BackupMode.Export ? "vault.export_backup" : "vault.import_backup";
            await _client.CallRawAsync(rpcMethod, new Dictionary<string, object?>
            {
                ["path"] = path,
                ["passphrase"] = passphrase
            });
            ClearBackupPrompt();
            if (mode == BackupMode.Export)
            {
                ShowFeedback($"已导出加密备份至：{path}", WpfUi.InfoBarSeverity.Success);
            }
            else
            {
                ShowFeedback("已成功从加密备份恢复凭据。", WpfUi.InfoBarSeverity.Success);
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"{(mode == BackupMode.Export ? "导出" : "导入")}失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
        finally
        {
            BtnConfirmBackup.IsEnabled = true;
        }
    }
}
