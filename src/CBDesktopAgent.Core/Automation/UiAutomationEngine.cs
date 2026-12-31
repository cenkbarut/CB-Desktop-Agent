using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Automation;

public sealed record UiElementSummary(
    string Name,
    string AutomationId,
    string ControlType,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsEnabled,
    string StateTag = "");

public sealed record BrowserTabInfo(
    int Index,
    string Title,
    bool IsSelected,
    int Left,
    int Top,
    int Width,
    int Height,
    int? CloseButtonX = null,
    int? CloseButtonY = null)
{
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
}

/// <summary>
/// Tier-1 Windows UI Automation engine.
/// Directly reads accessibility trees and invokes controls / sets values / manages windows
/// without requiring physical cursor movement whenever UIA is supported.
/// </summary>
public sealed class UiAutomationEngine
{
    // Persistent MTA Bounded UIA Pool + Adaptive COM IPC Circuit Breaker (prevents 15-96s freezes on Steam/CEF/DirectX/Vulkan/hung windows
    // AND eliminates per-call 1MB OS thread creation while surviving total worker pool starvation safely with strictly bounded threads!).
    private static readonly ConcurrentDictionary<IntPtr, long> UiaCooldownUntilTick = new();
    private static readonly ConcurrentDictionary<IntPtr, byte> UiaInFlightHwnds = new();
    private static readonly BoundedUiaExecutor UiaPool = new(workerCount: 3, maxOverflowWorkers: 2);
    private static int _zeroHwndInFlight;
    private const int MaxZeroHwndConcurrent = 2;
    private const int DefaultTreeTimeoutMs = 420;
    private const int DefaultControlAtTimeoutMs = 220;
    private const int DefaultActionTimeoutMs = 850;
    private const long UiaCooldownDurationMs = 15_000;

    private sealed class BoundedUiaExecutor
    {
        private readonly BlockingCollection<Action> _queue = new(boundedCapacity: 24);
        private readonly int _workerCount;
        private readonly int _maxOverflowWorkers;
        private readonly object _initLock = new();
        private bool _started;
        private int _totalThreadsCreated;
        private int _busyWorkers;
        private int _activeOverflowWorkers;

        public BoundedUiaExecutor(int workerCount, int maxOverflowWorkers)
        {
            _workerCount = Math.Clamp(workerCount, 1, 6);
            _maxOverflowWorkers = Math.Clamp(maxOverflowWorkers, 0, 4);
        }

        private void EnsureStarted()
        {
            if (Volatile.Read(ref _started)) return;
            lock (_initLock)
            {
                if (_started) return;
                for (int i = 0; i < _workerCount; i++)
                {
                    int idx = i + 1;
                    var t = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Name = $"CB-UIA-MTA-{idx}"
                    };
                    try { t.SetApartmentState(ApartmentState.MTA); } catch { }
                    Interlocked.Increment(ref _totalThreadsCreated);
                    t.Start();
                }
                Volatile.Write(ref _started, true);
            }
        }

        private void WorkerLoop()
        {
            foreach (var job in _queue.GetConsumingEnumerable())
            {
                Interlocked.Increment(ref _busyWorkers);
                try { job(); }
                catch { }
                finally { Interlocked.Decrement(ref _busyWorkers); }
            }
        }

        public bool TryEnqueueOrOverflow(Action job)
        {
            EnsureStarted();
            // Fast path: if at least one persistent worker is free, queue directly (0 new OS threads!).
            if (Volatile.Read(ref _busyWorkers) < _workerCount && _queue.TryAdd(job))
                return true;

            // Total pool saturation / starvation protection: allow strictly bounded overflow MTA recovery threads
            // so stalled COM calls on 3 hung windows cannot starve responsive windows, while NEVER leaking unbounded threads!
            int ov = Interlocked.Increment(ref _activeOverflowWorkers);
            if (ov <= _maxOverflowWorkers)
            {
                var t = new Thread(() =>
                {
                    try { job(); }
                    catch { }
                    finally { Interlocked.Decrement(ref _activeOverflowWorkers); }
                })
                {
                    IsBackground = true,
                    Name = "CB-UIA-MTA-Overflow"
                };
                try { t.SetApartmentState(ApartmentState.MTA); } catch { }
                Interlocked.Increment(ref _totalThreadsCreated);
                t.Start();
                return true;
            }
            Interlocked.Decrement(ref _activeOverflowWorkers);

            // Last-chance non-blocking queue attempt if a persistent slot just freed up
            if (Volatile.Read(ref _busyWorkers) < _workerCount && _queue.TryAdd(job))
                return true;

            return false; // Pool + overflow completely saturated -> fail-fast <1ms!
        }

        public (int TotalThreadsCreated, int BusyWorkers, int ActiveOverflowWorkers) GetStats()
            => (Volatile.Read(ref _totalThreadsCreated), Volatile.Read(ref _busyWorkers), Volatile.Read(ref _activeOverflowWorkers));
    }

    internal static (int TotalThreadsCreated, int BusyWorkers, int ActiveOverflowWorkers, int CooldownCount) GetBoundedPoolStatsForTest()
    {
        var (created, busy, overflow) = UiaPool.GetStats();
        return (created, busy, overflow, UiaCooldownUntilTick.Count);
    }

    private static void PruneExpiredCooldownsIfNeeded()
    {
        if (UiaCooldownUntilTick.Count <= 64) return;
        long now = Environment.TickCount64;
        foreach (var kv in UiaCooldownUntilTick)
        {
            if (now >= kv.Value)
                UiaCooldownUntilTick.TryRemove(kv.Key, out _);
        }
    }

    internal static bool IsUiaCoolingDown(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!UiaCooldownUntilTick.TryGetValue(hwnd, out long until)) return false;
        if (Environment.TickCount64 < until) return true;
        UiaCooldownUntilTick.TryRemove(hwnd, out _);
        return false;
    }

    internal static void RecordUiaTimeout(IntPtr hwnd, long cooldownMs = UiaCooldownDurationMs)
    {
        if (hwnd == IntPtr.Zero) return;
        PruneExpiredCooldownsIfNeeded();
        UiaCooldownUntilTick[hwnd] = Environment.TickCount64 + Math.Clamp(cooldownMs, 1000, 60_000);
    }

    internal static void ClearUiaCircuitBreakerForTest()
    {
        UiaCooldownUntilTick.Clear();
        UiaInFlightHwnds.Clear();
    }

    internal static bool TryRunBoundedUia<T>(IntPtr hwnd, int timeoutMs, Func<T> work, out T result)
    {
        result = default!;
        if (hwnd != IntPtr.Zero)
        {
            if (IsUiaCoolingDown(hwnd))
                return false;
            if (!UiaInFlightHwnds.TryAdd(hwnd, 0))
                return false; // A previous stalled COM call for this HWND hasn't exited yet — never pile up hung threads!
        }
        else
        {
            if (Interlocked.Increment(ref _zeroHwndInFlight) > MaxZeroHwndConcurrent)
            {
                Interlocked.Decrement(ref _zeroHwndInFlight);
                return false;
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = UiaPool.TryEnqueueOrOverflow(() =>
        {
            T res = default!;
            try
            {
                res = work();
            }
            catch
            {
                res = default!;
            }
            finally
            {
                if (hwnd != IntPtr.Zero)
                    UiaInFlightHwnds.TryRemove(hwnd, out _);
                else
                    Interlocked.Decrement(ref _zeroHwndInFlight);
            }
            tcs.TrySetResult(res);
        });

        if (!enqueued)
        {
            if (hwnd != IntPtr.Zero)
                UiaInFlightHwnds.TryRemove(hwnd, out _);
            else
                Interlocked.Decrement(ref _zeroHwndInFlight);
            return false;
        }

        if (tcs.Task.Wait(Math.Clamp(timeoutMs, 50, 5000)))
        {
            result = tcs.Task.Result;
            return true;
        }

        if (hwnd != IntPtr.Zero)
            RecordUiaTimeout(hwnd);
        return false;
    }

    internal static int GetControlTypePriority(string ctrlType) => ctrlType switch
    {
        "TabItem" => 0,
        "Edit" or "ComboBox" or "CheckBox" or "RadioButton" or "Slider" => 1,
        "Button" or "SplitButton" or "MenuItem" or "Hyperlink" => 2,
        "ListItem" or "TreeItem" or "DataItem" or "Menu" or "Document" => 3,
        _ => 4
    };

    internal static List<UiElementSummary> PrioritizeAndDeduplicateControls(IEnumerable<UiElementSummary> rawItems, int maxItems)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<UiElementSummary>();
        foreach (var item in rawItems)
        {
            int cxBucket = (item.Left + item.Width / 2) / 10;
            int cyBucket = (item.Top + item.Height / 2) / 10;
            var key = $"{item.ControlType}|{item.Name}|{cxBucket}|{cyBucket}";
            if (seen.Add(key))
                unique.Add(item);
        }

        // Preserve tab-strip visibility first, then interactive inputs/buttons, then list/page items (stable order within priority)
        return unique
            .Select((item, idx) => (Item: item, Priority: GetControlTypePriority(item.ControlType), Index: idx))
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Index)
            .Take(maxItems)
            .Select(x => x.Item)
            .ToList();
    }

    private static string ReadCompactStateTag(AutomationElement el, string ctrlType)
    {
        try
        {
            if (ctrlType is "TabItem" or "ListItem" or "RadioButton" &&
                el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) &&
                selObj is SelectionItemPattern sel && sel.Current.IsSelected)
                return "[selected]";

            if (ctrlType is "CheckBox" or "Button" &&
                el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) &&
                togObj is TogglePattern tog)
                return tog.Current.ToggleState switch
                {
                    ToggleState.On => "[checked]",
                    ToggleState.Off => "[unchecked]",
                    _ => ""
                };

            if (ctrlType is "ComboBox" or "MenuItem" &&
                el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) &&
                expObj is ExpandCollapsePattern exp)
                return exp.Current.ExpandCollapseState switch
                {
                    ExpandCollapseState.Expanded => "[expanded]",
                    ExpandCollapseState.Collapsed => "[collapsed]",
                    _ => ""
                };
        }
        catch { }
        return string.Empty;
    }

    public List<UiElementSummary> InspectForegroundWindowControls(int maxItems = 48, IntPtr? targetWindowOverride = null)
    {
        var hwnd = targetWindowOverride is { } ov && ov != IntPtr.Zero ? ov : GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return new List<UiElementSummary>();

        if (TryRunBoundedUia(hwnd, DefaultTreeTimeoutMs, () => InspectForegroundWindowControlsCore(hwnd, maxItems), out var bounded) &&
            bounded != null)
            return bounded;

        return new List<UiElementSummary>();
    }

    private List<UiElementSummary> InspectForegroundWindowControlsCore(IntPtr hwnd, int maxItems)
    {
        var rawResults = new List<UiElementSummary>();
        int scanCap = Math.Max(maxItems * 2, 80);
        try
        {
            if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd)) return rawResults;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cacheReq = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full,
                TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
            };
            cacheReq.Add(AutomationElement.NameProperty);
            cacheReq.Add(AutomationElement.AutomationIdProperty);
            cacheReq.Add(AutomationElement.ControlTypeProperty);
            cacheReq.Add(AutomationElement.BoundingRectangleProperty);
            cacheReq.Add(AutomationElement.IsOffscreenProperty);
            cacheReq.Add(AutomationElement.IsEnabledProperty);

            using (cacheReq.Activate())
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return rawResults;

                var rootRect = root.Cached.BoundingRectangle;
                double rootArea = (!rootRect.IsEmpty && rootRect.Width > 0 && rootRect.Height > 0)
                    ? rootRect.Width * rootRect.Height : 0;

                var queue = new Queue<(AutomationElement El, int Depth)>();
                queue.Enqueue((root, 0));
                int visited = 0;

                while (queue.Count > 0 && rawResults.Count < scanCap && visited < 550 && sw.ElapsedMilliseconds < 350)
                {
                    var (el, depth) = queue.Dequeue();
                    if (depth > 10) continue;
                    visited++;

                    try
                    {
                        var c = el.Cached;
                        var name = c.Name ?? string.Empty;
                        var autoId = c.AutomationId ?? string.Empty;
                        var ctrlType = c.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? string.Empty;
                        var rect = c.BoundingRectangle;
                        bool visible = !rect.IsEmpty && rect.Width > 2 && rect.Height > 2 && !c.IsOffscreen;

                        if (visible && (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(autoId)))
                        {
                            bool isGiantContainer = (ctrlType is "Window" or "Document") && rootArea > 0 && (rect.Width * rect.Height) > rootArea * 0.75;
                            if (!isGiantContainer &&
                                ctrlType is "Button" or "Edit" or "MenuItem" or "TabItem" or "ListItem" or "CheckBox" or "ComboBox" or
                                            "Hyperlink" or "Document" or "TreeItem" or "Slider" or "RadioButton" or "SplitButton" or "DataItem" or "Menu")
                            {
                                var stateTag = ReadCompactStateTag(el, ctrlType);
                                rawResults.Add(new UiElementSummary(
                                    name.Length > 54 ? name[..54] : name,
                                    autoId,
                                    ctrlType,
                                    (int)rect.Left,
                                    (int)rect.Top,
                                    (int)rect.Width,
                                    (int)rect.Height,
                                    c.IsEnabled,
                                    stateTag));
                            }
                        }

                        if (depth < 10 && sw.ElapsedMilliseconds < 350)
                        {
                            AutomationElementCollection? children = null;
                            try { children = el.FindAll(TreeScope.Children, System.Windows.Automation.Automation.ControlViewCondition); } catch { }
                            if (children != null)
                            {
                                int childCount = Math.Min(children.Count, 100);
                                for (int i = 0; i < childCount; i++)
                                {
                                    var child = children[i];
                                    if (child != null)
                                        queue.Enqueue((child, depth + 1));
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return PrioritizeAndDeduplicateControls(rawResults, maxItems);
    }

    public string FormatForegroundTreeForPrompt(int maxItems = 45, IntPtr? targetWindowOverride = null, ScreenSnapshot? snapshot = null)
    {
        var items = InspectForegroundWindowControls(maxItems, targetWindowOverride);
        if (items.Count == 0) return "(No accessible UIA controls exposed)";
        bool projectToImage = snapshot != null && !snapshot.IsRegionalCrop &&
                              snapshot.Width > 0 && snapshot.Height > 0 &&
                              snapshot.VirtualWidth > 0 && snapshot.VirtualHeight > 0;
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.Append($"[{item.ControlType}] \"{item.Name}\"");
            if (!string.IsNullOrEmpty(item.StateTag))
                sb.Append($" {item.StateTag}");
            if (!string.IsNullOrEmpty(item.AutomationId))
                sb.Append($" id={item.AutomationId}");
            int physCx = item.Left + item.Width / 2;
            int physCy = item.Top + item.Height / 2;
            if (projectToImage)
            {
                int imgCx = Math.Clamp((int)Math.Round((physCx - snapshot!.VirtualLeft) * (double)snapshot.Width / snapshot.VirtualWidth), 0, snapshot.Width - 1);
                int imgCy = Math.Clamp((int)Math.Round((physCy - snapshot.VirtualTop) * (double)snapshot.Height / snapshot.VirtualHeight), 0, snapshot.Height - 1);
                sb.AppendLine($" click=({imgCx},{imgCy})");
            }
            else
            {
                sb.AppendLine($" rect=({item.Left},{item.Top},{item.Width}x{item.Height})");
            }
        }
        return sb.ToString();
    }

    internal static bool CanApplyUiaAction(IntPtr expected, IntPtr foreground, long now, long expiresAt, CancellationToken ct)
        => expected != IntPtr.Zero && expected == foreground && now < expiresAt && !ct.IsCancellationRequested;

    private static void EnsureCurrentUiaTarget(IntPtr hwnd, long expiresAt, CancellationToken ct)
    {
        if (!CanApplyUiaAction(hwnd, GetForegroundWindow(), Environment.TickCount64, expiresAt, ct))
            throw new InvalidOperationException("The foreground changed or the action expired. Inspect the current view.");
    }

    public (bool Success, string Message) TryInvokeControl(string? targetName, string? automationId, string? controlType = null, IntPtr expectedWindow = default, CancellationToken ct = default)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || (expectedWindow != IntPtr.Zero && expectedWindow != hwnd) ||
            IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return (false, $"UIA unavailable or cooling down for foreground window.");

        long expiresAt = Environment.TickCount64 + DefaultActionTimeoutMs;
        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () => TryInvokeControlCore(hwnd, targetName, automationId, controlType, expiresAt, ct), out var res))
            return res;
        return (false, $"UIA invoke timed out after {DefaultActionTimeoutMs}ms (fallback to visual click).");
    }

    private (bool Success, string Message) TryInvokeControlCore(IntPtr hwnd, string? targetName, string? automationId, string? controlType, long expiresAt, CancellationToken ct)
    {
        var el = FindControlInWindow(hwnd, targetName, automationId, controlType);
        if (el == null)
            return (false, $"UIA control not found: name='{targetName}', id='{automationId}'");

        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern invoke)
            {
                EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                invoke.Invoke();
                return (true, $"UIA Invoke succeeded on '{targetName}'.");
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern toggle)
            {
                EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                toggle.Toggle();
                return (true, $"UIA Toggle succeeded on '{el.Current.Name}'.");
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
            {
                EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                sel.Select();
                return (true, $"UIA Select succeeded on '{el.Current.Name}'.");
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) && expObj is ExpandCollapsePattern exp)
            {
                EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                exp.Expand();
                return (true, $"UIA Expand succeeded on '{el.Current.Name}'.");
            }
            EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
            el.SetFocus();
            return (false, $"Control '{el.Current.Name}' focused but has no InvokePattern (fallback to visual click).");
        }
        catch (Exception ex)
        {
            return (false, $"UIA invoke error: {ex.Message}");
        }
    }

    public (bool Success, string Message) TrySetValue(string? targetName, string? automationId, string value, IntPtr expectedWindow = default, CancellationToken ct = default)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || (expectedWindow != IntPtr.Zero && expectedWindow != hwnd) ||
            IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return (false, "UIA unavailable or cooling down for foreground window.");

        long expiresAt = Environment.TickCount64 + DefaultActionTimeoutMs;
        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () => TrySetValueCore(hwnd, targetName, automationId, value, expiresAt, ct), out var res))
            return res;
        return (false, $"UIA SetValue timed out after {DefaultActionTimeoutMs}ms (fallback to SendInput typing).");
    }

    internal static bool HasEquivalentText(string actual, string requested)
        => string.Equals(actual, requested, StringComparison.Ordinal) ||
           string.Equals(actual.ReplaceLineEndings("\n"), requested.ReplaceLineEndings("\n"), StringComparison.Ordinal);

    private (bool Success, string Message) TrySetValueCore(IntPtr hwnd, string? targetName, string? automationId, string value, long expiresAt, CancellationToken ct)
    {
        var el = FindControlInWindow(hwnd, targetName, automationId, null);
        if (el == null)
            return (false, $"UIA input control not found: name='{targetName}', id='{automationId}'");

        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
            {
                EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                vp.SetValue(value);
                if (HasEquivalentText(vp.Current.Value, value))
                    return (true, $"UIA ValuePattern set on '{el.Current.Name}'.");

                // Some providers acknowledge SetValue before the accessibility value updates.
                // Read the same element again; never write a second time or move keyboard focus.
                for (int attempt = 0; attempt < 3 && GetForegroundWindow() == hwnd; attempt++)
                {
                    Thread.Sleep(30);
                    if (GetForegroundWindow() == hwnd && HasEquivalentText(vp.Current.Value, value))
                        return (true, $"UIA ValuePattern set on '{el.Current.Name}'.");
                }
                return (false, "The control did not confirm the value. Inspect the current input before retrying.");
            }
            EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
            el.SetFocus();
            return (false, "Control does not support writable ValuePattern (fallback to SendInput typing).");
        }
        catch (Exception ex)
        {
            return (false, $"UIA SetValue error: {ex.Message}");
        }
    }

    /// <summary>
    /// Single-pass bounded UIA lookup: invokes the control if it supports an action pattern, OR returns its exact
    /// physical center pixel for zero-error visual fallback without scanning the UIA tree twice.
    /// </summary>
    public (bool Invoked, bool FoundBounds, int CenterX, int CenterY, string Message) TryInvokeOrLocate(
        string? targetName,
        string? automationId,
        string? controlType = null,
        bool allowInvoke = true, IntPtr expectedWindow = default, CancellationToken ct = default)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero && UiaInFlightHwnds.ContainsKey(hwnd))
            return (false, false, 0, 0, "UIA outcome uncertain: another lookup is still in flight.");
        if (hwnd == IntPtr.Zero || (expectedWindow != IntPtr.Zero && expectedWindow != hwnd) ||
            IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return (false, false, 0, 0, "UIA unavailable or cooling down for foreground window.");

        long expiresAt = Environment.TickCount64 + DefaultActionTimeoutMs;
        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () => TryInvokeOrLocateCore(hwnd, targetName, automationId, controlType, allowInvoke, expiresAt, ct), out var res))
            return res;
        return (false, false, 0, 0, $"UIA outcome uncertain: lookup exceeded {DefaultActionTimeoutMs}ms or another lookup is in flight.");
    }

    private (bool Invoked, bool FoundBounds, int CenterX, int CenterY, string Message) TryInvokeOrLocateCore(
        IntPtr hwnd,
        string? targetName,
        string? automationId,
        string? controlType,
        bool allowInvoke, long expiresAt, CancellationToken ct)
    {
        var el = FindControlInWindow(hwnd, targetName, automationId, controlType);
        if (el == null)
            return (false, false, 0, 0, $"UIA control not found: name='{targetName}', id='{automationId}'");

        if (allowInvoke)
        {
            try
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern invoke)
                {
                    EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                    invoke.Invoke();
                    return (true, false, 0, 0, $"UIA Invoke succeeded on '{targetName ?? el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern toggle)
                {
                    EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                    toggle.Toggle();
                    return (true, false, 0, 0, $"UIA Toggle succeeded on '{el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
                {
                    EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                    sel.Select();
                    return (true, false, 0, 0, $"UIA Select succeeded on '{el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) && expObj is ExpandCollapsePattern exp)
                {
                    EnsureCurrentUiaTarget(hwnd, expiresAt, ct);
                    exp.Expand();
                    return (true, false, 0, 0, $"UIA Expand succeeded on '{el.Current.Name}'.");
                }
            }
            catch (Exception ex)
            {
                return (false, false, 0, 0, $"UIA outcome uncertain: {ex.Message}");
            }
        }

        try
        {
            var r = el.Current.BoundingRectangle;
            if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                return (false, true, (int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2), "Located UIA bounds.");
        }
        catch { }
        return (false, false, 0, 0, "Control located without valid bounds.");
    }

    public (bool Found, int CenterX, int CenterY) TryGetElementCenter(string? targetName, string? automationId)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return (false, 0, 0);

        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () =>
        {
            var el = FindControlInWindow(hwnd, targetName, automationId, null);
            if (el == null) return (false, 0, 0);
            try
            {
                var r = el.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) return (false, 0, 0);
                return (true, (int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
            }
            catch
            {
                return (false, 0, 0);
            }
        }, out var res))
            return res;
        return (false, 0, 0);
    }

    public (bool Success, string Message) FocusWindowByTitle(string titleContains)
    {
        IntPtr found = FindWindowHandleByTitle(titleContains);
        if (found == IntPtr.Zero)
            return (false, $"No visible window matching '{titleContains}'.");

        if (IsIconic(found)) ShowWindow(found, SW_RESTORE);
        return TryFocus(found) ? (true, $"Focused '{titleContains}'.") : (false, "Focus denied.");
    }

    public (bool Success, string Message) MaximizeWindow(string? titleContains = null)
    {
        IntPtr hwnd = string.IsNullOrWhiteSpace(titleContains)
            ? GetForegroundWindow()
            : FindWindowHandleByTitle(titleContains);
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd))
            return (false, "Target external window not found to maximize.");

        ShowWindow(hwnd, SW_MAXIMIZE);
        TryFocus(hwnd);
        return (true, "Window maximized.");
    }

    private static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    public (bool Success, string Message) MoveOrResizeWindow(string? titleContains, int? x, int? y, int? width, int? height)
    {
        IntPtr hwnd = string.IsNullOrWhiteSpace(titleContains)
            ? GetForegroundWindow()
            : FindWindowHandleByTitle(titleContains);
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd))
            return (false, "Target window not found.");

        if (!GetWindowRect(hwnd, out RECT rect))
            return (false, "Failed to read window rect.");

        int nx = x ?? rect.Left;
        int ny = y ?? rect.Top;
        int nw = width ?? (rect.Right - rect.Left);
        int nh = height ?? (rect.Bottom - rect.Top);
        bool ok = MoveWindow(hwnd, nx, ny, Math.Max(200, nw), Math.Max(150, nh), true);
        return (ok, ok ? $"Window moved/resized to ({nx},{ny},{nw}x{nh})." : "MoveWindow failed.");
    }

    /// <summary>
    /// Non-blocking UI-thread-safe foreground focus handoff: uses fast Win32 SetForegroundWindow +
    /// AttachThreadInput ONLY (zero Thread.Sleep, zero synchronous UIA COM IPC).
    /// </summary>
    public static bool TryFocusFastNoBlock(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || !IsWindowVisible(hwnd) || IsHungAppWindow(hwnd)) return false;
        if (GetForegroundWindow() == hwnd) return true;

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (!SetForegroundWindow(hwnd))
        {
            IntPtr fg = GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetThread = GetWindowThreadProcessId(hwnd, out _);
            uint curThread = GetCurrentThreadId();
            bool attachedFg = false, attachedTarget = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread && !IsHungAppWindow(fg))
                    attachedFg = AttachThreadInput(curThread, fgThread, true);
                if (targetThread != 0 && targetThread != curThread)
                    attachedTarget = AttachThreadInput(curThread, targetThread, true);

                BringWindowToTop(hwnd);
                ShowWindow(hwnd, SW_SHOW);
                SetForegroundWindow(hwnd);
            }
            catch { }
            finally
            {
                if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) AttachThreadInput(curThread, fgThread, false);
            }
        }
        return GetForegroundWindow() == hwnd;
    }

    public static bool TryFocus(IntPtr hwnd)
    {
        if (TryFocusFastNoBlock(hwnd)) return true;
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || !IsWindowVisible(hwnd) || IsHungAppWindow(hwnd)) return false;

        if (!IsUiaCoolingDown(hwnd))
        {
            TryRunBoundedUia(hwnd, 250, () =>
            {
                try
                {
                    var window = AutomationElement.FromHandle(hwnd);
                    if (window != null && window.Current.IsEnabled)
                    {
                        window.SetFocus();
                        return true;
                    }
                }
                catch { }
                return false;
            }, out _);
        }

        for (int i = 0; i < 6 && GetForegroundWindow() != hwnd; i++)
            Thread.Sleep(20);

        return GetForegroundWindow() == hwnd;
    }

    public string? ResolveControlName(DesktopAction action)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return null;

        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () =>
        {
            try { return FindControlInWindow(hwnd, action.TargetName, action.TargetAutomationId, action.TargetControlType)?.Current.Name; }
            catch { return null; }
        }, out var resolved))
            return resolved;
        return null;
    }

    public static string? ControlAt(int x, int y)
    {
        try
        {
            var ptWnd = WindowFromPoint(new POINT { X = x, Y = y });
            var rootWnd = ptWnd != IntPtr.Zero ? GetAncestor(ptWnd, GA_ROOT) : IntPtr.Zero;
            if (rootWnd != IntPtr.Zero && (IsHungAppWindow(rootWnd) || IsUiaCoolingDown(rootWnd)))
                return null;

            if (TryRunBoundedUia(rootWnd, DefaultControlAtTimeoutMs, () =>
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
                if (el == null || el.Current.ProcessId == Environment.ProcessId) return null;
                return el.Current.Name;
            }, out var name))
            {
                return name;
            }
            return null;
        }
        catch { return null; }
    }

    public static bool HasKeyboardFocus(string? name, string? id)
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || IsHungAppWindow(fg) || IsUiaCoolingDown(fg)) return false;
            if (TryRunBoundedUia(fg, DefaultControlAtTimeoutMs, () =>
            {
                var el = AutomationElement.FocusedElement;
                return el != null && el.Current.IsEnabled && !el.Current.IsPassword &&
                    el.Current.ProcessId != Environment.ProcessId &&
                    (!string.IsNullOrWhiteSpace(id) ? el.Current.AutomationId == id :
                        !string.IsNullOrWhiteSpace(name) && el.Current.Name == name);
            }, out bool focused))
                return focused;
            return false;
        }
        catch { return false; }
    }

    public static bool TryGetFocusedControlMetadata(out string name, out string automationId, out string controlType)
    {
        name = string.Empty;
        automationId = string.Empty;
        controlType = string.Empty;
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || IsHungAppWindow(fg) || IsUiaCoolingDown(fg)) return false;
            if (TryRunBoundedUia(fg, DefaultControlAtTimeoutMs, () =>
            {
                var el = AutomationElement.FocusedElement;
                if (el == null || el.Current.ProcessId == Environment.ProcessId)
                    return ((string?)null, (string?)null, (string?)null);
                string n = el.Current.Name ?? string.Empty;
                string aid = el.Current.AutomationId ?? string.Empty;
                string ct = el.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "", StringComparison.Ordinal) ?? string.Empty;
                return ((string?)n, (string?)aid, (string?)ct);
            }, out var meta) && meta.Item1 != null)
            {
                name = meta.Item1 ?? string.Empty;
                automationId = meta.Item2 ?? string.Empty;
                controlType = meta.Item3 ?? string.Empty;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    public (bool Success, string Message) CloseWindow(string? titleContains)
    {
        var hwnd = GetForegroundWindow();
        if (!string.IsNullOrWhiteSpace(titleContains))
        {
            var matches = MatchingWindows(titleContains);
            if (!matches.Contains(hwnd))
            {
                if (matches.Count != 1) return (false, "Window missing or ambiguous.");
                hwnd = matches[0];
            }
        }
        return CloseHandles([hwnd]);
    }

    internal static string[] ExpandAppMatchTokens(string raw)
    {
        var lower = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("not defter") || lower.Contains("notepad"))
            return new[] { "notepad", "not defteri" };
        if (lower.Contains("hesap makine") || lower is "calc" or "calculator")
            return new[] { "calculator", "calc", "hesap makinesi" };
        if (lower.Contains("vs code") || lower.Contains("vscode") || lower.Contains("visual studio code"))
            return new[] { "visual studio code", "code" };
        if (lower.Contains("dosya gezgin") || lower.Contains("file explorer") || lower.Contains("dosya klasör") || lower == "klasör")
            return new[] { "explorer", "dosya gezgini", "file explorer" };
        if (lower.Contains("görev yönetici") || lower.Contains("task manager"))
            return new[] { "taskmgr", "görev yöneticisi", "task manager" };
        if (lower.Contains("steam"))
            return new[] { "steam", "steamwebhelper" };
        if (lower.Contains("tarayıcı") || lower == "browser")
            return new[] { "brave", "chrome", "msedge", "firefox", "opera", "vivaldi", "google chrome", "microsoft edge" };
        if (lower.Contains("chrome") || lower.Contains("google"))
            return new[] { "chrome", "google chrome" };
        if (lower.Contains("brave"))
            return new[] { "brave", "brave browser" };
        if (lower.Contains("firefox"))
            return new[] { "firefox", "mozilla firefox" };
        if (lower.Contains("opera"))
            return new[] { "opera" };
        if (lower.Contains("vivaldi"))
            return new[] { "vivaldi" };
        if (lower.Contains("edge"))
            return new[] { "msedge", "microsoft edge" };
        if (lower.Contains("telegram"))
            return new[] { "telegram" };
        if (lower.Contains("discord"))
            return new[] { "discord" };
        if (lower.Contains("whatsapp"))
            return new[] { "whatsapp" };
        if (lower.Contains("spotify"))
            return new[] { "spotify" };
        if (lower.Contains("obsidian"))
            return new[] { "obsidian" };
        if (lower.Contains("winrar") || lower is "zip" or "arşiv")
            return new[] { "winrar", ".zip", ".rar" };
        if (lower.Contains("paint"))
            return new[] { "mspaint", "paint" };
        return new[] { lower };
    }

    private List<IntPtr> MatchingWindows(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return new();
        var names = ExpandAppMatchTokens(target);
        var matches = new List<IntPtr>();
        foreach (var (hwnd, title) in ListOpenWindows())
        {
            if (IsOwnProcessWindow(hwnd) || title == "Program Manager") continue;
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                if (names.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase) ||
                    title.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                    (process.ProcessName == "ApplicationFrameHost" && names.Contains(title, StringComparer.OrdinalIgnoreCase)))
                    matches.Add(hwnd);
            }
            catch { }
        }
        return matches;
    }

    public (bool Success, string Message) CloseAllWindowsMatching(string target) => CloseHandles(MatchingWindows(target));

    private static (bool Success, string Message) CloseHandles(List<IntPtr> handles)
    {
        if (handles.Count == 0) return (false, "No matching window.");
        var elevation = new Security.ElevationService();
        foreach (var hwnd in handles)
        {
            if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || hwnd == GetShellWindow() ||
                hwnd == GetDesktopWindow() || hwnd == GetTaskmanWindowSafe() ||
                elevation.IsSecureDesktopActive() || elevation.IsWindowElevatedBeyondCurrentProcess(hwnd) ||
                !PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                return (false, "Blocked or rejected window close.");
        }
        bool AllClosed() => handles.All(h => !IsWindow(h) || !IsWindowVisible(h));
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!AllClosed() && deadline.ElapsedMilliseconds < 1100)
            Thread.Sleep(25);
        bool closed = AllClosed();
        return (closed, closed ? $"Closed {handles.Count} window(s)." : "Window still open. Check for unsaved changes.");
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? title);
    private static IntPtr GetTaskmanWindowSafe() => FindWindow("Shell_TrayWnd", null);

    public List<(IntPtr Handle, string Title)> ListOpenWindows()
    {
        var list = new List<(IntPtr, string)>();
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd))
            {
                var sb = new StringBuilder(256);
                _ = GetWindowText(hwnd, sb, sb.Capacity);
                var t = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(t))
                    list.Add((hwnd, t));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private AutomationElement? FindControlInWindow(IntPtr hwnd, string? targetName, string? automationId, string? controlType)
    {
        try
        {
            if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd)) return null;

            bool byId = !string.IsNullOrWhiteSpace(automationId);
            if (!byId && string.IsNullOrWhiteSpace(targetName)) return null;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cacheReq = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full,
                TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
            };
            cacheReq.Add(AutomationElement.NameProperty);
            cacheReq.Add(AutomationElement.AutomationIdProperty);
            cacheReq.Add(AutomationElement.ControlTypeProperty);
            cacheReq.Add(AutomationElement.IsEnabledProperty);
            cacheReq.Add(AutomationElement.IsOffscreenProperty);
            cacheReq.Add(AutomationElement.IsPasswordProperty);

            AutomationElement? found = null;
            using (cacheReq.Activate())
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return null;

                var queue = new Queue<(AutomationElement El, int Depth)>();
                queue.Enqueue((root, 0));
                int visited = 0;

                while (queue.Count > 0 && visited < 900 && sw.ElapsedMilliseconds < 350)
                {
                    var (el, depth) = queue.Dequeue();
                    visited++;
                    try
                    {
                        var c = el.Cached;
                        bool idMatch = byId && string.Equals(c.AutomationId, automationId, StringComparison.Ordinal);
                        bool nameMatch = !byId && string.Equals(c.Name, targetName, StringComparison.Ordinal);
                        if (idMatch || nameMatch)
                        {
                            bool valid = c.IsEnabled && !c.IsOffscreen && !c.IsPassword &&
                                (string.IsNullOrWhiteSpace(controlType) ||
                                 (c.ControlType?.ProgrammaticName?.EndsWith("." + controlType, StringComparison.OrdinalIgnoreCase) ?? false)) &&
                                (!byId || string.IsNullOrWhiteSpace(targetName) || string.Equals(c.Name, targetName, StringComparison.Ordinal));
                            if (valid)
                            {
                                if (found != null) return null; // Ambiguous match -> fail fast!
                                found = el;
                            }
                        }

                        if (depth < 14 && sw.ElapsedMilliseconds < 350)
                        {
                            AutomationElementCollection? children = null;
                            try { children = el.FindAll(TreeScope.Children, System.Windows.Automation.Automation.ControlViewCondition); } catch { }
                            if (children != null)
                            {
                                int childCap = Math.Min(children.Count, 100);
                                for (int i = 0; i < childCap; i++)
                                {
                                    var ch = children[i];
                                    if (ch != null) queue.Enqueue((ch, depth + 1));
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            return found;
        }
        catch { }
        return null;
    }

    public string FormatOpenWindowsForPrompt(int maxWindows = 10)
    {
        var items = new List<string>();
        foreach (var (hwnd, title) in ListOpenWindows())
        {
            if (IsOwnProcessWindow(hwnd) || string.IsNullOrWhiteSpace(title) ||
                title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)) continue;
            string proc = string.Empty;
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                proc = p.ProcessName;
            }
            catch { }
            if (Vision.ScreenCaptureEngine.IsSystemShellWindow(hwnd, title, proc)) continue;
            string shortTitle = title.Length > 48 ? title[..48] + "…" : title;
            items.Add(string.IsNullOrEmpty(proc) ? $"\"{shortTitle}\"" : $"\"{shortTitle}\" [{proc}]");
            if (items.Count >= maxWindows) break;
        }
        return items.Count == 0 ? "(none)" : string.Join(" | ", items);
    }

    public bool TryFocusRunningAppWindow(string appNameOrAlias, out string focusedTitle)
    {
        focusedTitle = string.Empty;
        var hwnd = FindWindowHandleByTitle(appNameOrAlias);
        if (hwnd == IntPtr.Zero) return false;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (!TryFocus(hwnd)) return false;
        var sb = new StringBuilder(256);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        focusedTitle = sb.ToString();
        return true;
    }

    public static bool IsWindowStillVisible(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindowVisible(hwnd);

    public static bool IsBrowserProcess(string? procName)
    {
        var p = (procName ?? string.Empty).Trim().ToLowerInvariant();
        if (p.EndsWith(".exe", StringComparison.Ordinal)) p = p[..^4];
        return p is "chrome" or "brave" or "msedge" or "firefox" or "opera" or "vivaldi" or "arc";
    }

    public static bool TryGetWindowBounds(IntPtr hwnd, out int left, out int top, out int width, out int height)
    {
        left = top = width = height = 0;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT r)) return false;
        left = r.Left;
        top = r.Top;
        width = Math.Max(0, r.Right - r.Left);
        height = Math.Max(0, r.Bottom - r.Top);
        return width > 0 && height > 0;
    }

    internal static bool IsTopBrowserTabStripRect(int tabTop, int tabHeight, int windowTop, double dpiScale = 1.0)
    {
        double scale = Math.Clamp(dpiScale, 1.0, 3.0);
        int relTop = tabTop - windowTop;
        int maxTop = (int)Math.Round(86 * scale);
        int maxHeight = (int)Math.Round(68 * scale);
        // Real browser tab strip sits at the very top of the browser window (DPI-scaled),
        // strictly ABOVE the address bar & webpage DOM content (excludes in-page "İngilizce"/"Türkçe"/"Desktop"/"Mobile" tabs!).
        return relTop >= -12 && relTop <= maxTop && tabHeight >= 10 && tabHeight <= maxHeight;
    }

    /// <summary>
    /// Fast, chrome-only, Document-pruned browser TabItem collector (avoids walking 5,000-node webpage DOMs!).
    /// Runs bounded BFS with CacheRequest (~5-15ms even on Gmail/Discord/Docs).
    /// </summary>
    private static List<AutomationElement> CollectChromeBrowserTabElements(IntPtr hwnd, bool hasWinBounds, int winTop, double dpiScale)
    {
        var results = new List<AutomationElement>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cacheReq = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            AutomationElementMode = AutomationElementMode.Full,
            TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
        };
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);

        using (cacheReq.Activate())
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return results;

            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;

            while (queue.Count > 0 && visited < 320 && sw.ElapsedMilliseconds < 250)
            {
                var (el, depth) = queue.Dequeue();
                visited++;
                try
                {
                    var c = el.Cached;
                    var ct = c.ControlType;
                    // CRITICAL: Never descend into webpage Document subtrees!
                    if (ct == ControlType.Document)
                        continue;

                    if (ct == ControlType.TabItem)
                    {
                        var rect = c.BoundingRectangle;
                        if (!rect.IsEmpty && rect.Width >= 12 && rect.Height >= 10 && !c.IsOffscreen &&
                            (!hasWinBounds || IsTopBrowserTabStripRect((int)rect.Top, (int)rect.Height, winTop, dpiScale)))
                        {
                            results.Add(el);
                        }
                        continue;
                    }

                    if (ct == ControlType.Tab)
                    {
                        var tabStripRect = c.BoundingRectangle;
                        if (!hasWinBounds || tabStripRect.IsEmpty ||
                            tabStripRect.Top - winTop <= (int)Math.Round(120 * Math.Clamp(dpiScale, 1.0, 3.0)))
                        {
                            // Scoped Subtree fetch on ONLY the tiny top Tab strip container -> 1 COM call for all tabs + close buttons!
                            var stripReq = new CacheRequest
                            {
                                TreeScope = TreeScope.Subtree,
                                AutomationElementMode = AutomationElementMode.Full,
                                TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
                            };
                            stripReq.Add(AutomationElement.ControlTypeProperty);
                            stripReq.Add(AutomationElement.NameProperty);
                            stripReq.Add(AutomationElement.BoundingRectangleProperty);
                            stripReq.Add(AutomationElement.IsOffscreenProperty);
                            stripReq.Add(SelectionItemPattern.Pattern);
                            stripReq.Add(SelectionItemPattern.IsSelectedProperty);
                            using (stripReq.Activate())
                            {
                                var tabCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
                                foreach (AutomationElement tEl in el.FindAll(TreeScope.Descendants, tabCond))
                                {
                                    var tRect = tEl.Cached.BoundingRectangle;
                                    if (!tRect.IsEmpty && tRect.Width >= 12 && tRect.Height >= 10 && !tEl.Cached.IsOffscreen &&
                                        (!hasWinBounds || IsTopBrowserTabStripRect((int)tRect.Top, (int)tRect.Height, winTop, dpiScale)))
                                        results.Add(tEl);
                                }
                            }
                            if (results.Count > 0)
                                return results;
                        }
                        continue;
                    }

                    if (depth < 10 && sw.ElapsedMilliseconds < 250)
                    {
                        AutomationElementCollection? children = null;
                        try { children = el.FindAll(TreeScope.Children, System.Windows.Automation.Automation.ControlViewCondition); } catch { }
                        if (children != null)
                        {
                            int cap = Math.Min(children.Count, 48);
                            for (int i = 0; i < cap; i++)
                            {
                                var ch = children[i];
                                if (ch != null) queue.Enqueue((ch, depth + 1));
                            }
                        }
                    }
                }
                catch { }
            }
        }
        return results;
    }

    private static double GetWindowDpiScale(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? Math.Clamp(dpi / 96.0, 1.0, 3.0) : 1.0;
        }
        catch { return 1.0; }
    }

    /// <summary>
    /// Enumerates ALL visible TOP-STRIP browser tabs (TabItem) in the target browser window via UIA,
    /// pruning webpage Document DOMs so enumeration completes in ~5-15ms without freezing on heavy pages.
    /// Ordered left-to-right by screen X so closing right-to-left never shifts remaining tab coordinates!
    /// </summary>
    public List<BrowserTabInfo> EnumerateBrowserTabs(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd))
            return new List<BrowserTabInfo>();

        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () => EnumerateBrowserTabsCore(hwnd), out var bounded) &&
            bounded != null)
            return bounded;
        return new List<BrowserTabInfo>();
    }

    private List<BrowserTabInfo> EnumerateBrowserTabsCore(IntPtr hwnd)
    {
        var tabs = new List<BrowserTabInfo>();
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd)) return tabs;
        try
        {
            bool hasWinBounds = TryGetWindowBounds(hwnd, out _, out int winTop, out _, out _);
            double dpiScale = GetWindowDpiScale(hwnd);
            var rawTabs = CollectChromeBrowserTabElements(hwnd, hasWinBounds, winTop, dpiScale);
            var collected = new List<(string Title, bool Selected, int L, int T, int W, int H, int? Cx, int? Cy)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (AutomationElement el in rawTabs)
            {
                try
                {
                    var cur = el.Cached;
                    var rect = cur.BoundingRectangle;
                    var name = (cur.Name ?? string.Empty).Trim();
                    if (name.Length == 0) continue;

                    string key = $"{name}|{(int)rect.Left / 12}|{(int)rect.Top / 12}";
                    if (!seen.Add(key)) continue;

                    bool selected = false;
                    if (el.TryGetCachedPattern(SelectionItemPattern.Pattern, out object cSelObj) && cSelObj is SelectionItemPattern cSel)
                        selected = cSel.Cached.IsSelected;
                    else if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
                        selected = sel.Current.IsSelected;

                    int? closeX = null, closeY = null;
                    try
                    {
                        AutomationElementCollection? children = null;
                        try { children = el.CachedChildren; } catch { }
                        if (children != null && children.Count > 0)
                        {
                            for (int i = 0; i < children.Count; i++)
                            {
                                var childBtn = children[i];
                                if (childBtn == null || childBtn.Cached.ControlType != ControlType.Button) continue;
                                var bName = (childBtn.Cached.Name ?? string.Empty).Trim();
                                var bRect = childBtn.Cached.BoundingRectangle;
                                if (!bRect.IsEmpty && bRect.Width > 4 && bRect.Height > 4 &&
                                    (bName.Contains("Kapat", StringComparison.OrdinalIgnoreCase) ||
                                     bName.Contains("Close", StringComparison.OrdinalIgnoreCase) ||
                                     bName.Equals("×", StringComparison.Ordinal)))
                                {
                                    closeX = (int)Math.Round(bRect.Left + bRect.Width / 2.0);
                                    closeY = (int)Math.Round(bRect.Top + bRect.Height / 2.0);
                                    break;
                                }
                            }
                        }
                    }
                    catch { }

                    collected.Add((name, selected, (int)rect.Left, (int)rect.Top, (int)rect.Width, (int)rect.Height, closeX, closeY));
                }
                catch { }
            }

            int idx = 1;
            foreach (var t in collected.OrderBy(x => x.T / 20).ThenBy(x => x.L))
                tabs.Add(new BrowserTabInfo(idx++, t.Title, t.Selected, t.L, t.T, t.W, t.H, t.Cx, t.Cy));
        }
        catch { }
        return tabs;
    }

    public bool TrySelectBrowserTabByTitle(IntPtr hwnd, string query, out string matchedTitle)
    {
        matchedTitle = string.Empty;
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || IsUiaCoolingDown(hwnd) || string.IsNullOrWhiteSpace(query))
            return false;

        if (TryRunBoundedUia(hwnd, DefaultActionTimeoutMs, () =>
        {
            bool ok = TrySelectBrowserTabByTitleCore(hwnd, query, out var title);
            return (ok, title);
        }, out var res) && res.ok)
        {
            matchedTitle = res.title;
            return true;
        }
        return false;
    }

    private bool TrySelectBrowserTabByTitleCore(IntPtr hwnd, string query, out string matchedTitle)
    {
        matchedTitle = string.Empty;
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || IsHungAppWindow(hwnd) || string.IsNullOrWhiteSpace(query)) return false;
        try
        {
            bool hasWinBounds = TryGetWindowBounds(hwnd, out _, out int winTop, out _, out _);
            double dpiScale = GetWindowDpiScale(hwnd);
            var rawTabs = CollectChromeBrowserTabElements(hwnd, hasWinBounds, winTop, dpiScale);
            foreach (AutomationElement el in rawTabs)
            {
                try
                {
                    var name = (el.Cached.Name ?? string.Empty).Trim();
                    if (name.Length == 0) continue;
                    if (!DoesBrowserTabMatchQuery(name, query)) continue;
                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
                    {
                        sel.Select();
                        matchedTitle = name;
                        return true;
                    }
                    if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern inv)
                    {
                        inv.Invoke();
                        matchedTitle = name;
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Normalizes Turkish/English tab names & voice STT strings for resilient deterministic matching:
    /// folds Turkish diacritics/I-ı, strips punctuation, and allows compact matching (e.g., "Kanal D" <-> "kanalda",
    /// "Daha 17 - YouTube" <-> "daha 17, 31. bölüm").
    /// </summary>
    internal static string NormalizeTabMatchText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            char mapped = ch switch
            {
                'İ' or 'I' or 'ı' => 'i',
                'Ç' or 'ç' => 'c',
                'Ğ' or 'ğ' => 'g',
                'Ö' or 'ö' => 'o',
                'Ş' or 'ş' => 's',
                'Ü' or 'ü' => 'u',
                _ => char.ToLowerInvariant(ch)
            };
            sb.Append(char.IsLetterOrDigit(mapped) ? mapped : ' ');
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static readonly HashSet<string> TabStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "sekme", "sekmesi", "sekmesini", "sekmeleri", "tab", "sayfa", "sayfasi", "haric", "disinda",
        "ve", "ile", "son", "bolum", "bolumu", "video", "videosu", "sitesi", "site", "pencere", "brave", "chrome", "edge"
    };

    private static string StripTurkishLocativeOrCaseSuffix(string compact)
    {
        if (compact.Length < 5) return compact;
        foreach (var suffix in new[] { "daki", "deki", "taki", "teki", "dan", "den", "tan", "ten", "da", "de", "ta", "te", "yi", "yu", "ya", "ye", "ni", "nu", "na", "ne" })
        {
            if (compact.EndsWith(suffix, StringComparison.Ordinal) && compact.Length - suffix.Length >= 4)
                return compact[..^suffix.Length];
        }
        return compact;
    }

    internal static bool DoesBrowserTabMatchQuery(string tabTitle, string query)
    {
        var normTitle = NormalizeTabMatchText(tabTitle);
        var normQuery = NormalizeTabMatchText(query);
        if (normTitle.Length == 0 || normQuery.Length == 0) return false;

        var tTokens = normTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !TabStopWords.Contains(t))
            .ToList();

        // Short 1-2 char queries (e.g. "X" for X/Twitter) MUST match as a whole word token, never as a substring inside "Excel"/"Firefox"!
        if (normQuery.Length <= 2)
            return tTokens.Any(t => t.Equals(normQuery, StringComparison.Ordinal));

        // 1. Direct normalized substring match
        if (normTitle.Contains(normQuery, StringComparison.Ordinal) ||
            (normTitle.Length >= 4 && normQuery.Contains(normTitle, StringComparison.Ordinal)))
            return true;

        // 2. Space-stripped compact match + Turkish STT suffix tolerance (e.g. "Kanal D" -> "kanald" matches STT "kanalda"!)
        var compactTitle = normTitle.Replace(" ", "");
        var compactQuery = normQuery.Replace(" ", "");
        var strippedQuery = StripTurkishLocativeOrCaseSuffix(compactQuery);
        if (compactQuery.Length >= 4 &&
            (compactTitle.Contains(compactQuery, StringComparison.Ordinal) ||
             (strippedQuery.Length >= 4 && compactTitle.Contains(strippedQuery, StringComparison.Ordinal))))
            return true;

        // 3. Significant token overlap for longer spoken titles (e.g., query "daha 17 31 bolum" matching "Daha 17 - YouTube")
        var qTokens = normQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => (t.Length >= 2 || char.IsDigit(t[0])) && !TabStopWords.Contains(t))
            .Distinct()
            .ToList();
        var filteredTTokens = tTokens.Where(t => t.Length >= 2 || char.IsDigit(t[0])).ToList();
        if (qTokens.Count == 0 || filteredTTokens.Count == 0) return false;

        int matchedCount = 0;
        bool hasAlphaMatch = false;
        foreach (var qt in qTokens)
        {
            string qtStripped = StripTurkishLocativeOrCaseSuffix(qt);
            bool hit = filteredTTokens.Any(tt =>
                tt.Equals(qt, StringComparison.Ordinal) ||
                tt.Equals(qtStripped, StringComparison.Ordinal) ||
                (qt.Length >= 4 && tt.StartsWith(qt, StringComparison.Ordinal)) ||
                (qtStripped.Length >= 4 && tt.StartsWith(qtStripped, StringComparison.Ordinal)));
            if (hit)
            {
                matchedCount++;
                if (qt.Any(char.IsLetter)) hasAlphaMatch = true;
            }
        }

        // Require at least 1 alphabetic anchor AND either >=2 matching tokens or >=50% of query tokens
        if (hasAlphaMatch && (matchedCount >= 2 || (qTokens.Count <= 2 && matchedCount == qTokens.Count)))
            return true;

        return false;
    }

    /// <summary>
    /// Deterministically computes which browser tabs to keep and which to close (ordered right-to-left).
    /// SAFETY GUARANTEE:
    /// - EVERY requested keep query MUST match at least one open tab; otherwise aborts with 0 tabs closed!
    /// - NEVER returns a plan that closes ALL open tabs!
    /// </summary>
    internal static (bool SafeToExecute, List<BrowserTabInfo> TabsToKeep, List<BrowserTabInfo> TabsToCloseRightToLeft, List<string> UnmatchedQueries, string Reason) PlanKeepOnlyTabs(
        IReadOnlyList<BrowserTabInfo> openTabs,
        IReadOnlyList<string> keepQueries)
    {
        var cleanQueries = (keepQueries ?? Array.Empty<string>())
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (openTabs == null || openTabs.Count == 0)
            return (false, new(), new(), cleanQueries, "No visible browser tabs detected via UIA.");
        if (cleanQueries.Count == 0)
            return (false, new(), new(), new(), "keep_tabs list is empty; refusing to close tabs without explicit keep targets.");

        var keptIndices = new HashSet<int>();
        var unmatched = new List<string>();
        foreach (var q in cleanQueries)
        {
            var hits = openTabs.Where(t => DoesBrowserTabMatchQuery(t.Title, q)).ToList();
            if (hits.Count == 0)
                unmatched.Add(q);
            else
                foreach (var h in hits) keptIndices.Add(h.Index);
        }

        if (unmatched.Count > 0)
        {
            var tabList = string.Join(" | ", openTabs.Select(t => $"[{t.Index}] \"{t.Title}\"{(t.IsSelected ? " [selected]" : "")}"));
            return (false, new(), new(), unmatched,
                $"Safety abort (0 tabs closed): requested keep target(s) not found among open tabs: {string.Join(", ", unmatched)}. Open tabs: {tabList}");
        }

        var toKeep = openTabs.Where(t => keptIndices.Contains(t.Index)).ToList();
        var toClose = openTabs
            .Where(t => !keptIndices.Contains(t.Index))
            .OrderByDescending(t => t.CenterX)
            .ToList();

        if (toKeep.Count == 0 || toClose.Count == openTabs.Count)
            return (false, toKeep, new(), new(), "Safety abort: refusing to close every open browser tab.");

        return (true, toKeep, toClose, new(),
            $"Verified keep ({toKeep.Count}): {string.Join(", ", toKeep.Select(t => $"\"{t.Title}\""))}; closing ({toClose.Count}) right-to-left.");
    }

    internal static (bool SafeToExecute, List<BrowserTabInfo> TabsToCloseRightToLeft, string Reason) PlanCloseMatchingTabs(
        IReadOnlyList<BrowserTabInfo> openTabs,
        IReadOnlyList<string> targetQueries)
    {
        var cleanQueries = (targetQueries ?? Array.Empty<string>())
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (openTabs == null || openTabs.Count == 0)
            return (false, new(), "No visible browser tabs detected via UIA.");
        if (cleanQueries.Count == 0)
            return (false, new(), "target_tabs list is empty.");

        var toClose = openTabs
            .Where(t => cleanQueries.Any(q => DoesBrowserTabMatchQuery(t.Title, q)))
            .OrderByDescending(t => t.CenterX)
            .ToList();

        if (toClose.Count == 0)
        {
            var tabList = string.Join(" | ", openTabs.Select(t => $"[{t.Index}] \"{t.Title}\""));
            return (false, new(), $"No open tab matched {string.Join(", ", cleanQueries)}. Open tabs: {tabList}");
        }

        return (true, toClose, $"Matched {toClose.Count} tab(s) to close right-to-left.");
    }

    internal static (string Query, string? ProcHint) NormalizeWindowQuery(string titleContains)
    {
        var raw = (titleContains ?? string.Empty).Trim();
        string? explicitProcHint = null;
        var bracketMatch = System.Text.RegularExpressions.Regex.Match(raw, @"^(.*?)\s*\[([^\[\]]+)\]$");
        if (bracketMatch.Success)
        {
            raw = bracketMatch.Groups[1].Value.Trim();
            explicitProcHint = bracketMatch.Groups[2].Value.Trim();
        }
        var query = raw.Trim('"', '\'').TrimEnd('…', '.').Trim();
        if (string.IsNullOrWhiteSpace(query) && !string.IsNullOrWhiteSpace(explicitProcHint))
            query = explicitProcHint;
        return (query, explicitProcHint);
    }

    internal static string? InferAppHintFromWindowTitle(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            query,
            @"(?i)(?:\s[-—–]\s|\|)\s*(brave|google chrome|chrome|microsoft edge|edge|mozilla firefox|firefox|opera|vivaldi|visual studio code|notepad\+?\+?|not defteri|word|excel|powerpoint|obsidian|discord|slack|telegram|whatsapp|spotify)\s*$");
        if (!m.Success) return null;
        return m.Groups[1].Value.Trim().ToLowerInvariant() switch
        {
            "google chrome" or "chrome" => "chrome",
            "brave" => "brave",
            "microsoft edge" or "edge" => "msedge",
            "mozilla firefox" or "firefox" => "firefox",
            "opera" => "opera",
            "vivaldi" => "vivaldi",
            "visual studio code" => "code",
            "notepad" or "not defteri" => "notepad",
            "notepad++" => "notepad++",
            "word" => "winword",
            "excel" => "excel",
            "powerpoint" => "powerpnt",
            var other => other
        };
    }

    internal static string[] ExtractCompoundTitleSegments(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<string>();
        var parts = query.Split(new[] { " | ", " — ", " – ", " - " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length <= 1) return Array.Empty<string>();
        // Prefer secondary/trailing brand or site segments (e.g. "QA Playground" in "Switch Windows | QA Playground")
        return parts.Skip(1)
            .Select(p => p.TrimEnd('…', '.').Trim())
            .Where(p => p.Length >= 5)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private IntPtr FindWindowHandleByTitle(string titleContains)
    {
        if (string.IsNullOrWhiteSpace(titleContains)) return IntPtr.Zero;
        var (query, explicitProcHint) = NormalizeWindowQuery(titleContains);
        if (string.IsNullOrWhiteSpace(query)) return IntPtr.Zero;

        var tokens = ExpandAppMatchTokens(query);
        if (!string.IsNullOrWhiteSpace(explicitProcHint))
            tokens = tokens.Concat(ExpandAppMatchTokens(explicitProcHint)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var secondarySegments = ExtractCompoundTitleSegments(query);
        var inferredProc = explicitProcHint ?? InferAppHintFromWindowTitle(query);
        var inferredProcTokens = !string.IsNullOrWhiteSpace(inferredProc) ? ExpandAppMatchTokens(inferredProc) : Array.Empty<string>();

        // EnumWindows iterates in top-to-bottom Z-order, so the first matching non-shell window is the most recently used!
        IntPtr bestTitleMatch = IntPtr.Zero;
        IntPtr bestProcessMatch = IntPtr.Zero;
        IntPtr bestSegmentMatch = IntPtr.Zero;
        IntPtr bestInferredProcMatch = IntPtr.Zero;

        foreach (var (hwnd, title) in ListOpenWindows())
        {
            if (IsOwnProcessWindow(hwnd) || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)) continue;
            string proc = string.Empty;
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                proc = p.ProcessName;
            }
            catch { }
            if (Vision.ScreenCaptureEngine.IsSystemShellWindow(hwnd, title, proc)) continue;

            if (title.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                (query.Length >= 8 && title.StartsWith(query, StringComparison.OrdinalIgnoreCase)))
                return hwnd;

            if (bestTitleMatch == IntPtr.Zero &&
                (title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 tokens.Any(t => t.Length >= 3 && title.Contains(t, StringComparison.OrdinalIgnoreCase))))
            {
                bestTitleMatch = hwnd;
            }

            if (bestProcessMatch == IntPtr.Zero && !string.IsNullOrEmpty(proc) &&
                tokens.Any(t => proc.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                                (proc.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                                 title.Contains(t, StringComparison.OrdinalIgnoreCase))))
            {
                bestProcessMatch = hwnd;
            }

            if (bestSegmentMatch == IntPtr.Zero && secondarySegments.Length > 0 &&
                secondarySegments.Any(seg => title.Contains(seg, StringComparison.OrdinalIgnoreCase)))
            {
                bestSegmentMatch = hwnd;
            }

            if (bestInferredProcMatch == IntPtr.Zero && !string.IsNullOrEmpty(proc) && inferredProcTokens.Length > 0 &&
                inferredProcTokens.Any(t => proc.Equals(t, StringComparison.OrdinalIgnoreCase)))
            {
                bestInferredProcMatch = hwnd;
            }
        }

        if (bestTitleMatch != IntPtr.Zero) return bestTitleMatch;
        if (bestProcessMatch != IntPtr.Zero) return bestProcessMatch;
        if (bestSegmentMatch != IntPtr.Zero) return bestSegmentMatch;
        return bestInferredProcMatch;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    private const int SW_MAXIMIZE = 3;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const uint WM_CLOSE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }
    private const uint GA_ROOT = 2;

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

}
