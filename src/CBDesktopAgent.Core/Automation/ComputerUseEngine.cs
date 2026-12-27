using System.Diagnostics;
using System.Runtime.InteropServices;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.Core.Automation;

/// <summary>
/// 3-Tier Hybrid Computer Use Engine:
/// - Tier A: Windows UI Automation (direct accessible control invocation / value setting)
/// - Tier B: Visual Computer Use coordinate mapping & target verification
/// - Tier C: Native Win32 SendInput mouse & keyboard control
/// Supports safe multi-action batching with per-action verification, user-takeover abort,
/// UIPI/Secure Desktop pause-and-resume, and confirmation gating.
/// </summary>
public sealed class ComputerUseEngine
{
    /// <summary>
    /// True during synthetic mouse click/drag/scroll dispatch so OverlayWindow buttons are doubly protected
    /// against ever being accidentally toggled by the agent's own mouse input.
    /// </summary>
    public static volatile bool IsAgentSynthesizingMouseInput;

    /// <summary>
    /// Optional visual ripple hook fired at physical screen coordinates (x, y, isRightClick) on every synthetic click.
    /// </summary>
    public static event Action<int, int, bool>? ClickVisualFeedbackRequested;

    private readonly AppSettings _settings;
    private readonly NativeInputEngine _input;
    private readonly UiAutomationEngine _uia;
    private readonly ScreenCaptureEngine _screen;
    private readonly ActionSafetyPolicy _safety;
    private readonly ElevationService _elevation;
    private readonly UserTakeoverMonitor _takeover;

    public ComputerUseEngine(
        AppSettings settings,
        NativeInputEngine input,
        UiAutomationEngine uia,
        ScreenCaptureEngine screen,
        ActionSafetyPolicy safety,
        ElevationService elevation,
        UserTakeoverMonitor takeover)
    {
        _settings = settings;
        _input = input;
        _uia = uia;
        _screen = screen;
        _safety = safety;
        _elevation = elevation;
        _takeover = takeover;
    }

    public async Task<List<ActionExecutionResult>> ExecuteBatchAsync(
        IReadOnlyList<DesktopAction> actions,
        ScreenSnapshot? referenceSnapshot,
        Func<ConfirmationRequest, Task<bool>> confirmationCallback,
        Func<string, Task>? statusCallback,
        CancellationToken ct,
        string? userTaskContext = null,
        bool turboMode = false,
        ISet<string>? approvedCategoriesForTask = null)
    {
        var results = new List<ActionExecutionResult>(actions.Count);
        if (!_settings.ComputerControlEnabled)
        {
            results.Add(new ActionExecutionResult
            {
                Success = false,
                Message = "Computer control is currently disabled by user toggle."
            });
            return results;
        }

        int maxBatch = turboMode ? 16 : 12;
        if (actions.Count < 1 || actions.Count > maxBatch)
            return [new() { Blocked = true, Message = $"Expected 1–{maxBatch} actions." }];
        using var inputStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool userTookOver = false;
        void OnTakeover(string _)
        {
            userTookOver = true;
            try { inputStop.Cancel(); } catch (ObjectDisposedException) { }
        }
        var expected = referenceSnapshot?.ActiveWindowHandle ?? ScreenCaptureEngine.GetActiveWindowInfo().Hwnd;
        _takeover.UserTakeoverDetected += OnTakeover;
        _takeover.SetAgentExecuting(true, _settings.PauseOnUserInput);

        try
        {
            for (int i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                var sw = Stopwatch.StartNew();

                if (ct.IsCancellationRequested)
                {
                    _input.ReleaseAllKeysAndButtons();
                    results.Add(new ActionExecutionResult { Success = false, Message = "Cancelled." });
                    break;
                }

                if (userTookOver)
                {
                    _input.ReleaseAllKeysAndButtons();
                    results.Add(new ActionExecutionResult
                    {
                        Success = false,
                        AbortedByUserTakeover = true,
                        Message = "Aborted remaining batch because user took over mouse/keyboard."
                    });
                    break;
                }

                // Respect Windows Secure Desktop (e.g., UAC consent dialog) — pause until user completes it
                if (_elevation.IsSecureDesktopActive())
                {
                    _input.ReleaseAllKeysAndButtons();
                    if (statusCallback != null)
                        await statusCallback("Windows izin ekranı (UAC) algılandı. Yetkilendirme tamamlanınca devam edilecek...").ConfigureAwait(false);

                    int waited = 0;
                    while (_elevation.IsSecureDesktopActive() && waited < 90000 && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(180, ct).ConfigureAwait(false);
                        waited += 180;
                    }
                }

                if (userTookOver)
                {
                    _input.ReleaseAllKeysAndButtons();
                    results.Add(new ActionExecutionResult
                    {
                        Success = false,
                        AbortedByUserTakeover = true,
                        Message = "Aborted remaining batch because user took over mouse/keyboard."
                    });
                    break;
                }

                if (_elevation.IsSecureDesktopActive() || !_settings.ComputerControlEnabled || inputStop.IsCancellationRequested)
                {
                    results.Add(new()
                    {
                        Blocked = !userTookOver,
                        AbortedByUserTakeover = userTookOver,
                        Message = userTookOver
                            ? "Aborted remaining batch because user took over mouse/keyboard."
                            : "Control unavailable or cancelled."
                    });
                    break;
                }
                var (fgHwnd, fgTitle, fgProc) = ScreenCaptureEngine.GetActiveWindowInfo();
                bool requiresFocus = action.Type is not ("open_app" or "copy_latest_download" or "wait" or "focus_window" or "volume_up" or "volume_down" or "volume_mute" or "set_volume" or "media_state" or "wait_for_screen_change");
                if (requiresFocus && (fgHwnd == IntPtr.Zero || fgProc.Equals("CBDesktopAgent", StringComparison.OrdinalIgnoreCase) ||
                    (expected != IntPtr.Zero && fgHwnd != expected)))
                {
                    results.Add(new() { AbortedByScreenChange = true, Message = "Foreground target changed. Inspect again." });
                    break;
                }
                if (requiresFocus && _elevation.IsWindowElevatedBeyondCurrentProcess(fgHwnd))
                {
                    results.Add(new ActionExecutionResult
                    {
                        Blocked = true,
                        Message = $"Target window '{fgTitle}' runs with Administrator privileges (UIPI boundary). Enable Elevated Execution Mode in Settings to interact with it."
                    });
                    break;
                }

                if (action.Type is "ui_invoke" or "click" && !string.IsNullOrWhiteSpace(action.TargetAutomationId) &&
                    string.IsNullOrWhiteSpace(action.TargetName))
                {
                    action.TargetName = _uia.ResolveControlName(action);
                    if (string.IsNullOrWhiteSpace(action.TargetName))
                    {
                        results.Add(new() { Message = "Control identity could not be verified." });
                        break;
                    }
                }
                var actionSnap = referenceSnapshot;
                var (risk, category, reason) = _safety.EvaluateAction(action, fgTitle, userTaskContext);
                if (action.Type is "click" or "double_click" or "right_click" or "drag" or "ui_invoke" &&
                    action.X is int x && action.Y is int y)
                {
                    if (referenceSnapshot == null || !_settings.ScreenTrackingEnabled)
                    {
                        results.Add(new() { Blocked = true, Message = "Invalid or unavailable screen." });
                        break;
                    }
                    // Handle boundary off-by-1 rounding cleanly, AND allow full-screen coordinates even right after a regional crop!
                    if (x < 0 || y < 0)
                    {
                        results.Add(new() { Blocked = true, Message = "Invalid negative coordinates." });
                        break;
                    }
                    bool useRawVirtualScreen = false;
                    if (x >= referenceSnapshot.Width || y >= referenceSnapshot.Height)
                    {
                        if (referenceSnapshot.IsRegionalCrop &&
                            referenceSnapshot.VirtualWidth > 0 && referenceSnapshot.VirtualHeight > 0 &&
                            x < referenceSnapshot.VirtualWidth && y < referenceSnapshot.VirtualHeight)
                        {
                            useRawVirtualScreen = true;
                        }
                        else
                        {
                            x = Math.Clamp(x, 0, Math.Max(0, referenceSnapshot.Width - 1));
                            y = Math.Clamp(y, 0, Math.Max(0, referenceSnapshot.Height - 1));
                            action.X = x;
                            action.Y = y;
                        }
                    }
                    if (action.EndX is int ex && action.EndY is int ey)
                    {
                        int maxW = useRawVirtualScreen ? referenceSnapshot.VirtualWidth : referenceSnapshot.Width;
                        int maxH = useRawVirtualScreen ? referenceSnapshot.VirtualHeight : referenceSnapshot.Height;
                        action.EndX = Math.Clamp(ex, 0, Math.Max(0, maxW - 1));
                        action.EndY = Math.Clamp(ey, 0, Math.Max(0, maxH - 1));
                    }
                    // NOTE: Do NOT abort merely because live tab titles tick (e.g. TradingView/GoCharting BTC price or YouTube timer)!
                    // Window-switch safety is already enforced strictly via fgHwnd != expected above.
                    if (useRawVirtualScreen)
                    {
                        actionSnap = new ScreenSnapshot
                        {
                            Width = referenceSnapshot.VirtualWidth,
                            Height = referenceSnapshot.VirtualHeight,
                            VirtualLeft = referenceSnapshot.VirtualLeft,
                            VirtualTop = referenceSnapshot.VirtualTop,
                            VirtualWidth = referenceSnapshot.VirtualWidth,
                            VirtualHeight = referenceSnapshot.VirtualHeight,
                            DpiScale = referenceSnapshot.DpiScale,
                            ActiveWindowHandle = referenceSnapshot.ActiveWindowHandle,
                            ActiveWindowTitle = referenceSnapshot.ActiveWindowTitle,
                            ActiveProcessName = referenceSnapshot.ActiveProcessName,
                            IsRegionalCrop = false
                        };
                        action.SourceImageWidth = actionSnap.Width;
                        action.SourceImageHeight = actionSnap.Height;
                    }
                    var (px, py) = _input.MapImageToScreen(x, y, actionSnap);
                    string? actual;
                    using (EnterOverlayClickThrough()) actual = UiAutomationEngine.ControlAt(px, py);
                    if (!string.IsNullOrEmpty(actual))
                    {
                        var observed = _safety.EvaluateAction(new DesktopAction { Type = "click", TargetName = actual }, fgTitle, userTaskContext);
                        if (risk == ActionRiskLevel.SafeAuto || observed.Risk == ActionRiskLevel.Blocked)
                            (risk, category, reason) = observed;
                    }
                }
                if (risk is not (ActionRiskLevel.SafeAuto or ActionRiskLevel.RequiresConfirmation))
                {
                    results.Add(new() { Blocked = true, Message = reason });
                    break;
                }
                if (risk == ActionRiskLevel.RequiresConfirmation)
                {
                    bool alreadyApprovedInTask = approvedCategoriesForTask != null &&
                                                 !string.IsNullOrWhiteSpace(category) &&
                                                 approvedCategoriesForTask.Contains(category);
                    if (!alreadyApprovedInTask)
                    {
                        _takeover.SetAgentExecuting(false);
                        var req = new ConfirmationRequest
                        {
                            Title = $"{fgTitle} — {action.TargetName ?? action.Type}",
                            Description = $"{reason} {action.Description}",
                            ActionCategory = category
                        };
                        using var cancel = inputStop.Token.Register(() => req.Decision.TrySetResult(false));
                        bool approved = await confirmationCallback(req).WaitAsync(inputStop.Token).ConfigureAwait(false);
                        if (!approved)
                        {
                            results.Add(new ActionExecutionResult
                            {
                                Success = false,
                                RequiresConfirmation = true,
                                ConfirmationReason = reason,
                                Message = "Action declined by user."
                            });
                            break;
                        }
                        if (approvedCategoriesForTask != null && !string.IsNullOrWhiteSpace(category))
                            approvedCategoriesForTask.Add(category);

                        // Let OverlayWindow finish collapsing its confirmation card before restoring foreground focus reliably!
                        await Task.Delay(40, inputStop.Token).ConfigureAwait(false);
                        if (requiresFocus && !UiAutomationEngine.TryFocus(fgHwnd))
                        {
                            results.Add(new() { Blocked = true, Message = "Approval target lost." });
                            break;
                        }
                        _takeover.SetAgentExecuting(true, _settings.PauseOnUserInput);
                    }
                }

                if (userTookOver)
                {
                    _input.ReleaseAllKeysAndButtons();
                    results.Add(new()
                    {
                        Success = false,
                        AbortedByUserTakeover = true,
                        Message = "Aborted remaining batch because user took over mouse/keyboard."
                    });
                    break;
                }

                if (inputStop.IsCancellationRequested || !_settings.ComputerControlEnabled ||
                    _elevation.IsSecureDesktopActive() ||
                    (requiresFocus && ScreenCaptureEngine.GetActiveWindowInfo().Item1 != fgHwnd))
                {
                    results.Add(new() { AbortedByUserTakeover = userTookOver, Message = "Input target no longer valid." });
                    break;
                }
                var singleResult = await ExecuteSingleActionAsync(action, actionSnap, inputStop.Token, turboMode, userTaskContext).ConfigureAwait(false);
                if (action.Type == "focus_window" && singleResult.Success)
                    expected = ScreenCaptureEngine.GetActiveWindowInfo().Item1;
                sw.Stop();
                results.Add(new ActionExecutionResult
                {
                    Success = singleResult.Success && !userTookOver,
                    AbortedByUserTakeover = userTookOver,
                    LayerUsed = singleResult.LayerUsed,
                    Message = userTookOver ? "Aborted remaining batch because user took over mouse/keyboard." : singleResult.Message,
                    DurationMs = sw.ElapsedMilliseconds
                });

                if (userTookOver || !singleResult.Success)
                    break;

                if (i + 1 < actions.Count)
                    await Task.Delay(turboMode ? 3 : 10, inputStop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (inputStop.IsCancellationRequested)
        {
            results.Add(new() { AbortedByUserTakeover = userTookOver, Message = "Interrupted." });
        }
        finally
        {
            _takeover.UserTakeoverDetected -= OnTakeover;
            _takeover.SetAgentExecuting(false);
            _input.ReleaseAllKeysAndButtons();
        }

        return results;
    }

    internal static bool ShouldGoBackInsteadOfClose(string? activeProcess, string? userTaskContext)
    {
        var proc = (activeProcess ?? string.Empty).Trim().ToLowerInvariant();
        if (proc is not ("chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi" or "arc"))
            return false;
        if (string.IsNullOrWhiteSpace(userTaskContext))
            return false;
        // "Videodan çık", "buradan geri çık", "sayfadan geri dön" inside YouTube/browser means navigate BACK (Alt+Left), NEVER close the tab!
        return System.Text.RegularExpressions.Regex.IsMatch(userTaskContext, @"\b(videodan\s+çık|geri\s+çık|geri\s+dön|geri\s+git|go\s+back|exit\s+video)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
               !System.Text.RegularExpressions.Regex.IsMatch(userTaskContext, @"\b(kapat\w*|close|sekme\w*|tab)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    internal static bool ShouldCloseTabInsteadOfWholeBrowser(string? activeProcess, string? userTaskContext, string? explicitTargetName = null)
    {
        var proc = (activeProcess ?? string.Empty).Trim().ToLowerInvariant();
        if (proc is not ("chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi" or "arc"))
            return false;

        // If user explicitly targeted the browser itself (e.g. "Chrome'u kapat", "Google'ı kapat", "Tarayıcıyı kapat", "Pencereyi kapat", "Tüm sekmeleri kapat", "Hepsini kapat"), allow closing the browser window!
        const string browserWholeClosePattern = @"\b(chrome\w*|msedge|edge\w*|firefox\w*|brave\w*|opera\w*|vivaldi\w*|tarayıcı\w*|google'?[ıi]|pencere\w*|tüm\w*|hepsi\w*|bütün|tamamen|all\s+tabs|entire\s+browser|whole\s+window|close\s+window|close\s+browser)\b";
        if (!string.IsNullOrWhiteSpace(explicitTargetName) &&
            System.Text.RegularExpressions.Regex.IsMatch(explicitTargetName, browserWholeClosePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(userTaskContext) &&
            System.Text.RegularExpressions.Regex.IsMatch(userTaskContext, browserWholeClosePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return false;

        // Otherwise (e.g. "2048'i kapat", "bu oyunu kapat", "youtube'u kapat", "bunu kapat"), close ONLY the active tab!
        return !string.IsNullOrWhiteSpace(userTaskContext);
    }

    private async Task<ActionExecutionResult> ExecuteSingleActionAsync(DesktopAction action, ScreenSnapshot? snapshot, CancellationToken ct, bool turboMode = false, string? userTaskContext = null)
    {
        var type = (action.Type ?? string.Empty).Trim().ToLowerInvariant();
        var speed = _settings.MouseSpeed;

        try
        {
            switch (type)
            {
                case "ui_invoke":
                {
                    var (ok, msg) = _uia.TryInvokeControl(action.TargetName, action.TargetAutomationId, action.TargetControlType);
                    if (ok)
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                    if (!msg.Contains("has no InvokePattern", StringComparison.Ordinal))
                        return new() { Message = msg };
                    // Only a matched, focused control may fall back to a bounds click.
                    var (found, cx, cy) = _uia.TryGetElementCenter(action.TargetName, action.TargetAutomationId);
                    if (found)
                    {
                        using (EnterOverlayClickThrough())
                        {
                            ClickVisualFeedbackRequested?.Invoke(cx, cy, false);
                            await _input.ClickAsync(cx, cy, speed, ct: ct, expectedWindow: snapshot?.ActiveWindowHandle ?? IntPtr.Zero, turbo: turboMode).ConfigureAwait(false);
                            await Task.Delay(turboMode ? 5 : 15, ct).ConfigureAwait(false);
                        }
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Clicked UIA bounds ({cx},{cy}) for '{action.TargetName}'." };
                    }
                    return new ActionExecutionResult { Success = false, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "ui_set_value":
                {
                    var (ok, msg) = _uia.TrySetValue(action.TargetName, action.TargetAutomationId, action.Text ?? string.Empty);
                    if (ok)
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                    if (!string.IsNullOrEmpty(action.Text) && UiAutomationEngine.HasKeyboardFocus(action.TargetName, action.TargetAutomationId)
                        && msg.Contains("does not support writable", StringComparison.Ordinal))
                    {
                        await _input.TypeUnicodeTextAsync(action.Text, ct).ConfigureAwait(false);
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Typed text via SendInput fallback." };
                    }
                    return new ActionExecutionResult { Success = false, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "click":
                case "double_click":
                case "right_click":
                {
                    // Prefer UIA direct invoke if target_name provided and simple left click
                    if (type == "click" && (!string.IsNullOrWhiteSpace(action.TargetName) || !string.IsNullOrWhiteSpace(action.TargetAutomationId)))
                    {
                        var (uiaOk, uiaMsg) = _uia.TryInvokeControl(action.TargetName, action.TargetAutomationId, action.TargetControlType);
                        if (uiaOk)
                            return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.UiAutomation, Message = uiaMsg };
                    }

                    if (!action.X.HasValue || !action.Y.HasValue)
                        return new ActionExecutionResult { Success = false, Message = "Missing x/y coordinates for click." };

                    var (sx, sy) = _input.MapImageToScreen(action.X.Value, action.Y.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                    // Precision UIA center snap: when target_name/automation_id is supplied on a visual click and UIA finds
                    // that exact control nearby (<=220px), click its dead-center pixel (0px error!) instead of an approximation.
                    if (!string.IsNullOrWhiteSpace(action.TargetName) || !string.IsNullOrWhiteSpace(action.TargetAutomationId))
                    {
                        var (uFound, uCx, uCy) = _uia.TryGetElementCenter(action.TargetName, action.TargetAutomationId);
                        if (uFound && double.Hypot(uCx - sx, uCy - sy) <= 220)
                        {
                            sx = uCx;
                            sy = uCy;
                        }
                    }
                    // Temporarily make OverlayWindow hardware click-through (WS_EX_TRANSPARENT) so clicks at coordinates
                    // underneath the invisible-in-capture overlay pass 100% straight through to Chrome/VS Code/Explorer/Desktop underneath!
                    using (EnterOverlayClickThrough())
                    {
                        ClickVisualFeedbackRequested?.Invoke(sx, sy, type == "right_click");
                        await _input.ClickAsync(sx, sy, speed, rightClick: type == "right_click", doubleClick: type == "double_click", ct: ct, expectedWindow: IntPtr.Zero, turbo: turboMode).ConfigureAwait(false);
                        await Task.Delay(turboMode ? 3 : 8, ct).ConfigureAwait(false);
                    }
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.VisualComputerUse, Message = $"{type} at ({sx},{sy})." };
                }

                case "move":
                {
                    if (!action.X.HasValue || !action.Y.HasValue)
                        return new ActionExecutionResult { Success = false, Message = "Missing x/y for move." };
                    var (sx, sy) = _input.MapImageToScreen(action.X.Value, action.Y.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                    await _input.MoveMouseAsync(sx, sy, speed, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Moved cursor to ({sx},{sy})." };
                }

                case "drag":
                {
                    if (!action.X.HasValue || !action.Y.HasValue || !action.EndX.HasValue || !action.EndY.HasValue)
                        return new ActionExecutionResult { Success = false, Message = "Missing coordinates for drag." };
                    var (s1x, s1y) = _input.MapImageToScreen(action.X.Value, action.Y.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                    var (s2x, s2y) = _input.MapImageToScreen(action.EndX.Value, action.EndY.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                    using (EnterOverlayClickThrough())
                    {
                        await _input.DragAsync(s1x, s1y, s2x, s2y, speed, ct).ConfigureAwait(false);
                        await Task.Delay(15, ct).ConfigureAwait(false);
                    }
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Dragged ({s1x},{s1y}) -> ({s2x},{s2y})." };
                }

                case "scroll":
                {
                    using (EnterOverlayClickThrough())
                    {
                        if (action.X.HasValue && action.Y.HasValue)
                        {
                            var (sx, sy) = _input.MapImageToScreen(action.X.Value, action.Y.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                            await _input.MoveMouseAsync(sx, sy, speed, ct, turboMode).ConfigureAwait(false);
                        }
                        else
                        {
                            // Keep cursor still if it's ALREADY over the active external window (never jump mouse needlessly to empty space!);
                            // ONLY reposition to window center if cursor is over OverlayWindow, taskbar, or another window.
                            var (curX, curY) = _input.GetCursorPosition();
                            bool alreadyOnTarget = snapshot != null && snapshot.ActiveWindowHandle != IntPtr.Zero &&
                                                   NativeInputEngine.IsTargetPoint(snapshot.ActiveWindowHandle, curX, curY);
                            if (!alreadyOnTarget)
                            {
                                var center = snapshot != null
                                    ? (snapshot.VirtualLeft + snapshot.VirtualWidth / 2, snapshot.VirtualTop + snapshot.VirtualHeight / 2)
                                    : (960, 540);
                                await _input.MoveMouseAsync(center.Item1, center.Item2, MouseSpeedMode.Fast, ct, turboMode).ConfigureAwait(false);
                            }
                        }
                        // Windows MOUSEEVENTF_WHEEL: NEGATIVE = scroll DOWN, POSITIVE = scroll UP!
                        int magnitude = Math.Abs(action.DeltaY ?? 480);
                        if (magnitude < 120) magnitude = 360;
                        int dy;
                        var dir = (action.Direction ?? string.Empty).Trim().ToLowerInvariant();
                        if (dir == "down")
                            dy = -magnitude;
                        else if (dir == "up")
                            dy = magnitude;
                        else
                        {
                            var desc = (action.Description ?? string.Empty).ToLowerInvariant();
                            bool wantsUp = desc.Contains("up") || desc.Contains("yukarı");
                            bool wantsDown = desc.Contains("down") || desc.Contains("aşağı");
                            if (wantsDown && !wantsUp) dy = -magnitude;
                            else if (wantsUp && !wantsDown) dy = magnitude;
                            else dy = action.DeltaY.HasValue ? -action.DeltaY.Value : -480;
                        }
                        int dx = action.DeltaX ?? 0;
                    if (dir is "left" or "right")
                    {
                        dx = (dir == "left" ? -1 : 1) * Math.Abs(action.DeltaX ?? magnitude);
                        dy = 0;
                    }
                        ct.ThrowIfCancellationRequested();
                    _input.Scroll(dy, dx);
                        await Task.Delay(15, ct).ConfigureAwait(false);
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Scrolled {(dy < 0 ? "DOWN" : "UP")} ({Math.Abs(dy)} units)." };
                    }
                }

                case "continuous_scroll":
                {
                    // Runs smoothly locally ($0 API cost!) with optional exact interval_ms until user says "dur", presses Stop, or takes over!
                    var dir = (action.Direction ?? "down").Trim().ToLowerInvariant();
                    int wheelMag = Math.Clamp(Math.Abs(action.DeltaY ?? (action.IntervalMs.HasValue ? 650 : 240)), 120, 1400);
                    int wheelStep = dir == "up" ? wheelMag : -wheelMag;
                    int intervalMs = action.IntervalMs.HasValue
                        ? Math.Clamp(action.IntervalMs.Value, 150, 30000)
                        : (action.Speed ?? "medium").Trim().ToLowerInvariant() switch
                        {
                            "fast" => 150,
                            "slow" => 500,
                            _ => 280
                        };
                    if (action.X.HasValue && action.Y.HasValue)
                    {
                        var (sx, sy) = _input.MapImageToScreen(action.X.Value, action.Y.Value, snapshot, action.SourceImageWidth, action.SourceImageHeight);
                        await _input.MoveMouseAsync(sx, sy, speed, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var center = snapshot != null
                            ? (snapshot.VirtualLeft + snapshot.VirtualWidth / 2, snapshot.VirtualTop + snapshot.VirtualHeight / 2)
                            : (960, 540);
                        await _input.MoveMouseAsync(center.Item1, center.Item2, MouseSpeedMode.Fast, ct).ConfigureAwait(false);
                    }

                    int ticks = 0;
                    while (!ct.IsCancellationRequested)
                    {
                        if (!_settings.ComputerControlEnabled || _elevation.IsSecureDesktopActive() ||
                            (snapshot != null && ScreenCaptureEngine.GetActiveWindowInfo().Item1 != snapshot.ActiveWindowHandle))
                            return new() { Message = "Scrolling target changed." };
                        using (EnterOverlayClickThrough()) _input.Scroll(wheelStep, 0);
                        ticks++;
                        // Slice sleep into 100ms chunks so "dur" cancels in <100ms even during a 5-second interval!
                        int remaining = intervalMs;
                        while (remaining > 0 && !ct.IsCancellationRequested)
                        {
                            int slice = Math.Min(100, remaining);
                            await Task.Delay(slice, ct).ConfigureAwait(false);
                            remaining -= slice;
                        }
                    }
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Stopped continuous scroll after {ticks} ticks." };
                }

                case "type_text":
                case "type":
                {
                    await _input.TypeUnicodeTextAsync(action.Text ?? string.Empty, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Typed {(action.Text?.Length ?? 0)} chars." };
                }

                case "hotkey":
                case "keypress":
                case "key_press":
                {
                    var keys = action.Keys ?? (string.IsNullOrWhiteSpace(action.Text) ? new List<string>() : action.Text.Split('+', StringSplitOptions.RemoveEmptyEntries).ToList());
                    bool isCtrlW = keys.Any(k => k.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || k.Equals("Control", StringComparison.OrdinalIgnoreCase)) &&
                                   keys.Any(k => k.Equals("W", StringComparison.OrdinalIgnoreCase));
                    if (isCtrlW)
                    {
                        var (_, _, curProcW) = ScreenCaptureEngine.GetActiveWindowInfo();
                        if (ShouldGoBackInsteadOfClose(curProcW, userTaskContext))
                        {
                            await _input.PressHotkeyAsync(new[] { "Alt", "Left" }, ct).ConfigureAwait(false);
                            return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Navigated back (Alt+Left) instead of closing browser tab." };
                        }
                    }
                    // Never allow Alt+F4 to accidentally hit CB Desktop Agent's own overlay window
                    bool isAltF4 = keys.Any(k => k.Equals("Alt", StringComparison.OrdinalIgnoreCase)) &&
                                   keys.Any(k => k.Equals("F4", StringComparison.OrdinalIgnoreCase));
                    if (isAltF4)
                    {
                        var (curHwnd, curTitle, curProc) = ScreenCaptureEngine.GetActiveWindowInfo();
                        if (curProc.Equals("CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
                            return new ActionExecutionResult { Success = false, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = "Skipped Alt+F4 on agent overlay to prevent self-close." };
                        // NEVER send Alt+F4 when Windows Desktop / Taskbar has focus (triggers "Shut Down Windows" dialog!)
                        if (curTitle.Equals("Program Manager", StringComparison.OrdinalIgnoreCase) ||
                            (curProc.Equals("explorer", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(curTitle)))
                            return new ActionExecutionResult { Success = false, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = "Blocked Alt+F4 on Windows Desktop (would open Shut Down Windows dialog). Use close_all_windows with target_name instead." };
                        // Smart Browser Tab Guard: never wipe out the entire browser (and background music/tabs!) when user only asked to close one tab/game/site!
                        if (ShouldCloseTabInsteadOfWholeBrowser(curProc, userTaskContext))
                        {
                            await _input.PressHotkeyAsync(new[] { "Ctrl", "W" }, ct).ConfigureAwait(false);
                            return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Closed ONLY the active browser tab (Ctrl+W) to preserve other open tabs." };
                        }
                    }
                    await _input.PressHotkeyAsync(keys, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = $"Pressed {string.Join("+", keys)}." };
                }

                case "select_all":
                    await _input.PressHotkeyAsync(new[] { "Ctrl", "A" }, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Selected all (Ctrl+A)." };

                case "copy":
                    await _input.PressHotkeyAsync(new[] { "Ctrl", "C" }, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Copied (Ctrl+C)." };

                case "paste":
                    await _input.PressHotkeyAsync(new[] { "Ctrl", "V" }, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Pasted (Ctrl+V)." };

                case "delete_selection":
                    await _input.PressHotkeyAsync(new[] { "Backspace" }, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Deleted selection." };

                case "media_state":
                {
                    var manager = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct);
                    var sessions = manager.GetSessions();
                    if (sessions.Count != 1) return new() { Message = "No unique media session." };
                    var session = sessions[0];
                    var desired = action.Text == "play"
                        ? Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                        : Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
                    if (session.GetPlaybackInfo().PlaybackStatus != desired)
                    {
                        ct.ThrowIfCancellationRequested();
                        bool sent = await (action.Text == "play" ? session.TryPlayAsync() : session.TryPauseAsync()).AsTask(ct);
                        if (!sent) return new() { Message = "Media session rejected action." };
                        for (int i = 0; i < 8 && session.GetPlaybackInfo().PlaybackStatus != desired; i++)
                            await Task.Delay(50, ct);
                    }
                    return new() { Success = session.GetPlaybackInfo().PlaybackStatus == desired,
                        LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Media: {session.GetPlaybackInfo().PlaybackStatus}" };
                }
                case "open_app":
                {
                    var target = action.AppOrPath ?? action.Text ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(target))
                        return new ActionExecutionResult { Success = false, Message = "No app or path specified." };
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = target,
                        Arguments = action.Arguments ?? string.Empty,
                        UseShellExecute = true
                    });
                    var watch = Stopwatch.StartNew();
                    while (watch.ElapsedMilliseconds < 1500)
                    {
                        var (active, title, process) = ScreenCaptureEngine.GetActiveWindowInfo();
                        bool web = target.StartsWith("http", StringComparison.OrdinalIgnoreCase);
                        if (web ? process.ToLowerInvariant() is "chrome" or "msedge" or "firefox" or "brave" &&
                            (title.Contains(new Uri(target).Host.Replace("www.", "").Split('.')[0], StringComparison.OrdinalIgnoreCase))
                            : process.Equals(Path.GetFileNameWithoutExtension(target), StringComparison.OrdinalIgnoreCase) ||
                              (target == "calc.exe" && process.StartsWith("Calculator", StringComparison.OrdinalIgnoreCase)) ||
                              (target == "ms-settings:" && process.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase)))
                            return new() { Success = true, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Active: {title}" };
                        await Task.Delay(60, ct).ConfigureAwait(false);
                    }
                    return new() { Success = false, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = "Launch requested. Verify target before retrying." };
                }

                case "focus_window":
                {
                    var (ok, msg) = _uia.FocusWindowByTitle(action.TargetName ?? action.Text ?? string.Empty);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "maximize_window":
                {
                    var (ok, msg) = _uia.MaximizeWindow(action.TargetName);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "window_move":
                case "window_resize":
                {
                    var (ok, msg) = _uia.MoveOrResizeWindow(action.TargetName, action.X, action.Y, action.Width, action.Height);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "close_window":
                {
                    var (_, _, activeProc) = ScreenCaptureEngine.GetActiveWindowInfo();
                    if (ShouldGoBackInsteadOfClose(activeProc, userTaskContext))
                    {
                        await _input.PressHotkeyAsync(new[] { "Alt", "Left" }, ct).ConfigureAwait(false);
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Navigated back (Alt+Left) instead of closing browser tab." };
                    }
                    if (ShouldCloseTabInsteadOfWholeBrowser(activeProc, userTaskContext, action.TargetName))
                    {
                        await _input.PressHotkeyAsync(new[] { "Ctrl", "W" }, ct).ConfigureAwait(false);
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.NativeSendInput, Message = "Closed ONLY the active browser tab (Ctrl+W) to preserve other open tabs." };
                    }
                    var (ok, msg) = _uia.CloseWindow(action.TargetName);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "close_all_windows":
                {
                    var (ok, msg) = _uia.CloseAllWindowsMatching(action.TargetName ?? action.Text ?? string.Empty);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.UiAutomation, Message = msg };
                }

                case "copy_latest_download":
                {
                    var (ok, msg) = CopyLatestDownloadSafely(action.TargetName ?? action.Text ?? "desktop", action.Arguments);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = msg };
                }

                case "wait":
                {
                    int ms = Math.Clamp(action.WaitMs ?? 500, 50, 10000);
                    // Stream-aware early-wake wait:
                    // - Short waits (900..2999ms): wake immediately on first screen/window change (fast page load!).
                    // - Long waits (>=3000ms, e.g. AI reply streaming / download / render): wait until change STARTS and then STABILIZES (~900ms quiet)
                    //   so we wake in 1 clean turn the instant generation finishes instead of 5 premature 620ms wakes!
                    if (ms >= 900 && _settings.ScreenTrackingEnabled && snapshot != null)
                    {
                        bool waitForSettle = ms >= 3000;
                        var waitSw = Stopwatch.StartNew();
                        await Task.Delay(350, ct).ConfigureAwait(false);
                        var prevProbe = snapshot;
                        bool sawAnyChange = false;
                        long lastChangeMs = 0;

                        while (!ct.IsCancellationRequested && waitSw.ElapsedMilliseconds < ms)
                        {
                            var probe = await _screen.CaptureNowAsync(includeOcr: false, ct: ct).ConfigureAwait(false);
                            if (probe != null)
                            {
                                bool changedFromPrev = probe.ActiveWindowHandle != prevProbe.ActiveWindowHandle ||
                                    !string.Equals(probe.ActiveWindowTitle, prevProbe.ActiveWindowTitle, StringComparison.Ordinal) ||
                                    ScreenCaptureEngine.HasChanged(prevProbe, probe, []);

                                if (changedFromPrev)
                                {
                                    sawAnyChange = true;
                                    lastChangeMs = waitSw.ElapsedMilliseconds;
                                    prevProbe = probe;
                                    if (!waitForSettle)
                                    {
                                        await Task.Delay(Math.Min(220, Math.Max(0, ms - (int)waitSw.ElapsedMilliseconds)), ct).ConfigureAwait(false);
                                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Woke early on screen change after {waitSw.ElapsedMilliseconds}ms (budget {ms}ms)." };
                                    }
                                }
                                else if (waitForSettle && sawAnyChange && (waitSw.ElapsedMilliseconds - lastChangeMs) >= 900)
                                {
                                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Stream/render settled after {waitSw.ElapsedMilliseconds}ms (budget {ms}ms)." };
                                }
                            }
                            int rem = ms - (int)waitSw.ElapsedMilliseconds;
                            if (rem <= 0) break;
                            await Task.Delay(Math.Min(waitForSettle ? 250 : 200, rem), ct).ConfigureAwait(false);
                        }
                        return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Waited {waitSw.ElapsedMilliseconds}ms." };
                    }
                    await Task.Delay(ms, ct).ConfigureAwait(false);
                    return new ActionExecutionResult { Success = true, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = $"Waited {ms}ms." };
                }

                case "wait_for_screen_change":
                {
                    // $0 local reactive trigger: watches screen at ~7 FPS and wakes the millisecond the screen or window changes!
                    int timeoutMs = Math.Clamp(action.TimeoutMs ?? action.WaitMs ?? 2000, 200, 15000);
                    var startSw = Stopwatch.StartNew();
                    var baselineHwnd = snapshot?.ActiveWindowHandle ?? IntPtr.Zero;
                    // Seed baseline diff so we only detect changes AFTER this call begins
                    var baseline = snapshot ?? await _screen.CaptureNowAsync(false, ct);

                    while (!ct.IsCancellationRequested && startSw.ElapsedMilliseconds < timeoutMs)
                    {
                        await Task.Delay(140, ct).ConfigureAwait(false);
                        var probe = await _screen.CaptureNowAsync(includeOcr: false, ct: ct).ConfigureAwait(false);
                        if (probe != null && (baseline != null && ScreenCaptureEngine.HasChanged(baseline, probe, []) || (baselineHwnd != IntPtr.Zero && probe.ActiveWindowHandle != baselineHwnd)))
                        {
                            return new ActionExecutionResult
                            {
                                Success = true,
                                LayerUsed = ActionExecutionLayer.LocalSystemCommand,
                                Message = $"Screen change detected after {startSw.ElapsedMilliseconds}ms (diff={probe.ChangeRatioFromPrevious:P1}, win='{probe.ActiveWindowTitle}')."
                            };
                        }
                    }
                    return new ActionExecutionResult
                    {
                        Success = false,
                        LayerUsed = ActionExecutionLayer.LocalSystemCommand,
                        Message = $"No major screen change within {timeoutMs}ms; ready to re-inspect."
                    };
                }

                case "volume_up":
                {
                    var (ok, _, msg) = WasapiAudioEngine.AdjustMasterVolume(+0.12f);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = msg };
                }

                case "volume_down":
                {
                    var (ok, _, msg) = WasapiAudioEngine.AdjustMasterVolume(-0.12f);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = msg };
                }

                case "volume_mute":
                {
                    var (ok, _, msg) = WasapiAudioEngine.SetMasterMute();
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = msg };
                }

                case "set_volume":
                {
                    int pct = action.DeltaY ?? (int.TryParse(action.Text?.Replace("%", "").Trim(), out var p) ? p : 50);
                    var (ok, _, msg) = WasapiAudioEngine.SetMasterVolumePercent(pct);
                    return new ActionExecutionResult { Success = ok, LayerUsed = ActionExecutionLayer.LocalSystemCommand, Message = msg };
                }

                default:
                    return new ActionExecutionResult { Success = false, Message = $"Unsupported action type '{action.Type}'." };
            }
        }
        catch (OperationCanceledException)
        {
            return new ActionExecutionResult { Success = false, Message = "Action cancelled." };
        }
        catch (Exception ex)
        {
            return new ActionExecutionResult { Success = false, Message = $"Action error ({action.Type}): {ex.Message}" };
        }
    }

    internal static (bool Success, string Message) CopyLatestDownloadSafely(string destinationHint, string? extensionFilter = null, string? downloadsOverride = null)
    {
        try
        {
            var downloadsDir = !string.IsNullOrWhiteSpace(downloadsOverride)
                ? downloadsOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(downloadsDir))
                return (false, "Downloads folder not found.");

            var ext = (extensionFilter ?? string.Empty).Trim();
            if (ext.Length > 0 && !ext.StartsWith('.')) ext = "." + ext;

            var latest = new DirectoryInfo(downloadsDir)
                .EnumerateFiles()
                .Where(f => !f.Name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) &&
                            !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                            !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                            !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                .Where(f => ext.Length == 0 || f.Extension.Equals(ext, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest == null)
                return (false, $"No completed downloaded file found{(ext.Length > 0 ? $" matching '{ext}'" : "")} in Downloads.");

            string destDir;
            var hint = (destinationHint ?? "desktop").Trim();
            var hintLower = hint.ToLowerInvariant();
            if (hintLower is "desktop" or "masaüstü" or "masaustu" or "")
                destDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            else if (hintLower is "documents" or "belgeler")
                destDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            else if (Directory.Exists(hint))
            {
                // Restrict explicit directory paths to inside user profile so nothing touches system directories
                var fullDest = Path.GetFullPath(hint);
                var profileRoot = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                if (!fullDest.StartsWith(profileRoot, StringComparison.OrdinalIgnoreCase) &&
                    !fullDest.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                    return (false, "Destination folder must be inside user profile.");
                destDir = fullDest;
            }
            else
                destDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            Directory.CreateDirectory(destDir);
            string baseName = Path.GetFileNameWithoutExtension(latest.Name);
            string fileExt = latest.Extension;
            string destPath = Path.Combine(destDir, latest.Name);
            int suffix = 1;
            while (File.Exists(destPath) && suffix < 100)
                destPath = Path.Combine(destDir, $"{baseName} ({suffix++}){fileExt}");

            File.Copy(latest.FullName, destPath, overwrite: false);
            return (true, $"Copied '{latest.Name}' -> '{destPath}' safely.");
        }
        catch (Exception ex)
        {
            return (false, $"CopyLatestDownload error: {ex.Message}");
        }
    }

    private static OverlayClickThroughScope EnterOverlayClickThrough()
        => new(ScreenCaptureEngine.OverlayWindowHandle);

    /// <summary>
    /// Temporarily adds WS_EX_TRANSPARENT to OverlayWindow during synthetic mouse input (~20-50ms)
    /// so clicks, drags, and scrolls at coordinates behind the floating overlay pass 100% straight through
    /// to Chrome/VS Code/Explorer underneath—with zero flicker and zero accidental clicks on Mic/Control/Stop!
    /// </summary>
    private readonly struct OverlayClickThroughScope : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly int _originalExStyle;
        private readonly bool _modified;

        public OverlayClickThroughScope(IntPtr overlayHwnd)
        {
            IsAgentSynthesizingMouseInput = true;
            _hwnd = overlayHwnd;
            _originalExStyle = 0;
            _modified = false;

            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    _originalExStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
                    if ((_originalExStyle & WS_EX_TRANSPARENT) == 0)
                    {
                        SetWindowLong(_hwnd, GWL_EXSTYLE, _originalExStyle | WS_EX_TRANSPARENT);
                        _modified = true;
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_modified && _hwnd != IntPtr.Zero)
            {
                try { SetWindowLong(_hwnd, GWL_EXSTYLE, _originalExStyle); } catch { }
            }
            IsAgentSynthesizingMouseInput = false;
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
