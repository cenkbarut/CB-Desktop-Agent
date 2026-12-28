using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Comprehensive silent verification suite for CB Desktop Agent v1.6.0 (R1-R6):
/// - R1: Universal dynamic-counter title normalization & continuous rapid_click ($0 unlimited local burst)
/// - R2: Strict single-resolution coordinate space consistency across turns
/// - R3: Option A Hybrid Routing (0ms Decisions on typed & full voice commands, Voice Noise Gate only on 1-3 word fragments,
///       parallel Decisions only for free-form mid-task speech) + smart negation-guard excluding assistant meta-complaints
/// - R4: Smooth single-tab browser research, real page-load detection (never returning on "Yeni Sekme"),
///       and search-engine-only fruitless query counter that resets whenever a real article/site is read
/// - R5: Accurate task success accounting & anti-passive system prompts
/// 100% silent: never moves the physical mouse/keyboard or opens real browser windows.
/// </summary>
public sealed class V16ArchitectureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v16_");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch { }
    }

    private sealed class MockReplayHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string, Task<string>>? Reply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            var json = Reply != null ? await Reply(request, body) : """{"answers":[]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    // ─── R1: Universal Dynamic-Title Normalization & Continuous rapid_click ───

    [Theory]
    [InlineData("55 cookies - Cookie Clicker - Google Chrome", "62 cookies - Cookie Clicker - Google Chrome")]
    [InlineData("8,568 cookies - Cookie Clicker - Google Chrome", "11,088 cookies - Cookie Clicker - Google Chrome")]
    [InlineData("Cookie Clicker - Google Chrome", "0 cookies - Cookie Clicker - Google Chrome")]
    [InlineData("0 cookies - Cookie Clicker - Google Chrome", "Cookie Clicker - Google Chrome")]
    [InlineData("94,250.5 BTC - TradingView - Brave", "94,312.8 BTC - TradingView - Brave")]
    [InlineData("00:45 - Pomodoro Timer - Edge", "00:46 - Pomodoro Timer - Edge")]
    [InlineData("45% - Downloading File - Brave", "72% - Downloading File - Brave")]
    [InlineData("28 Aralık 2026 - CNN Türk - Yüksek bellek kullanımı - 809 MB", "28 Aralık 2026 - CNN Türk")]
    [InlineData("(1) Gmail - Gelen Kutusu - Brave", "(4) Gmail - Gelen Kutusu - Brave")]
    public void V160_DynamicCounterTitleTicks_NeverFalseAbortStaleGuardOrRapidClick(string before, string after)
    {
        Assert.False(
            ComputerUseEngine.IsSignificantTitleChange(before, after),
            $"Live counter/badge change must NOT trigger Stale Guard: '{before}' -> '{after}'");
    }

    [Theory]
    [InlineData("AA 60 saniyede bugün - Google'da Ara - Google Chrome", "60 saniyede bugün (28 Aralık 2026) - Google Chrome")]
    [InlineData("Cookie Clicker - Google Chrome", "YouTube - Google Chrome")]
    [InlineData("Human Benchmark - Sequence Memory - Brave", "Human Benchmark - Aim Trainer - Brave")]
    [InlineData("Page 1 - QA Playground - Brave", "Page 2 - QA Playground - Brave")]
    [InlineData("Daha 17 31. Bölüm - Kanal D - Brave", "Daha 17 32. Bölüm - Kanal D - Brave")]
    public void V160_RealPageOrEpisodeNavigation_StillTriggersStaleGuard(string before, string after)
    {
        Assert.True(
            ComputerUseEngine.IsSignificantTitleChange(before, after),
            $"Real page/tab navigation MUST still trigger Stale Guard: '{before}' -> '{after}'");
    }

    [Fact]
    public void V160_ContinuousRapidClick_ParsesSchemaAndSupportsUnlimitedLocalBurst()
    {
        var item = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_rapid_cont",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"rapid_click\",\"x\":290,\"y\":540,\"continuous\":true,\"interval_ms\":18,\"description\":\"Sürekli seri tıklanıyor\"}]}"
        }
        """)!;

        var actions = new List<DesktopAction>();
        var ids = new List<string>();
        var mem = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escReason = null;
        (int X, int Y, int W, int H)? crop = null;
        ResponsesClient.ParseCompletedOutputItem(item, null, actions, ids, mem, ref done, ref esc, ref escReason, ref crop, 16);

        var act = Assert.Single(actions);
        Assert.Equal("rapid_click", act.Type);
        Assert.True(act.Continuous);
        Assert.Equal(290, act.X);
        Assert.Equal(540, act.Y);
        Assert.True(ResponsesClient.ValidAction(act));

        // mode="continuous" alias normalizes cleanly to Continuous = true
        var aliasItem = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_rapid_alias",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"rapid_click\",\"x\":300,\"y\":500,\"mode\":\"continuous\"}]}"
        }
        """)!;
        var aliasActions = new List<DesktopAction>();
        ResponsesClient.ParseCompletedOutputItem(aliasItem, null, aliasActions, new(), new(), ref done, ref esc, ref escReason, ref crop, 16);
        Assert.True(Assert.Single(aliasActions).Continuous);

        // Continuous mode lifts the 10s/300-click cap cleanly while bounded mode stays strictly bounded
        var contParams = ComputerUseEngine.NormalizeRapidClickParams(null, null, 18, continuous: true);
        Assert.Equal((int.MaxValue, int.MaxValue, 18), contParams);
        var boundedParams = ComputerUseEngine.NormalizeRapidClickParams(5200, null, 18, continuous: false);
        Assert.Equal((5200, 300, 18), boundedParams);
    }

    // ─── R3: Option A Hybrid Routing (0ms Decisions on Typed & Full Voice) + Smart negation-guard ───

    [Fact]
    public async Task V160_OptionA_HybridRouting_ZeroDecisionsOnTypedAndFullVoiceCommands()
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
        replay.Reply = (_, _) =>
        {
            decisionCalls++;
            return Task.FromResult("""{"answers":[{"name":"is_garbled_noise","type":"predicate","probability":0.95},{"name":"route_target","type":"choice","choice":"ignore_noise","confidence":0.95}]}""");
        };

        // 1. ALL live-log typed desktop commands MUST bypass Decisions completely (0ms) and retain full desktop tools!
        memory.AddSessionTurn("assistant", "Testi senin yerine oynayıp beliren kare dizisini takip etmemi mi istiyorsun?");
        foreach (var typedDesktop in new[]
        {
            "bu testi yapar mısın?",
            "evet hadi hızlıca",
            "bugün türkiyede ne olmuş bi araştırsana",
            "bunu masaüstüme visual studio code ile rapor olarak yaazar mısın derli topşlu",
            "bakamamışsınki bizzat bak ve bana söyle",
            "bunu genel anlamdadada yapabilmen lazım neyse bekle",
            "lan"
        })
        {
            var r = await router.RouteAsync(typedDesktop, InputOrigin.Text, null, 0, "t-optA-text");
            Assert.False(r.UsedDecisionsApi, $"Typed command must NEVER burn Decisions API latency: {typedDesktop}");
            Assert.True(r.AllowDesktopActions, $"Typed command must retain screen+tools (Option A): {typedDesktop}");
            Assert.Equal(ModelTier.LunaMedium, r.PrimaryModel);
        }

        // 2. Read-only post-research & progress questions MUST skip Decisions too and stay lightweight chat (0 rogue clicks)
        foreach (var roq in new[]
        {
            "ne buldun genel olarak?",
            "şu ana kadar ne yaptın kısaca raporla?",
            "kaynaklara baktıklarına bizzat bakabişdin mi ama çerez uyarıları gibi gibi sorunlardan bakamadın herhalde"
        })
        {
            var r = await router.RouteAsync(roq, InputOrigin.Text, null, 0, "t-optA-roq");
            Assert.False(r.UsedDecisionsApi, $"Read-only question must skip Decisions: {roq}");
            Assert.False(r.AllowDesktopActions, $"Read-only question must stay chat_only: {roq}");
        }

        // 3. Full 4+ word spoken voice commands ALSO skip Decisions completely (Option A)
        var rVoiceFull = await router.RouteAsync("şu ekrandaki testi hemen başlatıp çözer misin", InputOrigin.Voice, null, 0, "t-optA-voice");
        Assert.False(rVoiceFull.UsedDecisionsApi);
        Assert.True(rVoiceFull.AllowDesktopActions);
        Assert.Equal(0, decisionCalls);

        // 4. Short 1-3 word ambiguous voice noise ("Tam kroma.") STILL hits the Voice Noise Gate and is safely ignored!
        var rNoise = await router.RouteAsync("Tam kroma.", InputOrigin.Voice, null, 0, "t-optA-noise");
        Assert.True(rNoise.UsedDecisionsApi);
        Assert.True(rNoise.ShouldIgnoreAsNoise);
        Assert.Equal(1, decisionCalls);
    }

    [Fact]
    public void V160_AffirmativeContinuationAndSmartNegationGuard_PreserveSafetyWithoutFalseBlocks()
    {
        // Expanded affirmative continuations (live log "evet hadi hızlıca")
        Assert.True(AdaptiveModelRouter.IsAffirmativeTaskContinuation("evet hadi hızlıca"));
        Assert.True(AdaptiveModelRouter.IsAffirmativeTaskContinuation("tamam hemen başla"));
        Assert.True(AdaptiveModelRouter.IsAffirmativeTaskContinuation("hadi çabuk yap"));
        Assert.True(AdaptiveModelRouter.IsAffirmativeTaskContinuation("olur seri ol"));

        // Assistant meta-complaints MUST NOT trigger desktop negation-guard ("Durdurdum. Yasaklanan işlemi yapmayacağım.")
        Assert.False(ActionSafetyPolicy.IsExplicitNegationCommand("senin işin ne bana birdaha böyle sorular yazma"));
        Assert.False(ActionSafetyPolicy.IsExplicitNegationCommand("bana bir daha gereksiz soru sorma"));
        Assert.False(ActionSafetyPolicy.IsExplicitNegationCommand("böyle saçma cevaplar yazma"));

        // Real desktop action prohibitions MUST remain 100% strictly enforced!
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Mesaj gönderme"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Açık YouTube videosuna yorum yapma"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Oraya yazma"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Dosyayı silme"));
    }

    // ─── R4 + R5: Real Page Load Detection, Productive Research Budget & Success Accounting ───

    [Theory]
    [InlineData("Yeni Sekme - Google Chrome", true)]
    [InlineData("New Tab - Brave", true)]
    [InlineData("Adsız - Google Chrome", true)]
    [InlineData("about:blank - Microsoft Edge", true)]
    [InlineData("", true)]
    [InlineData("Türkiye gündem bugün 28 Aralık 2026 - Google'da Ara - Google Chrome", false)]
    [InlineData("60 saniyede bugün (28 Aralık 2026) - Google Chrome", false)]
    public void V160_PlaceholderBrowserTitleDetection_PreventsPrematureNavigateReturn(string title, bool expectedPlaceholder)
    {
        Assert.Equal(expectedPlaceholder, ComputerUseEngine.IsPlaceholderBrowserTitle(title));
    }

    [Fact]
    public void V160_SmartSearchLoopGuard_ResetsOnRealArticleReadingWhileCatchingFruitlessSearchThrashing()
    {
        int count = 0;

        // 5 consecutive Google searches without reading a real site -> increments to 5
        for (int i = 0; i < 5; i++)
        {
            count = AgentOrchestrator.UpdateFruitlessSearchCounter(
                count,
                [new DesktopAction { Type = "navigate_url", Url = $"28 Aralık 2026 haberleri sorgu {i}" }],
                "Google'da Ara - Google Chrome",
                "28 Aralık 2026 haberleri - Google'da Ara - Google Chrome");
        }
        Assert.Equal(5, count);
        Assert.False(AgentOrchestrator.ShouldPauseExcessiveWebSearch(false, true, count));

        // Agent opens a REAL news article (AA) and scrolls/reads -> counter RESETS to 0 (productive research NEVER killed!)
        count = AgentOrchestrator.UpdateFruitlessSearchCounter(
            count,
            [new DesktopAction { Type = "scroll", Direction = "down", DeltaY = 560 }],
            "Doğu Akdeniz için kuvvetli yağış uyarısı - Google Chrome",
            "Doğu Akdeniz için kuvvetli yağış uyarısı - Google Chrome");
        Assert.Equal(0, count);

        // If agent genuinely thrashes 12 consecutive Google queries without opening any real site -> pauses cleanly!
        for (int i = 0; i < 12; i++)
        {
            count = AgentOrchestrator.UpdateFruitlessSearchCounter(
                count,
                [new DesktopAction { Type = "navigate_url", Url = $"anket sitesi deneme {i}" }],
                "Google'da Ara - Google Chrome",
                "anket sitesi - Google'da Ara - Google Chrome");
        }
        Assert.Equal(12, count);
        Assert.True(AgentOrchestrator.ShouldPauseExcessiveWebSearch(false, true, count));
    }

    [Fact]
    public void V160_SummaryFailureDetection_And_BehavioralDoctrineInDesktopInstructions()
    {
        // Verified grounded summary after cookie dismissal + scroll is NOT a failure summary!
        Assert.False(AgentOrchestrator.IsFailureOrBlockerSummaryText(
            "Bu kez çerez bildirimini kapatıp AA haberinin metnini aşağı kaydırarak okudum. Haberde Doğu Akdeniz'de sağanak uyarısı yer alıyor."));
        // Genuine blocker/failure summary IS detected
        Assert.True(AgentOrchestrator.IsFailureOrBlockerSummaryText("Görev tamamlanamadı; hedef buton bulunamadı."));
        Assert.True(AgentOrchestrator.IsFailureOrBlockerSummaryText("Bu turda yeni sonuç oluşmadı."));

        // Key v1.6.0 rules exist in static cached DesktopInstructions
        Assert.Contains("DIRECT CHAT vs ACTION RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("SINGLE RESEARCH TAB", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("OBSTACLE PERSISTENCE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("continuous=true", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("GROUNDING & MULTI-TAB RULE", AgentOrchestrator.DesktopInstructions);
    }
}
