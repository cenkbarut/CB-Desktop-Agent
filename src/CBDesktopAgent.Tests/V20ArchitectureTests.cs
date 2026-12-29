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
/// Comprehensive chained, step-by-step realistic verification suite for CB Desktop Agent v2.0.0 (M1-M7):
/// - Scenario 1 (M1): Inverted Turkish self-shutdown ("Of, kapat kendini.", "Brev niye kapatıyorsun? Kapat kendini diyorum.")
///                    + 2-step confirmed Windows PC power flow ("bilgisiyarı kapat", "yeniden başlat") with zero rogue clicks
/// - Scenario 2 (M2): High-precision 1px dark-mode monochrome icon diff + coord-based Anti-Double-Toggle guard
///                    + Browser Extensions/Toolbar & Windows Taskbar off-task click shields
/// - Scenario 3 (M3): End-to-end live mid-task orchestration chain: frustration objection ("Ya niye bir daha basıyorsun?") -> StopAndAcknowledge,
///                    opposite scroll reversal ("Şimdi en aşağı iner misin?") -> ReplaceNewTask, "<app>dan çık" ("bratatodan çık") -> ReplaceNewTask,
///                    delay status Q&A ("Neyi gecikmeli yapıyorsun?") -> ParallelChat, and conflicting directive superseding
/// - Scenario 4 (M4): Natural polite Turkish $0 LocalFastPath scrolls + fixed IsIncomplete boundary (no "kanka/bak" swallowing!)
/// - Scenario 5 (M5): Poisoned memory.db recovery & deduplication ("Brotato -> bratatodan çık", "Steam"), write-gate, and FTS non-game isolation
/// - Scenario 6 (M6 & M7): Friendly DNS/network error localization, in-app/game modal close tolerance without weakening whole-window safety,
///                         key deduplication (S+S -> S), 3D vs 2D sudden-modal threshold, and typo-tolerant game launch ("yona")
/// 100% silent: never moves the real mouse, sends real keys, touches live apps, or runs real OS shutdown!
/// </summary>
public sealed class V20ArchitectureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v20_");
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
        DailyBudgetUsd = 2.0m
    };

    private sealed class ReplayHandler : HttpMessageHandler
    {
        public int DecisionsCallCount { get; private set; }
        public Func<JsonNode, CancellationToken, Task<string>> Reply = (_, _) => Task.FromResult("""{"answers":[]}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var raw = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) ?? new JsonObject();
            if (json["questions"] != null)
                DecisionsCallCount++;
            var body = await Reply(json, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    public V20ArchitectureTests()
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
        AgentOrchestrator.PcPowerExecutorOverride = null;
        try { _agent.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
        try { _memory.Dispose(); } catch { }
        try { _budget.Dispose(); } catch { }
        try { _dir.Delete(true); } catch { }
    }

    private static string SseEvent(object item) => "data: " + JsonSerializer.Serialize(item) + "\n\n";
    private static string ToolReply(string name, object args) => SseEvent(new
    {
        type = "response.completed",
        response = new
        {
            id = "resp_v20",
            output = new object[] { new { type = "function_call", call_id = "call_1", name, arguments = JsonSerializer.Serialize(args) } }
        }
    });
    private static string ChatReply(string text) =>
        SseEvent(new { type = "response.output_text.delta", delta = text }) +
        SseEvent(new { type = "response.completed", response = new { id = "resp_chat", output = Array.Empty<object>() } });

    private static byte[] EncodeSolidBitmapWithOptionalIcon(int w, int h, Color bg, Rectangle? iconRect = null, Color? iconColor = null)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(bg);
            if (iconRect.HasValue && iconColor.HasValue)
            {
                using var pen = new Pen(iconColor.Value, 2f);
                g.DrawRectangle(pen, iconRect.Value);
                g.DrawLine(pen, iconRect.Value.Left + 2, iconRect.Value.Top + 2, iconRect.Value.Right - 2, iconRect.Value.Bottom - 2);
            }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Jpeg);
        return ms.ToArray();
    }

    // ─── SCENARIO 1 (M1): Inverted Self-Shutdown + Browser Preservation + Confirmed PC Power Chain ───

    [Fact]
    public async Task V200_Scenario1_ChainedSelfShutdownAndPcPower_NeverClosesBrowserOrRunsBlindPowerHotkeys()
    {
        var confirmations = new List<ConfirmationRequest>();
        var selfShutdownSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var powerCalls = new List<string>();
        _agent.ConfirmationRequested += req => confirmations.Add(req);
        _agent.SelfShutdownRequested += () => selfShutdownSignal.TrySetResult();
        AgentOrchestrator.PcPowerExecutorOverride = kind => { powerCalls.Add(kind); return true; };

        // Step 1: Real phrase from user's 13:27 log ("Of, kapat kendini.") -> MUST ask self-shutdown confirmation, NOT close Brave!
        var s1 = await _agent.SubmitCommandAsync("Of, kapat kendini.", InputOrigin.Voice);
        Assert.Equal("self-shutdown-confirm", s1.ModelUsed);
        Assert.Single(confirmations);
        Assert.Equal("self_shutdown", confirmations[0].ActionCategory);
        Assert.Empty(s1.StepsExecuted);

        // Step 2: User rejects -> cancels cleanly
        var s2 = await _agent.SubmitCommandAsync("Hayır, vazgeçtim.", InputOrigin.Voice);
        Assert.Equal("self-shutdown-cancelled", s2.ModelUsed);

        // Step 3: Frustrated phrase mentioning browser ("Brev niye kapatıyorsun? Kapat kendini diyorum.") -> STILL self-shutdown!
        var s3 = await _agent.SubmitCommandAsync("Brev niye kapatıyorsun? Kapat kendini diyorum.", InputOrigin.Voice);
        Assert.Equal("self-shutdown-confirm", s3.ModelUsed);
        Assert.Equal(2, confirmations.Count);

        // Step 4: User confirms -> fires SelfShutdownRequested cleanly!
        var s4 = await _agent.SubmitCommandAsync("Evet, kapat", InputOrigin.Voice);
        Assert.Equal("self-shutdown", s4.ModelUsed);
        await selfShutdownSignal.Task.WaitAsync(TimeSpan.FromSeconds(4));

        // Step 5: Real typo from user's 01:48 log ("bilgisiyarı kapat") -> explicit 2-step confirmation (NEVER Win+R / Ctrl+Alt+Del!)
        var s5 = await _agent.SubmitCommandAsync("bilgisiyarı kapat", InputOrigin.Text);
        Assert.Equal("pc-power-confirm", s5.ModelUsed);
        Assert.Equal(3, confirmations.Count);
        Assert.Equal("pc_shutdown", confirmations[2].ActionCategory);
        Assert.Empty(powerCalls);

        // Step 6: User cancels PC shutdown -> zero execution
        var s6 = await _agent.SubmitCommandAsync("Hayır", InputOrigin.Text);
        Assert.Equal("pc-power-cancelled", s6.ModelUsed);
        Assert.Empty(powerCalls);

        // Step 7: User asks to restart PC -> confirms -> executes ONLY after explicit approval!
        var s7 = await _agent.SubmitCommandAsync("Bilgisayarı yeniden başlatır mısın?", InputOrigin.Voice);
        Assert.Equal("pc-power-confirm", s7.ModelUsed);
        Assert.Equal("pc_restart", confirmations[3].ActionCategory);
        var s8 = await _agent.SubmitCommandAsync("Onaylıyorum", InputOrigin.Voice);
        Assert.Equal("pc-power-confirmed", s8.ModelUsed);
        Assert.Single(powerCalls);
        Assert.Equal("restart", powerCalls[0]);

        // Step 8: Negative boundaries — normal close commands NEVER trigger self-shutdown or PC shutdown!
        Assert.False(AgentOrchestrator.IsSelfShutdownRequest("Brave'i kapat"));
        Assert.False(AgentOrchestrator.IsSelfShutdownRequest("Kendini kapatma"));
        Assert.False(AgentOrchestrator.IsSelfShutdownRequest("Bilgisayarı kapat"));
        Assert.False(AgentOrchestrator.ParsePcPowerRequest("Bilgisayarı kapatma").IsPowerRequest);
        Assert.False(AgentOrchestrator.ParsePcPowerRequest("Of, kapat kendini.").IsPowerRequest);
        Assert.True(AgentOrchestrator.ParsePcPowerRequest("Shut down the PC").IsPowerRequest);
    }

    // ─── SCENARIO 2 (M2): 1px Dark-Mode Icon Diff + Anti-Double-Toggle + Extensions & Taskbar Shields ───

    [Fact]
    public void V200_Scenario2_ChainedToggleVerification_AntiDoubleClick_And_ToolbarTaskbarShields()
    {
        // Step 1: Dark-mode ChatGPT frame (1280x800) where ONLY a subtle 14x14 monochrome speaker icon at (786, 700) flips!
        var darkBg = Color.FromArgb(33, 33, 33);
        var beforeJpeg = EncodeSolidBitmapWithOptionalIcon(1280, 800, darkBg, new Rectangle(779, 693, 14, 14), Color.FromArgb(145, 145, 145));
        var afterJpeg = EncodeSolidBitmapWithOptionalIcon(1280, 800, darkBg, new Rectangle(779, 693, 14, 14), Color.FromArgb(205, 205, 205));
        var sameThumb = new byte[144];
        var snapBefore = new ScreenSnapshot { Width = 1280, Height = 800, JpegBytes = beforeJpeg, Thumbnail = sameThumb, PerceptualHash = 12345 };
        var snapAfter = new ScreenSnapshot { Width = 1280, Height = 800, JpegBytes = afterJpeg, Thumbnail = sameThumb, PerceptualHash = 12345 };
        var snapIdentical = new ScreenSnapshot { Width = 1280, Height = 800, JpegBytes = beforeJpeg, Thumbnail = sameThumb, PerceptualHash = 12345 };

        var clickAction = new List<DesktopAction> { new() { Type = "click", X = 786, Y = 700, TargetName = "Sesli oku" } };
        Assert.True(ScreenCaptureEngine.HasChanged(snapBefore, snapAfter, clickAction));
        Assert.False(ScreenCaptureEngine.HasChanged(snapBefore, snapIdentical, clickAction));

        // Step 2: Anti-Double-Toggle blocks re-clicking (786, 699) within 3 turns EVEN IF TargetName drifted or another click intervened!
        var recentClicks = new List<(int X, int Y, int Step)> { (786, 700, 1), (1200, 500, 2) };
        var repeatWithoutName = new List<DesktopAction> { new() { Type = "click", X = 786, Y = 699 } };
        Assert.True(AgentOrchestrator.IsBlindRepeatPointClick(recentClicks, repeatWithoutName, currentStep: 3, continuousLoop: false, "Finansal Yönetim - ChatGPT - Brave", "sesi durdur"));

        // Coordinate-near clicks match in AreActionBatchesNearEquivalent even when TargetName changed
        var s1 = new List<DesktopAction> { new() { Type = "click", X = 786, Y = 700, TargetName = "Sesli oku" } };
        var s2 = new List<DesktopAction> { new() { Type = "click", X = 785, Y = 699, TargetName = "" } };
        Assert.True(AgentOrchestrator.AreActionBatchesNearEquivalent(s1, s2, coordTolerancePx: 24));

        // Explicit multi-click user commands & clicker games are NOT falsely blocked!
        Assert.False(AgentOrchestrator.IsBlindRepeatPointClick(recentClicks, repeatWithoutName, currentStep: 2, continuousLoop: false, "ChatGPT - Brave", "bu butona 3 kez tıkla"));
        Assert.False(AgentOrchestrator.IsBlindRepeatPointClick(recentClicks, repeatWithoutName, currentStep: 2, continuousLoop: false, "Cookie Clicker - Brave", "tıkla"));

        // Step 3: Browser Extensions/Toolbar Shield blocks random Brave Uzantılar (1707, 76) during normal tasks, allows when asked!
        Assert.True(ComputerUseEngine.IsAccidentalBrowserToolbarClick("brave", 1707, 76, 0, 0, 1920, "Ya sesi durdur yani.", "Uzantılar"));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserToolbarClick("brave", 1707, 76, 0, 0, 1920, "Brave uzantılarını aç", "Uzantılar"));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserToolbarClick("brave", 786, 700, 0, 0, 1920, "Ya sesi durdur yani.", "Sesli oku"));

        // Step 4: Windows Taskbar Shield blocks Brotato's accidental bottom-edge click (1684, 1198 on 1920x1200) while allowing explicit taskbar/Explorer clicks!
        Assert.True(ComputerUseEngine.IsAccidentalWindowsTaskbarClick("Brotato", "Brotato", 1198, 0, 1200, "oyunu oyna", null));
        Assert.False(ComputerUseEngine.IsAccidentalWindowsTaskbarClick("Brotato", "Brotato", 650, 0, 1200, "oyunu oyna", null));
        Assert.False(ComputerUseEngine.IsAccidentalWindowsTaskbarClick("Brotato", "Brotato", 1198, 0, 1200, "görev çubuğundan ayarları aç", null));
        Assert.False(ComputerUseEngine.IsAccidentalWindowsTaskbarClick("explorer", "Masaüstü", 1198, 0, 1200, "klasöre bak", null));
    }

    // ─── SCENARIO 3 (M3): End-to-End Live Mid-Task Chain — Frustration Stop, Opposite Scroll Reversal, "<app>dan çık", Delay Q&A ───

    [Fact]
    public async Task V200_Scenario3_ChainedLiveMidTask_FrustrationHaltsLoop_OppositeScrollReplaces_And_GameExitReplaces()
    {
        var taskStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelReplies = new StringBuilder();
        _agent.ParallelChatUpdated += (delta, reset) => { if (reset) parallelReplies.Clear(); parallelReplies.Append(delta); };

        _replay.Reply = async (body, ct) =>
        {
            if (body["tools"] == null)
                return ChatReply("Hemen hızlanıyorum, ağ yanıtı bekledim.");
            taskStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return ToolReply("mark_task_complete", new { summary = "done" });
        };

        // Step 1: Active task is running -> user asks delay question ("Neyi gecikmeli yapıyorsun?") -> 0ms ParallelChat (task keeps running!)
        var runningTask = _agent.SubmitCommandAsync("ChatGPT sesli okumayı durdur", InputOrigin.Voice);
        await taskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var delayQa = await _agent.SubmitCommandAsync("Neyi gecikmeli yapıyorsun?", InputOrigin.Voice);
        Assert.Equal(RoutingPath.PathB_ChatOrScreenQa, delayQa.RoutingPath);
        Assert.True(_agent.IsDesktopTaskActive);
        Assert.Contains("hızlanıyorum", parallelReplies.ToString());
        Assert.Equal(0, _replay.DecisionsCallCount); // ZERO Decisions API round-trips!

        // Step 2: Same active task is still running -> user objects ("Ya niye bir daha basıyorsun?") ->
        //         MUST immediately halt the faulty task cleanly with human apology (NEVER "Anlaşıldı, hemen uyguluyorum"!)
        var frustration = await _agent.SubmitCommandAsync("Ya niye bir daha basıyorsun?", InputOrigin.Voice);
        Assert.Equal("frustration-stop", frustration.ModelUsed);
        Assert.Contains("durdurdum", frustration.StatusSummary);
        Assert.DoesNotContain("hemen uyguluyorum", frustration.StatusSummary);
        var haltedResult = await runningTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(haltedResult.Succeeded);
        Assert.False(_agent.IsDesktopTaskActive);
        Assert.Equal(0, _replay.DecisionsCallCount);

        // Step 3: Mid-task classification for opposite scroll reversal & "<app>dan çık" -> ReplaceNewTask in 0ms!
        var decisions = new DecisionsClient(_http, _settings, new DpapiSecretStore(_dir.FullName), _budget);
        var router = new AdaptiveModelRouter(_settings, new LocalFastPathExecutor(), decisions, _memory);

        var (revAct, _) = await router.ClassifyMidTaskSpeechAsync("Şimdi en aşağı iner misin?", "Yukarı kaydır, yukarı.", "t-rev");
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, revAct);

        var (revAct2, _) = await router.ClassifyMidTaskSpeechAsync("Aşağı kaydır biraz", "Sayfayı yukarı kaydır", "t-rev2");
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, revAct2);

        var (exitGameAct, _) = await router.ClassifyMidTaskSpeechAsync("bratatodan çık", "Brotato oyna", "t-exit1");
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, exitGameAct);

        var (exitGameAct2, _) = await router.ClassifyMidTaskSpeechAsync("minecrafttan çık", "Minecraft oyna", "t-exit2");
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, exitGameAct2);

        // Genuine live coaching STILL routes to 0ms SteerActiveTask!
        var (coachAct, _) = await router.ClassifyMidTaskSpeechAsync("daha hızlı sola genişle botları al", "TerraFront oyna", "t-coach");
        Assert.Equal(MidTaskSpeechAction.SteerActiveTask, coachAct);
        Assert.Equal(0, _replay.DecisionsCallCount);

        // Step 4: Conflicting directive superseding removes contradictory old directives!
        var directives = new List<string>();
        AgentOrchestrator.MergeActiveDirective(directives, "yukarı doğru kaç");
        AgentOrchestrator.MergeActiveDirective(directives, "hızlı oyna");
        AgentOrchestrator.MergeActiveDirective(directives, "aşağı in ve XP topla");
        Assert.DoesNotContain(directives, d => d.Contains("yukarı"));
        Assert.Contains(directives, d => d.Contains("aşağı"));
        Assert.Contains(directives, d => d.Contains("hızlı"));
    }

    // ─── SCENARIO 4 (M4 + Hidden Bug #13): Natural Polite Fast-Path Scrolls + Fixed IsIncomplete ───

    [Fact]
    public void V200_Scenario4_ChainedNaturalTurkishScrollFastPath_And_CompleteSentenceSpeechBoundary()
    {
        var fast = new LocalFastPathExecutor();

        // Natural polite scroll-to-bottom / scroll-to-top commands now hit $0 LocalFastPath with SPA-safe wheel bursts!
        foreach (var bottomCmd in new[] { "Şimdi en aşağı iner misin?", "En aşağı iner misin?", "En aşağıya in", "Sayfanın en altına in", "scroll to bottom" })
        {
            var m = fast.TryMatch(bottomCmd);
            Assert.True(m.Matched, $"Expected LocalFastPath match for '{bottomCmd}'");
            Assert.Equal("scroll", m.Actions[0].Type);
            Assert.Equal("down", m.Actions[0].Direction);
            Assert.True(m.Actions[0].DeltaY >= 2000);
        }

        foreach (var topCmd in new[] { "Şimdi en yukarı çıkar mısın?", "En üste çıkar mısın?", "Sayfanın en üstüne çık", "scroll to top" })
        {
            var m = fast.TryMatch(topCmd);
            Assert.True(m.Matched, $"Expected LocalFastPath match for '{topCmd}'");
            Assert.Equal("scroll", m.Actions[0].Type);
            Assert.Equal("up", m.Actions[0].Direction);
        }

        // Gentle "biraz" scroll stays modest (<=480) instead of shooting to top of page!
        var gentleUp = fast.TryMatch("Biraz yukarı kaydır kanka.");
        Assert.True(gentleUp.Matched);
        Assert.Equal("up", gentleUp.Actions[0].Direction);
        Assert.True(gentleUp.Actions[0].DeltaY <= 480);

        // Fixed IsIncomplete: complete commands ending in "kanka", "abi", "bak" are NEVER swallowed!
        Assert.False(AgentOrchestrator.IsIncomplete("Sayfayı yukarı kaydır kanka."));
        Assert.False(AgentOrchestrator.IsIncomplete("Şimdi aşağı in abi."));
        Assert.False(AgentOrchestrator.IsIncomplete("Ekrana bak."));
        Assert.False(AgentOrchestrator.IsIncomplete("Buna bir bak."));
        // Genuine unfinished pauses STILL stitch properly!
        Assert.True(AgentOrchestrator.IsIncomplete("Not defterinin adı şu olsun bak."));
        Assert.True(AgentOrchestrator.IsIncomplete("kanka şimdi sola doğru"));
        Assert.True(AgentOrchestrator.IsIncomplete("Dosyanın adı."));
    }

    // ─── SCENARIO 5 (M5 + Hidden Bug #11): Poisoned memory.db Sanitization, Deduplication & FTS Isolation ───

    [Fact]
    public void V200_Scenario5_ChainedPoisonedMemoryRecovery_Deduplication_WriteGate_And_FtsIsolation()
    {
        // Step 1: Seed the EXACT poisoned data observed in the user's live v1.9.1 memory.db!
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "game_playbook",
            Topic = "Brotato",
            Keywords = "Brotato game playbook controls tactics",
            Content = "[KULLANICI] bratatodan çık\n[TAKTİK] XP taşlarını topla ve açık koridora kaç\n[KAÇIN] click(1279,799) etkisiz kaldı ; hotkey(ALT+F4) etkisiz kaldı",
            Source = "adaptive_game_learner",
            Importance = 4
        });
        // Duplicate Brotato row (caused by prior entry.Id == 0 bug!)
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "game_playbook",
            Topic = "Brotato",
            Keywords = "Brotato duplicate",
            Content = "[KULLANICI] bratatodan çık",
            Source = "adaptive_game_learner",
            Importance = 4
        });
        // Non-game Steam launcher row!
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "game_playbook",
            Topic = "Steam",
            Keywords = "Steam game playbook",
            Content = "[KONTROL] click(49,464) çalıştı (diff=%21)",
            Source = "adaptive_game_learner",
            Importance = 4
        });
        // Legitimate user preference (must remain untouched!)
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "preference",
            Topic = "Kullanıcı Adı",
            Keywords = "Cenk Barut isim",
            Content = "Kullanıcının adı Cenk Barut.",
            Source = "voice_user",
            Importance = 5
        });

        // Step 2: Run startup sanitizer -> Steam purged, duplicate Brotato purged, "bratatodan çık" & "ALT+F4" purged, real tactic KEPT!
        int cleaned = _agent.SanitizeStoredGamePlaybooks();
        Assert.True(cleaned >= 3);

        var remainingPlaybooks = _memory.GetAllMemories(50)
            .Where(m => m.Category == "game_playbook")
            .ToList();
        Assert.Single(remainingPlaybooks);
        Assert.Equal("Brotato", remainingPlaybooks[0].Topic);
        Assert.DoesNotContain("bratatodan çık", remainingPlaybooks[0].Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALT+F4", remainingPlaybooks[0].Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("XP taşlarını topla", remainingPlaybooks[0].Content);

        // Step 3: Write gates reject launchers, browsers on non-game sites, exit commands, and raw pixel controls!
        Assert.False(AgentOrchestrator.IsValidGamePlaybookTarget("Steam", "steam"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookTarget("Finansal Yönetim Çalışması - Brave", "brave"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookTarget("ChatGPT - Google Chrome", "chrome"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookTarget("Brotato", "Brotato"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookTarget("Minecraft 1.21.4 - Singleplayer", "javaw"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookTarget("TerraFront - The Game - Google Chrome", "chrome"));

        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "bratatodan çık"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "ya niye bir daha basıyorsun"));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KONTROL", "click(49,464) çalıştı (diff=%21)"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "XP taşlarını toplayıp silah yükselt"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookInsight("KONTROL", "hotkey(SPACE) çalıştı (diff=%45)"));

        // Step 4: Generic FTS SearchRelevant / BuildCompactContextSnippet NEVER bleeds game_playbook into normal chat/office prompts!
        var ftsHits = _memory.SearchRelevant("XP taşlarını topla Brotato", 10);
        Assert.DoesNotContain(ftsHits, m => m.Category == "game_playbook");
        var snippet = _memory.BuildCompactContextSnippet("Cenk Barut XP taşları", 2000);
        Assert.DoesNotContain("game_playbook", snippet);
        Assert.Contains("Cenk Barut", snippet);
    }

    // ─── SCENARIO 6 (M6 & M7): Friendly Network Errors, Modal Close Scope, Key Dedup, 3D Modal Threshold & Typo Play ───

    [Fact]
    public void V200_Scenario6_ChainedResilience_FriendlyErrors_ModalScope_KeyDedup_3DThreshold_And_TypoPlay()
    {
        // Step 1: Raw DNS/network/timeout exceptions become clean user-friendly messages (never scary socket dumps!)
        var trDns = ResponsesClient.FormatFriendlyNetworkError("Bilinen böyle bir ana bilgisayar yok. (api.openai.com:443)", "tr");
        Assert.Contains("İnternet bağlantısı", trDns);
        Assert.DoesNotContain("api.openai.com:443", trDns);

        var enDns = ResponsesClient.FormatFriendlyNetworkError("No such host is known (api.openai.com:443)", "en");
        Assert.Contains("internet connection", enDns, StringComparison.OrdinalIgnoreCase);

        var trTimeout = ResponsesClient.FormatFriendlyNetworkError("The HTTP request timed out.", "tr");
        Assert.Contains("zaman aşımı", trTimeout, StringComparison.OrdinalIgnoreCase);

        // Step 2: ActionSafetyPolicy permits dismissing in-game/in-app menus/inventory while STILL blocking unrequested whole-window close!
        var safety = new ActionSafetyPolicy();
        var gameMenuClose = safety.EvaluateAction(
            new DesktopAction { Type = "close_window", Description = "Oyun içi envanter menüsünü kapat" },
            "Minecraft 1.21.4 - Singleplayer", "minecraftı aç ve güzelce yona", "javaw");
        Assert.Equal(ActionRiskLevel.SafeAuto, gameMenuClose.Risk);

        var rogueWindowClose = safety.EvaluateAction(
            new DesktopAction { Type = "close_window", Description = "Aktif pencereyi kapat" },
            "Finansal Yönetim - Brave", "son cevabı kopyala", "brave");
        Assert.Equal(ActionRiskLevel.Blocked, rogueWindowClose.Risk);

        // Sensitive 3rd-party send & payment confirmations remain 100% intact!
        var chatGptSend = safety.EvaluateAction(
            new DesktopAction { Type = "hotkey", Keys = ["Enter"] },
            "ChatGPT - Brave", "taslağı yaz", "brave");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, chatGptSend.Risk);

        // Step 3: hold_keys / hotkey duplicate-key deduplication (prevents "Held S+S", "Held A+A"!)
        Assert.Equal(["S"], ComputerUseEngine.NormalizeDeduplicatedKeys(["S", "s", "S"]));
        Assert.Equal(["Ctrl", "W"], ComputerUseEngine.NormalizeDeduplicatedKeys(["Ctrl", "control", "W", "w"]));
        Assert.Equal(["W", "D"], ComputerUseEngine.NormalizeDeduplicatedKeys(null, "W+D+w"));

        // Step 4: Context-aware 3D vs 2D sudden modal threshold (fixes Minecraft 36-38% false walking aborts!)
        var mcWalkBatch = new List<DesktopAction>
        {
            new() { Type = "hold_keys", Keys = ["W"], DurationMs = 600 },
            new() { Type = "hold_keys", Keys = ["W", "D"], DurationMs = 600 }
        };
        Assert.False(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.38, "Minecraft 1.21.4 - Singleplayer", mcWalkBatch));
        Assert.True(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.62, "Minecraft 1.21.4 - Singleplayer", mcWalkBatch));
        Assert.True(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.38, "Brotato", mcWalkBatch)); // 2D Brotato stays responsive!

        var camera3dBatch = new List<DesktopAction>
        {
            new() { Type = "mouse_delta", DeltaX = 180, DeltaY = 0 },
            new() { Type = "hold_keys", Keys = ["W"], DurationMs = 500 }
        };
        Assert.False(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.45, "Unknown 3D Indie Game", camera3dBatch));
        Assert.True(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.60, "Unknown 3D Indie Game", camera3dBatch));

        // Step 5: Typo-tolerant continuous game play detection ("yona" = "oyna")
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("minecraftı aç ve onuda güzelce yona"));
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("open it and play this"));

        // Step 6: Upgraded prompt rules present in static DesktopInstructions
        Assert.Contains("DIRECT COPY-BUTTON & SINGLE-TAP TOGGLE RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("Voice Mode / Sesli mod", AgentOrchestrator.DesktopInstructions);
    }

    // ─── SCENARIO 7 (Dynamic Goal-Lock, Obstacle Clearing, Structured Presentation & Context Recall Chain) ───

    [Fact]
    public async Task V200_Scenario7_ChainedEndToEndPresentationGuard_ContextRetention_And_ObstacleVsScopeDiscipline()
    {
        int modelTurns = 0;
        bool sawEmptySummaryGuard = false;
        _replay.Reply = (body, _) =>
        {
            modelTurns++;
            var rawBody = body.ToJsonString();
            if (modelTurns == 1)
            {
                // Turn 1: Model tries a hollow 1-line meta-summary ("tarandı ve toplandı") with ZERO real facts!
                return Task.FromResult(ToolReply("mark_task_complete", new { summary = "Teknoloji haberleri tarandı ve toplandı." }));
            }
            if (modelTurns == 2)
            {
                sawEmptySummaryGuard = rawBody.Contains("EMPTY_SUMMARY_GUARD", StringComparison.Ordinal);
                return Task.FromResult(ToolReply("mark_task_complete", new
                {
                    summary = "Güncel teknoloji özeti:\n- Yapay zekâ sunucu talebi %18 arttı (Reuters)\n- .NET 10 yerel performans güncellemesi yayımlandı (Microsoft)"
                }));
            }
            return Task.FromResult(ChatReply("Az önce Reuters ve Microsoft kaynaklarından 2 özet madde paylaştım."));
        };

        // Step 1-2: Hollow summary rejected automatically -> agent forced to deliver real structured bullet report!
        var research = await _agent.SubmitCommandAsync("Güncel teknoloji haberlerini araştır ve özetle", InputOrigin.Text);
        Assert.True(research.Succeeded);
        Assert.True(sawEmptySummaryGuard, "Expected EMPTY_SUMMARY_GUARD to reject hollow meta-summary.");
        Assert.Contains("Reuters", research.StatusSummary);
        Assert.Contains("%18", research.StatusSummary);
        Assert.Equal(2, modelTurns);

        // Step 3: Follow-up memory continuity — recent conversation retains full verified bullets!
        var recentConv = _memory.FormatRecentConversation(12, 6500);
        Assert.Contains("Reuters", recentConv);
        Assert.Contains(".NET 10", recentConv);

        // Step 4: Strict Goal-Lock vs In-Path Obstacle Clearing matrix across apps
        var safety = new ActionSafetyPolicy();
        // Blocking in-path obstacle dismissal IS allowed automatically
        Assert.Equal(ActionRiskLevel.SafeAuto, safety.EvaluateAction(
            new DesktopAction { Type = "close_window", Description = "Çerez/reklam modal engelini kapat" },
            "Haberler - Brave", "haberleri oku ve özetle", "brave").Risk);
        // Unrequested off-task side-effects remain STRICTLY blocked/confirmation-gated!
        Assert.Equal(ActionRiskLevel.Blocked, safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Beğen" },
            "YouTube - Brave", "videoyu aç", "brave").Risk);
        Assert.Equal(ActionRiskLevel.Blocked, safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Hedefe Ayıkla" },
            "arsiv.zip - WinRAR", "arşivden çık", "WinRAR").Risk);
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Gönder" },
            "WhatsApp - Brave", "mesaj taslağı yaz", "brave").Risk);
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, safety.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Pay Now", Description = "complete purchase" },
            "Checkout - Brave", "sepete bak", "brave").Risk);
    }
}
