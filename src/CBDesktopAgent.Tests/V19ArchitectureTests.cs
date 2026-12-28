using System.Net;
using System.Text;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Comprehensive silent verification suite for CB Desktop Agent v1.9.0 (U1-U6):
/// - U1: Zero mouse freeze/stutter (lock-free overlay bounds in WH_MOUSE_LL, fast ControlAt bypass on non-sensitive games/canvases while keeping 100% safety on sensitive apps)
/// - U2: 0ms live coaching steering bypass, natural acknowledgment, and persistent ACTIVE_USER_DIRECTIVES doctrine
/// - U3 & U6: Game-agnostic ambient-motion real-time detector (Steam + browser WebGL/Canvas), multi-click RTS macro pre-think,
///            zero-waste discovery doctrine, game_playbook normalization, and 1-line side-by-side chat breadcrumb
/// - U4: Animation-stability post-move wait_for_screen_change baseline
/// - U5: Fast 360ms live-task VAD silence window, game-audio echo-gate breakthrough, and Turkish pause stitching
/// 100% silent: never touches the user's live desktop, mouse, keyboard, or browser.
/// </summary>
public sealed class V19ArchitectureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb_v19_");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch { }
        UserTakeoverMonitor.UpdateOverlayScreenBounds(0, 0, 0, 0, visible: false);
    }

    private sealed class FailIfCalledHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"answers":[]}""", Encoding.UTF8, "application/json")
            });
        }
    }

    // ─── U1: Zero Mouse Stutter / Freeze ───

    [Fact]
    public void V190_LockFreeOverlayBounds_And_SelectiveControlAtBypass_PreventMouseAndClickStutterWithoutWeakeningSafety()
    {
        UserTakeoverMonitor.UpdateOverlayScreenBounds(1200, 50, 1520, 320, visible: true);
        Assert.True(UserTakeoverMonitor.IsPointInsideOverlayBounds(1350, 180));
        Assert.False(UserTakeoverMonitor.IsPointInsideOverlayBounds(800, 500));

        UserTakeoverMonitor.UpdateOverlayScreenBounds(1200, 50, 1520, 320, visible: false);
        Assert.False(UserTakeoverMonitor.IsPointInsideOverlayBounds(1350, 180));

        // Non-sensitive games & canvases skip synchronous COM ControlAt() RPC (eliminating 80-600ms click freezes!)
        Assert.False(ComputerUseEngine.ShouldInspectControlAtPoint("VampireSurvivors", "Vampire Survivors", ActionRiskLevel.SafeAuto, "hızlıca oyna", turboMode: false));
        Assert.False(ComputerUseEngine.ShouldInspectControlAtPoint("chrome", "TerraFront - The Game - Google Chrome", ActionRiskLevel.SafeAuto, "oyna", turboMode: false));
        Assert.False(ComputerUseEngine.ShouldInspectControlAtPoint("brave", "Çevrimiçi Satranç - Chess.com - Brave", ActionRiskLevel.SafeAuto, "maç sende", turboMode: false));

        // Sensitive apps & risky operations ALWAYS keep 100% strict COM ControlAt() verification!
        Assert.True(ComputerUseEngine.ShouldInspectControlAtPoint("chrome", "Gelen Kutusu - Gmail - Google Chrome", ActionRiskLevel.SafeAuto, "maillere bak", turboMode: true));
        Assert.True(ComputerUseEngine.ShouldInspectControlAtPoint("chrome", "WhatsApp Web - Google Chrome", ActionRiskLevel.SafeAuto, "mesaj yaz", turboMode: true));
        Assert.True(ComputerUseEngine.ShouldInspectControlAtPoint("explorer", "Masaüstü", ActionRiskLevel.SafeAuto, "klasöre bak", turboMode: true));
        Assert.True(ComputerUseEngine.ShouldInspectControlAtPoint("chrome", "Ödeme Sayfası - Checkout - Chrome", ActionRiskLevel.SafeAuto, "devam et", turboMode: true));
        Assert.True(ComputerUseEngine.ShouldInspectControlAtPoint("chrome", "YouTube - Chrome", ActionRiskLevel.SafeAuto, "Kanal D ve Daha 17 hariç hepsini kapat", turboMode: true));
    }

    // ─── U2: Instant 0ms Live Coaching & Natural Acknowledgment ───

    [Fact]
    public async Task V190_LiveCoachingSteering_BypassesDecisionsApiInZeroMs_WhileAppSwitchesStillRouteSafely()
    {
        var handler = new FailIfCalledHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), decisions, memory);

        foreach (var coaching in new[]
        {
            "daha hızlı sola genişle botları al",
            "düşmanlardan uzaklaşarak perk seç stratejik oyna",
            "sen siyahsın kanka",
            "agresif saldır orduyu yükselt"
        })
        {
            var (act, _) = await router.ClassifyMidTaskSpeechAsync(coaching, "oyunu oyna", "t-coach", origin: InputOrigin.Voice);
            Assert.Equal(MidTaskSpeechAction.SteerActiveTask, act);
        }
        Assert.Equal(0, handler.CallCount); // ZERO Decisions API network round-trips!

        // Natural user-facing coaching ack (replaces robotic "Yönlendirme alındı.")
        var ackTr = AgentOrchestrator.FormatSteeringAck("daha hızlı sola genişle", "tr");
        Assert.Contains("hemen uyguluyorum", ackTr);
        Assert.Contains("sola genişle", ackTr);
    }

    // ─── U3 & U6: Game-Agnostic Real-Time Detection, Macro Pre-Think, Playbook Key & Live 1-Line Breadcrumb ───

    [Fact]
    public void V190_GameAgnosticRealtimeDetection_MultiClickMacroPreThink_And_InlineLiveBreadcrumb()
    {
        // Browser WebGL/Canvas game (TerraFront) with live ambient motion IS recognized as real-time (no hardcoded name needed!)
        Assert.True(AgentOrchestrator.DetectRealtimeGameplayTurn(
            continuousLoop: true, isTurnBasedStrategy: false, sparseUiaCanvas: false,
            isBrowserProcess: true, ambientMotionStreak: 2,
            windowTitle: "Unknown Indie Game - Google Chrome", goal: "hadi oyna"));

        // Native Steam game with sparse UIA canvas IS recognized immediately on Turn 1!
        Assert.True(AgentOrchestrator.DetectRealtimeGameplayTurn(
            continuousLoop: true, isTurnBasedStrategy: false, sparseUiaCanvas: true,
            isBrowserProcess: false, ambientMotionStreak: 0,
            windowTitle: "Age of Empires III: Definitive Edition", goal: "oyna"));

        // Turn-based chess stays strictly OUT of low-detail real-time mode!
        Assert.False(AgentOrchestrator.DetectRealtimeGameplayTurn(
            continuousLoop: true, isTurnBasedStrategy: true, sparseUiaCanvas: false,
            isBrowserProcess: true, ambientMotionStreak: 5,
            windowTitle: "Çevrimiçi Satranç - Chess.com - Brave", goal: "oyna"));

        // Multi-click RTS/browser macro burst schedules overlapped pre-think (cuts inter-turn pause to ~0.5-0.9s!)
        var rtsMacro = new List<DesktopAction>
        {
            new() { Type = "click", X = 400, Y = 500 },
            new() { Type = "wait", WaitMs = 250 },
            new() { Type = "click", X = 520, Y = 460 },
            new() { Type = "wait", WaitMs = 250 },
            new() { Type = "click", X = 640, Y = 420 },
            new() { Type = "wait", WaitMs = 200 }
        };
        int rtsLeadMs = AgentOrchestrator.ComputeGamePreThinkLeadDelayMs(
            continuousLoop: true, isRealtimeGameTurn: true, isTerraActive: false, rtsMacro);
        Assert.True(rtsLeadMs >= 280, $"Expected overlapped pre-think delay >= 280ms for multi-click RTS macro, got {rtsLeadMs}ms");

        // Crisp 1-line side-by-side chat breadcrumb
        var crumb = AgentOrchestrator.FormatInlineLiveBreadcrumb(["Chess.com açıldı", "e2→e4 oynandı"], "Rakip bekleniyor");
        Assert.Equal("✓ Chess.com açıldı · ✓ e2→e4 oynandı · ▸ Rakip bekleniyor", crumb);

        // Playbook key normalization
        Assert.Equal("TerraFront", AgentOrchestrator.NormalizeGamePlaybookKey("TerraFront - The Game Starting The Pixel Revolution - Google Chrome", "chrome"));
        Assert.Equal("Vampire Survivors", AgentOrchestrator.NormalizeGamePlaybookKey("Vampire Survivors", "VampireSurvivors"));

        // Universal adaptive gameplay & zero-waste discovery doctrine present in static prompt
        Assert.Contains("UNIVERSAL ADAPTIVE GAMEPLAY RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("ZERO WASTED DISCOVERY TURNS", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("ACTIVE_USER_DIRECTIVES", AgentOrchestrator.DesktopInstructions);
    }

    // ─── U4 & U5: Post-Move Animation Stability & Snappy Live Voice Fluency ───

    [Fact]
    public void V190_PostMoveStabilityParams_FastLiveVad_EchoGateBreakthrough_And_TurkishPauseStitching()
    {
        var (initMs, quietMs, maxSettleMs, pollMs) = ComputerUseEngine.ComputePostMoveStabilityParams();
        Assert.True(initMs >= 160 && quietMs >= 200 && maxSettleMs >= 600 && pollMs <= 100);

        // Live active task tightens STT end-of-speech window to 360ms (~180ms snappier coaching!) while idle preserves 540ms
        Assert.Equal(360, WasapiAudioEngine.ComputeEffectiveVadSilenceEndMs(540, isSttMode: true, fastLiveTaskMode: true));
        Assert.Equal(540, WasapiAudioEngine.ComputeEffectiveVadSilenceEndMs(540, isSttMode: true, fastLiveTaskMode: false));

        // Echo gate lets normal human speech (0.045 RMS) break through cleanly even during loud game audio (0.40 RMS)
        var vad = new AdaptiveVoiceDetector();
        for (int i = 0; i < 30; i++)
        {
            vad.OnSystemAudioFrame(0.40);
            vad.ProcessMicFrame(0.020, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.014, currentlySpeaking: false);
        }
        Assert.True(vad.LastTriggerThreshold <= 0.0301, $"Expected capped echo trigger <= 0.030, got {vad.LastTriggerThreshold:F4}");
        Assert.True(vad.ProcessMicFrame(0.045, isSystemAudioRunning: true, echoGateEnabled: true, configuredVadThreshold: 0.014, currentlySpeaking: false));

        // Expanded Turkish pause stitching prevents split sentences without breaking complete "...demedim ama." complaints!
        Assert.True(AgentOrchestrator.IsIncomplete("kanka şimdi sola doğru"));
        Assert.True(AgentOrchestrator.IsIncomplete("bunu yap şimdi"));
        Assert.False(AgentOrchestrator.IsIncomplete("Ben sana Cenk Barut araması yap demedim ama."));
        Assert.False(AgentOrchestrator.IsIncomplete("sola git ve saldır"));
    }

    // ─── v1.9.1: Dynamic Tactics, Action<->Decision Auto-Gear, 2s Menu Wait Cap, Modal Abort & 4-Category Playbook ───

    [Fact]
    public void V191_MenuWaitCap_SuddenModalAbort_AutoDecisionGear_And_Structured4CategoryGamePlaybook()
    {
        // 1) Non-turn-based menu click caps wait_for_screen_change at 2000ms (no 10s dead-menu hangs!),
        //    while Chess opponent waits keep full 15000ms budget!
        Assert.Equal(2000, ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(10000, priorInputActionInBatch: true, "Vampire Survivors", "oyunu aç ve oyna"));
        Assert.Equal(15000, ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(15000, priorInputActionInBatch: true, "Çevrimiçi Satranç - Chess.com - Brave", "maç sende"));
        Assert.Equal(10000, ComputerUseEngine.ResolveWaitForScreenChangeTimeoutMs(10000, priorInputActionInBatch: false, "Vampire Survivors", "oyna"));

        // 2) Sudden modal/Level-Up/Game Over transition (>=35% diff) aborts remaining hold_keys immediately (<50ms)
        Assert.True(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.38));
        Assert.False(ComputerUseEngine.ShouldAbortMovementOnSuddenModal(0.18));

        // 3) Auto Action <-> Decision Gear: static modal / periodic tactical turn stays at sharp Medium (null), flowing action runs fast "low"
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 3, turboMode: true, consecutiveNoEffect: 0, consecutiveFailures: 0, repeatedSignatureCount: 0,
            isReadingOrVisualReasoning: false, isTurnBasedStrategy: false, isTerraActive: false, isTacticalOrModalDecision: true));
        Assert.Equal("low", AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 2, turboMode: true, consecutiveNoEffect: 0, consecutiveFailures: 0, repeatedSignatureCount: 0,
            isReadingOrVisualReasoning: false, isTurnBasedStrategy: false, isTerraActive: false, isTacticalOrModalDecision: false));

        // 4) 4-Category Structured Game Playbook merges cleanly, respects per-category & 680-char caps, preserves priority order!
        string pb = "";
        pb = AgentOrchestrator.MergeStructuredGamePlaybook(pb, "KONTROL", "hotkey(ENTER) çalıştı (diff=%74)");
        pb = AgentOrchestrator.MergeStructuredGamePlaybook(pb, "KAÇIN", "click(963,903) etkisiz kaldı");
        pb = AgentOrchestrator.MergeStructuredGamePlaybook(pb, "TAKTİK", "Game Over @01:19: sağdan sıkıştırdı, açık koridora kır");
        pb = AgentOrchestrator.MergeStructuredGamePlaybook(pb, "KULLANICI", "XP taşlarını toplayıp silah yükselt");
        pb = AgentOrchestrator.MergeStructuredGamePlaybook(pb, "KONTROL", "hotkey(ENTER) çalıştı (diff=%74)"); // duplicate ignored cleanly

        Assert.True(pb.IndexOf("[KULLANICI]") < pb.IndexOf("[KONTROL]"));
        Assert.True(pb.IndexOf("[KONTROL]") < pb.IndexOf("[TAKTİK]"));
        Assert.True(pb.IndexOf("[TAKTİK]") < pb.IndexOf("[KAÇIN]"));
        Assert.True(pb.Length <= 680);

        // 5) Anti-robotic dynamic gameplay doctrine present
        Assert.Contains("ZERO ROBOTIC PATTERNS", AgentOrchestrator.DesktopInstructions);
        Assert.True(AgentOrchestrator.IsTacticalOrPostMatchLessonNote("PHASE: ENDGAME — Game Over @01:19; flanked from right."));
    }
}
