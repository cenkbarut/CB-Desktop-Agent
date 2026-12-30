using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// CB Desktop Agent v2.3.1 Regression &amp; Systemic Hardening Suite:
/// Verifies every root-cause fix across ACCU async Pre-Think, EWMA calibration, sliding-window cooldown,
/// sticky-chain prompt caching, Step-1 Dynamic Replan overlay filtering, pre-write spreadsheet data integrity,
/// reconciled DB/task telemetry, honest outcomes, Aim/Visual Memory reflex precision, Turkish router &amp; safety
/// fixes, semantic playbook sanitization, and load-adaptive probe cadence.
/// </summary>
public sealed class V231AccuOptimizationAndHardeningTests : IDisposable
{
    private readonly DirectoryInfo _work;

    public V231AccuOptimizationAndHardeningTests()
    {
        _work = Directory.CreateTempSubdirectory("CBV231Tests");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _work.Delete(true); } catch { }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, Interlocked.Increment(ref _calls), cancellationToken);
    }

    private static HttpResponseMessage MakeSse(string payload)
        => new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "text/event-stream") };

    private static string CompletedToolCallSse(
        string respId,
        string callId,
        string toolName,
        object argsObj,
        int inputTokens = 1400,
        int cachedTokens = 1220,
        int outputTokens = 75,
        int reasoningTokens = 20)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                id = respId,
                status = "completed",
                output = new object[]
                {
                    new
                    {
                        type = "function_call",
                        call_id = callId,
                        name = toolName,
                        arguments = JsonSerializer.Serialize(argsObj)
                    }
                },
                usage = new
                {
                    input_tokens = inputTokens,
                    output_tokens = outputTokens,
                    input_tokens_details = new { cached_tokens = cachedTokens },
                    output_tokens_details = new { reasoning_tokens = reasoningTokens }
                }
            }
        });
        return $"data: {json}\n\n";
    }

    // ─── 1. ACCU EWMA Calibrator, Sliding-Window Cooldown & State-Transition Exclusion ───

    [Fact]
    public void V231_ExecutionCalibrator_ConvergesEwmaToRealObservedTimings()
    {
        var cal = new AdaptiveExecutionCalibrator();
        int initialClick = cal.EstimateActionDurationMs(new DesktopAction { Type = "click" });
        Assert.InRange(initialClick, 40, 80);

        for (int i = 0; i < 10; i++)
        {
            cal.RecordActionDuration("click", 180);
            cal.RecordModelLatency(3900);
            cal.RecordCaptureOverhead(95);
        }

        int calibratedClick = cal.EstimateActionDurationMs(new DesktopAction { Type = "click" });
        Assert.InRange(calibratedClick, 160, 185);
        Assert.InRange(cal.ModelLatencyMsEwma, 3600, 3950);
        Assert.InRange(cal.CaptureOverheadMsEwma, 88, 98);

        // Realistic Windows SendInput timing: short 12-char paste is NOT inflated to 500ms!
        int shortType = cal.EstimateActionDurationMs(new DesktopAction { Type = "type_text", Text = "Hello World!" });
        Assert.InRange(shortType, 45, 95);
    }

    [Fact]
    public void V231_PreThinkTracker_SeparatesBenignInterruptsAndRecoversViaSlidingCooldown()
    {
        var tracker = new AdaptivePreThinkTracker();

        // UserTakeover, NewUserSteering, ExpectedTransition, TaskEnded MUST NEVER poison policy fault rate!
        for (int i = 0; i < 6; i++)
        {
            tracker.RecordInvalidation(PreThinkInvalidationKind.UserTakeover);
            tracker.RecordInvalidation(PreThinkInvalidationKind.NewUserSteering);
            tracker.RecordInvalidation(PreThinkInvalidationKind.ExpectedTransition);
            tracker.RecordInvalidation(PreThinkInvalidationKind.TaskEnded);
        }
        Assert.Equal(0, tracker.PolicySamples);
        Assert.Equal(0.0, tracker.RecentPolicyFaultRate);
        Assert.True(tracker.TryAllowEligibleBatch(out _));

        // 4 real PolicyFaults trigger sliding cooldown (2 skips), NOT permanent task-long lockout!
        tracker.RecordInvalidation(PreThinkInvalidationKind.PolicyFault);
        tracker.RecordInvalidation(PreThinkInvalidationKind.PolicyFault);
        tracker.RecordInvalidation(PreThinkInvalidationKind.PolicyFault);
        tracker.RecordInvalidation(PreThinkInvalidationKind.PolicyFault);
        Assert.Equal(4, tracker.PolicySamples);
        Assert.Equal(2, tracker.CooldownSkipsRemaining);

        Assert.False(tracker.TryAllowEligibleBatch(out var r1));
        Assert.Contains("sliding_cooldown_active", r1);
        Assert.False(tracker.TryAllowEligibleBatch(out _));

        // 3rd eligible batch is automatically allowed as a controlled re-probe!
        Assert.True(tracker.TryAllowEligibleBatch(out _));

        // Successful consumption resets cooldown cleanly
        tracker.RecordConsumedSuccess();
        Assert.Equal(0, tracker.CooldownSkipsRemaining);
        Assert.Equal(1, tracker.TotalConsumed);
    }

    [Fact]
    public void V231_AdaptivePreThinkPolicy_RejectsStateTransitionsAndChecksDynamicOverlapBenefit()
    {
        // All state-transition / context-shift actions MUST be blocked before speculation
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "navigate_url", Url = "https://example.com" } }));
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "open_app", AppOrPath = "notepad" } }));
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "focus_window", TargetName = "Excel" } }));
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Tab" } } }));
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "R" } } }));
        Assert.True(AdaptivePreThinkPolicy.IsStateTransitionOrContextShiftBatch(new[] { new DesktopAction { Type = "browser_tabs", Mode = "switch" } }));

        // Short 180ms batch MUST be rejected for insufficient net overlap (stops wasting API calls on micro-batches!)
        var tinyBatch = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t-tiny", StepIndex: 2,
            PlannedActions: new[] { new DesktopAction { Type = "click", X = 200, Y = 200 }, new DesktopAction { Type = "type_text", Text = "abc" } },
            ActiveWindowTitle: "Notes - Notepad", ActiveProcessName: "notepad",
            IsContinuousLoop: false, IsRealtimeGame: false, IsTerraActive: false, IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0, ConsecutiveFailures: 0, SuccessfulStepsInTask: 1,
            RecentScreenMotionRatio: 0.01, HasActiveAppSkill: true, HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false, SessionPreThinkStarted: 0, SessionPreThinkInvalidated: 0));
        Assert.False(tinyBatch.ShouldPreThink);
        Assert.StartsWith("insufficient_net_overlap", tinyBatch.Reason);

        // Real-time continuous movement (e.g. 680ms hold_keys — BELOW old rigid 900ms cutoff!) activates dynamically when net overlap is positive!
        var realtimeDynamic = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t-rt", StepIndex: 3,
            PlannedActions: new[] { new DesktopAction { Type = "hold_keys", Keys = new() { "D", "W" }, DurationMs = 680 } },
            ActiveWindowTitle: "Brotato", ActiveProcessName: "Brotato",
            IsContinuousLoop: true, IsRealtimeGame: true, IsTerraActive: false, IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0, ConsecutiveFailures: 0, SuccessfulStepsInTask: 2,
            RecentScreenMotionRatio: 0.12, HasActiveAppSkill: false, HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false, SessionPreThinkStarted: 0, SessionPreThinkInvalidated: 0,
            ModelLatencyMsEstimate: 1800));
        Assert.True(realtimeDynamic.ShouldPreThink, realtimeDynamic.Reason);
        Assert.True(realtimeDynamic.ExpectedOverlapMs >= 200);

        // ValidateBeforeConsume catches post-capture screen shift even when title stayed identical!
        var shiftedEpoch = new ScreenStateSnapshot(25, new IntPtr(0x1234), "Report.xlsx - Excel", "EXCEL", 0.24, false, 2000);
        var val = AdaptivePreThinkPolicy.ValidateBeforeConsume(
            "t1", "t1", 3, 3, new IntPtr(0x1234), "Report.xlsx - Excel", shiftedEpoch,
            batchFullySucceeded: true, userTakeoverOccurred: false, hasNewUserSteering: false, isRealtimeGame: false,
            preThinkCapturedScreenEpoch: 20);
        Assert.False(val.IsValid);
        Assert.StartsWith("post_capture_screen_shift", val.Reason);
        Assert.Equal(PreThinkInvalidationKind.PolicyFault, val.InvalidationKind);
    }

    // ─── 2. Sticky Chain Reasoning Effort (Eliminates medium <-> low Cache Oscillation) ───

    [Fact]
    public async Task V231_StickyChainEffort_PreservesConstantEffortAcrossChainAndPreThink_EscalatesCleanlyOnObstacle()
    {
        var capturedEfforts = new List<(int Call, string? Effort, string? PrevId)>();

        var handler = new MockHttpHandler(async (req, callNum, ct) =>
        {
            var json = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            string? effort = json["reasoning"]?["effort"]?.GetValue<string>();
            string? prevId = json["previous_response_id"]?.GetValue<string>();
            capturedEfforts.Add((callNum, effort, prevId));

            if (callNum == 1)
            {
                // Clean multi-step non-transition batch (~980ms) -> triggers Pre-Think!
                return MakeSse(CompletedToolCallSse("r1", "c1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "drag", x = 100, y = 200, end_x = 420, end_y = 200 },
                        new { type = "type_text", mode = "keystrokes", text = "Sticky chain cache proof string for overlap testing" },
                        new { type = "wait", wait_ms = 350 }
                    }
                }));
            }
            if (callNum == 2)
            {
                await Task.Delay(180, ct);
                return MakeSse(CompletedToolCallSse("r2", "c2", "execute_desktop_actions", new
                {
                    actions = new object[] { new { type = "wait", wait_ms = 60 } }
                }));
            }
            return MakeSse(CompletedToolCallSse("r3", "c3", "mark_task_complete", new
            {
                summary = "Zincirli reasoning tutarlılığı ve paralel örtüşme doğrulandı."
            }));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, ScreenTrackingEnabled = true, ComputerControlEnabled = true };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var screen = new ScreenCaptureEngine(settings);
        var cu = new ComputerUseEngine(settings, new NativeInputEngine(), new UiAutomationEngine(), screen, new ActionSafetyPolicy(), new ElevationService(), new UserTakeoverMonitor())
        {
            TestActionInterceptor = async (action, token) =>
            {
                await Task.Delay(320, token);
                return new ActionExecutionResult { Success = true, Message = $"OK {action.Type}" };
            }
        };
        using var agent = new AgentOrchestrator(settings, secrets, screen, new WasapiAudioEngine(settings), new NativeInputEngine(), new UiAutomationEngine(), new UserTakeoverMonitor(),
            cu, new TranscribeClient(http, settings, secrets, budget), new RealtimeClient(settings, secrets, budget), new DecisionsClient(http, settings, secrets, budget),
            new ResponsesClient(http, settings, secrets, budget), new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), new DecisionsClient(http, settings, secrets, budget), memory),
            new LocalFastPathExecutor(), memory, budget, new ActionSafetyPolicy(), new MetricsCollector());

        // Simple desktop task -> SelectInitialChainEffort chooses "low" and keeps ALL 3 turns (including Pre-Think!) at "low" with zero oscillation!
        var res = await agent.SubmitCommandAsync("ekrandaki alanı sürükle ve metni yaz", InputOrigin.Text);
        Assert.True(res.Succeeded, res.StatusSummary);
        Assert.Equal(TaskOutcome.Completed, res.Outcome);
        Assert.Equal(3, capturedEfforts.Count);
        Assert.All(capturedEfforts, e => Assert.Equal("low", e.Effort));
        Assert.Equal("r1", capturedEfforts[1].PrevId);
        Assert.Equal("r2", capturedEfforts[2].PrevId);
        Assert.True(res.PreThinkConsumed >= 1, "Expected overlapped Pre-Think consumption.");
        Assert.True(res.RealParallelOverlapMs > 0, $"Expected positive RealParallelOverlapMs, got {res.RealParallelOverlapMs}");
        Assert.True(res.LocalExecutionMs > 0);
        Assert.True(res.AiReasoningMs > 0);

        // Complex spreadsheet/formula task starts at "medium" (null override) and keeps sticky "medium" across active chain!
        var complexEffort = AgentOrchestrator.SelectInitialChainEffort(
            "Google Sheets'te 20 satırlık satış tablosu oluştur, formül ve grafik ekle",
            false, false, false, false, false, 0, 0, 0);
        Assert.Null(complexEffort); // null => "medium"
        var step2Sticky = AgentOrchestrator.ComputeAdaptiveStepProfile(
            step: 2, turboOrRealtime: false, 0, 0, 0, false, false, false, false, false,
            isNewWindowContext: false, isLongDocOrResearch: false, hasStoryboardOrCrop: false, sparseUiaCanvas: false,
            stickyChainEffort: null, hasActiveChain: true);
        Assert.Null(step2Sticky.ReasoningEffortOverride); // MUST stay "medium", NEVER drop to "low" mid-chain!
    }

    // ─── 3. Immediate Stale In-Flight Pre-Think Cancellation (<80ms, Zero Wait Waste) ───

    [Fact]
    public async Task V231_StaleInFlightPreThink_CancelsImmediatelyOnWindowShiftWithoutWaiting()
    {
        var preThinkStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long shiftTick = 0;
        long preThinkCancelledTick = 0;

        var handler = new MockHttpHandler(async (_, callNum, ct) =>
        {
            if (callNum == 1)
            {
                return MakeSse(CompletedToolCallSse("r1", "c1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "drag", x = 120, y = 200, end_x = 460, end_y = 200 },
                        new { type = "type_text", mode = "keystrokes", text = "Long batch so pre-think launches mid-execution reliably" },
                        new { type = "wait", wait_ms = 550 }
                    }
                }));
            }
            if (callNum == 2)
            {
                // This is the in-flight Pre-Think call! Block until ScreenStateBus cancels it!
                preThinkStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(5000, ct);
                }
                catch (OperationCanceledException)
                {
                    preThinkCancelledTick = Environment.TickCount64;
                    throw;
                }
            }
            return MakeSse(CompletedToolCallSse("r3", "c3", "mark_task_complete", new
            {
                summary = "Bayat ön-düşünme anında iptal edildi ve taze ekranla tamamlandı."
            }));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, ScreenTrackingEnabled = true, ComputerControlEnabled = true };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var screen = new ScreenCaptureEngine(settings);
        var cu = new ComputerUseEngine(settings, new NativeInputEngine(), new UiAutomationEngine(), screen, new ActionSafetyPolicy(), new ElevationService(), new UserTakeoverMonitor())
        {
            TestActionInterceptor = async (action, token) =>
            {
                if (action.Type == "wait")
                {
                    // Wait until Pre-Think is actually in-flight, then trigger an unexpected window switch!
                    await Task.WhenAny(preThinkStarted.Task, Task.Delay(2000, token));
                    shiftTick = Environment.TickCount64;
                    screen.PublishSyntheticScreenStateForTest(new IntPtr(0x000E7777), "Sudden External Window", "otherapp", 0.90, isStable: false);
                    await Task.Delay(120, token);
                }
                else
                {
                    await Task.Delay(340, token);
                }
                return new ActionExecutionResult { Success = true, Message = $"OK {action.Type}" };
            }
        };
        using var agent = new AgentOrchestrator(settings, secrets, screen, new WasapiAudioEngine(settings), new NativeInputEngine(), new UiAutomationEngine(), new UserTakeoverMonitor(),
            cu, new TranscribeClient(http, settings, secrets, budget), new RealtimeClient(settings, secrets, budget), new DecisionsClient(http, settings, secrets, budget),
            new ResponsesClient(http, settings, secrets, budget), new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), new DecisionsClient(http, settings, secrets, budget), memory),
            new LocalFastPathExecutor(), memory, budget, new ActionSafetyPolicy(), new MetricsCollector());

        var res = await agent.SubmitCommandAsync("ekrandaki alanı sürükle ve yaz", InputOrigin.Text);
        Assert.True(res.Succeeded, res.StatusSummary);
        Assert.True(preThinkCancelledTick > 0, "In-flight stale Pre-Think must be cancelled by ScreenStateBus!");
        long cancelLatencyMs = preThinkCancelledTick - shiftTick;
        Assert.True(cancelLatencyMs < 100, $"Expected stale Pre-Think cancellation <100ms, actual={cancelLatencyMs}ms");
        Assert.True(res.PreThinkCancelled >= 1);
    }

    // ─── 4. Step-1 Dynamic Replan Overlay Focus-Release Exclusion & Expected Transition Grace ───

    [Fact]
    public void V231_DynamicReplan_IgnoresOwnOverlayFocusReleaseAndExpectedTransitionSameWindowSettle()
    {
        var braveState = new ScreenStateSnapshot(5, new IntPtr(0x2222), "Google Sheets - Brave", "brave", 0.10, true, 1000);

        // Switching AWAY from own CBDesktopAgent overlay to Brave on Step 1 MUST NOT cancel the cloud turn!
        Assert.False(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(
            inFlightHwnd: new IntPtr(0x1111),
            inFlightTitle: "CB Desktop Agent",
            newState: braveState,
            isRealtimeGame: false,
            inFlightProcess: "CBDesktopAgent",
            withinExpectedTransitionGrace: false));

        // Same HWND title settle during expected post-navigation grace -> NOT cancelled
        var settledTitle = new ScreenStateSnapshot(6, new IntPtr(0x2222), "Satış Tablosu - Google Sheets - Brave", "brave", 0.15, false, 1200);
        Assert.False(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(
            inFlightHwnd: new IntPtr(0x2222),
            inFlightTitle: "Untitled spreadsheet - Google Sheets - Brave",
            newState: settledTitle,
            isRealtimeGame: false,
            inFlightProcess: "brave",
            withinExpectedTransitionGrace: true));

        // Different external HWND STILL cancels immediately even during expected transition grace (never blinds real takeover/modal!)
        var unexpectedApp = new ScreenStateSnapshot(7, new IntPtr(0x3333), "Windows Security", "explorer", 0.60, false, 1250);
        Assert.True(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(
            inFlightHwnd: new IntPtr(0x2222),
            inFlightTitle: "Google Sheets - Brave",
            newState: unexpectedApp,
            isRealtimeGame: false,
            inFlightProcess: "brave",
            withinExpectedTransitionGrace: true));

        // Same-window turn-prefix title flip (e.g. Lichess "Rakip bekleniyor" <-> "Sıra sizde") with real low motion MUST NOT cancel!
        var lichessTurnFlip = new ScreenStateSnapshot(8, new IntPtr(0x2222), "Sıra sizde - Oyna Stockfish level 1 • lichess.org - Brave", "brave", 0.03, false, 1300);
        Assert.False(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(
            inFlightHwnd: new IntPtr(0x2222),
            inFlightTitle: "Rakip bekleniyor - Oyna Stockfish level 1 • lichess.org - Brave",
            newState: lichessTurnFlip,
            isRealtimeGame: false,
            inFlightProcess: "brave",
            withinExpectedTransitionGrace: false));
    }

    // ─── 5. Pre-Write Data Integrity Guard (Prevents A4="G1:H1" Cell Overwrites) ───

    [Fact]
    public void V231_PreWriteDataGuard_BlocksCellRangeOverwriteWhenGridFocused_AllowsNameBoxAndNormalValues()
    {
        // Range address "G1:H1" typed into Google Sheets grid -> BLOCKED!
        bool blockedSheets = ComputerUseEngine.ShouldBlockSpreadsheetCellAddressOverwrite(
            "G1:H1", "Teknoloji Mağazası Satışları - Google Sheets - Brave", "brave", "grafik ekle",
            out var reasonSheets, focusedIsAddressBoxOverride: false, focusedControlLabelOverride: "Sayfa1 grid");
        Assert.True(blockedSheets);
        Assert.Contains("PRE_WRITE_DATA_GUARD", reasonSheets);
        Assert.Contains("G1:H1", reasonSheets);

        // Range address "A1:E21" typed into Excel grid -> BLOCKED!
        bool blockedExcel = ComputerUseEngine.ShouldBlockSpreadsheetCellAddressOverwrite(
            "A1:E21", "Budget.xlsx - Excel", "EXCEL", "biçimlendir",
            out _, focusedIsAddressBoxOverride: false, focusedControlLabelOverride: "Sheet1");
        Assert.True(blockedExcel);

        // Same "G1:H1" when Name Box IS focused -> ALLOWED!
        bool allowedNameBox = ComputerUseEngine.ShouldBlockSpreadsheetCellAddressOverwrite(
            "G1:H1", "Teknoloji Mağazası Satışları - Google Sheets - Brave", "brave", "seç",
            out _, focusedIsAddressBoxOverride: true, focusedControlLabelOverride: "Name Box");
        Assert.False(allowedNameBox);

        // Normal product name / formula text -> ALLOWED!
        Assert.False(ComputerUseEngine.ShouldBlockSpreadsheetCellAddressOverwrite(
            "Kulaklık", "Teknoloji Mağazası Satışları - Google Sheets - Brave", "brave", "yaz",
            out _, focusedIsAddressBoxOverride: false));
        Assert.False(ComputerUseEngine.ShouldBlockSpreadsheetCellAddressOverwrite(
            "=SUM(E2:E21)", "Teknoloji Mağazası Satışları - Google Sheets - Brave", "brave", "formül",
            out _, focusedIsAddressBoxOverride: false));
    }

    // ─── 6. Honest Outcome Accounting & 100% DB/Task Telemetry Reconciliation ───

    [Fact]
    public void V231_HonestTaskOutcome_CatchesSelfAdmittedFailuresAndReconcilesDbSpendExactly()
    {
        // Exact T03 failure admission -> NEVER stamped Completed!
        var t03 = AgentOrchestrator.EvaluateHonestTaskOutcome(
            taskCompleted: true,
            requestedOutcome: null,
            summary: "Seçim yanlışlıkla hücreye yazıldığı için değişiklikleri güvenilir biçimde doğrulayamadım, yapılmış gibi göstermiyorum.",
            lastBatchHadHardError: false,
            successfulSteps: 6,
            unverifiedZeroProgress: false,
            validDirectReply: false);
        Assert.Equal(TaskOutcome.Partial, t03);

        // Explicit outcome="failed" honored
        var explicitFail = AgentOrchestrator.EvaluateHonestTaskOutcome(
            taskCompleted: true, requestedOutcome: "failed", summary: "Brotato Steam'den açılamadı.",
            lastBatchHadHardError: false, successfulSteps: 1, unverifiedZeroProgress: false, validDirectReply: false);
        Assert.Equal(TaskOutcome.Failed, explicitFail);

        // Reconciled DB + MemoryStore round-trip (including discarded Pre-Think + Decisions calls -> ZERO hidden spend!)
        var settings = new AppSettings { DailyBudgetUsd = 5, MonthlyBudgetUsd = 20 };
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var memory = new MemoryStore(_work.FullName);

        const string taskId = "task-reconcile-01";
        budget.RecordUsage(new UsageRecord { TaskId = taskId, Endpoint = "/v1/decisions", ModelId = "gpt-6-luna", InputTokens = 450, OutputTokens = 20, EstimatedCostUsd = 0.00004m });
        budget.RecordUsage(new UsageRecord { TaskId = taskId, Endpoint = "/v1/responses", ModelId = "gpt-6-luna", InputTokens = 5000, CachedInputTokens = 4200, OutputTokens = 120, ReasoningTokens = 40, EstimatedCostUsd = 0.00050m });
        budget.RecordUsage(new UsageRecord { TaskId = taskId, Endpoint = "/v1/responses", ModelId = "gpt-6-luna", InputTokens = 5200, CachedInputTokens = 4500, OutputTokens = 90, ReasoningTokens = 25, EstimatedCostUsd = 0.00048m });

        var dbSummary = budget.GetTaskUsageSummary(taskId);
        Assert.Equal(2, dbSummary.ResponsesCalls);
        Assert.Equal(1, dbSummary.DecisionsCalls);
        Assert.Equal(10650, dbSummary.InputTokens);
        Assert.Equal(8700, dbSummary.CachedInputTokens);
        Assert.Equal(230, dbSummary.OutputTokens);
        Assert.Equal(65, dbSummary.ReasoningTokens);
        Assert.Equal(0.00102m, dbSummary.ConfirmedCostUsd);

        var entry = new TaskHistoryEntry
        {
            TaskId = taskId,
            UserCommand = "Test reconciliation",
            Outcome = TaskOutcome.Partial,
            Succeeded = false,
            ModelCallCount = dbSummary.ResponsesCalls,
            DecisionsCallCount = dbSummary.DecisionsCalls,
            InputTokens = dbSummary.InputTokens,
            CachedInputTokens = dbSummary.CachedInputTokens,
            OutputTokens = dbSummary.OutputTokens,
            ReasoningTokens = dbSummary.ReasoningTokens,
            CacheHitRate = Math.Round((double)dbSummary.CachedInputTokens / dbSummary.InputTokens, 4),
            EstimatedCostUsd = dbSummary.ConfirmedCostUsd,
            AiReasoningMs = 2400,
            LocalExecutionMs = 1100,
            RealParallelOverlapMs = 640,
            PreThinkScheduled = 2,
            PreThinkConsumed = 1,
            PreThinkDiscarded = 1,
            PreThinkWastedCostUsd = 0.00048m,
            PromptTokenBreakdown = new() { ["system_instructions"] = 3200, ["screenshot_image"] = 2400 }
        };
        memory.SaveTaskHistory(entry);

        var loaded = Assert.Single(memory.GetRecentTasks(5));
        Assert.Equal(TaskOutcome.Partial, loaded.Outcome);
        Assert.Equal(0.00102m, loaded.EstimatedCostUsd);
        Assert.Equal(1, loaded.DecisionsCallCount);
        Assert.Equal(8700, loaded.CachedInputTokens);
        Assert.Equal(640, loaded.RealParallelOverlapMs);
        Assert.Equal(3200, loaded.PromptTokenBreakdown["system_instructions"]);
    }

    // ─── 7. Turkish Safety Consonant Softening & Router 0ms Steering / Chat Dismissal ───

    [Fact]
    public async Task V231_TurkishSafetyAndRouter_FixesCopyLatestDownload_InstantSteering_And_ChatOnlyDismissal()
    {
        var safety = new ActionSafetyPolicy();
        var dlAction = new DesktopAction { Type = "copy_latest_download", AppOrPath = @"Desktop\Satis.xlsx" };

        // Turkish consonant softening "kaydeder" / typo "masüastüme kaydedeir misimn" MUST be allowed!
        var (risk1, _, _) = safety.EvaluateAction(dlAction, "Brave", "Excel olarak masaüstüme kaydeder misin?", "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, risk1);

        var (risk2, _, _) = safety.EvaluateAction(dlAction, "Brave", "bunu indirip masüastüme kaydedeir misimn", "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, risk2);

        // Router 0ms steering & frustration stop & chat-only dismissal (0 Decisions API calls!)
        int decisionCalls = 0;
        var handler = new MockHttpHandler((_, _, _) =>
        {
            decisionCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"answers":[]}""") });
        });
        using var http = new HttpClient(handler);
        var settings = new AppSettings { MicrophoneEnabled = false, SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), new DecisionsClient(http, settings, secrets, budget), memory);

        foreach (var steer in new[] { "hızlıca oyna", "çok yavaş oynuyorsun ya", "oynasana kanka", "play faster" })
        {
            var (act, _) = await router.ClassifyMidTaskSpeechAsync(steer, "2048 oyna", "2048 - Brave", "t-steer");
            Assert.Equal(MidTaskSpeechAction.SteerActiveTask, act);
        }

        var (stopAct, _) = await router.ClassifyMidTaskSpeechAsync("ben yeniden aç demedim kanka sana", "Aim Trainer oyna", "Human Benchmark - Brave", "t-stop");
        Assert.Equal(MidTaskSpeechAction.StopAndAcknowledge, stopAct);

        // Pure dismissal -> chat_only (AllowDesktopActions=false, 0 desktop clicks!)
        var dismissalText = await router.RouteAsync("yok yapamadın ya visual testini yine boşver", InputOrigin.Text, null, 0, "t-dismiss-txt");
        Assert.False(dismissalText.AllowDesktopActions);
        var dismissalVoice = await router.RouteAsync("yok yapamadın ya visual testini yine boşver", InputOrigin.Voice, null, 0, "t-dismiss-vox");
        Assert.False(dismissalVoice.AllowDesktopActions);
        Assert.Equal(RoutingPath.PathB_ChatOrScreenQa, dismissalVoice.Path);

        // Compound imperative ("boşver onu, hesap makinesini aç") -> STILL allows desktop or fast-path!
        var compound = await router.RouteAsync("boşver onu, hesap makinesini aç", InputOrigin.Text, null, 0, "t-compound");
        Assert.True(compound.AllowDesktopActions || compound.Path == RoutingPath.PathA_LocalFast);
        Assert.Equal(0, decisionCalls);

        // Positive command with trailing prohibition constraint -> extracts positive goal (never aborts!)
        var constrained = AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint(
            "Bu Aim Trainer testini 30 hedefin tamamını vurarak bitir ve ortalama süreyi raporla; sonuç ekranından sonra başka bir yere tıklama.");
        Assert.NotNull(constrained);
        Assert.Contains("Aim Trainer", constrained!);
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("hiçbir şey yapma"));
    }

    // ─── 8. Aim Trainer Reflex Results-Banner Stop & Game Playbook Hygiene & Load-Adaptive Probe ───

    [Fact]
    public void V231_ReflexResultsBannerStop_PlaybookSanitization_And_LoadAdaptiveProbe()
    {
        // Wide horizontal results banner (e.g. Aim Trainer "348 ms / Save score") after >=3 hits -> stops cleanly!
        using (var baseBmp = new Bitmap(600, 400, PixelFormat.Format24bppRgb))
        using (var resultsBmp = new Bitmap(600, 400, PixelFormat.Format24bppRgb))
        {
            using (var g1 = Graphics.FromImage(baseBmp)) g1.Clear(Color.FromArgb(43, 135, 209));
            using (var g2 = Graphics.FromImage(resultsBmp))
            {
                g2.Clear(Color.FromArgb(43, 135, 209));
                g2.FillRectangle(Brushes.White, 120, 150, 360, 70); // Wide banner (360x70 -> BoxW>=240 & W > 2.1*H)
            }
            var decision = ComputerUseEngine.EvaluateReflexFrame(baseBmp, resultsBmp, fixedCenterMode: false, 200, 200, clicksDone: 10, elapsedSinceLastClickMs: 250);
            Assert.False(decision.ShouldClick);
            Assert.True(decision.IsPageTransitionStop, "Wide results banner after >=3 hits must stop reflex loop before leaking clicks!");
        }

        // Game playbook key normalization & poisoned insight filtering
        Assert.Equal("2048", AgentOrchestrator.NormalizeGamePlaybookKey("2048 Game - Brave", "brave"));
        Assert.Equal("Brotato", AgentOrchestrator.NormalizeGamePlaybookKey("Brotato Online - Brave", "brave"));
        Assert.NotEqual(
            AgentOrchestrator.NormalizeGamePlaybookKey("Visual Memory Test - Human Benchmark", "brave"),
            AgentOrchestrator.NormalizeGamePlaybookKey("Aim Trainer - Human Benchmark", "brave"));

        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KAÇIN", "hotkey(ARROWLEFT) etkisiz kaldı"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "ben yeniden aç demedim kanka sana"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("TAKTİK", "Click (512, 380) to start"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookInsight("TAKTİK", "Keep the highest tile anchored in the bottom-left corner."));

        // SanitizeStoredGamePlaybooks cleans poisoned rows & merges normalized duplicates without deleting valid tactics!
        var settings = new AppSettings { ScreenTrackingEnabled = false, SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_work.FullName);
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var http = new HttpClient();

        memory.UpsertMemory(new MemoryEntry
        {
            Category = "game_playbook",
            Topic = "2048 Game",
            Keywords = "2048",
            Content = "[KAÇIN] hotkey(ARROWLEFT) etkisiz kaldı\n[TAKTİK] Büyük taşı sol alt köşede tut."
        });
        memory.UpsertMemory(new MemoryEntry
        {
            Category = "game_playbook",
            Topic = "2048",
            Keywords = "2048",
            Content = "[KULLANICI] çok yavaş oynuyorsun"
        });

        using var agent = new AgentOrchestrator(settings, secrets, new ScreenCaptureEngine(settings), new WasapiAudioEngine(settings),
            new NativeInputEngine(), new UiAutomationEngine(), new UserTakeoverMonitor(),
            new ComputerUseEngine(settings, new NativeInputEngine(), new UiAutomationEngine(), new ScreenCaptureEngine(settings), new ActionSafetyPolicy(), new ElevationService(), new UserTakeoverMonitor()),
            new TranscribeClient(http, settings, secrets, budget), new RealtimeClient(settings, secrets, budget), new DecisionsClient(http, settings, secrets, budget),
            new ResponsesClient(http, settings, secrets, budget), new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), new DecisionsClient(http, settings, secrets, budget), memory),
            new LocalFastPathExecutor(), memory, budget, new ActionSafetyPolicy(), new MetricsCollector());

        agent.SanitizeStoredGamePlaybooks();
        var remaining = memory.GetAllMemories(20).Where(m => m.Category == "game_playbook").ToList();
        var clean2048 = Assert.Single(remaining);
        Assert.Equal("2048", clean2048.Topic);
        Assert.Contains("sol alt köşede tut", clean2048.Content);
        Assert.DoesNotContain("ARROWLEFT", clean2048.Content);
        Assert.DoesNotContain("çok yavaş", clean2048.Content);

        // Load-adaptive background probe backoff under CPU/memory pressure while keeping Idle ultra-low
        int normalHf = ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Acting, PerceptionDemandLevel.HighFrequency, lastProbeDurationMs: 12, managedMemoryBytes: 80L * 1024 * 1024);
        int slowProbeHf = ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Acting, PerceptionDemandLevel.HighFrequency, lastProbeDurationMs: 65, managedMemoryBytes: 360L * 1024 * 1024);
        int idleProbe = ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Idle, PerceptionDemandLevel.Idle, lastProbeDurationMs: 12, managedMemoryBytes: 80L * 1024 * 1024);
        Assert.True(slowProbeHf > normalHf, $"Expected backoff under load: normal={normalHf}ms, loaded={slowProbeHf}ms");
        Assert.True(idleProbe >= 500);
    }
}
