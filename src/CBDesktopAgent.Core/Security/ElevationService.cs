using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CBDesktopAgent.Core.Security;

/// <summary>
/// Manages optional session-based Elevated Execution Mode while strictly respecting Windows UAC,
/// UIPI (Integrity Level + UIAccess), and Secure Desktop boundaries. Never attempts to bypass UAC
/// or silently auto-approve prompts.
/// </summary>
public sealed class ElevationService
{
    private const uint SECURITY_MANDATORY_MEDIUM_RID = 0x2000;
    private const uint SECURITY_MANDATORY_HIGH_RID = 0x3000;

    private static readonly Lazy<(bool IsElevated, uint IntegrityRid, bool HasUiAccess)> SelfSecurityInfo = new(() =>
    {
        bool isElevated = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isElevated = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        uint rid = isElevated ? SECURITY_MANDATORY_HIGH_RID : SECURITY_MANDATORY_MEDIUM_RID;
        bool uiAccess = false;
        if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out IntPtr hToken))
        {
            try
            {
                if (TryGetTokenIntegrityRid(hToken, out uint parsedRid))
                    rid = parsedRid;
                uiAccess = TryGetTokenUiAccess(hToken);
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        return (isElevated, rid, uiAccess);
    });

    public bool IsCurrentProcessElevated() => SelfSecurityInfo.Value.IsElevated;

    /// <summary>
    /// Compares integrity levels &amp; UIAccess flags to determine whether UIPI blocks input from
    /// current process into the target window (pure helper for deterministic unit tests).
    /// </summary>
    internal static bool IsUipiBlocked(uint selfIntegrityRid, bool selfUiAccess, uint targetIntegrityRid, bool targetUiAccess)
        => targetIntegrityRid > selfIntegrityRid ||
           (targetIntegrityRid == selfIntegrityRid && targetUiAccess && !selfUiAccess);

    /// <summary>
    /// Checks if the foreground window belongs to a higher-integrity (Elevated/SYSTEM) or UIAccess process
    /// than the current agent process (UIPI boundary check).
    /// </summary>
    public bool IsWindowElevatedBeyondCurrentProcess(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
            return false;

        var (_, selfRid, selfUiAccess) = SelfSecurityInfo.Value;

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            // Only treat ERROR_ACCESS_DENIED (5) as elevated/PPL; other errors (process exited, invalid handle) are not UIPI
            return Marshal.GetLastWin32Error() == 5;
        }

        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 5) return false;
                // On Windows 10/11, Medium-IL OpenProcessToken(TOKEN_QUERY) returns ERROR_ACCESS_DENIED for BOTH
                // AppContainer/UWP apps (which accept Medium-IL input) AND classic High/SYSTEM-IL processes (which block input).
                // Distinguish them via IsImmersiveProcess so elevated Win32 windows never fail open!
                return !IsImmersiveProcessSafe(hProc);
            }
            try
            {
                bool targetUiAccess = TryGetTokenUiAccess(hToken);
                if (TryGetTokenIntegrityRid(hToken, out uint targetRid))
                    return IsUipiBlocked(selfRid, selfUiAccess, targetRid, targetUiAccess);

                int elevation = 0;
                if (GetTokenInformation(hToken, TokenElevation, ref elevation, sizeof(int), out _))
                    return elevation != 0 && !SelfSecurityInfo.Value.IsElevated;
                // Fail-closed when integrity/elevation metadata cannot be verified from a non-elevated process
                return !SelfSecurityInfo.Value.IsElevated;
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    /// <summary>
    /// Checks whether Windows Secure Desktop (e.g., UAC consent dialog or Lock screen) is currently active.
    /// </summary>
    public bool IsSecureDesktopActive()
    {
        IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (hDesk == IntPtr.Zero)
            return true; // Cannot open input desktop when Secure Desktop is active
        CloseDesktop(hDesk);
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex SafeLangFlagPattern = new(
        @"^--lang=[a-z]{2}(?:-[a-z]{2})?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(150));

    internal static bool TrySanitizeElevationExtraArgs(string? extraArgs, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(extraArgs))
            return true;

        var tokens = extraArgs.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length > 4)
            return false;

        var allowed = new List<string>(tokens.Length);
        foreach (var tok in tokens)
        {
            if (tok is "--minimized" or "--tray" or "--elevated-session" or "--standard-session" or "--compact" ||
                SafeLangFlagPattern.IsMatch(tok))
            {
                allowed.Add(tok);
            }
            else
            {
                return false;
            }
        }
        sanitized = string.Join(" ", allowed);
        return true;
    }

    /// <summary>
    /// Requests standard Windows UAC elevation by launching a new elevated instance via ShellExecute 'runas'.
    /// Returns true if the user accepted UAC and the new instance started.
    /// </summary>
    public bool RequestElevatedRelaunch(string? extraArgs = null)
    {
        if (IsCurrentProcessElevated())
            return true;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return false;

        if (!TrySanitizeElevationExtraArgs(extraArgs, out var sanitizedExtra))
            return false;
        string safeExtra = sanitizedExtra.Length > 0 ? " " + sanitizedExtra : string.Empty;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--elevated-session" + safeExtra,
                UseShellExecute = true,
                Verb = "runas"
            };
            using var proc = Process.Start(psi);
            return proc != null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User cancelled UAC prompt (ERROR_CANCELLED = 1223)
            return false;
        }
    }

    /// <summary>
    /// Revokes elevation by spawning a standard-privilege (Medium Integrity) instance using the interactive
    /// shell's token via CreateProcessWithTokenW so "--standard-session" is preserved reliably.
    /// </summary>
    public bool DropElevationToStandardUser()
    {
        if (!IsCurrentProcessElevated())
            return true;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return false;

        return TryLaunchWithShellMediumToken(exePath, "--standard-session");
    }

    internal static bool TryLaunchWithShellMediumToken(string exePath, string arguments)
    {
        IntPtr shellWnd = GetShellWindow();
        if (shellWnd == IntPtr.Zero) return false;

        _ = GetWindowThreadProcessId(shellWnd, out uint shellPid);
        if (shellPid == 0) return false;

        // Enable SeIncreaseQuotaPrivilege and SeImpersonatePrivilege on current elevated token if present (best-effort)
        TryEnablePrivilege("SeIncreaseQuotaPrivilege");
        TryEnablePrivilege("SeImpersonatePrivilege");

        IntPtr hShellProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, shellPid);
        if (hShellProc == IntPtr.Zero)
            hShellProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
        if (hShellProc == IntPtr.Zero) return false;

        IntPtr hShellToken = IntPtr.Zero;
        IntPtr hPrimaryToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(hShellProc, TOKEN_DUPLICATE | TOKEN_QUERY, out hShellToken))
                return false;

            // Verify Explorer shell token is genuinely Medium IL (never accidentally relaunch with High/SYSTEM token!)
            if (!TryGetTokenIntegrityRid(hShellToken, out uint shellRid) || shellRid != SECURITY_MANDATORY_MEDIUM_RID)
                return false;

            if (!DuplicateTokenEx(
                    hShellToken,
                    TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                    IntPtr.Zero,
                    SecurityImpersonation,
                    TokenPrimary,
                    out hPrimaryToken))
                return false;

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            string cmdLine = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{exePath}\""
                : $"\"{exePath}\" {arguments}";
            string? workDir = Path.GetDirectoryName(exePath);

            if (!CreateProcessWithTokenW(
                    hPrimaryToken,
                    0,
                    exePath,
                    cmdLine,
                    CREATE_UNICODE_ENVIRONMENT,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out var pi))
                return false;

            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hPrimaryToken != IntPtr.Zero) CloseHandle(hPrimaryToken);
            if (hShellToken != IntPtr.Zero) CloseHandle(hShellToken);
            CloseHandle(hShellProc);
        }
    }

    private static bool TryGetTokenIntegrityRid(IntPtr hToken, out uint rid)
    {
        rid = 0;
        _ = GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
        if (len <= 0 || len > 4096) return false;

        IntPtr buffer = Marshal.AllocHGlobal(len);
        try
        {
            if (!GetTokenInformation(hToken, TokenIntegrityLevel, buffer, len, out _))
                return false;
            IntPtr sidPtr = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
            if (sidPtr == IntPtr.Zero) return false;
            IntPtr countPtr = GetSidSubAuthorityCount(sidPtr);
            if (countPtr == IntPtr.Zero) return false;
            byte subAuthCount = Marshal.ReadByte(countPtr);
            if (subAuthCount == 0) return false;
            IntPtr ridPtr = GetSidSubAuthority(sidPtr, (uint)(subAuthCount - 1));
            if (ridPtr == IntPtr.Zero) return false;
            rid = (uint)Marshal.ReadInt32(ridPtr);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryGetTokenUiAccess(IntPtr hToken)
    {
        int uiAccess = 0;
        return GetTokenInformation(hToken, TokenUIAccess, ref uiAccess, sizeof(int), out _) && uiAccess != 0;
    }

    private static bool IsImmersiveProcessSafe(IntPtr hProc)
    {
        try { return IsImmersiveProcess(hProc); }
        catch { return false; }
    }

    private static void TryEnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr hToken))
            return;
        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
                return;
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };
            AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
        finally
        {
            CloseHandle(hToken);
        }
    }

    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    private const int TokenElevation = 20;
    private const int TokenIntegrityLevel = 25;
    private const int TokenUIAccess = 26;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const uint DESKTOP_READOBJECTS = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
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
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsImmersiveProcess(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int ImpersonationLevel, int TokenType, out IntPtr phNewToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr hToken, uint dwLogonFlags, string? lpApplicationName, string? lpCommandLine,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, ref int TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
