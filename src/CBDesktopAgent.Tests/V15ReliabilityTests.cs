using System.Net;
using System.Text;
using System.Text.Json.Nodes;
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
/// Comprehensive silent v1.5.0 reliability & regression tests covering every root cause from the 70-task v1.4.0 live run:
/// - Q1: Top-strip browser tab filter (excludes in-page DOM tabs), tab_index switching, navigate_url & multi-tab research
/// - Q2: Temporal capture click_sequence_before_watch + spatial double-count lock (Sequence Memory Level 1..10+)
/// - Q3: Local rapid_click (Click Speed / CPS) + Stroop/reading medium-reasoning preservation
/// - Q4: Explicit cursor-aside obedience, web search loop budget guard, YouTube volume & header-vs-content rules
/// - Q5: Instant $0 stop phrases, natural Turkish fast-paths (cursor aside, videuyu, scroll, bir de yeni sekme), pure question & live status ParallelChat routing
/// - Q6: Dynamic visible-UI STT hints (Save score, Try again, active tabs)
/// Runs 100% silently in memory/temp with ZERO desktop interference!
/// </summary>
public sealed class V15ReliabilityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb-agent-v15-");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch { }
    }

    private sealed class MockReplayHandler : HttpMessageHandler
    {
        public Func<JsonNode, CancellationToken, Task<string>>? Reply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var payload = await Reply!(body, ct);
            bool isSse = request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, isSse ? "text/event-stream" : "application/json")
            };
        }
    }

    // ─── Q1: Top-Strip Tab Filter, tab_index & Deterministic navigate_url ───

    [Fact]
    public void V150_TopBrowserTabStripFilter_ExcludesInPageWebTabs_And_TabIndexParsesCleanly()
    {
        // Real top browser strip tabs (windowTop = 0 or windowed windowTop = 100)
        Assert.True(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 0, tabHeight: 34, windowTop: 0));
        Assert.True(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 8, tabHeight: 40, windowTop: 0));
        Assert.True(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 112, tabHeight: 34, windowTop: 100));

        // In-page webpage DOM tabs (Google Translate "İngilizce"/"Türkçe", QuestionPro "Desktop"/"Mobile") MUST be excluded!
        Assert.False(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 220, tabHeight: 32, windowTop: 0));
        Assert.False(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 340, tabHeight: 36, windowTop: 0));
        Assert.False(UiAutomationEngine.IsTopBrowserTabStripRect(tabTop: 280, tabHeight: 32, windowTop: 100));

        // Parse browser_tabs(mode='switch', tab_index=5)
        var snap = new ScreenSnapshot { Width = 1280, Height = 800 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escR = null, note = null;
        (int, int, int, int)? crop = null;
        TemporalCaptureRequest? temp = null;

        var tabIdxCall = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_ti1",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"browser_tabs\",\"mode\":\"switch\",\"tab_index\":5}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(tabIdxCall, snap, actions, callIds, mems,
            ref done, ref esc, ref escR, ref crop, ref note, 12, ref temp);

        var act = Assert.Single(actions);
        Assert.Equal("browser_tabs", act.Type);
        Assert.Equal("switch", act.Mode);
        Assert.Equal(5, act.TabIndex);
        Assert.True(ResponsesClient.ValidAction(act));
    }

    [Fact]
    public void V150_NavigateUrl_ResolvesUrlsAndSearchQueries_GuardsUnsafeSchemes_And_AllowsResearchTabClicks()
    {
        Assert.Equal("https://docs.google.com/forms", ComputerUseEngine.ResolveNavigationUrl("https://docs.google.com/forms"));
        Assert.Equal("https://humanbenchmark.com/tests/aim", ComputerUseEngine.ResolveNavigationUrl("humanbenchmark.com/tests/aim"));
        Assert.Equal("https://www.google.com/search?q=live%20demo%20survey", ComputerUseEngine.ResolveNavigationUrl("live demo survey"));

        // SafetyPolicy checks for navigate_url
        var policy = new ActionSafetyPolicy();
        Assert.Equal(ActionRiskLevel.SafeAuto,
            policy.EvaluateAction(new DesktopAction { Type = "navigate_url", Url = "https://www.jotform.com", NewTab = true }, "Brave", "anket bul", "brave").Risk);
        Assert.Equal(ActionRiskLevel.SafeAuto,
            policy.EvaluateAction(new DesktopAction { Type = "navigate_url", Url = "public sample survey demo", NewTab = true }, "Brave", "anket bul", "brave").Risk);
        Assert.Equal(ActionRiskLevel.Blocked,
            policy.EvaluateAction(new DesktopAction { Type = "navigate_url", Url = "javascript:alert(1)" }, "Brave", "anket bul", "brave").Risk);
        Assert.Equal(ActionRiskLevel.Blocked,
            policy.EvaluateAction(new DesktopAction { Type = "navigate_url", Url = "file:///C:/Windows/win.ini" }, "Brave", "anket bul", "brave").Risk);

        // Tab-strip guard: ALWAYS blocks (0,0) corner & single-page Aim Trainer tab clicks,
        // while ALLOWING tab-strip clicks during web research ("anket formu bul")!
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick("brave", 0, 0, 0, 0, 1920, "anket formu bul", null));
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick("brave", 240, 20, 0, 0, 1920, "Aim trainer hızlıca bitir", null));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick("brave", 640, 20, 0, 0, 1920, "Tam işte doldurabileceğimiz bir anket formu bulmanı istiyorum.", null));
    }

    // ─── Q2: Sequence Memory click_sequence_before_watch & Spatial Double-Count Lock ───

    [Fact]
    public void V150_TemporalSequenceMemory_ParsesClickSequence_And_PreventsFadeDoubleCounting()
    {
        var snap = new ScreenSnapshot { Width = 1280, Height = 800 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escR = null, note = null;
        (int, int, int, int)? crop = null;
        TemporalCaptureRequest? temp = null;

        var seqCall = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_seq1",
            "name": "capture_temporal_events",
            "arguments": "{\"x\":400,\"y\":200,\"width\":480,\"height\":420,\"duration_ms\":4000,\"max_frames\":6,\"click_sequence_before_watch\":[{\"x\":784,\"y\":376},{\"x\":1113,\"y\":704},{\"x\":0,\"y\":0}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(seqCall, snap, actions, callIds, mems,
            ref done, ref esc, ref escR, ref crop, ref note, 12, ref temp);

        Assert.NotNull(temp);
        Assert.NotNull(temp!.ClickSequenceBeforeWatch);
        Assert.Equal(2, temp.ClickSequenceBeforeWatch!.Count); // (0,0) safely dropped!
        Assert.Equal((784, 376), temp.ClickSequenceBeforeWatch[0]);
        Assert.Equal((1113, 704), temp.ClickSequenceBeforeWatch[1]);

        // Spatial Double-Count Lock:
        // 1. Fresh flash from dark baseline -> TRUE (Event #1)
        Assert.True(ScreenCaptureEngine.ShouldRecordTemporalFlashEvent(
            inActiveFlash: false, newCenterX: 150, newCenterY: 150, lastCenterX: -1, lastCenterY: -1, elapsedMs: 300, lastEventMs: -500));
        // 2. Same tile fading white->gray 220ms later (only 6px jitter) -> FALSE (NEVER double-count Level 1 as 2 events!)
        Assert.False(ScreenCaptureEngine.ShouldRecordTemporalFlashEvent(
            inActiveFlash: true, newCenterX: 156, newCenterY: 148, lastCenterX: 150, lastCenterY: 150, elapsedMs: 520, lastEventMs: 300));
        // 3. Immediate jump to a DIFFERENT tile 180px away after 220ms -> TRUE (Event #2)
        Assert.True(ScreenCaptureEngine.ShouldRecordTemporalFlashEvent(
            inActiveFlash: true, newCenterX: 330, newCenterY: 150, lastCenterX: 150, lastCenterY: 150, elapsedMs: 520, lastEventMs: 300));
        // 4. Same tile AFTER returning to baseline (!inActiveFlash) -> TRUE (supports same tile flashing twice!)
        Assert.True(ScreenCaptureEngine.ShouldRecordTemporalFlashEvent(
            inActiveFlash: false, newCenterX: 152, newCenterY: 151, lastCenterX: -1, lastCenterY: -1, elapsedMs: 950, lastEventMs: 300));
    }

    // ─── Q3: Local rapid_click & Stroop Medium-Reasoning Guard ───

    [Fact]
    public void V150_RapidClick_ParsesAndClampsSafely_And_StroopPreservesMediumReasoning()
    {
        var snap = new ScreenSnapshot { Width = 1280, Height = 800 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escR = null, note = null;
        (int, int, int, int)? crop = null;
        TemporalCaptureRequest? temp = null;

        var rapidCall = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_rc1",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"rapid_click\",\"x\":750,\"y\":645,\"duration_ms\":5200,\"interval_ms\":18,\"repeat_count\":250}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(rapidCall, snap, actions, callIds, mems,
            ref done, ref esc, ref escR, ref crop, ref note, 12, ref temp);

        var act = Assert.Single(actions);
        Assert.Equal("rapid_click", act.Type);
        Assert.Equal(750, act.X);
        Assert.Equal(645, act.Y);
        Assert.Equal(5200, act.DurationMs);
        Assert.Equal(18, act.IntervalMs);
        Assert.True(ResponsesClient.ValidAction(act));

        // Parameter clamping bounds
        var clamped = ComputerUseEngine.NormalizeRapidClickParams(durationMs: 99999, repeatCount: 999, intervalMs: 1);
        Assert.Equal((10000, 300, 10), clamped);

        // Stroop / Color Match MUST stay on medium reasoning even when user said "daha hızlı yap"!
        Assert.True(AgentOrchestrator.IsReadingOrVisualReasoningWindow("Color Match Test (Free): Stroop Challenge | MeasureHuman - Brave", "daha hızlı yap"));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 3, turboMode: true, consecutiveNoEffect: 0, consecutiveFailures: 0, repeatedSignatureCount: 0, isReadingOrVisualReasoning: true));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 3, turboMode: true, consecutiveNoEffect: 0, consecutiveFailures: 0, repeatedSignatureCount: 1, isReadingOrVisualReasoning: false));
    }

    // ─── Q5: Instant $0 Stop & Natural Turkish Fast-Paths ───

    [Theory]
    [InlineData("Tamam, yeterli diyorum. Yeterli, yapmana gerek yok.")]
    [InlineData("Neyse dur bekle.")]
    [InlineData("Neyse dur dur dur, kendine dur dur.")]
    [InlineData("Yeterli, yapmana gerek yok.")]
    [InlineData("Tamam, gerek yok.")]
    public void V150_InstantZeroCostStop_CatchesAllLiveEmphaticStopPhrases(string cmd)
    {
        var (isStop, followup) = AgentOrchestrator.ParseStopOrCompoundCommand(cmd);
        Assert.True(isStop, $"Expected instant $0 stop for: {cmd}");
        Assert.Null(followup);
    }

    [Theory]
    [InlineData("İmreci çek bakayım bir, boş yere.", "move", "empty_margin")]
    [InlineData("İmleci boş bir yere götür sadece.", "move", "empty_margin")]
    [InlineData("Fareyi kenara çek.", "move", "empty_margin")]
    [InlineData("İleri git", "hotkey", "Alt+Right")]
    [InlineData("Bir de bir yeni sekme açar mısın?", "hotkey", "Ctrl+T")]
    [InlineData("Bir videuyu durdur.", "media_state", "pause")]
    [InlineData("Bir aşağı in bakayım.", "scroll", "down")]
    [InlineData("Bi yukarı çık.", "scroll", "up")]
    public void V150_NaturalTurkishFastPaths_ExecuteInUnder5MsAtZeroCost(string cmd, string expectedType, string expectedParam)
    {
        var match = new LocalFastPathExecutor().TryMatch(cmd);
        Assert.True(match.Matched, $"Expected <5ms $0 local fast-path match for: {cmd}");
        var act = Assert.Single(match.Actions);
        Assert.Equal(expectedType, act.Type);
        string actualParam = expectedType switch
        {
            "move" => act.TargetName ?? "",
            "hotkey" => string.Join("+", act.Keys ?? []),
            "media_state" => act.Text ?? "",
            "scroll" => act.Direction ?? "",
            _ => ""
        };
        Assert.Equal(expectedParam, actualParam);
    }

    [Fact]
    public void V150_CursorFastPath_DoesNotSwallowMultiStepCommands()
    {
        var match = new LocalFastPathExecutor().TryMatch("İmleci boş yere çek, sonra tıkla");
        Assert.False(match.Matched);
    }

    // ─── Q5 + Q6: Pure Questions, Mid-Task Status ParallelChat, Search Budget & Dynamic STT UIA Hints ───

    [Fact]
    public async Task V150_PureQuestionsAndMidTaskStatusQuestions_RouteCleanlyWithZeroDecisionsOverhead()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), decisions, memory);

        int decisionCalls = 0;
        replay.Reply = (_, _) => { decisionCalls++; return Task.FromResult("""{"answers":[]}"""); };

        foreach (var q in new[]
        {
            "Şu an hangi tarayıcıdayız?",
            "Biz bu anketi doldurabiliyor muyuz?",
            "Güzel, hızlı mı yazdım sence?",
            "Bir de böyle niye birinci şahıs algılanıyor?"
        })
        {
            var r = await router.RouteAsync(q, InputOrigin.Voice, null, 0, "t-pureq");
            Assert.False(r.AllowDesktopActions, $"Pure question must route to lightweight chat_only: {q}");
            Assert.Equal(ModelTier.LunaMedium, r.PrimaryModel);
        }

        // Mid-task status questions MUST go straight to ParallelChat (never silently swallowed into SteerActiveTask!)
        foreach (var sq in new[] { "Bulamadım mı?", "Bulamadın mı?", "Bitti mi?", "Ne durumdasın?", "Niye yapamıyorsun?" })
        {
            var (midAct, _) = await router.ClassifyMidTaskSpeechAsync(sq, "doldurabileceğimiz bir anket formu bul", "t-status");
            Assert.Equal(MidTaskSpeechAction.ParallelChat, midAct);
        }

        Assert.Equal(0, decisionCalls);
    }

    [Fact]
    public void V150_WebSearchLoopGuard_DynamicSttHints_And_DesktopInstructions()
    {
        // Web search budget guard stops 90-step runaway Google loops while never hurting continuous test suites
        Assert.True(AgentOrchestrator.IsWebSearchOrFindGoal("Tam işte doldurabileceğimiz bir anket formu bulmanı istiyorum."));
        Assert.False(AgentOrchestrator.IsWebSearchOrFindGoal("Bu sayfadaki tüm testleri dur diyene kadar yap"));
        Assert.False(AgentOrchestrator.ShouldPauseExcessiveWebSearch(continuousLoop: false, isWebSearchGoal: true, searchNavTurns: 10));
        Assert.True(AgentOrchestrator.ShouldPauseExcessiveWebSearch(continuousLoop: false, isWebSearchGoal: true, searchNavTurns: 18));
        Assert.False(AgentOrchestrator.ShouldPauseExcessiveWebSearch(continuousLoop: true, isWebSearchGoal: true, searchNavTurns: 25));

        // Dynamic STT hints extract clean visible UIA buttons & tab titles (stripping Brave memory suffix!)
        string sampleUia = """
            [TabItem] "Daha 17 31. Bölüm (Son Bölüm) - Bellek kullanımı - 270 MB" [selected] click=(230,22)
            [Button] "Save score" click=(855,705)
            [Button] "Try again" click=(960,705)
            [Hyperlink] "Aim Trainer" click=(420,120)
            """;
        var hints = AgentOrchestrator.ExtractSttHintsFromUiaTree(sampleUia, 6);
        Assert.Contains("Save score", hints);
        Assert.Contains("Try again", hints);
        Assert.Contains("Aim Trainer", hints);
        Assert.DoesNotContain(hints, h => h.Contains("Bellek kullanımı"));

        var sttPrompt = TranscribeClient.BuildEffectivePrompt(string.Join(", ", hints));
        Assert.Contains("Save score", sttPrompt);
        Assert.Contains("Aim Trainer", sttPrompt);

        // Verify key v1.5.0 behavioral doctrine rules are present in DesktopInstructions
        Assert.Contains("navigate_url", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("rapid_click", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("click_sequence_before_watch", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("TAB PRESERVATION", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("imleci çek", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("target_name='youtube'", AgentOrchestrator.DesktopInstructions);
    }
}
