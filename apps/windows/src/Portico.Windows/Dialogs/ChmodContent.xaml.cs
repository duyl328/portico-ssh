using System.Windows;
using System.Windows.Controls;

namespace Portico.Windows.Dialogs;

public sealed record ChmodResult(string ModeOctal, uint ModeBits, string SymbolicPermissions);

/// <summary>
/// Reusable Fluent 2 POSIX octal & rwx bitmask editor shared between native
/// <see cref="Wpf.Ui.Controls.ContentDialog"/> and <see cref="ChmodDialog"/>.
/// </summary>
public partial class ChmodContent : UserControl
{
    private bool _syncing;

    public string ModeOctal { get; private set; } = "644";
    public uint ModeBits { get; private set; } = 0b110_100_100;
    public string SymbolicPermissions => TxtSymbolic.Text;

    public ChmodContent(string targetLabel, uint? currentMode = null, string? currentPermString = null)
    {
        InitializeComponent();
        TxtTarget.Text = targetLabel;
        TxtTarget.ToolTip = targetLabel;
        uint initial = currentMode.HasValue ? (currentMode.Value & 0x1FF) : ParsePermissions(currentPermString);
        ApplyBits(initial);
    }

    public static uint ParsePermissions(string? perm)
    {
        if (string.IsNullOrWhiteSpace(perm) || perm.Length < 10) return 0b110_100_100; // 0644
        string s = perm[^9..];
        uint bits = 0;
        if (s[0] == 'r') bits |= 0b100_000_000;
        if (s[1] == 'w') bits |= 0b010_000_000;
        if (s[2] is 'x' or 's') bits |= 0b001_000_000;
        if (s[3] == 'r') bits |= 0b000_100_000;
        if (s[4] == 'w') bits |= 0b000_010_000;
        if (s[5] is 'x' or 's') bits |= 0b000_001_000;
        if (s[6] == 'r') bits |= 0b000_000_100;
        if (s[7] == 'w') bits |= 0b000_000_010;
        if (s[8] is 'x' or 't') bits |= 0b000_000_001;
        return bits;
    }

    public static string FormatSymbolic(uint bits)
    {
        char[] c =
        [
            (bits & 0x100) != 0 ? 'r' : '-', (bits & 0x080) != 0 ? 'w' : '-', (bits & 0x040) != 0 ? 'x' : '-',
            (bits & 0x020) != 0 ? 'r' : '-', (bits & 0x010) != 0 ? 'w' : '-', (bits & 0x008) != 0 ? 'x' : '-',
            (bits & 0x004) != 0 ? 'r' : '-', (bits & 0x002) != 0 ? 'w' : '-', (bits & 0x001) != 0 ? 'x' : '-'
        ];
        return new string(c);
    }

    public static bool TryParseOctal(string? raw, out uint bits)
    {
        bits = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim();
        if (trimmed.Length is < 3 or > 4 || !trimmed.All(c => c is >= '0' and <= '7'))
            return false;
        bits = Convert.ToUInt32(trimmed, 8) & 0x1FF;
        return true;
    }

    public void FocusPrimaryInput()
    {
        OctalBox.Focus();
        OctalBox.SelectAll();
    }

    public bool TryValidate(out string? errorMessage)
    {
        if (!TryParseOctal(OctalBox.Text, out uint parsed))
        {
            errorMessage = "请输入 3 至 4 位有效八进制权限码（每位 0-7，例如 0644 或 0755）。";
            ShowValidation(errorMessage);
            OctalBox.Focus();
            return false;
        }

        ApplyBits(parsed);
        errorMessage = null;
        ShowValidation(null);
        return true;
    }

    public ChmodResult ToResult() => new(ModeOctal, ModeBits, SymbolicPermissions);

    public void ApplyBits(uint bits, bool updateOctalText = true)
    {
        _syncing = true;
        try
        {
            bits &= 0x1FF;
            ModeBits = bits;
            ChkUR.IsChecked = (bits & 0x100) != 0;
            ChkUW.IsChecked = (bits & 0x080) != 0;
            ChkUX.IsChecked = (bits & 0x040) != 0;
            ChkGR.IsChecked = (bits & 0x020) != 0;
            ChkGW.IsChecked = (bits & 0x010) != 0;
            ChkGX.IsChecked = (bits & 0x008) != 0;
            ChkOR.IsChecked = (bits & 0x004) != 0;
            ChkOW.IsChecked = (bits & 0x002) != 0;
            ChkOX.IsChecked = (bits & 0x001) != 0;
            string oct = Convert.ToString(bits, 8).PadLeft(3, '0');
            ModeOctal = oct;
            if (updateOctalText)
                OctalBox.Text = "0" + oct;
            TxtSymbolic.Text = FormatSymbolic(bits);
            ShowValidation(null);
        }
        finally
        {
            _syncing = false;
        }
    }

    private uint ReadBitsFromMatrix()
    {
        uint b = 0;
        if (ChkUR.IsChecked == true) b |= 0x100;
        if (ChkUW.IsChecked == true) b |= 0x080;
        if (ChkUX.IsChecked == true) b |= 0x040;
        if (ChkGR.IsChecked == true) b |= 0x020;
        if (ChkGW.IsChecked == true) b |= 0x010;
        if (ChkGX.IsChecked == true) b |= 0x008;
        if (ChkOR.IsChecked == true) b |= 0x004;
        if (ChkOW.IsChecked == true) b |= 0x002;
        if (ChkOX.IsChecked == true) b |= 0x001;
        return b;
    }

    private void ShowValidation(string? message)
    {
        bool open = !string.IsNullOrWhiteSpace(message);
        ValidationInfoBar.Message = message ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMatrixChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        ApplyBits(ReadBitsFromMatrix());
    }

    private void OnOctalChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || !IsInitialized || TxtSymbolic is null || ValidationInfoBar is null) return;
        if (TryParseOctal(OctalBox.Text, out uint val))
        {
            // Never overwrite OctalBox.Text while user is typing (preserves 4-digit entry like "0755" and backspace).
            ApplyBits(val, updateOctalText: false);
        }
        else if (ValidationInfoBar.IsOpen)
        {
            ShowValidation(null);
        }
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string oct && TryParseOctal(oct, out uint val))
            ApplyBits(val);
    }
}
