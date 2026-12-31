using System.Runtime.InteropServices;
using System.Text;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Automation;

/// <summary>
/// Win32 SendInput native mouse & keyboard engine.
/// - Stamps every synthetic event with AGENT_INPUT_MAGIC so UserTakeoverMonitor distinguishes agent vs physical user input.
/// - Handles multi-monitor virtual desktop coordinates, DPI scaling, and Unicode text typing across all keyboard layouts.
/// - Supports Fast, Natural, and Instant mouse movement modes without artificial human-mimicry slowness.
/// - Guarantees safe key/button release on pause or emergency stop.
/// </summary>
public sealed class NativeInputEngine
{
    public static readonly UIntPtr AgentInputMagic = new(0x43424147); // "CBAG"
    private readonly Dictionary<ushort, bool> _pressedVirtualKeys = new();
    private bool _leftButtonDown;
    private bool _rightButtonDown;
    private bool _middleButtonDown;
    private readonly object _stateLock = new();

    public (int X, int Y) MapImageToScreen(int imageX, int imageY, ScreenSnapshot? snapshot, int? explicitImgW = null, int? explicitImgH = null, bool clampToBounds = false, int edgeTolerancePx = 0)
    {
        if (snapshot == null)
            return (imageX, imageY);

        int srcW = explicitImgW is > 0 ? explicitImgW.Value : snapshot.Width;
        int srcH = explicitImgH is > 0 ? explicitImgH.Value : snapshot.Height;
        if (srcW <= 0 || srcH <= 0)
            return (imageX, imageY);

        if (clampToBounds)
        {
            imageX = Math.Clamp(imageX, 0, srcW - 1);
            imageY = Math.Clamp(imageY, 0, srcH - 1);
        }
        else if (imageX < 0 || imageY < 0 || imageX >= srcW || imageY >= srcH)
        {
            if (edgeTolerancePx > 0 &&
                imageX >= -edgeTolerancePx && imageX < srcW + edgeTolerancePx &&
                imageY >= -edgeTolerancePx && imageY < srcH + edgeTolerancePx)
            {
                imageX = Math.Clamp(imageX, 0, srcW - 1);
                imageY = Math.Clamp(imageY, 0, srcH - 1);
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(imageX), "Point outside the source image.");
            }
        }
        if (snapshot.IsRegionalCrop)
        {
            double sx = (double)imageX / srcW;
            double sy = (double)imageY / srcH;
            return (snapshot.CropOffsetX + (int)Math.Round(sx * snapshot.Width),
                    snapshot.CropOffsetY + (int)Math.Round(sy * snapshot.Height));
        }

        double normX = (double)imageX / srcW;
        double normY = (double)imageY / srcH;
        int screenX = snapshot.VirtualLeft + (int)Math.Round(normX * snapshot.VirtualWidth);
        int screenY = snapshot.VirtualTop + (int)Math.Round(normY * snapshot.VirtualHeight);
        return (screenX, screenY);
    }

    /// <summary>
    /// Fault-tolerant multi-space coordinate resolver that NEVER crashes a task with an uncaught
    /// ArgumentOutOfRangeException("imageX") when a model mixes full-screen image coordinates (e.g. 1280x800)
    /// right after a regional crop (e.g. 640x400), while preserving exact 1:1 scaling across crop, full-screen
    /// snapshot, and virtual monitor coordinate spaces.
    /// </summary>
    public (int X, int Y, string SpaceUsed) ResolveSafeImageToScreen(
        int imageX,
        int imageY,
        ScreenSnapshot? currentSnap,
        ScreenSnapshot? fullScreenFallback = null,
        int? explicitImgW = null,
        int? explicitImgH = null,
        int edgeTolerancePx = 16)
    {
        if (currentSnap == null)
            return (imageX, imageY, "raw");

        int srcW = explicitImgW is > 0 ? explicitImgW.Value : currentSnap.Width;
        int srcH = explicitImgH is > 0 ? explicitImgH.Value : currentSnap.Height;
        if (srcW <= 0 || srcH <= 0)
            return (imageX, imageY, "raw");

        // 1. Inside active snapshot bounds (with edge tolerance) -> exact mapping
        if (imageX >= -edgeTolerancePx && imageX < srcW + edgeTolerancePx &&
            imageY >= -edgeTolerancePx && imageY < srcH + edgeTolerancePx)
        {
            var mapped = MapImageToScreen(imageX, imageY, currentSnap, explicitImgW, explicitImgH, clampToBounds: true);
            return (mapped.X, mapped.Y, currentSnap.IsRegionalCrop ? "crop" : "full_image");
        }

        // 2. Active snapshot is a regional crop, and model passed coordinates from the full-screen image (e.g. 1280x800)!
        if (currentSnap.IsRegionalCrop)
        {
            int fullW = fullScreenFallback is { IsRegionalCrop: false, Width: > 0 }
                ? fullScreenFallback.Width
                : currentSnap.ReferenceFullWidth;
            int fullH = fullScreenFallback is { IsRegionalCrop: false, Height: > 0 }
                ? fullScreenFallback.Height
                : currentSnap.ReferenceFullHeight;

            if (fullW > 0 && fullH > 0 &&
                imageX >= -edgeTolerancePx && imageX < fullW + edgeTolerancePx &&
                imageY >= -edgeTolerancePx && imageY < fullH + edgeTolerancePx)
            {
                int cx = Math.Clamp(imageX, 0, fullW - 1);
                int cy = Math.Clamp(imageY, 0, fullH - 1);
                int vLeft = fullScreenFallback?.VirtualLeft ?? currentSnap.VirtualLeft;
                int vTop = fullScreenFallback?.VirtualTop ?? currentSnap.VirtualTop;
                int vW = fullScreenFallback is { VirtualWidth: > 0 } ? fullScreenFallback.VirtualWidth : currentSnap.VirtualWidth;
                int vH = fullScreenFallback is { VirtualHeight: > 0 } ? fullScreenFallback.VirtualHeight : currentSnap.VirtualHeight;
                int sx = vLeft + (int)Math.Round((double)cx / fullW * vW);
                int sy = vTop + (int)Math.Round((double)cy / fullH * vH);
                return (sx, sy, "full_image_fallback");
            }

            // 3. Raw virtual screen pixel coordinates (e.g. 1920x1200)
            if (currentSnap.VirtualWidth > 0 && currentSnap.VirtualHeight > 0 &&
                imageX >= currentSnap.VirtualLeft - edgeTolerancePx &&
                imageX < currentSnap.VirtualLeft + currentSnap.VirtualWidth + edgeTolerancePx &&
                imageY >= currentSnap.VirtualTop - edgeTolerancePx &&
                imageY < currentSnap.VirtualTop + currentSnap.VirtualHeight + edgeTolerancePx)
            {
                int sx = Math.Clamp(imageX, currentSnap.VirtualLeft, currentSnap.VirtualLeft + currentSnap.VirtualWidth - 1);
                int sy = Math.Clamp(imageY, currentSnap.VirtualTop, currentSnap.VirtualTop + currentSnap.VirtualHeight - 1);
                return (sx, sy, "virtual_screen_fallback");
            }
        }

        // 4. Safe clamped fallback (never throw uncaught ArgumentOutOfRangeException mid-task!)
        var clamped = MapImageToScreen(imageX, imageY, currentSnap, explicitImgW, explicitImgH, clampToBounds: true);
        return (clamped.X, clamped.Y, "clamped");
    }

    public (int X, int Y) GetCursorPosition()
    {
        GetCursorPos(out POINT pt);
        return (pt.X, pt.Y);
    }

    public async Task MoveMouseAsync(int targetX, int targetY, MouseSpeedMode speed, CancellationToken ct, bool turbo = false)
    {
        ct.ThrowIfCancellationRequested();
        if (speed == MouseSpeedMode.Instant)
        {
            SendMouseAbsoluteMove(targetX, targetY);
            return;
        }

        var (startX, startY) = GetCursorPosition();
        double dist = double.Hypot(targetX - startX, targetY - startY);
        if (dist < 4)
        {
            SendMouseAbsoluteMove(targetX, targetY);
            return;
        }

        // Stutter-free cursor motion (U1):
        // Avoid Windows' 15.6ms Task.Delay(1) timer quantization stutter!
        // In turbo mode jump crisply (instant/2-step 4ms); in Fast/Natural pace smoothly with Stopwatch micro-waits (~14-36ms total).
        if (turbo && dist < 240)
        {
            SendMouseAbsoluteMove(targetX, targetY);
            return;
        }

        int steps = turbo
            ? 3
            : speed == MouseSpeedMode.Fast
                ? Math.Clamp((int)(dist / 220.0), 4, 6)
                : Math.Clamp((int)(dist / 130.0), 6, 10);
        double totalMs = turbo ? 9.0 : (speed == MouseSpeedMode.Fast ? 18.0 : 36.0);
        double perStepMs = totalMs / steps;
        var glideSw = System.Diagnostics.Stopwatch.StartNew();

        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = (double)i / steps;
            double ease = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
            int curX = i == steps ? targetX : startX + (int)Math.Round((targetX - startX) * ease);
            int curY = i == steps ? targetY : startY + (int)Math.Round((targetY - startY) * ease);
            SendMouseAbsoluteMove(curX, curY);
            if (i < steps)
            {
                double targetElapsed = i * perStepMs;
                while (glideSw.Elapsed.TotalMilliseconds < targetElapsed)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.SpinWait(120);
                }
            }
        }
        await Task.CompletedTask;
    }

    public sealed record PointerLockAssessment(
        bool IsPointerLocked,
        int SignalCount,
        bool CursorHidden,
        bool ClipConfinedToWindow,
        bool FullscreenOrBorderlessCanvas,
        bool CursorNearWindowCenter);

    internal static PointerLockAssessment EvaluatePointerLockSignals(
        bool cursorHidden,
        bool clipConfinedToWindow,
        bool fullscreenOrBorderlessCanvas,
        bool cursorNearWindowCenter)
    {
        int signals = (cursorHidden ? 1 : 0) +
                      (clipConfinedToWindow ? 1 : 0) +
                      (fullscreenOrBorderlessCanvas ? 1 : 0) +
                      (cursorNearWindowCenter ? 1 : 0);
        // Never rely on a single indicator alone: require >= 2 corroborating signals
        // (e.g. hidden cursor + confined clip rect, or hidden cursor + fullscreen sparse-UIA canvas,
        // or confined clip rect + cursor pinned to window center)!
        bool locked = (cursorHidden && (clipConfinedToWindow || fullscreenOrBorderlessCanvas || cursorNearWindowCenter)) ||
                      (clipConfinedToWindow && cursorNearWindowCenter && fullscreenOrBorderlessCanvas) ||
                      signals >= 3;
        return new PointerLockAssessment(locked, signals, cursorHidden, clipConfinedToWindow, fullscreenOrBorderlessCanvas, cursorNearWindowCenter);
    }

    public PointerLockAssessment DetectPointerLockState(IntPtr hwnd, bool sparseUiaCanvas)
    {
        if (hwnd == IntPtr.Zero)
            return new PointerLockAssessment(false, 0, false, false, false, false);

        bool cursorHidden = false;
        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci))
                cursorHidden = (ci.flags & CURSOR_SHOWING) == 0;
        }
        catch { }

        bool clipConfined = false;
        bool fullscreenCanvas = false;
        bool cursorNearCenter = false;
        try
        {
            if (GetWindowRect(hwnd, out var winRect) && winRect.Right > winRect.Left && winRect.Bottom > winRect.Top)
            {
                int winW = winRect.Right - winRect.Left;
                int winH = winRect.Bottom - winRect.Top;
                var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
                bool coversScreen = winW >= screen.Width - 20 && winH >= screen.Height - 60;
                fullscreenCanvas = sparseUiaCanvas && coversScreen;

                if (GetClipCursor(out var clipRect))
                {
                    int clipW = clipRect.Right - clipRect.Left;
                    int clipH = clipRect.Bottom - clipRect.Top;
                    int deskW = System.Windows.Forms.SystemInformation.VirtualScreen.Width;
                    int deskH = System.Windows.Forms.SystemInformation.VirtualScreen.Height;
                    bool strictlySmallerThanDesktop = (clipW > 0 && clipH > 0) &&
                        (clipW < deskW - 4 || clipH < deskH - 4 || (clipW <= winW + 4 && clipH <= winH + 4 && clipW <= 32 && clipH <= 32));
                    bool insideWindow = clipRect.Left >= winRect.Left - 8 && clipRect.Top >= winRect.Top - 8 &&
                                        clipRect.Right <= winRect.Right + 8 && clipRect.Bottom <= winRect.Bottom + 8;
                    clipConfined = strictlySmallerThanDesktop && insideWindow;
                }

                if (GetCursorPos(out var pt))
                {
                    int cx = (winRect.Left + winRect.Right) / 2;
                    int cy = (winRect.Top + winRect.Bottom) / 2;
                    cursorNearCenter = Math.Abs(pt.X - cx) <= 18 && Math.Abs(pt.Y - cy) <= 18;
                }
            }
        }
        catch { }

        return EvaluatePointerLockSignals(cursorHidden, clipConfined, fullscreenCanvas, cursorNearCenter);
    }

    /// <summary>
    /// Clicks at the CURRENT cursor/crosshair position without issuing MOUSEEVENTF_ABSOLUTE
    /// (essential for pointer-locked 3D games and camera-controlled apps where absolute moves snap the camera!).
    /// </summary>
    public async Task ClickCurrentPositionAsync(bool rightClick = false, bool doubleClick = false, CancellationToken ct = default, bool turbo = false, bool middleClick = false)
    {
        uint downFlag = middleClick ? MOUSEEVENTF_MIDDLEDOWN : (rightClick ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN);
        uint upFlag = middleClick ? MOUSEEVENTF_MIDDLEUP : (rightClick ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP);
        int clicks = doubleClick ? 2 : 1;
        for (int c = 0; c < clicks; c++)
        {
            ct.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                if (middleClick) _middleButtonDown = true;
                else if (rightClick) _rightButtonDown = true;
                else _leftButtonDown = true;
            }
            SendMouseFlags(downFlag);
            await Task.Delay(turbo ? 12 : 18, ct).ConfigureAwait(false);
            SendMouseFlags(upFlag);
            lock (_stateLock)
            {
                if (middleClick) _middleButtonDown = false;
                else if (rightClick) _rightButtonDown = false;
                else _leftButtonDown = false;
            }
            if (c + 1 < clicks)
                await Task.Delay(turbo ? 20 : 35, ct).ConfigureAwait(false);
        }
    }

    public async Task ClickAsync(int x, int y, MouseSpeedMode speed, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default, IntPtr expectedWindow = default, bool turbo = false, bool middleClick = false)
    {
        await MoveMouseAsync(x, y, speed, ct, turbo).ConfigureAwait(false);
        await Task.Delay(turbo ? 1 : 2, ct).ConfigureAwait(false);

        uint downFlag = middleClick ? MOUSEEVENTF_MIDDLEDOWN : (rightClick ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN);
        uint upFlag = middleClick ? MOUSEEVENTF_MIDDLEUP : (rightClick ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP);

        int clicks = doubleClick ? 2 : 1;
        for (int c = 0; c < clicks; c++)
        {
            ct.ThrowIfCancellationRequested();
            if (expectedWindow != IntPtr.Zero && !IsTargetPoint(expectedWindow, x, y))
                throw new InvalidOperationException("Window changed or click target obscured.");
            lock (_stateLock)
            {
                if (middleClick) _middleButtonDown = true;
                else if (rightClick) _rightButtonDown = true;
                else _leftButtonDown = true;
            }
            SendMouseFlags(downFlag);
            await Task.Delay(turbo ? 3 : 6, ct).ConfigureAwait(false);
            SendMouseFlags(upFlag);
            lock (_stateLock)
            {
                if (middleClick) _middleButtonDown = false;
                else if (rightClick) _rightButtonDown = false;
                else _leftButtonDown = false;
            }
            if (c + 1 < clicks)
                await Task.Delay(turbo ? 18 : 32, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a reliable pointer trajectory for HTML5/Chromium/SortableJS/Explorer drag-and-drop:
    /// 1) Initial threshold nudge (~8px toward target) to fire pointer/dragstart reliably,
    /// 2) 10-18 smooth cubic-eased waypoints so dragenter/dragover fire over drop targets.
    /// </summary>
    internal static List<(int X, int Y)> BuildDragWaypoints(int startX, int startY, int endX, int endY)
    {
        var points = new List<(int X, int Y)>();
        double dx = endX - startX;
        double dy = endY - startY;
        double dist = double.Hypot(dx, dy);
        if (dist < 1.0)
        {
            points.Add((endX, endY));
            return points;
        }

        // First waypoint crosses typical 5-8px HTML5/OS drag-initiation threshold
        double nudgeDist = Math.Min(8.0, dist * 0.5);
        int nudgeX = startX + (int)Math.Round((dx / dist) * nudgeDist);
        int nudgeY = startY + (int)Math.Round((dy / dist) * nudgeDist);
        if (nudgeX == startX && nudgeY == startY)
        {
            nudgeX = startX + Math.Sign(dx);
            nudgeY = startY + Math.Sign(dy);
        }
        points.Add((nudgeX, nudgeY));

        int steps = Math.Clamp((int)Math.Ceiling(dist / 28.0), 10, 18);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double ease = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
            // Blend linear + ease so every drag tick advances steadily across sortable/drop-zone boundaries
            double progress = 0.65 * t + 0.35 * ease;
            int px = i == steps ? endX : nudgeX + (int)Math.Round((endX - nudgeX) * progress);
            int py = i == steps ? endY : nudgeY + (int)Math.Round((endY - nudgeY) * progress);
            if (points[^1] != (px, py) || i == steps)
                points.Add((px, py));
        }

        if (points[^1] != (endX, endY))
            points.Add((endX, endY));
        return points;
    }

    public async Task DragAsync(int startX, int startY, int endX, int endY, MouseSpeedMode speed, CancellationToken ct)
    {
        await MoveMouseAsync(startX, startY, speed, ct).ConfigureAwait(false);
        await Task.Delay(25, ct).ConfigureAwait(false);
        lock (_stateLock) _leftButtonDown = true;
        SendMouseFlags(MOUSEEVENTF_LEFTDOWN);
        await Task.Delay(45, ct).ConfigureAwait(false);

        try
        {
            var waypoints = BuildDragWaypoints(startX, startY, endX, endY);
            for (int i = 0; i < waypoints.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                SendMouseAbsoluteMove(waypoints[i].X, waypoints[i].Y);
                if (i == 0 && waypoints.Count > 1)
                    await Task.Delay(35, ct).ConfigureAwait(false); // Let dragstart activate cleanly
                else if (i < waypoints.Count - 1)
                    await Task.Delay(10, ct).ConfigureAwait(false);
            }
            await Task.Delay(70, ct).ConfigureAwait(false); // Let drop zone register dragover before mouseup
        }
        finally
        {
            SendMouseFlags(MOUSEEVENTF_LEFTUP);
            lock (_stateLock) _leftButtonDown = false;
        }
    }

    public void Scroll(int deltaY, int deltaX = 0)
    {
        if (deltaY != 0)
        {
            var inp = new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_WHEEL,
                        mouseData = unchecked((uint)deltaY),
                        dwExtraInfo = AgentInputMagic
                    }
                }
            };
            Dispatch([inp]);
        }

        if (deltaX != 0)
        {
            var inp = new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_HWHEEL,
                        mouseData = unchecked((uint)deltaX),
                        dwExtraInfo = AgentInputMagic
                    }
                }
            };
            Dispatch([inp]);
        }
    }

    internal static bool ShouldUsePhysicalVkKeystroke(char ch)
        => ch >= 0x20 && ch <= 0x7E;

    internal static List<(ushort Vk, bool Shift, bool UseUnicode, char RawChar)> PlanKeystrokes(
        string text,
        Func<char, short>? vkScanner = null,
        bool capsLockOn = false,
        bool literalTabs = false)
    {
        var plan = new List<(ushort Vk, bool Shift, bool UseUnicode, char RawChar)>(text.Length);
        if (string.IsNullOrEmpty(text)) return plan;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                // Treat CRLF as a single Enter and standalone CR (Mac/legacy) as Enter too
                if (i + 1 < text.Length && text[i + 1] == '\n') continue;
                plan.Add((0x0D, false, false, '\n'));
                continue;
            }
            if (ch is '\n' or '\t')
            {
                // In text mode a TSV delimiter must arrive as text, not change the focused control.
                plan.Add(ch == '\t' && literalTabs ? ((ushort)0, false, true, ch) :
                    (ch == '\n' ? (ushort)0x0D : (ushort)0x09, false, false, ch));
                continue;
            }
            if (ch < 0x20)
                continue; // Drop non-printable ASCII control characters safely

            if (ShouldUsePhysicalVkKeystroke(ch) && vkScanner != null)
            {
                short vkScan = vkScanner(ch);
                if (vkScan != -1)
                {
                    ushort vk = (ushort)(vkScan & 0xFF);
                    int mods = (vkScan >> 8) & 0xFF;
                    // Only use direct physical VK when NO Ctrl/Alt/AltGr modifier is needed (plain or Shift+VK)
                    if (vk != 0 && (mods & ~1) == 0)
                    {
                        bool shift = (mods & 1) != 0;
                        if (capsLockOn && ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')))
                            shift = !shift;
                        plan.Add((vk, shift, false, ch));
                        continue;
                    }
                }
            }

            // Turkish diacritics (ç,ğ,ı,İ,ö,ş,ü), AltGr symbols (@,{,},[,],\), and non-Latin Unicode -> layout-independent KEYEVENTF_UNICODE!
            plan.Add((0, false, true, ch));
        }
        return plan;
    }

    /// <summary>
    /// Types arbitrary Unicode strings (Turkish, Arabic, Armenian, CJK, symbols) reliably across ALL web apps and Windows editors:
    /// - Uses physical virtual-key + Shift events (VkKeyScanEx + MapVirtualKeyEx) for standard ASCII &amp; punctuation so strict
    ///   Chromium/React/JS keydown listeners NEVER drop commas/periods, with CapsLock toggle compensation.
    /// - Uses layout-independent KEYEVENTF_UNICODE for Turkish letters &amp; AltGr/Unicode characters.
    /// - Uses tiered SendInput batching (no clipboard mutation!) so long paragraphs &amp; URLs type ~10x faster while strict
    ///   keystroke mode (forceKeystrokes=true) paces 1-2 chars/flush for typing tests and games.
    /// </summary>
    /// <summary>
    /// Detects chat/messaging/AI-prompt surfaces where pressing plain Enter (\n -> VK_RETURN) prematurely SUBMITS
    /// the message or strips newlines instead of inserting a line break — in these surfaces, Shift+Enter preserves
    /// multi-line reports, tables, and bullet formatting cleanly without touching the clipboard!
    /// </summary>
    internal static bool ShouldUseShiftEnterForNewlines(string? processName, string? windowTitle)
    {
        var proc = (processName ?? string.Empty).Trim().ToLowerInvariant();
        var title = (windowTitle ?? string.Empty).Trim();

        if (proc is "discord" or "telegram" or "slack" or "ms-teams" or "teams" or "whatsapp" or "whatsapp.root" or "signal")
            return true;

        if (UiAutomationEngine.IsBrowserProcess(proc) && !string.IsNullOrWhiteSpace(title))
        {
            return System.Text.RegularExpressions.Regex.IsMatch(
                title,
                @"(?i)\b(chatgpt|claude|gemini|deepseek|perplexity|poe|copilot|discord|whatsapp|telegram|slack|teams|messenger|instagram|x\s*/|twitter|linkedin)\b");
        }
        return false;
    }

    public async Task TypeUnicodeTextAsync(string text, CancellationToken ct, bool forceKeystrokes = false)
    {
        if (string.IsNullOrEmpty(text)) return;

        ct.ThrowIfCancellationRequested();
        var target = Vision.ScreenCaptureEngine.GetActiveWindowInfo();
        if (target.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) &&
            target.Hwnd != IntPtr.Zero && !IsHungAppWindow(target.Hwnd))
        {
            // Fast 0.05ms pure Win32 focus check (zero UIA COM hang risk!) to locate Win11 Notepad's RichEdit/Edit control.
            IntPtr focusHwnd = TryGetFocusedChildHandle(target.Hwnd);
            string cls = focusHwnd != IntPtr.Zero ? GetWindowClassName(focusHwnd) : string.Empty;
            bool isMainRichEdit = focusHwnd != IntPtr.Zero &&
                (cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) || cls == "Edit") &&
                GetAncestor(focusHwnd, 2) == target.Hwnd;
            if (!isMainRichEdit && !UiAutomationEngine.IsUiaCoolingDown(target.Hwnd))
            {
                if (UiAutomationEngine.TryRunBoundedUia(target.Hwnd, 250, () =>
                {
                    var ed = System.Windows.Automation.AutomationElement.FocusedElement;
                    return (Handle: new IntPtr(ed?.Current.NativeWindowHandle ?? 0), ClassName: ed?.Current.ClassName ?? "");
                }, out var uiaFocus) && uiaFocus.Handle != IntPtr.Zero)
                {
                    focusHwnd = uiaFocus.Handle;
                    cls = uiaFocus.ClassName;
                    isMainRichEdit = (cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) || cls == "Edit") &&
                        GetAncestor(focusHwnd, 2) == target.Hwnd;
                }
            }
            if (isMainRichEdit)
            {
                if (GetForegroundWindow() != target.Hwnd ||
                    new Security.ElevationService().IsWindowElevatedBeyondCurrentProcess(target.Hwnd))
                    throw new InvalidOperationException("Notepad editor is not focused.");
                ct.ThrowIfCancellationRequested();
                if (SendMessageTimeout(focusHwnd, 0x00C2, new IntPtr(1), text.ReplaceLineEndings("\r\n"), 2, 750, out _) == IntPtr.Zero)
                    throw new InvalidOperationException("Notepad did not confirm insertion. Inspect before retrying.");
                return;
            }
        }

        bool useShiftEnter = !forceKeystrokes && text.Contains('\n') &&
                             ShouldUseShiftEnterForNewlines(target.ProcessName, target.Title);

        uint fgThread = target.Hwnd != IntPtr.Zero ? GetWindowThreadProcessId(target.Hwnd, out _) : 0;
        IntPtr hkl = GetKeyboardLayout(fgThread);
        if (hkl == IntPtr.Zero) hkl = GetKeyboardLayout(0);
        bool capsLockOn = (GetKeyState(0x14) & 1) != 0;
        var plan = PlanKeystrokes(text, ch => VkKeyScanEx(ch, hkl), capsLockOn, literalTabs: !forceKeystrokes);
        if (plan.Count == 0) return;

        // Adaptive clipboard-free SendInput pacing:
        // - forceKeystrokes (typing tests/games): 4 INPUTs (~1-2 chars) per flush, 2ms pace.
        // - short/medium normal text (<=120 chars, URLs/inputs): 48 INPUTs (~20-24 chars) per flush.
        // - long paragraphs (>120 chars, zero clipboard mutation!): 96 INPUTs (~44-48 chars) per flush with 3ms
        //   high-res micro-pace (avoids Windows' 15.6ms Task.Delay(1) timer quantization -> ~8x faster long typing!).
        int flushThreshold = forceKeystrokes ? 4 : (plan.Count > 120 ? 96 : 48);
        var batch = new List<INPUT>(Math.Max(16, flushThreshold + 4));
        ushort shiftScan = MapScanCode(0x10, hkl);
        int chunksFlushed = 0;

        async Task FlushBatchAsync(bool waitAfter)
        {
            if (batch.Count == 0) return;
            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target.Hwnd) throw new InvalidOperationException("Keyboard target changed.");
            Dispatch(batch.ToArray());
            batch.Clear();
            chunksFlushed++;
            if (!waitAfter) return;

            if (forceKeystrokes)
            {
                await Task.Delay(2, ct).ConfigureAwait(false);
            }
            else
            {
                // 3ms high-precision inter-chunk breath lets Chromium/WinUI/Office drain input queues without
                // paying 15.6ms/chunk Windows timer quantization (~110-150ms for 1,500 chars vs ~1,100ms!).
                var paceSw = System.Diagnostics.Stopwatch.StartNew();
                while (paceSw.Elapsed.TotalMilliseconds < 3.0)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(0);
                }
                if ((chunksFlushed & 3) == 0)
                    await Task.Yield();
            }
        }

        for (int idx = 0; idx < plan.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var step = plan[idx];
            bool hasMore = idx + 1 < plan.Count;

            if ((step.RawChar is '\n' or '\t') && !step.UseUnicode)
            {
                ushort keyVk = step.RawChar == '\n' ? (ushort)0x0D : (ushort)0x09;
                ushort keyScan = MapScanCode(keyVk, hkl);
                if (forceKeystrokes)
                    await FlushBatchAsync(waitAfter: true).ConfigureAwait(false);

                bool wrapWithShift = step.RawChar == '\n' && useShiftEnter;
                if (wrapWithShift)
                    batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x10, wScan = shiftScan, dwFlags = 0, dwExtraInfo = AgentInputMagic } } });

                batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = keyVk, wScan = keyScan, dwFlags = 0, dwExtraInfo = AgentInputMagic } } });
                batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = keyVk, wScan = keyScan, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = AgentInputMagic } } });

                if (wrapWithShift)
                    batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x10, wScan = shiftScan, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = AgentInputMagic } } });

                if (forceKeystrokes || batch.Count >= flushThreshold)
                    await FlushBatchAsync(waitAfter: hasMore).ConfigureAwait(false);
                continue;
            }

            if (!step.UseUnicode && step.Vk != 0)
            {
                ushort scan = MapScanCode(step.Vk, hkl);
                if (step.Shift)
                    batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x10, wScan = shiftScan, dwFlags = 0, dwExtraInfo = AgentInputMagic } } });
                batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = step.Vk, wScan = scan, dwFlags = 0, dwExtraInfo = AgentInputMagic } } });
                batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = step.Vk, wScan = scan, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = AgentInputMagic } } });
                if (step.Shift)
                    batch.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x10, wScan = shiftScan, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = AgentInputMagic } } });
            }
            else
            {
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = step.RawChar, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = AgentInputMagic }
                    }
                });
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = step.RawChar, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = AgentInputMagic }
                    }
                });
            }

            if (batch.Count >= flushThreshold && !char.IsHighSurrogate(step.RawChar))
                await FlushBatchAsync(waitAfter: hasMore).ConfigureAwait(false);
        }

        await FlushBatchAsync(waitAfter: false).ConfigureAwait(false);
    }

    private static ushort MapScanCode(ushort vk, IntPtr hkl)
    {
        uint scan = hkl != IntPtr.Zero ? MapVirtualKeyEx(vk, 0, hkl) : 0;
        if (scan == 0) scan = MapVirtualKey(vk, 0);
        return (ushort)scan;
    }

    /// <summary>
    /// Smoothly rotates 3D game cameras (Minecraft, FPS/TPS, 3D CAD/Blender) using true relative Win32 MOUSEEVENTF_MOVE deltas
    /// with high-precision Stopwatch pacing (avoids 15.6ms Windows timer quantization) and adaptive sensitivity scaling.
    /// </summary>
    public async Task MoveMouseRelativeAsync(int deltaX, int deltaY, int steps, CancellationToken ct, double sensitivityScale = 1.0)
    {
        double clampedScale = Math.Clamp(sensitivityScale, 0.35, 2.5);
        int clampedDx = Math.Clamp((int)Math.Round(deltaX * clampedScale), -2400, 2400);
        int clampedDy = Math.Clamp((int)Math.Round(deltaY * clampedScale), -1200, 1200);
        double dist = double.Hypot(clampedDx, clampedDy);
        int nSteps = Math.Clamp(steps <= 0 ? (int)Math.Ceiling(dist / 26.0) : steps, 1, 24);
        // Adaptive per-step pacing: smoother & finer for larger rotations, snappy for micro-adjustments
        double perStepMs = Math.Clamp(dist > 240 ? 4.5 : (dist > 80 ? 5.5 : 4.0), 3.0, 8.0);

        double accX = 0, accY = 0;
        double perX = (double)clampedDx / nSteps;
        double perY = (double)clampedDy / nSteps;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        for (int i = 0; i < nSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            accX += perX;
            accY += perY;
            int stepX = (int)Math.Round(accX);
            int stepY = (int)Math.Round(accY);
            accX -= stepX;
            accY -= stepY;

            if (stepX != 0 || stepY != 0)
            {
                var inp = new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = stepX,
                            dy = stepY,
                            dwFlags = MOUSEEVENTF_MOVE,
                            dwExtraInfo = AgentInputMagic
                        }
                    }
                };
                Dispatch([inp]);
            }

            if (i + 1 < nSteps)
            {
                double targetElapsed = (i + 1) * perStepMs;
                while (sw.Elapsed.TotalMilliseconds < targetElapsed)
                {
                    ct.ThrowIfCancellationRequested();
                    double rem = targetElapsed - sw.Elapsed.TotalMilliseconds;
                    if (rem > 2.5)
                        await Task.Delay(1, ct).ConfigureAwait(false);
                    else
                        Thread.SpinWait(80);
                }
            }
        }
    }

    /// <summary>
    /// Holds a mouse button down continuously (for Minecraft block mining, bow drawing, placing, dragging, or held attacks)
    /// and slices the wait in 35ms chunks so User Takeover or 'dur' releases the button almost instantaneously.
    /// </summary>
    public async Task HoldMouseButtonAsync(
        string button,
        int durationMs,
        CancellationToken ct,
        int? screenX = null,
        int? screenY = null,
        MouseSpeedMode speed = MouseSpeedMode.Fast,
        IntPtr expectedWindow = default)
    {
        if (screenX.HasValue && screenY.HasValue)
            await MoveMouseAsync(screenX.Value, screenY.Value, speed, ct, turbo: true).ConfigureAwait(false);

        var btn = (button ?? "left").Trim().ToLowerInvariant();
        bool isRight = btn is "right" or "r";
        bool isMiddle = btn is "middle" or "m";
        uint downFlag = isMiddle ? MOUSEEVENTF_MIDDLEDOWN : (isRight ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN);
        uint upFlag = isMiddle ? MOUSEEVENTF_MIDDLEUP : (isRight ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP);
        int holdMs = Math.Clamp(durationMs, 80, 4000);

        if (expectedWindow != IntPtr.Zero && screenX.HasValue && screenY.HasValue && !IsTargetPoint(expectedWindow, screenX.Value, screenY.Value))
            throw new InvalidOperationException("Window changed or mouse_hold target obscured.");

        lock (_stateLock)
        {
            if (isMiddle) _middleButtonDown = true;
            else if (isRight) _rightButtonDown = true;
            else _leftButtonDown = true;
        }
        SendMouseFlags(downFlag);

        try
        {
            int remaining = holdMs;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (expectedWindow != IntPtr.Zero && GetForegroundWindow() != expectedWindow)
                    break;
                int slice = Math.Min(35, remaining);
                await Task.Delay(slice, ct).ConfigureAwait(false);
                remaining -= slice;
            }
        }
        finally
        {
            try { SendMouseFlags(upFlag); } catch (System.ComponentModel.Win32Exception) { }
            lock (_stateLock)
            {
                if (isMiddle) _middleButtonDown = false;
                else if (isRight) _rightButtonDown = false;
                else _leftButtonDown = false;
            }
        }
    }

    /// <summary>
    /// Holds one or more keyboard keys down simultaneously (e.g. ["W","D"] diagonal kiting in Vampire Survivors,
    /// ["Ctrl","W","Space"] sprint-jump in Minecraft) using hardware scan codes so DirectInput/GLFW/Unity/Unreal/Java games
    /// register smooth real-time movement. Releases all keys cleanly in <35ms on Takeover or cancellation.
    /// </summary>
    public async Task HoldKeysAsync(IReadOnlyList<string> keys, int durationMs, CancellationToken ct, IntPtr expectedWindow = default)
    {
        if (keys == null || keys.Count == 0) throw new ArgumentException("Empty key hold list.");

        var vks = new List<ushort>(keys.Count);
        foreach (var k in keys)
        {
            if (!TryMapVirtualKey(k, out ushort vk))
                throw new ArgumentException($"Unsupported key: {k}");
            if (!vks.Contains(vk))
                vks.Add(vk);
        }
        if (vks.Count == 0) return;

        int holdMs = Math.Clamp(durationMs, 80, 3000);

        var pressed = new List<ushort>(vks.Count);
        try
        {
            foreach (var vk in vks)
            {
                if (PressTrackedKey(vk, useScanCode: true, ct))
                    pressed.Add(vk);
            }

            int remaining = holdMs;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (expectedWindow != IntPtr.Zero && GetForegroundWindow() != expectedWindow)
                    break;
                int slice = Math.Min(35, remaining);
                await Task.Delay(slice, ct).ConfigureAwait(false);
                remaining -= slice;
            }
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
                ReleaseTrackedKey(pressed[i]);
        }
    }

    public async Task PressHotkeyAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        if (keys == null || keys.Count == 0) throw new ArgumentException("Empty shortcut.");

        var vks = new List<ushort>();
        foreach (var k in keys)
        {
            if (!TryMapVirtualKey(k, out ushort vk))
                throw new ArgumentException($"Unsupported key: {k}");
            vks.Add(vk);
        }
        if (vks.Count == 0) return;

        var pressed = new List<ushort>(vks.Count);
        try
        {
            foreach (var vk in vks)
            {
                if (PressTrackedKey(vk, useScanCode: false, ct))
                    pressed.Add(vk);
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
                ReleaseTrackedKey(pressed[i]);
        }
    }

    private bool PressTrackedKey(ushort vk, bool useScanCode, CancellationToken ct)
    {
        lock (_stateLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_pressedVirtualKeys.ContainsKey(vk)) return false;
            SendVirtualKey(vk, keyUp: false, useScanCode);
            _pressedVirtualKeys.Add(vk, useScanCode);
            return true;
        }
    }

    private void ReleaseTrackedKey(ushort vk)
    {
        lock (_stateLock)
        {
            if (!_pressedVirtualKeys.TryGetValue(vk, out bool useScanCode)) return;
            try
            {
                SendVirtualKey(vk, keyUp: true, useScanCode);
                _pressedVirtualKeys.Remove(vk);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Keep the release pending when Windows temporarily disallows injection.
            }
        }
    }

    /// <summary>
    /// Safely releases any keys or mouse buttons held by the agent during pause, takeover, or emergency stop.
    /// </summary>
    public void ReleaseAllKeysAndButtons()
    {
        ushort[] keysToRelease;
        bool relLeft, relRight, relMiddle;
        lock (_stateLock)
        {
            keysToRelease = _pressedVirtualKeys.Keys.Reverse().ToArray();
            relLeft = _leftButtonDown;
            relRight = _rightButtonDown;
            relMiddle = _middleButtonDown;
            _leftButtonDown = false;
            _rightButtonDown = false;
            _middleButtonDown = false;
        }

        foreach (var vk in keysToRelease)
            ReleaseTrackedKey(vk);

        try { if (relLeft) SendMouseFlags(MOUSEEVENTF_LEFTUP); } catch (System.ComponentModel.Win32Exception) { }
        try { if (relRight) SendMouseFlags(MOUSEEVENTF_RIGHTUP); } catch (System.ComponentModel.Win32Exception) { }
        try { if (relMiddle) SendMouseFlags(MOUSEEVENTF_MIDDLEUP); } catch (System.ComponentModel.Win32Exception) { }
    }

    internal static bool IsTargetPoint(IntPtr expected, int x, int y)
    {
        var pointed = WindowFromPoint(new POINT { X = x, Y = y });
        if (pointed == IntPtr.Zero) return false;
        // Never allow a synthetic click to land on CB Desktop Agent's own process window
        _ = GetWindowThreadProcessId(pointed, out uint ptPid);
        if (ptPid == (uint)Environment.ProcessId) return false;

        if (expected == IntPtr.Zero) return true;
        var root = GetAncestor(pointed, 2);
        var rootOwner = GetAncestor(pointed, 3);
        if (root == expected || rootOwner == expected) return true;

        // Allow clicks on context menus (#32768), Win11 XAML popups/flyouts, dropdowns, and child/owned dialogs of the same app
        _ = GetWindowThreadProcessId(expected, out uint expPid);
        if (expPid != 0 && ptPid == expPid) return true;

        var cls = new StringBuilder(64);
        _ = GetClassName(root != IntPtr.Zero ? root : pointed, cls, cls.Capacity);
        var clsName = cls.ToString();
        if (clsName is "#32768" or "Xaml_WindowedPopupClass" or "PopupHost" or "DropDown" or "ComboLBox" or "SysShadow")
            return true;

        return false;
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wParam, string text,
        uint flags, uint timeoutMs, out IntPtr result);

    private static void Dispatch(INPUT[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected input.");
    }

    private void SendMouseAbsoluteMove(int x, int y)
    {
        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((x - vLeft) * 65535.0) / Math.Max(1, vWidth - 1));
        int absY = (int)Math.Round(((y - vTop) * 65535.0) / Math.Max(1, vHeight - 1));

        var inp = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(absX, 0, 65535),
                    dy = Math.Clamp(absY, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = AgentInputMagic
                }
            }
        };
        Dispatch([inp]);
    }

    private void SendMouseFlags(uint flags)
    {
        var inp = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = flags,
                    dwExtraInfo = AgentInputMagic
                }
            }
        };
        Dispatch([inp]);
    }

    private void SendVirtualKey(ushort vk, bool keyUp, bool useScanCode = false)
    {
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        if (useScanCode && scan != 0) flags |= KEYEVENTF_SCANCODE;
        var inp = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (useScanCode && scan != 0) ? (ushort)0 : vk,
                    wScan = scan,
                    dwFlags = flags,
                    dwExtraInfo = AgentInputMagic
                }
            }
        };
        Dispatch([inp]);
    }

    private static bool IsExtendedKey(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C;

    public static bool TryMapVirtualKey(string keyName, out ushort vk)
    {
        vk = 0;
        if (keyName == " ") { vk = 0x20; return true; }
        if (string.IsNullOrWhiteSpace(keyName)) return false;
        var k = keyName.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");

        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                vk = c;
                return true;
            }
        }

        vk = k switch
        {
            "ctrl" or "control" or "lctrl" or "rctrl" => 0x11,
            "alt" or "menu" or "lalt" or "ralt" => 0x12,
            "shift" or "lshift" or "rshift" => 0x10,
            "win" or "windows" or "super" or "meta" or "lwin" or "rwin" => 0x5B,
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "tab" => 0x09,
            "space" or "spacebar" => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "up" or "arrowup" or "uparrow" => 0x26,
            "down" or "arrowdown" or "downarrow" => 0x28,
            "left" or "arrowleft" or "leftarrow" => 0x25,
            "right" or "arrowright" or "rightarrow" => 0x27,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            "printscreen" or "prtsc" => 0x2C,
            "capslock" => 0x14,
            "volumeup" => 0xAF,
            "volumedown" => 0xAE,
            "volumemute" => 0xAD,
            "mediaplaypause" => 0xB3,
            "medianext" => 0xB0,
            "mediaprev" => 0xB1,
            "plus" or "equal" or "equals" => 0xBB,
            "minus" or "dash" => 0xBD,
            _ => 0
        };
        return vk != 0;
    }

    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public int type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char ch, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    internal static string? TryGetClipboardUnicodeText()
    {
        const uint CF_UNICODETEXT = 13;
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero) return null;
            var ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(handle); }
        }
        catch { return null; }
        finally { CloseClipboard(); }
    }

    private static IntPtr TryGetFocusedChildHandle(IntPtr rootHwnd)
    {
        try
        {
            uint tid = GetWindowThreadProcessId(rootHwnd, out _);
            if (tid == 0) return IntPtr.Zero;
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            return GetGUIThreadInfo(tid, ref info) ? info.hwndFocus : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(128);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }
        catch { return string.Empty; }
    }

    private const int CURSOR_SHOWING = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_NATIVE { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT_NATIVE rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT_NATIVE lpRect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT_NATIVE lpRect);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
}
