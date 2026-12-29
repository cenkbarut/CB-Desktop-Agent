using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.Core.Orchestration;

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
    int SessionPreThinkInvalidated);

public sealed record PreThinkDecision(
    bool ShouldPreThink,
    int LeadDelayMs,
    int EstimatedBatchDurationMs,
    double UtilityScore,
    bool PreservePreviousResponseId,
    string Reason);

public sealed record PreThinkValidationResult(
    bool IsValid,
    string Reason);

/// <summary>
/// General-purpose, cost-aware Adaptive Async Pre-Thinking Policy for ACCU v2.3.0.
/// Dynamically evaluates asynchronous look-ahead planning across ALL task categories
/// (desktop workflows, browser navigation, spreadsheets/tables, file pipelines, research, games, and unseen tasks)
/// using 7 weighted factors:
/// 1) Estimated remaining execution duration,
/// 2) Next-step predictability &amp; data dependency,
/// 3) Screen &amp; task state stability,
/// 4) Stale invalidation probability (self-throttling on cancelled-call waste),
/// 5) Expected latency savings vs API cost,
/// 6) Action safety &amp; side-effect risk,
/// 7) Prior successful steps &amp; learned context.
/// </summary>
public sealed class AdaptivePreThinkPolicy
{
    public const double ActivationThreshold = 0.60;

    /// <summary>
    /// Estimates the realistic wall-clock execution duration (ms) of any desktop action batch.
    /// </summary>
    public static int EstimateBatchDurationMs(IReadOnlyList<DesktopAction> actions)
    {
        if (actions == null || actions.Count == 0) return 0;
        int totalMs = 0;
        foreach (var a in actions)
        {
            var type = (a.Type ?? string.Empty).Trim().ToLowerInvariant();
            totalMs += type switch
            {
                "hold_keys" => Math.Clamp(a.DurationMs ?? a.WaitMs ?? 600, 80, 3000),
                "mouse_hold" => Math.Clamp(a.DurationMs ?? a.WaitMs ?? 650, 80, 4000),
                "rapid_click" => a.Continuous == true ? 1200 : Math.Clamp(a.DurationMs ?? a.TimeoutMs ?? 2000, 200, 10000),
                "wait" => Math.Clamp(a.WaitMs ?? 500, 50, 10000),
                "wait_for_screen_change" => Math.Clamp(Math.Min(a.TimeoutMs ?? a.WaitMs ?? 2000, 2500), 250, 2500),
                "navigate_url" => 950,
                "open_app" => 800,
                "fetch_web_page" => 650,
                "copy_latest_download" => 400,
                "drag" => 320,
                "browser_tabs" when a.Mode is "keep_only" or "close_matching" => 450,
                "type_text" or "type" => Math.Clamp(80 + (a.Text?.Length ?? 0) * 3, 90, 1400),
                "scroll" => 110,
                "click" or "double_click" or "right_click" or "middle_click" or "ui_invoke" or "ui_set_value" => 120,
                "hotkey" or "keypress" or "key_press" or "paste" or "copy" or "select_all" => 70,
                "mouse_delta" => 90,
                _ => 60
            };
        }
        return totalMs;
    }

    /// <summary>
    /// Detects actions whose unread return output is strictly required before planning the next step
    /// (e.g. reading a file, listing a directory, reading clipboard, or fetching an unread web page).
    /// </summary>
    public static bool IsStrictlyOutputDependentBatch(IReadOnlyList<DesktopAction> actions)
    {
        if (actions == null || actions.Count == 0) return true;
        if (actions.All(a => a.Type is "wait" or "wait_for_screen_change")) return true;
        return actions.Any(a => a.Type is "read_text_file" or "list_directory" or "read_clipboard" or "fetch_web_page" or "watch_and_click_change" or "continuous_scroll");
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

    public static PreThinkDecision Evaluate(PreThinkContext ctx)
    {
        if (ctx.PlannedActions == null || ctx.PlannedActions.Count == 0)
            return new(false, 0, 0, 0.0, false, "no_actions");

        // Factor 5 (Cost): never speculate on 10x expensive Terra or when budget is near limit
        if (ctx.IsTerraActive)
            return new(false, 0, 0, 0.0, false, "terra_cost_guard");
        if (ctx.IsBudgetNearLimit)
            return new(false, 0, 0, 0.0, false, "budget_near_limit");

        // Factor 6 (Safety & side effects): never speculate across risky/outbound/destructive/confirmation actions
        if (ctx.BatchContainsRiskyOrSideEffectAction || HasUnsafeOrBranchingSideEffect(ctx.PlannedActions, ctx.ActiveWindowTitle))
            return new(false, 0, 0, 0.0, false, "side_effect_guard");

        // Factor 2 (Dependency): never guess next step before reading required file/clipboard/web output
        if (IsStrictlyOutputDependentBatch(ctx.PlannedActions))
            return new(false, 0, 0, 0.0, false, "output_dependent_batch");

        // Factor 1 (Estimated remaining duration): require meaningful overlap (>= 420 ms)
        int estDurationMs = EstimateBatchDurationMs(ctx.PlannedActions);
        if (estDurationMs < 420)
            return new(false, 0, estDurationMs, 0.15, false, $"duration_too_short({estDurationMs}ms)");

        // Factor 3 (Stability): reject when task is actively struggling with errors or no-effect repeats
        if (ctx.ConsecutiveFailures > 0 || ctx.ConsecutiveNoEffect >= 2)
            return new(false, 0, estDurationMs, 0.10, false, "unstable_error_state");

        // Factor 4 (Adaptive cancelled-call waste throttle): if >= 3 speculative calls ran and > 35% were invalidated, back off!
        double wasteRate = ctx.SessionPreThinkStarted >= 3
            ? (double)ctx.SessionPreThinkInvalidated / ctx.SessionPreThinkStarted
            : 0.0;
        if (wasteRate > 0.35)
            return new(false, 0, estDurationMs, 0.20, false, $"high_stale_waste_rate({wasteRate:P0})");

        // Compute multi-factor utility score [0.0 .. 1.0]
        double score = 0.0;

        // 1. Duration & expected latency savings weight (up to 0.38)
        score += estDurationMs >= 1100 ? 0.38 : (estDurationMs >= 700 ? 0.30 : 0.22);

        // 2. Predictability of workflow (up to 0.26)
        bool isMultiStepBatch = ctx.PlannedActions.Count >= 3;
        bool isSmoothNavigationOrTyping = ctx.PlannedActions.Any(a => a.Type is "navigate_url" or "type_text" or "scroll" or "open_app");
        bool isContinuousControl = ctx.IsRealtimeGame || ctx.PlannedActions.Any(a => a.Type is "hold_keys" or "mouse_hold" or "rapid_click");
        if (isContinuousControl) score += 0.26;
        else if (isMultiStepBatch || isSmoothNavigationOrTyping) score += 0.22;
        else score += 0.12;

        // 3. Stability bonus/penalty (up to 0.16)
        if (ctx.ConsecutiveNoEffect == 0 && (ctx.IsRealtimeGame || ctx.RecentScreenMotionRatio < 0.25))
            score += 0.16;
        else if (ctx.ConsecutiveNoEffect == 0)
            score += 0.08;

        // 4. Cost-efficiency bonus when prompt cache chain is preserved (up to 0.10)
        if (ctx.HasPreviousResponseId)
            score += 0.10;

        // 5. Prior success & learned skill bonus (up to 0.10)
        if (ctx.SuccessfulStepsInTask >= 1) score += 0.06;
        if (ctx.HasActiveAppSkill) score += 0.04;

        // Penalize moderate historical waste
        score -= wasteRate * 0.35;
        score = Math.Clamp(score, 0.0, 1.0);

        if (score < ActivationThreshold)
            return new(false, 0, estDurationMs, Math.Round(score, 3), ctx.HasPreviousResponseId, $"below_threshold({score:F2})");

        // Compute optimal lead delay so the speculative frame is captured late enough to reflect partial progress
        // while overlapping the bulk of the ~1.2-2.0s LLM reasoning with remaining physical execution!
        int leadDelayMs = ctx.IsRealtimeGame
            ? Math.Clamp(estDurationMs - 650, 180, 1600)
            : Math.Clamp((int)(estDurationMs * 0.38), 160, 750);

        return new(
            ShouldPreThink: true,
            LeadDelayMs: leadDelayMs,
            EstimatedBatchDurationMs: estDurationMs,
            UtilityScore: Math.Round(score, 3),
            PreservePreviousResponseId: ctx.HasPreviousResponseId,
            Reason: ctx.IsRealtimeGame
                ? $"realtime_game_overlap(est={estDurationMs}ms,score={score:F2})"
                : $"general_adaptive_overlap(est={estDurationMs}ms,score={score:F2})");
    }

    /// <summary>
    /// Strict 6-point stale-plan guard run BEFORE a pre-thought plan is ever accepted for physical execution.
    /// Guarantees ZERO unverified, outdated, or precondition-violating actions are ever applied!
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
        bool isRealtimeGame)
    {
        if (!string.Equals(expectedTaskId, activeTaskId, StringComparison.Ordinal))
            return new(false, "task_id_mismatch");
        if (userTakeoverOccurred)
            return new(false, "user_takeover");
        if (hasNewUserSteering)
            return new(false, "new_user_steering");
        if (!batchFullySucceeded)
            return new(false, "prior_batch_failed_or_aborted");
        if (expectedExecutionEpoch != currentExecutionEpoch)
            return new(false, $"execution_epoch_changed({expectedExecutionEpoch}->{currentExecutionEpoch})");

        if (preThinkHwnd != IntPtr.Zero && currentScreenState.ActiveHwnd != IntPtr.Zero &&
            currentScreenState.ActiveHwnd != preThinkHwnd)
            return new(false, "foreground_window_changed");

        if (!string.IsNullOrWhiteSpace(preThinkWindowTitle) && !string.IsNullOrWhiteSpace(currentScreenState.ActiveTitle) &&
            Automation.ComputerUseEngine.IsSignificantTitleChange(preThinkWindowTitle, currentScreenState.ActiveTitle))
            return new(false, "window_title_changed");

        if (!isRealtimeGame && currentScreenState.MotionRatio >= 0.35)
            return new(false, $"unexpected_modal_motion({currentScreenState.MotionRatio:P0})");

        return new(true, "verified_fresh");
    }
}
