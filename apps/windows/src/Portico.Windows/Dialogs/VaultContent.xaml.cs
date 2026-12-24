using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Services;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Reusable Fluent 2 Vault management body (lock/unlock/DPAPI, secret CRUD, masked reveal,
/// and encrypted backup export/import) shared between native <see cref="WpfUi.ContentDialog"/>
/// and <see cref="VaultDialog"/>.
/// </summary>
public partial class VaultContent : UserControl
{
    private enum PendingActionKind { None, Reveal, Delete }
    private enum BackupMode { None, Export, Import }

    private readonly DaemonClient _client;
    private readonly WindowsKeyStore _keyStore;
    private bool _initialized;
    private bool _unlocked;
    private int _secretCount;

    private string? _revealedPlaintext;
    private string _revealedKind = "ssh_private_key";
    private bool _revealUnmasked;

    private PendingActionKind _pendingAction;
    private VaultDialogSecretItem? _pendingSecret;

    private BackupMode _backupMode;
    private string? _backupFilePath;

    public bool IsVaultInitialized => _initialized;
    public bool IsUnlocked => _unlocked;
    public int SecretCount => _secretCount;

    public bool ShowInlineBackupActions
    {
        get => InlineBackupButtons.Visibility == Visibility.Visible;
        set => InlineBackupButtons.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public VaultContent(
        DaemonClient client,
        WindowsKeyStore keyStore,
        bool openAddForm = false,
        bool showInlineBackupActions = false)
    {
        InitializeComponent();
        _client = client;
        _keyStore = keyStore;
        ShowInlineBackupActions = showInlineBackupActions;
        if (openAddForm)
            AddSecretCard.Visibility = Visibility.Visible;
    }

    public void LoadQaFixture()
    {
        _initialized = true;
        _unlocked = true;
        _secretCount = 3;
        UpdateStatusBanner(initialized: true, unlocked: true, count: 3);
        BtnUnlock.Content = "解锁";
        BtnShowAddForm.IsEnabled = true;
        BtnLock.IsEnabled = true;

        SecretsPanel.Children.Clear();
        var samples = new VaultDialogSecretItem[]
        {
            new("qa-1", "portico-5090-ed25519", "ssh_private_key"),
            new("qa-2", "portico-win11-ed25519", "ssh_private_key"),
            new("qa-3", "router-root-pwd", "password")
        };
        foreach (var item in samples)
        {
            SecretsPanel.Children.Add(VaultDialogRowBuilder.BuildSecretRow(item, null, null));
        }
    }

    public void LoadLockedQaFixture()
    {
        _initialized = true;
        _unlocked = false;
        _secretCount = 0;
        UpdateStatusBanner(initialized: true, unlocked: false, count: 0);
        BtnUnlock.Content = "解锁";
        BtnShowAddForm.IsEnabled = false;
        BtnLock.IsEnabled = false;
        AddSecretCard.Visibility = Visibility.Collapsed;
        ClearRevealState();
        SecretsPanel.Children.Clear();
        SecretsPanel.Children.Add(VaultDialogRowBuilder.BuildEmptyNotice("密钥库当前处于锁定状态，解锁后可管理已托管凭据。"));
    }

    public void ClearSensitiveState()
    {
        ClearRevealState();
        ClearPendingAction();
        ClearBackupPrompt();
        PassBox.Clear();
        NewKeyPemBox.Clear();
        NewKeyPassphraseBox.Clear();
        NewPasswordBox.Clear();
    }

    public async Task RefreshAsync()
    {
        try
        {
            JsonNode? st = await _client.CallRawAsync("vault.status");
            _initialized = st?["initialized"]?.GetValue<bool>() == true;
            _unlocked = st?["unlocked"]?.GetValue<bool>() == true;
            _secretCount = st?["secret_count"]?.GetValue<int>() ?? 0;

            UpdateStatusBanner(_initialized, _unlocked, _secretCount);
            BtnUnlock.Content = _initialized ? "解锁" : "初始化";
            BtnShowAddForm.IsEnabled = _unlocked;
            BtnLock.IsEnabled = _unlocked;
            if (!_unlocked)
            {
                AddSecretCard.Visibility = Visibility.Collapsed;
                ClearRevealState();
                ClearPendingAction();
            }
            await RefreshSecretsAsync(_unlocked);
        }
        catch (Exception ex)
        {
            ShowFeedback($"密钥库状态读取失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private void UpdateStatusBanner(bool initialized, bool unlocked, int count)
    {
        if (!initialized)
        {
            VaultStatusInfoBar.Severity = WpfUi.InfoBarSeverity.Informational;
            VaultStatusInfoBar.Title = "密钥库尚未初始化";
            VaultStatusInfoBar.Message = "点击「DPAPI 自动」或输入主密码完成初始化";
            VaultStatusBanner.SetResourceReference(Border.BackgroundProperty, "ElevatedCardBgBrush");
            VaultStatusBanner.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            TxtSecretsHeader.Text = "已存储的密钥与凭据";
        }
        else if (unlocked)
        {
            // Phase 2 Healthy State is Quiet: unlocked healthy Vault uses neutral surface + Informational severity.
            VaultStatusInfoBar.Severity = WpfUi.InfoBarSeverity.Informational;
            VaultStatusInfoBar.Title = $"密钥库已解锁 · 共保存 {count} 条加密凭据";
            VaultStatusInfoBar.Message = "Argon2id + XChaCha20-Poly1305 本地加密保护";
            VaultStatusBanner.SetResourceReference(Border.BackgroundProperty, "ElevatedCardBgBrush");
            VaultStatusBanner.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            TxtSecretsHeader.Text = $"已存储的密钥与凭据 ({count})";
        }
        else
        {
            VaultStatusInfoBar.Severity = WpfUi.InfoBarSeverity.Warning;
            VaultStatusInfoBar.Title = "密钥库已锁定";
            VaultStatusInfoBar.Message = "解锁后可管理托管 SSH 私钥、登录密码与加密备份";
            VaultStatusBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            VaultStatusBanner.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
            TxtSecretsHeader.Text = "已存储的密钥与凭据";
        }
    }

    private async Task RefreshSecretsAsync(bool unlocked)
    {
        SecretsPanel.Children.Clear();
        if (!unlocked)
        {
            SecretsPanel.Children.Add(VaultDialogRowBuilder.BuildEmptyNotice("密钥库当前处于锁定状态。"));
            return;
        }

        try
        {
            JsonNode? arr = await _client.CallRawAsync("vault.list");
            var items = arr?.AsArray();
            if (items is null || items.Count == 0)
            {
                SecretsPanel.Children.Add(
                    VaultDialogRowBuilder.BuildEmptyNotice("尚未保存任何密钥或凭据。点击右上角「新增 / 导入凭据」添加。"));
                return;
            }

            foreach (var item in items)
            {
                var rowItem = new VaultDialogSecretItem(
                    item?["id"]?.GetValue<string>() ?? "",
                    item?["name"]?.GetValue<string>() ?? "凭据",
                    item?["kind"]?.GetValue<string>() ?? "ssh_private_key");

                SecretsPanel.Children.Add(VaultDialogRowBuilder.BuildSecretRow(
                    rowItem,
                    onReveal: PromptRevealSecret,
                    onDelete: PromptDeleteSecret));
            }
        }
        catch (Exception ex)
        {
            ShowFeedback($"凭据列表刷新失败：{ex.Message}", WpfUi.InfoBarSeverity.Error);
        }
    }

    private void OnMasterPasswordPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            OnUnlockClick(sender, e);
        }
    }

    private void OnBackupPasswordPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            OnConfirmBackupClick(sender, e);
        }
    }

    private void OnNewSecretPasswordPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            OnSaveSecretClick(sender, e);
        }
    }

    private void ShowFeedback(string message, WpfUi.InfoBarSeverity severity)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
        FeedbackInfoBar.Visibility = Visibility.Visible;
    }
}
