using System.Text.Json.Serialization;

namespace CBDesktopAgent.Core.Models;

public sealed class DesktopAction
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty; // click, double_click, right_click, move, drag, scroll, type_text, hotkey, key_press, wait, open_app, focus_window, window_resize, window_move, close_window, ui_invoke, ui_set_value, copy, paste, select_all, delete_selection, file_op

    [JsonPropertyName("x")]
    public int? X { get; set; }

    [JsonPropertyName("y")]
    public int? Y { get; set; }

    [JsonPropertyName("end_x")]
    public int? EndX { get; set; }

    [JsonPropertyName("end_y")]
    public int? EndY { get; set; }

    [JsonPropertyName("delta_x")]
    public int? DeltaX { get; set; }

    [JsonPropertyName("delta_y")]
    public int? DeltaY { get; set; }

    [JsonPropertyName("direction")]
    public string? Direction { get; set; } // down, up, left, right

    [JsonPropertyName("speed")]
    public string? Speed { get; set; } // slow, medium, fast

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("keys")]
    public List<string>? Keys { get; set; }

    [JsonPropertyName("target_name")]
    public string? TargetName { get; set; }

    [JsonPropertyName("target_automation_id")]
    public string? TargetAutomationId { get; set; }

    [JsonPropertyName("target_control_type")]
    public string? TargetControlType { get; set; }

    [JsonPropertyName("app_or_path")]
    public string? AppOrPath { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }

    [JsonPropertyName("wait_ms")]
    public int? WaitMs { get; set; }

    [JsonPropertyName("timeout_ms")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("duration_ms")]
    public int? DurationMs { get; set; }

    [JsonPropertyName("button")]
    public string? Button { get; set; }

    [JsonPropertyName("steps")]
    public int? Steps { get; set; }

    [JsonPropertyName("continuous")]
    public bool? Continuous { get; set; }

    [JsonPropertyName("interval_ms")]
    public int? IntervalMs { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("offset")]
    public int? Offset { get; set; }

    [JsonPropertyName("new_tab")]
    public bool? NewTab { get; set; }

    [JsonPropertyName("tab_index")]
    public int? TabIndex { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("expected_effect")]
    public string? ExpectedEffect { get; set; }

    [JsonPropertyName("source_image_width")]
    public int? SourceImageWidth { get; set; }

    [JsonPropertyName("source_image_height")]
    public int? SourceImageHeight { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; } // write_text_file: create/overwrite/append/replace; type_text: keystrokes/auto; watch_and_click_change: centroid/fixed; browser_tabs: list/switch/close_matching/keep_only

    [JsonPropertyName("repeat_count")]
    public int? RepeatCount { get; set; }

    [JsonPropertyName("click_first_x")]
    public int? ClickFirstX { get; set; }

    [JsonPropertyName("click_first_y")]
    public int? ClickFirstY { get; set; }

    [JsonPropertyName("wait_transitions")]
    public int? WaitTransitions { get; set; }

    [JsonPropertyName("keep_tabs")]
    public List<string>? KeepTabs { get; set; }

    [JsonPropertyName("target_tabs")]
    public List<string>? TargetTabs { get; set; }

    [JsonPropertyName("find_text")]
    public string? FindText { get; set; }

    [JsonPropertyName("start_line")]
    public int? StartLine { get; set; }

    [JsonPropertyName("max_lines")]
    public int? MaxLines { get; set; }

    [JsonPropertyName("open_after")]
    public bool? OpenAfter { get; set; }

    [JsonPropertyName("progress_note")]
    public string? ProgressNote { get; set; }

    [JsonPropertyName("call_id")]
    public string? CallId { get; set; }
}

public sealed class ActionExecutionResult
{
    public bool Success { get; init; }
    public ActionExecutionLayer LayerUsed { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? ModelMessage { get; init; }
    internal bool ReusedObservation { get; init; }
    public bool Blocked { get; init; }
    public bool AbortedByUserTakeover { get; init; }
    public bool AbortedByScreenChange { get; init; }
    public bool IsBenignWaitTimeout { get; init; }
    public bool RequiresConfirmation { get; init; }
    public string? ConfirmationReason { get; init; }
    public ElevationBoundaryKind ElevationBoundary { get; init; } = ElevationBoundaryKind.None;
    public long DurationMs { get; init; }
}

public sealed class RoutingDecision
{
    public RoutingPath Path { get; init; }
    public ModelTier PrimaryModel { get; init; }
    public bool UsedDecisionsApi { get; init; }
    public bool AllowDesktopActions { get; init; }
    public bool ShouldIgnoreAsNoise { get; init; }
    public double EstimatedComplexity { get; init; }
    public double EstimatedSuccessProbability { get; init; }
    public decimal EstimatedCostUsd { get; init; }
    public int EstimatedLatencyMs { get; init; }
    public ActionRiskLevel RiskLevel { get; init; }
    public string Rationale { get; init; } = string.Empty;
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class ScreenSnapshot
{
    public byte[] JpegBytes { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    public int VirtualLeft { get; init; }
    public int VirtualTop { get; init; }
    public int VirtualWidth { get; init; }
    public int VirtualHeight { get; init; }
    public double DpiScale { get; init; } = 1.0;
    public string ActiveWindowTitle { get; init; } = string.Empty;
    public string ActiveProcessName { get; init; } = string.Empty;
    public IntPtr ActiveWindowHandle { get; init; }
    public string OcrSummary { get; init; } = string.Empty;
    internal byte[] Thumbnail { get; init; } = [];
    public ulong PerceptualHash { get; init; }
    public double ChangeRatioFromPrevious { get; init; }
    public bool IsRegionalCrop { get; init; }
    public bool IsTemporalStoryboard { get; init; }
    public int CropOffsetX { get; init; }
    public int CropOffsetY { get; init; }
    public int ReferenceFullWidth { get; init; }
    public int ReferenceFullHeight { get; init; }
    public bool IsCaptureNearlyBlack { get; init; }
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
    public long CaptureDurationMs { get; init; }
}

public sealed class UsageRecord
{
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string ModelId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public long InputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long OutputTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long AudioInputTokens { get; set; }
    public long AudioCachedTokens { get; set; }
    public long ImageInputTokens { get; set; }
    public decimal EstimatedCostUsd { get; set; }
    public long LatencyMs { get; set; }
    public bool IsEstimatedCancelled { get; set; }
    public string? ClientRequestId { get; set; }
}

public sealed class BudgetSnapshot
{
    public decimal TodayCostUsd { get; init; }
    public decimal MonthCostUsd { get; init; }
    public decimal TodayConfirmedCostUsd { get; init; }
    public decimal TodayEstimatedCancelledCostUsd { get; init; }
    public decimal MonthConfirmedCostUsd { get; init; }
    public decimal MonthEstimatedCancelledCostUsd { get; init; }
    public int MonthCancelledRequests { get; init; }
    public decimal DailyLimitUsd { get; init; }
    public decimal MonthlyLimitUsd { get; init; }
    public bool IsNearLimit { get; init; }
    public bool IsOverLimit { get; init; }
    public double CacheHitRate { get; init; }
    public Dictionary<string, decimal> CostByModelMonth { get; init; } = new();
    public Dictionary<string, long> RequestsByModelMonth { get; init; } = new();
}

public sealed class MemoryEntry
{
    public long Id { get; set; }
    public string Category { get; set; } = "general"; // profile, preference, task_summary, recipe, session, general
    public string Topic { get; set; } = string.Empty;
    public string Keywords { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Source { get; set; } = "agent";
    public int Importance { get; set; } = 3; // 1..5
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record TaskUsageSummary(
    int TotalCalls,
    int ResponsesCalls,
    int DecisionsCalls,
    int SttCalls,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    long ReasoningTokens,
    decimal ConfirmedCostUsd,
    long SumLatencyMs,
    decimal EstimatedCancelledCostUsd = 0m,
    int CancelledCalls = 0)
{
    public decimal EstimatedTotalCostUsd => Math.Round(ConfirmedCostUsd + EstimatedCancelledCostUsd, 6);
}

public sealed class TaskHistoryEntry
{
    public string TaskId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string UserCommand { get; set; } = string.Empty;
    public InputOrigin Origin { get; set; }
    public RoutingPath RoutingPath { get; set; }
    public string ModelUsed { get; set; } = string.Empty;
    public string RoutingRationale { get; set; } = string.Empty;
    public bool Succeeded { get; set; }
    public TaskOutcome Outcome { get; set; } = TaskOutcome.Unverified;
    public string StatusSummary { get; set; } = string.Empty;
    public List<string> StepsExecuted { get; set; } = new();
    public int ModelCallCount { get; set; }
    public int DecisionsCallCount { get; set; }
    public int SttCallCount { get; set; }
    public decimal EstimatedCostUsd { get; set; }
    public decimal ConfirmedCostUsd { get; set; }
    public decimal EstimatedCancelledCostUsd { get; set; }
    public long InputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public double CacheHitRate { get; set; }
    public long FirstResponseMs { get; set; }
    public long FirstActionMs { get; set; }
    public long TotalDurationMs { get; set; }
    public long AiReasoningMs { get; set; }
    public long LocalExecutionMs { get; set; }
    public long RealParallelOverlapMs { get; set; }
    public int PreThinkScheduled { get; set; }
    public int PreThinkConsumed { get; set; }
    public int PreThinkDiscarded { get; set; }
    public int PreThinkCancelled { get; set; }
    public decimal PreThinkWastedCostUsd { get; set; }
    public int DynamicReplanCount { get; set; }
    public int Step1DynamicReplanCount { get; set; }
    public int UnverifiedCancelledRequests { get; set; }
    public Dictionary<string, int> PromptTokenBreakdown { get; set; } = new();
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ConfirmationRequest
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string ActionCategory { get; init; } = string.Empty;
    public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ModelValidationResult
{
    public bool KeyValid { get; init; }
    public bool RealtimeAccessible { get; init; }
    public bool DecisionsAccessible { get; init; }
    public bool LunaAccessible { get; init; }
    public bool TerraAccessible { get; init; }
    public string Summary { get; init; } = string.Empty;
    public List<string> Warnings { get; init; } = new();
    public string? ErrorMessage { get; init; }
}

public sealed class LatencyStats
{
    public string MetricName { get; init; } = string.Empty;
    public int SampleCount { get; init; }
    public double MeanMs { get; init; }
    public double MedianMs { get; init; }
    public double P95Ms { get; init; }
    public double P99Ms { get; init; }
    public double MinMs { get; init; }
    public double MaxMs { get; init; }
}
