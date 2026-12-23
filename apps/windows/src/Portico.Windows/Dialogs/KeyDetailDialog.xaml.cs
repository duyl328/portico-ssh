using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class KeyDetailDialog : WpfUi.FluentWindow
{
    private readonly SecurityPolicyService _policyService;
    private readonly string _secretId;
    private readonly string _secretName;
    private readonly string? _publicKey;
    private readonly string? _fingerprint;
    private readonly IReadOnlyList<HostItem> _hosts;

    public KeyDetailDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts)
    {
        InitializeComponent();
        _policyService = policyService;
        _secretId = secretId;
        _secretName = secretName;
        _publicKey = string.IsNullOrWhiteSpace(publicKey) ? null : publicKey.Trim();
        _fingerprint = ResolveFingerprint(fingerprint, _publicKey);
        _hosts = hosts ?? Array.Empty<HostItem>();

        PopulateMetadata(secretKind);
        PopulateHosts();

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void PopulateMetadata(string secretKind)
    {
        DlgTitleBar.Title = $"密钥详情 · {_secretName}";
        TxtSecretName.Text = _secretName;
        TxtSecretKind.Text = secretKind switch
        {
            "ssh_private_key" => "SSH 密钥",
            "password" => "登录密码",
            _ => string.IsNullOrWhiteSpace(secretKind) ? "凭据" : secretKind
        };
        TxtSecretId.Text = $"凭据 ID：{_secretId}";

        if (!string.IsNullOrWhiteSpace(_fingerprint))
        {
            TxtFingerprint.Text = _fingerprint;
            BtnCopyFingerprint.IsEnabled = true;
        }
        else
        {
            TxtFingerprint.Text = "暂无指纹信息";
            BtnCopyFingerprint.IsEnabled = false;
        }

        if (!string.IsNullOrWhiteSpace(_publicKey))
        {
            PublicKeyBox.Text = _publicKey;
            BtnCopyPublicKey.IsEnabled = true;
        }
        else
        {
            PublicKeyBox.Text = "此凭据未附带独立公钥文本";
            BtnCopyPublicKey.IsEnabled = false;
        }

        CustomKeyNameBox.Text = _secretName;
    }

    private void PopulateHosts()
    {
        HostSelectorCombo.Items.Clear();
        foreach (var host in _hosts)
        {
            string addr = DisplayFormatters.PrimaryEndpointLabel(host);
            string userPrefix = string.IsNullOrWhiteSpace(host.Username) ? addr : $"{host.Username}@{addr}";
            HostSelectorCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{host.Name}  ({userPrefix})",
                Tag = host
            });
        }

        if (HostSelectorCombo.Items.Count > 0)
        {
            HostSelectorCombo.SelectedIndex = 0;
        }
        else
        {
            HostSelectorCombo.Items.Add(new ComboBoxItem { Content = "暂无可用主机", IsEnabled = false });
            HostSelectorCombo.SelectedIndex = 0;
            HostSelectorCombo.IsEnabled = false;
            BtnDeploy.IsEnabled = false;
        }
    }

    private void OnCopyFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_fingerprint)) return;
        Clipboard.SetText(_fingerprint);
        TxtCopyNotice.Text = "已复制密钥指纹到剪贴板";
    }

    private void OnCopyPublicKeyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_publicKey)) return;
        Clipboard.SetText(_publicKey);
        TxtCopyNotice.Text = "已复制公钥到剪贴板";
    }

    private async void OnDeployClick(object sender, RoutedEventArgs e)
    {
        if ((HostSelectorCombo.SelectedItem as ComboBoxItem)?.Tag is not HostItem host)
        {
            ShowError("请先选择要部署的目标主机。");
            return;
        }

        string password = EnrollPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            ShowError("请输入目标主机的 SSH 登录密码，以便完成首次密钥部署。");
            return;
        }

        string? keyName = string.IsNullOrWhiteSpace(CustomKeyNameBox.Text)
            ? _secretName
            : CustomKeyNameBox.Text.Trim();
        bool trustNewFp = ChkTrustFingerprint.IsChecked == true;

        BtnDeploy.IsEnabled = false;
        BtnDeploy.Content = "部署中…";
        EnrollResultBanner.Visibility = Visibility.Collapsed;
        TxtCopyNotice.Text = "";

        try
        {
            var result = await _policyService.EnrollKeyOnHostAsync(
                host.Id,
                password,
                keyName,
                trustNewFp);

            ShowSuccess(result);
        }
        catch (Exception ex)
        {
            ShowError($"密钥部署失败：{ex.Message}");
        }
        finally
        {
            EnrollPasswordBox.Clear();
            BtnDeploy.IsEnabled = _hosts.Count > 0;
            BtnDeploy.Content = "部署到主机";
        }
    }

    private void ShowSuccess(EnrollKeyResultModel result)
    {
        EnrollResultBanner.SetResourceReference(Border.BackgroundProperty, result.Verified ? "BadgeSuccessBgBrush" : "BadgeWarnBgBrush");
        EnrollResultBanner.SetResourceReference(Border.BorderBrushProperty, result.Verified ? "BadgeSuccessFgBrush" : "ActionAmberBrush");

        VerifiedBadge.Visibility = Visibility.Visible;
        VerifiedBadge.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBgBrush");
        TxtVerifiedBadge.Text = result.Verified ? "已验证连通" : "已写入待验证";
        TxtVerifiedBadge.SetResourceReference(TextBlock.ForegroundProperty, result.Verified ? "BadgeSuccessFgBrush" : "BadgeWarnFgBrush");

        TxtEnrollResultTitle.Text = $"已部署密钥「{result.SecretName}」至主机「{result.HostName}」";
        TxtEnrollResultTitle.SetResourceReference(TextBlock.ForegroundProperty, result.Verified ? "BadgeSuccessFgBrush" : "BadgeWarnFgBrush");

        var detailLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.HostFingerprint))
            detailLines.Add($"主机指纹：{result.HostFingerprint}");
        if (!string.IsNullOrWhiteSpace(result.PublicKey))
        {
            string? keyFp = TryComputeSshFingerprint(result.PublicKey);
            if (!string.IsNullOrWhiteSpace(keyFp))
                detailLines.Add($"密钥指纹：{keyFp}");
        }

        if (detailLines.Count > 0)
        {
            TxtEnrollResultDetail.Text = string.Join(Environment.NewLine, detailLines);
            TxtEnrollResultDetail.SetResourceReference(TextBlock.ForegroundProperty, "TextBodyBrush");
            TxtEnrollResultDetail.Visibility = Visibility.Visible;
        }
        else
        {
            TxtEnrollResultDetail.Visibility = Visibility.Collapsed;
        }

        EnrollResultBanner.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        EnrollResultBanner.SetResourceReference(Border.BackgroundProperty, "BadgeDangerBgBrush");
        EnrollResultBanner.SetResourceReference(Border.BorderBrushProperty, "BadgeDangerFgBrush");
        VerifiedBadge.Visibility = Visibility.Collapsed;
        TxtEnrollResultTitle.Text = message;
        TxtEnrollResultTitle.SetResourceReference(TextBlock.ForegroundProperty, "BadgeDangerFgBrush");
        TxtEnrollResultDetail.Visibility = Visibility.Collapsed;
        EnrollResultBanner.Visibility = Visibility.Visible;
    }

    private static string? ResolveFingerprint(string? provided, string? publicKey)
    {
        if (!string.IsNullOrWhiteSpace(provided))
            return provided.Trim();
        return TryComputeSshFingerprint(publicKey);
    }

    private static string? TryComputeSshFingerprint(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey))
            return null;
        var parts = publicKey.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;
        try
        {
            byte[] keyBytes = Convert.FromBase64String(parts[1]);
            byte[] hash = SHA256.HashData(keyBytes);
            string b64 = Convert.ToBase64String(hash).TrimEnd('=');
            return $"SHA256:{b64}";
        }
        catch
        {
            return null;
        }
    }
}
