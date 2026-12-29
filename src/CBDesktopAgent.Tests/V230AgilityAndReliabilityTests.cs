using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Text;
using System.Text.Json;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Forensic regression & benchmark tests directly reproducing every root cause uncovered in the
/// v2.2.0 live usage logs (Visual Memory imageX crash, Minesweeper crop scaling, Brotato 95.8s UIA
/// freeze + black screen, Chess 15s wait freeze & double-turn waste, Compaction thrashing, 3x
/// Anti-Stall report repetition, ChatGPT Enter-submit newline corruption, Overlay table formatting,
/// and response.incomplete self-healing).
/// </summary>
public sealed class V230AgilityAndReliabilityTests
{
    [Fact]
    public void VisualMemory_SafeMultiSpaceResolver_NeverThrowsImageXOnFullCoordsAfterRegionalCrop()
    {
        var input = new NativeInputEngine();
        var fullSnap = new ScreenSnapshot
        {
            Width = 1280,
            Height = 800,
            VirtualLeft = 0,
            VirtualTop = 0,
            VirtualWidth = 1920,
            VirtualHeight = 1200,
            IsRegionalCrop = false,
            ReferenceFullWidth = 1280,
            ReferenceFullHeight = 800
        };
        var cropSnap = new ScreenSnapshot
        {
            Width = 640,
            Height = 400,
            VirtualLeft = 0,
            VirtualTop = 0,
            VirtualWidth = 1920,
            VirtualHeight = 1200,
            IsRegionalCrop = true,
            CropOffsetX = 640,
            CropOffsetY = 300,
            ReferenceFullWidth = 1280,
            ReferenceFullHeight = 800
        };

        // Reproduces exact e962420bb9a7 Visual Memory crash: model passed full-image (950, 668) right after a 640x400 crop!
        var (sx, sy, space) = input.ResolveSafeImageToScreen(950, 668, cropSnap, fullSnap);
        Assert.Equal("full_image_fallback", space);
        // 950 / 1280 * 1920 = 1425, 668 / 800 * 1200 = 1002 (NOT raw 950, 668!)
        Assert.Equal(1425, sx);
        Assert.Equal(1002, sy);

        // Minesweeper regression: (720, 480) in 1280x800 space after a 500x400 crop must scale 1.5x to (1080, 720), NOT raw (720, 480)!
        var (mx, my, mSpace) = input.ResolveSafeImageToScreen(720, 480, cropSnap, fullSnap);
        Assert.Equal("full_image_fallback", mSpace);
        Assert.Equal(1080, mx);
        Assert.Equal(720, my);

        // Crop-local coordinates still map 1:1 inside crop offset!
        var (cx, cy, cSpace) = input.ResolveSafeImageToScreen(200, 150, cropSnap, fullSnap);
        Assert.Equal("crop", cSpace);
        Assert.Equal(840, cx);
        Assert.Equal(450, cy);

        // Wild out-of-bounds coordinates clamp cleanly instead of crashing the task
        var (wx, wy, wSpace) = input.ResolveSafeImageToScreen(5000, -50, cropSnap, fullSnap);
        Assert.Equal("clamped", wSpace);
        Assert.InRange(wx, 640, 1280);
        Assert.InRange(wy, 300, 700);
    }

    [Fact]
    public void UiaCircuitBreaker_BoundsStalledComCallsAndCoolsDownHungWindowToZeroMs()
    {
        UiAutomationEngine.ClearUiaCircuitBreakerForTest();
        var fakeHungHwnd = new IntPtr(0x0007BEEF);
        try
        {
            // Simulate a 30-second hung Steam/CEF UIA COM call -> MUST return within ~150ms budget, NEVER freeze 95s!
            var sw = Stopwatch.StartNew();
            bool ok = UiAutomationEngine.TryRunBoundedUia(fakeHungHwnd, timeoutMs: 120, () =>
            {
                Thread.Sleep(2000);
                return "never";
            }, out _);
            sw.Stop();

            Assert.False(ok);
            Assert.True(sw.ElapsedMilliseconds < 600, $"Bounded UIA took {sw.ElapsedMilliseconds}ms (expected <600ms)");
            Assert.True(UiAutomationEngine.IsUiaCoolingDown(fakeHungHwnd));

            // Subsequent calls on the same hung HWND must short-circuit in <5ms while cooling down!
            var sw2 = Stopwatch.StartNew();
            bool ok2 = UiAutomationEngine.TryRunBoundedUia(fakeHungHwnd, timeoutMs: 120, () => "should_not_run", out _);
            sw2.Stop();
            Assert.False(ok2);
            Assert.True(sw2.ElapsedMilliseconds < 25, $"Cooldown bypass took {sw2.ElapsedMilliseconds}ms");
        }
        finally
        {
            UiAutomationEngine.ClearUiaCircuitBreakerForTest();
        }
    }

    [Fact]
    public void ScreenCapture_DetectsNearlyBlackHardwareFramesAndDistinguishesNormalFrames()
    {
        using var blackBmp = new Bitmap(320, 200, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(blackBmp))
            g.Clear(Color.FromArgb(2, 2, 3));
        Assert.True(ScreenCaptureEngine.IsNearlyBlackBitmap(blackBmp));

        using var visibleBmp = new Bitmap(320, 200, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(visibleBmp))
        {
            g.Clear(Color.FromArgb(20, 24, 34));
            g.FillRectangle(Brushes.White, 40, 40, 120, 80);
        }
        Assert.False(ScreenCaptureEngine.IsNearlyBlackBitmap(visibleBmp));
    }

    [Fact]
    public void VisualMemory_ExtractDistinctDiffClusters_SeparatesDense5x5GridTilesCleanly()
    {
        // Simulate a 5x5 Visual Memory grid (e.g. Level 6-8) where 6 white tiles light up simultaneously
        using var baseBmp = new Bitmap(400, 400, PixelFormat.Format24bppRgb);
        using var litBmp = new Bitmap(400, 400, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(baseBmp)) g.Clear(Color.FromArgb(30, 80, 140));
        using (var g = Graphics.FromImage(litBmp))
        {
            g.Clear(Color.FromArgb(30, 80, 140));
            // 6 distinct tiles on a 5x5 grid (tile=52px, gap=12px -> center spacing 64px)
            var tiles = new[] { (0, 0), (1, 0), (3, 1), (2, 2), (4, 3), (1, 4) };
            foreach (var (col, row) in tiles)
                g.FillRectangle(Brushes.White, 36 + col * 64, 36 + row * 64, 52, 52);
        }

        var clusters = ScreenCaptureEngine.ExtractDistinctDiffClusters(baseBmp, litBmp, pixelDeltaThreshold: 26, sampleStep: 4, maxClusters: 12);
        Assert.Equal(6, clusters.Count);
    }

    [Fact]
    public void CompactionThrashingGuard_PreventsBackToBackStepResetsWhilePreservingEmergencyCeiling()
    {
        // Reproduces ade804f500da & 4135d94fded6: after a compaction reset (stepsSinceCompaction=1 or 2),
        // hitting 26,000 tokens from a web fetch MUST NOT immediately reset the cache again on the very next turn!
        Assert.False(AgentOrchestrator.ShouldCompactResponseChain(
            step: 5, stepsSinceCompaction: 1, compactEvery: 10, lastTurnInputTokens: 26_500, hasPrevResponseId: true, tokenLimit: 24_000));
        Assert.False(AgentOrchestrator.ShouldCompactResponseChain(
            step: 6, stepsSinceCompaction: 2, compactEvery: 10, lastTurnInputTokens: 29_000, hasPrevResponseId: true, tokenLimit: 24_000));

        // Once 3+ cached steps have elapsed, normal token compaction triggers cleanly
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(
            step: 7, stepsSinceCompaction: 3, compactEvery: 10, lastTurnInputTokens: 25_000, hasPrevResponseId: true, tokenLimit: 24_000));

        // Emergency ceiling (>=48k) always compacts immediately regardless of step count
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(
            step: 5, stepsSinceCompaction: 1, compactEvery: 10, lastTurnInputTokens: 49_000, hasPrevResponseId: true, tokenLimit: 24_000));
    }

    [Fact]
    public void AntiStallGuard_DoesNotRepeatStructuredResearchReportsContainingWordAlternatif()
    {
        // Exact real-world failure from 6d7dbfd30e20 ("raporu bidaha yazsana buraya detaylıca")!
        const string report = """
            ## Üç dizüstü bilgisayarın detaylı karşılaştırması

            | Özellik | Lenovo IdeaPad Slim 3 | ASUS Vivobook 15 | HP 255 G10 |
            |---|---|---|---|
            | İşlemci | Core i5-13420H | Core 5 120U | Ryzen 5 7530U |
            | Fiyat | 37.469 TL | 39.545 TL | 46.934 TL |

            ### Sonuç
            - Lenovo IdeaPad Slim 3 en uygun fiyatlı alternatif olarak öne çıkıyor.
            - ASUS Vivobook 15 daha büyük 15,6 inç ekran sunuyor.
            - HP 255 G10 fiyat farkını açıklayan ek avantaj göstermiyor.
            """;

        Assert.False(AgentOrchestrator.ShouldAutoContinueUnfinishedNarration(
            report, taskCompleted: false, executedStepsCount: 0, isLikelyPureChat: false));
        Assert.False(AgentOrchestrator.ShouldAutoContinueUnfinishedNarration(
            report, taskCompleted: false, executedStepsCount: 5, isLikelyPureChat: false));
    }

    [Fact]
    public void Router_RoutesDirectChatDisplayRequestsToChatInsteadOfDesktopTyping()
    {
        Assert.True(AdaptiveModelRouter.IsDirectChatDisplayRequest("raporu bidaha yazsana buraya detaylıca"));
        Assert.True(AdaptiveModelRouter.IsDirectChatDisplayRequest("söylesene buraya"));
        Assert.True(AdaptiveModelRouter.IsDirectChatDisplayRequest("Write the report here please"));

        // External desktop targets MUST still route to desktop automation!
        Assert.False(AdaptiveModelRouter.IsDirectChatDisplayRequest("şuanki imlece tuttuğum yere yapışyır raporunu"));
        Assert.False(AdaptiveModelRouter.IsDirectChatDisplayRequest("raporu Not Defterine buraya yaz"));
        Assert.False(AdaptiveModelRouter.IsDirectChatDisplayRequest("raporu ChatGPT'ye yaz"));
    }

    [Fact]
    public void ChatPromptApps_UseShiftEnterForMultilineNewlines_WhileEditorsKeepNormalEnter()
    {
        Assert.True(NativeInputEngine.ShouldUseShiftEnterForNewlines("chrome", "ChatGPT - Google Chrome"));
        Assert.True(NativeInputEngine.ShouldUseShiftEnterForNewlines("brave", "Claude - Brave"));
        Assert.True(NativeInputEngine.ShouldUseShiftEnterForNewlines("discord", "#general - Discord"));
        Assert.True(NativeInputEngine.ShouldUseShiftEnterForNewlines("telegram", "Telegram"));

        Assert.False(NativeInputEngine.ShouldUseShiftEnterForNewlines("notepad", "Adsız - Not Defteri"));
        Assert.False(NativeInputEngine.ShouldUseShiftEnterForNewlines("code", "Program.cs - Visual Studio Code"));
        Assert.False(NativeInputEngine.ShouldUseShiftEnterForNewlines("brave", "Google Dokümanlar - Brave"));
    }

    [Fact]
    public void TurnBasedOpponentWaitTitle_DetectedAcrossLanguages()
    {
        Assert.True(ComputerUseEngine.IsWaitingForOpponentWindowTitle("Rakip bekleniyor - Oyna Stockfish level 1 • lichess.org - Brave"));
        Assert.True(ComputerUseEngine.IsWaitingForOpponentWindowTitle("Waiting for opponent - Play Chess • lichess.org"));
        Assert.False(ComputerUseEngine.IsWaitingForOpponentWindowTitle("Sıra sizde - Oyna Stockfish level 1 • lichess.org - Brave"));
        Assert.False(ComputerUseEngine.IsWaitingForOpponentWindowTitle("Your turn - Chess.com"));
    }

    [Fact]
    public void ReasoningEffort_RespectsExplicitUserSpeedBoostOnStrategyBoardsWhileKeepingPeriodicCheckpoints()
    {
        // Without explicit speed boost -> strategy stays Medium (null)
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 2, turboMode: true, consecutiveNoEffect: 0, isTurnBasedStrategy: true, explicitUserSpeedBoost: false));

        // With explicit user live coaching ("biraz daha hızlı oynarmısın") -> fast "low" on follow-up moves, sharp Medium every 3rd step!
        Assert.Equal("low", AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 2, turboMode: true, consecutiveNoEffect: 0, isTurnBasedStrategy: true, explicitUserSpeedBoost: true));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 3, turboMode: true, consecutiveNoEffect: 0, isTurnBasedStrategy: true, explicitUserSpeedBoost: true));
        Assert.Null(AgentOrchestrator.ComputeStepReasoningEffortOverride(
            step: 4, turboMode: true, consecutiveNoEffect: 1, isTurnBasedStrategy: true, explicitUserSpeedBoost: true));
    }

    [Fact]
    public void WebPageExtractor_StripsCookieAndTrademarkBoilerplateWhilePreservingSpecs()
    {
        const string html = """
            <html><head><title>ASUS Vivobook 15 Tech Specs</title></head><body>
            <p>Consent for Optional Cookies</p>
            <p>By clicking Accept and Play Video you accept our Terms of Service and Privacy Policy.</p>
            <p>Processor: Intel Core 5 120U, 10 cores, 12 threads</p>
            <p>Memory: 16 GB DDR4, Storage: 512 GB NVMe SSD</p>
            <p>Ultrabook, Celeron, Celeron Inside, Core Inside, Intel, Intel Logo are trademarks of Intel Corporation.</p>
            <p>Unless otherwise stated, all performance claims are based on theoretical performance.</p>
            </body></html>
            """;

        var (title, body) = ComputerUseEngine.ExtractReadableTextFromHtml(html);
        Assert.Equal("ASUS Vivobook 15 Tech Specs", title);
        Assert.Contains("Intel Core 5 120U", body);
        Assert.Contains("512 GB NVMe SSD", body);
        Assert.DoesNotContain("Consent for Optional Cookies", body);
        Assert.DoesNotContain("trademarks of Intel Corporation", body);
        Assert.DoesNotContain("theoretical performance", body);
    }

    [Fact]
    public void ResponseTextFormatter_ConvertsMarkdownTablesAndHeadingsToCleanOverlayCards()
    {
        const string md = """
            ## Üç Dizüstü Bilgisayar Karşılaştırması

            | Özellik | Lenovo | ASUS |
            |---|---|---|
            | **İşlemci** | i5-13420H | Core 5 120U |
            | **Fiyat** | 37.469 TL | 39.545 TL |

            - En uygun seçenek: **Lenovo**
            - Kaynak: [Lenovo PSREF](https://psref.lenovo.com)
            """;

        var formatted = ResponseTextFormatter.FormatForCompactDisplay(md);
        Assert.Contains("▪ Üç Dizüstü Bilgisayar Karşılaştırması", formatted);
        Assert.Contains("• İşlemci:", formatted);
        Assert.Contains("- Lenovo: i5-13420H", formatted);
        Assert.Contains("- ASUS: Core 5 120U", formatted);
        Assert.Contains("• En uygun seçenek: Lenovo", formatted);
        Assert.Contains("Lenovo PSREF (https://psref.lenovo.com)", formatted);
        Assert.DoesNotContain("|---|---|", formatted);
        Assert.DoesNotContain("**", formatted);
    }

    private sealed class MockSseHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _call;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, Interlocked.Increment(ref _call));
    }

    private static HttpResponseMessage MakeSseResponse(string ssePayload)
        => new(HttpStatusCode.OK) { Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task Orchestrator_EndToEnd_SelfHealsResponseIncompleteAndNeverRepeatsStructuredReport()
    {
        var dir = Directory.CreateTempSubdirectory("CBV230E2E");
        try
        {
            int calls = 0;
            var handler = new MockSseHandler((_, n) =>
            {
                calls = n;
                if (n == 1)
                {
                    // Simulate exact v2.2.0 transient response.incomplete crash from bc541abc0db8!
                    var incompleteJson = JsonSerializer.Serialize(new
                    {
                        type = "response.incomplete",
                        response = new
                        {
                            id = "resp_inc_1",
                            status = "incomplete",
                            incomplete_details = new { reason = "max_output_tokens" },
                            usage = new { input_tokens = 1200, output_tokens = 40 }
                        }
                    });
                    return Task.FromResult(MakeSseResponse($"data: {incompleteJson}\n\n"));
                }

                // Retry #1 succeeds with a full structured comparison report containing the word "alternatif"
                const string report = "## Karşılaştırma\n\n| Model | Fiyat |\n|---|---|\n| Lenovo | 37.469 TL |\n| ASUS | 39.545 TL |\n\n- Lenovo en iyi alternatif.\n- ASUS geniş ekranlı.\n- HP daha pahalı.";
                var completedJson = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = "resp_ok_2",
                        status = "completed",
                        output = new object[]
                        {
                            new
                            {
                                type = "message",
                                content = new object[] { new { type = "output_text", text = report } }
                            }
                        },
                        usage = new { input_tokens = 1500, output_tokens = 120 }
                    }
                });
                return Task.FromResult(MakeSseResponse($"data: {completedJson}\n\n"));
            });

            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, ScreenTrackingEnabled = true, ComputerControlEnabled = true };
            var secrets = new DpapiSecretStore(dir.FullName);
            secrets.SaveApiKey("local-test-only");
            using var memory = new MemoryStore(dir.FullName);
            using var budget = new CostBudgetTracker(settings, dir.FullName);
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            var responses = new ResponsesClient(http, settings, secrets, budget);
            var transcribe = new TranscribeClient(http, settings, secrets, budget);
            using var realtime = new RealtimeClient(settings, secrets, budget);
            var fast = new LocalFastPathExecutor();
            var router = new AdaptiveModelRouter(settings, fast, decisions, memory);
            using var screen = new ScreenCaptureEngine(settings);
            var input = new NativeInputEngine();
            var uia = new UiAutomationEngine();
            var safety = new ActionSafetyPolicy();
            var elevation = new ElevationService();
            using var audio = new WasapiAudioEngine(settings);
            using var takeover = new UserTakeoverMonitor();
            var cu = new ComputerUseEngine(settings, input, uia, screen, safety, elevation, takeover);
            using var agent = new AgentOrchestrator(settings, secrets, screen, audio, input, uia, takeover, cu, transcribe, realtime, decisions, responses, router, fast, memory, budget, safety, new MetricsCollector());

            // 1. Direct chat display request ("raporu bidaha yazsana buraya detaylıca"):
            //    Routes cleanly to direct chat (not desktop loop!) and succeeds!
            var chatRes = await agent.SubmitCommandAsync("raporu bidaha yazsana buraya detaylıca", InputOrigin.Text);
            Assert.False(chatRes.RoutingRationale.Contains("routine desktop", StringComparison.OrdinalIgnoreCase));

            // Reset call counter and run a desktop task where call #1 hits response.incomplete and call #2 completes cleanly!
            calls = 0;
            var handler2 = new MockSseHandler((_, n) =>
            {
                calls = n;
                if (n == 1)
                {
                    var inc = JsonSerializer.Serialize(new
                    {
                        type = "response.incomplete",
                        response = new
                        {
                            id = "resp_inc_a",
                            status = "incomplete",
                            incomplete_details = new { reason = "max_output_tokens" },
                            usage = new { input_tokens = 1200, output_tokens = 40 }
                        }
                    });
                    return Task.FromResult(MakeSseResponse($"data: {inc}\n\n"));
                }

                const string report = "## Karşılaştırma\n\n| Model | Fiyat |\n|---|---|\n| Lenovo | 37.469 TL |\n| ASUS | 39.545 TL |\n\n- Lenovo en uygun alternatif.\n- ASUS 15,6 inç.\n- HP daha pahalı.";
                var ok = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = "resp_ok_b",
                        status = "completed",
                        output = new object[]
                        {
                            new
                            {
                                type = "message",
                                content = new object[] { new { type = "output_text", text = report } }
                            }
                        },
                        usage = new { input_tokens = 1500, output_tokens = 120 }
                    }
                });
                return Task.FromResult(MakeSseResponse($"data: {ok}\n\n"));
            });

            using var http2 = new HttpClient(handler2) { Timeout = TimeSpan.FromSeconds(10) };
            var responses2 = new ResponsesClient(http2, settings, secrets, budget);
            using var agent2 = new AgentOrchestrator(settings, secrets, screen, audio, input, uia, takeover, cu, transcribe, realtime, decisions, responses2, router, fast, memory, budget, safety, new MetricsCollector());

            var desktopRes = await agent2.SubmitCommandAsync("ekrandaki raporu kontrol et ve karşılaştır", InputOrigin.Text);
            Assert.True(desktopRes.Succeeded, desktopRes.StatusSummary);
            Assert.Equal(2, calls); // Call 1 = response.incomplete (self-healed!), Call 2 = complete structured report (ZERO Anti-Stall 3x repeat!)
            Assert.Contains("Lenovo", desktopRes.StatusSummary);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { dir.Delete(true); } catch { }
        }
    }
}
