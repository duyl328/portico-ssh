using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Portico.Windows.Services;

public sealed record KeyStorageStatus(string Backend, string Label, bool HasKey);

/// <summary>
/// Manages a 256-bit machine- and user-bound vault unlock key on Windows via native Win32 DPAPI
/// (<c>CryptProtectData</c> / <c>CryptUnprotectData</c> with <c>CurrentUser</c> scope), requiring zero NuGet packages.
/// </summary>
public sealed class WindowsKeyStore
{
    private const string DpapiFileName = ".device_key.dpapi";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("io.portico.Portico.VaultKey.v1");

    public string DataDir { get; }
    public string KeyFilePath { get; }

    public WindowsKeyStore(string dataDir)
    {
        DataDir = dataDir;
        KeyFilePath = Path.Combine(dataDir, DpapiFileName);
    }

    public KeyStorageStatus GetStatus()
    {
        if (LoadKey() is not null)
        {
            return new KeyStorageStatus(
                "windows_dpapi",
                "Windows DPAPI (CurrentUser Encrypted)",
                true);
        }
        return new KeyStorageStatus(
            "custom_or_none",
            "Passphrase prompt / uninitialized",
            false);
    }

    public string? LoadKey()
    {
        if (!File.Exists(KeyFilePath))
            return null;
        try
        {
            byte[] cipher = File.ReadAllBytes(KeyFilePath);
            if (cipher.Length == 0)
                return null;
            byte[] plain = UnprotectCurrentUser(cipher, Entropy);
            string key = Encoding.UTF8.GetString(plain).Trim();
            Array.Clear(plain);
            return string.IsNullOrEmpty(key) ? null : key;
        }
        catch
        {
            return null;
        }
    }

    public (string Key, string Backend) LoadOrCreateKey()
    {
        var existing = LoadKey();
        if (existing is not null)
            return (existing, "windows_dpapi");

        byte[] raw = RandomNumberGenerator.GetBytes(32);
        string key = Convert.ToBase64String(raw);
        Array.Clear(raw);

        SaveKey(key);
        return (key, "windows_dpapi");
    }

    public void SaveKey(string key)
    {
        Directory.CreateDirectory(DataDir);
        byte[] plain = Encoding.UTF8.GetBytes(key);
        try
        {
            byte[] cipher = ProtectCurrentUser(plain, Entropy);
            string tmp = KeyFilePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, KeyFilePath, overwrite: true);
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    public static byte[] ProtectCurrentUser(byte[] plainBytes, byte[]? optionalEntropy = null)
    {
        var inputBlob = new DataBlob();
        var entropyBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob = AllocBlob(plainBytes);
            if (optionalEntropy is not null && optionalEntropy.Length > 0)
                entropyBlob = AllocBlob(optionalEntropy);

            bool ok = CryptProtectData(
                ref inputBlob,
                "Portico Vault Device Key",
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                0,
                ref outputBlob);
            if (!ok)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
                LocalFree(outputBlob.pbData);
        }
    }

    public static byte[] UnprotectCurrentUser(byte[] cipherBytes, byte[]? optionalEntropy = null)
    {
        var inputBlob = new DataBlob();
        var entropyBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob = AllocBlob(cipherBytes);
            if (optionalEntropy is not null && optionalEntropy.Length > 0)
                entropyBlob = AllocBlob(optionalEntropy);

            bool ok = CryptUnprotectData(
                ref inputBlob,
                IntPtr.Zero,
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                0,
                ref outputBlob);
            if (!ok)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
                LocalFree(outputBlob.pbData);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeInputBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
