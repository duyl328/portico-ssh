using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class ChmodDialog : Wpf.Ui.Controls.FluentWindow
{
    private bool _syncing;

    public string ModeOctal { get; private set; } = "644";

    public ChmodDialog(string targetLabel, uint? currentMode = null, string? currentPermString = null)
    {
        InitializeComponent();
        TxtTarget.Text = targetLabel;
        uint initial = currentMode.HasValue ? (currentMode.Value & 0x1FF) : ParsePermissions(currentPermString);
        ApplyBits(initial);
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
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

    private void ApplyBits(uint bits)
    {
        _syncing = true;
        try
        {
            bits &= 0x1FF;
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
            OctalBox.Text = "0" + oct;
            TxtSymbolic.Text = FormatSymbolic(bits);
        }
        finally { _syncing = false; }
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

    private void OnMatrixChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        ApplyBits(ReadBitsFromMatrix());
    }

    private void OnOctalChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        string raw = OctalBox.Text.Trim();
        if (raw.Length is >= 3 and <= 4 && raw.All(c => c is >= '0' and <= '7'))
        {
            uint val = Convert.ToUInt32(raw, 8) & 0x1FF;
            ApplyBits(val);
        }
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string oct)
            ApplyBits(Convert.ToUInt32(oct, 8));
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
