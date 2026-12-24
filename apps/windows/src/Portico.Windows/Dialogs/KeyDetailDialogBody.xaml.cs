using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Dialogs;

public partial class KeyDetailDialogBody : UserControl
{
    private readonly SecurityPolicyService _policyService;
    private readonly string _secretId;
    private readonly string _secretName;
    private readonly string? _publicKey;
    private readonly string? _fingerprint;
    private readonly IReadOnlyList<HostItem> _hosts;
    private readonly Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? _enrollOverride;
    private bool _deploying;

    public bool HasDeployableHost => _hosts.Count > 0;
    public bool IsDeploying => _deploying;
    public bool HasDeployedAndVerified { get; private set; }
    public EnrollKeyResultModel? LastEnrollResult { get; private set; }

    public bool ShowInlineHeader
    {
        get => TxtSecretName.Visibility == Visibility.Visible;
        set => TxtSecretName.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public event Action<bool, string>? PrimaryActionStateChanged;

    public KeyDetailDialogBody(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? enrollOverride = null)
    {
        InitializeComponent();
        _policyService = policyService;
        _secretId = secretId;
        _secretName = secretName;
        _publicKey = string.IsNullOrWhiteSpace(publicKey) ? null : publicKey.Trim();
        _fingerprint = ResolveFingerprint(fingerprint, _publicKey);
        _hosts = hosts ?? Array.Empty<HostItem>();
        _enrollOverride = enrollOverride;

        PopulateMetadata(secretKind);
        PopulateHosts();

        Unloaded += (_, _) => ClearSensitiveInputs();
    }

    public void ClearSensitiveInputs()
    {
        EnrollPasswordBox.Clear();
    }

    public async Task<bool> DeployAsync()
    {
        if (_deploying)
            return false;

        if ((HostSelectorCombo.SelectedItem as ComboBoxItem)?.Tag is not HostItem host)
        {
            ShowError("请先选择要部署的目标主机。");
            return false;
        }

        string password = EnrollPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            ShowError("请输入目标主机的 SSH 登录密码，以便完成首次密钥部署。");
            EnrollPasswordBox.Focus();
            return false;
        }

        string? keyName = string.IsNullOrWhiteSpace(CustomKeyNameBox.Text)
            ? _secretName
            : CustomKeyNameBox.Text.Trim();
        bool trustNewFp = ChkTrustFingerprint.IsChecked == true;

        _deploying = true;
        PrimaryActionStateChanged?.Invoke(false, "部署中…");
        EnrollResultBanner.Visibility = Visibility.Collapsed;
        TxtCopyNotice.Text = "";
        TxtCopyNotice.Visibility = Visibility.Collapsed;

        try
        {
            EnrollKeyResultModel result = _enrollOverride is not null
                ? await _enrollOverride(host.Id, password, keyName, trustNewFp)
                : await _policyService.EnrollKeyOnHostAsync(host.Id, password, keyName, trustNewFp);

            LastEnrollResult = result;
            HasDeployedAndVerified = result.Verified;
            ShowSuccess(result);
            return true;
        }
        catch (Exception ex)
        {
            ShowError($"密钥部署失败：{ex.Message}");
            return false;
        }
        finally
        {
            // Ephemeral burn-after-reading: always purge temporary password from memory immediately.
            EnrollPasswordBox.Clear();
            _deploying = false;
            PrimaryActionStateChanged?.Invoke(HasDeployableHost, "部署到主机");
        }
    }

    private void PopulateMetadata(string secretKind)
    {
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
            HostSelectorCombo.IsEnabled = true;
        }
        else
        {
            HostSelectorCombo.Items.Add(new ComboBoxItem { Content = "暂无可用主机", IsEnabled = false });
            HostSelectorCombo.SelectedIndex = 0;
            HostSelectorCombo.IsEnabled = false;
        }
    }

    private void OnCopyFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_fingerprint))
            return;
        Clipboard.SetText(_fingerprint);
        TxtCopyNotice.Text = "已复制密钥指纹到剪贴板";
        TxtCopyNotice.Visibility = Visibility.Visible;
    }

    private void OnCopyPublicKeyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_publicKey))
            return;
        Clipboard.SetText(_publicKey);
        TxtCopyNotice.Text = "已复制公钥到剪贴板";
        TxtCopyNotice.Visibility = Visibility.Visible;
    }

    private void ShowSuccess(EnrollKeyResultModel result)
    {
        if (result.Verified)
        {
            // Phase 2 quiet healthy state: soft system background + neutral pill with single 6px green dot.
            EnrollResultBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorSuccessBackgroundBrush");
            EnrollResultBanner.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            VerifiedBadge.Visibility = Visibility.Visible;
            VerifiedBadge.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
            VerifiedBadge.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
            VerifiedDot.Visibility = Visibility.Visible;
            VerifiedDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "StatusOnlineBrush");
            TxtVerifiedBadge.Text = "已验证连通";
            TxtVerifiedBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            TxtEnrollResultTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        }
        else
        {
            EnrollResultBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            EnrollResultBanner.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");

            VerifiedBadge.Visibility = Visibility.Visible;
            VerifiedBadge.SetResourceReference(Border.BackgroundProperty, "StatusWarnBgBrush");
            VerifiedBadge.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
            VerifiedDot.Visibility = Visibility.Collapsed;
            TxtVerifiedBadge.Text = "已写入待验证";
            TxtVerifiedBadge.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
            TxtEnrollResultTitle.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
        }

        TxtEnrollResultTitle.Text = $"已部署密钥「{result.SecretName}」至主机「{result.HostName}」";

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
            TxtEnrollResultDetail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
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
        EnrollResultBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCriticalBackgroundBrush");
        EnrollResultBanner.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
        VerifiedBadge.Visibility = Visibility.Collapsed;
        TxtEnrollResultTitle.Text = message;
        TxtEnrollResultTitle.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        TxtEnrollResultDetail.Visibility = Visibility.Collapsed;
        EnrollResultBanner.Visibility = Visibility.Visible;
    }

    internal static string? ResolveFingerprint(string? provided, string? publicKey)
    {
        if (!string.IsNullOrWhiteSpace(provided))
            return provided.Trim();
        return TryComputeSshFingerprint(publicKey);
    }

    internal static string? TryComputeSshFingerprint(string? publicKey)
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
