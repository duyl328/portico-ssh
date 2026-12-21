using System.Text.Json.Nodes;
using System.Windows;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class AuthAssistantDialog : Window
{
    private readonly DaemonClient _client;
    private readonly HostItem _host;

    public bool AuthChanged { get; private set; }

    public AuthAssistantDialog(DaemonClient client, HostItem host)
    {
        InitializeComponent();
        _client = client;
        _host = host;
        TxtHeading.Text = $"Auth Assistant · {host.Name}";
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private async void OnAutoAuthClick(object sender, RoutedEventArgs e)
    {
        BtnAutoAuth.IsEnabled = false;
        TxtResult.Text = "Running smart SSH authentication cascade…";
        try
        {
            JsonNode? res = await _client.CallRawAsync("host.auto_auth", new Dictionary<string, object?>
            {
                ["host"] = _host.Id
            }, TimeSpan.FromSeconds(30));
            bool ok = res?["authenticated"]?.GetValue<bool>() == true;
            string msg = res?["message"]?.GetValue<string>()
                         ?? res?["guidance"]?["summary"]?.GetValue<string>()
                         ?? (ok ? "Authenticated successfully." : "Authentication requires credentials.");
            TxtResult.Text = msg;
            if (ok) AuthChanged = true;
        }
        catch (Exception ex)
        {
            TxtResult.Text = $"Auto-auth failed: {ex.Message}";
        }
        finally
        {
            BtnAutoAuth.IsEnabled = true;
        }
    }

    private async void OnUpgradeKeyClick(object sender, RoutedEventArgs e)
    {
        BtnUpgradeKey.IsEnabled = false;
        TxtResult.Text = "Generating & verifying dedicated Ed25519 key…";
        try
        {
            await _client.CallRawAsync("host.upgrade_to_dedicated_key", new Dictionary<string, object?>
            {
                ["host"] = _host.Id
            }, TimeSpan.FromSeconds(35));
            TxtResult.Text = "Dedicated Ed25519 key deployed, verified, and bound to host.";
            AuthChanged = true;
        }
        catch (Exception ex)
        {
            TxtResult.Text = $"Key upgrade failed: {ex.Message}";
        }
        finally
        {
            BtnUpgradeKey.IsEnabled = true;
        }
    }

    private async void OnPasswordConnectClick(object sender, RoutedEventArgs e)
    {
        string pw = PasswordBox.Password;
        if (string.IsNullOrEmpty(pw))
        {
            TxtResult.Text = "Please enter the SSH password first.";
            return;
        }
        BtnPasswordConnect.IsEnabled = false;
        TxtResult.Text = "Authenticating with password…";
        try
        {
            await _client.CallRawAsync("host.connect_with_password", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["password"] = pw,
                ["save_password"] = true,
                ["upgrade_to_key"] = ChkAutoEnroll.IsChecked == true,
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(35));
            PasswordBox.Clear();
            TxtResult.Text = "Connected and credentials updated in encrypted Vault.";
            AuthChanged = true;
        }
        catch (Exception ex)
        {
            TxtResult.Text = $"Password connect failed: {ex.Message}";
        }
        finally
        {
            BtnPasswordConnect.IsEnabled = true;
        }
    }
}
