using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Dialogs;
using Portico.Windows.Services;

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
        IconVaultState.Kind = unlocked ? "LockOpen" : "Lock";
        IconVaultState.Foreground = (Brush)FindResource(unlocked ? "SuccessBrush" : "WarningBrush");
        TxtVaultTitle.Text = unlocked
            ? $"本地加密密钥库已就绪 · {count} 条托管凭证"
            : "密钥库已锁定（内存密钥已清零）";
        BtnToggleLock.Content = unlocked ? "手动锁定" : "一键解锁";
    }

    private void RenderLockedPlaceholder()
    {
        SecretsPanel.Children.Clear();
        SecretsPanel.Children.Add(new TextBlock
        {
            Text = "解锁密钥库后可查看已托管的一机一钥元数据。",
            FontSize = 12.5,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(20, 34, 20, 34)
        });
    }

    private void RenderRows(List<(string Id, string Name, string Kind, string? PubKey)> rows)
    {
        SecretsPanel.Children.Clear();
        if (rows.Count == 0)
        {
            SecretsPanel.Children.Add(new TextBlock
            {
                Text = "当前暂无托管密钥。点击「+ 新增凭据」或主机详情中的「首次自动建钥」添加。",
                FontSize = 12.5,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(20, 34, 20, 34)
            });
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            var (id, name, kind, pubKey) = rows[i];
            if (i > 0)
                SecretsPanel.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush") });

            var dp = new DockPanel { Margin = new Thickness(20, 13, 20, 13) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            if (!string.IsNullOrWhiteSpace(pubKey))
            {
                var copyBtn = new Button
                {
                    Content = "复制公钥",
                    Style = (Style)FindResource("SecondaryButton"),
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

            var revealBtn = new Button
            {
                Content = "安全查看",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            revealBtn.Click += async (_, _) => await RevealAndCopyAsync(id, name);
            actions.Children.Add(revealBtn);

            var delBtn = new Button
            {
                Content = "删除",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            delBtn.Click += async (_, _) => await DeleteSecretAsync(id, name);
            actions.Children.Add(delBtn);

            DockPanel.SetDock(actions, Dock.Right);
            dp.Children.Add(actions);

            var left = new StackPanel();
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            topLine.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            topLine.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1.5, 7, 1.5),
                Margin = new Thickness(8, 0, 0, 0),
                Background = (Brush)FindResource("SurfaceAltBgBrush"),
                Child = new TextBlock
                {
                    Text = kind == "ssh_private_key" ? "SSH 密钥" : "登录密码",
                    FontSize = 10.5,
                    Foreground = (Brush)FindResource("TextSecondaryBrush")
                }
            });
            left.Children.Add(topLine);
            left.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(pubKey) ? "已加密存储于本地 Vault（点击右侧「安全查看」解密）" : pubKey,
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 12, 0)
            });

            dp.Children.Add(left);
            SecretsPanel.Children.Add(dp);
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
