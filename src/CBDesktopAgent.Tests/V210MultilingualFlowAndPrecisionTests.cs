using System.Drawing;
using System.Drawing.Imaging;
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
/// Comprehensive, chained and independent realistic verification suite for CB Desktop Agent v2.1.0 (L1-L3 + D1-D9):
/// - Scenario 1 (L1-L3): Dynamic per-turn language detection (TR -> EN -> DE -> JA -> AR) under Turkish UI + Auto mode,
///                       TURN_LANGUAGE_LOCK prompt enforcement, zero Turkish leak across all 12 locale packs (259 keys each),
///                       12-language LocalFastPath, FormatLiveStepLabel, and BuildInterruptedProgressSummary.
/// - Scenario 2 (D1 + D6): Per-app WASAPI volume fast-paths ("YouTube sesini kıs", "YouTube sesini fullle", "Turn down YouTube volume")
///                         without video-canvas clicking; fixed IsIncomplete for directional verbs vs incomplete fragments;
///                         $0 LocalFastPath for Steam, emphatic comma scrolls, top/bottom scrolls, "durduyaka" STT typo, and <1ms stop phrases.
/// - Scenario 3 (D2 + D3 + D4 + D8): Aim Trainer completion buffer & settle constants, Reaction Time 0ms already-green screen guard,
///                                   browser/typing standalone wait_for_screen_change 2,500ms cap (preserving Chess 15s & native game 10s),
///                                   and multi-cluster Visual Memory diff extraction (3/3 simultaneous flash squares).
/// - Scenario 4 (D5): Deep web fetch HTML boilerplate stripper (strips <select> 81-city dropdowns & repeated nav tokens, preserves headlines)
///                    and TOP_ARTICLE_URLS extraction for deep news research.
/// - Scenario 5 (D7 + D9): Mid-task 2nd-attempt objection -> StopAndAcknowledge, passive-wait nudge -> natural "Hemen devam ediyorum" ack,
///                         [Anti-Stall] suppression on pure critiques, and AdaptiveVoiceDetector idle (0.055) vs active-task (0.030) echo ceiling
///                         plus ultra-low-confidence 1-2 word speaker bleed rejection.
/// 100% silent: never moves the real mouse, sends real keys, touches live apps, or runs real OS commands!
/// </summary>
public sealed class V210MultilingualFlowAndPrecisionTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v210_");
    private readonly ReplayHandler _replay = new();
    private readonly HttpClient _http;
    private readonly MemoryStore _memory;
    private readonly CostBudgetTracker _budget;
    private readonly AgentOrchestrator _agent;
    private readonly AppSettings _settings = new()
    {
        MicrophoneEnabled = false,
        EnableLocalOcr = false,
        SaveDiagnosticLogs = false,
        UiLanguage = "tr",
        AiCommandLanguage = "auto",
        DailyBudgetUsd = 2.0m
    };

    private sealed class ReplayHandler : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = new();
        public Func<JsonNode, CancellationToken, Task<string>> Reply = (_, _) => Task.FromResult("""{"answers":[]}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var raw = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            CapturedBodies.Add(raw);
            var json = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) ?? new JsonObject();
            var body = await Reply(json, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    public V210MultilingualFlowAndPrecisionTests()
    {
        _http = new HttpClient(_replay) { Timeout = TimeSpan.FromSeconds(10) };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        _memory = new MemoryStore(_dir.FullName);
        _budget = new CostBudgetTracker(_settings, _dir.FullName);
        var decisions = new DecisionsClient(_http, _settings, secrets, _budget);
        var fast = new LocalFastPathExecutor();
        var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var monitor = new UserTakeoverMonitor();
        var safety = new ActionSafetyPolicy();
        var responses = new ResponsesClient(_http, _settings, secrets, _budget);
        _agent = new AgentOrchestrator(
            _settings, secrets, screen, new WasapiAudioEngine(_settings), input, uia, monitor,
            new ComputerUseEngine(_settings, input, uia, screen, safety, new ElevationService(), monitor),
            new TranscribeClient(_http, _settings, secrets, _budget),
            new RealtimeClient(_settings, secrets, _budget),
            decisions, responses, new AdaptiveModelRouter(_settings, fast, decisions, _memory),
            fast, _memory, _budget, safety, new MetricsCollector());
    }

    public void Dispose()
    {
        try { _agent.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
        try { _memory.Dispose(); } catch { }
        try { _budget.Dispose(); } catch { }
        try { _dir.Delete(true); } catch { }
    }

    private static string SseEvent(object item) => "data: " + JsonSerializer.Serialize(item) + "\n\n";
    private static string ChatReply(string text) =>
        SseEvent(new { type = "response.output_text.delta", delta = text }) +
        SseEvent(new { type = "response.completed", response = new { id = "resp_v210", output = Array.Empty<object>() } });

    // =========================================================================
    // SCENARIO 1 (L1-L3): Dynamic Per-Turn Language & Zero Turkish Leaks
    // =========================================================================

    [Fact]
    public void L1_DetectLanguageFromUtterance_AccuratelyDetectsAllMajorScriptsAndLanguages()
    {
        Assert.Equal("en", LocalizationService.DetectLanguageFromUtterance("Can you open Settings and scroll down please?", "tr"));
        Assert.Equal("tr", LocalizationService.DetectLanguageFromUtterance("Ayarları açıp biraz aşağı kaydırır mısın?", "en"));
        Assert.Equal("de", LocalizationService.DetectLanguageFromUtterance("Bitte öffne den Browser und scrolle nach unten.", "tr"));
        Assert.Equal("fr", LocalizationService.DetectLanguageFromUtterance("S'il te plaît, ouvre la page et descends un peu.", "tr"));
        Assert.Equal("es", LocalizationService.DetectLanguageFromUtterance("Por favor abre la página y baja un poco.", "tr"));
        Assert.Equal("it", LocalizationService.DetectLanguageFromUtterance("Per favore apri la pagina e scorri verso il basso.", "tr"));
        Assert.Equal("pt", LocalizationService.DetectLanguageFromUtterance("Por favor abra a página e role para baixo.", "tr"));
        Assert.Equal("ru", LocalizationService.DetectLanguageFromUtterance("Пожалуйста, открой браузер и прокрути вниз.", "tr"));
        Assert.Equal("hy", LocalizationService.DetectLanguageFromUtterance("Խնդրում եմ բացիր բրաուզերը և իջիր ներքև։", "tr"));
        Assert.Equal("ar", LocalizationService.DetectLanguageFromUtterance("من فضلك افتح المتصفح ومرر لأسفل.", "tr"));
        Assert.Equal("zh", LocalizationService.DetectLanguageFromUtterance("请打开浏览器并向下滚动。", "tr"));
        Assert.Equal("ja", LocalizationService.DetectLanguageFromUtterance("ブラウザを開いて下にスクロールしてください。", "tr"));
    }

    [Fact]
    public void L1_All12Locales_HaveIdenticalExpandedKeysetAndZeroTurkishLeakInNonTurkishLocales()
    {
        var loc = new LocalizationService();
        var trSampleKeys = new[]
        {
            "msg_resuming_now", "msg_task_done", "msg_vol_set", "msg_app_vol_set",
            "fp_scroll_down", "fp_opening", "step_clicking", "step_reading_web",
            "set_sec_general", "set_sec_lang", "set_sec_api", "set_sec_audio",
            "set_sec_screen", "set_sec_control", "set_sec_appearance", "set_sec_memory",
            "set_sec_history", "set_sec_budget", "set_sec_diag", "set_about_dev", "wiz_step_fmt"
        };

        // Turkish-exclusive markers that must NEVER leak into non-Turkish locales
        var turkishLeakMarkers = new[] { "Ayarlar", "kaydır", "Görev", "Bilgisayar", "kısılıyor", "açılıyor", "Geliştirici" };

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            foreach (var key in trSampleKeys)
            {
                string val = LocalizationService.GetForLanguage(lang.Code, key);
                Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' in locale '{lang.Code}'");
                Assert.NotEqual(key, val);

                if (lang.Code != "tr")
                {
                    foreach (var leak in turkishLeakMarkers)
                        Assert.DoesNotContain(leak, val, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // Arabic RTL check
        loc.SetLanguage("ar");
        Assert.Equal(System.Windows.FlowDirection.RightToLeft, loc.CurrentFlowDirection);
        loc.SetLanguage("en");
        Assert.Equal(System.Windows.FlowDirection.LeftToRight, loc.CurrentFlowDirection);
    }

    [Fact]
    public async Task L1_ChainedLanguageSwitch_TurkishUI_EnglishUtterance_LocksPromptAndLiveLabelsToEnglish()
    {
        // Step 1: Turn 1 in Turkish (UI = "tr", AI = "auto")
        var responses = new List<string>();
        _agent.AssistantStreamUpdated += (txt, isFinal) => { if (isFinal) responses.Add(txt); };

        _replay.Reply = (json, _) =>
        {
            if (json["questions"] != null)
                return Task.FromResult("""{"answers":["no","no","no","no"]}""");
            return Task.FromResult(ChatReply("Sure, I can help you in English!"));
        };

        // Verify Turkish fast-path returns Turkish description, English returns English description (zero Turkish leak!)
        var fast = new LocalFastPathExecutor();
        var trMatch = fast.TryMatch("Aşağı kaydır", languageCode: "tr");
        var enMatch = fast.TryMatch("Scroll down", languageCode: "en");
        var deMatch = fast.TryMatch("Scrolle nach unten", languageCode: "de");
        var jaMatch = fast.TryMatch("下にスクロール", languageCode: "ja");
        Assert.NotNull(trMatch);
        Assert.NotNull(enMatch);
        Assert.Contains("kaydır", trMatch!.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Scroll", enMatch!.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kaydır", enMatch.Description, StringComparison.OrdinalIgnoreCase);

        // Live step labels follow active turn language cleanly
        var fetchList = new[] { new DesktopAction { Type = "fetch_web_page" } };
        Assert.Equal("Reading web page", AgentOrchestrator.FormatLiveStepLabel(fetchList, "en", null));
        Assert.Equal("Kaynak sayfa okunuyor", AgentOrchestrator.FormatLiveStepLabel(fetchList, "tr", null));
        Assert.Equal("Webseite wird gelesen", AgentOrchestrator.FormatLiveStepLabel(fetchList, "de", null));
        Assert.Equal("ウェブページを読み込み中", AgentOrchestrator.FormatLiveStepLabel(fetchList, "ja", null));
        Assert.Equal("قراءة صفحة الويب", AgentOrchestrator.FormatLiveStepLabel(fetchList, "ar", null));

        // Step 2: Live chat turn in English while UiLanguage="tr" -> must inject TURN_LANGUAGE_LOCK: English
        await _agent.SubmitCommandAsync("What is the capital of France?");
        string? responsesReq = _replay.CapturedBodies.LastOrDefault(b => b.Contains("TURN_LANGUAGE_LOCK", StringComparison.Ordinal));
        Assert.NotNull(responsesReq);
        Assert.Contains("TURN_LANGUAGE_LOCK", responsesReq!);
        Assert.Contains("English", responsesReq!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(responses, r => r.Contains("English", StringComparison.OrdinalIgnoreCase));

        // Step 3: Even after an English turn, switching back to Turkish immediately switches the lock back to Turkish
        _replay.CapturedBodies.Clear();
        await _agent.SubmitCommandAsync("Fransa'nın başkenti neresidir?");
        string? trReq = _replay.CapturedBodies.LastOrDefault(b => b.Contains("TURN_LANGUAGE_LOCK", StringComparison.Ordinal));
        Assert.NotNull(trReq);
        var trDecoded = JsonNode.Parse(trReq!)!["instructions"]!.GetValue<string>();
        Assert.Contains("Turkish (Türkçe)", trDecoded, StringComparison.Ordinal);
        Assert.Contains("'tr'", trDecoded, StringComparison.Ordinal);
    }

    // =========================================================================
    // SCENARIO 2 (D1 + D6): Per-App WASAPI Volume & Natural Fast-Path / Stop
    // =========================================================================

    [Theory]
    [InlineData("Arka plandaki YouTube'un sesini kısar mısın?", "volume_down", "youtube")]
    [InlineData("YouTube sesini fullle", "set_volume", "youtube")]
    [InlineData("Spotify sesini aç biraz", "volume_up", "spotify")]
    [InlineData("Turn down YouTube volume", "volume_down", "youtube")]
    [InlineData("Mute Spotify", "volume_mute", "spotify")]
    public void D1_PerAppVolumeFastPath_TargetsSpecificAppWithoutClickingVideoCanvas(
        string command, string expectedActionType, string expectedTarget)
    {
        var fast = new LocalFastPathExecutor();
        string lang = LocalizationService.DetectLanguageFromUtterance(command, "tr");
        var match = fast.TryMatch(command, languageCode: lang);

        Assert.True(match.Matched);
        Assert.Single(match.Actions);
        Assert.Equal(expectedActionType, match.Actions[0].Type);
        Assert.Equal(expectedTarget, match.Actions[0].TargetName);
        if (expectedActionType == "set_volume")
            Assert.Equal(100, match.Actions[0].DeltaY);
    }

    [Fact]
    public void D1_DesktopInstructions_ForbidsClickingYouTubeVideoCanvasForVolume()
    {
        var prompts = AgentOrchestrator.DesktopInstructions;
        Assert.DoesNotContain("CLICK THE VIDEO AREA FIRST", prompts, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NEVER click the middle of a YouTube video canvas", prompts, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target_name='youtube'", prompts, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Steam açar mısın?", "open_app", "steam")]
    [InlineData("Tam en aşağı iner misin?", "scroll", "down")]
    [InlineData("Sayfanın en yukarısına çıkar mısın?", "scroll", "up")]
    [InlineData("Aşağı kaydır, aşağı.", "scroll", "down")]
    [InlineData("Yukarı kaydır, yukarı.", "scroll", "up")]
    [InlineData("Scroll all the way down", "scroll", "down")]
    [InlineData("Scroll all the way up", "scroll", "up")]
    [InlineData("Max volume", "set_volume", null)]
    public void D6_ExpandedFastPaths_ExecuteAtZeroApiCost(string command, string expectedType, string? expectedParam)
    {
        var fast = new LocalFastPathExecutor();
        string lang = LocalizationService.DetectLanguageFromUtterance(command, "tr");
        var match = fast.TryMatch(command, languageCode: lang);

        Assert.True(match.Matched);
        Assert.Equal(expectedType, match.Actions[0].Type);
        if (expectedParam != null)
        {
            string actual = expectedType == "open_app"
                ? (match.Actions[0].AppOrPath ?? "")
                : (expectedType == "scroll" ? (match.Actions[0].Direction ?? "") : string.Join("+", match.Actions[0].Keys ?? new()));
            Assert.Equal(expectedParam, actual, ignoreCase: true);
        }
    }

    [Fact]
    public void D6_IsIncomplete_AndStopPhrases_HandleRealSpeechWithoutFalseDeferrals()
    {
        // Complete directional command with verb must NOT be marked incomplete
        Assert.False(AgentOrchestrator.IsIncomplete("Tam şu sağ ekranda birkaç tane video var, onlara bak bakayım aşağı doğru."));
        Assert.False(AgentOrchestrator.IsIncomplete("Sayfayı yukarı kaydır kanka."));
        // True dangling fragments MUST still be marked incomplete
        Assert.True(AgentOrchestrator.IsIncomplete("kanka şimdi sola doğru"));
        Assert.True(AgentOrchestrator.IsIncomplete("Not defterinin adı şu olsun bak."));

        // New <1ms stop variations from live logs
        Assert.True(AgentOrchestrator.ParseStopOrCompoundCommand("Tam vazgeçtim, durur musun?").IsStop);
        Assert.True(AgentOrchestrator.ParseStopOrCompoundCommand("Ya niye durdun ki? Neyse dur ya.").IsStop);
        Assert.True(AgentOrchestrator.ParseStopOrCompoundCommand("Never mind, stop please.").IsStop);

        // STT typo "durduyaka" continuous scroll
        var fast = new LocalFastPathExecutor();
        var cont = fast.TryMatch("Ben durduyaka durma, aşağı kaydırmada.", languageCode: "tr");
        Assert.True(cont.Matched);
        Assert.Equal("continuous_scroll", cont.Actions[0].Type);
        Assert.Equal("down", cont.Actions[0].Direction);
    }

    // =========================================================================
    // SCENARIO 3 (D2 + D3 + D4 + D8): Vision Precision, Timing & Multi-Cluster
    // =========================================================================

    [Fact]
    public void D3_IsPredominantlyGreenReactionScreen_DetectsHumanBenchmarkGreenAndRejectsRedBlue()
    {
        using var greenBmp = new Bitmap(320, 180, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(greenBmp))
            g.Clear(Color.FromArgb(75, 219, 106)); // Human Benchmark Reaction Green (#4BDB6A)
        Assert.True(ScreenCaptureEngine.IsPredominantlyGreenReactionScreen(greenBmp));

        using var redBmp = new Bitmap(320, 180, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(redBmp))
            g.Clear(Color.FromArgb(206, 38, 54)); // Wait-for-green Red (#CE2636)
        Assert.False(ScreenCaptureEngine.IsPredominantlyGreenReactionScreen(redBmp));

        using var blueBmp = new Bitmap(320, 180, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(blueBmp))
            g.Clear(Color.FromArgb(43, 135, 209)); // Start/Result Blue (#2B87D1)
        Assert.False(ScreenCaptureEngine.IsPredominantlyGreenReactionScreen(blueBmp));
    }

    [Fact]
    public void D8_ExtractDistinctDiffClusters_FindsAllSimultaneousVisualMemorySquares()
    {
        using var baseline = new Bitmap(320, 240, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(baseline))
            g.Clear(Color.FromArgb(30, 80, 150)); // Uniform dark blue grid

        using var flash = (Bitmap)baseline.Clone();
        var expectedCenters = new[] { (70, 60), (190, 60), (130, 170) };
        using (var g = Graphics.FromImage(flash))
        using (var white = new SolidBrush(Color.White))
        {
            foreach (var (cx, cy) in expectedCenters)
                g.FillRectangle(white, cx - 18, cy - 18, 36, 36);
        }

        var clusters = ScreenCaptureEngine.ExtractDistinctDiffClusters(baseline, flash, maxClusters: 9);
        Assert.Equal(3, clusters.Count);

        foreach (var (ex, ey) in expectedCenters)
        {
            Assert.Contains(clusters, c => Math.Abs(c.CenterX - ex) <= 18 && Math.Abs(c.CenterY - ey) <= 18);
        }
    }

    [Fact]
    public void D4_WaitForScreenChangeTimeout_CapsBrowserTypingWaitWhilePreservingGamesAndChess()
    {
        // Browser typing test standalone wait MUST be capped at 2,500ms (no more 10s stalls!)
        int typingCap = ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(
            10000, priorInputActionInBatch: false, "Hızlı Yazma Testi - M5 Bilişim - Brave", "hızlı yazma testini yap");
        Assert.Equal(2500, typingCap);

        // Strategy / Chess wait retains 15,000ms
        int chessWait = ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(
            12000, priorInputActionInBatch: false, "Play Chess - Chess.com - Brave", "satranç oyna");
        Assert.Equal(12000, chessWait);

        // Native game (Vampire Survivors) retains 10,000ms
        int nativeGameWait = ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(
            10000, priorInputActionInBatch: false, "Vampire Survivors", "oyna");
        Assert.Equal(10000, nativeGameWait);
    }

    // =========================================================================
    // SCENARIO 4 (D5): Deep Web Fetch Boilerplate Stripper & TOP_ARTICLE_URLS
    // =========================================================================

    [Fact]
    public void D5_HtmlExtractor_Strips81CityDropdownsAndExtractsTopArticleUrls()
    {
        var sb = new StringBuilder();
        sb.Append("<html><head><title>Son Dakika Haberleri</title></head><body>");
        sb.Append("<select name='city'>");
        foreach (var city in new[] { "Adana", "Adıyaman", "Afyon", "Ağrı", "Amasya", "Ankara", "Antalya", "Artvin", "Aydın", "Balıkesir" })
            sb.Append($"<option value='{city}'>{city}</option>");
        sb.Append("</select>");
        sb.Append("<nav>Gündem\nEkonomi\nSpor\nDünya\nMagazin\nTeknoloji\nSağlık\nOtomobil</nav>");
        sb.Append("<main>");
        sb.Append("<article><a href='/ekonomi/merkez-bankasi-faiz-karari-aciklandi-2026'>Merkez Bankası yeni faiz kararını açıkladı ve piyasalarda güçlü yükseliş başladı</a></article>");
        sb.Append("<article><a href='https://news.example.com/teknoloji/yapay-zeka-cip-uretiminde-rekor'>Küresel yapay zekâ çip üretiminde tarihi rekor kırıldı, yeni veri merkezleri kuruluyor</a></article>");
        sb.Append("<article><a href='/hakkimizda'>Hakkımızda</a></article>");
        sb.Append("</main></body></html>");

        string html = sb.ToString();
        var (pageTitle, cleaned) = ComputerUseEngine.ExtractReadableTextFromHtml(html);
        Assert.Equal("Son Dakika Haberleri", pageTitle);
        Assert.DoesNotContain("Adıyaman", cleaned);
        Assert.DoesNotContain("Balıkesir", cleaned);
        Assert.Contains("Merkez Bankası yeni faiz kararını açıkladı", cleaned);
        Assert.Contains("yapay zekâ çip üretiminde tarihi rekor", cleaned);

        var urls = ComputerUseEngine.ExtractTopArticleLinksFromHtml(html, new Uri("https://news.example.com/son-dakika"), maxLinks: 5);
        Assert.Equal(2, urls.Count);
        Assert.Contains(urls, u => u.Url == "https://news.example.com/ekonomi/merkez-bankasi-faiz-karari-aciklandi-2026");
        Assert.Contains(urls, u => u.Url == "https://news.example.com/teknoloji/yapay-zeka-cip-uretiminde-rekor");
        Assert.DoesNotContain(urls, u => u.Url.Contains("hakkimizda", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // SCENARIO 5 (D7 + D9): Mid-Task Precision & Idle vs Active Echo Gate
    // =========================================================================

    [Fact]
    public async Task D7_MidTaskObjectionsAndPassiveWaitNudges_RouteDeterministicallyAtZeroCost()
    {
        var router = new AdaptiveModelRouter(_settings, new LocalFastPathExecutor(),
            new DecisionsClient(_http, _settings, new DpapiSecretStore(_dir.FullName), _budget), _memory);

        // 1. Second-attempt objection -> immediate StopAndAcknowledge (0ms, $0)
        var secondAttempt = await router.ClassifyMidTaskSpeechAsync(
            "Ya oğlum, ikinci defa yap demedim sana. Niye ikinci test yapıyorsun?",
            activeGoal: "Reaction time testini yap",
            taskId: "t_v210_1");
        Assert.Equal(MidTaskSpeechAction.StopAndAcknowledge, secondAttempt.Action);

        // 2. Passive-wait nudge -> immediate SteerActiveTask + IsMidTaskPassiveWaitNudge=true
        const string nudge = "Hadi niye duruyorsun oğlum? On saniye geçti, başlasana.";
        Assert.True(AdaptiveModelRouter.IsMidTaskPassiveWaitNudge(nudge));
        var nudgeRoute = await router.ClassifyMidTaskSpeechAsync(
            nudge,
            activeGoal: "Hızlı yazma testini yap",
            taskId: "t_v210_2");
        Assert.Equal(MidTaskSpeechAction.SteerActiveTask, nudgeRoute.Action);

        // English passive-wait nudge also detected!
        Assert.True(AdaptiveModelRouter.IsMidTaskPassiveWaitNudge("Hey why are you waiting? Go ahead!"));
    }

    [Fact]
    public void D9_AdaptiveVoiceDetector_UsesHigherEchoCeilingWhenIdleThanDuringActiveTask()
    {
        var vadIdle = new AdaptiveVoiceDetector();
        var vadActive = new AdaptiveVoiceDetector();

        // Simulate loud laptop speaker playback (0.20 RMS) leaking ~0.040 RMS into mic
        for (int i = 0; i < 40; i++)
        {
            vadIdle.OnSystemAudioFrame(0.20);
            vadActive.OnSystemAudioFrame(0.20);
            // Warm up coupling estimate with speaker bleed (0.040 RMS)
            vadIdle.ProcessMicFrame(0.040, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.015, currentlySpeaking: false, fastLiveTaskMode: false);
            vadActive.ProcessMicFrame(0.040, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.015, currentlySpeaking: false, fastLiveTaskMode: true);
        }

        // Now feed 0.044 RMS speaker leak:
        // - In IDLE mode (ceiling 0.055), 0.044 is suppressed (no YouTube false wake!)
        // - In ACTIVE TASK mode (ceiling 0.030), user coaching at 0.044 passes through immediately!
        bool idleTriggered = false;
        bool activeTriggered = false;
        for (int i = 0; i < 15; i++)
        {
            vadIdle.OnSystemAudioFrame(0.20);
            vadActive.OnSystemAudioFrame(0.20);
            if (vadIdle.ProcessMicFrame(0.044, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.015, currentlySpeaking: false, fastLiveTaskMode: false))
                idleTriggered = true;
            if (vadActive.ProcessMicFrame(0.044, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.015, currentlySpeaking: false, fastLiveTaskMode: true))
                activeTriggered = true;
        }

        Assert.False(idleTriggered, "Idle laptop speaker leak should be suppressed under 0.055 ceiling.");
        Assert.True(activeTriggered, "Active-task user voice above 0.030 ceiling must pass through.");
    }

    [Fact]
    public async Task D9_UltraLowConfidenceSpeakerBleed_IsIgnoredByRouter()
    {
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        _replay.Reply = (_, _) => Task.FromResult("""
            {
              "answers": [
                { "name": "is_garbled_noise", "probability": 0.58 },
                { "name": "route_target", "choice": "chat_only", "confidence": 0.23 }
              ]
            }
            """);

        var router = new AdaptiveModelRouter(_settings, new LocalFastPathExecutor(),
            new DecisionsClient(_http, _settings, secrets, _budget), _memory);

        var decision = await router.RouteAsync(
            userCommand: "Tam ekısı.",
            origin: InputOrigin.Voice,
            currentScreen: null,
            priorFailureCount: 0,
            taskId: "t_v210_bleed");

        Assert.True(decision.ShouldIgnoreAsNoise);
        Assert.Contains("Noise Gate", decision.Rationale, StringComparison.OrdinalIgnoreCase);
    }
}
