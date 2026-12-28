using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Comprehensive silent v1.4.0 reliability & regression tests covering every live-test root cause:
/// - P1: Strict Goal Lock + Browser Tab-Strip Guard + OS Shell Flyout Recovery + Obstacle Clearing
/// - P2: Deterministic browser_tabs Engine (Kanal D + Daha 17 keep_only, STT fuzzy match, 0 blind destruction, multi-keep guard, middle_click)
/// - P3: Temporal Capture (0,0) click_first rejection + Storyboard 1:1 full-screen coordinate lock (no 1834,1195 clock drift!)
/// - P4: Upgraded Reflex Motor (30-target Aim Trainer 16ms spawn simulation + ticking counter immunity + results-screen stop + Reaction Time fixed flip + Step 1 medium reasoning)
/// - P5: Memory Recipe Poisoning Isolation + Double-Compaction Fix + session.json Single-Prefix Compaction
/// - P6: Low-Conf ReplaceNewTask Guard + Post-Task Failure Critique Filtering + Natural Polite Turkish $0 Fast-Path
/// - Anti-Hallucination Completion Verification Guard & Loop-Escape Blacklist
/// Runs 100% silently in memory/temp without touching user mouse, keyboard, or browser!
/// </summary>
public sealed class V14ReliabilityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("cb-agent-v14-");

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

    // ─── P3: Temporal Capture (0,0) Bug & Storyboard Coordinate Scaling Bug ───

    [Fact]
    public void V140_TemporalCapture_IgnoresZeroClickFirst_And_NeverCorruptsStoryboardCoordinates()
    {
        // 1. Live Bug #1: model sending click_first_x=0, click_first_y=0 MUST NOT trigger a click at (0,0) (Tab #1 YouTube)!
        var fullSnap = new ScreenSnapshot { Width = 1280, Height = 800, VirtualLeft = 0, VirtualTop = 0, VirtualWidth = 1920, VirtualHeight = 1200 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escReason = null, progNote = null;
        (int X, int Y, int W, int H)? crop = null;
        (int X, int Y, int W, int H, int DurationMs, int MaxFrames, int? ClickFirstX, int? ClickFirstY)? temporal = null;

        var zeroClickFirstCall = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_zero_cf",
            "name": "capture_temporal_events",
            "arguments": "{\"x\":400,\"y\":200,\"width\":480,\"height\":420,\"duration_ms\":3500,\"max_frames\":5,\"click_first_x\":0,\"click_first_y\":0}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(zeroClickFirstCall, fullSnap, actions, callIds, mems,
            ref done, ref esc, ref escReason, ref crop, ref progNote, 12, ref temporal);

        Assert.NotNull(temporal);
        Assert.Null(temporal!.Value.ClickFirstX);
        Assert.Null(temporal.Value.ClickFirstY);
        Assert.False(AgentOrchestrator.IsValidTemporalClickFirst(0, 0));
        Assert.False(AgentOrchestrator.IsValidTemporalClickFirst(0, 500));
        Assert.False(AgentOrchestrator.IsValidTemporalClickFirst(-5, 300));
        Assert.True(AgentOrchestrator.IsValidTemporalClickFirst(640, 440));

        // 2. Live Bug #2: after a 2-tile 778x252 Temporal Storyboard is delivered, returned full-screen clicks
        //    MUST NOT get stamped with 778x252 (which previously scaled (743,251) -> (1834,1195) Windows Clock!!).
        var storyboardSnap = new ScreenSnapshot
        {
            Width = 778,
            Height = 252,
            VirtualLeft = 0,
            VirtualTop = 0,
            VirtualWidth = 1920,
            VirtualHeight = 1200,
            IsRegionalCrop = true,
            IsTemporalStoryboard = true
        };
        var clickAfterStoryboard = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_click_tile",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"click\",\"x\":743,\"y\":251,\"description\":\"Yanan kareye tıkla\"}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(clickAfterStoryboard, storyboardSnap, actions, callIds, mems,
            ref done, ref esc, ref escReason, ref crop, ref progNote, 12, ref temporal);

        var act = Assert.Single(actions);
        Assert.Null(act.SourceImageWidth);
        Assert.Null(act.SourceImageHeight);

        var input = new NativeInputEngine();
        var mapped = input.MapImageToScreen(act.X!.Value, act.Y!.Value, fullSnap, act.SourceImageWidth, act.SourceImageHeight, edgeTolerancePx: 16);
        // Expected: (743/1280)*1920 = 1115, (251/800)*1200 = 377 — NEVER (1834, 1195)!
        Assert.InRange(mapped.X, 1110, 1120);
        Assert.InRange(mapped.Y, 372, 382);
    }

    // ─── P4: Upgraded Reflex Motor — Realistic 30-Target Aim Trainer + Reaction Time Simulation ───

    [Fact]
    public void V140_ReflexMotor_AimTrainer30Target16msSpawnSimulation_HitsAll30TargetsAndStopsOnResultsScreen()
    {
        const int roiW = 900;
        const int roiH = 520;
        var bgColor = Color.FromArgb(43, 135, 209); // Human Benchmark Aim Trainer blue
        var rng = new Random(2026140);

        static Bitmap RenderAimFrame(int w, int h, Color bg, int remaining, (int X, int Y)? target, bool resultsScreen = false)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(bg);
            if (resultsScreen)
            {
                // Full results screen transition (big centered white/gold summary + buttons)
                g.FillRectangle(Brushes.White, 120, 80, 660, 360);
                return bmp;
            }
            // Ticking "Remaining N" top HUD text (distractor that must NOT skew target bullseye!)
            using var f = new Font("Segoe UI", 16f, FontStyle.Bold);
            g.DrawString($"Remaining {remaining}", f, Brushes.White, 370, 18);

            if (target is { } t)
            {
                // Crisp 72px bullseye circle
                g.FillEllipse(Brushes.White, t.X - 36, t.Y - 36, 72, 72);
                g.FillEllipse(Brushes.Red, t.X - 18, t.Y - 18, 36, 36);
            }
            return bmp;
        }

        // Generate 30 realistic non-overlapping sequential targets across the playfield
        var targets = new List<(int X, int Y)>();
        for (int i = 0; i < 30; i++)
        {
            int tx, ty;
            do
            {
                tx = rng.Next(90, roiW - 90);
                ty = rng.Next(110, roiH - 70);
            }
            while (targets.Count > 0 && double.Hypot(tx - targets[^1].X, ty - targets[^1].Y) < 110);
            targets.Add((tx, ty));
        }

        // Step 0: Target #1 is clicked atomically via click_first -> preClickFrame has Target #1!
        using var initialFrame = RenderAimFrame(roiW, roiH, bgColor, 30, targets[0]);
        Bitmap baseline = (Bitmap)initialFrame.Clone();
        int clicksDone = 1;
        int lastClickX = targets[0].X;
        int lastClickY = targets[0].Y;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // Targets #2..#30 spawn immediately after each click!
            for (int idx = 1; idx < targets.Count; idx++)
            {
                using var probe = RenderAimFrame(roiW, roiH, bgColor, 30 - idx, targets[idx]);
                var decision = ComputerUseEngine.EvaluateReflexFrame(
                    baseline, probe, fixedCenterMode: false,
                    lastClickX, lastClickY, clicksDone, elapsedSinceLastClickMs: 16);

                Assert.False(decision.IsPageTransitionStop, $"Target #{idx + 1} must not trigger results stop.");
                Assert.True(decision.ShouldClick, $"Failed to detect spawned Target #{idx + 1} at ({targets[idx].X},{targets[idx].Y}).");
                double errPx = double.Hypot(decision.LocalX - targets[idx].X, decision.LocalY - targets[idx].Y);
                Assert.True(errPx <= 10.0, $"Target #{idx + 1} bullseye error too high: {errPx:F1}px (expected ({targets[idx].X},{targets[idx].Y}), got ({decision.LocalX},{decision.LocalY})).");

                // Save pre-click frame BEFORE clicking Target #(idx+1) (exact production algorithm!)
                baseline.Dispose();
                baseline = (Bitmap)probe.Clone();
                lastClickX = decision.LocalX;
                lastClickY = decision.LocalY;
                clicksDone++;
            }

            sw.Stop();
            Assert.Equal(30, clicksDone);
            Assert.True(sw.ElapsedMilliseconds < 2500, $"30-target local vision pipeline must stay ultra-fast & laptop-cool, took {sw.ElapsedMilliseconds}ms.");

            // Frame #31: Results screen appears -> reflex engine MUST stop cleanly instead of clicking Save Score!
            using var resultsFrame = RenderAimFrame(roiW, roiH, bgColor, 0, null, resultsScreen: true);
            var endDecision = ComputerUseEngine.EvaluateReflexFrame(
                baseline, resultsFrame, fixedCenterMode: false,
                lastClickX, lastClickY, clicksDone, elapsedSinceLastClickMs: 20);
            Assert.True(endDecision.IsPageTransitionStop, "Reflex loop must stop cleanly on full results-screen transition.");
            Assert.False(endDecision.ShouldClick);
        }
        finally
        {
            baseline.Dispose();
        }
    }

    [Fact]
    public void V140_ReflexMotor_ReactionTimeFixedMode_And_ClickFirstZeroNormalization()
    {
        using var redScreen = new Bitmap(500, 300, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(redScreen)) g.Clear(Color.FromArgb(206, 38, 54));

        using var stillRed = (Bitmap)redScreen.Clone();
        var waitDecision = ComputerUseEngine.EvaluateReflexFrame(redScreen, stillRed, fixedCenterMode: true, null, null, 0, 500);
        Assert.False(waitDecision.ShouldClick);

        using var greenScreen = new Bitmap(500, 300, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(greenScreen)) g.Clear(Color.FromArgb(75, 219, 106));
        var goDecision = ComputerUseEngine.EvaluateReflexFrame(redScreen, greenScreen, fixedCenterMode: true, null, null, 0, 15);
        Assert.True(goDecision.ShouldClick);
        Assert.Equal(250, goDecision.LocalX);
        Assert.Equal(150, goDecision.LocalY);

        // Zero click_first in watch_and_click_change normalizes to null!
        var act = new DesktopAction { Type = "watch_and_click_change", ClickFirstX = 0, ClickFirstY = 0 };
        ResponsesClient.NormalizeActionFields(act);
        Assert.Null(act.ClickFirstX);
        Assert.Null(act.ClickFirstY);
    }

    // ─── P2: Deterministic Browser Tabs Engine (Kanal D + Daha 17 Keep-Only, STT Fuzzy, Zero Destruction) ───

    [Fact]
    public void V140_BrowserTabsEngine_KanalDAndDaha17KeepOnly_SttFuzzyMatch_And_ZeroBlindDestruction()
    {
        var openTabs = new List<BrowserTabInfo>
        {
            new(1, "Daha 17 - YouTube", true, 0, 0, 220, 34, 200, 17),
            new(2, "Kanal D - Daha 17 31. Bölüm İzle", false, 224, 0, 220, 34, 424, 17),
            new(3, "Human Benchmark - Aim Trainer", false, 448, 0, 220, 34, 648, 17),
            new(4, "GitHub - cenkbarut/CB-Desktop-Agent", false, 672, 0, 220, 34, 872, 17),
            new(5, "Yeni Sekme", false, 896, 0, 220, 34, 1096, 17),
            new(6, "ChatGPT", false, 1120, 0, 220, 34, 1320, 17)
        };

        // 1. Exact live test case with STT typo "kanalda" for "Kanal D" + spoken "daha 17, 31. bölüm"!
        var plan = UiAutomationEngine.PlanKeepOnlyTabs(openTabs, new[] { "daha 17, 31. bölüm", "kanalda" });
        Assert.True(plan.SafeToExecute, plan.Reason);
        Assert.Equal(2, plan.TabsToKeep.Count);
        Assert.Contains(plan.TabsToKeep, t => t.Title.Contains("Daha 17 - YouTube"));
        Assert.Contains(plan.TabsToKeep, t => t.Title.Contains("Kanal D"));

        // Must close ONLY the 4 unwanted tabs strictly right-to-left (descending CenterX)!
        Assert.Equal(4, plan.TabsToCloseRightToLeft.Count);
        Assert.DoesNotContain(plan.TabsToCloseRightToLeft, t => t.Title.Contains("Kanal D"));
        Assert.DoesNotContain(plan.TabsToCloseRightToLeft, t => t.Title.Contains("Daha 17"));
        for (int i = 1; i < plan.TabsToCloseRightToLeft.Count; i++)
            Assert.True(plan.TabsToCloseRightToLeft[i].CenterX < plan.TabsToCloseRightToLeft[i - 1].CenterX,
                "Tabs must close right-to-left so tab bar indices never shift.");

        // 2. SAFETY GUARANTEE: if ANY requested keep tab is missing, abort with ZERO tabs closed!
        var missingPlan = UiAutomationEngine.PlanKeepOnlyTabs(openTabs, new[] { "Daha 17", "Olmayan Sekme XYZ" });
        Assert.False(missingPlan.SafeToExecute);
        Assert.Empty(missingPlan.TabsToCloseRightToLeft);
        Assert.Contains("Olmayan Sekme XYZ", missingPlan.UnmatchedQueries);
        Assert.Contains("0 tabs closed", missingPlan.Reason);

        // 3. Multi-keep guard MUST block "Diğer sekmeleri kapat" / "Close other tabs"!
        Assert.True(ComputerUseEngine.ShouldBlockCloseOtherTabsForMultiKeep(
            "Diğer sekmeleri kapat",
            "Şimdi daha 17, 31. bölüm, son bölüm hariç bütün sekmeleri kanalda hariç hepsini kapatın."));
        Assert.True(ComputerUseEngine.ShouldBlockCloseOtherTabsForMultiKeep(
            "Close other tabs",
            "Kanal D ve Daha 17 hariç diğer tüm sekmeleri kapat"));
        // Single-keep tab ("sadece ChatGPT hariç hepsini kapat") is allowed
        Assert.False(ComputerUseEngine.ShouldBlockCloseOtherTabsForMultiKeep(
            "Diğer sekmeleri kapat",
            "ChatGPT sekmesi hariç bütün sekmeleri kapat."));

        // 4. Schema & SafetyPolicy checks for browser_tabs and middle_click
        var snap = new ScreenSnapshot { Width = 1280, Height = 800 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escR = null, note = null;
        (int, int, int, int)? crop = null;
        (int, int, int, int, int, int, int?, int?)? temp = null;

        var tabCall = JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_bt1",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"browser_tabs\",\"mode\":\"keep_only\",\"keep_tabs\":[\"Daha 17\",\"Kanal D\"]},{\"type\":\"middle_click\",\"x\":550,\"y\":20}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(tabCall, snap, actions, callIds, mems,
            ref done, ref esc, ref escR, ref crop, ref note, 12, ref temp);
        Assert.Equal(2, actions.Count);
        Assert.Equal("browser_tabs", actions[0].Type);
        Assert.Equal("keep_only", actions[0].Mode);
        Assert.Equal(new[] { "Daha 17", "Kanal D" }, actions[0].KeepTabs);
        Assert.True(ResponsesClient.ValidAction(actions[0]));
        Assert.Equal("middle_click", actions[1].Type);
        Assert.True(ResponsesClient.ValidAction(actions[1]));

        // SafetyPolicy: browser_tabs(keep_only) is SafeAuto when user asked to close tabs, BLOCKED when unrelated!
        var policy = new ActionSafetyPolicy();
        Assert.Equal(ActionRiskLevel.SafeAuto, policy.EvaluateAction(actions[0], "Brave", "Kanal D ve Daha 17 hariç hepsini kapat", "brave").Risk);
        Assert.Equal(ActionRiskLevel.Blocked, policy.EvaluateAction(actions[0], "Brave", "Aim trainer testini oyna", "brave").Risk);
    }

    // ─── P1: Strict Goal Lock, Browser Tab-Strip Guard & Proactive OS Obstacle Clearing ───

    [Fact]
    public void V140_GoalLockAndObstacleClearing_BlocksOffTaskTabClicks_DetectsShellFlyouts_AndPreservesSafety()
    {
        // 1. Accidental browser tab-strip click blocked during single-page task (e.g., Aim Trainer / Sequence Memory)
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 0, screenY: 0, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "Starta basıp yanan kareleri hızlıca seç", targetName: null));
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 230, screenY: 22, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "Aim trainer hedefini hızlıca bitir", targetName: null));

        // 2. Legitimate clicks inside page content, top-right window controls, OR explicit tab tasks are NEVER blocked!
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 950, screenY: 500, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "Aim trainer hedefini hızlıca bitir", targetName: null));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 1895, screenY: 16, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "Aim trainer hedefini hızlıca bitir", targetName: null));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 230, screenY: 22, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "YouTube sekmesine geçer misin?", targetName: "Daha 17 - YouTube"));

        // 3. Blocking Windows shell flyouts (Calendar / Notification Center / Start Menu) detected accurately
        Assert.True(AgentOrchestrator.IsBlockingWindowsShellFlyout("ShellExperienceHost", "Windows Kabuk deneyimi sistemi"));
        Assert.True(AgentOrchestrator.IsBlockingWindowsShellFlyout("StartMenuExperienceHost", "Başlat"));
        Assert.False(AgentOrchestrator.IsBlockingWindowsShellFlyout("brave", "Human Benchmark - Brave"));

        // 4. Obstacle dismissal permitted while 3rd-party send/payment/security remain strictly confirmation-gated!
        var policy = new ActionSafetyPolicy();
        var dismissFlyout = policy.EvaluateAction(
            new DesktopAction { Type = "close_window", Description = "Kapat engel bildirim/takvim flyout" },
            activeWindowTitle: "Windows Kabuk deneyimi sistemi",
            userTaskContext: "Sequence memory testini yap",
            activeProcessName: "ShellExperienceHost");
        Assert.Equal(ActionRiskLevel.SafeAuto, dismissFlyout.Risk);

        var gmailSend = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Gönder" },
            activeWindowTitle: "Gelen Kutusu - Gmail - Brave",
            userTaskContext: "Bu maili gönder",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, gmailSend.Risk);

        var cardPay = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Ödemeyi Onayla" },
            activeWindowTitle: "Checkout - Brave",
            userTaskContext: "Siparişi onayla",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, cardPay.Risk);
    }

    // ─── P5: Memory Recipe Poisoning Isolation, Double-Compaction Fix & session.json Prefix Fix ───

    [Fact]
    public void V140_MemoryAndCompaction_BlocksLegacyPixelRecipes_PreventsDoubleCompaction_AndFixesSessionNesting()
    {
        using var mem = new MemoryStore(_dir.FullName);

        // Seed 1 genuine user preference AND 1 legacy poisoned pixel-click Aim Trainer recipe
        mem.UpsertMemory(new MemoryEntry
        {
            Category = "preference",
            Topic = "Rapor Dili",
            Keywords = "rapor,türkçe,aim,test",
            Content = "Kullanıcı raporların Türkçe ve kısa olmasını tercih eder.",
            Source = "voice_user",
            Importance = 5
        });
        mem.UpsertMemory(new MemoryEntry
        {
            Category = "recipe",
            Topic = "Tamam, aynı şekilde bu aim trainer'ı da hızlıca yapar mısın?",
            Keywords = "aim,trainer,hızlıca,yap",
            Content = "Verified workflow (re-verify UI before replay): [S1/VisualComputerUse] OK: click at (948,498). -> [S2] click at (792,442).",
            Source = "agent_verified",
            Importance = 3
        });

        var relevant = mem.SearchRelevant("aim trainer hızlıca yap");
        Assert.DoesNotContain(relevant, m => m.Category == "recipe");
        Assert.Contains(relevant, m => m.Topic == "Rapor Dili");

        var snippet = mem.BuildCompactContextSnippet("aim trainer hızlıca yap");
        Assert.DoesNotContain("click at (948,498)", snippet);
        Assert.Contains("Türkçe", snippet);

        // 2. Double-Compaction Bug Fix: when step 8 compacts via >=18k tokens (stepsSinceCompaction resets to 0),
        //    step 9 (stepsSinceCompaction == 1) MUST NOT immediately compact again!
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(step: 8, stepsSinceCompaction: 7, compactEvery: 8, lastTurnInputTokens: 19_957, hasPrevResponseId: true));
        Assert.False(AgentOrchestrator.ShouldCompactResponseChain(step: 9, stepsSinceCompaction: 1, compactEvery: 8, lastTurnInputTokens: 5_517, hasPrevResponseId: true));
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(step: 16, stepsSinceCompaction: 8, compactEvery: 8, lastTurnInputTokens: 9_000, hasPrevResponseId: true));

        // 3. session.json Recursive "[Compacted summary]:" Nesting Fix: 60 turns -> NEVER more than 1 prefix!
        var turns = new List<string>();
        for (int i = 1; i <= 60; i++)
        {
            turns.Add($"user: Mesaj {i}");
            if (turns.Count > 20)
                turns = MemoryStore.CompactSessionTurns(turns);
        }
        var summaryTurn = turns[0];
        Assert.StartsWith("[Compacted summary]: ", summaryTurn);
        int occurrences = System.Text.RegularExpressions.Regex.Matches(summaryTurn, @"\[Compacted summary\]:").Count;
        Assert.Equal(1, occurrences);
    }

    // ─── P4 + Anti-Hallucination: Step 1 Medium Reasoning & Verification Guard After Hard Error ───

    [Fact]
    public async Task V140_Orchestrator_KeepsStep1MediumInTurbo_And_BlocksHallucinatedCompletionAfterHardError()
    {
        // Pure unit check on reasoning effort override
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 1, turboMode: true, consecutiveNoEffect: 0));
        Assert.Equal("low", AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 2, turboMode: true, consecutiveNoEffect: 0));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 2, turboMode: true, consecutiveNoEffect: 1));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(step: 2, turboMode: false, consecutiveNoEffect: 0));

        // End-to-end silent orchestrator test
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 5 };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var fast = new LocalFastPathExecutor();
        using var screen = new ScreenCaptureEngine(settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        using var monitor = new UserTakeoverMonitor();
        var safety = new ActionSafetyPolicy();
        var responses = new ResponsesClient(http, settings, secrets, budget);
        using var agent = new AgentOrchestrator(settings, secrets, screen, new(settings), input, uia, monitor,
            new(settings, input, uia, screen, safety, new(), monitor), new(http, settings, secrets, budget),
            new(settings, secrets, budget), decisions, responses, new(settings, fast, decisions, memory),
            fast, memory, budget, safety, new());

        static string SseCall(string id, string fnName, object args)
        {
            var evt = new
            {
                type = "response.completed",
                response = new
                {
                    id,
                    output = new object[]
                    {
                        new { type = "function_call", call_id = $"c_{id}", name = fnName, arguments = JsonSerializer.Serialize(args) }
                    }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        var missingFile = Path.Combine(_dir.FullName, "does_not_exist.txt");
        var realFile = Path.Combine(_dir.FullName, "recovered.txt");
        await File.WriteAllTextAsync(realFile, "Gerçek doğrulanan içerik");

        var seenEfforts = new List<string>();
        string? turn3Prompt = null;
        int turn = 0;
        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            seenEfforts.Add(body["reasoning"]?["effort"]?.GetValue<string>() ?? "");
            turn++;
            if (turn == 1)
            {
                // Turn 1 fails with hard File Not Found error!
                return Task.FromResult(SseCall("h1", "execute_desktop_actions", new
                {
                    actions = new object[] { new { type = "read_text_file", app_or_path = missingFile } }
                }));
            }
            if (turn == 2)
            {
                // Turn 2 hallucinates mark_task_complete despite Turn 1 failing!
                return Task.FromResult(SseCall("h2", "mark_task_complete", new { summary = "Dosyayı okudum!" }));
            }
            if (turn == 3)
            {
                turn3Prompt = body["input"]!.AsArray().Last()!["content"]![0]!["text"]!.GetValue<string>();
                // Turn 3 recovers properly by reading the real file
                return Task.FromResult(SseCall("h3", "execute_desktop_actions", new
                {
                    actions = new object[] { new { type = "read_text_file", app_or_path = realFile } }
                }));
            }
            return Task.FromResult(SseCall("h4", "mark_task_complete", new { summary = "Gerçek dosya okundu ve doğrulandı." }));
        };

        var res = await agent.SubmitCommandAsync("Dosyayı hızlıca oku ve bitir");
        Assert.True(res.Succeeded, res.StatusSummary);
        Assert.Equal("Gerçek dosya okundu ve doğrulandı.", res.StatusSummary);
        Assert.Equal("medium", seenEfforts[0]); // Step 1 MUST stay medium even with "hızlıca"!
        Assert.NotNull(turn3Prompt);
        Assert.Contains("VERIFICATION_GUARD", turn3Prompt!); // Hallucinated completion was caught & blocked!
        Assert.Equal(4, turn);
    }

    // ─── P6: Mid-Task Low-Conf ReplaceNewTask Guard, Failure Critique Filtering & Natural Turkish $0 Fast-Path ───

    [Fact]
    public async Task V140_Routing_BlocksLowConfReplace_FiltersFailureCritiques_And_PreservesRealCommands()
    {
        // 1. Live Bug #5: "Bir sayfa indi." with Decisions conf=0.15 MUST NEVER kill an active task!
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.15, noiseProb: 0.10, lowerUtterance: "bir sayfa indi"));
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.42, noiseProb: 0.10, lowerUtterance: "bir şey oldu"));
        // High-confidence genuine replacement MUST still replace cleanly!
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.88, noiseProb: 0.02, lowerUtterance: "youtube'u aç"));
        Assert.Equal(MidTaskSpeechAction.ReplaceNewTask,
            AdaptiveModelRouter.ResolveMidTaskDecision("replace_new_task", conf: 0.25, noiseProb: 0.02, lowerUtterance: "bunu bırak"));

        // 2. Post-task failure critiques & cut-off vague utterances MUST route to chat_only (0 desktop clicks)!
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

        foreach (var critique in new[]
        {
            "Görev başarısız. Tarayıcı kapatmadı. Hatta yanlış tarayıcıyı kapatmadı.",
            "Başarısız.",
            "Neden kapattın Kanal D sekmesini? Yanlış yaptın.",
            "Neyi yanlış anlıyorsun?",
            "Ben bildiriyorum, bir şey yap."
        })
        {
            var r = await router.RouteAsync(critique, InputOrigin.Voice, null, 0, "t-crit");
            Assert.False(r.AllowDesktopActions, $"Critique/vague speech must NOT start desktop actions: {critique}");
        }
        Assert.Equal(0, decisionCalls);

        // Critique followed by an explicit positive imperative STILL executes desktop actions!
        var retryCmd = await router.RouteAsync("Tarayıcı kapatmadı, şimdi tekrar kapat", InputOrigin.Voice, null, 0, "t-retry");
        Assert.True(retryCmd.AllowDesktopActions);
    }

    [Theory]
    [InlineData("Bir geri gel bakayım.", "Alt+Left")]
    [InlineData("Geri gelir misin?", "Alt+Left")]
    [InlineData("Bi geri dön.", "Alt+Left")]
    [InlineData("Bir sayfa yenile.", "F5")]
    [InlineData("Sayfayı bir yeniler misin?", "F5")]
    [InlineData("Bir tane yeni sekme açar mısın?", "Ctrl+T")]
    [InlineData("Bi yeni sekme aç.", "Ctrl+T")]
    [InlineData("Kapattığım sekmeyi geri aç.", "Ctrl+Shift+T")]
    [InlineData("Sonraki sekmeye geçer misin?", "Ctrl+Tab")]
    [InlineData("Önceki sekmeye geç.", "Ctrl+Shift+Tab")]
    [InlineData("Bu sekmeyi kapatır mısın?", "Ctrl+W")]
    public void V140_NaturalPoliteTurkishCommands_HitZeroCostLocalFastPath(string command, string expectedKeys)
    {
        var match = new LocalFastPathExecutor().TryMatch(command);
        Assert.True(match.Matched, $"Expected <5ms $0 local fast-path match for: {command}");
        var act = Assert.Single(match.Actions);
        Assert.Equal("hotkey", act.Type);
        Assert.Equal(expectedKeys, string.Join("+", act.Keys ?? []));
    }

    [Theory]
    [InlineData("Yeni sekme açık mı?")]
    [InlineData("Kanal D hariç bütün sekmeleri kapat.")]
    [InlineData("Sayfayı kapatma.")]
    public void V140_QuestionsNegationsAndMultiTabExclusions_NeverFalseMatchFastPath(string command)
    {
        var match = new LocalFastPathExecutor().TryMatch(command);
        Assert.False(match.Matched, $"Should NOT fast-path match: {command}");
    }

    [Fact]
    public void V140_EdgeCases_ShortTabQueryWholeWord_AdjacentAimSpawn_And_EnglishFailureCritique()
    {
        // 1. Short 1-2 char query "X" matches "X / Home" but NEVER false-matches "Excel" or "Firefox"!
        Assert.True(UiAutomationEngine.DoesBrowserTabMatchQuery("Home / X", "X"));
        Assert.False(UiAutomationEngine.DoesBrowserTabMatchQuery("Excel - Budget.xlsx", "X"));
        Assert.False(UiAutomationEngine.DoesBrowserTabMatchQuery("Mozilla Firefox", "X"));

        // 2. Adjacent Aim Trainer spawn (68px from previous target!) hits cleanly on first try!
        var bg = Color.FromArgb(43, 135, 209);
        using var prev = new Bitmap(500, 360, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(prev))
        {
            g.Clear(bg);
            g.FillEllipse(Brushes.White, 200 - 30, 180 - 30, 60, 60); // Target #1 at (200,180)
        }
        using var next = new Bitmap(500, 360, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(next))
        {
            g.Clear(bg);
            g.FillEllipse(Brushes.White, 268 - 30, 180 - 30, 60, 60); // Target #2 just 68px away at (268,180)!
        }
        var adjDecision = ComputerUseEngine.EvaluateReflexFrame(prev, next, fixedCenterMode: false, 200, 180, clicksDone: 1, elapsedSinceLastClickMs: 16);
        Assert.True(adjDecision.ShouldClick);
        Assert.InRange(adjDecision.LocalX, 256, 280);
        Assert.InRange(adjDecision.LocalY, 168, 192);

        // 3. English failure critique does NOT launch new desktop actions!
        Assert.True(AdaptiveModelRouter.IsConversationalCommentary("Task failed, you didn't close the browser."));
        Assert.True(AdaptiveModelRouter.IsConversationalCommentary("That was wrong."));
    }

    [Fact]
    public async Task V140_LoopEscape_BlocksRepeatingFailedMethodWithBlacklist_And_PivotsToSuccess()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 5 };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        using var budget = new CostBudgetTracker(settings, _dir.FullName);
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var fast = new LocalFastPathExecutor();
        using var screen = new ScreenCaptureEngine(settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        using var monitor = new UserTakeoverMonitor();
        var safety = new ActionSafetyPolicy();
        var responses = new ResponsesClient(http, settings, secrets, budget);
        using var agent = new AgentOrchestrator(settings, secrets, screen, new(settings), input, uia, monitor,
            new(settings, input, uia, screen, safety, new(), monitor), new(http, settings, secrets, budget),
            new(settings, secrets, budget), decisions, responses, new(settings, fast, decisions, memory),
            fast, memory, budget, safety, new());

        static string SseCall(string id, string fnName, object args)
        {
            var evt = new
            {
                type = "response.completed",
                response = new
                {
                    id,
                    output = new object[]
                    {
                        new { type = "function_call", call_id = $"c_{id}", name = fnName, arguments = JsonSerializer.Serialize(args) }
                    }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        var missingPath = Path.Combine(_dir.FullName, "missing_report.txt");
        var validPath = Path.Combine(_dir.FullName, "actual_report.txt");
        await File.WriteAllTextAsync(validPath, "Final report OK");

        int turn = 0;
        string? turn3Text = null;
        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            turn++;
            if (turn == 1 || turn == 2)
            {
                // Model stubbornly tries the EXACT same failing read_text_file twice!
                return Task.FromResult(SseCall($"lp{turn}", "execute_desktop_actions", new
                {
                    actions = new object[] { new { type = "read_text_file", app_or_path = missingPath } }
                }));
            }
            if (turn == 3)
            {
                turn3Text = body["input"]!.AsArray().Last()!["content"]![0]!["text"]!.GetValue<string>();
                // After REPEAT_BLOCKED + ALREADY_FAILED_METHODS guidance, pivots to list_directory + actual file!
                return Task.FromResult(SseCall("lp3", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "list_directory", app_or_path = _dir.FullName },
                        new { type = "read_text_file", app_or_path = validPath }
                    }
                }));
            }
            return Task.FromResult(SseCall("lp4", "mark_task_complete", new { summary = "Alternatif yolla doğru rapor bulundu ve okundu." }));
        };

        var result = await agent.SubmitCommandAsync("Rapor dosyasını oku");
        Assert.True(result.Succeeded, result.StatusSummary);
        Assert.NotNull(turn3Text);
        Assert.Contains("REPEAT_BLOCKED", turn3Text!);
        Assert.Contains("read_text_file", turn3Text!);
        Assert.Equal(4, turn);
    }
}
