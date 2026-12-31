using System.Collections.Concurrent;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.Core.Orchestration;

public enum PreThinkInvalidationKind
{
    PolicyFault,
    UserTakeover,
    NewUserSteering,
    ExpectedTransition,
    TaskEnded
}

/// <summary>
/// Thread-safe EWMA calibrator that continuously aligns predicted local action durations and cloud model
/// latency against real observed Windows execution timings (eliminates inflated static duration assumptions!).
/// </summary>
public sealed class AdaptiveExecutionCalibrator
{
    private const double Alpha = 0.30;
    private readonly ConcurrentDictionary<string, double> _actionMsEwma = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _latLock = new();
    private double _modelLatencyMsEwma = 2400.0;
    private double _captureOverheadMsEwma = 65.0;
    private double _nonHoldBatchBiasRatio = 1.0;

    public double ModelLatencyMsEwma
    {
        get { lock (_latLock) return _modelLatencyMsEwma; }
    }

    public double CaptureOverheadMsEwma
    {
        get { lock (_latLock) return _captureOverheadMsEwma; }
    }

    public double NonHoldBatchBiasRatio
    {
        get { lock (_latLock) return _nonHoldBatchBiasRatio; }
    }

    /// <summary>
    /// Calibrates real observed desktop batch duration against predicted batch duration so
    /// consistently fast UI batches never spawn zero-overlap speculative Pre-Think calls.
    /// </summary>
    public void RecordObservedBatchDuration(IReadOnlyList<DesktopAction>? actions, long actualBatchMs)
    {
        if (actions == null || actions.Count == 0 || actualBatchMs <= 0 || actualBatchMs > 25_000) return;
        bool hasExplicitDurationAction = actions.Any(a => a.Type is "hold_keys" or "mouse_hold" or "wait" or "wait_for_screen_change" or "rapid_click");
        if (hasExplicitDurationAction) return;

        int rawEst = 0;
        foreach (var a in actions) rawEst += EstimateActionDurationMs(a);
        if (rawEst <= 0) return;

        double ratio = Math.Clamp((double)actualBatchMs / rawEst, 0.35, 1.85);
        lock (_latLock)
            _nonHoldBatchBiasRatio = Math.Clamp(_nonHoldBatchBiasRatio * (1.0 - Alpha) + ratio * Alpha, 0.40, 1.75);
    }

    public void RecordActionDuration(string? actionType, long actualMs)
    {
        if (string.IsNullOrWhiteSpace(actionType) || actualMs <= 0 || actualMs > 20_000) return;
        var key = actionType.Trim().ToLowerInvariant();
        // Exclude variable-duration holds/waits/typing from single scalar per-type average (those use explicit params)
        if (key is "hold_keys" or "mouse_hold" or "wait" or "wait_for_screen_change" or "rapid_click" or "type_text" or "type")
            return;
        _actionMsEwma.AddOrUpdate(
            key,
            Math.Clamp(actualMs, 10, 4000),
            (_, prev) => Math.Clamp(prev * (1.0 - Alpha) + actualMs * Alpha, 10, 4000));
    }

    public void RecordModelLatency(long latencyMs)
    {
        if (latencyMs <= 0 || latencyMs > 45_000) return;
        lock (_latLock)
            _modelLatencyMsEwma = Math.Clamp(_modelLatencyMsEwma * (1.0 - Alpha) + latencyMs * Alpha, 400.0, 15_000.0);
    }

    public void RecordCaptureOverhead(long captureMs)
    {
        if (captureMs <= 0 || captureMs > 3000) return;
        lock (_latLock)
            _captureOverheadMsEwma = Math.Clamp(_captureOverheadMsEwma * (1.0 - Alpha) + captureMs * Alpha, 15.0, 600.0);
    }

    public int EstimateActionDurationMs(DesktopAction a)
    {
        var type = (a.Type ?? string.Empty).Trim().ToLowerInvariant();
        switch (type)
        {
            case "hold_keys":
                return Math.Clamp(a.DurationMs ?? a.WaitMs ?? 600, 80, 3000);
            case "mouse_hold":
                return Math.Clamp(a.DurationMs ?? a.WaitMs ?? 650, 80, 4000);
            case "rapid_click":
                return a.Continuous == true ? 1200 : Math.Clamp(a.DurationMs ?? a.TimeoutMs ?? 2000, 200, 10000);
            case "wait":
                return Math.Clamp(a.WaitMs ?? 500, 50, 10000);
            case "wait_for_screen_change":
                return Math.Clamp(Math.Min(a.TimeoutMs ?? a.WaitMs ?? 2000, 2500), 250, 2500);
            case "type_text":
            case "type":
            {
                int len = a.Text?.Length ?? 0;
                bool keystrokes = string.Equals(a.Mode, "keystrokes", StringComparison.OrdinalIgnoreCase);
                // Realistic Windows SendInput pacing (v2.2.0+ Stopwatch batching):
                // fast Unicode paste/batched typing ~0.18ms/char + 45ms setup; keystrokes ~1.8ms/char + 35ms.
                int est = keystrokes
                    ? 35 + (int)Math.Round(len * 1.8)
                    : (len <= 120 ? 45 + (int)Math.Round(len * 0.85) : 65 + (int)Math.Round(len * 0.16));
                return Math.Clamp(est, 45, 2200);
            }
        }

        if (_actionMsEwma.TryGetValue(type, out double calibrated))
            return (int)Math.Round(calibrated);

        return DefaultActionDurationMs(type, a);
    }

    public int EstimateBatchDurationMs(IReadOnlyList<DesktopAction>? actions)
    {
        if (actions == null || actions.Count == 0) return 0;
        int totalMs = 0;
        bool hasExplicitDurationAction = false;
        foreach (var a in actions)
        {
            totalMs += EstimateActionDurationMs(a);
            if (a.Type is "hold_keys" or "mouse_hold" or "wait" or "wait_for_screen_change" or "rapid_click")
                hasExplicitDurationAction = true;
        }
        if (!hasExplicitDurationAction)
            totalMs = (int)Math.Round(totalMs * NonHoldBatchBiasRatio);
        return Math.Max(1, totalMs);
    }

    internal static int DefaultActionDurationMs(string type, DesktopAction a) => type switch
    {
        "navigate_url" => 950,
        "open_app" => 800,
        "fetch_web_page" => 650,
        "copy_latest_download" => 400,
        "drag" => 260,
        "browser_tabs" when a.Mode is "keep_only" or "close_matching" => 380,
        "scroll" => 70,
        "click" or "double_click" or "right_click" or "middle_click" or "ui_invoke" or "ui_set_value" => 55,
        "hotkey" or "keypress" or "key_press" or "paste" or "copy" or "select_all" => 32,
        "mouse_delta" => 75,
        _ => 45
    };
}

/// <summary>
/// Sliding-window circuit breaker with cooldown &amp; controlled re-probing (replaces permanent task-long lockout!).
/// Strictly separates true PolicyFault invalidations from benign UserTakeover / NewUserSteering / ExpectedTransition events.
/// </summary>
public sealed class AdaptivePreThinkTracker
{
    private const int WindowSize = 8;
    private const int MinSamplesForThrottle = 4;
    private const double FaultRateThreshold = 0.45;
    private readonly Queue<bool> _recentPolicyOutcomes = new(); // true = consumed & valid, false = PolicyFault
    private readonly Queue<long> _recentSteeringCancelTicksMs = new();
    private int _cooldownSkipsRemaining;
    private int _steeringBurstSkipsRemaining;
    private int _consecutiveTrips;
    private int _totalPolicyFaults;
    private int _totalConsumed;

    public int PolicySamples => _recentPolicyOutcomes.Count;
    public int PolicyFaultCount => _recentPolicyOutcomes.Count(ok => !ok);
    public double RecentPolicyFaultRate => _recentPolicyOutcomes.Count == 0
        ? 0.0
        : (double)PolicyFaultCount / _recentPolicyOutcomes.Count;
    public int CooldownSkipsRemaining => _cooldownSkipsRemaining;
    public int SteeringBurstSkipsRemaining => _steeringBurstSkipsRemaining;
    public int TotalConsumed => _totalConsumed;
    public int TotalPolicyFaults => _totalPolicyFaults;

    public void RecordConsumedSuccess()
    {
        _totalConsumed++;
        EnqueueOutcome(true);
        _cooldownSkipsRemaining = 0;
        _steeringBurstSkipsRemaining = 0;
        _consecutiveTrips = 0;
    }

    /// <summary>
    /// Tracks rapid live user steering bursts separately from PolicyFaults:
    /// when 2+ live steering cancellations happen inside ~3.5x model latency, briefly pauses
    /// speculation for 1-2 turns to prevent cancelled-HTTP waste, then auto-resumes on steady play.
    /// </summary>
    public void RecordSteeringBurstCancellation(long? nowTickMs = null, double expectedModelLatMs = 2400.0)
    {
        long now = nowTickMs ?? Environment.TickCount64;
        long windowMs = (long)Math.Clamp(expectedModelLatMs * 3.5, 6_000.0, 14_000.0);
        _recentSteeringCancelTicksMs.Enqueue(now);
        while (_recentSteeringCancelTicksMs.Count > 0 && now - _recentSteeringCancelTicksMs.Peek() > windowMs)
            _recentSteeringCancelTicksMs.Dequeue();
        if (_recentSteeringCancelTicksMs.Count >= 2)
            _steeringBurstSkipsRemaining = Math.Min(2, _recentSteeringCancelTicksMs.Count - 1);
    }

    public void RecordInvalidation(PreThinkInvalidationKind kind)
    {
        // Only true policy faults (stale screen/modal/prior-batch failure) penalize the policy window!
        if (kind != PreThinkInvalidationKind.PolicyFault)
            return;

        _totalPolicyFaults++;
        EnqueueOutcome(false);

        if (_recentPolicyOutcomes.Count >= MinSamplesForThrottle && RecentPolicyFaultRate > FaultRateThreshold)
        {
            _consecutiveTrips = Math.Min(3, _consecutiveTrips + 1);
            _cooldownSkipsRemaining = Math.Min(6, _consecutiveTrips * 2); // 2 -> 4 -> 6 eligible batches, then re-probe!
        }
    }

    /// <summary>
    /// Checks whether the sliding-window breaker allows scheduling; during cooldown, decrements the skip budget
    /// on each eligible batch so Pre-Think automatically re-enables and probes fresh conditions!
    /// </summary>
    public bool TryAllowEligibleBatch(out string? blockReason)
    {
        if (_steeringBurstSkipsRemaining > 0)
        {
            int left = _steeringBurstSkipsRemaining--;
            blockReason = $"steering_burst_cooldown(skipsLeft={left})";
            return false;
        }
        if (_cooldownSkipsRemaining > 0)
        {
            int left = _cooldownSkipsRemaining--;
            blockReason = $"sliding_cooldown_active(faultRate={RecentPolicyFaultRate:P0},skipsLeft={left})";
            return false;
        }
        blockReason = null;
        return true;
    }

    private void EnqueueOutcome(bool ok)
    {
        _recentPolicyOutcomes.Enqueue(ok);
        while (_recentPolicyOutcomes.Count > WindowSize)
            _recentPolicyOutcomes.Dequeue();
    }
}

public sealed record PreThinkContext(
    string TaskId,
    int StepIndex,
    IReadOnlyList<DesktopAction> PlannedActions,
    string ActiveWindowTitle,
    string ActiveProcessName,
    bool IsContinuousLoop,
    bool IsRealtimeGame,
    bool IsTerraActive,
    bool IsBudgetNearLimit,
    int ConsecutiveNoEffect,
    int ConsecutiveFailures,
    int SuccessfulStepsInTask,
    double RecentScreenMotionRatio,
    bool HasActiveAppSkill,
    bool HasPreviousResponseId,
    bool BatchContainsRiskyOrSideEffectAction,
    int SessionPreThinkStarted,
    int SessionPreThinkInvalidated,
    AdaptiveExecutionCalibrator? Calibrator = null,
    AdaptivePreThinkTracker? Tracker = null,
    double? ModelLatencyMsEstimate = null,
    bool IsCompactionImminent = false,
    bool IsTurnBasedStrategy = false);

public sealed record PreThinkDecision(
    bool ShouldPreThink,
    int LeadDelayMs,
    int EstimatedBatchDurationMs,
    double UtilityScore,
    bool PreservePreviousResponseId,
    string Reason,
    int ExpectedOverlapMs = 0);

public sealed record PreThinkValidationResult(
    bool IsValid,
    string Reason,
    PreThinkInvalidationKind InvalidationKind = PreThinkInvalidationKind.PolicyFault);

/// <summary>
/// General-purpose, EWMA-calibrated, cost-aware Adaptive Async Pre-Thinking Policy for ACCU v2.3.1.
/// Dynamically overlaps cloud planning with safe, non-context-switching local execution across ANY workflow
/// (desktop, browser, tables/docs, forms, games, unseen tasks) ONLY when calibrated net overlap benefit is positive
/// and stale/duplicate risk is low.
/// </summary>
public sealed class AdaptivePreThinkPolicy
{
    public const double ActivationThreshold = 0.58;

    /// <summary>
    /// Estimates wall-clock execution duration (ms) of any desktop action batch using calibrated EWMA timings
    /// when a calibrator is supplied, or realistic calibrated Windows defaults otherwise.
    /// </summary>
    public static int EstimateBatchDurationMs(IReadOnlyList<DesktopAction> actions, AdaptiveExecutionCalibrator? calibrator = null)
    {
        if (actions == null || actions.Count == 0) return 0;
        if (calibrator != null)
            return calibrator.EstimateBatchDurationMs(actions);

        var defaultCal = new AdaptiveExecutionCalibrator();
        return defaultCal.EstimateBatchDurationMs(actions);
    }

    /// <summary>
    /// Detects actions whose unread return output is strictly required before planning the next step.
    /// </summary>
    public static bool IsStrictlyOutputDependentBatch(IReadOnlyList<DesktopAction> actions)
    {
        if (actions == null || actions.Count == 0) return true;
        if (actions.All(a => a.Type is "wait" or "wait_for_screen_change")) return true;
        return actions.Any(a => a.Type is "read_text_file" or "list_directory" or "read_clipboard" or "fetch_web_page" or "watch_and_click_change" or "continuous_scroll");
    }

    /// <summary>
    /// Detects context/page/window transition actions whose explicit goal is to load a NEW screen or window
    /// (e.g. navigate_url, open_app, focus_window, browser_tabs switch). Speculating from the OLD screen while
    /// navigating guarantees either stale invalidation (window_title_changed) or duplicate actions!
    /// </summary>
    public static bool IsStateTransitionOrContextShiftBatch(IReadOnlyList<DesktopAction> actions)
    {
        if (actions == null || actions.Count == 0) return true;
        foreach (var a in actions)
        {
            var type = (a.Type ?? string.Empty).Trim().ToLowerInvariant();
            if (type is "navigate_url" or "open_app" or "focus_window" or "close_window" or "close_all_windows")
                return true;
            if (type == "browser_tabs" && a.Mode is "switch" or "close_matching" or "keep_only")
                return true;
            if (type is "hotkey" or "keypress" or "key_press" && a.Keys is { Count: > 0 })
            {
                var joined = string.Join("+", a.Keys).ToLowerInvariant();
                if (joined is "alt+tab" or "ctrl+w" or "ctrl+t" or "ctrl+r" or "f5" or "alt+left" or "alt+right" or "ctrl+o" or "ctrl+shift+s" or "f12")
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Detects side-effecting, branching, or destructive actions where speculative cloud planning is unsafe.
    /// </summary>
    public static bool HasUnsafeOrBranchingSideEffect(IReadOnlyList<DesktopAction> actions, string? windowTitle)
    {
        if (actions == null || actions.Count == 0) return true;
        foreach (var a in actions)
        {
            if (a.Type is "close_window" or "close_all_windows" or "delete_selection" or "write_text_file" or "copy_latest_download")
                return true;
            if (a.Type is "click" or "ui_invoke" &&
                !string.IsNullOrWhiteSpace(a.TargetName) &&
                System.Text.RegularExpressions.Regex.IsMatch(a.TargetName,
                    @"(?i)\b(send|gönder|pay|ödeme|checkout|delete|sil|submit|publish|yayınla|confirm|onayla|buy|satın)\b",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(windowTitle) &&
            System.Text.RegularExpressions.Regex.IsMatch(windowTitle,
                @"(?i)\b(checkout|payment|ödeme|bank\w*|mail|gmail|outlook|whatsapp|telegram|discord)\b",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            return true;

        return false;
    }

    internal static bool HasUnseenUiTransitionWait(IReadOnlyList<DesktopAction> actions, double expectedModelLatencyMs)
    {
        bool inputMayChangeUi = false;
        foreach (var action in actions)
        {
            switch (action.Type.ToLowerInvariant())
            {
                case "wait_for_screen_change":
                    return true;
                case "wait" when inputMayChangeUi && action.WaitMs >= expectedModelLatencyMs:
                    return true;
                default:
                    inputMayChangeUi = IsUiTransitionTrigger(action);
                    break;
            }
        }
        return false;
    }

    internal static bool IsUiTransitionTrigger(DesktopAction action)
        => action.Type.ToLowerInvariant() is "click" or "double_click" or "right_click" or "ui_invoke" or "hotkey";

    public static PreThinkDecision Evaluate(PreThinkContext ctx)
    {
        if (ctx.PlannedActions == null || ctx.PlannedActions.Count == 0)
            return new(false, 0, 0, 0.0, false, "no_actions");

        // Cost & budget guard
        if (ctx.IsTerraActive)
            return new(false, 0, 0, 0.0, false, "terra_cost_guard");
        if (ctx.IsBudgetNearLimit)
            return new(false, 0, 0, 0.0, false, "budget_near_limit");

        // Safety & side-effect guard
        if (ctx.BatchContainsRiskyOrSideEffectAction || HasUnsafeOrBranchingSideEffect(ctx.PlannedActions, ctx.ActiveWindowTitle))
            return new(false, 0, 0, 0.0, false, "side_effect_guard");

        // Output dependency guard
        if (IsStrictlyOutputDependentBatch(ctx.PlannedActions))
            return new(false, 0, 0, 0.0, false, "output_dependent_batch");

        // State/page transition guard (eliminates navigate_url/open_app vs window_title_changed self-contradiction!)
        if (IsStateTransitionOrContextShiftBatch(ctx.PlannedActions))
            return new(false, 0, 0, 0.0, false, "state_transition_batch");

        // Compaction lifecycle guard: if the next turn will reset/compact the response chain, skip scheduling
        // a doomed speculative call tied to the soon-to-be-discarded previous_response_id (zero waste & zero cache bust!)
        if (ctx.IsCompactionImminent)
            return new(false, 0, 0, 0.0, false, "compaction_imminent");

        // Non-game UI transition wait guard: click/invoke + wait_for_screen_change on standard apps/browsers
        // explicitly waits for an unseen menu/dialog/download to appear; speculating before it renders is doomed!
        // Turn-based strategy games (Chess) and realtime games still preserve full parallel overlap!
        if (!ctx.IsRealtimeGame && !ctx.IsTurnBasedStrategy &&
            HasUnseenUiTransitionWait(ctx.PlannedActions, ctx.ModelLatencyMsEstimate ?? ctx.Calibrator?.ModelLatencyMsEwma ?? 2400.0))
            return new(false, 0, 0, 0.0, false, "expected_ui_transition_wait");

        // Stability guard
        if (ctx.ConsecutiveFailures > 0 || ctx.ConsecutiveNoEffect >= 2)
            return new(false, 0, 0, 0.10, false, "unstable_error_state");

        // Calibrated execution duration & expected model latency
        int estDurationMs = EstimateBatchDurationMs(ctx.PlannedActions, ctx.Calibrator);
        double expectedModelLatMs = ctx.ModelLatencyMsEstimate
            ?? ctx.Calibrator?.ModelLatencyMsEwma
            ?? 2400.0;
        int captureOverheadMs = (int)Math.Round(ctx.Calibrator?.CaptureOverheadMsEwma ?? 65.0);

        // Compute recent policy fault rate (preferring sliding-window tracker; fallback to legacy counters for unit-test compatibility)
        double faultRate;
        if (ctx.Tracker != null)
        {
            if (!ctx.Tracker.TryAllowEligibleBatch(out var cdReason))
                return new(false, 0, estDurationMs, 0.20, false, cdReason ?? "sliding_cooldown_active");
            faultRate = ctx.Tracker.PolicySamples >= 3 ? ctx.Tracker.RecentPolicyFaultRate : 0.0;
        }
        else
        {
            faultRate = ctx.SessionPreThinkStarted >= 4
                ? (double)ctx.SessionPreThinkInvalidated / ctx.SessionPreThinkStarted
                : 0.0;
            if (ctx.SessionPreThinkStarted >= 4 && faultRate > 0.45)
                return new(false, 0, estDurationMs, 0.20, false, $"high_stale_waste_rate({faultRate:P0})");
        }

        // Adaptive lead delay computed from real measured model latency, capture overhead, batch duration,
        // and recent volatility (never tied to a rigid static 850ms ceiling!):
        // aims to finish speculative cloud reasoning right as the local batch finishes so neither AI nor motor waits.
        bool hasContinuousHold = ctx.PlannedActions.Any(a => a.Type is "hold_keys" or "mouse_hold");
        int leadDelayMs;
        if (ctx.IsRealtimeGame || hasContinuousHold)
        {
            double coverageTarget = Math.Clamp(0.86 - (faultRate * 0.25), 0.62, 0.88);
            int targetLead = (int)Math.Round(estDurationMs - (expectedModelLatMs * coverageTarget) - captureOverheadMs);
            int minAdaptiveLead = (int)Math.Round(Math.Clamp(estDurationMs * 0.12, 110.0, 260.0));
            int maxAdaptiveLead = (int)Math.Round(Math.Clamp(estDurationMs * 0.32, 240.0, 560.0));
            leadDelayMs = Math.Clamp(targetLead, minAdaptiveLead, maxAdaptiveLead);
        }
        else
        {
            double baseRatio = 0.24 + (faultRate * 0.12) + (Math.Clamp(ctx.RecentScreenMotionRatio, 0.0, 0.4) * 0.15);
            leadDelayMs = Math.Clamp((int)Math.Round(estDurationMs * baseRatio), 110, 480);
        }

        // True expected parallel overlap (ms): time the cloud request actually runs concurrently with remaining local execution!
        int remainingAfterCaptureMs = Math.Max(0, estDurationMs - leadDelayMs - captureOverheadMs);
        int expectedOverlapMs = Math.Min(remainingAfterCaptureMs, (int)Math.Round(expectedModelLatMs));

        // Dynamic minimum beneficial overlap (NOT a hardcoded 900ms cutoff or app list!):
        // Scales smoothly with observed model latency and recent fault rate so we overlap whenever real savings outweigh stale risk.
        double dynamicMinOverlap = Math.Clamp(expectedModelLatMs * 0.12, 200.0, 440.0) + (faultRate * 320.0);
        if (ctx.IsRealtimeGame || hasContinuousHold)
            dynamicMinOverlap *= 0.85;

        if (expectedOverlapMs < dynamicMinOverlap)
            return new(false, 0, estDurationMs, 0.20, ctx.HasPreviousResponseId,
                $"insufficient_net_overlap(est={estDurationMs}ms,overlap={expectedOverlapMs}ms<min={(int)Math.Round(dynamicMinOverlap)}ms)",
                expectedOverlapMs);

        // Multi-factor dynamic utility score [0.0 .. 1.0]
        double score = 0.0;

        // 1. Expected overlap savings ratio & absolute savings (up to 0.42)
        double overlapRatio = expectedModelLatMs > 0 ? Math.Clamp(expectedOverlapMs / expectedModelLatMs, 0.0, 1.0) : 0.0;
        score += Math.Min(0.42, 0.16 + overlapRatio * 0.38 + (expectedOverlapMs >= 700 ? 0.10 : 0.0));

        // 2. Workflow predictability (up to 0.24)
        bool isMultiStepBatch = ctx.PlannedActions.Count >= 3;
        bool isSmoothEditOrMotion = ctx.PlannedActions.Any(a => a.Type is "type_text" or "type" or "drag" or "scroll" or "hold_keys" or "mouse_hold");
        if (ctx.IsRealtimeGame || hasContinuousHold) score += 0.24;
        else if (isMultiStepBatch || isSmoothEditOrMotion) score += 0.20;
        else score += 0.12;

        // 3. Stability bonus (up to 0.16)
        if (ctx.ConsecutiveNoEffect == 0 && (ctx.IsRealtimeGame || ctx.RecentScreenMotionRatio < 0.25))
            score += 0.16;
        else if (ctx.ConsecutiveNoEffect == 0)
            score += 0.08;

        // 4. Prompt-cache continuity bonus (up to 0.10)
        if (ctx.HasPreviousResponseId)
            score += 0.10;

        // 5. Prior progress & semantic skill bonus (up to 0.08)
        if (ctx.SuccessfulStepsInTask >= 1) score += 0.05;
        if (ctx.HasActiveAppSkill) score += 0.03;

        // Penalty proportional to recent policy faults
        score -= faultRate * 0.40;
        score = Math.Clamp(score, 0.0, 1.0);

        if (score < ActivationThreshold)
            return new(false, 0, estDurationMs, Math.Round(score, 3), ctx.HasPreviousResponseId,
                $"below_threshold(score={score:F2},est={estDurationMs}ms,overlap={expectedOverlapMs}ms)",
                expectedOverlapMs);

        return new(
            ShouldPreThink: true,
            LeadDelayMs: leadDelayMs,
            EstimatedBatchDurationMs: estDurationMs,
            UtilityScore: Math.Round(score, 3),
            PreservePreviousResponseId: ctx.HasPreviousResponseId,
            Reason: ctx.IsRealtimeGame || hasContinuousHold
                ? $"realtime_adaptive_overlap(est={estDurationMs}ms,overlap={expectedOverlapMs}ms,score={score:F2})"
                : $"general_adaptive_overlap(est={estDurationMs}ms,overlap={expectedOverlapMs}ms,score={score:F2})",
            ExpectedOverlapMs: expectedOverlapMs);
    }

    /// <summary>
    /// Strict multi-invariant stale-plan guard run BEFORE a pre-thought plan is ever accepted for physical execution.
    /// Categorizes rejections into PolicyFault vs UserTakeover / NewUserSteering / ExpectedTransition so benign
    /// interruptions never lock out future parallel pre-thinking!
    /// </summary>
    public static PreThinkValidationResult ValidateBeforeConsume(
        string expectedTaskId,
        string activeTaskId,
        long expectedExecutionEpoch,
        long currentExecutionEpoch,
        IntPtr preThinkHwnd,
        string preThinkWindowTitle,
        ScreenStateSnapshot currentScreenState,
        bool batchFullySucceeded,
        bool userTakeoverOccurred,
        bool hasNewUserSteering,
        bool isRealtimeGame,
        long preThinkCapturedScreenEpoch = 0,
        bool semanticContextChanged = false)
    {
        if (!string.Equals(expectedTaskId, activeTaskId, StringComparison.Ordinal))
            return new(false, "task_id_mismatch", PreThinkInvalidationKind.TaskEnded);
        if (userTakeoverOccurred)
            return new(false, "user_takeover", PreThinkInvalidationKind.UserTakeover);
        if (hasNewUserSteering)
            return new(false, "new_user_steering", PreThinkInvalidationKind.NewUserSteering);
        if (!batchFullySucceeded)
            return new(false, "prior_batch_failed_or_aborted", PreThinkInvalidationKind.PolicyFault);
        if (expectedExecutionEpoch != currentExecutionEpoch)
            return new(false, $"execution_epoch_changed({expectedExecutionEpoch}->{currentExecutionEpoch})", PreThinkInvalidationKind.PolicyFault);

        if (preThinkHwnd != IntPtr.Zero && currentScreenState.ActiveHwnd != IntPtr.Zero &&
            currentScreenState.ActiveHwnd != preThinkHwnd)
            return new(false, "foreground_window_changed", PreThinkInvalidationKind.PolicyFault);

        if (!string.IsNullOrWhiteSpace(preThinkWindowTitle) && !string.IsNullOrWhiteSpace(currentScreenState.ActiveTitle) &&
            Automation.ComputerUseEngine.IsSignificantTitleChange(preThinkWindowTitle, currentScreenState.ActiveTitle))
            return new(false, "window_title_changed", PreThinkInvalidationKind.PolicyFault);

        if (semanticContextChanged)
            return new(false, "semantic_context_changed", PreThinkInvalidationKind.PolicyFault);

        bool isSustainedAmbientMotion = currentScreenState.ContinuousMotionStreak >= 2;
        if (!isRealtimeGame && !isSustainedAmbientMotion && currentScreenState.MotionRatio >= 0.35)
            return new(false, $"unexpected_modal_motion({currentScreenState.MotionRatio:P0})", PreThinkInvalidationKind.PolicyFault);

        // Guard against major late-arriving non-realtime page/dialog redraws after capture (even when title stayed identical!)
        if (!isRealtimeGame && !isSustainedAmbientMotion && preThinkCapturedScreenEpoch > 0 &&
            currentScreenState.Epoch > preThinkCapturedScreenEpoch + 3 &&
            currentScreenState.MotionRatio >= 0.20)
            return new(false, $"post_capture_screen_shift(epoch {preThinkCapturedScreenEpoch}->{currentScreenState.Epoch},motion={currentScreenState.MotionRatio:P0})", PreThinkInvalidationKind.PolicyFault);

        return new(true, "verified_fresh");
    }
}
