using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class VaultView : UserControl
{
    private DaemonClient? _client;
    private WindowsKeyStore? _keyStore;
    private IFluentDialogService? _dialogService;
    private List<HostItem> _hosts = new();
    private bool _unlocked = true;

    public event Action<string>? ToastRequested;
    public event Action? OpenVaultDialogRequested;
    public event Action<bool>? VaultLockStateChanged;
    public event Action? HostsChanged;

    public VaultView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client, WindowsKeyStore keyStore, IFluentDialogService? dialogService = null)
    {
        _client = client;
        _keyStore = keyStore;
        _dialogService = dialogService;
    }

    private IFluentDialogService? ResolveDialogService() =>
        _dialogService ?? (Window.GetWindow(this) as MainWindow)?.DialogService;

    public void SetHosts(IReadOnlyList<HostItem> hosts)
    {
        _hosts = hosts?.ToList() ?? new List<HostItem>();
    }

    public void LoadQaFixture()
    {
        _unlocked = true;
        var rows = new List<VaultSecretRow>
        {
            new("s1", "portico-5090-ed25519", "ssh_private_key",
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI9fA4kLxQ2pR8vC7eT1nW portico-managed",
                "SHA256:9fA4kLxQ2pR8vC7eT1nW0zH5mJ3yB6dU4sE8gK2wN1o",
                "2026-12-18"),
            new("s2", "portico-win11-ed25519", "ssh_private_key",
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIkP7mN2vQ8rS4tW1xY9zA portico-managed",
                "SHA256:kP7mN2vQ8rS4tW1xY9zA3cD6eF8gH1jK4mL7nP0qR2s",
                "2026-12-20"),
            new("s3", "portico-gomami-ed25519", "ssh_private_key",
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI2xR9vM4pL8nK1jH5gF3d portico-managed",
                "SHA256:2xR9vM4pL8nK1jH5gF3dB7cV9nM1qW3eR5tY7uI9oP1a",
                "2026-12-22")
        };
        UpdateHeader(unlocked: true, count: rows.Count);
        RenderRows(rows);
    }

    public void LoadLockedQaFixture()
    {
        _unlocked = false;
        UpdateHeader(unlocked: false, count: 0);
        RenderLockedPlaceholder();
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        try
        {
            var status = await _client.CallRawAsync("vault.status");
            bool unlocked = status?["unlocked"]?.GetValue<bool>() ?? false;
            int count = status?["secret_count"]?.GetValue<int>() ?? 0;
            _unlocked = unlocked;
            UpdateHeader(unlocked, count);
            VaultLockStateChanged?.Invoke(unlocked);

            if (!unlocked)
            {
                RenderLockedPlaceholder();
                return;
            }

            var list = await _client.CallRawAsync("vault.list");
            var rows = new List<VaultSecretRow>();
            if (list is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    string id = item?["id"]?.GetValue<string>() ?? "";
                    string name = item?["name"]?.GetValue<string>() ?? "unnamed";
                    string kind = item?["kind"]?.GetValue<string>() ?? "ssh_private_key";
                    string? pub = item?["public_key"]?.GetValue<string>();
                    string? fp = item?["fingerprint"]?.GetValue<string>();
                    string? createdAt = FormatShortDate(item?["created_at"]?.GetValue<string>());
                    rows.Add(new VaultSecretRow(id, name, kind, pub, fp, createdAt));
                }
            }
            UpdateHeader(unlocked: true, count: rows.Count);
            RenderRows(rows);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"密钥库状态读取失败: {ex.Message}");
        }
    }

    private void UpdateHeader(bool unlocked, int count)
    {
        if (unlocked)
        {
            // Phase 2 Healthy State is Quiet: unlocked healthy Vault uses neutral surface + Informational severity.
            VaultInfoBar.Severity = InfoBarSeverity.Informational;
            VaultInfoBar.Title = $"本地加密密钥库已就绪 · {count} 条托管凭证";
            VaultInfoBar.Message = "支持从 1Password 导入或通过一次性密码自动为新主机签发专属密钥";
            VaultStatusBanner.SetResourceReference(Border.BackgroundProperty, "ElevatedCardBgBrush");
            VaultStatusBanner.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            BtnToggleLock.Content = "手动锁定";
            BtnToggleLock.Appearance = ControlAppearance.Secondary;
            BtnToggleLock.Icon = new SymbolIcon(SymbolRegular.LockClosed20) { FontSize = 14 };

            BtnImportOnePassword.Visibility = Visibility.Visible;
            BtnAddSecret.Visibility = Visibility.Visible;
            BtnUnlockBanner.Visibility = Visibility.Collapsed;
            TxtSecretsSectionTitle.Text = $"已托管密钥 ({count})";
        }
        else
        {
            // Locked state raises explicit Warning InfoBar + amber caution banner surface.
            VaultInfoBar.Severity = InfoBarSeverity.Warning;
            VaultInfoBar.Title = "密钥库已锁定（内存密钥已清零）";
            VaultInfoBar.Message = "点击「一键解锁」通过 Windows DPAPI 自动恢复托管密钥与主机 SSH Agent 注入。";
            VaultStatusBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            VaultStatusBanner.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");

            BtnToggleLock.Content = "一键解锁";
            BtnToggleLock.Appearance = ControlAppearance.Primary;
            BtnToggleLock.Icon = new SymbolIcon(SymbolRegular.LockOpen20) { FontSize = 14 };

            BtnImportOnePassword.Visibility = Visibility.Collapsed;
            BtnAddSecret.Visibility = Visibility.Collapsed;
            BtnUnlockBanner.Visibility = Visibility.Visible;
            TxtSecretsSectionTitle.Text = "已托管密钥";
        }
    }

    private void RenderLockedPlaceholder()
    {
        SecretsPanel.Children.Clear();
        SecretsPanel.Children.Add(
            VaultRowBuilder.BuildEmptyCard("解锁密钥库后可查看已托管的一机一钥元数据、SHA256 指纹与一键部署状态。"));
    }

    private void RenderRows(IReadOnlyList<VaultSecretRow> rows)
    {
        SecretsPanel.Children.Clear();
        if (rows.Count == 0)
        {
            SecretsPanel.Children.Add(VaultRowBuilder.BuildEmptyCard(
                "当前暂无托管密钥。点击「新增凭据」、「从 1Password 导入」或主机详情中的「首次自动建钥」添加。"));
            return;
        }

        var callbacks = new VaultRowCallbacks(
            OnOpenDetail: item => _ = OpenKeyDetailAsync(item),
            OnCopyPublicKey: item =>
            {
                if (string.IsNullOrWhiteSpace(item.PublicKey)) return;
                Clipboard.SetText(item.PublicKey);
                ToastRequested?.Invoke($"已复制公钥 {item.Name}");
            },
            OnRevealAndCopy: item => _ = RevealAndCopyAsync(item.Id, item.Name),
            OnDelete: item => _ = DeleteSecretAsync(item.Id, item.Name));

        foreach (var row in rows)
            SecretsPanel.Children.Add(VaultRowBuilder.BuildSecretCard(row, callbacks));
    }

    private async Task OpenKeyDetailAsync(VaultSecretRow item)
    {
        if (_client is null)
        {
            ToastRequested?.Invoke("守护进程未连接");
            return;
        }

        string? resolvedPubKey = item.PublicKey;
        string? resolvedFingerprint = item.Fingerprint;

        // If list metadata omitted public_key, read ONLY public_key / fingerprint metadata (never pass private key).
        if (string.IsNullOrWhiteSpace(resolvedPubKey)
            && string.Equals(item.Kind, "ssh_private_key", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                JsonNode? res = await _client.CallRawAsync(
                    "vault.reveal_secret",
                    new Dictionary<string, object?> { ["query"] = item.Id });
                resolvedPubKey = res?["payload"]?["public_key"]?.GetValue<string>()
                                 ?? res?["public_key"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(resolvedFingerprint))
                    resolvedFingerprint = res?["fingerprint"]?.GetValue<string>();
            }
            catch { }
        }

        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        var result = await KeyDetailDialog.ShowAsync(
            dialogService,
            new SecurityPolicyService(_client),
            item.Id,
            item.Name,
            item.Kind,
            resolvedPubKey,
            resolvedFingerprint,
            _hosts);

        if (result.DeployedAndVerified)
        {
            HostsChanged?.Invoke();
            ToastRequested?.Invoke($"已完成密钥「{item.Name}」的主机部署并同步状态");
            await RefreshAsync();
        }
    }

    private async void OnImportOnePasswordClick(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            ToastRequested?.Invoke("守护进程未连接");
            return;
        }

        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        try
        {
            int importedCount = await OnePasswordImportDialog.ShowAsync(dialogService, _client);
            if (importedCount > 0)
            {
                ToastRequested?.Invoke($"已从 1Password 导入 {importedCount} 把 SSH 密钥");
                await RefreshAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RevealAndCopyAsync(string id, string name)
    {
        if (_client is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;
        if (!await ConfirmDialog.ShowConfirmAsync(dialogService, "安全查看凭据",
                $"确定解密「{name}」并将其复制到剪贴板？",
                confirmLabel: "解密并复制"))
            return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("vault.reveal_secret", new Dictionary<string, object?> { ["query"] = id });
            var payload = res?["payload"];
            string? kind = payload?["kind"]?.GetValue<string>();
            string val = kind == "password"
                ? payload?["password"]?.GetValue<string>() ?? ""
                : payload?["private_key_pem"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(val))
            {
                ToastRequested?.Invoke("凭据内容为空");
                return;
            }
            Clipboard.SetText(val);
            ToastRequested?.Invoke($"已解密并复制凭据「{name}」至剪贴板");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"查看凭据失败: {ex.Message}"); }
    }

    private async Task DeleteSecretAsync(string id, string name)
    {
        if (_client is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;
        if (!await ConfirmDialog.ShowConfirmAsync(dialogService, "删除托管凭据",
                $"确定从密钥库删除「{name}」？删除后无法恢复。",
                confirmLabel: "确认删除", isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("vault.delete_secret", new Dictionary<string, object?> { ["query"] = id });
            ToastRequested?.Invoke($"已删除凭据「{name}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除凭据失败: {ex.Message}"); }
    }

    private async void OnToggleLockClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _keyStore is null) return;
        try
        {
            if (_unlocked)
            {
                await _client.CallRawAsync("vault.lock");
                ToastRequested?.Invoke("密钥库已手动锁定");
            }
            else
            {
                var (key, _) = _keyStore.LoadOrCreateKey();
                await _client.CallRawAsync("vault.unlock", new Dictionary<string, object?> { ["passphrase"] = key });
                ToastRequested?.Invoke("Windows DPAPI 已自动解锁密钥库");
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"Vault 操作失败: {ex.Message}");
        }
    }

    private async void OnAddSecretClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _keyStore is null) { OpenVaultDialogRequested?.Invoke(); return; }
        var dialogService = ResolveDialogService();
        if (dialogService is null) { OpenVaultDialogRequested?.Invoke(); return; }
        try
        {
            await VaultDialog.ShowAsync(dialogService, _client, _keyStore, openAddForm: true);
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
    }

    private void OnExportBackupClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private void OnImportBackupClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private void OnOpenVaultDialogClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private static string? FormatShortDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return raw.Length <= 16 ? raw : raw[..10];
    }
}
