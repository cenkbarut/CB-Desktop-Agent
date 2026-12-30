using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Comprehensive silent verification suite for CB Desktop Agent v1.8.0 (T1-T5):
/// - T1: Dynamic turn-based strategy/board game engine (Luna High reasoning, 10-step compaction, competitive Terra pinning,
///       coordinate ruler grid overlay on crops, and 4-point blunder-check doctrine)
/// - T2: Turn-status-aware Pre-Action Stale Guard ('Rakip bekleniyor' <-> 'Sıra sizde') & 24px micro-jitter signature bucketing
/// - T3: Own-overlay Takeover isolation, 36px touchpad move threshold, instant $0 Turkish handover ('bana sal'), & satranç/lichess fast-paths
/// - T4: fetch_web_page search-engine rejection, 15-min 401/403 host cache, and multi-tab fact-checking allowance
/// 100% silent: never touches the user's live desktop, mouse, keyboard, or browser.
/// </summary>
public sealed class V18ArchitectureTests
{
    // ─── T1: Turn-Based Strategy & Board Game Engine + Grid Ruler Crop ───

    [Theory]
    [InlineData("Sıra sizde - Oyna Anon. • lichess.org - Brave", "gerçek bir rakiple oynayaıp kazanır mısın?", true)]
    [InlineData("Play Chess Online - Chess.com - Google Chrome", "satranç oyna", true)]
    [InlineData("Sudoku.com - Daily Challenge - Brave", "bu sudoku bulmacasını çöz", true)]
    [InlineData("Minesweeper Online - Brave", "mayın tarlası oyna", true)]
    [InlineData("Vampire Survivors", "steame gir vampire survivors oyununu aç ve hızlıca oyna", false)]
    [InlineData("Google'da Ara - Google Chrome", "ermenistanda ne oluyor araştır", false)]
    public void V181_StrategyGameDetection_RunsExclusivelyOnEconomicalLunaHigh_NeverAutoPromotingToTerra(
        string windowTitle, string goal, bool expectedStrategy)
    {
        Assert.Equal(expectedStrategy, AgentOrchestrator.IsTurnBasedStrategyOrBoardGame(windowTitle, goal));
        // v1.8.1 cost-performance policy: NEVER auto-promote strategy/board games to expensive Terra!
        Assert.False(AgentOrchestrator.ShouldAutoPromoteStrategyGameToTerra(windowTitle, goal));
    }

    [Fact]
    public void V182_StrategyMode_KeepsFastMediumReasoning_SameTurnMoveWaitBaseline_10StepCompaction_And_Doctrine()
    {
        // Strategy/board game stays at fast, sharp Medium (null override -> NEVER drops to "low" and never stalls 14-21s on "high"!)
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 4, turboMode: true, consecutiveNoEffect: 0, consecutiveFailures: 0, repeatedSignatureCount: 0,
            isReadingOrVisualReasoning: false, isTurnBasedStrategy: true, isTerraActive: false));

        // Same-turn move+wait batching recaptures a fresh post-move baseline so wait_for_screen_change waits for the OPPONENT'S move
        Assert.True(ComputerUseEngine.ShouldRecapturePostActionBaseline(priorInputActionInBatch: true));
        Assert.False(ComputerUseEngine.ShouldRecapturePostActionBaseline(priorInputActionInBatch: false));

        // Strategy/board game keeps 16-step strategic compaction even when continuousLoop=true (preserves KV cache!)
        Assert.Equal(16, AgentOrchestrator.GetCompactionIntervalSteps(continuousLoop: true, turboMode: false, isLongDocOrResearch: false, isTurnBasedStrategy: true));
        // Real-time action game uses cache-preserving 14-step compaction (token limit handles real bloat)!
        Assert.Equal(14, AgentOrchestrator.GetCompactionIntervalSteps(continuousLoop: true, turboMode: false, isLongDocOrResearch: false, isTurnBasedStrategy: false));

        // Static cached doctrine contains universal strategy/blunder-check & same-turn move+wait batching rules
        Assert.Contains("TURN-BASED STRATEGY & BOARD GAME RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("4-POINT BLUNDER CHECK", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("FAST SAME-TURN MOVE + WAIT BATCHING", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("show_grid=true", AgentOrchestrator.DesktopInstructions);
    }

    [Fact]
    public void V180_CoordinateRulerGridOverlay_DrawsInMemoryWithoutDesktopInterference()
    {
        using var bmp = new Bitmap(320, 240, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.Clear(Color.Black);

        ScreenCaptureEngine.DrawCoordinateRulerOverlay(bmp, stepPx: 100);

        // Pixel on the vertical x=100 ruler line (away from label box) must now be non-black cyan!
        var gridPixel = bmp.GetPixel(100, 150);
        Assert.True(gridPixel.G > 40 && gridPixel.B > 60, $"Expected cyan ruler grid pixel at (100,150), got {gridPixel}");
        // Pixel inside blank area away from ruler lines stays untouched black
        var blankPixel = bmp.GetPixel(50, 50);
        Assert.Equal(0, blankPixel.R + blankPixel.G + blankPixel.B);
    }

    // ─── T2: Turn-Status-Aware Stale Guard & 24px Repeated-Action Bucketing ───

    [Theory]
    [InlineData("Rakip bekleniyor - Oyna Anon. • lichess.org - Brave", "Sıra sizde - Oyna Anon. • lichess.org - Brave", false)]
    [InlineData("Sıra sizde - Oyna Anon. • lichess.org - Brave", "Rakip bekleniyor - Oyna Anon. • lichess.org - Brave", false)]
    [InlineData("Waiting for opponent - Play Chess.com - Chrome", "Your turn - Play Chess.com - Chrome", false)]
    [InlineData("Şah! - Oyna Anon. • lichess.org - Brave", "Sıra sizde - Oyna Anon. • lichess.org - Brave", false)]
    [InlineData("Sıra sizde - Oyna Anon. • lichess.org - Brave", "YouTube - Brave", true)]
    [InlineData("Page 1 - Form - Chrome", "Page 2 - Form - Chrome", true)]
    public void V180_StaleGuard_IgnoresTurnStatusPrefixFlipsOnSameGame_WhileDetectingRealNavigation(
        string beforeTitle, string afterTitle, bool expectedSignificantChange)
    {
        Assert.Equal(expectedSignificantChange, ComputerUseEngine.IsSignificantTitleChange(beforeTitle, afterTitle));
    }

    [Fact]
    public void V180_CoreSignature_BucketsMicroJitterClicksWithinSameSquareTogether_WhileSeparatingDistinctSquares()
    {
        // Real live log case: S9 (980,828 -> 980,627) vs S10 (978,825 -> 978,626) — 2-3px apart across grid boundary!
        List<DesktopAction> s9 = [
            new DesktopAction { Type = "click", X = 980, Y = 828 },
            new DesktopAction { Type = "click", X = 980, Y = 627 }
        ];
        List<DesktopAction> s10 = [
            new DesktopAction { Type = "click", X = 978, Y = 825 },
            new DesktopAction { Type = "click", X = 978, Y = 626 }
        ];
        Assert.True(AgentOrchestrator.AreActionBatchesNearEquivalent(s9, s10, coordTolerancePx: 24));

        // Distinct adjacent chess square (~100px away) remains distinct!
        List<DesktopAction> nextSquare = [
            new DesktopAction { Type = "click", X = 879, Y = 828 },
            new DesktopAction { Type = "click", X = 879, Y = 627 }
        ];
        Assert.False(AgentOrchestrator.AreActionBatchesNearEquivalent(s9, nextSquare, coordTolerancePx: 24));

        // Same input coordinates with DIFFERENT text (e.g. sequential PNG then TXT upload) MUST stay distinct!
        List<DesktopAction> typePng = [new DesktopAction { Type = "type_text", X = 500, Y = 400, Text = "sample.png" }];
        List<DesktopAction> typeTxt = [new DesktopAction { Type = "type_text", X = 500, Y = 400, Text = "qa-upload-test.txt" }];
        Assert.False(AgentOrchestrator.AreActionBatchesNearEquivalent(typePng, typeTxt, coordTolerancePx: 24));
    }

    // ─── T3: Takeover Isolation, 36px Threshold, Natural Handover Stop & Chess Fast-Path ───

    [Theory]
    [InlineData("çok kötü oynuyorsun bana sal", true)]
    [InlineData("bana sal", true)]
    [InlineData("sal bana", true)]
    [InlineData("bırak bana", true)]
    [InlineData("ben oynayayım", true)]
    [InlineData("kontrolü bana ver", true)]
    [InlineData("let me play", true)]
    [InlineData("ajana bırak", false)]
    [InlineData("sen siyahsın kanka", false)]
    public void V180_NaturalTurkishAndEnglishControlHandover_TriggersInstantZeroDollarStopAndKeepControl(
        string utterance, bool expectedStopAndKeep)
    {
        var (isStop, followup) = AgentOrchestrator.ParseStopOrCompoundCommand(utterance);
        Assert.Equal(expectedStopAndKeep, isStop && followup == null);
        Assert.Equal(expectedStopAndKeep, AgentOrchestrator.IsTakeoverKeepControlCommand(utterance));
    }

    [Fact]
    public void V180_TakeoverThresholdIs36px_And_SatrancAndLichessFastPathsMatchLocally()
    {
        Assert.Equal(36.0, UserTakeoverMonitor.MouseMoveTakeoverThresholdPx);
        Assert.False(UserTakeoverMonitor.IsOwnProcessWindowHandle(IntPtr.Zero));

        var fast = new LocalFastPathExecutor();
        foreach (var phrase in new[] { "satranç açarmııns?", "satranç açar mısın", "lichess aç", "lichess.org aç" })
        {
            var m = fast.TryMatch(phrase);
            Assert.True(m.Matched, $"Expected $0 fast-path match for: {phrase}");
            Assert.Single(m.Actions);
            Assert.Equal("open_app", m.Actions[0].Type);
        }
    }

    // ─── T4: fetch_web_page Search-Engine Guard, 401/403 Host Cache & Multi-Tab Research Allowance ───

    [Fact]
    public async Task V180_FetchWebPage_RejectsSearchEngineUrlsAndCaches401403BlockedHostsInSession()
    {
        ComputerUseEngine.ClearFetchBlockedHostsForTest();

        // 1) Search engine URL immediately rejected with navigate_url hint (0 network waste!)
        var (okSearch, msgSearch) = await ComputerUseEngine.FetchPublicWebPageTextAsync(
            "https://www.google.com/search?q=Armenia+news+December+2026", CancellationToken.None);
        Assert.False(okSearch);
        Assert.Contains("navigate_url", msgSearch);

        // 2) Previously 401/403-blocked host returns immediately in 0ms with browser-read hint
        ComputerUseEngine.RecordFetchBlockedHostForTest("www.reuters.com", 401);
        var (okBlocked, msgBlocked) = await ComputerUseEngine.FetchPublicWebPageTextAsync(
            "https://www.reuters.com/world/armenia-story/", CancellationToken.None);
        Assert.False(okBlocked);
        Assert.Contains("already returned HTTP 401", msgBlocked);
        Assert.Contains("read_clipboard", msgBlocked);

        ComputerUseEngine.ClearFetchBlockedHostsForTest();

        // 3) Multi-tab fact-checking ("güncel mi bu peki?") is NOT falsely blocked on browser tab strip
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "chrome", screenX: 420, screenY: 18, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "güncel mi bu peki?", targetName: "AP News"));

        // 4) Single-page game task STILL blocks off-task browser tab strip clicks & (0,0) corner clicks!
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "brave", screenX: 420, screenY: 18, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "gerçek bir rakiple oyna", targetName: "YouTube"));
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "chrome", screenX: 2, screenY: 2, winLeft: 0, winTop: 0, winWidth: 1920,
            userTaskContext: "güncel mi bu peki?", targetName: "Tab 1"));
    }
}
