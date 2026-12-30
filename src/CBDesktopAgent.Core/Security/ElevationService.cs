using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Security;

public sealed record ElevationBoundaryInfo(
    ElevationBoundaryKind Kind,
    string ProcessName,
    uint IntegrityRid,
    bool HasUiAccess,
    bool IsSecureDesktop,
    bool IsBlocked);

/// <summary>
/// Manages optional session-based Elevated Execution Mode while strictly respecting Windows UAC,
/// UIPI (Integrity Level + UIAccess), and Secure Desktop boundaries. Never attempts to bypass UAC
/// or silently auto-approve prompts.
/// </summary>
public sealed class ElevationService
{
    internal const uint SECURITY_MANDATORY_MEDIUM_RID = 0x2000;
    internal const uint SECURITY_MANDATORY_HIGH_RID = 0x3000;
    internal const uint SECURITY_MANDATORY_SYSTEM_RID = 0x4000;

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

    internal static bool IsKnownOsSecurityConsentProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var clean = Path.GetFileNameWithoutExtension(processName.Trim()).ToLowerInvariant();
        return clean is "consent" or "logonui" or "credentialuibroker" or "lockapp" or "winlogon" or "csrss";
    }

    internal static bool IsKnownOsSecurityConsentTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var t = title.Trim();
        return t.Contains("User Account Control", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Kullanıcı Hesabı Denetimi", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Benutzerkontensteuerung", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Contrôle de compte d'utilisateur", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Control de cuentas de usuario", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Controllo dell'account utente", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Controle de Conta de Usuário", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("Контроль учетных записей", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("ユーザー アカウント制御", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("用户账户控制", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("التحكم في حساب المستخدم", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Windows Security", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Windows Güvenliği", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pure, deterministic classifier distinguishing OS Security/UAC/Secure Desktop prompts
    /// (which even an Administrator process cannot and MUST NOT click) from standard High-IL desktop apps.
    /// </summary>
    internal static ElevationBoundaryKind ClassifyElevationBoundary(
        bool isSecureDesktop,
        string? processName,
        string? windowTitle,
        uint selfIntegrityRid,
        bool selfUiAccess,
        uint targetIntegrityRid,
        bool targetUiAccess,
        bool tokenQueryDenied,
        bool isImmersiveAppContainer)
    {
        if (isSecureDesktop)
            return ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop;

        if (IsKnownOsSecurityConsentProcess(processName))
            return ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop;

        if (IsKnownOsSecurityConsentTitle(windowTitle) &&
            (tokenQueryDenied || targetIntegrityRid >= SECURITY_MANDATORY_HIGH_RID || targetUiAccess))
            return ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop;

        if (targetIntegrityRid >= SECURITY_MANDATORY_SYSTEM_RID &&
            IsUipiBlocked(selfIntegrityRid, selfUiAccess, targetIntegrityRid, targetUiAccess))
            return ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop;

        if (tokenQueryDenied)
        {
            if (isImmersiveAppContainer)
                return ElevationBoundaryKind.None;
            return selfIntegrityRid < SECURITY_MANDATORY_HIGH_RID
                ? ElevationBoundaryKind.ElevatedDesktopApp
                : ElevationBoundaryKind.AccessDeniedUnverified;
        }

        if (IsUipiBlocked(selfIntegrityRid, selfUiAccess, targetIntegrityRid, targetUiAccess))
            return ElevationBoundaryKind.ElevatedDesktopApp;

        return ElevationBoundaryKind.None;
    }

    /// <summary>
    /// Classifies the foreground window's Windows security/UIPI boundary with full fidelity:
    /// separates UAC/Secure Desktop/SYSTEM consent prompts from regular elevated Administrator apps
    /// and never falsely flags accessible Medium-IL or UWP/AppContainer windows.
    /// </summary>
    public ElevationBoundaryInfo ClassifyWindowElevation(IntPtr hwnd, string? windowTitle = null)
    {
        if (IsSecureDesktopActive())
        {
            return new ElevationBoundaryInfo(
                ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
                "consent",
                SECURITY_MANDATORY_SYSTEM_RID,
                HasUiAccess: true,
                IsSecureDesktop: true,
                IsBlocked: true);
        }

        if (hwnd == IntPtr.Zero)
            return new ElevationBoundaryInfo(ElevationBoundaryKind.None, string.Empty, SECURITY_MANDATORY_MEDIUM_RID, false, false, false);

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
            return new ElevationBoundaryInfo(ElevationBoundaryKind.None, string.Empty, SelfSecurityInfo.Value.IntegrityRid, SelfSecurityInfo.Value.HasUiAccess, false, false);

        var (_, selfRid, selfUiAccess) = SelfSecurityInfo.Value;
        string procName = TryGetProcessNameByPid(pid);

        if (IsKnownOsSecurityConsentProcess(procName))
        {
            return new ElevationBoundaryInfo(
                ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
                procName,
                SECURITY_MANDATORY_SYSTEM_RID,
                HasUiAccess: true,
                IsSecureDesktop: false,
                IsBlocked: true);
        }

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 5)
                return new ElevationBoundaryInfo(ElevationBoundaryKind.None, procName, SECURITY_MANDATORY_MEDIUM_RID, false, false, false);
            var kind = ClassifyElevationBoundary(
                isSecureDesktop: false,
                processName: procName,
                windowTitle: windowTitle,
                selfIntegrityRid: selfRid,
                selfUiAccess: selfUiAccess,
                targetIntegrityRid: SECURITY_MANDATORY_HIGH_RID,
                targetUiAccess: false,
                tokenQueryDenied: true,
                isImmersiveAppContainer: false);
            return new ElevationBoundaryInfo(kind, procName, SECURITY_MANDATORY_HIGH_RID, false, false, kind != ElevationBoundaryKind.None);
        }

        try
        {
            if (string.IsNullOrEmpty(procName))
                procName = TryQueryProcessName(hProc);

            if (IsKnownOsSecurityConsentProcess(procName))
            {
                return new ElevationBoundaryInfo(
                    ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
                    procName,
                    SECURITY_MANDATORY_SYSTEM_RID,
                    HasUiAccess: true,
                    IsSecureDesktop: false,
                    IsBlocked: true);
            }

            if (!OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 5)
                    return new ElevationBoundaryInfo(ElevationBoundaryKind.None, procName, SECURITY_MANDATORY_MEDIUM_RID, false, false, false);
                bool immersive = IsImmersiveProcessSafe(hProc);
                var kind = ClassifyElevationBoundary(
                    isSecureDesktop: false,
                    processName: procName,
                    windowTitle: windowTitle,
                    selfIntegrityRid: selfRid,
                    selfUiAccess: selfUiAccess,
                    targetIntegrityRid: immersive ? SECURITY_MANDATORY_MEDIUM_RID : SECURITY_MANDATORY_HIGH_RID,
                    targetUiAccess: false,
                    tokenQueryDenied: true,
                    isImmersiveAppContainer: immersive);
                return new ElevationBoundaryInfo(kind, procName, immersive ? SECURITY_MANDATORY_MEDIUM_RID : SECURITY_MANDATORY_HIGH_RID, false, false, kind != ElevationBoundaryKind.None);
            }
            try
            {
                bool targetUiAccess = TryGetTokenUiAccess(hToken);
                if (TryGetTokenIntegrityRid(hToken, out uint targetRid))
                {
                    var kind = ClassifyElevationBoundary(
                        isSecureDesktop: false,
                        processName: procName,
                        windowTitle: windowTitle,
                        selfIntegrityRid: selfRid,
                        selfUiAccess: selfUiAccess,
                        targetIntegrityRid: targetRid,
                        targetUiAccess: targetUiAccess,
                        tokenQueryDenied: false,
                        isImmersiveAppContainer: false);
                    return new ElevationBoundaryInfo(kind, procName, targetRid, targetUiAccess, false, kind != ElevationBoundaryKind.None);
                }

                int elevation = 0;
                if (GetTokenInformation(hToken, TokenElevation, ref elevation, sizeof(int), out _))
                {
                    uint fallbackRid = elevation != 0 ? SECURITY_MANDATORY_HIGH_RID : SECURITY_MANDATORY_MEDIUM_RID;
                    var kind = ClassifyElevationBoundary(false, procName, windowTitle, selfRid, selfUiAccess, fallbackRid, targetUiAccess, false, false);
                    return new ElevationBoundaryInfo(kind, procName, fallbackRid, targetUiAccess, false, kind != ElevationBoundaryKind.None);
                }

                bool blocked = !SelfSecurityInfo.Value.IsElevated;
                var unverifiedKind = blocked
                    ? (IsKnownOsSecurityConsentTitle(windowTitle) ? ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop : ElevationBoundaryKind.ElevatedDesktopApp)
                    : ElevationBoundaryKind.None;
                return new ElevationBoundaryInfo(unverifiedKind, procName, SECURITY_MANDATORY_HIGH_RID, targetUiAccess, false, unverifiedKind != ElevationBoundaryKind.None);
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

    private static string TryGetProcessNameByPid(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    private static string TryQueryProcessName(IntPtr hProc)
    {
        try
        {
            var sb = new StringBuilder(512);
            int size = sb.Capacity;
            if (QueryFullProcessImageNameW(hProc, 0, sb, ref size) && size > 0)
                return Path.GetFileNameWithoutExtension(sb.ToString(0, size));
        }
        catch { }
        return string.Empty;
    }

    /// <summary>
    /// Checks if the foreground window belongs to a higher-integrity (Elevated/SYSTEM) or UIAccess process
    /// than the current agent process (UIPI boundary check).
    /// </summary>
    public bool IsWindowElevatedBeyondCurrentProcess(IntPtr hwnd)
        => ClassifyWindowElevation(hwnd).IsBlocked;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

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
