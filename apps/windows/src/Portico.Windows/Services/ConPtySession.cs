using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

/// <summary>
/// Native Windows ConPTY (<c>CreatePseudoConsole</c>) session hosting real OpenSSH <c>ssh.exe</c>
/// with zero-disk <c>SSH_AUTH_SOCK</c> (Named Pipe agent) and <c>SSH_ASKPASS</c> injection.
/// </summary>
public sealed class ConPtySession : IDisposable
{
    private const uint ExtendedStartupinfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int ProcThreadAttributePseudoConsole = 0x00020016;

    private IntPtr _hpc = IntPtr.Zero;
    private SafeFileHandle? _inWrite;
    private SafeFileHandle? _outRead;
    private IntPtr _processHandle = IntPtr.Zero;
    private IntPtr _threadHandle = IntPtr.Zero;
    private CancellationTokenSource? _readCts;
    private readonly ClientLogger? _logger;
    private bool _writeErrorLogged;
    private bool _disposed;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string HostId { get; }
    public string HostName { get; }
    public string Subtitle { get; }
    public bool IsRunning { get; private set; }

    public event Action<string>? OutputReceived;
    public event Action<byte[]>? RawOutputReceived;
    public event Action<int>? Exited;

    public ConPtySession(string hostId, string hostName, string subtitle, ClientLogger? logger = null)
    {
        HostId = hostId;
        HostName = hostName;
        Subtitle = subtitle;
        _logger = logger;
    }

    public static bool IsConPtyAvailable()
    {
        try
        {
            IntPtr mod = GetModuleHandle("kernel32.dll");
            return mod != IntPtr.Zero && GetProcAddress(mod, "CreatePseudoConsole") != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    public void StartSsh(ConnectPlan plan, string porticoBin, string dataDir, string pipeEndpoint, short cols = 120, short rows = 34)
    {
        var args = new List<string> { "ssh.exe" };
        args.AddRange(plan.SshArgs);
        string cmdLine = string.Join(" ", args.Select(QuoteWinArg));

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            if (de.Key is string k && de.Value is string v)
                env[k] = v;
        }
        env["TERM"] = "xterm-256color";
        if (!string.IsNullOrWhiteSpace(plan.AgentSocket))
            env["SSH_AUTH_SOCK"] = plan.AgentSocket;
        if (!string.IsNullOrWhiteSpace(plan.AskpassToken))
        {
            env["PORTICO_ASKPASS_TOKEN"] = plan.AskpassToken;
            env["PORTICO_DATA_DIR"] = dataDir;
            env["PORTICO_SOCKET"] = pipeEndpoint;
            env["SSH_ASKPASS"] = porticoBin;
            env["SSH_ASKPASS_REQUIRE"] = "force";
            env["DISPLAY"] = "portico:0";
        }

        _logger?.Info("terminal", "conpty.spawn",
            $"session={SessionId} endpoint={plan.Endpoint.Label} cols={cols} rows={rows} agent={!string.IsNullOrWhiteSpace(plan.AgentSocket)} askpass={!string.IsNullOrWhiteSpace(plan.AskpassToken)}",
            host: HostName);
        try
        {
            StartProcessInConPty(cmdLine, env, cols, rows);
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "conpty.spawn_failed", ex, host: HostName, context: $"session={SessionId} cols={cols} rows={rows}");
            throw;
        }
    }

    private void StartProcessInConPty(string commandLine, Dictionary<string, string> environment, short cols, short rows)
    {
        if (!CreatePipe(out SafeFileHandle inRead, out _inWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdin) failed");
        if (!CreatePipe(out _outRead, out SafeFileHandle outWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdout) failed");

        int hr = CreatePseudoConsole(new Coord(cols, rows), inRead, outWrite, 0, out _hpc);
        inRead.Dispose();
        outWrite.Dispose();
        if (hr != 0)
            throw new Win32Exception(hr, "CreatePseudoConsole failed");

        IntPtr attrList = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;
        try
        {
            IntPtr lpSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
            attrList = Marshal.AllocHGlobal(lpSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed");

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)ProcThreadAttributePseudoConsole,
                    _hpc,
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed");
            }

            var si = new StartupInfoEx();
            si.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
            si.lpAttributeList = attrList;

            envBlock = BuildUnicodeEnvBlock(environment);
            bool ok = CreateProcessW(
                null,
                new StringBuilder(commandLine),
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                ExtendedStartupinfoPresent | CreateUnicodeEnvironment,
                envBlock,
                null,
                ref si,
                out ProcessInformation pi);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for: {commandLine}");

            _processHandle = pi.hProcess;
            _threadHandle = pi.hThread;
            IsRunning = true;

            _readCts = new CancellationTokenSource();
            StartReadLoop(_readCts.Token);
        }
        finally
        {
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
        }
    }

    private void StartReadLoop(CancellationToken ct)
    {
        Task.Run(async () =>
        {
            try
            {
                using var fs = new FileStream(_outRead!, FileAccess.Read, 4096, isAsync: false);
                byte[] buf = new byte[4096];
                Decoder utf8Decoder = Encoding.UTF8.GetDecoder();
                char[] charBuf = new char[4096];
                while (!ct.IsCancellationRequested)
                {
                    int n = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                    if (n <= 0) break;
                    if (RawOutputReceived is not null)
                    {
                        byte[] copy = new byte[n];
                        Buffer.BlockCopy(buf, 0, copy, 0, n);
                        RawOutputReceived.Invoke(copy);
                    }
                    if (OutputReceived is not null)
                    {
                        int charCount = utf8Decoder.GetChars(buf, 0, n, charBuf, 0, flush: false);
                        if (charCount > 0)
                            OutputReceived.Invoke(new string(charBuf, 0, charCount));
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested && !_disposed)
                    _logger?.Debug("terminal", "conpty.read_ended", $"session={SessionId} err={ex.Message}", host: HostName);
            }
            finally
            {
                IsRunning = false;
                uint exitCode = 0;
                if (_processHandle != IntPtr.Zero)
                    GetExitCodeProcess(_processHandle, out exitCode);
                if (exitCode == 0 || _disposed)
                    _logger?.Info("terminal", "conpty.exited", $"session={SessionId} exit_code={exitCode} disposed={_disposed}", host: HostName);
                else
                    _logger?.Warn("terminal", "conpty.exited_nonzero", $"session={SessionId} exit_code={exitCode}", host: HostName);
                Exited?.Invoke((int)exitCode);
            }
        }, ct);
    }

    public void SendInput(string text)
    {
        if (!IsRunning || _inWrite is null || _inWrite.IsInvalid)
            return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (!WriteFile(_inWrite, bytes, (uint)bytes.Length, out _, IntPtr.Zero) && !_writeErrorLogged)
        {
            _writeErrorLogged = true;
            _logger?.Warn("terminal", "conpty.write_failed",
                $"session={SessionId} win32_err={Marshal.GetLastWin32Error()}", host: HostName);
        }
    }

    public void Resize(short cols, short rows)
    {
        if (_hpc != IntPtr.Zero && cols > 10 && rows > 4)
        {
            int hr = ResizePseudoConsole(_hpc, new Coord(cols, rows));
            if (hr != 0)
                _logger?.Warn("terminal", "conpty.resize_failed",
                    $"session={SessionId} cols={cols} rows={rows} hr=0x{hr:X8}", host: HostName);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsRunning = false;
        try { _readCts?.Cancel(); } catch { }
        if (_processHandle != IntPtr.Zero)
        {
            TerminateProcess(_processHandle, 0);
            CloseHandle(_processHandle);
            _processHandle = IntPtr.Zero;
        }
        if (_threadHandle != IntPtr.Zero)
        {
            CloseHandle(_threadHandle);
            _threadHandle = IntPtr.Zero;
        }
        if (_hpc != IntPtr.Zero)
        {
            ClosePseudoConsole(_hpc);
            _hpc = IntPtr.Zero;
        }
        _inWrite?.Dispose();
        _outRead?.Dispose();
    }

    private static IntPtr BuildUnicodeEnvBlock(Dictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');
        byte[] bytes = Encoding.Unicode.GetBytes(sb.ToString());
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static string QuoteWinArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord(short x, short y)
    {
        public short X = x;
        public short Y = y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoEx lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
}
