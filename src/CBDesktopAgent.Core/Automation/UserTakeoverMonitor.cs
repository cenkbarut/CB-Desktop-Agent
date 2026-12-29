using System.Runtime.InteropServices;

namespace CBDesktopAgent.Core.Automation;

/// <summary>
/// Distinguishes physical user mouse/keyboard input from synthetic agent input (via the agent input marker)
/// and provides an instant global Emergency Stop hotkey (Ctrl+Alt+Shift+Escape or Pause/Break when acting).
/// </summary>
public sealed class UserTakeoverMonitor : IDisposable
{
    private readonly object _hookLock = new();
    private readonly ManualResetEventSlim _queueReady = new();
    private Thread? _hookThread;
    private bool _disposed;
    private volatile bool _hooksInstalled;
    private uint _hookThreadId;
    private IntPtr _mouseHook = IntPtr.Zero;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private LowLevelProc? _mouseProc;
    private LowLevelProc? _keyboardProc;
    private volatile bool _isAgentExecuting;
    private volatile bool _pauseOnUserInput = true;
    private int _lastPhysicalX = int.MinValue;
    private int _lastPhysicalY = int.MinValue;
    private long _suppressMoveUntilTick;
    private DateTimeOffset _lastTakeoverRaise = DateTimeOffset.MinValue;
    private long _lastEmergencyStopTick;
    private long _lastSilentCommandTick;
    internal const long ShortcutDebounceMs = 250;

    internal static bool ShouldDispatchShortcut(ref long lastTick, long nowTick, long debounceMs = ShortcutDebounceMs)
    {
        long prev = Volatile.Read(ref lastTick);
        if (prev != 0 && nowTick - prev < debounceMs)
            return false;
        return Interlocked.CompareExchange(ref lastTick, nowTick, prev) == prev;
    }

    public event Action<string>? UserTakeoverDetected;
    public event Action? EmergencyStopTriggered;
    public event Action? SilentCommandInputRequested;

    public bool IsRunning => _hookThread != null && _hookThread.IsAlive;

    public void SetAgentExecuting(bool executing, bool pauseOnUserInput = true)
    {
        _isAgentExecuting = executing;
        _pauseOnUserInput = pauseOnUserInput;
        if (executing)
        {
            _lastPhysicalX = int.MinValue;
            _lastPhysicalY = int.MinValue;
        }
    }

    /// <summary>
    /// Briefly ignores residual physical mouse-move jitter right after the user clicks "Ajana bırak"
    /// so lifting a hand off the mouse never immediately re-triggers takeover.
    /// Explicit physical clicks and keyboard input still pause immediately.
    /// </summary>
    public void SuppressMoveGraceWindow(int milliseconds = 450)
    {
        Volatile.Write(ref _suppressMoveUntilTick, Environment.TickCount64 + Math.Clamp(milliseconds, 0, 2000));
        _lastPhysicalX = int.MinValue;
        _lastPhysicalY = int.MinValue;
    }

    internal bool TriggerTakeoverForTest(string source = "mouse_move")
    {
        if (!_isAgentExecuting || !_pauseOnUserInput)
            return false;
        _isAgentExecuting = false;
        UserTakeoverDetected?.Invoke(source);
        return true;
    }

    public void Start()
    {
        lock (_hookLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning && _hooksInstalled) return;
            if (IsRunning) throw new InvalidOperationException("The input monitor is still starting or stopping.");
            _queueReady.Reset();
            _hookThread = new Thread(HookMessageLoop)
            {
                IsBackground = true,
                Name = "CBDesktopAgent-InputHook"
            };
            _hookThread.Start();
            if (!_queueReady.Wait(1000) || !_hooksInstalled)
            {
                // Cleanly tear down stalled/partially initialized hook thread so zero orphan hooks or threads leak
                if (_hookThreadId != 0)
                    PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                if (_hookThread != null && _hookThread != Thread.CurrentThread && _hookThread.Join(500))
                    _hookThread = null;
                throw new InvalidOperationException("Windows input monitoring could not be installed.");
            }
        }
    }

    private void HookMessageLoop()
    {
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _hookThreadId = GetCurrentThreadId();
        try
        {
            _mouseProc = MouseHookCallback;
            _keyboardProc = KeyboardHookCallback;
            IntPtr module = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
            _hooksInstalled = _mouseHook != IntPtr.Zero && _keyboardHook != IntPtr.Zero;
            _queueReady.Set();
            if (!_hooksInstalled) return;

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
            _hooksInstalled = false;
            _mouseHook = IntPtr.Zero;
            _keyboardHook = IntPtr.Zero;
            _hookThreadId = 0;
        }
    }

    internal const double MouseMoveTakeoverThresholdPx = 36.0;

    // Lock-free physical screen rect of CB Desktop Agent's own overlay window (updated on move/resize).
    // Checking 4 volatile ints in WH_MOUSE_LL takes ~10 nanoseconds with ZERO cross-process WindowFromPoint() stalls!
    private static volatile int _overlayLeft;
    private static volatile int _overlayTop;
    private static volatile int _overlayRight;
    private static volatile int _overlayBottom;
    private static volatile bool _overlayBoundsVisible;

    public static void UpdateOverlayScreenBounds(int left, int top, int right, int bottom, bool visible = true)
    {
        _overlayLeft = left;
        _overlayTop = top;
        _overlayRight = right;
        _overlayBottom = bottom;
        _overlayBoundsVisible = visible && right > left && bottom > top;
    }

    internal static bool IsPointInsideOverlayBounds(int x, int y)
        => _overlayBoundsVisible && x >= _overlayLeft && x <= _overlayRight && y >= _overlayTop && y <= _overlayBottom;

    internal static bool IsOwnProcessWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    private unsafe IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero && _isAgentExecuting && _pauseOnUserInput)
            {
                MSLLHOOKSTRUCT info = *(MSLLHOOKSTRUCT*)lParam;
                bool isAgentSynthetic = info.dwExtraInfo == NativeInputEngine.AgentInputMagic;

                if (!isAgentSynthetic)
                {
                    // Zero-latency lock-free check: NEVER call WindowFromPoint() inside WH_MOUSE_LL (causes Windows-wide cursor freeze!).
                    // Ignore mouse moves/clicks strictly inside CB Desktop Agent's own overlay bounds.
                    if (IsPointInsideOverlayBounds(info.pt.X, info.pt.Y))
                    {
                        _lastPhysicalX = info.pt.X;
                        _lastPhysicalY = info.pt.Y;
                        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                    }

                    int msg = wParam.ToInt32();
                    bool isClick = msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN;
                    bool isSignificantMove = false;

                    if (msg == WM_MOUSEMOVE)
                    {
                        if (Environment.TickCount64 < Volatile.Read(ref _suppressMoveUntilTick))
                        {
                            _lastPhysicalX = info.pt.X;
                            _lastPhysicalY = info.pt.Y;
                        }
                        else if (_lastPhysicalX == int.MinValue)
                        {
                            _lastPhysicalX = info.pt.X;
                            _lastPhysicalY = info.pt.Y;
                        }
                        else if (double.Hypot(info.pt.X - _lastPhysicalX, info.pt.Y - _lastPhysicalY) >= MouseMoveTakeoverThresholdPx)
                        {
                            isSignificantMove = true;
                            _lastPhysicalX = info.pt.X;
                            _lastPhysicalY = info.pt.Y;
                        }
                    }

                    if (isClick || isSignificantMove)
                    {
                        RaiseTakeoverThrottled(isClick ? "mouse_click" : "mouse_move");
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private unsafe IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero && (wParam.ToInt32() == WM_KEYDOWN || wParam.ToInt32() == WM_SYSKEYDOWN))
            {
                KBDLLHOOKSTRUCT info = *(KBDLLHOOKSTRUCT*)lParam;
                bool isAgentSynthetic = info.dwExtraInfo == NativeInputEngine.AgentInputMagic;

                if (!isAgentSynthetic)
                {
                    long nowTick = Environment.TickCount64;
                    // Global Emergency Stop: Ctrl + Alt + Shift + Escape (ALWAYS active, 250ms auto-repeat debounce!)
                    if (info.vkCode == 0x1B && IsPressed(0x11) && IsPressed(0x12) && IsPressed(0x10))
                    {
                        if (ShouldDispatchShortcut(ref _lastEmergencyStopTick, nowTick))
                            Task.Run(() => EmergencyStopTriggered?.Invoke());
                    }
                    // Global Silent Written Command Shortcut: Ctrl + Alt + Space (250ms auto-repeat debounce!)
                    else if (info.vkCode == 0x20 && IsPressed(0x11) && IsPressed(0x12) && !IsPressed(0x10))
                    {
                        if (ShouldDispatchShortcut(ref _lastSilentCommandTick, nowTick))
                            Task.Run(() => SilentCommandInputRequested?.Invoke());
                    }
                    else if (_isAgentExecuting && _pauseOnUserInput && !IsOwnProcessWindowHandle(GetForegroundWindow()))
                    {
                        // Ignore lone modifier presses unless user actually types into an EXTERNAL app
                        if (info.vkCode is not (0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5))
                        {
                            RaiseTakeoverThrottled($"keyboard_vk_{info.vkCode}");
                        }
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void RaiseTakeoverThrottled(string source)
    {
        var now = DateTimeOffset.UtcNow;
        if ((now - _lastTakeoverRaise).TotalMilliseconds < 350)
            return;
        _lastTakeoverRaise = now;
        _isAgentExecuting = false;
        Task.Run(() => UserTakeoverDetected?.Invoke(source));
    }

    private static bool IsPressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Stop()
    {
        lock (_hookLock)
        {
            var thread = _hookThread;
            if (thread == null) return;
            if (_queueReady.Wait(1000) && _hookThreadId != 0)
                PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (thread != Thread.CurrentThread && thread.Join(1000))
                _hookThread = null;
        }
    }

    public void Dispose()
    {
        lock (_hookLock)
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            if (!IsRunning) _queueReady.Dispose();
        }
    }

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

}
