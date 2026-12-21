using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class AuthAssistantDialog : Wpf.Ui.Controls.FluentWindow
{
    private readonly DaemonClient _client;
    private readonly HostItem _host;

    public bool AuthChanged { get; private set; }

    public AuthAssistantDialog(DaemonClient client, HostItem host)
    {
        InitializeComponent();
        _client = client;
        _host = host;
        TxtHeading.Text = $"智能认证助手 · {host.Name}";
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void SetStatus(string text)
    {
        TxtResult.Text = text;
        ResultBanner.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetButtonsEnabled(bool enabled)
    {
        BtnOnePasswordAuth.IsEnabled = enabled;
        BtnAutoAuth.IsEnabled = enabled;
        BtnUpgradeKey.IsEnabled = enabled;
        BtnPasswordConnect.IsEnabled = enabled;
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
            string msg = res?["message"]?.GetValue<string>()
                         ?? res?["guidance"]?["summary"]?.GetValue<string>()
                         ?? (ok ? "1Password / SSH Agent 认证成功。" : "未能通过 1Password / Agent 认证，请确认已在 1Password 设置中开启 SSH Agent。");
            SetStatus(msg);
            if (ok) AuthChanged = true;
        }
        catch (Exception ex)
        {
            SetStatus($"1Password / Agent 授权失败：{ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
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
            string msg = res?["message"]?.GetValue<string>()
                         ?? res?["guidance"]?["summary"]?.GetValue<string>()
                         ?? (ok ? "认证成功。" : "未找到可用免密凭据，请使用 1Password / Agent 授权或输入密码。");
            SetStatus(msg);
            if (ok) AuthChanged = true;
        }
        catch (Exception ex)
        {
            SetStatus($"自动探测失败：{ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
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
            SetStatus("独立 Ed25519 密钥已部署、验证通过并绑定至该主机。");
            AuthChanged = true;
        }
        catch (Exception ex)
        {
            SetStatus($"升级独立密钥失败：{ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private async void OnPasswordConnectClick(object sender, RoutedEventArgs e)
    {
        string pw = PasswordBox.Password;
        if (string.IsNullOrEmpty(pw))
        {
            SetStatus("请先输入 SSH 登录密码。");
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
            PasswordBox.Clear();
            SetStatus(ChkAutoEnroll.IsChecked == true
                ? "连接成功，已自动签发独立 Ed25519 密钥并存入加密 Vault。"
                : "连接成功，密码已加密存入本地 Vault。");
            AuthChanged = true;
        }
        catch (Exception ex)
        {
            SetStatus($"密码连接失败：{ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }
}
