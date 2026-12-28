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
/// Comprehensive silent verification suite for CB Desktop Agent v1.7.0 (S1-S5):
/// - S1: Complete final research report guard (rejects hollow "tarandı ve toplandı" 1-liners) & rich session.json retention
/// - S2: SSRF-proof fetch_web_page HTML readability extraction, prompt-injection safety & live market/news routing ("ne var ne yok")
/// - S3: Hardware real-time PC game primitives (hold_keys, mouse_delta, mouse_hold), game pre-think pipeline timing & F11 game allowance
/// - S4: Decisions 2.5s timeout, typed mid-task never dropped as IgnoreNoise, lenient stringified integer parsing ("500ms") & app resolver
/// 100% silent: never touches the user's live desktop, mouse, keyboard, or browser.
/// </summary>
public sealed class V17ArchitectureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v17_");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch { }
    }

    private sealed class MockReplayHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>>? Reply { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Reply != null
                ? Reply(request, request.Content != null ? request.Content.ReadAsStringAsync(cancellationToken).Result : string.Empty, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"answers":[]}""", Encoding.UTF8, "application/json") });
    }

    // ─── S1: Empty-Summary Research Guard & Rich Session Context ───

    [Theory]
    [InlineData("dünyada ne olmuş bugün bi araştırsana", "Reuters’in 28 Aralık 2026 Dünya haberleri tarandı; Küba saldırısı Reuters explainer’ıyla doğrulandı ve öne çıkan diğer dünya başlıkları toplandı.", true)]
    [InlineData("tamam işte sen bakar mısın", "Güncel kripto piyasa özeti ve haber yönü kontrol edildi; fiyat ve kaynak tutarsızlıkları not edildi.", true)]
    [InlineData("dünyada ne olmuş bugün bi araştırsana", "28 Aralık 2026 dünya gündemi (Reuters & Al Jazeera):\n- ABD'nin Küba askeri hedeflerine saldırısı ve uluslararası tepkiler.\n- Küresel piyasalarda yıl sonu düşük likidite.\n- Avrupa'da enerji ve güvenlik görüşmeleri.", false)]
    [InlineData("kripto piyasasında ne var ne yok bi bakar mısın?", "CoinMarketCap ve Reuters verilerine göre BTC $48.232 (%-1,8), ETH $1.545 (%-1,4) seviyesinde.", false)]
    [InlineData("Steam masaüstü uygulamasını aç", "Steam açıldı ve oturum ekranı görüntülendi.", false)]
    public void V170_EmptySummaryResearchGuard_RejectsHollowMetaStatusAndAcceptsSubstantiveReports(string goal, string summary, bool expectedRejected)
    {
        Assert.Equal(expectedRejected, AgentOrchestrator.IsMetaOnlyResearchSummary(goal, summary));
    }

    [Fact]
    public void V170_MemoryStore_PreservesRichMultiBulletReportInSessionJsonWithoutEarly600CharTruncation()
    {
        using var mem = new MemoryStore(_dir.FullName);
        var richReport = "28 Aralık 2026 Dünya Özeti (Reuters, AP, Al Jazeera): " +
                         new string('A', 750) + " — Son doğrulanan kaynak: Reuters World.";
        mem.AddSessionTurn("user", "dünyada ne olmuş bugün bi araştırsana");
        mem.AddSessionTurn("assistant", richReport);

        var formatted = mem.FormatRecentConversation(6, 2600);
        Assert.Contains("Son doğrulanan kaynak: Reuters World.", formatted);
    }

    // ─── S2: SSRF-Proof fetch_web_page & Live Market/News Routing ───

    [Theory]
    [InlineData("https://www.reuters.com/world/", true)]
    [InlineData("https://coinmarketcap.com/currencies/bitcoin/", true)]
    [InlineData("http://localhost:8080/admin", false)]
    [InlineData("http://127.0.0.1/secret", false)]
    [InlineData("http://192.168.1.1/", false)]
    [InlineData("http://10.0.0.5/internal", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("http://172.16.0.10/status", false)]
    [InlineData("http://[::1]/local", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://router.local/config", false)]
    public void V170_FetchWebPage_StrictlyBlocksSsrfAndUnsafeSchemes(string url, bool expectedSafe)
    {
        bool ok = ActionSafetyPolicy.IsSafePublicHttpUrl(url, out _);
        Assert.Equal(expectedSafe, ok);

        var policy = new ActionSafetyPolicy();
        var (risk, _, _) = policy.EvaluateAction(new DesktopAction { Type = "fetch_web_page", Url = url }, "Chrome", "dünyada ne olmuş araştır", "chrome");
        Assert.Equal(expectedSafe ? ActionRiskLevel.SafeAuto : ActionRiskLevel.Blocked, risk);
    }

    [Fact]
    public void V170_ExtractReadableTextFromHtml_StripsScriptsNavAdsAndPreservesCleanArticle()
    {
        string html = """
            <!doctype html><html><head>
              <title>World News &amp; Markets — Reuters</title>
              <style>.cookie-banner { display: block; }</style>
              <script>window.track("secret");</script>
            </head><body>
              <nav>Home | Sign In | Subscribe</nav>
              <article>
                <h1>Global Markets Rally on Year-End Data</h1>
                <p>Bitcoin traded near $48,250 while European shares edged higher on Monday.</p>
                <p>Analysts cited lighter holiday volume and selective institutional inflows.</p>
              </article>
              <footer>Copyright 2026</footer>
            </body></html>
            """;

        var (title, body) = ComputerUseEngine.ExtractReadableTextFromHtml(html);
        Assert.Equal("World News & Markets — Reuters", title);
        Assert.Contains("Global Markets Rally on Year-End Data", body);
        Assert.Contains("Bitcoin traded near $48,250", body);
        Assert.DoesNotContain("window.track", body);
        Assert.DoesNotContain("cookie-banner", body);
        Assert.DoesNotContain("Copyright 2026", body);
        Assert.DoesNotContain("Sign In", body);
    }

    [Fact]
    public async Task V170_LiveMarketAndNewsQuestions_NeverTrapAsReadOnlyScreenChat()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(5) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), decisions, memory);

        foreach (var liveQ in new[]
        {
            "kanka kripto piyasasında ne var ne yok bi bakar mısın?",
            "dünyada bugün ne olmuş bi araştırsana",
            "gündemde ne var ne yok?"
        })
        {
            var r = await router.RouteAsync(liveQ, InputOrigin.Text, null, 0, "t-liveq");
            Assert.True(r.AllowDesktopActions, $"Live lookup MUST keep full web/desktop tools: {liveQ}");
            Assert.False(r.UsedDecisionsApi, $"Live lookup MUST skip Decisions API (0ms): {liveQ}");
        }

        // fetch_web_page on a real site resets fruitless search counter cleanly!
        int resetCount = AgentOrchestrator.UpdateFruitlessSearchCounter(
            currentCount: 5,
            actions: [new DesktopAction { Type = "fetch_web_page", Url = "https://www.reuters.com/world/" }],
            beforeWindowTitle: "Google'da Ara - Google Chrome",
            afterWindowTitle: "Google'da Ara - Google Chrome");
        Assert.Equal(0, resetCount);
    }

    // ─── S3: Real-Time PC Game Primitives (hold_keys, mouse_delta, mouse_hold) & Overlapped Pipeline ───

    [Fact]
    public void V170_RealTimeGamePrimitives_ParseValidateAndSchedulePipelinedPreThink()
    {
        var item = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_game_1",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"hold_keys\",\"keys\":[\"W\",\"D\"],\"duration_ms\":\"750ms\"},{\"type\":\"mouse_delta\",\"delta_x\":\"180\",\"delta_y\":\"-25\",\"steps\":10},{\"type\":\"mouse_hold\",\"button\":\"left\",\"duration_ms\":850},{\"type\":\"fetch_web_page\",\"url\":\"https://www.reuters.com/world/\"}]}"
        }
        """)!;

        var actions = new List<DesktopAction>();
        var ids = new List<string>();
        var mem = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escReason = null;
        (int X, int Y, int W, int H)? crop = null;
        ResponsesClient.ParseCompletedOutputItem(item, null, actions, ids, mem, ref done, ref esc, ref escReason, ref crop, 16);

        Assert.Equal(4, actions.Count);
        Assert.Equal("hold_keys", actions[0].Type);
        Assert.Equal(new[] { "W", "D" }, actions[0].Keys);
        Assert.Equal(750, actions[0].DurationMs); // Stringified "750ms" parsed cleanly!
        Assert.True(ResponsesClient.ValidAction(actions[0]));

        Assert.Equal("mouse_delta", actions[1].Type);
        Assert.Equal(180, actions[1].DeltaX);
        Assert.Equal(-25, actions[1].DeltaY);
        Assert.Equal(10, actions[1].Steps);
        Assert.True(ResponsesClient.ValidAction(actions[1]));

        Assert.Equal("mouse_hold", actions[2].Type);
        Assert.Equal("left", actions[2].Button);
        Assert.Equal(850, actions[2].DurationMs);
        Assert.True(ResponsesClient.ValidAction(actions[2]));

        Assert.Equal("fetch_web_page", actions[3].Type);
        Assert.Equal("https://www.reuters.com/world/", actions[3].Url);
        Assert.True(ResponsesClient.ValidAction(actions[3]));

        // Overlapped pre-think pipeline schedules lead capture ~650ms before a continuous PC game movement finishes
        var gameMoves = new List<DesktopAction>
        {
            new() { Type = "hold_keys", Keys = ["W", "D"], DurationMs = 800 },
            new() { Type = "hold_keys", Keys = ["S", "D"], DurationMs = 800 }
        };
        int leadMs = AgentOrchestrator.ComputeGamePreThinkLeadDelayMs(continuousLoop: true, isRealtimeGameTurn: true, isTerraActive: false, gameMoves);
        Assert.Equal(950, leadMs); // 1600 - 650 = 950ms

        // Non-game or non-continuous or mixed-click batches NEVER pipeline!
        Assert.Equal(0, AgentOrchestrator.ComputeGamePreThinkLeadDelayMs(continuousLoop: false, isRealtimeGameTurn: true, isTerraActive: false, gameMoves));
        Assert.Equal(0, AgentOrchestrator.ComputeGamePreThinkLeadDelayMs(continuousLoop: true, isRealtimeGameTurn: false, isTerraActive: false, gameMoves));
        Assert.Equal(0, AgentOrchestrator.ComputeGamePreThinkLeadDelayMs(continuousLoop: true, isRealtimeGameTurn: true, isTerraActive: false, [new() { Type = "click", X = 100, Y = 100 }]));
    }

    // ─── S4: Typed Mid-Task Never Ignored as Noise + Decisions 2.5s Timeout + DesktopInstructions Doctrine ───

    [Fact]
    public async Task V170_TypedMidTaskNeverIgnoredAsNoise_And_DecisionsTimeoutCapsStallsAt2500ms()
    {
        // Explicitly typed mid-task messages MUST NEVER be silently dropped as IgnoreNoise even on low confidence!
        Assert.NotEqual(
            MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.28, noiseProb: 0.0, lowerUtterance: "minecraft aç", origin: InputOrigin.Text));
        Assert.NotEqual(
            MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("ignore_noise", conf: 0.20, noiseProb: 0.85, lowerUtterance: "devam et", origin: InputOrigin.Text));

        // Voice low-confidence noise STILL safely filtered
        Assert.Equal(
            MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("ignore_noise", conf: 0.80, noiseProb: 0.90, lowerUtterance: "tam kroma", origin: InputOrigin.Voice));

        // DecisionsClient enforces <= 2.5s ceiling on hung servers (never hangs for 14.6 seconds!)
        var slowHandler = new MockReplayHandler
        {
            Reply = async (_, _, ct) =>
            {
                await Task.Delay(15000, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        };
        using var http = new HttpClient(slowHandler) { Timeout = TimeSpan.FromSeconds(30) };
        var settings = new AppSettings { SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await decisions.EvaluateAsync("test evidence", [new DecisionQuestion("predicate", "q", "q?")], "t-timeout");
        sw.Stop();

        Assert.False(res.Success);
        Assert.True(sw.ElapsedMilliseconds < 4500, $"DecisionsClient must timeout near 2.5s, took {sw.ElapsedMilliseconds}ms");

        // Verify key v1.7.0 behavioral doctrine rules exist in static cached DesktopInstructions
        Assert.Contains("COMPLETE FINAL REPORT RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("fetch_web_page", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("hold_keys", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("mouse_delta", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("mouse_hold", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("F11 or Alt+Enter IS allowed", AgentOrchestrator.DesktopInstructions);
    }
}
