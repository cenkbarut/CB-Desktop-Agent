using System.Runtime.InteropServices;

namespace CBDesktopAgent.Core.Vision;

/// <summary>
/// Reference-counted RAII wrapper around winmm timeBeginPeriod(1) / timeEndPeriod(1).
/// Strictly scoped to active local reflex bursts (watch_and_click_change, rapid_click, temporal capture)
/// so reflex loops achieve 55-125 Hz (8-18 ms) precision while idle desktop power usage remains untouched.
/// </summary>
internal sealed class HighResolutionTimerScope : IDisposable
{
    private static readonly object LockObj = new();
    private static int _activeCount;
    private static bool _periodActive;
    private bool _disposed;

    public HighResolutionTimerScope(uint periodMs = 1)
    {
        lock (LockObj)
        {
            _activeCount++;
            if (!_periodActive)
            {
                try
                {
                    if (timeBeginPeriod(periodMs) == 0)
                        _periodActive = true;
                }
                catch { }
            }
        }
    }

    public static bool IsActive
    {
        get { lock (LockObj) return _periodActive; }
    }

    public void Dispose()
    {
        lock (LockObj)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeCount > 0) _activeCount--;
            if (_activeCount == 0 && _periodActive)
            {
                try { _ = timeEndPeriod(1); } catch { }
                _periodActive = false;
            }
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
