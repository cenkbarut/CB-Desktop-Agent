using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// CB Desktop Agent v2.3.2 Regression, ACCU Coordination &amp; Reliability Suite:
/// Verifies every P0/P1/P2 root-cause fix across Compaction x Pre-Think synchronization,
/// ambient video motion vs sudden modal Dynamic Replan, benign wait timeout isolation,
/// policy-compliant invalid_prompt handling with zero session pollution, O(n) HTML/SVG sanitizer,
/// two-layer WASAPI audio transparency, zero-noise mid-task speech routing, mood-aware loop detection,
/// recoverable web-403 Q&amp;A outcome classification, low-cost pure social chat, STT->TaskId reconciliation,
/// and 100-task tasks.json mirror capacity.
/// </summary>
public sealed class V232AccuCoordinationAndReliabilityTests : IDisposable
{
    private readonly DirectoryInfo _work;

    public V232AccuCoordinationAndReliabilityTests()
    {
        _work = Directory.CreateTempSubdirectory("CBV232Tests");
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
        int cachedTokens = 1260,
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

    private static string CompletedTextSse(string respId, string text, int inputTokens = 520, int cachedTokens = 0)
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
                        type = "message",
                        content = new object[]
                        {
                            new { type = "output_text", text }
                        }
                    }
                },
                usage = new
                {
                    input_tokens = inputTokens,
                    output_tokens = 32,
                    input_tokens_details = new { cached_tokens = cachedTokens },
                    output_tokens_details = new { reasoning_tokens = 12 }
                }
            }
        });
        return $"data: {json}\n\n";
    }

    private static string FailedSse(string code, string message)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "response.failed",
            response = new
            {
                status = "failed",
                error = new { code, message }
            }
        });
        return $"data: {json}\n\n";
    }

    private AgentOrchestrator CreateTestAgent(
        HttpClient http,
        out MemoryStore memory,
        out CostBudgetTracker budget,
        out ScreenCaptureEngine screen,
        out ComputerUseEngine cu,
        Func<DesktopAction, CancellationToken, Task<ActionExecutionResult?>>? actionInterceptor = null,
        string uiLang = "tr",
        bool saveDiagLogs = false)
    {
        var settings = new AppSettings
        {
            MicrophoneEnabled = false,
            EnableLocalOcr = false,
            SaveDiagnosticLogs = saveDiagLogs,
            ScreenTrackingEnabled = true,
            ComputerControlEnabled = true,
            UiLanguage = uiLang,
            AiCommandLanguage = "auto"
        };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        memory = new MemoryStore(_work.FullName);
        budget = new CostBudgetTracker(settings, _work.FullName);
        screen = new ScreenCaptureEngine(settings);
        cu = new ComputerUseEngine(settings, new NativeInputEngine(), new UiAutomationEngine(), screen, new ActionSafetyPolicy(), new ElevationService(), new UserTakeoverMonitor())
        {
            TestActionInterceptor = actionInterceptor
        };
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var fast = new LocalFastPathExecutor();
        return new AgentOrchestrator(
            settings, secrets, screen, new WasapiAudioEngine(settings), new NativeInputEngine(), new UiAutomationEngine(), new UserTakeoverMonitor(),
            cu, new TranscribeClient(http, settings, secrets, budget), new RealtimeClient(settings, secrets, budget),
            decisions, new ResponsesClient(http, settings, secrets, budget),
            new AdaptiveModelRouter(settings, fast, decisions, memory),
            fast, memory, budget, new ActionSafetyPolicy(), new MetricsCollector());
    }

    // ─── 1.1 Compaction x Pre-Think Lifecycle Sync & True lastIn Telemetry ───

    [Fact]
    public async Task V232_CompactionSkipsStalePreThink_ZeroEffortDriftAndTokenCapHeld()
    {
        var requests = new List<(int Call, string? Effort, string? PrevId)>();
        var diagLines = new List<string>();

        // Simulate a 6-step loop where input_tokens grows to 25,500 on Step 3 (crossing 24k compactTokenLimit on Step 4)
        var handler = new MockHttpHandler(async (req, callNum, ct) =>
        {
            var json = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            string? effort = json["reasoning"]?["effort"]?.GetValue<string>();
            string? prevId = json["previous_response_id"]?.GetValue<string>();
            requests.Add((callNum, effort, prevId));

            if (callNum < 6)
            {
                int inTok = prevId == null ? 4500 : (callNum == 3 ? 25500 : 12000);
                return MakeSse(CompletedToolCallSse($"r{callNum}", $"c{callNum}", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "drag", x = 100 + callNum * 5, y = 200, end_x = 420, end_y = 200 },
                        new { type = "type_text", mode = "keystrokes", text = $"Compaction sync proof step {callNum} with realistic typing overlap" },
                        new { type = "wait", wait_ms = 320 }
                    }
                }, inputTokens: inTok, cachedTokens: prevId == null ? 0 : (int)(inTok * 0.92)));
            }
            return MakeSse(CompletedToolCallSse("r6", "c6", "mark_task_complete", new
            {
                summary = "Zincir compaction senkronizasyonu tamamlandı."
            }, inputTokens: 6000, cachedTokens: 5400));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var agent = CreateTestAgent(http, out var mem, out var bud, out var scr, out _,
            async (act, token) =>
            {
                await Task.Delay(260, token);
                return new ActionExecutionResult { Success = true, Message = $"OK {act.Type}" };
            });
        agent.DiagnosticLogged += line => diagLines.Add(line);

        try
        {
            var res = await agent.SubmitCommandAsync("ekrandaki alanı sürükle ve metni düzenle", InputOrigin.Text);
            Assert.True(res.Succeeded, res.StatusSummary);
            Assert.Equal(6, requests.Count);

            // Chain 1 (Calls 1..3) MUST stay uniform "low" with zero oscillation,
            // Call 4 MUST be cleanly compacted (PrevId == null, NOT resurrected by stale Pre-Think from r3!),
            // and Chain 2 (Calls 4..6) MUST stay uniform with zero mid-chain effort drift!
            Assert.All(requests.Take(3), r => Assert.Equal("low", r.Effort));
            Assert.Null(requests[3].PrevId);
            Assert.Equal("r4", requests[4].PrevId);
            Assert.Equal("r5", requests[5].PrevId);
            string chain2Effort = requests[3].Effort!;
            Assert.All(requests.Skip(3), r => Assert.Equal(chain2Effort, r.Effort));

            // True pre-reset lastIn=25500 MUST be logged (never lastIn=0!)
            var compactLog = Assert.Single(diagLines, l => l.Contains("[Compaction] Reset response chain"));
            Assert.Contains("lastIn=25500", compactLog);
            Assert.DoesNotContain("lastIn=0", compactLog);
        }
        finally
        {
            scr.Dispose();
            bud.Dispose();
            mem.Dispose();
        }
    }

    [Fact]
    public void V232_ResetChainForFreshContext_CompactionImminentSkipsDoomedPreThink()
    {
        var decision = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t-comp", StepIndex: 13,
            PlannedActions: new[]
            {
                new DesktopAction { Type = "hold_keys", Keys = new() { "D" }, DurationMs = 700 }
            },
            ActiveWindowTitle: "Brotato", ActiveProcessName: "Brotato",
            IsContinuousLoop: true, IsRealtimeGame: true, IsTerraActive: false, IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0, ConsecutiveFailures: 0, SuccessfulStepsInTask: 10,
            RecentScreenMotionRatio: 0.10, HasActiveAppSkill: false, HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false, SessionPreThinkStarted: 5, SessionPreThinkInvalidated: 0,
            IsCompactionImminent: true));

        Assert.False(decision.ShouldPreThink);
        Assert.Equal("compaction_imminent", decision.Reason);
    }

    // ─── 1.2 Ambient Video Motion vs Sudden Modal Dynamic Replan ───

    [Fact]
    public void V232_ScreenStateBus_SustainedAmbientVideoMotion_NeverTriggersDynamicReplan()
    {
        var hwnd = new IntPtr(0x4444);
        const string title = "Lofi Hip Hop Radio - YouTube - Brave";

        // Sustained ambient video playback (ContinuousMotionStreak >= 2) with high motion (0.72) -> NEVER cancel!
        var playingVideo = new ScreenStateSnapshot(
            Epoch: 30, ActiveHwnd: hwnd, ActiveTitle: title, ActiveProcess: "brave",
            MotionRatio: 0.72, IsStable: false, CapturedTickMs: 2000,
            PriorStableStreak: 0, ContinuousMotionStreak: 4);
        Assert.False(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(hwnd, title, playingVideo, isRealtimeGame: false, "brave"));

        // First motion frame from a non-stable surface (PriorStableStreak = 1 < 3) -> NEVER cancel!
        var briefPauseResume = new ScreenStateSnapshot(
            Epoch: 31, ActiveHwnd: hwnd, ActiveTitle: title, ActiveProcess: "brave",
            MotionRatio: 0.65, IsStable: false, CapturedTickMs: 2100,
            PriorStableStreak: 1, ContinuousMotionStreak: 1);
        Assert.False(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(hwnd, title, briefPauseResume, isRealtimeGame: false, "brave"));

        // ValidateBeforeConsume MUST NOT penalize sustained ambient video motion as unexpected_modal_motion!
        var val = AdaptivePreThinkPolicy.ValidateBeforeConsume(
            "t1", "t1", 5, 5, hwnd, title, playingVideo,
            batchFullySucceeded: true, userTakeoverOccurred: false, hasNewUserSteering: false,
            isRealtimeGame: false, preThinkCapturedScreenEpoch: 22);
        Assert.True(val.IsValid, val.Reason);
    }

    [Fact]
    public void V232_ScreenStateBus_SuddenModalFromStableSurface_StillTriggersDynamicReplan()
    {
        var hwnd = new IntPtr(0x5555);
        const string title = "Budget.xlsx - Excel";

        // Previously stable surface (PriorStableStreak >= 3) hit by sudden modal jump (ContinuousMotionStreak == 1, MotionRatio >= 0.45) -> MUST cancel!
        var suddenModal = new ScreenStateSnapshot(
            Epoch: 15, ActiveHwnd: hwnd, ActiveTitle: title, ActiveProcess: "EXCEL",
            MotionRatio: 0.52, IsStable: false, CapturedTickMs: 3000,
            PriorStableStreak: 6, ContinuousMotionStreak: 1);
        Assert.True(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(hwnd, title, suddenModal, isRealtimeGame: false, "EXCEL"));
    }

    [Fact]
    public void V232_ScreenStateBus_HwndOrSignificantTitleChange_StillTriggersDynamicReplan()
    {
        var hwnd1 = new IntPtr(0x5555);
        var hwnd2 = new IntPtr(0x6666);

        // External HWND switch even during sustained ambient motion -> MUST cancel immediately!
        var hwndSwitch = new ScreenStateSnapshot(
            Epoch: 20, ActiveHwnd: hwnd2, ActiveTitle: "Save As", ActiveProcess: "explorer",
            MotionRatio: 0.10, IsStable: false, CapturedTickMs: 3200,
            PriorStableStreak: 0, ContinuousMotionStreak: 5);
        Assert.True(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(hwnd1, "YouTube - Brave", hwndSwitch, isRealtimeGame: false, "brave"));

        // Significant title change (new page navigated) even during ambient motion -> MUST cancel immediately!
        var titleSwitch = new ScreenStateSnapshot(
            Epoch: 21, ActiveHwnd: hwnd1, ActiveTitle: "Google Docs - Report - Brave", ActiveProcess: "brave",
            MotionRatio: 0.25, IsStable: false, CapturedTickMs: 3300,
            PriorStableStreak: 0, ContinuousMotionStreak: 3);
        Assert.True(AgentOrchestrator.ShouldCancelInFlightTurnOnScreenShift(hwnd1, "YouTube - Brave", titleSwitch, isRealtimeGame: false, "brave"));
    }

    // ─── 1.3 Benign Wait Timeout Isolation & Non-Game Wait Pre-Think Skip ───

    [Fact]
    public async Task V232_BenignWaitTimeout_DoesNotIncrementConsecutiveFailures_OrBreakStickyChain()
    {
        var efforts = new List<string?>();
        var prevIds = new List<string?>();
        var diagLines = new List<string>();

        var handler = new MockHttpHandler(async (req, callNum, ct) =>
        {
            var json = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            efforts.Add(json["reasoning"]?["effort"]?.GetValue<string>());
            prevIds.Add(json["previous_response_id"]?.GetValue<string>());

            if (callNum == 1)
            {
                return MakeSse(CompletedToolCallSse("w1", "cw1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "click", x = 300, y = 200, target_name = "Download" },
                        new { type = "wait_for_screen_change", timeout_ms = 2000 }
                    }
                }));
            }
            // Right after benign wait timeout, model verifies completion -> MUST NOT be blocked by Verification Guard!
            return MakeSse(CompletedToolCallSse("w2", "cw2", "mark_task_complete", new
            {
                summary = "Dosya indirmesi doğrulandı ve tamamlandı."
            }));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var agent = CreateTestAgent(http, out var mem, out var bud, out var scr, out _,
            (act, _) =>
            {
                if (act.Type == "wait_for_screen_change")
                {
                    return Task.FromResult<ActionExecutionResult?>(new ActionExecutionResult
                    {
                        Success = false,
                        IsBenignWaitTimeout = true,
                        LayerUsed = ActionExecutionLayer.LocalSystemCommand,
                        Message = "No major screen change within 2000ms; ready to re-inspect."
                    });
                }
                return Task.FromResult<ActionExecutionResult?>(new ActionExecutionResult { Success = true, Message = "Clicked Download" });
            });
        agent.DiagnosticLogged += line => diagLines.Add(line);

        try
        {
            var res = await agent.SubmitCommandAsync("indirme butonuna tıkla ve bekle", InputOrigin.Text);
            Assert.True(res.Succeeded, res.StatusSummary);
            Assert.Equal(TaskOutcome.Completed, res.Outcome);
            // Only 2 calls (NO extra Verification Guard rejection turn!)
            Assert.True(efforts.Count == 2, $"Expected 2 calls, got {efforts.Count}. Efforts=[{string.Join(",", efforts)}], PrevIds=[{string.Join(",", prevIds)}], Diag=[{string.Join(" | ", diagLines)}]");
            // Sticky "low" chain stayed intact across benign wait timeout!
            Assert.All(efforts, e => Assert.Equal("low", e));
            Assert.Equal("w1", prevIds[1]);
            // Zero Pre-Think scheduled on click + wait_for_screen_change!
            Assert.Equal(0, res.PreThinkScheduled);
            Assert.DoesNotContain(diagLines, l => l.Contains("[Verification Guard]"));
        }
        finally
        {
            scr.Dispose();
            bud.Dispose();
            mem.Dispose();
        }
    }

    [Fact]
    public void V232_PreThink_SkipsNonGameClickPlusWaitForScreenChange_WhilePreservingRealtimeAndBoardOverlap()
    {
        var pdfMenuWait = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t-pdf", StepIndex: 2,
            PlannedActions: new[]
            {
                new DesktopAction { Type = "click", X = 180, Y = 120, TargetName = "Download PDF" },
                new DesktopAction { Type = "wait_for_screen_change", TimeoutMs = 2500 }
            },
            ActiveWindowTitle: "Sales Sheet - Google Sheets - Brave", ActiveProcessName: "brave",
            IsContinuousLoop: false, IsRealtimeGame: false, IsTerraActive: false, IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0, ConsecutiveFailures: 0, SuccessfulStepsInTask: 1,
            RecentScreenMotionRatio: 0.01, HasActiveAppSkill: false, HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false, SessionPreThinkStarted: 0, SessionPreThinkInvalidated: 0,
            IsTurnBasedStrategy: false));
        Assert.False(pdfMenuWait.ShouldPreThink);
        Assert.Equal("expected_ui_transition_wait", pdfMenuWait.Reason);

        // Turn-based strategy game (Chess opponent move wait) MUST STILL preserve Pre-Think overlap!
        var chessOpponentWait = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t-chess", StepIndex: 4,
            PlannedActions: new[]
            {
                new DesktopAction { Type = "drag", X = 400, Y = 600, EndX = 400, EndY = 480 },
                new DesktopAction { Type = "wait_for_screen_change", TimeoutMs = 2500 }
            },
            ActiveWindowTitle: "Play Stockfish level 1 • lichess.org - Brave", ActiveProcessName: "brave",
            IsContinuousLoop: true, IsRealtimeGame: false, IsTerraActive: false, IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0, ConsecutiveFailures: 0, SuccessfulStepsInTask: 3,
            RecentScreenMotionRatio: 0.02, HasActiveAppSkill: false, HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false, SessionPreThinkStarted: 1, SessionPreThinkInvalidated: 0,
            IsTurnBasedStrategy: true));
        Assert.True(chessOpponentWait.ShouldPreThink, chessOpponentWait.Reason);
    }

    // ─── 2.1 Policy-Compliant invalid_prompt Handling & Zero Session Pollution ───

    [Fact]
    public async Task V232_InvalidPromptError_StopsCleanly_MarksFailed_LocalizedMessage_NoSessionPollution()
    {
        int apiCalls = 0;
        var handler = new MockHttpHandler((_, _, _) =>
        {
            apiCalls++;
            return Task.FromResult(MakeSse(FailedSse(
                "invalid_prompt",
                "Invalid prompt: your prompt was flagged as potentially violating our usage policy. Please try again with a different prompt: https://platform.openai.com/docs/guides/reasoning#advice-on-prompting")));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var agent = CreateTestAgent(http, out var mem, out var bud, out var scr, out _, uiLang: "tr");

        try
        {
            var res = await agent.SubmitCommandAsync("ekrandaki PDF dosyasını öne getir", InputOrigin.Text);

            // ZERO automatic retry/bypass/obfuscation!
            Assert.Equal(1, apiCalls);
            Assert.False(res.Succeeded);
            Assert.Equal(TaskOutcome.Failed, res.Outcome);

            // Clean localized Turkish message (NOT raw English URL!)
            Assert.Equal(LocalizationService.GetForLanguage("tr", "msg_policy_prompt_rejected"), res.StatusSummary);
            Assert.DoesNotContain("invalid_prompt", res.StatusSummary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("platform.openai.com", res.StatusSummary, StringComparison.OrdinalIgnoreCase);

            // Zero session.json / recentTurns pollution!
            string conv = mem.FormatRecentConversation(10, 4000);
            Assert.DoesNotContain("invalid_prompt", conv, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("usage policy", conv, StringComparison.OrdinalIgnoreCase);

            string sessionPath = Path.Combine(_work.FullName, "memory", "session.json");
            if (File.Exists(sessionPath))
            {
                string sessionJson = File.ReadAllText(sessionPath);
                Assert.DoesNotContain("invalid_prompt", sessionJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("platform.openai.com", sessionJson, StringComparison.OrdinalIgnoreCase);
            }

            // Defense in depth: even direct AddSessionTurn rejects raw invalid_prompt assistant error text
            mem.AddSessionTurn("assistant", "invalid_prompt: your prompt was flagged as potentially violating our usage policy.");
            Assert.DoesNotContain("invalid_prompt", mem.FormatRecentConversation(10, 4000), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            scr.Dispose();
            bud.Dispose();
            mem.Dispose();
        }
    }

    [Fact]
    public void V232_All12Locales_ContainPolicyPromptRejectedKey()
    {
        var enDict = LocalizationService.LoadLocaleDictionary("en");
        Assert.True(enDict.ContainsKey("msg_policy_prompt_rejected"));

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = LocalizationService.LoadLocaleDictionary(lang.Code);
            Assert.Equal(enDict.Count, dict.Count);
            string val = LocalizationService.GetForLanguage(lang.Code, "msg_policy_prompt_rejected");
            Assert.False(string.IsNullOrWhiteSpace(val), $"Missing msg_policy_prompt_rejected in {lang.Code}");
            Assert.NotEqual("msg_policy_prompt_rejected", val);
        }
    }

    // ─── 2.2 O(n) Linear HTML/SVG Sanitizer & StepsExecuted Log Cap ───

    [Fact]
    public void V232_ExtractReadableTextFromHtml_StripsNestedAndUnclosedSvgPaths_AndBase64Blobs_InLinearTime()
    {
        var sb = new StringBuilder(520_000);
        sb.Append("<html><head><title>API Pricing 2026</title><style>.x{color:red}</style></head><body>");
        sb.Append("<h1>Model Pricing Overview</h1><p>Standard model costs $3.00 per 1M input tokens and $15.00 per 1M output tokens.</p>");
        // Add ~480 KB of nested SVGs, massive <path d="M..."> coordinates, base64 images, and an unclosed truncated <svg> at EOF!
        for (int i = 0; i < 600; i++)
        {
            sb.Append("<svg viewBox=\"0 0 100 100\"><svg><path d=\"M29.82 14.55 L88.12 91.44 C12.1 45.2 66.7 88.9 99.1 10.2 Z\"/></svg></svg>");
            sb.Append("<img src=\"data:image/png;base64," + new string('A', 240) + "\"/>");
        }
        sb.Append("<p>Prompt caching reduces repeated input token cost by 90%.</p>");
        // Unclosed truncated <svg> + unclosed <path> right at EOF (classic truncated fetch bug!)
        sb.Append("<svg viewBox=\"0 0 24 24\"><path d=\"M10.5 20.5 L30.5 40.5 L50.5 60.5 L70.5 80.5 L90.5 100.5");

        var sw = Stopwatch.StartNew();
        var (title, body) = ComputerUseEngine.ExtractReadableTextFromHtml(sb.ToString());
        sw.Stop();

        Assert.Equal("API Pricing 2026", title);
        Assert.Contains("$3.00 per 1M input tokens", body);
        Assert.Contains("reduces repeated input token cost by 90%", body);
        Assert.DoesNotContain("<svg", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<path", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("M29.82", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:image/", body, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected fast O(n) HTML sanitization (<250ms on ~500KB), took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void V232_StepsExecuted_TruncatesVerboseWebFetchLogs_WithoutTruncatingModelToolOutput()
    {
        string hugeWebOutput = "[S2/LocalSystemCommand] OK: " + new string('X', 4500);
        string persisted = AgentOrchestrator.FormatPersistedStepLine(hugeWebOutput);
        Assert.True(persisted.Length <= 620, $"Expected persisted step line <= 620 chars, got {persisted.Length}");
        Assert.EndsWith("… [truncated]", persisted);

        string shortLine = "[S1/UiAutomation] OK: Clicked Save";
        Assert.Equal(shortLine, AgentOrchestrator.FormatPersistedStepLine(shortLine));
    }

    // ─── 3.1 Two-Layer Audio Control Transparency (OS Mixer vs In-Player Slider) ───

    [Fact]
    public void V232_WasapiAdjustAppVolume_ReportsOsMixerAtMaxHint_WhenAlready100Percent()
    {
        string alreadyMax = WasapiAudioEngine.FormatAppVolumeResultMessage(
            languageCode: "tr", matchedLabel: "youtube", prevPct: 100, finalPct: 100,
            deltaRatio: 0.15f, absolutePercent: null, mute: null, isWebOrMediaApp: true);
        Assert.Contains("OS_MIXER_AT_MAX", alreadyMax);
        Assert.Contains("slider", alreadyMax, StringComparison.OrdinalIgnoreCase);

        string normalRaise = WasapiAudioEngine.FormatAppVolumeResultMessage(
            languageCode: "tr", matchedLabel: "youtube", prevPct: 50, finalPct: 65,
            deltaRatio: 0.15f, absolutePercent: null, mute: null, isWebOrMediaApp: true);
        Assert.DoesNotContain("OS_MIXER_AT_MAX", normalRaise);

        string alreadyMin = WasapiAudioEngine.FormatAppVolumeResultMessage(
            languageCode: "en", matchedLabel: "spotify", prevPct: 0, finalPct: 0,
            deltaRatio: -0.15f, absolutePercent: null, mute: null, isWebOrMediaApp: true);
        Assert.Contains("OS_MIXER_AT_MIN", alreadyMin);
    }

    // ─── 3.2 Zero-Noise Clear Voice Commands & Deferred Follow-Up Routing ───

    [Fact]
    public void V232_MidTaskSpeech_ZeroNoiseClearCommand_NotDroppedAsIgnoreNoise()
    {
        // Real audit case #1: "YouTube'un sesini biraz açar mısın?" (noise=0.00, conf=0.24, choice=replace_new_task)
        var volCmd = AdaptiveModelRouter.ResolveMidTaskDecision(
            chosen: "replace_new_task", conf: 0.24, noiseProb: 0.00,
            lowerUtterance: "youtube'un sesini biraz açar mısın?", origin: InputOrigin.Voice);
        Assert.NotEqual(MidTaskSpeechAction.IgnoreNoise, volCmd);
        Assert.Equal(MidTaskSpeechAction.SteerActiveTask, volCmd);

        // English equivalent
        var enVolCmd = AdaptiveModelRouter.ResolveMidTaskDecision(
            chosen: "replace_new_task", conf: 0.28, noiseProb: 0.02,
            lowerUtterance: "can you turn volume up a bit", origin: InputOrigin.Voice);
        Assert.NotEqual(MidTaskSpeechAction.IgnoreNoise, enVolCmd);
    }

    [Fact]
    public void V232_MidTaskSpeech_DeferredFollowUp_LikeSonraAc_SteersInsteadOfDroppingOrCancelling()
    {
        // Real audit case #2: "Sonra aç." (noise=0.00, conf=0.31, choice=replace_new_task) while PDF is downloading
        var sonraAc = AdaptiveModelRouter.ResolveMidTaskDecision(
            chosen: "replace_new_task", conf: 0.31, noiseProb: 0.00,
            lowerUtterance: "sonra aç.", origin: InputOrigin.Voice);
        Assert.Equal(MidTaskSpeechAction.SteerActiveTask, sonraAc);

        var thenOpen = AdaptiveModelRouter.ResolveMidTaskDecision(
            chosen: "replace_new_task", conf: 0.34, noiseProb: 0.01,
            lowerUtterance: "then open it", origin: InputOrigin.Voice);
        Assert.Equal(MidTaskSpeechAction.SteerActiveTask, thenOpen);
    }

    [Fact]
    public void V232_MidTaskSpeech_HighNoiseOrSingleFillerWord_StillIgnored()
    {
        // Background static / high noiseProb -> STILL ignored
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.32, noiseProb: 0.55, lowerUtterance: "sesi aç"));

        // Single meaningless filler word with low confidence -> STILL ignored
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("steer_active_task", conf: 0.25, noiseProb: 0.05, lowerUtterance: "hm"));

        // Past-tense observation glitch (V14 regression guarantee) -> STILL ignored
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.15, noiseProb: 0.10, lowerUtterance: "bir sayfa indi"));
    }

    // ─── 3.3 Mood-Aware Loop Detection & Honest Q&A Outcome After Fetch 403 ───

    [Fact]
    public void V232_IsContinuousLoopRequested_PastTenseChat_DoesNotTriggerReactiveLoop()
    {
        // Past-tense conversational remarks MUST NOT trigger continuous game loop!
        Assert.False(AgentOrchestrator.IsContinuousLoopRequested("Yani bayağı oynadın yani."));
        Assert.False(AgentOrchestrator.IsContinuousLoopRequested("Güzel oynadık bugün."));
        Assert.False(AgentOrchestrator.IsContinuousLoopRequested("Çok iyi oynamışsın."));
        Assert.False(AgentOrchestrator.IsContinuousLoopRequested("We played chess earlier."));

        // Genuine imperative/request game-play commands MUST STILL trigger continuous loop!
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("Satranç oyna"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("Bu oyunu oynar mısın?"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("Hadi oynayalım"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("Oynamaya devam et"));
    }

    [Fact]
    public void V232_EvaluateHonestTaskOutcome_QaAnsweredAfterFetch403_MarksCompleted_WhileUnverifiedDesktopStillPartial()
    {
        // Question cleanly answered after a recoverable fetch_web_page HTTP 403 -> Completed!
        var qaAfter403 = AgentOrchestrator.EvaluateHonestTaskOutcome(
            taskCompleted: false,
            requestedOutcome: null,
            summary: "Pama, Minecraft: Story Mode oyunundaki yapay zeka antagonisti PAMA'dır.",
            lastBatchHadHardError: true,
            successfulSteps: 2,
            unverifiedZeroProgress: false,
            validDirectReply: true,
            recoverableSourceErrorOnly: true);
        Assert.Equal(TaskOutcome.Completed, qaAfter403);

        // Unverified desktop task admitting failure -> STILL Partial!
        var unverifiedDesktop = AgentOrchestrator.EvaluateHonestTaskOutcome(
            taskCompleted: true,
            requestedOutcome: null,
            summary: "Değişiklikleri doğrulayamadım, tamamlanmış gibi göstermiyorum.",
            lastBatchHadHardError: false,
            successfulSteps: 3,
            unverifiedZeroProgress: false,
            validDirectReply: false);
        Assert.Equal(TaskOutcome.Partial, unverifiedDesktop);
    }

    // ─── 4.1 Pure Social Acknowledgement Low-Cost Path vs Full-Vision Screen Question ───

    [Fact]
    public async Task V232_PureSocialAcknowledgement_SkipsScreenshotAndUsesLowEffort_WhileScreenQuestionKeepsFullVision()
    {
        Assert.True(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Teşekkürler."));
        Assert.True(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("İyi bari."));
        Assert.True(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Tamam, yeterli. Ben sana bilgilendirmek amacıyla soruyorum."));
        Assert.True(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Thanks!"));
        Assert.False(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Ne videosu bu?"));
        Assert.False(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Ekranda ne var?"));
        Assert.False(AgentOrchestrator.IsPureSocialOrAcknowledgementChat("Bu tuş ne yapıyor?"));

        var capturedPayloads = new List<(string? Effort, bool HasImage)>();
        var handler = new MockHttpHandler(async (req, callNum, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(body)!;
            string? effort = json["reasoning"]?["effort"]?.GetValue<string>();
            bool hasImage = body.Contains("\"input_image\"", StringComparison.Ordinal);
            capturedPayloads.Add((effort, hasImage));
            return MakeSse(CompletedTextSse($"chat_{callNum}", callNum == 1 ? "Rica ederim!" : "Ekranda bir video oynatıcı görünüyor."));
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var agent = CreateTestAgent(http, out var mem, out var bud, out var scr, out _);

        try
        {
            var social = await agent.SubmitCommandAsync("Teşekkürler.", InputOrigin.Text);
            Assert.True(social.Succeeded);

            var screenQa = await agent.SubmitCommandAsync("Ekranda ne görüyorsun?", InputOrigin.Text);
            Assert.True(screenQa.Succeeded);

            Assert.Equal(2, capturedPayloads.Count);
            // Pure social acknowledgement -> NO screenshot image, fast "low" reasoning effort!
            Assert.Equal("low", capturedPayloads[0].Effort);
            Assert.False(capturedPayloads[0].HasImage);

            // Real screen question -> FULL screenshot image + FULL "medium" reasoning effort!
            Assert.Equal("medium", capturedPayloads[1].Effort);
            Assert.True(capturedPayloads[1].HasImage);
        }
        finally
        {
            scr.Dispose();
            bud.Dispose();
            mem.Dispose();
        }
    }

    // ─── 4.2 STT -> TaskId Attribution & 100-Task tasks.json Mirror Capacity ───

    [Fact]
    public async Task V232_VoiceSttUsage_ReassignedToSpawnedTaskId_ReconcilesInFinalizeTask()
    {
        var handler = new MockHttpHandler((_, _, _) =>
            Task.FromResult(MakeSse(CompletedTextSse("r_voice_1", "Rica ederim!"))));

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var agent = CreateTestAgent(http, out var mem, out var bud, out var scr, out _);

        try
        {
            // Simulate an STT usage row recorded under temporary "voice-stt" task_id right before SubmitCommandAsync
            var sttRow = bud.RecordUsage(new UsageRecord
            {
                ModelId = "gpt-transcribe",
                Endpoint = "/v1/audio/transcriptions",
                TaskId = "voice-stt",
                AudioInputTokens = 32,
                EstimatedCostUsd = 0.000150m,
                LatencyMs = 420
            });
            Assert.True(sttRow.Id > 0);

            var res = await agent.SubmitCommandAsync("Teşekkürler.", InputOrigin.Voice, sttUsageIds: new[] { sttRow.Id });
            Assert.True(res.Succeeded);
            Assert.Equal(1, res.SttCallCount);

            var dbSummary = bud.GetTaskUsageSummary(res.TaskId);
            Assert.Equal(1, dbSummary.SttCalls);
            Assert.Equal(1, dbSummary.ResponsesCalls);
            Assert.Equal(2, dbSummary.TotalCalls);
            Assert.Equal(dbSummary.ConfirmedCostUsd, res.EstimatedCostUsd);
            Assert.True(res.EstimatedCostUsd >= 0.000150m);
        }
        finally
        {
            scr.Dispose();
            bud.Dispose();
            mem.Dispose();
        }
    }

    [Fact]
    public void V232_MemoryStore_TasksMirrorRetainsUpTo100RecentTasks()
    {
        using var memory = new MemoryStore(_work.FullName);

        for (int i = 1; i <= 115; i++)
        {
            memory.SaveTaskHistory(new TaskHistoryEntry
            {
                TaskId = $"task_{i:D3}",
                UserCommand = $"Command #{i}",
                ModelUsed = "gpt-6-luna",
                Succeeded = true,
                Outcome = TaskOutcome.Completed,
                StatusSummary = $"Done #{i}"
            });
        }

        // SQLite primary store retains all 115 (up to 500+)
        Assert.Equal(115, memory.GetRecentTasks(200).Count);

        // tasks.json mirror retains exactly 100 most recent tasks (expanded from 30 -> 100)
        string tasksJsonPath = Path.Combine(_work.FullName, "memory", "tasks.json");
        Assert.True(File.Exists(tasksJsonPath));
        var mirrored = JsonSerializer.Deserialize<List<TaskHistoryEntry>>(File.ReadAllText(tasksJsonPath))!;
        Assert.Equal(100, mirrored.Count);
        Assert.Equal("task_115", mirrored[0].TaskId);
        Assert.Equal("task_016", mirrored[^1].TaskId);
    }
}
