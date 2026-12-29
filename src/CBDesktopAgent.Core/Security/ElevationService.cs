using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CBDesktopAgent.Core.Security;

/// <summary>
/// Manages optional session-based Elevated Execution Mode while strictly respecting Windows UAC,
/// UIPI, and Secure Desktop boundaries. Never attempts to bypass UAC or silently auto-approve prompts.
/// </summary>
public sealed class ElevationService
{
    public bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Checks if the foreground window belongs to a higher-integrity (elevated) process
    /// than the current agent process (UIPI boundary check).
    /// </summary>
    public bool IsWindowElevatedBeyondCurrentProcess(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsCurrentProcessElevated())
            return false;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return false;

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            // Only treat ERROR_ACCESS_DENIED (5) as elevated; other errors (process exited, invalid handle) are not UIPI
            return Marshal.GetLastWin32Error() == 5;
        }

        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken))
                return false; // Sandboxed/AppContainer processes often deny TOKEN_QUERY while still accepting standard user input
            try
            {
                int elevation = 0;
                int size = sizeof(int);
                if (GetTokenInformation(hToken, TokenElevation, ref elevation, size, out _))
                    return elevation != 0;
                return false;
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

    /// <summary>
    /// Requests standard Windows UAC elevation by launching a new elevated instance via ShellExecute 'runas'.
    /// Returns true if the user accepted UAC and the new instance started.
    /// </summary>
    public bool RequestElevatedRelaunch(string? extraArgs = null)
    {
        if (IsCurrentProcessElevated())
            return true;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.IsNullOrWhiteSpace(extraArgs) ? "--elevated-session" : $"--elevated-session {extraArgs}",
                UseShellExecute = true,
                Verb = "runas"
            };
            var proc = Process.Start(psi);
            return proc != null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User cancelled UAC prompt (ERROR_CANCELLED = 1223)
            return false;
        }
    }

    /// <summary>
    /// Revokes elevation by spawning a standard-privilege instance through explorer.exe and exiting the elevated session.
    /// </summary>
    public bool DropElevationToStandardUser()
    {
        if (!IsCurrentProcessElevated())
            return true;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return false;

        try
        {
            // Explorer runs at Medium Integrity for the interactive user; pass --standard-session so single-instance mutex handoff is seamless
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{exePath}\" --standard-session",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;
    private const uint DESKTOP_READOBJECTS = 0x0001;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, ref int TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
