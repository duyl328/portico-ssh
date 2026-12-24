using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class AuthAssistantDialogBody : UserControl
{
    private readonly DaemonClient _client;
    private readonly HostItem _host;
    private readonly bool _autoLoadVaultKeys;
    private bool _loadedKeys;

    public bool AuthChanged { get; private set; }

    public bool ShowInlineHeader
    {
        get => InlineTitleText.Visibility == Visibility.Visible;
        set => InlineTitleText.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public AuthAssistantDialogBody(DaemonClient client, HostItem host, bool autoLoadVaultKeys = true)
    {
        InitializeComponent();
        _client = client;
        _host = host;
        _autoLoadVaultKeys = autoLoadVaultKeys;
        InlineTitleText.Text = $"智能认证助手 · {host.Name}";

        Loaded += async (_, _) =>
        {
            if (_autoLoadVaultKeys && !_loadedKeys)
                await LoadExistingVaultKeysAsync();
        };
        Unloaded += (_, _) => ClearSensitiveInputs();
    }

    public void ClearSensitiveInputs()
    {
        PasswordBox.Clear();
        TxtWhitespaceWarn.Visibility = Visibility.Collapsed;
    }

    public void LoadQaVaultKeysFixture(IReadOnlyList<(string Id, string Label, string Kind)> keys)
    {
        _loadedKeys = true;
        ExistingVaultKeysCombo.Items.Clear();
        foreach (var (id, label, kind) in keys)
        {
            ExistingVaultKeysCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{label} ({kind})",
                Tag = id
            });
        }
        if (ExistingVaultKeysCombo.Items.Count > 0)
            ExistingVaultKeysCombo.SelectedIndex = 0;
    }

    private void OnPasswordInputChanged(object sender, RoutedEventArgs e)
    {
        string pw = PasswordBox.Password;
        bool hasEdgeSpace = pw.Length > 0 && (char.IsWhiteSpace(pw[0]) || char.IsWhiteSpace(pw[^1]));
        TxtWhitespaceWarn.Visibility = hasEdgeSpace ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task LoadExistingVaultKeysAsync()
    {
        _loadedKeys = true;
        try
        {
            var items = await _client.CallAsync<List<JsonObject>>("vault.list");
            ExistingVaultKeysCombo.Items.Clear();
            foreach (var it in items)
            {
                string id = it["id"]?.GetValue<string>() ?? "";
                string label = it["label"]?.GetValue<string>() ?? id;
                string kind = it["kind"]?.GetValue<string>() ?? "";
                ExistingVaultKeysCombo.Items.Add(new ComboBoxItem { Content = $"{label} ({kind})", Tag = id });
            }
            if (ExistingVaultKeysCombo.Items.Count > 0)
                ExistingVaultKeysCombo.SelectedIndex = 0;
        }
        catch { }
    }

    internal void SetStatus(string text, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        ResultInfoBar.Severity = severity;
        ResultInfoBar.Message = text;
        ResultInfoBar.IsOpen = !string.IsNullOrWhiteSpace(text);
    }

    private void SetButtonsEnabled(bool enabled)
    {
        BtnOnePasswordAuth.IsEnabled = enabled;
        BtnAutoAuth.IsEnabled = enabled;
        BtnUpgradeKey.IsEnabled = enabled;
        BtnPasswordConnect.IsEnabled = enabled;
        BtnBindVaultKey.IsEnabled = enabled;
        BtnBindLocalKeyFile.IsEnabled = enabled;
    }

    private async void OnBindVaultKeyClick(object sender, RoutedEventArgs e)
    {
        string? secretId = (ExistingVaultKeysCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(secretId))
        {
            SetStatus("请先在下拉列表中选择一把密钥库凭证。", InfoBarSeverity.Warning);
            return;
        }
        SetButtonsEnabled(false);
        try
        {
            await _client.CallRawAsync("host.update", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["auth"] = new Dictionary<string, object?> { ["type"] = "vault_secret", ["secret_id"] = secretId }
            });
            SetStatus("已绑定所选密钥库凭证，正在重新探测连接…", InfoBarSeverity.Success);
            AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"绑定密钥库凭证失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }

    private async void OnBindLocalKeyFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 SSH 本地私钥文件",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
        };
        if (dlg.ShowDialog() != true)
            return;
        SetButtonsEnabled(false);
        try
        {
            await _client.CallRawAsync("host.update", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["auth"] = new Dictionary<string, object?> { ["type"] = "external_key_file", ["path"] = dlg.FileName }
            });
            SetStatus($"已绑定本地私钥：{dlg.FileName}", InfoBarSeverity.Success);
            AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"绑定本地私钥失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }

    private async void OnOnePasswordAuthClick(object sender, RoutedEventArgs e)
    {
        SetButtonsEnabled(false);
        SetStatus("正在请求 1Password / Windows SSH Agent 授权（如弹出 Windows Hello / 1Password 确认请点击允许）…");
        try
        {
            JsonNode? res = await _client.CallRawAsync("host.auto_auth", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["allow_interactive_agent"] = true,
                ["enroll_dedicated_key"] = ChkAutoEnroll.IsChecked == true,
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(45));
            bool ok = res?["authenticated"]?.GetValue<bool>() == true;
            string msg = res?["guidance"]?["summary"]?.GetValue<string>()
                         ?? res?["error"]?.GetValue<string>()
                         ?? res?["message"]?.GetValue<string>()
                         ?? (ok ? "1Password / SSH Agent 认证成功。" : "未能通过 1Password / Agent 认证，请确认已在 1Password 设置中开启 SSH Agent。");
            SetStatus(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            if (ok) AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"1Password / Agent 授权失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }

    private async void OnAutoAuthClick(object sender, RoutedEventArgs e)
    {
        SetButtonsEnabled(false);
        SetStatus("正在执行静默 SSH 认证探测（Vault + 本机密钥 + Agent）…");
        try
        {
            JsonNode? res = await _client.CallRawAsync("host.auto_auth", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["allow_interactive_agent"] = false,
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(30));
            bool ok = res?["authenticated"]?.GetValue<bool>() == true;
            string msg = res?["guidance"]?["summary"]?.GetValue<string>()
                         ?? res?["error"]?.GetValue<string>()
                         ?? res?["message"]?.GetValue<string>()
                         ?? (ok ? "认证成功。" : "未找到可用免密凭据，请使用 1Password / Agent 授权或输入密码。");
            SetStatus(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            if (ok) AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"自动探测失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }

    private async void OnUpgradeKeyClick(object sender, RoutedEventArgs e)
    {
        SetButtonsEnabled(false);
        SetStatus("正在生成、部署并验证独立 Ed25519 密钥…");
        try
        {
            await _client.CallRawAsync("host.upgrade_to_dedicated_key", new Dictionary<string, object?>
            {
                ["host"] = _host.Id
            }, TimeSpan.FromSeconds(35));
            SetStatus("独立 Ed25519 密钥已部署、验证通过并绑定至该主机。", InfoBarSeverity.Success);
            AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"升级独立密钥失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }

    private async void OnPasswordConnectClick(object sender, RoutedEventArgs e)
    {
        string pw = PasswordBox.Password;
        if (string.IsNullOrEmpty(pw))
        {
            SetStatus("请先输入 SSH 登录密码。", InfoBarSeverity.Warning);
            return;
        }
        SetButtonsEnabled(false);
        SetStatus("正在使用密码认证…");
        try
        {
            await _client.CallRawAsync("host.connect_with_password", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["password"] = pw,
                ["save_mode"] = ChkAutoEnroll.IsChecked == true ? "enroll_key" : "save_password",
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(35));
            ClearSensitiveInputs();
            SetStatus(ChkAutoEnroll.IsChecked == true
                ? "连接成功，已自动签发独立 Ed25519 密钥并存入加密 Vault。"
                : "连接成功，密码已加密存入本地 Vault。", InfoBarSeverity.Success);
            AuthChanged = true;
        }
        catch (Exception ex) { SetStatus($"密码连接失败：{ex.Message}", InfoBarSeverity.Error); }
        finally { SetButtonsEnabled(true); }
    }
}
