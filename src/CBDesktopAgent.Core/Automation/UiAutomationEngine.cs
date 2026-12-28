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

/// <summary>
/// Tier-1 Windows UI Automation engine.
/// Directly reads accessibility trees and invokes controls / sets values / manages windows
/// without requiring physical cursor movement whenever UIA is supported.
/// </summary>
public sealed class UiAutomationEngine
{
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
        var rawResults = new List<UiElementSummary>();
        int scanCap = Math.Max(maxItems * 2, 80);
        try
        {
            var hwnd = targetWindowOverride is { } ov && ov != IntPtr.Zero ? ov : GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return rawResults;

            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return rawResults;

            var rootRect = root.Current.BoundingRectangle;
            double rootArea = (!rootRect.IsEmpty && rootRect.Width > 0 && rootRect.Height > 0)
                ? rootRect.Width * rootRect.Height : 0;

            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));

            while (queue.Count > 0 && rawResults.Count < scanCap)
            {
                var (el, depth) = queue.Dequeue();
                if (depth > 7) continue;

                try
                {
                    var name = el.Current.Name ?? string.Empty;
                    var autoId = el.Current.AutomationId ?? string.Empty;
                    var ctrlType = el.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? string.Empty;
                    var rect = el.Current.BoundingRectangle;
                    bool visible = !rect.IsEmpty && rect.Width > 2 && rect.Height > 2 && !el.Current.IsOffscreen;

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
                                el.Current.IsEnabled,
                                stateTag));
                        }
                    }

                    var child = walker.GetFirstChild(el);
                    int childCount = 0;
                    while (child != null && childCount < 50)
                    {
                        queue.Enqueue((child, depth + 1));
                        child = walker.GetNextSibling(child);
                        childCount++;
                    }
                }
                catch { }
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

    public (bool Success, string Message) TryInvokeControl(string? targetName, string? automationId, string? controlType = null)
    {
        var el = FindControlInForeground(targetName, automationId, controlType);
        if (el == null)
            return (false, $"UIA control not found: name='{targetName}', id='{automationId}'");

        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern invoke)
            {
                invoke.Invoke();
                return (true, $"UIA Invoke succeeded on '{targetName}'.");
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern toggle)
            {
                toggle.Toggle();
                return (true, $"UIA Toggle succeeded on '{el.Current.Name}'.");
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
            {
                sel.Select();
                return (true, $"UIA Select succeeded on '{el.Current.Name}'.");
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) && expObj is ExpandCollapsePattern exp)
            {
                exp.Expand();
                return (true, $"UIA Expand succeeded on '{el.Current.Name}'.");
            }
            el.SetFocus();
            return (false, $"Control '{el.Current.Name}' focused but has no InvokePattern (fallback to visual click).");
        }
        catch (Exception ex)
        {
            return (false, $"UIA invoke error: {ex.Message}");
        }
    }

    public (bool Success, string Message) TrySetValue(string? targetName, string? automationId, string value)
    {
        var el = FindControlInForeground(targetName, automationId, null);
        if (el == null)
            return (false, $"UIA input control not found: name='{targetName}', id='{automationId}'");

        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
            {
                vp.SetValue(value);
                if (vp.Current.Value != value) return (false, "Value was not confirmed.");
                return (true, $"UIA ValuePattern set on '{el.Current.Name}'.");
            }
            el.SetFocus();
            return (false, "Control does not support writable ValuePattern (fallback to SendInput typing).");
        }
        catch (Exception ex)
        {
            return (false, $"UIA SetValue error: {ex.Message}");
        }
    }

    /// <summary>
    /// Single-pass UIA lookup: invokes the control if it supports an action pattern, OR returns its exact
    /// physical center pixel for zero-error visual fallback without scanning the UIA tree twice.
    /// </summary>
    public (bool Invoked, bool FoundBounds, int CenterX, int CenterY, string Message) TryInvokeOrLocate(
        string? targetName,
        string? automationId,
        string? controlType = null,
        bool allowInvoke = true)
    {
        var el = FindControlInForeground(targetName, automationId, controlType);
        if (el == null)
            return (false, false, 0, 0, $"UIA control not found: name='{targetName}', id='{automationId}'");

        if (allowInvoke)
        {
            try
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern invoke)
                {
                    invoke.Invoke();
                    return (true, false, 0, 0, $"UIA Invoke succeeded on '{targetName ?? el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern toggle)
                {
                    toggle.Toggle();
                    return (true, false, 0, 0, $"UIA Toggle succeeded on '{el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
                {
                    sel.Select();
                    return (true, false, 0, 0, $"UIA Select succeeded on '{el.Current.Name}'.");
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) && expObj is ExpandCollapsePattern exp)
                {
                    exp.Expand();
                    return (true, false, 0, 0, $"UIA Expand succeeded on '{el.Current.Name}'.");
                }
            }
            catch { }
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
        var el = FindControlInForeground(targetName, automationId, null);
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
        return (true, "Pencere büyütüldü (sekmeler görünür).");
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

    public static bool TryFocus(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsOwnProcessWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
        if (GetForegroundWindow() == hwnd) return true;

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (!SetForegroundWindow(hwnd))
        {
            // Reliable Win32 foreground handoff when returning focus from our own OverlayWindow (e.g. right after user clicks "Onayla"):
            // Attach to both the current foreground thread and target thread briefly so Windows permits SetForegroundWindow cleanly!
            IntPtr fg = GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetThread = GetWindowThreadProcessId(hwnd, out _);
            uint curThread = GetCurrentThreadId();
            bool attachedFg = false, attachedTarget = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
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

        if (GetForegroundWindow() != hwnd)
        {
            try
            {
                var window = AutomationElement.FromHandle(hwnd);
                if (window != null && window.Current.IsEnabled)
                    window.SetFocus();
            }
            catch { }
        }

        for (int i = 0; i < 6 && GetForegroundWindow() != hwnd; i++)
            Thread.Sleep(20);

        return GetForegroundWindow() == hwnd;
    }

    public string? ResolveControlName(DesktopAction action)
    {
        try { return FindControlInForeground(action.TargetName, action.TargetAutomationId, action.TargetControlType)?.Current.Name; }
        catch { return null; }
    }

    public static string? ControlAt(int x, int y)
    {
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            if (el == null || el.Current.ProcessId == Environment.ProcessId) return null;
            return el.Current.Name;
        }
        catch { return null; }
    }

    public static bool HasKeyboardFocus(string? name, string? id)
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            return el != null && el.Current.IsEnabled && !el.Current.IsPassword &&
                el.Current.ProcessId != Environment.ProcessId &&
                (!string.IsNullOrWhiteSpace(id) ? el.Current.AutomationId == id :
                    !string.IsNullOrWhiteSpace(name) && el.Current.Name == name);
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

    private static string[] ExpandAppMatchTokens(string raw)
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
        if (lower.Contains("chrome") || lower.Contains("tarayıcı") || lower.Contains("google"))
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
        bool closed = SpinWait.SpinUntil(() => handles.All(h => !IsWindowVisible(h)), 450);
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

    private AutomationElement? FindControlInForeground(string? targetName, string? automationId, string? controlType)
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return null;

            if (IsOwnProcessWindow(hwnd)) return null;
            bool byId = !string.IsNullOrWhiteSpace(automationId);
            if (!byId && string.IsNullOrWhiteSpace(targetName)) return null;
            var condition = new PropertyCondition(byId ? AutomationElement.AutomationIdProperty :
                AutomationElement.NameProperty, byId ? automationId! : targetName!);
            AutomationElement? found = null;
            foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, condition))
            {
                var c = el.Current;
                if (!c.IsEnabled || c.IsOffscreen || c.IsPassword ||
                    (!string.IsNullOrWhiteSpace(controlType) && !c.ControlType.ProgrammaticName.EndsWith("." + controlType, StringComparison.OrdinalIgnoreCase)) ||
                    (byId && !string.IsNullOrWhiteSpace(targetName) && c.Name != targetName)) continue;
                if (found != null) return null;
                found = el;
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
            if (IsOwnProcessWindow(hwnd) || title is "Program Manager" or "Settings" && title.Length == 0) continue;
            if (title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)) continue;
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
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
