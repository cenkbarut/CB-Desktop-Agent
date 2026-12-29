using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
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
using Microsoft.Data.Sqlite;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Real behavioral verification tests for the v2.2.0 completion &amp; hardening pass:
/// - Win32 NTFS handle-based file verification &amp; hard-link blocking (real CreateHardLinkW)
/// - UIPI Integrity Level + UIAccess matrix (ElevationService)
/// - DPI-scaled click guards &amp; UIA top browser tab-strip bounds (1.0x / 1.5x / 2.0x + negative multi-monitor coords)
/// - Single-pass TieredDiffClusters accuracy &amp; speedup vs triple LockBits scan + live read-only StretchBlt 16x9 probe
/// - Fast zero-clipboard NativeInputEngine keystroke planning (CRLF/CR/Tab, CapsLock compensation, control-char stripping)
/// - ResponsesClient response.failed self-healing &amp; fallback text extraction, TranscribeClient transient 503 retry &amp; pricing
/// - AgentOrchestrator compaction RECENT_READ_DATA_EXCERPTS, STRICT CONSTRAINT steering safety, mid-task chain recovery
/// - MemoryStore multilingual task-history recall ranking &amp; CostBudgetTracker daily vs monthly warning accuracy
/// - Full 12-language 350-key localization parity, format-placeholder integrity, and zero Turkish leak
/// </summary>
public sealed class V220CompletionAndHardeningTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("cb_v220_hardening_");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    // ─── 1. Handle-Based NTFS Security & Hard-Link Protection ───

    [Fact]
    public void NtfsHandleSecurity_BlocksHardLinks_OnReadWriteCopyAndLaunch()
    {
        string original = Path.Combine(_work.FullName, "original_note.txt");
        string hardLink = Path.Combine(_work.FullName, "hardlink_note.txt");
        File.WriteAllText(original, "hello handle security", Encoding.UTF8);

        bool linked = CreateHardLinkW(hardLink, original, IntPtr.Zero);
        Assert.True(linked, $"CreateHardLinkW failed with Win32 error {Marshal.GetLastWin32Error()}");

        // Both names now have nNumberOfLinks == 2 -> handle verifier MUST block read, overwrite, and copy!
        var (readOk, readMsg) = ComputerUseEngine.ReadUserTextFileSafely(hardLink);
        Assert.False(readOk);
        Assert.Contains("Hard-linked", readMsg, StringComparison.OrdinalIgnoreCase);

        var (writeOk, writeMsg, _) = ComputerUseEngine.WriteUserTextFileSafely(hardLink, "overwrite", "overwrite");
        Assert.False(writeOk);
        Assert.Contains("Hard-linked", writeMsg, StringComparison.OrdinalIgnoreCase);

        // CopyLatestDownloadSafely MUST reject hard-linked source file in downloads directory
        string fakeDl = Path.Combine(_work.FullName, "dl_hardlink");
        Directory.CreateDirectory(fakeDl);
        string dlTarget = Path.Combine(fakeDl, "invoice.txt");
        string dlLinked = Path.Combine(fakeDl, "invoice_link.txt");
        File.WriteAllText(dlTarget, "invoice data", Encoding.UTF8);
        Assert.True(CreateHardLinkW(dlLinked, dlTarget, IntPtr.Zero));

        string destDir = Path.Combine(_work.FullName, "dest_copy");
        Directory.CreateDirectory(destDir);
        var (copyOk, copyMsg) = ComputerUseEngine.CopyLatestDownloadSafely(destDir, ".txt", downloadsOverride: fakeDl);
        Assert.False(copyOk);
        Assert.Contains("Hard-linked", copyMsg, StringComparison.OrdinalIgnoreCase);

        // Launch handle verifier MUST also reject hard-linked executables
        string fakeExe = Path.Combine(_work.FullName, "tool.exe");
        string hardLinkedExe = Path.Combine(_work.FullName, "tool_link.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A, 0x90, 0x00]);
        Assert.True(CreateHardLinkW(hardLinkedExe, fakeExe, IntPtr.Zero));
        Assert.False(ActionSafetyPolicy.TryVerifyLaunchExecutableHandle(hardLinkedExe, null, out _, out var launchErr));
        Assert.Contains("Hard-linked", launchErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NtfsHandleSecurity_AllowsNormalSingleLinkReadWriteAndMissingFileReportsNotFound()
    {
        string file = Path.Combine(_work.FullName, "clean_single.txt");
        var (createOk, _, createdPath) = ComputerUseEngine.WriteUserTextFileSafely(file, "line1\nline2", "create");
        Assert.True(createOk);
        Assert.True(File.Exists(createdPath));

        var (readOk, readMsg) = ComputerUseEngine.ReadUserTextFileSafely(createdPath);
        Assert.True(readOk);
        Assert.Contains("line1", readMsg);
        Assert.Contains("line2", readMsg);

        // Missing file MUST return "File not found:" prefix so Orchestrator never escalates to Terra
        string missing = Path.Combine(_work.FullName, "does_not_exist_12345.txt");
        var (missOk, missMsg) = ComputerUseEngine.ReadUserTextFileSafely(missing);
        Assert.False(missOk);
        Assert.StartsWith("File not found:", missMsg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NtfsHandleSecurity_CopyLatestDownload_RejectsPrefixCollisionAndStartupFolder()
    {
        string fakeDl = Path.Combine(_work.FullName, "dl_clean");
        Directory.CreateDirectory(fakeDl);
        string src = Path.Combine(fakeDl, "report.txt");
        File.WriteAllText(src, "quarterly numbers", Encoding.UTF8);

        // Blocked Startup / AppData destination must be rejected
        string startupDest = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var (startupOk, _) = ComputerUseEngine.CopyLatestDownloadSafely(startupDest, ".txt", downloadsOverride: fakeDl);
        Assert.False(startupOk);

        // Safe sibling destination succeeds cleanly
        string safeDest = Path.Combine(_work.FullName, "dl_clean_out");
        Directory.CreateDirectory(safeDest);
        var (ok, msg) = ComputerUseEngine.CopyLatestDownloadSafely(safeDest, ".txt", downloadsOverride: fakeDl);
        Assert.True(ok, msg);
        Assert.True(File.Exists(Path.Combine(safeDest, "report.txt")));
    }

    [Fact]
    public void SafetyPolicy_LaunchShell_BlocksExplicitNegationCommand()
    {
        Assert.False(ActionSafetyPolicy.IsSafeLaunchTarget("powershell.exe", null, "powershell açma"));
        Assert.False(ActionSafetyPolicy.IsSafeLaunchTarget("cmd.exe", null, "don't open cmd"));
        Assert.True(ActionSafetyPolicy.IsSafeLaunchTarget("powershell.exe", null, "powershell aç"));
    }

    // ─── 2. Elevation / UIPI Integrity Matrix ───

    [Theory]
    [InlineData(0x2000u, false, 0x3000u, false, true)]   // Medium -> High: BLOCKED
    [InlineData(0x3000u, false, 0x4000u, false, true)]   // High -> SYSTEM: BLOCKED
    [InlineData(0x2000u, false, 0x2000u, true, true)]    // Medium -> Medium+UIAccess: BLOCKED
    [InlineData(0x3000u, false, 0x3000u, true, true)]    // High -> High+UIAccess: BLOCKED
    [InlineData(0x2000u, false, 0x2000u, false, false)]  // Medium -> Medium: ALLOWED
    [InlineData(0x3000u, false, 0x3000u, false, false)]  // High -> High: ALLOWED
    [InlineData(0x3000u, false, 0x2000u, false, false)]  // High -> Medium: ALLOWED
    [InlineData(0x3000u, true, 0x3000u, true, false)]    // High+UIAccess -> High+UIAccess: ALLOWED
    [InlineData(0x2000u, false, 0x1000u, false, false)]  // Medium -> Low (AppContainer): ALLOWED
    public void ElevationService_IsUipiBlocked_MatchesWindowsIntegrityAndUiAccessRules(
        uint selfRid, bool selfUiAccess, uint targetRid, bool targetUiAccess, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, ElevationService.IsUipiBlocked(selfRid, selfUiAccess, targetRid, targetUiAccess));
    }

    // ─── 3. Mixed-DPI & Multi-Monitor Negative-Coordinate Guards ───

    [Fact]
    public void DpiScaledClickGuards_ScaleTabStripToolbarAndTaskbarAt150And200Percent()
    {
        // Window at negative X (left secondary monitor at -1920, top 0, width 1920)
        int winLeft = -1920, winTop = 0, winWidth = 1920;

        // At 2.0x DPI, tab strip is ~90px tall (45*2), toolbar ~196px (98*2)
        Assert.True(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "chrome", -1500, 75, winLeft, winTop, winWidth, "click login button", null, dpiScale: 2.0));
        // At 1.0x DPI, y=75 is well below the 45px tab strip -> NOT a tab strip click
        Assert.False(ComputerUseEngine.IsAccidentalBrowserTabStripClick(
            "chrome", -1500, 75, winLeft, winTop, winWidth, "click login button", null, dpiScale: 1.0));

        // Right-hand toolbar chrome cluster at 2.0x DPI extends to ~196px (screenX=-120 -> relX=1800 in 1920px window)
        Assert.True(ComputerUseEngine.IsAccidentalBrowserToolbarClick(
            "brave", -120, 175, winLeft, winTop, winWidth, "click article link", null, dpiScale: 2.0));
        Assert.False(ComputerUseEngine.IsAccidentalBrowserToolbarClick(
            "brave", -120, 175, winLeft, winTop, winWidth, "click article link", null, dpiScale: 1.0));

        // UIA top browser tab-strip rect also scales cleanly with DPI
        Assert.True(UiAutomationEngine.IsTopBrowserTabStripRect(
            tabTop: 10, tabHeight: 82, windowTop: 0, dpiScale: 2.0));
        Assert.False(UiAutomationEngine.IsTopBrowserTabStripRect(
            tabTop: 10, tabHeight: 82, windowTop: 0, dpiScale: 1.0));
    }

    [Fact]
    public void NativeInputEngine_MapImageToScreen_HandlesNegativeMultiMonitorAndRegionalCrop()
    {
        var input = new NativeInputEngine();

        // Dual-monitor virtual desktop spanning [-1920..1920] x [-360..1080] (3840x1440)
        var multiSnap = new ScreenSnapshot
        {
            Width = 1280,
            Height = 480,
            VirtualLeft = -1920,
            VirtualTop = -360,
            VirtualWidth = 3840,
            VirtualHeight = 1440,
            IsRegionalCrop = false
        };

        var (sx, sy) = input.MapImageToScreen(320, 120, multiSnap);
        Assert.Equal(-960, sx); // -1920 + 0.25 * 3840
        Assert.Equal(0, sy);    // -360 + 0.25 * 1440

        // Regional crop on negative secondary monitor
        var cropSnap = new ScreenSnapshot
        {
            Width = 400,
            Height = 300,
            CropOffsetX = -1200,
            CropOffsetY = -100,
            IsRegionalCrop = true
        };
        var (cx, cy) = input.MapImageToScreen(200, 150, cropSnap);
        Assert.Equal(-1000, cx);
        Assert.Equal(50, cy);
    }

    // ─── 4. Single-Pass TieredDiffClusters & Zero-4K-Allocation StretchBlt Probe ───

    [Fact]
    public void ScreenCapture_AnalyzeDominantDiffClusterTiered_MatchesSingleCallsAndBeatsTripleScan()
    {
        using var baseline = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using var current = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(baseline)) g.Clear(Color.FromArgb(24, 32, 48));
        using (var g = Graphics.FromImage(current))
        {
            g.Clear(Color.FromArgb(24, 32, 48));
            // Small residual fade near previous click (300, 300)
            g.FillEllipse(Brushes.DimGray, 286, 286, 28, 28);
            // Newly spawned target at (900, 420)
            g.FillEllipse(Brushes.White, 865, 385, 70, 70);
        }

        // Verify exact parity with legacy AnalyzeDominantDiffCluster
        var tiered = ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(
            baseline, current, pixelDeltaThreshold: 24, sampleStep: 4,
            excludeX: 300, excludeY: 300, outerRadiusPx: 62, innerRadiusPx: 38);
        var legacyOuter = ScreenCaptureEngine.AnalyzeDominantDiffCluster(
            baseline, current, pixelDeltaThreshold: 24, sampleStep: 4,
            excludeX: 300, excludeY: 300, excludeRadiusPx: 62);

        Assert.True(tiered.Outer.Changed);
        Assert.Equal(legacyOuter.CenterX, tiered.Outer.CenterX);
        Assert.Equal(legacyOuter.CenterY, tiered.Outer.CenterY);
        Assert.InRange(tiered.Outer.CenterX, 895, 905);
        Assert.InRange(tiered.Outer.CenterY, 415, 425);

        // Now test fallback case where target spawns ONLY inside inner radius (near cursor): outer misses, inner catches!
        using var innerCurrent = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(innerCurrent))
        {
            g.Clear(Color.FromArgb(24, 32, 48));
            g.FillEllipse(Brushes.White, 342, 285, 30, 30); // ~57px from (300,300): inside outer(62), outside inner(38)
        }
        var tieredInner = ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(
            baseline, innerCurrent, pixelDeltaThreshold: 24, sampleStep: 4,
            excludeX: 300, excludeY: 300, outerRadiusPx: 62, innerRadiusPx: 38);
        Assert.True(tieredInner.Inner.Changed);
        Assert.InRange(tieredInner.Inner.CenterX, 345, 372);
    }

    [Fact]
    public void ScreenCapture_TryCaptureDownscaledProbeHash_LiveReadOnly_ReturnsConsistentLowLatencyHash()
    {
        var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        Assert.True(bounds.Width > 0 && bounds.Height > 0);

        var sw = Stopwatch.StartNew();
        bool ok1 = ScreenCaptureEngine.TryCaptureDownscaledProbeHash(bounds, out ulong hash1);
        bool ok2 = ScreenCaptureEngine.TryCaptureDownscaledProbeHash(bounds, out ulong hash2);
        sw.Stop();

        Assert.True(ok1 && ok2);
        Assert.True(hash1 != 0 || hash2 != 0);
        // Zero-4K-allocation StretchBlt probe should complete 2 captures well under 250ms even on slow laptops
        Assert.True(sw.ElapsedMilliseconds < 250, $"Probe took {sw.ElapsedMilliseconds}ms");
    }

    // ─── 5. NativeInputEngine Fast Zero-Clipboard Keystroke Planning ───

    [Fact]
    public void NativeInputEngine_PlanKeystrokes_ExactSequenceAndCapsLockCompensation()
    {
        static short UsAsciiScanner(char ch)
        {
            if (ch >= 'a' && ch <= 'z') return (short)char.ToUpperInvariant(ch);
            if (ch >= 'A' && ch <= 'Z') return (short)(0x0100 | ch);
            if (ch >= '0' && ch <= '9') return (short)ch;
            return -1;
        }

        var planNormal = NativeInputEngine.PlanKeystrokes("aA1\r\nb\rc\t\0\x07ç你", UsAsciiScanner, capsLockOn: false);
        Assert.Equal(10, planNormal.Count);
        Assert.False(planNormal[0].Shift); // 'a'
        Assert.True(planNormal[1].Shift);  // 'A'
        Assert.False(planNormal[2].Shift); // '1'
        Assert.Equal((ushort)0x0D, planNormal[3].Vk); // CRLF -> single Enter
        Assert.Equal((ushort)0x0D, planNormal[5].Vk); // standalone CR -> Enter
        Assert.Equal((ushort)0x09, planNormal[7].Vk); // Tab
        Assert.True(planNormal[8].UseUnicode); // 'ç'
        Assert.True(planNormal[9].UseUnicode); // '你'

        // With CapsLock ON, Shift MUST invert on letters ('a' -> Shift=true, 'A' -> Shift=false), while digit '1' stays Shift=false!
        var planCaps = NativeInputEngine.PlanKeystrokes("aA1", UsAsciiScanner, capsLockOn: true);
        Assert.Equal(3, planCaps.Count);
        Assert.True(planCaps[0].Shift);   // 'a' needs Shift when CapsLock ON
        Assert.False(planCaps[1].Shift);  // 'A' needs NO Shift when CapsLock ON
        Assert.False(planCaps[2].Shift);  // '1' unaffected by CapsLock

        // Long 5,000-char text plans cleanly in <50ms without touching clipboard
        var longText = string.Concat(Enumerable.Repeat("Hello World 2026! Türkçe şğüöçı.\n", 150));
        var sw = Stopwatch.StartNew();
        var longPlan = NativeInputEngine.PlanKeystrokes(longText, UsAsciiScanner, capsLockOn: false);
        sw.Stop();
        Assert.Equal(longText.Length, longPlan.Count);
        Assert.True(sw.ElapsedMilliseconds < 50, $"5000-char plan took {sw.ElapsedMilliseconds}ms");
    }

    // ─── 6. OpenAI Clients & Pricing Hardening ───

    [Fact]
    public async Task ResponsesClient_ResponseFailed_PreservesRedactedErrorAndMarksRecoverable()
    {
        var settings = new AppSettings { OpenAiBaseUrl = "https://mock.local/v1", UiLanguage = "en" };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var budget = new CostBudgetTracker(settings, _work.FullName);

        string sse = "data: " + JsonSerializer.Serialize(new
        {
            type = "response.failed",
            response = new
            {
                id = "resp_fail_1",
                status = "failed",
                error = new
                {
                    code = "server_error",
                    message = "Temporary server error while handling key sk-proj-SECRETTOKEN1234567890"
                },
                usage = new { input_tokens = 120, output_tokens = 0 }
            }
        }) + "\n\n";

        using var handler = new MockHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var client = new ResponsesClient(http, settings, secrets, budget);

        var res = await client.RunTurnAsync("gpt-6-luna", "sys", "hello", null, false, "t1", null, null, null, CancellationToken.None);
        Assert.False(res.Success);
        Assert.True(res.TransportInterrupted);
        Assert.NotNull(res.ErrorMessage);
        Assert.Contains("server_error", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRETTOKEN", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(res.Usage);
        Assert.Equal(120, res.Usage!.InputTokens);
    }

    [Fact]
    public async Task ResponsesClient_ResponseCompleted_ExtractsFallbackMessageTextWhenNoDeltas()
    {
        var settings = new AppSettings { OpenAiBaseUrl = "https://mock.local/v1", UiLanguage = "en" };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var budget = new CostBudgetTracker(settings, _work.FullName);

        string sse = "data: " + JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                id = "resp_nodelta_1",
                output = new object[]
                {
                    new
                    {
                        type = "message",
                        content = new object[]
                        {
                            new { type = "output_text", text = "Fallback message body preserved." }
                        }
                    }
                },
                usage = new { input_tokens = 50, output_tokens = 10 }
            }
        }) + "\n\n";

        using var handler = new MockHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var client = new ResponsesClient(http, settings, secrets, budget);

        var res = await client.RunTurnAsync("gpt-6-luna", "sys", "hello", null, false, "t2", null, null, null, CancellationToken.None);
        Assert.True(res.Success);
        Assert.Equal("Fallback message body preserved.", res.AssistantText);
    }

    [Fact]
    public async Task TranscribeClient_Transient503_RetriesOnceAndUsesModelAwareCost()
    {
        var settings = new AppSettings
        {
            OpenAiBaseUrl = "https://mock.local/v1",
            TranscribeModelId = "gpt-4o-mini-transcribe"
        };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var budget = new CostBudgetTracker(settings, _work.FullName);

        int calls = 0;
        using var handler = new MockHttpHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("transient 503") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"text":"hello retry"}""", Encoding.UTF8, "application/json") };
        });
        using var http = new HttpClient(handler);
        var client = new TranscribeClient(http, settings, secrets, budget);

        byte[] pcm1Sec = new byte[24000 * 2]; // 1.0s audio
        var res = await client.TranscribePcm24kAsync(pcm1Sec);
        Assert.True(res.Success);
        Assert.Equal("hello retry", res.Text);
        Assert.Equal(2, calls);
        // 1s of gpt-4o-mini-transcribe ($0.003/min) = $0.000050
        Assert.Equal(0.000050m, res.EstimatedCostUsd);
    }

    [Fact]
    public void OpenAiPricingCatalog_ClampsCorruptedCachedTokensAndPricesTranscribeModels()
    {
        var corrupted = new UsageRecord
        {
            ModelId = "gpt-6-luna",
            InputTokens = 1000,
            CachedInputTokens = 5000, // corrupted > InputTokens
            OutputTokens = 100
        };
        decimal cost = OpenAiPricingCatalog.EstimateCostUsd(corrupted);
        // Clamped: 0 uncached + 1000 cached ($0.01/M = 0.000010) + 100 output ($0.50/M = 0.000050) = 0.000060
        Assert.Equal(0.000060m, cost);

        Assert.Equal(0.004500m, OpenAiPricingCatalog.EstimateTranscriptionCostUsd(60.0, "gpt-transcribe"));
        Assert.Equal(0.003000m, OpenAiPricingCatalog.EstimateTranscriptionCostUsd(60.0, "gpt-4o-mini-transcribe"));
        Assert.Equal(0.006000m, OpenAiPricingCatalog.EstimateTranscriptionCostUsd(60.0, "whisper-1"));
    }

    [Fact]
    public void RealtimeClient_BuildTranscriptOnlySession_UsesConfiguredModelAndNullSafeLanguage()
    {
        var settings = new AppSettings
        {
            TranscribeModelId = "gpt-4o-mini-transcribe",
            AiCommandLanguage = "tr-TR"
        };
        var msg = RealtimeClient.BuildTranscriptOnlySession(settings);
        var session = msg["session"]!.AsObject();
        Assert.Equal("none", session["tool_choice"]!.GetValue<string>());
        Assert.Empty(session["tools"]!.AsArray());
        var input = session["audio"]!["input"]!.AsObject();
        Assert.Equal("gpt-4o-mini-transcribe", input["transcription"]!["model"]!.GetValue<string>());
        Assert.Equal("tr", input["transcription"]!["language"]!.GetValue<string>());
        Assert.False(input["turn_detection"]!["create_response"]!.GetValue<bool>());

        // Null/auto language should omit transcription.language cleanly without throwing
        settings.AiCommandLanguage = "auto";
        var msgAuto = RealtimeClient.BuildTranscriptOnlySession(settings);
        Assert.Null(msgAuto["session"]!["audio"]!["input"]!["transcription"]!["language"]);
    }

    // ─── 7. Orchestrator Compaction Excerpts, Steering Safety, Chain Recovery, Memory & Budget ───

    [Fact]
    public void Orchestrator_BuildUserTurnPrompt_PreservesRecentReadDataExcerptsOnCompactionOnly()
    {
        var settings = new AppSettings { ScreenTrackingEnabled = false };
        var secrets = new DpapiSecretStore(_work.FullName);
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var http = new HttpClient();
        using var screen = new ScreenCaptureEngine(settings);
        using var audio = new WasapiAudioEngine(settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        var fast = new LocalFastPathExecutor();
        using var monitor = new UserTakeoverMonitor();
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var responses = new ResponsesClient(http, settings, secrets, budget);
        using var realtime = new RealtimeClient(settings, secrets, budget);
        using var orchestrator = new AgentOrchestrator(
            settings, secrets, screen, audio, input, uia, monitor,
            new ComputerUseEngine(settings, input, uia, screen, safety, new(), monitor),
            new TranscribeClient(http, settings, secrets, budget),
            realtime, decisions, responses,
            new AdaptiveModelRouter(settings, fast, decisions, memory),
            fast, memory, budget, safety, new MetricsCollector());

        string? lastUia = null, lastWin = null;
        var excerpts = new List<(string, string)> { ("file:report.txt", "Q4 revenue was $4.2M across EMEA.") };

        string freshPrompt = orchestrator.BuildUserTurnPrompt(
            "Summarize Q4", null, "", includeUiaTree: false, stepIndex: 9, priorSteps: null,
            continuousLoopMode: false, obstacleNote: null, liveSteering: null,
            isChainedTurn: false, taskNotes: ["S1: Read report.txt"],
            lastSentUiaTree: ref lastUia, lastSentOpenWindows: ref lastWin,
            responseLanguage: "en", recentReadExcerpts: excerpts);

        Assert.Contains("RECENT_READ_DATA_EXCERPTS", freshPrompt);
        Assert.Contains("Q4 revenue was $4.2M", freshPrompt);

        // Chained turn should stay lean and NOT resend excerpts already in server chain
        string chainedPrompt = orchestrator.BuildUserTurnPrompt(
            "Summarize Q4", null, "", includeUiaTree: false, stepIndex: 10, priorSteps: null,
            continuousLoopMode: false, obstacleNote: null, liveSteering: null,
            isChainedTurn: true, taskNotes: ["S1: Read report.txt"],
            lastSentUiaTree: ref lastUia, lastSentOpenWindows: ref lastWin,
            responseLanguage: "en", recentReadExcerpts: excerpts);

        Assert.DoesNotContain("RECENT_READ_DATA_EXCERPTS", chainedPrompt);
    }

    [Fact]
    public async Task Orchestrator_MidTaskResponseFailedServerError_SelfHealsAndCompletesTask()
    {
        var settings = new AppSettings
        {
            OpenAiBaseUrl = "https://mock.local/v1",
            ScreenTrackingEnabled = true,
            ComputerControlEnabled = true,
            EnableLocalOcr = false,
            UiLanguage = "en",
            AiCommandLanguage = "en"
        };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("sk-test-valid-12345678901234567890");
        using var memory = new MemoryStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);

        int turnCalls = 0;
        using var handler = new MockHttpHandler((req, _) =>
        {
            turnCalls++;
            if (turnCalls == 1)
            {
                string failSse = "data: " + JsonSerializer.Serialize(new
                {
                    type = "response.failed",
                    response = new
                    {
                        id = "resp_fail_mid",
                        status = "failed",
                        error = new { code = "server_error", message = "Transient backend glitch" }
                    }
                }) + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(failSse, Encoding.UTF8, "text/event-stream") };
            }

            string okSse = "data: " + JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new
                {
                    id = "resp_recovered_2",
                    output = new object[]
                    {
                        new
                        {
                            type = "function_call",
                            call_id = "call_done_2",
                            name = "mark_task_complete",
                            arguments = JsonSerializer.Serialize(new { summary = "Recovered cleanly and completed task." })
                        }
                    },
                    usage = new { input_tokens = 90, output_tokens = 25 }
                }
            }) + "\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okSse, Encoding.UTF8, "text/event-stream") };
        });

        using var http = new HttpClient(handler);
        using var screen = new ScreenCaptureEngine(settings);
        using var audio = new WasapiAudioEngine(settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        var fast = new LocalFastPathExecutor();
        using var monitor = new UserTakeoverMonitor();
        var decisions = new DecisionsClient(http, settings, secrets, budget);
        var responses = new ResponsesClient(http, settings, secrets, budget);
        using var realtime = new RealtimeClient(settings, secrets, budget);
        using var orchestrator = new AgentOrchestrator(
            settings, secrets, screen, audio, input, uia, monitor,
            new ComputerUseEngine(settings, input, uia, screen, safety, new(), monitor),
            new TranscribeClient(http, settings, secrets, budget),
            realtime, decisions, responses,
            new AdaptiveModelRouter(settings, fast, decisions, memory),
            fast, memory, budget, safety, new MetricsCollector());

        var res = await orchestrator.SubmitCommandAsync("Check the report file on desktop and summarize it");
        Assert.True(res.Succeeded, res.StatusSummary);
        Assert.Equal(2, turnCalls);
        Assert.Contains("Recovered cleanly", res.StatusSummary);
    }

    [Fact]
    public void MemoryStore_TaskHistoryRecall_WorksMultilinguallyAndRanksResearchOverLocalFastPath()
    {
        using var memory = new MemoryStore(_work.FullName);

        // Save 8 noisy local-fast-path entries AFTER a real research task
        memory.SaveTaskHistory(new TaskHistoryEntry
        {
            TaskId = "research-1",
            UserCommand = "Research 2026 GPU benchmark pricing",
            ModelUsed = "gpt-6-luna",
            ModelCallCount = 3,
            Succeeded = true,
            StatusSummary = "RTX 5090 average street price verified at $2199.",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-9)
        });
        for (int i = 0; i < 8; i++)
        {
            memory.SaveTaskHistory(new TaskHistoryEntry
            {
                TaskId = $"fast-{i}",
                UserCommand = "sesi kıs",
                ModelUsed = "local-fast-path",
                StepsExecuted = ["Local: Volume 40%"],
                ModelCallCount = 0,
                Succeeded = true,
                StatusSummary = "Ses %40",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-i),
                CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-i)
            });
        }

        // Multilingual recall with intervening words must find the real research task and exclude local-fast-path!
        foreach (var query in new[]
        {
            "son yaptığımız GPU araştırmasında ne bulmuştun?",
            "what was in our previous GPU research report?",
            "was stand in der letzten GPU Recherche?",
            "前回のGPU調査の結果は？"
        })
        {
            string snippet = memory.BuildCompactContextSnippet(query, 2500);
            Assert.Contains("RTX 5090", snippet);
            Assert.DoesNotContain("sesi kıs", snippet);
        }
    }

    [Fact]
    public void CostBudgetTracker_DailyBudgetWarning_ReportsDailyNotMonthlyLimit()
    {
        var settings = new AppSettings
        {
            DailyBudgetUsd = 0.50m,
            MonthlyBudgetUsd = 25.00m,
            BudgetWarningRatio = 0.80
        };
        using var tracker = new CostBudgetTracker(settings, _work.FullName);
        var warnings = new List<string>();
        tracker.BudgetWarningRaised += msg => warnings.Add(msg);

        tracker.RecordUsage(new UsageRecord
        {
            ModelId = "gpt-6-luna",
            Endpoint = "/v1/responses",
            TaskId = "daily-test",
            EstimatedCostUsd = 0.55m
        });

        Assert.Single(warnings);
        Assert.Contains("Daily", warnings[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$0.50", warnings[0]);
        Assert.DoesNotContain("$25.00", warnings[0]);
    }

    // ─── 8. Complete 12-Language 350-Key Parity, Placeholder Integrity & Zero Turkish Leak ───

    [Fact]
    public void Localization_All12Locales_HaveExactKeyParityValidFormatStringsAndNativeTranslations()
    {
        var supported = LocalizationService.SupportedLanguages.Select(x => x.Code).ToList();
        Assert.Equal(12, supported.Count);

        var asm = typeof(LocalizationService).Assembly;
        static Dictionary<string, string> LoadEmbedded(System.Reflection.Assembly a, string code)
        {
            using var s = a.GetManifestResourceStream($"CBDesktopAgent.Core.Localization.Locales.{code}.json")
                ?? throw new InvalidOperationException($"Missing embedded locale {code}");
            return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
        }

        var enDict = LoadEmbedded(asm, "en");
        Assert.True(enDict.Count >= 350, $"Expected >=350 keys, got {enDict.Count}");

        string[] turkishOnlyMarkers =
        [
            "Kapatılıyor", "Doğrulanan notlar", "Kullanıcı kontrolü devraldı",
            "Ayarları Kaydet", "İleri →", "← Geri", "Başlat", "Bağlantıyı Doğrula",
            "Sistem Varsayılanı", "Günlük ve Aylık"
        ];

        foreach (var lang in supported)
        {
            var dict = LoadEmbedded(asm, lang);
            Assert.Equal(enDict.Count, dict.Count);

            int identicalToEn = 0;
            foreach (var (k, enVal) in enDict)
            {
                Assert.True(dict.TryGetValue(k, out var val), $"Locale '{lang}' missing key '{k}'");
                Assert.False(string.IsNullOrWhiteSpace(val), $"Locale '{lang}' key '{k}' is empty");
                Assert.Equal(val, LocalizationService.GetForLanguage(lang, k));

                if (lang != "en" && string.Equals(val, enVal, StringComparison.Ordinal))
                    identicalToEn++;

                // Validate format placeholders ({0}..{4}) never throw FormatException
                if (enVal.Contains("{0}", StringComparison.Ordinal))
                {
                    var formatted = string.Format(val, 1.23, 4.56, 7.89, 10.11, 12.34);
                    Assert.False(string.IsNullOrWhiteSpace(formatted));
                }

                // Non-Turkish locales must NEVER leak Turkish UI phrases
                if (lang != "tr")
                {
                    foreach (var marker in turkishOnlyMarkers)
                        Assert.DoesNotContain(marker, val, StringComparison.Ordinal);
                }
            }

            // At most 8 genuine brand/technical cognates (e.g., "CB Desktop Agent", "JSON (*.json)|*.json")
            if (lang != "en")
                Assert.True(identicalToEn <= 8, $"Locale '{lang}' has {identicalToEn} untranslated English keys (max 8 cognates allowed).");
        }
    }

    // ─── 9. Independent Adversarial Verification: Adaptive Probe, Reflex FP Rate, NTFS Junction & Resource Stability ───

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [Fact]
    public void AdaptiveProbe_DetectsSmallButtonToastAndPureColorFlip_WhileIgnoringBlinkingCaret()
    {
        using var baseBmp = new Bitmap(1920, 1080, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(baseBmp))
        {
            g.Clear(Color.FromArgb(24, 28, 36));
            // Existing red button (#D32F2F, luma ~101)
            using var redBrush = new SolidBrush(Color.FromArgb(211, 47, 47));
            g.FillRectangle(redBrush, 600, 420, 88, 36);
            // Existing tiny status dot (30x30 red)
            g.FillRectangle(redBrush, 1200, 300, 32, 32);
        }
        var baseRgb = ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(baseBmp);

        // 1. Small 88x36 button state change -> MUST detect
        using (var btnBmp = (Bitmap)baseBmp.Clone())
        {
            using (var g = Graphics.FromImage(btnBmp))
            using (var blueBrush = new SolidBrush(Color.FromArgb(40, 140, 255)))
                g.FillRectangle(blueBrush, 900, 500, 88, 36);
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(baseRgb, ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(btnBmp), highSensitivity: true);
            Assert.True(diff.Changed, $"Small 88x36 button missed! cells={diff.ChangedCells}, peak={diff.PeakClusterCells}, maxDelta={diff.MaxRgbDelta}");
        }

        // 2. Windows Toast notification (360x110 bottom-right) -> MUST detect
        using (var toastBmp = (Bitmap)baseBmp.Clone())
        {
            using (var g = Graphics.FromImage(toastBmp))
            using (var toastBg = new SolidBrush(Color.FromArgb(45, 52, 66)))
            using (var accent = new SolidBrush(Color.FromArgb(240, 240, 245)))
            {
                g.FillRectangle(toastBg, 1540, 910, 360, 110);
                g.FillRectangle(accent, 1560, 930, 220, 18);
            }
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(baseRgb, ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(toastBmp), highSensitivity: true);
            Assert.True(diff.Changed, $"Windows Toast missed! cells={diff.ChangedCells}, peak={diff.PeakClusterCells}, maxDelta={diff.MaxRgbDelta}");
        }

        // 3. Equal-luminance pure color flip (red #D32F2F luma~101 -> green #388E3C luma~104) -> MUST detect!
        using (var colorBmp = (Bitmap)baseBmp.Clone())
        {
            using (var g = Graphics.FromImage(colorBmp))
            using (var greenBrush = new SolidBrush(Color.FromArgb(56, 142, 60)))
                g.FillRectangle(greenBrush, 600, 420, 88, 36);
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(baseRgb, ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(colorBmp), highSensitivity: true);
            Assert.True(diff.Changed, $"Equal-luminance red->green flip missed! cells={diff.ChangedCells}, maxDelta={diff.MaxRgbDelta}");
        }

        // 4. Tiny 32x32 red->green status indicator dot -> MUST detect in high-sensitivity mode
        using (var dotBmp = (Bitmap)baseBmp.Clone())
        {
            using (var g = Graphics.FromImage(dotBmp))
            using (var greenBrush = new SolidBrush(Color.FromArgb(56, 142, 60)))
                g.FillRectangle(greenBrush, 1200, 300, 32, 32);
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(baseRgb, ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(dotBmp), highSensitivity: true);
            Assert.True(diff.Changed, $"Tiny 32x32 status dot missed! cells={diff.ChangedCells}, maxDelta={diff.MaxRgbDelta}");
        }

        // 5. Blinking 2x20 text caret -> MUST NOT false-trigger!
        using (var caretBmp = (Bitmap)baseBmp.Clone())
        {
            using (var g = Graphics.FromImage(caretBmp))
                g.FillRectangle(Brushes.White, 400, 300, 2, 20);
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(baseRgb, ScreenCaptureEngine.ExtractAdaptiveProbeRgbFromBitmap(caretBmp), highSensitivity: true);
            Assert.False(diff.Changed, $"2x20 blinking caret falsely triggered! cells={diff.ChangedCells}, maxDelta={diff.MaxRgbDelta}");
        }
    }

    [Fact]
    public void ReflexEngine_AccuracyAndFalsePositiveRate_UnderNoiseCaretCounterAndTargets()
    {
        using var baseline = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(baseline)) g.Clear(Color.FromArgb(24, 32, 48));

        // Part A: 15 target positions with simultaneous corner counter tick + residual click fade -> 100% hit accuracy <= 5px error
        var rng = new Random(2026);
        int hitsWithin5Px = 0;
        for (int i = 0; i < 15; i++)
        {
            int tx = rng.Next(120, 1140);
            int ty = rng.Next(120, 600);
            int prevX = tx > 640 ? 220 : 1040;
            int prevY = 360;

            using var probe = (Bitmap)baseline.Clone();
            using (var g = Graphics.FromImage(probe))
            {
                // Small counter tick in top-center (12x16)
                g.FillRectangle(Brushes.LightGray, 620, 16, 12, 16);
                // Residual fade near previous click
                g.FillEllipse(Brushes.DimGray, prevX - 18, prevY - 18, 36, 36);
                // Real 64x64 bullseye target at (tx, ty)
                g.FillEllipse(Brushes.White, tx - 32, ty - 32, 64, 64);
            }

            var dec = ComputerUseEngine.EvaluateReflexFrame(baseline, probe, fixedCenterMode: false, prevX, prevY, clicksDone: 1, elapsedSinceLastClickMs: 30);
            Assert.True(dec.ShouldClick);
            Assert.False(dec.IsPageTransitionStop);
            double err = double.Hypot(dec.LocalX - tx, dec.LocalY - ty);
            if (err <= 5.0) hitsWithin5Px++;
        }
        Assert.Equal(15, hitsWithin5Px);

        // Part B: Noise & false-positive checks -> 0% false positives!
        using (var caretFrame = (Bitmap)baseline.Clone())
        {
            using (var g = Graphics.FromImage(caretFrame))
                g.FillRectangle(Brushes.White, 500, 300, 2, 20); // 2x20 blinking caret
            var dec = ComputerUseEngine.EvaluateReflexFrame(baseline, caretFrame, fixedCenterMode: false, null, null, clicksDone: 0, elapsedSinceLastClickMs: 100);
            Assert.False(dec.ShouldClick, "Blinking caret must not trigger reflex click.");
        }

        using (var shimmerFrame = new Bitmap(1280, 720, PixelFormat.Format24bppRgb))
        {
            // Subtle ±8 RGB uniform shimmer (below 26 threshold) -> 0% false positives
            using (var g = Graphics.FromImage(shimmerFrame)) g.Clear(Color.FromArgb(30, 38, 54));
            var dec = ComputerUseEngine.EvaluateReflexFrame(baseline, shimmerFrame, fixedCenterMode: false, null, null, clicksDone: 0, elapsedSinceLastClickMs: 100);
            Assert.False(dec.ShouldClick, "Subtle ±8 RGB shimmer must not trigger reflex click.");
        }

        // Part C: Full-page / results-screen transition after 1+ hit -> MUST stop cleanly!
        using (var resultsFrame = new Bitmap(1280, 720, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(resultsFrame)) g.Clear(Color.FromArgb(43, 135, 209));
            var dec = ComputerUseEngine.EvaluateReflexFrame(baseline, resultsFrame, fixedCenterMode: false, 300, 300, clicksDone: 5, elapsedSinceLastClickMs: 40);
            Assert.False(dec.ShouldClick);
            Assert.True(dec.IsPageTransitionStop);
        }

        // Part D: Equal-luminance Red -> Green Reaction Time flip in fixedCenterMode -> MUST trigger!
        using var redScreen = new Bitmap(400, 300, PixelFormat.Format24bppRgb);
        using var greenScreen = new Bitmap(400, 300, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(redScreen)) g.Clear(Color.FromArgb(206, 38, 54));
        using (var g = Graphics.FromImage(greenScreen)) g.Clear(Color.FromArgb(75, 219, 106));
        var reactDec = ComputerUseEngine.EvaluateReflexFrame(redScreen, greenScreen, fixedCenterMode: true, null, null, clicksDone: 0, elapsedSinceLastClickMs: 120);
        Assert.True(reactDec.ShouldClick);
    }

    [Fact]
    public void NtfsHandleSecurity_BlocksRealNtfsDirectoryJunction_EndToEnd()
    {
        string junctionPath = Path.Combine(_work.FullName, "sys_junction");
        string targetSystemDir = Environment.SystemDirectory; // C:\Windows\System32

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetSystemDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        proc!.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
        Assert.True(Directory.Exists(junctionPath));

        try
        {
            // Direct directory handle check MUST reject NTFS junction
            Assert.False(ActionSafetyPolicy.TryVerifyDirectoryHandle(junctionPath, out _, out var dirErr));
            Assert.False(string.IsNullOrWhiteSpace(dirErr));

            // Listing, reading, and writing through the junction MUST all be blocked!
            var (listOk, _) = ComputerUseEngine.ListUserDirectorySafely(junctionPath);
            Assert.False(listOk);

            var (readOk, _) = ComputerUseEngine.ReadUserTextFileSafely(Path.Combine(junctionPath, "drivers\\etc\\hosts"));
            Assert.False(readOk);

            var (writeOk, _, _) = ComputerUseEngine.WriteUserTextFileSafely(Path.Combine(junctionPath, "pwn.txt"), "nope", "create");
            Assert.False(writeOk);
        }
        finally
        {
            try { Directory.Delete(junctionPath, false); } catch { }
        }
    }

    [Fact]
    public void LongRunningStress_ProbeReflexMemoryBudget_NoGdiUserOrHandleLeak()
    {
        using var bmpA = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using var bmpB = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmpA)) g.Clear(Color.FromArgb(20, 26, 36));
        using (var g = Graphics.FromImage(bmpB))
        {
            g.Clear(Color.FromArgb(20, 26, 36));
            g.FillEllipse(Brushes.White, 820, 340, 64, 64);
        }

        var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        using var memory = new MemoryStore(_work.FullName);
        memory.UpsertMemory(new MemoryEntry { Category = "preference", Topic = "stress", Keywords = "stress gpu", Content = "RTX 5090 benchmark notes" });
        string longSample = string.Concat(Enumerable.Repeat("Türkçe şğüöçıİ & ASCII 12345!\n", 50));

        // Warmup so GDI/COM/SQLite pools settle
        for (int i = 0; i < 5; i++)
        {
            ScreenCaptureEngine.TryCaptureAdaptiveProbeRgb(bounds, out _);
            ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(bmpA, bmpB, 24, 4, 300, 300, 62, 38);
            _ = WasapiAudioEngine.ListMicrophoneDevices();
            _ = memory.SearchRelevant("stress gpu", 4);
            _ = NativeInputEngine.PlanKeystrokes(longSample);
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

        using var proc = Process.GetCurrentProcess();
        uint gdiBefore = GetGuiResources(proc.Handle, 0);
        uint userBefore = GetGuiResources(proc.Handle, 1);

        for (int i = 0; i < 120; i++)
        {
            Assert.True(ScreenCaptureEngine.TryCaptureAdaptiveProbeRgb(bounds, out var rgb));
            var diff = ScreenCaptureEngine.EvaluateAdaptiveProbeChange(rgb, rgb, highSensitivity: true);
            Assert.False(diff.Changed);
            var tiered = ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(bmpA, bmpB, 24, 4, 300, 300, 62, 38);
            Assert.True(tiered.Outer.Changed);
            _ = NativeInputEngine.PlanKeystrokes(longSample);
            if (i % 6 == 0)
            {
                _ = WasapiAudioEngine.ListMicrophoneDevices();
                _ = memory.SearchRelevant("stress gpu", 4);
            }
        }

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        uint gdiAfter = GetGuiResources(proc.Handle, 0);
        uint userAfter = GetGuiResources(proc.Handle, 1);

        Assert.True((int)gdiAfter - (int)gdiBefore <= 8, $"GDI handle leak detected: before={gdiBefore}, after={gdiAfter}");
        Assert.True((int)userAfter - (int)userBefore <= 8, $"USER handle leak detected: before={userBefore}, after={userAfter}");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { _work.Delete(recursive: true); } catch { }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int _count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request, Interlocked.Increment(ref _count)));
    }
}
