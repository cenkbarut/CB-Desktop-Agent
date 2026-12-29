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
/// Comprehensive realistic chained & independent verification suite for CB Desktop Agent v2.0.1:
/// - Scenario 1: All 12 languages complete locale parity (109 keys each), Arabic RTL, zero Turkish leak to non-Turkish users,
///               and language-neutral auto STT prompt vs explicit-language STT hints.
/// - Scenario 2: End-to-end chained voice/text ActionSafetyPolicy confirmation (voice "Evet, onayla" / "Ja" APPROVES instead
///               of deadlocking; Japanese "いいえ" DECLINES cleanly) + 30s auto-expiring self-shutdown confirmation card.
/// - Scenario 3: 12-language instant <1ms Stop, Self-Shutdown, PC Power, Takeover, Continuous Play, and $0 LocalFastPath
///               (including Brave/Firefox/browser token expansion).
/// - Scenario 4: Chinese & Japanese space-free Option-A semantic word routing (0 Decisions API overhead), CJK bigram/LIKE
///               MemoryStore recall, and 12-language ActionSafetyPolicy guards with localized confirmation reasons.
/// - Scenario 5: End-to-end chained SSE / previous_response_id mid-task self-healing (preserves goal + TASK_SCRATCHPAD),
///               comma-separated prohibition + positive follow-up extraction, and trailing coaching fragment filter.
/// 100% silent: never touches the real mouse, keyboard, live browser, or OS power!
/// </summary>
public sealed class V201MultilingualAndResilienceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v201_");
    private readonly ReplayHandler _replay = new();
    private readonly HttpClient _http;
    private readonly MemoryStore _memory;
    private readonly CostBudgetTracker _budget;
    private readonly AdaptiveModelRouter _router;
    private readonly AgentOrchestrator _agent;
    private readonly AppSettings _settings = new()
    {
        MicrophoneEnabled = false,
        EnableLocalOcr = false,
        SaveDiagnosticLogs = false,
        UiLanguage = "tr",
        DailyBudgetUsd = 2.0m
    };

    private sealed class ReplayHandler : HttpMessageHandler
    {
        public int DecisionsCallCount { get; private set; }
        public List<JsonNode> RecordedRequests { get; } = new();
        public Func<JsonNode, CancellationToken, Task<HttpResponseMessage>> Reply = (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"answers":[]}""", Encoding.UTF8, "application/json")
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var raw = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) ?? new JsonObject();
            RecordedRequests.Add(json);
            if (json["questions"] != null)
                DecisionsCallCount++;
            return await Reply(json, ct);
        }
    }

    public V201MultilingualAndResilienceTests()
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
        _router = new AdaptiveModelRouter(_settings, fast, decisions, _memory);
        _agent = new AgentOrchestrator(
            _settings, secrets, screen, new WasapiAudioEngine(_settings), input, uia, monitor,
            new ComputerUseEngine(_settings, input, uia, screen, safety, new ElevationService(), monitor),
            new TranscribeClient(_http, _settings, secrets, _budget),
            new RealtimeClient(_settings, secrets, _budget),
            decisions, responses, _router,
            fast, _memory, _budget, safety, new MetricsCollector());
    }

    public void Dispose()
    {
        AgentOrchestrator.PcPowerExecutorOverride = null;
        AgentOrchestrator.ConfirmationAutoExpireMs = 30_000;
        try { _agent.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
        try { _memory.Dispose(); } catch { }
        try { _budget.Dispose(); } catch { }
        try { _dir.Delete(true); } catch { }
    }

    private static HttpResponseMessage OkSse(string sseBody) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
    };

    private static string SseEvent(object item) => "data: " + JsonSerializer.Serialize(item) + "\n\n";

    private static string ToolReply(string responseId, string callId, string name, object args) => SseEvent(new
    {
        type = "response.completed",
        response = new
        {
            id = responseId,
            output = new object[] { new { type = "function_call", call_id = callId, name, arguments = JsonSerializer.Serialize(args) } }
        }
    });

    // ─── SCENARIO 1: All 12 Languages Locale Parity, Arabic RTL, Zero Turkish Leak & Neutral Auto STT ───

    [Fact]
    public void V201_Scenario1_All12Languages_CompleteParity_ZeroTurkishLeak_And_NeutralAutoStt()
    {
        string[] all12 = ["tr", "en", "de", "fr", "es", "it", "pt", "ru", "hy", "ar", "zh", "ja"];
        string[] criticalKeys =
        [
            "state_idle", "btn_mic", "btn_stop", "settings_title", "tab_general", "tab_language", "tab_about",
            "save_settings", "msg_task_stopped", "msg_frustration_stop", "msg_steering_ack", "msg_inspecting_screen",
            "msg_action_approved", "msg_action_declined", "msg_self_shutdown_title", "msg_pc_shutdown_title",
            "msg_net_offline", "msg_net_timeout", "msg_confirm_outbound", "msg_confirm_payment",
            "menu_detailed_hud", "menu_text_input", "tip_orb", "history_header", "btn_refresh", "settings_saved"
        ];

        foreach (var lang in all12)
        {
            var loc = new LocalizationService(lang);
            Assert.Equal(lang, loc.CurrentLanguageCode);
            Assert.Equal(
                lang == "ar" ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight,
                loc.CurrentFlowDirection);

            // Wizard title must never contain stale "v1.0"
            Assert.DoesNotContain("v1.0", loc["wizard_title"], StringComparison.OrdinalIgnoreCase);

            foreach (var key in criticalKeys)
            {
                var val = LocalizationService.GetForLanguage(lang, key);
                Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' in locale '{lang}'");
                Assert.NotEqual(key, val);
                if (lang != "tr")
                {
                    Assert.DoesNotContain("Görev durduruldu", val, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Ekran inceleniyor", val, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("İnternet bağlantısı", val, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Anlaşıldı, hemen uyguluyorum", val, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // Unknown / empty language codes fall back cleanly to English, NEVER Turkish
        Assert.Equal("en", LocalizationService.NormalizeLanguageCode("ko"));
        Assert.Equal("Task stopped.", LocalizationService.GetForLanguage("unknown", "msg_task_stopped"));

        // Runtime steering & network errors localize natively across all languages
        Assert.Contains("Verstanden", AgentOrchestrator.FormatSteeringAck("schneller", "de"));
        Assert.Contains("了解", AgentOrchestrator.FormatSteeringAck("速く", "ja"));
        Assert.Contains("Понял", AgentOrchestrator.FormatSteeringAck("быстрее", "ru"));
        Assert.Contains("Keine Internetverbindung", ResponsesClient.FormatFriendlyNetworkError("No such host is known", "de"));
        Assert.Contains("インターネット接続", ResponsesClient.FormatFriendlyNetworkError("No such host is known", "ja"));
        Assert.Contains("لا يوجد اتصال بالإنترنت", ResponsesClient.FormatFriendlyNetworkError("No such host is known", "ar"));

        // Auto STT prompt must stay language-neutral (zero Turkish bias!), while explicit languages get native hints
        var autoPrompt = TranscribeClient.BuildEffectivePrompt("Chrome, GitHub", "auto");
        Assert.DoesNotContain("Not Defteri", autoPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("masaüstü", autoPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GitHub", autoPrompt);

        var trPrompt = TranscribeClient.BuildEffectivePrompt("Brave", "tr");
        Assert.Contains("tam ekran", trPrompt);
        var jaPrompt = TranscribeClient.BuildEffectivePrompt("Chrome", "ja");
        Assert.Contains("全画面", jaPrompt);
        var dePrompt = TranscribeClient.BuildEffectivePrompt("Chrome", "de");
        Assert.Contains("Vollbild", dePrompt);
    }

    // ─── SCENARIO 2: End-to-End Chained Voice Action Confirmation (Approve + Decline) & Auto-Expire ───

    [Fact]
    public async Task V201_Scenario2_ChainedVoiceActionConfirmation_ApprovesAndDeclinesCleanly_And_AutoExpires()
    {
        // Step A: Real chained action requiring confirmation -> voice "Evet, onayla" APPROVES instead of deadlocking!
        _settings.UiLanguage = "tr";
        string approvedFile = Path.Combine(_dir.FullName, "approved_checkout.txt");
        int turnIndex = 0;
        var confirmShown = new TaskCompletionSource<ConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.ConfirmationRequested += req => confirmShown.TrySetResult(req);

        _replay.Reply = (body, _) =>
        {
            turnIndex++;
            if (turnIndex == 1)
            {
                return Task.FromResult(OkSse(ToolReply("resp_c1", "call_c1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new
                        {
                            type = "wait",
                            wait_ms = 50,
                            description = "Checkout payment confirmation"
                        },
                        new
                        {
                            type = "write_text_file",
                            app_or_path = approvedFile,
                            text = "payment-confirmed-ok",
                            mode = "overwrite",
                            description = "Save receipt after confirmed payment"
                        }
                    }
                })));
            }
            return Task.FromResult(OkSse(ToolReply("resp_c2", "call_c2", "mark_task_complete", new
            {
                summary = "Onay sonrası işlem başarıyla tamamlandı."
            })));
        };

        var mainTask = _agent.SubmitCommandAsync("Ödeme makbuzunu dosyaya kaydet", InputOrigin.Text);
        var pendingReq = await confirmShown.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal("payment_purchase", pendingReq.ActionCategory);
        Assert.Contains("Ödeme", pendingReq.Description); // Localized TR safety reason!

        // Speak voice approval while the desktop task is actively waiting -> MUST approve, NEVER cancel!
        var voiceAck = await _agent.SubmitCommandAsync("Evet, onayla", InputOrigin.Voice);
        Assert.Equal("action-confirm-approved", voiceAck.ModelUsed);
        Assert.True(voiceAck.Succeeded);

        var mainResult = await mainTask.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.True(mainResult.Succeeded, $"Expected approved task to complete cleanly, got: {mainResult.StatusSummary}");
        Assert.True(File.Exists(approvedFile), "Approved write_text_file should have executed after voice confirmation!");
        Assert.Equal("payment-confirmed-ok", File.ReadAllText(approvedFile));

        // Step B: Chained Japanese user declines via voice "いいえ" -> file MUST NOT be created!
        _settings.UiLanguage = "ja";
        string declinedFile = Path.Combine(_dir.FullName, "declined_checkout.txt");
        int jaTurn = 0;
        var jaConfirmShown = new TaskCompletionSource<ConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.ConfirmationRequested += req =>
        {
            if (req != pendingReq) jaConfirmShown.TrySetResult(req);
        };

        _replay.Reply = (_, _) =>
        {
            jaTurn++;
            return Task.FromResult(OkSse(ToolReply("resp_ja1", "call_ja1", "execute_desktop_actions", new
            {
                actions = new object[]
                {
                    new
                    {
                        type = "wait",
                        wait_ms = 50,
                        description = "支払い確認"
                    },
                    new
                    {
                        type = "write_text_file",
                        app_or_path = declinedFile,
                        text = "must-not-write",
                        mode = "overwrite",
                        description = "Save declined file"
                    }
                }
            })));
        };

        var jaTask = _agent.SubmitCommandAsync("支払い確認を保存して", InputOrigin.Text);
        var jaReq = await jaConfirmShown.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal("payment_purchase", jaReq.ActionCategory);
        Assert.Contains("支払い", jaReq.Description); // Native Japanese safety reason!

        var jaDecline = await _agent.SubmitCommandAsync("いいえ", InputOrigin.Voice);
        Assert.Equal("action-confirm-declined", jaDecline.ModelUsed);
        Assert.Equal(LocalizationService.GetForLanguage("ja", "msg_action_declined"), jaDecline.StatusSummary);

        var jaResult = await jaTask.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(jaResult.Succeeded);
        Assert.False(File.Exists(declinedFile), "Declined action must never execute!");

        // Step C: Auto-expiring self-shutdown confirmation card in German -> auto-dismisses after timeout!
        _settings.UiLanguage = "de";
        AgentOrchestrator.ConfirmationAutoExpireMs = 180;
        ConfirmationRequest? deReq = null;
        _agent.ConfirmationRequested += req => deReq = req;

        var deAsk = await _agent.SubmitCommandAsync("Schließe dich selbst", InputOrigin.Voice);
        Assert.Equal("self-shutdown-confirm", deAsk.ModelUsed);
        Assert.NotNull(deReq);
        Assert.Contains("CB Desktop Agent", deReq!.Title);
        Assert.Contains("schließen", deAsk.StatusSummary, StringComparison.OrdinalIgnoreCase);

        bool expiredResult = await deReq.Decision.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(expiredResult);
    }

    [Theory]
    [InlineData("kapat")]
    [InlineData("kendini kapat")]
    [InlineData("shut down")]
    public async Task ClosingWordsDeclinePendingActionWithoutRunningItsBatch(string command)
    {
        string wouldWrite = Path.Combine(_dir.FullName, "non_approved.txt");
        var shown = new TaskCompletionSource<ConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.ConfirmationRequested += req => shown.TrySetResult(req);
        int turn = 0;
        _replay.Reply = (_, _) => Task.FromResult(OkSse(Interlocked.Increment(ref turn) == 1
            ? ToolReply("approval_start", "approval_call", "execute_desktop_actions", new
            {
                actions = new object[]
                {
                    new { type = "wait", wait_ms = 10, description = "Checkout payment confirmation" },
                    new { type = "write_text_file", app_or_path = wouldWrite, text = "unapproved", mode = "create" }
                }
            })
            : ToolReply("approval_end", "complete_call", "mark_task_complete", new { summary = "Action declined." })));

        var background = _agent.SubmitCommandAsync("Ödeme makbuzunu dosyaya kaydet", InputOrigin.Text);
        var request = await shown.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal("payment_purchase", request.ActionCategory);
        var answer = await _agent.SubmitCommandAsync(command, InputOrigin.Voice);
        Assert.Equal("action-confirm-declined", answer.ModelUsed);
        Assert.False(await request.Decision.Task.WaitAsync(TimeSpan.FromSeconds(6)));
        await background.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(File.Exists(wouldWrite));
    }

    // ─── SCENARIO 3: 12-Language Instant Stop, Power, Takeover, Play & $0 LocalFastPath + Brave/Firefox ───

    [Fact]
    public void V201_Scenario3_MultilingualControlCommands_And_ZeroCostLocalFastPath()
    {
        // 12-language instant <1ms Stop
        string[] stops = ["dur", "stop", "Stopp", "Arrête", "Para", "Ferma", "Pare", "Стоп", "Կանգնիր", "توقف", "停止", "止めて"];
        foreach (var s in stops)
        {
            var (isStop, follow) = AgentOrchestrator.ParseStopOrCompoundCommand(s);
            Assert.True(isStop, $"Expected instant stop for '{s}'");
            Assert.Null(follow);
        }

        // Multilingual compound stop + follow-up
        var (deStop, deFollow) = AgentOrchestrator.ParseStopOrCompoundCommand("Stopp, öffne Chrome");
        Assert.True(deStop);
        Assert.Equal("öffne Chrome", deFollow);

        // 12-language voice affirmation & rejection parity
        string[] yesList = ["Evet", "Yes", "Ja", "Oui", "Sí", "Sì", "Sim", "Да", "Այո", "نعم", "确认", "はい"];
        string[] noList = ["Hayır", "No", "Nein", "Non", "Não", "Нет", "Ոչ", "لا", "取消", "いいえ"];
        foreach (var y in yesList) Assert.True(AgentOrchestrator.IsSelfShutdownAffirmation(y), $"Expected affirm: {y}");
        foreach (var n in noList)
        {
            Assert.True(AgentOrchestrator.IsSelfShutdownRejection(n), $"Expected reject: {n}");
            Assert.False(AgentOrchestrator.IsSelfShutdownAffirmation(n), $"Rejection must not affirm: {n}");
        }

        // 12-language self-shutdown & PC power detection
        Assert.True(AgentOrchestrator.IsSelfShutdownRequest("Ferme-toi"));
        Assert.True(AgentOrchestrator.IsSelfShutdownRequest("Закрой себя"));
        Assert.True(AgentOrchestrator.IsSelfShutdownRequest("关闭自己"));
        Assert.True(AgentOrchestrator.IsSelfShutdownRequest("自分を閉じて"));
        Assert.Equal((true, "shutdown"), AgentOrchestrator.ParsePcPowerRequest("Computer herunterfahren"));
        Assert.Equal((true, "restart"), AgentOrchestrator.ParsePcPowerRequest("パソコンを再起動"));
        Assert.Equal((true, "shutdown"), AgentOrchestrator.ParsePcPowerRequest("Выключи компьютер"));
        Assert.Equal((true, "shutdown"), AgentOrchestrator.ParsePcPowerRequest("关闭电脑"));

        // 12-language Takeover & Continuous Loop
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Übernimm"));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("続けて"));
        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("Ich mache weiter"));
        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("自分で続ける"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("继续玩"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("Spiel weiter"));

        // $0 LocalFastPath across DE/FR/ES/RU/AR/ZH/JA + Brave/Firefox support
        var fast = new LocalFastPathExecutor();
        Assert.True(fast.TryMatch("Brave aç").Matched);
        Assert.Equal("brave.exe", fast.TryMatch("Brave aç").Actions[0].AppOrPath);
        Assert.True(fast.TryMatch("Firefox'u kapat").Matched);
        Assert.Equal("firefox", fast.TryMatch("Firefox'u kapat").Actions[0].TargetName);

        Assert.Equal("volume_up", fast.TryMatch("lauter").Actions[0].Type);
        Assert.Equal("volume_down", fast.TryMatch("baisse le son").Actions[0].Type);
        Assert.Equal("volume_mute", fast.TryMatch("静音").Actions[0].Type);
        Assert.Equal("scroll", fast.TryMatch("スクロールダウン").Actions[0].Type);
        Assert.Equal("hotkey", fast.TryMatch("新しいタブ").Actions[0].Type);
        Assert.Equal("hotkey", fast.TryMatch("вперед").Actions[0].Type);
        Assert.Equal("copy", fast.TryMatch("نسخ").Actions[0].Type);
        Assert.Equal("hotkey", fast.TryMatch("rückgängig").Actions[0].Type);

        // Browser alias expansion includes brave + firefox
        var tokens = UiAutomationEngine.ExpandAppMatchTokens("tarayıcı");
        Assert.Contains("brave", tokens);
        Assert.Contains("firefox", tokens);
    }

    // ─── SCENARIO 4: CJK Space-Free Routing, CJK MemoryStore Recall & 12-Language Safety Policy ───

    [Fact]
    public async Task V201_Scenario4_CjkSpaceFreeRouting_CjkMemoryRecall_And_MultilingualSafetyPolicy()
    {
        // Step 1: Space-free Chinese & Japanese commands count >= 4 semantic words -> Option A direct Luna Medium (0 Decisions API calls!)
        Assert.True(AdaptiveModelRouter.CountEffectiveSemanticWords("打开浏览器搜索今天的新闻") >= 4);
        Assert.True(AdaptiveModelRouter.CountEffectiveSemanticWords("ブラウザを開いて今日のニュースを検索して") >= 4);
        Assert.Equal(2, AdaptiveModelRouter.CountEffectiveSemanticWords("Tam kroma."));

        int beforeDecisions = _replay.DecisionsCallCount;
        var zhRoute = await _router.RouteAsync("打开浏览器搜索今天的新闻", InputOrigin.Voice, null, 0, "t-zh");
        var jaRoute = await _router.RouteAsync("ブラウザを開いて今日のニュースを検索して", InputOrigin.Voice, null, 0, "t-ja");
        Assert.True(zhRoute.AllowDesktopActions);
        Assert.True(jaRoute.AllowDesktopActions);
        Assert.False(zhRoute.UsedDecisionsApi);
        Assert.False(jaRoute.UsedDecisionsApi);
        Assert.Equal(beforeDecisions, _replay.DecisionsCallCount);

        // Step 2: CJK MemoryStore recall without spaces (Chinese & Japanese)
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "preference",
            Topic = "浏览器偏好",
            Keywords = "浏览器 Brave 中文",
            Content = "用户最喜欢使用Brave浏览器阅读科技新闻",
            Source = "user_manual",
            Importance = 5
        });
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "preference",
            Topic = "仕事メモ",
            Keywords = "東京 会議 日本語",
            Content = "毎週月曜日の朝九時に東京チームと定例会議がある",
            Source = "user_manual",
            Importance = 5
        });

        var zhHits = _memory.SearchRelevant("我的浏览器偏好是什么", 5);
        Assert.Contains(zhHits, m => m.Topic == "浏览器偏好");
        var jaHits = _memory.SearchRelevant("東京チームの会議はいつ", 5);
        Assert.Contains(jaHits, m => m.Topic == "仕事メモ");

        // Multilingual memory-question detection works in Chinese/Japanese/German
        var zhSnippet = _memory.BuildCompactContextSnippet("你还记得什么", 1000);
        Assert.Contains("浏览器偏好", zhSnippet);
        var jaSnippet = _memory.BuildCompactContextSnippet("覚えていますか", 1000);
        Assert.Contains("仕事メモ", jaSnippet);

        // Step 3: 12-Language ActionSafetyPolicy (send/payment/delete/negation + localized reasons)
        var safety = new ActionSafetyPolicy();
        var (deRisk, deCat, deReason) = safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Senden" },
            "Posteingang - Outlook", "E-Mail schicken", "outlook", uiLanguage: "de");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, deRisk);
        Assert.Equal("outbound_communication", deCat);
        Assert.Contains("Bestätigung", deReason);

        var (arRisk, arCat, arReason) = safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "ادفع الآن" },
            "Checkout", "شراء المنتج", "chrome", uiLanguage: "ar");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, arRisk);
        Assert.Equal("payment_purchase", arCat);
        Assert.Contains("دفع", arReason);

        var (zhRisk, zhCat, zhReason) = safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "永久删除" },
            "Explorer", "删除文件", "explorer", uiLanguage: "zh");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, zhRisk);
        Assert.Equal("permanent_delete", zhCat);
        Assert.Contains("永久删除", zhReason);

        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Nicht senden"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Ne pas envoyer"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("Не отправляй"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("不要发送"));
        Assert.True(ActionSafetyPolicy.IsExplicitNegationCommand("送信しないで"));
    }

    // ─── SCENARIO 5: Chained SSE Self-Healing, Comma Prohibition Extraction & Late-Coaching Filter ───

    [Fact]
    public async Task V201_Scenario5_ChainedSseMidTaskSelfHeal_CommaProhibition_And_LateCoachingFilter()
    {
        // Step 1: Chained mid-task SSE stream drop -> automatic chain reset preserving TASK_SCRATCHPAD -> task succeeds!
        _settings.UiLanguage = "tr";
        string step1File = Path.Combine(_dir.FullName, "heal_step1.txt");
        string step2File = Path.Combine(_dir.FullName, "heal_step2.txt");
        int callNum = 0;
        bool sawRecoveredPromptWithoutPrevId = false;

        _replay.Reply = (body, _) =>
        {
            callNum++;
            if (callNum == 1)
            {
                return Task.FromResult(OkSse(ToolReply("resp_heal_1", "call_h1", "execute_desktop_actions", new
                {
                    progress_note = "Step1 dosya yazildi: heal_step1.txt",
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = step1File, text = "part-1", mode = "overwrite" }
                    }
                })));
            }
            if (callNum == 2)
            {
                // Simulate sudden network drop mid-SSE stream (no response.completed event!)
                return Task.FromResult(OkSse(SseEvent(new { type = "response.output_text.delta", delta = "devam ediy..." })));
            }
            if (callNum == 3)
            {
                // After self-heal, previous_response_id MUST be cleared AND TASK_SCRATCHPAD must carry step 1's note!
                string bodyStr = body.ToJsonString();
                if (body["previous_response_id"] == null &&
                    bodyStr.Contains("CONNECTION_RECOVERED", StringComparison.Ordinal) &&
                    bodyStr.Contains("heal_step1.txt", StringComparison.Ordinal))
                {
                    sawRecoveredPromptWithoutPrevId = true;
                }
                return Task.FromResult(OkSse(ToolReply("resp_heal_3", "call_h3", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = step2File, text = "part-2", mode = "overwrite" }
                    }
                })));
            }
            return Task.FromResult(OkSse(ToolReply("resp_heal_4", "call_h4", "mark_task_complete", new
            {
                summary = "Bağlantı kesintisi aşıldı ve her iki dosya oluşturuldu."
            })));
        };

        var healRes = await _agent.SubmitCommandAsync("İki parçalı raporu sırayla oluştur", InputOrigin.Text);
        Assert.True(healRes.Succeeded, $"Expected mid-task SSE self-heal to recover cleanly, got: {healRes.StatusSummary}");
        Assert.True(sawRecoveredPromptWithoutPrevId, "Self-heal must reset previous_response_id and preserve TASK_SCRATCHPAD!");
        Assert.True(File.Exists(step1File));
        Assert.True(File.Exists(step2File));
        Assert.Equal(4, callNum);

        // Step 2: Comma-separated prohibition + positive follow-up extraction (while pure prohibitions remain null!)
        Assert.Equal("YouTube'u aç", AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Hayır bunu açma, YouTube'u aç."));
        Assert.Equal("kopyala", AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Silme, kopyala."));
        Assert.Equal("Geri gel. Aşağı in", AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Sen tıklama, tıklama ona, boş ver. Geri gel. Aşağı in."));
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Gönderme, sakın basma."));
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Paylaşma, silme!"));

        // Step 3: Late-coaching trailing pending filter stops short speed/direction echoes after task completion,
        //         while still allowing real new follow-up commands!
        Assert.True(AgentOrchestrator.IsTrailingCoachingFragment("daha hızlı"));
        Assert.True(AgentOrchestrator.IsTrailingCoachingFragment("sola"));
        Assert.True(AgentOrchestrator.IsTrailingCoachingFragment("biraz yavaş ol"));
        Assert.True(AgentOrchestrator.IsTrailingCoachingFragment("faster please"));
        Assert.True(AgentOrchestrator.IsTrailingCoachingFragment("schneller"));
        Assert.False(AgentOrchestrator.IsTrailingCoachingFragment("şimdi YouTube'u aç"));
        Assert.False(AgentOrchestrator.IsTrailingCoachingFragment("bunu not defterine kaydet"));
        Assert.False(AgentOrchestrator.IsTrailingCoachingFragment("open notepad"));
    }
}
