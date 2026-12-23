using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Dialogs;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class VaultView : UserControl
{
    private DaemonClient? _client;
    private WindowsKeyStore? _keyStore;
    private bool _unlocked = true;

    public event Action<string>? ToastRequested;
    public event Action? OpenVaultDialogRequested;
    public event Action<bool>? VaultLockStateChanged;

    public VaultView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client, WindowsKeyStore keyStore)
    {
        _client = client;
        _keyStore = keyStore;
    }

    public void LoadQaFixture()
    {
        _unlocked = true;
        UpdateHeader(unlocked: true, count: 3);
        RenderRows([
            ("s1", "portico-5090-ed25519", "ssh_private_key", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI9fA4kLxQ2pR8vC7eT1nW portico-managed"),
            ("s2", "portico-win11-ed25519", "ssh_private_key", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIkP7mN2vQ8rS4tW1xY9zA portico-managed"),
            ("s3", "portico-gomami-ed25519", "ssh_private_key", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI2xR9vM4pL8nK1jH5gF3d portico-managed")
        ]);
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
            var rows = new List<(string Id, string Name, string Kind, string? PubKey)>();
            if (list is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    string id = item?["id"]?.GetValue<string>() ?? "";
                    string name = item?["name"]?.GetValue<string>() ?? "unnamed";
                    string kind = item?["kind"]?.GetValue<string>() ?? "ssh_private_key";
                    string? pub = item?["public_key"]?.GetValue<string>();
                    rows.Add((id, name, kind, pub));
                }
            }
            RenderRows(rows);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"密钥库状态读取失败: {ex.Message}");
        }
    }

    private void UpdateHeader(bool unlocked, int count)
    {
        IconVaultState.Symbol = unlocked ? SymbolRegular.LockOpen20 : SymbolRegular.LockClosed20;
        IconVaultState.SetResourceReference(Control.ForegroundProperty, unlocked ? "StatusOnlineBrush" : "BadgeWarnFgBrush");
        VaultStateBadge.SetResourceReference(Border.BackgroundProperty, unlocked ? "LatencyPillBgBrush" : "BadgeWarnBgBrush");
        TxtVaultTitle.Text = unlocked
            ? $"本地加密密钥库已就绪 · {count} 条托管凭证"
            : "密钥库已锁定（内存密钥已清零）";
        BtnToggleLock.Content = unlocked ? "手动锁定" : "一键解锁";
    }

    private void RenderLockedPlaceholder()
    {
        SecretsPanel.Children.Clear();
        var tb = new System.Windows.Controls.TextBlock
        {
            Text = "解锁密钥库后可查看已托管的一机一钥元数据。",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(20, 34, 20, 34)
        };
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        SecretsPanel.Children.Add(tb);
    }

    private void RenderRows(List<(string Id, string Name, string Kind, string? PubKey)> rows)
    {
        SecretsPanel.Children.Clear();
        if (rows.Count == 0)
        {
            var empty = new System.Windows.Controls.TextBlock
            {
                Text = "当前暂无托管密钥。点击「新增凭据」或主机详情中的「首次自动建钥」添加。",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(20, 34, 20, 34)
            };
            empty.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            SecretsPanel.Children.Add(empty);
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            var (id, name, kind, pubKey) = rows[i];
            if (i > 0)
            {
                var sep = new Border { Height = 1 };
                sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                SecretsPanel.Children.Add(sep);
            }

            var row = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(20, 13, 20, 13)
            };
            row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

            var dp = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            if (!string.IsNullOrWhiteSpace(pubKey))
            {
                var copyBtn = new Wpf.Ui.Controls.Button
                {
                    Content = "复制公钥",
                    Appearance = ControlAppearance.Secondary,
                    Icon = new SymbolIcon(SymbolRegular.Copy16) { FontSize = 13 },
                    Padding = new Thickness(9, 4, 9, 4),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                copyBtn.Click += (_, _) =>
                {
                    Clipboard.SetText(pubKey);
                    ToastRequested?.Invoke($"已复制公钥 {name}");
                };
                actions.Children.Add(copyBtn);
            }

            var revealBtn = new Wpf.Ui.Controls.Button
            {
                Content = "安全查看",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            revealBtn.Click += async (_, _) => await RevealAndCopyAsync(id, name);
            actions.Children.Add(revealBtn);

            var delBtn = new Wpf.Ui.Controls.Button
            {
                Content = "删除",
                Appearance = ControlAppearance.Danger,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            delBtn.Click += async (_, _) => await DeleteSecretAsync(id, name);
            actions.Children.Add(delBtn);

            DockPanel.SetDock(actions, Dock.Right);
            dp.Children.Add(actions);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var nameBlock = new System.Windows.Controls.TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            topLine.Children.Add(nameBlock);

            var kindPill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            kindPill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
            var kindText = new System.Windows.Controls.TextBlock
            {
                Text = kind == "ssh_private_key" ? "SSH 密钥" : "登录密码",
                FontSize = 10.5,
                FontWeight = FontWeights.Medium
            };
            kindText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "LatencyPillFgBrush");
            kindPill.Child = kindText;
            topLine.Children.Add(kindPill);

            left.Children.Add(topLine);

            bool hasPubKey = !string.IsNullOrWhiteSpace(pubKey);
            var subBlock = new System.Windows.Controls.TextBlock
            {
                Text = hasPubKey ? pubKey : "已加密存储于本地 Vault（点击右侧「安全查看」解密）",
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 14, 0),
                ToolTip = hasPubKey ? pubKey : null
            };
            if (hasPubKey)
            {
                subBlock.FontFamily = (FontFamily)FindResource("MonoFont");
                subBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            }
            else
            {
                subBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            }
            left.Children.Add(subBlock);

            dp.Children.Add(left);
            row.Child = dp;
            SecretsPanel.Children.Add(row);
        }
    }

    private async Task RevealAndCopyAsync(string id, string name)
    {
        if (_client is null) return;
        var owner = Window.GetWindow(this);
        if (!ConfirmDialog.ShowConfirm(owner, "安全查看凭据",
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
        if (!ConfirmDialog.ShowConfirm(Window.GetWindow(this), "删除托管凭据",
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

    private void OnAddSecretClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _keyStore is null) { OpenVaultDialogRequested?.Invoke(); return; }
        var dlg = new VaultDialog(_client, _keyStore, openAddForm: true) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
        _ = RefreshAsync();
    }

    private void OnExportBackupClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private void OnImportBackupClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private void OnOpenVaultDialogClick(object sender, RoutedEventArgs e) => OpenVaultDialogRequested?.Invoke();
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
