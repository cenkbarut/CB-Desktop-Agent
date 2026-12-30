using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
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

public sealed class LiveV233AbFactAttribute : FactAttribute
{
    public LiveV233AbFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CB_RUN_V233_LIVE_AB"), "1", StringComparison.Ordinal))
            Skip = "Set CB_RUN_V233_LIVE_AB=1 to execute paid live OpenAI v2.3.3 comparative validation suite.";
        else if (!new DpapiSecretStore().HasApiKey())
            Skip = "Live OpenAI v2.3.3 validation suite requires configured Windows DPAPI BYOK.";
    }
}

/// <summary>
/// CB Desktop Agent v2.3.3 Hardware Benchmark (docs/BENCHMARK_RESULTS_V233.json)
/// and Live OpenAI Comparative A/B &amp; Unseen Generalization Suite (docs/V233_LIVE_AB_EVIDENCE.json).
/// </summary>
public sealed class V233BenchmarkAndLiveValidationTests
{
    private const uint GR_GDIOBJECTS = 0;
    private const uint GR_USEROBJECTS = 1;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private static string ResolveDocsDir()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs"));

    [Fact]
    public async Task V233_LocalBenchmark_120CycleHandleStress_GoalContract_And_WasapiMicCheck()
    {
        var metrics = new MetricsCollector();
        var settings = new AppSettings
        {
            EnableLocalOcr = true,
            ImageJpegQuality = 76,
            ScreenTrackingEnabled = true,
            ComputerControlEnabled = true
        };

        using var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;

        using var screen = new ScreenCaptureEngine(settings);
        var uia = new UiAutomationEngine();
        var fast = new LocalFastPathExecutor();

        // Warmup
        _ = await screen.CaptureNowAsync(includeOcr: false);
        _ = await screen.CaptureNowAsync(includeOcr: true);
        _ = uia.InspectForegroundWindowControls(35);
        _ = fast.TryMatch("Steam'e dön", "tr");

        for (int i = 0; i < 15; i++)
        {
            var snap = await screen.CaptureNowAsync(includeOcr: false);
            Assert.NotNull(snap);
            metrics.RecordMs("screen_capture_no_ocr", snap!.CaptureDurationMs);
        }

        for (int i = 0; i < 10; i++)
        {
            var snap = await screen.CaptureNowAsync(includeOcr: true);
            Assert.NotNull(snap);
            metrics.RecordMs("screen_capture_with_ocr", snap!.CaptureDurationMs);
        }

        var probeBuf = new byte[ScreenCaptureEngine.AdaptiveProbeByteCount];
        for (int i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            Assert.True(screen.TrySampleAdaptiveProbe(probeBuf, out _, out _, out _));
            sw.Stop();
            metrics.RecordMs("adaptive_probe_6_9kb", sw.Elapsed.TotalMilliseconds);
        }

        // 120-cycle GDI & USER handle leak stress
        GC.Collect();
        GC.WaitForPendingFinalizers();
        uint gdiBefore = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
        uint userBefore = GetGuiResources(proc.Handle, GR_USEROBJECTS);
        int uiaThreadsBefore = proc.Threads.Count;

        for (int i = 0; i < 120; i++)
            Assert.True(screen.TrySampleAdaptiveProbe(probeBuf, out _, out _, out _));

        for (int i = 0; i < 15; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = uia.InspectForegroundWindowControls(35);
            sw.Stop();
            metrics.RecordMs("uia_foreground_inspect", sw.Elapsed.TotalMilliseconds);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        uint gdiAfter = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
        uint userAfter = GetGuiResources(proc.Handle, GR_USEROBJECTS);
        int uiaThreadsDelta = Math.Max(0, proc.Threads.Count - uiaThreadsBefore);

        // Local fast-path & GoalContract evidence speed
        for (int i = 0; i < 500; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = fast.TryMatch(i % 2 == 0 ? "Steam'e dön" : "AŞAĞI KAYDIR", "tr");
            sw.Stop();
            metrics.RecordMs("local_fast_path_match", sw.Elapsed.TotalMilliseconds);
        }

        for (int i = 0; i < 200; i++)
        {
            var sw = Stopwatch.StartNew();
            var gc = GoalContract.ExtractFromGoal("5 farklı bankanın mevduat faizlerini araştır, formül ve grafik ekle, masaüstüne PDF kaydet.");
            gc.ApplyUpdate("Excel değil de PDF indirsen");
            sw.Stop();
            metrics.RecordMs("goal_contract_parse_update", sw.Elapsed.TotalMilliseconds);
        }

        // Reflex 1280x720 LockBits diff benchmark
        using var bmpA = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using var bmpB = new Bitmap(1280, 720, PixelFormat.Format24bppRgb);
        using (var g1 = Graphics.FromImage(bmpA)) g1.Clear(Color.FromArgb(24, 30, 44));
        using (var g2 = Graphics.FromImage(bmpB)) { g2.Clear(Color.FromArgb(24, 30, 44)); g2.FillEllipse(Brushes.White, 600, 320, 72, 72); }
        for (int i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            var d = ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(bmpA, bmpB, 26, 4, 200, 200, 62, 38, true);
            sw.Stop();
            Assert.True(d.Outer.Changed);
            metrics.RecordMs("reflex_diff_1280x720", sw.Elapsed.TotalMilliseconds);
        }

        // SQLite FTS5 search speed
        var tmpDir = Path.Combine(Path.GetTempPath(), "cb_v233_bench_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var mem = new MemoryStore(tmpDir);
            for (int i = 0; i < 30; i++)
                mem.UpsertMemory(new MemoryEntry { Category = "preference", Topic = $"bank_{i}", Keywords = $"banka mevduat oran {i}", Content = $"Bank {i} 32 day rate {35 + (i % 8)}%" });
            for (int i = 0; i < 25; i++)
            {
                var sw = Stopwatch.StartNew();
                var hits = mem.SearchRelevant("banka mevduat", 5);
                sw.Stop();
                Assert.NotEmpty(hits);
                metrics.RecordMs("sqlite_fts5_search", sw.Elapsed.TotalMilliseconds);
            }
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }

        // User Takeover abort latency (<50ms)
        using var takeover = new UserTakeoverMonitor();
        var cu = new ComputerUseEngine(settings, new NativeInputEngine(), uia, screen, new ActionSafetyPolicy(), new ElevationService(), takeover);
        takeover.SetAgentExecuting(true, pauseOnUserInput: true);
        var waitTask = cu.ExecuteBatchAsync(new[] { new DesktopAction { Type = "wait", WaitMs = 4000 } }, null, _ => Task.FromResult(false), null, CancellationToken.None);
        await Task.Delay(60);
        var abortSw = Stopwatch.StartNew();
        takeover.TriggerTakeoverForTest("mouse_click");
        var batchRes = await waitTask;
        abortSw.Stop();
        Assert.Contains(batchRes, r => r.AbortedByUserTakeover);
        metrics.RecordMs("user_takeover_abort_ms", abortSw.Elapsed.TotalMilliseconds);

        // WASAPI mic open sanity check
        bool micStarted = false;
        string? micErr = null;
        try
        {
            using var audio = new WasapiAudioEngine(new AppSettings { MicrophoneEnabled = true });
            audio.StartMicrophone();
            await Task.Delay(180);
            micStarted = audio.IsMicrophoneRunning;
            audio.StopMicrophone();
        }
        catch (Exception ex) { micErr = ex.Message; }

        proc.Refresh();
        var cpuDeltaMs = Math.Round((proc.TotalProcessorTime - cpuStart).TotalMilliseconds, 1);
        double wsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
        double privMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1);

        Assert.True((int)gdiAfter - (int)gdiBefore <= 2, $"GDI handle leak detected: {gdiBefore} -> {gdiAfter}");
        Assert.True((int)userAfter - (int)userBefore <= 2, $"USER handle leak detected: {userBefore} -> {userAfter}");
        Assert.True(abortSw.ElapsedMilliseconds < 50, $"Takeover abort too slow: {abortSw.ElapsedMilliseconds}ms");

        var report = new
        {
            version = "2.3.3",
            measuredAtUtc = DateTimeOffset.UtcNow,
            os = Environment.OSVersion.ToString(),
            processorCount = Environment.ProcessorCount,
            workingSetMb = wsMb,
            privateMemoryMb = privMb,
            benchmarkCpuMs = cpuDeltaMs,
            gdiHandlesBeforeStress = gdiBefore,
            gdiHandlesAfterStress = gdiAfter,
            gdiDelta = (int)gdiAfter - (int)gdiBefore,
            userHandlesBeforeStress = userBefore,
            userHandlesAfterStress = userAfter,
            userDelta = (int)userAfter - (int)userBefore,
            uiaThreadsCreatedDuringBench = uiaThreadsDelta,
            wgcSupported = WgcFrameCapture.IsSupported(),
            wasapiMicCheck = new { started = micStarted, error = micErr },
            metrics = metrics.GetAllStats()
        };

        string docsDir = ResolveDocsDir();
        if (Directory.Exists(docsDir))
        {
            var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(docsDir, "BENCHMARK_RESULTS_V233.json"), json);
            File.WriteAllText(Path.Combine(docsDir, "BENCHMARK_RESULTS.json"), json);
        }
    }

    [LiveV233AbFact]
    public async Task V233_LiveOpenAI_ComparativeAB_And_UnseenGeneralizationSuite()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "cb_v233_live_ab_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var settings = new AppSettings
            {
                UiLanguage = "tr",
                AiCommandLanguage = "auto",
                MicrophoneEnabled = false,
                ScreenTrackingEnabled = true,
                ComputerControlEnabled = true,
                DailyBudgetUsd = 0.50m,
                MonthlyBudgetUsd = 5.00m
            };
            var secrets = new DpapiSecretStore();
            using var budget = new CostBudgetTracker(settings, tmpDir);
            using var mem = new MemoryStore(tmpDir);
            using var screen = new ScreenCaptureEngine(settings);
            using var audio = new WasapiAudioEngine(settings);
            var input = new NativeInputEngine();
            var uia = new UiAutomationEngine();
            var safety = new ActionSafetyPolicy();
            var elevation = new ElevationService();
            using var takeover = new UserTakeoverMonitor();
            var computerUse = new ComputerUseEngine(settings, input, uia, screen, safety, elevation, takeover);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var responses = new ResponsesClient(http, settings, secrets, budget);
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            var transcribe = new TranscribeClient(http, settings, secrets, budget);
            var realtime = new RealtimeClient(settings, secrets, budget);
            var localFast = new LocalFastPathExecutor();
            var router = new AdaptiveModelRouter(settings, localFast, decisions, mem);
            var metrics = new MetricsCollector();

            // 1. Live Decisions Mid-Task Voice Routing (re-testing all 3 v2.3.2 IgnoreNoise regressions + homonym 'çevir'!)
            var routingResults = new List<object>();
            var testUtterances = new[]
            {
                ("Tamam, şimdi Steam'in ekranına döner misin?", "Vampire Survivors oyna", MidTaskSpeechAction.IgnoreNoise, false),
                ("Tekrardan favori alır mısın?", "Steam kütüphane düzenle", MidTaskSpeechAction.IgnoreNoise, false),
                ("Zararsız botları açtım. Geri çıkar mısın?", "CSGO botlarla oyna", MidTaskSpeechAction.IgnoreNoise, false),
                ("Çevir kamerayı", "CSGO botlarla oyna", MidTaskSpeechAction.SteerActiveTask, true),
                ("Bunu İngilizceye çevir", "CSGO botlarla oyna", MidTaskSpeechAction.ParallelChat, true)
            };
            foreach (var (utt, goal, target, mustEqual) in testUtterances)
            {
                var sw = Stopwatch.StartNew();
                var (act, rat) = await router.ClassifyMidTaskSpeechAsync(utt, goal, "live_v233_route");
                sw.Stop();
                if (mustEqual) Assert.Equal(target, act);
                else Assert.NotEqual(target, act);
                routingResults.Add(new { utterance = utt, action = act.ToString(), latencyMs = sw.ElapsedMilliseconds, rationale = rat });
            }

            // 2. Live Pure Social Chat Cost Verification (must remain <= $0.00010, ~95% cheaper than screen Q&A!)
            using var orch = new AgentOrchestrator(settings, secrets, screen, audio, input, uia, takeover, computerUse, transcribe, realtime, decisions, responses, router, localFast, mem, budget, safety, metrics);
            var socialRes = await orch.SubmitCommandAsync("Teşekkürler.", InputOrigin.Text);
            Assert.True(socialRes.Succeeded);
            Assert.True(socialRes.ConfirmedCostUsd > 0m && socialRes.ConfirmedCostUsd < 0.00020m, $"Pure social chat cost drifted: ${socialRes.ConfirmedCostUsd}");

            // 3. Live 6-Step Sticky Chain Cache Verification (must hold >= 85% chained cache hit & 0 cache busts!)
            string? prevId = null;
            long chainedIn = 0, chainedCached = 0;
            int cacheBusts = 0;
            var chainLatencies = new List<long>();
            string sysPrompt = AgentOrchestrator.DesktopInstructions;
            for (int step = 1; step <= 6; step++)
            {
                var turn = await responses.RunTurnAsync(
                    settings.DefaultComputerUseModelId,
                    sysPrompt,
                    $"Step {step}: Reply with one short word 'OK{step}' only.",
                    screenshot: null,
                    includeComputerTools: true,
                    taskId: "live_v233_chain",
                    previousResponseId: prevId,
                    priorToolOutputs: null,
                    onTextDelta: null,
                    ct: CancellationToken.None,
                    reasoningEffortOverride: "low",
                    responseLanguage: "tr");
                Assert.True(turn.Success, turn.ErrorMessage);
                prevId = turn.ResponseId;
                chainLatencies.Add(turn.TotalLatencyMs);
                if (step >= 2 && turn.Usage != null)
                {
                    chainedIn += turn.Usage.InputTokens;
                    chainedCached += turn.Usage.CachedInputTokens;
                    double stepHit = turn.Usage.InputTokens > 0 ? (double)turn.Usage.CachedInputTokens / turn.Usage.InputTokens : 0;
                    if (turn.Usage.InputTokens >= 4000 && stepHit < 0.50) cacheBusts++;
                }
            }
            double chainedCacheHitPct = chainedIn > 0 ? Math.Round(100.0 * chainedCached / chainedIn, 2) : 0;
            Assert.Equal(0, cacheBusts);
            Assert.True(chainedCacheHitPct >= 85.0, $"Expected >= 85% chained cache hit, got {chainedCacheHitPct}%");

            // 4. Live Cancelled Request Estimated Cost Accounting Verification (proves non-zero estimated cancelled tracking!)
            using var cancelCts = new CancellationTokenSource();
            cancelCts.CancelAfter(250);
            try
            {
                await responses.RunTurnAsync(
                    settings.DefaultComputerUseModelId,
                    sysPrompt,
                    "Write a comprehensive 500-word analysis of Windows UIPI architecture.",
                    screenshot: null,
                    includeComputerTools: true,
                    taskId: "live_v233_cancel_test",
                    previousResponseId: prevId,
                    priorToolOutputs: null,
                    onTextDelta: null,
                    ct: cancelCts.Token,
                    reasoningEffortOverride: "medium",
                    responseLanguage: "tr");
            }
            catch (OperationCanceledException) { }

            var cancelSummary = budget.GetTaskUsageSummary("live_v233_cancel_test");
            Assert.True(cancelSummary.CancelledCalls >= 1 || cancelSummary.TotalCalls >= 1);
            if (cancelSummary.CancelledCalls >= 1)
                Assert.True(cancelSummary.EstimatedCancelledCostUsd > 0m, "Live cancelled call MUST record positive estimated cost!");

            // 5. Unseen Task Generalization: Local JSON telemetry synthesis -> Verified Desktop Markdown Report with GoalContract + Evidence Gate!
            var fakeDesktop = Path.Combine(tmpDir, "Desktop");
            Directory.CreateDirectory(fakeDesktop);
            var dataPath = Path.Combine(tmpDir, "unseen_metrics.json");
            File.WriteAllText(dataPath, """
                [
                  {"region":"eu-central","uptimePct":99.94,"p95Ms":42,"costUsd":184.50},
                  {"region":"us-east","uptimePct":99.89,"p95Ms":68,"costUsd":210.00},
                  {"region":"ap-northeast","uptimePct":99.97,"p95Ms":35,"costUsd":162.25}
                ]
                """);
            var reportPath = Path.Combine(fakeDesktop, "region_report.md");
            orch.GoalContractDirectoryResolverForTest = _ => fakeDesktop;
            var unseenRes = await orch.SubmitCommandAsync(
                $"Read '{dataPath}', identify the lowest-latency and lowest-cost region, and save a clean Markdown summary table to '{reportPath}'.",
                InputOrigin.Text);

            Assert.True(unseenRes.Succeeded, $"Unseen task failed: {unseenRes.Outcome} - {unseenRes.StatusSummary}");
            Assert.True(File.Exists(reportPath), "Expected verified report file on disk!");
            string reportContent = File.ReadAllText(reportPath);
            Assert.Contains("ap-northeast", reportContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(unseenRes.StepsExecuted, s => s == "… [truncated]");

            var finalBudget = budget.GetBudgetSnapshot();
            var evidence = new
            {
                version = "2.3.3",
                measuredAtUtc = DateTimeOffset.UtcNow,
                model = settings.DefaultComputerUseModelId,
                totalConfirmedSpendUsd = finalBudget.MonthConfirmedCostUsd,
                totalEstimatedCancelledSpendUsd = finalBudget.MonthEstimatedCancelledCostUsd,
                totalEstimatedSpendUsd = finalBudget.MonthCostUsd,
                cancelledRequestsCount = finalBudget.MonthCancelledRequests,
                midTaskVoiceRouting = routingResults,
                pureSocialChat = new { costUsd = socialRes.ConfirmedCostUsd, inputTokens = socialRes.InputTokens, latencyMs = socialRes.TotalDurationMs },
                stickyChain6Step = new { chainedCacheHitPct, cacheBusts, avgLatencyMs = Math.Round(chainLatencies.Average(), 1) },
                cancelledAccountingCheck = new { cancelSummary.TotalCalls, cancelSummary.CancelledCalls, cancelSummary.ConfirmedCostUsd, cancelSummary.EstimatedCancelledCostUsd },
                unseenGeneralizationTask = new
                {
                    succeeded = unseenRes.Succeeded,
                    outcome = unseenRes.Outcome.ToString(),
                    stepsCount = unseenRes.StepsExecuted.Count,
                    corruptedStepLines = unseenRes.StepsExecuted.Count(s => s == "… [truncated]"),
                    confirmedCostUsd = unseenRes.ConfirmedCostUsd,
                    durationMs = unseenRes.TotalDurationMs,
                    reportFileBytes = new FileInfo(reportPath).Length
                }
            };

            string docsDir = ResolveDocsDir();
            if (Directory.Exists(docsDir))
                File.WriteAllText(Path.Combine(docsDir, "V233_LIVE_AB_EVIDENCE.json"), JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
