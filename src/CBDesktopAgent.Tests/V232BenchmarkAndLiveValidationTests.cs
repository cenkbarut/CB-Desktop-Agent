using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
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

public sealed class LiveV232AbFactAttribute : FactAttribute
{
    public LiveV232AbFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CB_RUN_V232_LIVE_AB"), "1", StringComparison.Ordinal))
            Skip = "Set CB_RUN_V232_LIVE_AB=1 to execute paid live OpenAI v2.3.2 comparative validation suite.";
        else if (!new DpapiSecretStore().HasApiKey())
            Skip = "Live OpenAI v2.3.2 validation suite requires configured Windows DPAPI BYOK.";
    }
}

public sealed class SoakV232FactAttribute : FactAttribute
{
    public SoakV232FactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CB_RUN_V232_SOAK"), "1", StringComparison.Ordinal))
            Skip = "Set CB_RUN_V232_SOAK=1 to run the 60-minute continuous stability soak validation.";
    }
}

/// <summary>
/// CB Desktop Agent v2.3.2 Hardware Benchmark (BENCHMARK_RESULTS_V232.json),
/// Live OpenAI Comparative A/B &amp; Real-Usage E2E Evidence (V232_LIVE_AB_EVIDENCE.json),
/// and 60-Minute Continuous Stability Soak Harness (V232_STABILITY_SOAK_60M.json).
/// </summary>
public sealed class V232BenchmarkAndLiveValidationTests
{
    private const uint GR_GDIOBJECTS = 0;
    private const uint GR_USEROBJECTS = 1;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private static string ResolveDocsDir()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs"));

    [Fact]
    public async Task V232_LocalBenchmark_120CycleHandleStress_HtmlSanitizer_And_WasapiMicCheck()
    {
        var metrics = new MetricsCollector();
        var settings = new AppSettings { EnableLocalOcr = true, ImageJpegQuality = 78, ScreenTrackingEnabled = true, ComputerControlEnabled = true };

        using var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;

        using var screen = new ScreenCaptureEngine(settings);
        var uia = new UiAutomationEngine();
        var fast = new LocalFastPathExecutor();

        // Warmup once
        _ = await screen.CaptureNowAsync(includeOcr: false);
        _ = await screen.CaptureNowAsync(includeOcr: true);
        _ = uia.InspectForegroundWindowControls(35);
        _ = fast.TryMatch("AŞAĞI KAYDIR", "tr");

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

        long jpegBeforeProbe = screen.FullJpegEncodeCount;
        var probeBuf = new byte[ScreenCaptureEngine.AdaptiveProbeByteCount];
        for (int i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            bool ok = screen.TrySampleAdaptiveProbe(probeBuf, out _, out _, out _);
            sw.Stop();
            Assert.True(ok);
            metrics.RecordMs("adaptive_probe_6_9kb", sw.Elapsed.TotalMilliseconds);
        }
        Assert.Equal(jpegBeforeProbe, screen.FullJpegEncodeCount);

        var poolBefore = UiAutomationEngine.GetBoundedPoolStatsForTest();
        int lastUiaControls = 0;
        for (int i = 0; i < 15; i++)
        {
            var sw = Stopwatch.StartNew();
            var items = uia.InspectForegroundWindowControls(35);
            sw.Stop();
            lastUiaControls = items.Count;
            metrics.RecordMs("uia_foreground_inspect", sw.Elapsed.TotalMilliseconds);
        }
        var poolAfter = UiAutomationEngine.GetBoundedPoolStatsForTest();
        Assert.Equal(poolBefore.TotalThreadsCreated, poolAfter.TotalThreadsCreated);

        string[] fpSamples = { "Not defterini aç", "AŞAĞI KAYDIR", "sesi yükselt", "yeni sekme aç", "müziği durdur" };
        for (int i = 0; i < 500; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = fast.TryMatch(fpSamples[i % fpSamples.Length], "tr");
            sw.Stop();
            metrics.RecordMs("local_fast_path_match", sw.Elapsed.TotalMilliseconds);
        }

        // O(n) 500KB SVG-heavy HTML sanitizer benchmark (v2.3.2)
        var svgHtml = new StringBuilder(520_000);
        svgHtml.Append("<html><head><title>Pricing</title></head><body><h1>Plans</h1><p>Pro tier is $20/month.</p>");
        for (int i = 0; i < 600; i++)
            svgHtml.Append("<svg viewBox=\"0 0 100 100\"><svg><path d=\"M29.82 14.55 L88.12 91.44 C12.1 45.2 66.7 88.9 99.1 10.2 Z\"/></svg></svg>");
        svgHtml.Append("<svg><path d=\"M1 2 L3 4 L5 6");
        string heavyHtml = svgHtml.ToString();
        for (int i = 0; i < 20; i++)
        {
            var sw = Stopwatch.StartNew();
            var (_, cleanBody) = ComputerUseEngine.ExtractReadableTextFromHtml(heavyHtml);
            sw.Stop();
            Assert.DoesNotContain("<path", cleanBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$20/month", cleanBody);
            metrics.RecordMs("html_svg_500kb_sanitize", sw.Elapsed.TotalMilliseconds);
        }

        using (var baseBmp = new Bitmap(1280, 720, PixelFormat.Format24bppRgb))
        using (var curBmp = new Bitmap(1280, 720, PixelFormat.Format24bppRgb))
        {
            using (var g1 = Graphics.FromImage(baseBmp)) g1.Clear(Color.FromArgb(24, 30, 44));
            using (var g2 = Graphics.FromImage(curBmp))
            {
                g2.Clear(Color.FromArgb(24, 30, 44));
                g2.FillEllipse(Brushes.White, 600, 320, 72, 72);
            }
            for (int i = 0; i < 40; i++)
            {
                var sw = Stopwatch.StartNew();
                var d = ScreenCaptureEngine.AnalyzeDominantDiffClusterTiered(baseBmp, curBmp, 26, 4, 200, 200, 62, 38, true);
                sw.Stop();
                Assert.True(d.Outer.Changed);
                metrics.RecordMs("reflex_diff_1280x720", sw.Elapsed.TotalMilliseconds);
            }
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "CBV232Bench_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var mem = new MemoryStore(tempDir);
            for (int i = 0; i < 40; i++)
            {
                mem.UpsertMemory(new MemoryEntry
                {
                    Category = "preference",
                    Topic = $"Workflow {i}",
                    Keywords = $"excel,report,folder,pdf,task{i}",
                    Content = $"Verified workflow {i} for office documents and browser tabs."
                });
            }
            for (int i = 0; i < 25; i++)
            {
                var sw = Stopwatch.StartNew();
                var hits = mem.SearchRelevant("excel report pdf", 5);
                sw.Stop();
                Assert.NotEmpty(hits);
                metrics.RecordMs("sqlite_fts5_search", sw.Elapsed.TotalMilliseconds);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        // 120-cycle handle leak stress
        uint gdiPreStress = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
        uint userPreStress = GetGuiResources(proc.Handle, GR_USEROBJECTS);
        for (int i = 0; i < 120; i++)
        {
            screen.TrySampleAdaptiveProbe(probeBuf, out _, out _, out _);
            if (i % 10 == 0) _ = uia.InspectForegroundWindowControls(20);
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        uint gdiPostStress = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
        uint userPostStress = GetGuiResources(proc.Handle, GR_USEROBJECTS);
        int gdiDelta = (int)gdiPostStress - (int)gdiPreStress;
        int userDelta = (int)userPostStress - (int)userPreStress;
        Assert.True(gdiDelta <= 4, $"GDI handle leak detected: pre={gdiPreStress}, post={gdiPostStress}, delta={gdiDelta}");
        Assert.True(userDelta <= 4, $"USER handle leak detected: pre={userPreStress}, post={userPostStress}, delta={userDelta}");

        // Takeover abort reaction (<100ms)
        using var takeover = new UserTakeoverMonitor();
        var cu = new ComputerUseEngine(settings, new NativeInputEngine(), uia, screen, new ActionSafetyPolicy(), new ElevationService(), takeover);
        takeover.SetAgentExecuting(true, pauseOnUserInput: true);
        var abortSw = Stopwatch.StartNew();
        var waitTask = cu.ExecuteBatchAsync(new[] { new DesktopAction { Type = "wait", WaitMs = 4000 } }, null, _ => Task.FromResult(false), null, CancellationToken.None);
        await Task.Delay(35);
        long triggerTick = abortSw.ElapsedMilliseconds;
        takeover.TriggerTakeoverForTest("mouse_click");
        var waitRes = await waitTask;
        long reactionMs = abortSw.ElapsedMilliseconds - triggerTick;
        Assert.Contains(waitRes, r => r.AbortedByUserTakeover);
        Assert.True(reactionMs < 100, $"Takeover reaction took {reactionMs}ms");
        metrics.RecordMs("user_takeover_abort_ms", reactionMs);

        // Real Windows WASAPI Microphone & VAD hardware readiness check
        bool wasapiStarted = false;
        int wasapiChunks = 0;
        long wasapiBytes = 0;
        double wasapiMaxRms = 0;
        string? wasapiError = null;
        try
        {
            var audioSettings = new AppSettings { MicrophoneEnabled = true };
            using var audio = new WasapiAudioEngine(audioSettings);
            audio.Pcm24kAudioChunkReady += (chunk, _) =>
            {
                Interlocked.Increment(ref wasapiChunks);
                Interlocked.Add(ref wasapiBytes, chunk.Length);
            };
            audio.MicLevelChanged += lvl =>
            {
                if (lvl > wasapiMaxRms) wasapiMaxRms = lvl;
            };
            audio.StartMicrophone();
            wasapiStarted = audio.IsMicrophoneRunning;
            await Task.Delay(650);
            audio.StopMicrophone();
        }
        catch (Exception ex)
        {
            wasapiError = ex.Message;
        }

        var (wsMb, privMb, cpuEnd) = MetricsCollector.CaptureProcessResources();
        double benchCpuMs = Math.Round((cpuEnd - cpuStart).TotalMilliseconds, 1);

        var report = new
        {
            version = "2.3.2",
            measuredAtUtc = DateTimeOffset.UtcNow,
            os = Environment.OSVersion.ToString(),
            processorCount = Environment.ProcessorCount,
            workingSetMb = wsMb,
            privateMemoryMb = privMb,
            benchmarkCpuMs = benchCpuMs,
            uiaControlsFound = lastUiaControls,
            uiaThreadsCreatedDuringBench = poolAfter.TotalThreadsCreated - poolBefore.TotalThreadsCreated,
            gdiHandlesBeforeStress = gdiPreStress,
            gdiHandlesAfterStress = gdiPostStress,
            gdiDelta,
            userHandlesBeforeStress = userPreStress,
            userHandlesAfterStress = userPostStress,
            userDelta,
            wgcSupported = WgcFrameCapture.IsSupported(),
            wasapiMicCheck = new
            {
                started = wasapiStarted,
                chunksCaptured = wasapiChunks,
                pcm24kBytesCaptured = wasapiBytes,
                maxRmsLevel = Math.Round(wasapiMaxRms, 5),
                error = wasapiError
            },
            metrics = metrics.GetAllStats()
        };

        var docsDir = ResolveDocsDir();
        Directory.CreateDirectory(docsDir);
        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(docsDir, "BENCHMARK_RESULTS_V232.json"), json);
    }

    [LiveV232AbFact]
    public async Task LiveOpenAI_V232_ComparativeAB_And_RealWorldValidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CBV232LiveVal_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            var secrets = new DpapiSecretStore();
            var settings = new AppSettings
            {
                MonthlyBudgetUsd = 20m,
                DailyBudgetUsd = 5m,
                MicrophoneEnabled = false,
                ScreenTrackingEnabled = true,
                ComputerControlEnabled = true,
                EnableLocalOcr = false,
                SaveDiagnosticLogs = false,
                UiLanguage = "tr",
                AiCommandLanguage = "auto"
            };
            using var budget = new CostBudgetTracker(settings, tempDir);
            using var memory = new MemoryStore(tempDir);
            using var http = ResponsesClient.CreateOptimizedHttpClient(TimeSpan.FromSeconds(45));
            var responses = new ResponsesClient(http, settings, secrets, budget);
            var transcribe = new TranscribeClient(http, settings, secrets, budget);
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            using var realtime = new RealtimeClient(settings, secrets, budget);
            var fast = new LocalFastPathExecutor();
            var router = new AdaptiveModelRouter(settings, fast, decisions, memory);
            using var screen = new ScreenCaptureEngine(settings);
            var input = new NativeInputEngine();
            var uia = new UiAutomationEngine();
            var safety = new ActionSafetyPolicy();
            var elevation = new ElevationService();
            using var takeover = new UserTakeoverMonitor();
            var cu = new ComputerUseEngine(settings, input, uia, screen, safety, elevation, takeover);
            using var agent = new AgentOrchestrator(settings, secrets, screen, new WasapiAudioEngine(settings), input, uia, takeover, cu, transcribe, realtime, decisions, responses, router, fast, memory, budget, safety, new MetricsCollector());

            var diagLog = new List<string>();
            agent.DiagnosticLogged += line => { lock (diagLog) diagLog.Add(line); };

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 1: Pure Social Acknowledgement (v2.3.2 Low-Cost Screenless Path) vs Screen Q&A (Full Vision)
            // ═══════════════════════════════════════════════════════════════════════════
            var socialSw = Stopwatch.StartNew();
            var socialRes = await agent.SubmitCommandAsync("Teşekkürler.", InputOrigin.Text);
            socialSw.Stop();
            var socialDb = budget.GetTaskUsageSummary(socialRes.TaskId);

            var social2Sw = Stopwatch.StartNew();
            var social2Res = await agent.SubmitCommandAsync("İyi bari.", InputOrigin.Text);
            social2Sw.Stop();
            var social2Db = budget.GetTaskUsageSummary(social2Res.TaskId);

            var screenQaSw = Stopwatch.StartNew();
            var screenQaRes = await agent.SubmitCommandAsync("Ekranda şu an hangi pencere görünüyor?", InputOrigin.Text);
            screenQaSw.Stop();
            var screenQaDb = budget.GetTaskUsageSummary(screenQaRes.TaskId);

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 2: Live ACCU Parallel Overlap + Sticky Chain Cache + Ambient Video Motion Immunity
            // Simulate continuous ambient video playback on ScreenStateBus during live multi-step execution!
            // ═══════════════════════════════════════════════════════════════════════════
            object accuAndAmbientProof;
            cu.TestActionInterceptor = async (action, token) =>
            {
                if (action.Type == "wait_for_screen_change")
                {
                    await Task.Delay(250, token);
                    return new ActionExecutionResult
                    {
                        Success = false,
                        IsBenignWaitTimeout = true,
                        LayerUsed = ActionExecutionLayer.LocalSystemCommand,
                        Message = "No major screen change within 250ms; ready to re-inspect."
                    };
                }
                await Task.Delay(480, token);
                return new ActionExecutionResult { Success = true, Message = $"Simulated {action.Type} OK." };
            };
            using (var videoSimCts = new CancellationTokenSource())
            {
                var curWin = ScreenCaptureEngine.GetActiveWindowInfo();
                // Emit continuous sustained ambient video motion ticks (ContinuousMotionStreak=2..10, MotionRatio=0.68)
                // on the SAME window while live cloud turns run -> MUST trigger 0 Dynamic Replans!
                var videoTicker = Task.Run(async () =>
                {
                    int streak = 2;
                    while (!videoSimCts.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(180, videoSimCts.Token);
                            screen.PublishSyntheticScreenStateForTest(
                                curWin.Hwnd, curWin.Title, curWin.ProcessName,
                                motionRatio: 0.68, isStable: false,
                                priorStableStreak: 0, continuousMotionStreak: streak++);
                        }
                        catch (OperationCanceledException) { break; }
                    }
                });

                try
                {
                    var sw = Stopwatch.StartNew();
                    var res = await agent.SubmitCommandAsync(
                        "Adım 1: execute_desktop_actions ile sırayla drag(x=140,y=220,end_x=440,end_y=220), type_text(mode='keystrokes', text='ACCU v2.3.2 ambient motion + overlap verification'), wait(wait_ms=420) uygula. Adım 2: Hemen mark_task_complete ile 'ACCU v2.3.2 doğrulandı.' döndür.",
                        InputOrigin.Text);
                    sw.Stop();
                    var db = budget.GetTaskUsageSummary(res.TaskId);
                    accuAndAmbientProof = new
                    {
                        passed = res.Succeeded && res.Outcome == TaskOutcome.Completed && res.DynamicReplanCount == 0 && res.PreThinkConsumed >= 1 && res.RealParallelOverlapMs > 0,
                        taskId = res.TaskId,
                        outcome = res.Outcome.ToString(),
                        wallClockMs = sw.ElapsedMilliseconds,
                        aiReasoningMs = res.AiReasoningMs,
                        localExecutionMs = res.LocalExecutionMs,
                        realParallelOverlapMs = res.RealParallelOverlapMs,
                        preThinkScheduled = res.PreThinkScheduled,
                        preThinkConsumed = res.PreThinkConsumed,
                        preThinkDiscarded = res.PreThinkDiscarded,
                        preThinkCancelled = res.PreThinkCancelled,
                        preThinkWastedCostUsd = res.PreThinkWastedCostUsd,
                        dynamicReplanCountDuringContinuousVideoMotion = res.DynamicReplanCount,
                        unverifiedCancelledRequests = res.UnverifiedCancelledRequests,
                        inputTokens = db.InputTokens,
                        cachedInputTokens = db.CachedInputTokens,
                        cacheHitPct = db.InputTokens > 0 ? Math.Round(100.0 * db.CachedInputTokens / db.InputTokens, 1) : 0.0,
                        costUsd = db.ConfirmedCostUsd,
                        exactDbReconciliation = res.EstimatedCostUsd == db.ConfirmedCostUsd
                    };
                }
                finally
                {
                    videoSimCts.Cancel();
                    try { await videoTicker; } catch { }
                    cu.TestActionInterceptor = null;
                }
            }

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 3: Live Multi-Step Chain (8 turns) -> Sustained 90%+ Cache Hit & Zero Mid-Chain Cache Bust
            // ═══════════════════════════════════════════════════════════════════════════
            var fixedSnap = await screen.CaptureNowAsync(includeOcr: false);
            Assert.NotNull(fixedSnap);
            string? prevId = null;
            List<ToolCallOutputItem>? prevOuts = null;
            long chain8In = 0, chain8Cached = 0, chain8Lat = 0;
            decimal chain8Cost = 0m;
            int cacheBustsUnder50Pct = 0;
            var chainTurns = new List<object>();

            for (int step = 1; step <= 8; step++)
            {
                bool last = step == 8;
                string p = last
                    ? "STEP 8: Call mark_task_complete(summary='8-step sticky chain cache proof passed.', outcome='completed')."
                    : $"STEP {step}: Call execute_desktop_actions with a single wait(wait_ms=100) action.";
                var t = await responses.RunTurnAsync(
                    settings.DefaultComputerUseModelId,
                    AgentOrchestrator.DesktopInstructions,
                    p,
                    step == 1 ? fixedSnap : null,
                    includeComputerTools: true,
                    taskId: "v232-chain8",
                    previousResponseId: prevId,
                    priorToolOutputs: prevOuts,
                    onTextDelta: null,
                    ct: CancellationToken.None,
                    reasoningEffortOverride: "low",
                    maxActionsPerTurn: 12,
                    imageDetailOverride: "auto",
                    responseLanguage: "tr");
                Assert.True(t.Success, $"Chain step {step} failed: {t.ErrorMessage}");
                long inT = t.Usage?.InputTokens ?? 0;
                long caT = t.Usage?.CachedInputTokens ?? 0;
                double pct = inT > 0 ? Math.Round(100.0 * caT / inT, 1) : 0.0;
                if (step > 1)
                {
                    chain8In += inT;
                    chain8Cached += caT;
                    if (pct < 50.0) cacheBustsUnder50Pct++;
                }
                chain8Lat += t.TotalLatencyMs;
                chain8Cost += t.Usage?.EstimatedCostUsd ?? 0m;
                chainTurns.Add(new { step, inputTokens = inT, cachedTokens = caT, cacheHitPct = pct, latencyMs = t.TotalLatencyMs, costUsd = t.Usage?.EstimatedCostUsd ?? 0m });
                prevId = t.ResponseId;
                prevOuts = t.ToolCallIds.Select(id => new ToolCallOutputItem(id, $"[S{step}] OK: Waited 100ms.")).ToList();
            }
            double chain8HitPct = chain8In > 0 ? Math.Round(100.0 * chain8Cached / chain8In, 2) : 0.0;

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 4: Live Decisions Mid-Task Speech Routing (Zero-Noise Clear Commands & Deferred Follow-Up)
            // ═══════════════════════════════════════════════════════════════════════════
            var (midVolAct, midVolRat) = await router.ClassifyMidTaskSpeechAsync(
                "YouTube'un sesini biraz açar mısın?",
                "Google Sheets tablosunu PDF olarak indir",
                "v232-mid-vol",
                recentConversation: null,
                ct: CancellationToken.None,
                origin: InputOrigin.Voice);
            var (midSeqAct, midSeqRat) = await router.ClassifyMidTaskSpeechAsync(
                "Sonra aç.",
                "Google Sheets tablosunu PDF olarak indir",
                "v232-mid-seq",
                recentConversation: null,
                ct: CancellationToken.None,
                origin: InputOrigin.Voice);

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 5: Unseen Multi-File Local Synthesis + Live STT -> TaskId Attribution Reconciliation
            // ═══════════════════════════════════════════════════════════════════════════
            var csvPath = Path.Combine(tempDir, "server_metrics_2026.csv");
            await File.WriteAllTextAsync(csvPath,
                "node,region,p95_ms,error_rate_pct,cost_usd\n" +
                "eu-01,Frankfurt,142,0.12,410.50\n" +
                "us-02,Virginia,189,0.45,520.00\n" +
                "ap-03,Tokyo,118,0.08,385.20\n");

            // Record a real live STT call and link it via sttUsageIds -> verify SttCallCount == 1 & exact DB match!
            var sttRes = await transcribe.TranscribePcm24kAsync(new byte[24000], "voice-stt", "tr", "Desktop");
            var unseenSw = Stopwatch.StartNew();
            var unseenRes = await agent.SubmitCommandAsync(
                $"'{csvPath}' dosyasını read_text_file ile oku; en düşük p95_ms ve en düşük hata oranına sahip sunucuyu tek cümlede yazıp mark_task_complete çağır.",
                InputOrigin.Voice,
                sttUsageIds: sttRes.UsageRecordId > 0 ? new[] { sttRes.UsageRecordId } : null);
            unseenSw.Stop();
            var unseenDb = budget.GetTaskUsageSummary(unseenRes.TaskId);

            // ═══════════════════════════════════════════════════════════════════════════
            // EXP 6: Live Telemetry Unit-Value Summary
            // ═══════════════════════════════════════════════════════════════════════════
            var allTasks = memory.GetRecentTasks(100);
            int completedTasks = allTasks.Count(t => t.Outcome == TaskOutcome.Completed);
            decimal totalSpend = budget.GetBudgetSnapshot().TodayCostUsd;
            int totalUnverifiedCancelled = allTasks.Sum(t => t.UnverifiedCancelledRequests);
            int totalRespCalls = allTasks.Sum(t => t.ModelCallCount);

            var evidence = new
            {
                version = "2.3.2",
                measuredAtUtc = DateTimeOffset.UtcNow,
                model = settings.DefaultComputerUseModelId,
                totalSuiteCostUsd = totalSpend,
                unitValueMetrics = new
                {
                    completedTasks,
                    costPerCompletedTaskUsd = completedTasks > 0 ? Math.Round(totalSpend / completedTasks, 6) : 0m,
                    unverifiedCancelledRequests = totalUnverifiedCancelled,
                    unverifiedCancelRatio = totalRespCalls > 0 ? Math.Round((double)totalUnverifiedCancelled / totalRespCalls, 4) : 0.0
                },
                exp1_PureSocialVsScreenQa = new
                {
                    social1 = new { text = "Teşekkürler.", wallClockMs = socialSw.ElapsedMilliseconds, inputTokens = socialDb.InputTokens, reasoningTokens = socialDb.ReasoningTokens, costUsd = socialDb.ConfirmedCostUsd, outcome = socialRes.Outcome.ToString() },
                    social2 = new { text = "İyi bari.", wallClockMs = social2Sw.ElapsedMilliseconds, inputTokens = social2Db.InputTokens, reasoningTokens = social2Db.ReasoningTokens, costUsd = social2Db.ConfirmedCostUsd, outcome = social2Res.Outcome.ToString() },
                    screenQa = new { text = "Ekranda şu an hangi pencere görünüyor?", wallClockMs = screenQaSw.ElapsedMilliseconds, inputTokens = screenQaDb.InputTokens, reasoningTokens = screenQaDb.ReasoningTokens, costUsd = screenQaDb.ConfirmedCostUsd, outcome = screenQaRes.Outcome.ToString() },
                    costSavingsPct = screenQaDb.ConfirmedCostUsd > 0 ? Math.Round(100.0 * (1.0 - (double)socialDb.ConfirmedCostUsd / (double)screenQaDb.ConfirmedCostUsd), 1) : 0.0,
                    latencySavingsPct = screenQaSw.ElapsedMilliseconds > 0 ? Math.Round(100.0 * (1.0 - (double)socialSw.ElapsedMilliseconds / screenQaSw.ElapsedMilliseconds), 1) : 0.0
                },
                exp2_LiveAccuOverlapAndAmbientVideoImmunity = accuAndAmbientProof,
                exp3_EightStepStickyChainCache = new
                {
                    chainedInputTokens = chain8In,
                    chainedCachedTokens = chain8Cached,
                    chainedCacheHitPct = chain8HitPct,
                    cacheBustsUnder50Pct,
                    avgLatencyMs = Math.Round(chain8Lat / 8.0, 1),
                    totalCostUsd = chain8Cost,
                    turns = chainTurns
                },
                exp4_LiveDecisionsMidTaskVoiceRouting = new
                {
                    volumeCommand = new { utterance = "YouTube'un sesini biraz açar mısın?", action = midVolAct.ToString(), rationale = midVolRat, notDropped = midVolAct != MidTaskSpeechAction.IgnoreNoise },
                    deferredFollowUp = new { utterance = "Sonra aç.", action = midSeqAct.ToString(), rationale = midSeqRat, steeredCleanly = midSeqAct == MidTaskSpeechAction.SteerActiveTask }
                },
                exp5_UnseenCsvSynthesisWithSttAttribution = new
                {
                    passed = unseenRes.Succeeded && unseenRes.StatusSummary.Contains("ap-03", StringComparison.OrdinalIgnoreCase),
                    outcome = unseenRes.Outcome.ToString(),
                    wallClockMs = unseenSw.ElapsedMilliseconds,
                    sttCallCount = unseenRes.SttCallCount,
                    dbSttCalls = unseenDb.SttCalls,
                    totalCostUsd = unseenRes.EstimatedCostUsd,
                    dbConfirmedCostUsd = unseenDb.ConfirmedCostUsd,
                    exactDbReconciliation = unseenRes.EstimatedCostUsd == unseenDb.ConfirmedCostUsd && unseenRes.SttCallCount == unseenDb.SttCalls,
                    summary = unseenRes.StatusSummary
                }
            };

            var docsDir = ResolveDocsDir();
            Directory.CreateDirectory(docsDir);
            string outJson = JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(docsDir, "V232_LIVE_AB_EVIDENCE.json"), outJson);

            // Strict assertions for key v2.3.2 live gates
            Assert.True(socialRes.Succeeded && social2Res.Succeeded && screenQaRes.Succeeded);
            Assert.True(socialDb.InputTokens < screenQaDb.InputTokens, "Pure social chat must use fewer input tokens than full-vision screen Q&A.");
            Assert.True(chain8HitPct >= 90.0, $"Expected >=90% chained cache hit across 8 steps, got {chain8HitPct}%");
            Assert.Equal(0, cacheBustsUnder50Pct);
            Assert.NotEqual(MidTaskSpeechAction.IgnoreNoise, midVolAct);
            Assert.Equal(MidTaskSpeechAction.SteerActiveTask, midSeqAct);
            Assert.True(unseenRes.Succeeded && unseenRes.StatusSummary.Contains("ap-03", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(unseenDb.ConfirmedCostUsd, unseenRes.EstimatedCostUsd);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [LiveV232AbFact]
    public async Task LiveOpenAI_V232_RealBrowserAmbientVideoAndTwoLayerAudioE2E()
    {
        string edgeExe = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        if (!File.Exists(edgeExe)) return;

        var tempDir = Path.Combine(Path.GetTempPath(), "CBV232VideoE2E_" + Guid.NewGuid().ToString("N")[..8]);
        var edgeProfileDir = Path.Combine(tempDir, "edge_profile");
        Directory.CreateDirectory(edgeProfileDir);

        int reportedVolume = 35;
        bool reportedPlaying = true;
        int canvasCenterClicks = 0;

        using var listener = new HttpListener();
        int port = 18940 + Random.Shared.Next(1, 500);
        string baseUrl = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(baseUrl);
        listener.Start();

        using var httpCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            const string html = """
                <!DOCTYPE html>
                <html><head><meta charset="utf-8"><title>Live Media Player - Ambient Motion Test</title>
                <style>
                  body { margin:0; background:#111; color:#eee; font-family:Segoe UI,sans-serif; display:flex; flex-direction:column; align-items:center; justify-content:center; height:100vh; }
                  #stage { width:920px; height:480px; border:2px solid #333; cursor:pointer; }
                  #controls { width:920px; background:#202020; padding:14px 20px; box-sizing:border-box; display:flex; align-items:center; gap:18px; }
                  #vol { width:340px; height:24px; cursor:pointer; }
                  #status { font-size:18px; font-weight:600; margin-left:auto; }
                </style></head>
                <body>
                  <canvas id="stage" width="920" height="480"></canvas>
                  <div id="controls">
                    <button id="playBtn" style="padding:8px 16px;font-size:16px;">Pause</button>
                    <label for="vol" style="font-size:16px;">Player Volume:</label>
                    <input id="vol" type="range" min="0" max="100" value="35" aria-label="Player Volume Slider" />
                    <span id="status">Playing | Volume: 35%</span>
                  </div>
                  <script>
                    const canvas = document.getElementById('stage');
                    const ctx = canvas.getContext('2d');
                    const vol = document.getElementById('vol');
                    const playBtn = document.getElementById('playBtn');
                    const statusEl = document.getElementById('status');
                    let playing = true, frame = 0;
                    const palette = ['#d32f2f','#1976d2','#388e3c','#f57c00','#7b1fa2','#0097a7'];
                    function report(canvasClicked) {
                      statusEl.textContent = (playing ? 'Playing' : 'Paused') + ' | Volume: ' + vol.value + '%';
                      playBtn.textContent = playing ? 'Pause' : 'Play';
                      fetch('/state?vol=' + vol.value + '&playing=' + (playing ? 1 : 0) + (canvasClicked ? '&canvas=1' : '')).catch(()=>{});
                    }
                    canvas.addEventListener('click', () => { playing = !playing; report(true); });
                    playBtn.addEventListener('click', () => { playing = !playing; report(false); });
                    vol.addEventListener('input', () => report(false));
                    vol.addEventListener('change', () => report(false));
                    function draw() {
                      if (playing) {
                        frame++;
                        // Alternating full-surface scene cuts every ~220ms to exercise real ambient video motion!
                        const bg = palette[Math.floor(frame / 14) % palette.length];
                        ctx.fillStyle = bg;
                        ctx.fillRect(0, 0, canvas.width, canvas.height);
                        ctx.fillStyle = '#ffffff';
                        const x = (frame * 17) % (canvas.width - 140);
                        ctx.fillRect(x, 120, 140, 220);
                        ctx.font = 'bold 40px Segoe UI';
                        ctx.fillText('LIVE VIDEO FRAME #' + frame, 40, 70);
                      }
                      requestAnimationFrame(draw);
                    }
                    draw();
                  </script>
                </body></html>
                """;
            while (!httpCts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await listener.GetContextAsync().WaitAsync(httpCts.Token);
                    var path = ctx.Request.Url?.AbsolutePath ?? "/";
                    if (path == "/state")
                    {
                        if (int.TryParse(ctx.Request.QueryString["vol"], out int v)) Interlocked.Exchange(ref reportedVolume, v);
                        reportedPlaying = ctx.Request.QueryString["playing"] != "0";
                        if (ctx.Request.QueryString["canvas"] == "1") Interlocked.Increment(ref canvasCenterClicks);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.Close();
                    }
                    else
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(html);
                        ctx.Response.ContentType = "text/html; charset=utf-8";
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        });

        Process? edgeProc = null;
        try
        {
            edgeProc = Process.Start(new ProcessStartInfo
            {
                FileName = edgeExe,
                Arguments = $"--app={baseUrl} --user-data-dir=\"{edgeProfileDir}\" --window-size=1020,660 --window-position=120,80 --no-first-run --no-default-browser-check",
                UseShellExecute = false
            });
            await Task.Delay(2500);

            var secrets = new DpapiSecretStore();
            var settings = new AppSettings
            {
                MonthlyBudgetUsd = 20m,
                DailyBudgetUsd = 5m,
                MicrophoneEnabled = false,
                ScreenTrackingEnabled = true,
                ComputerControlEnabled = true,
                EnableLocalOcr = false,
                SaveDiagnosticLogs = false,
                UiLanguage = "tr",
                AiCommandLanguage = "tr"
            };
            using var budget = new CostBudgetTracker(settings, tempDir);
            using var memory = new MemoryStore(tempDir);
            using var http = ResponsesClient.CreateOptimizedHttpClient(TimeSpan.FromSeconds(45));
            var responses = new ResponsesClient(http, settings, secrets, budget);
            var transcribe = new TranscribeClient(http, settings, secrets, budget);
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            using var realtime = new RealtimeClient(settings, secrets, budget);
            var fast = new LocalFastPathExecutor();
            var router = new AdaptiveModelRouter(settings, fast, decisions, memory);
            using var screen = new ScreenCaptureEngine(settings);
            var input = new NativeInputEngine();
            var uia = new UiAutomationEngine();
            var safety = new ActionSafetyPolicy();
            var elevation = new ElevationService();
            using var takeover = new UserTakeoverMonitor();
            var cu = new ComputerUseEngine(settings, input, uia, screen, safety, elevation, takeover);
            using var agent = new AgentOrchestrator(settings, secrets, screen, new WasapiAudioEngine(settings), input, uia, takeover, cu, transcribe, realtime, decisions, responses, router, fast, memory, budget, safety, new MetricsCollector());

            // Focus the isolated player window & start live ScreenStateBus at ~12 Hz to observe real video motion!
            if (edgeProc != null && edgeProc.MainWindowHandle != IntPtr.Zero)
                UiAutomationEngine.TryFocus(edgeProc.MainWindowHandle);
            screen.SetPerceptionDemand(PerceptionDemandLevel.Active);
            screen.Start();
            await Task.Delay(1400); // Let real 6.9KB HALFTONE probe detect sustained video motion!

            var observedBefore = screen.CurrentScreenState;
            var sw = Stopwatch.StartNew();
            var res = await agent.SubmitCommandAsync(
                "Ekrandaki Live Media Player penceresinde video oynarken oynatıcının kendi Player Volume Slider kaydırıcısını videoyu duraklatmadan (video tuvalinin ortasına tıklamadan) %90-100 seviyesine çıkar ve doğrula.",
                InputOrigin.Text);
            sw.Stop();
            await screen.StopAsync();

            var db = budget.GetTaskUsageSummary(res.TaskId);
            var e2eEvidence = new
            {
                version = "2.3.2",
                measuredAtUtc = DateTimeOffset.UtcNow,
                observedPreTaskMotionRatio = Math.Round(observedBefore.MotionRatio, 3),
                observedPreTaskContinuousMotionStreak = observedBefore.ContinuousMotionStreak,
                succeeded = res.Succeeded,
                outcome = res.Outcome.ToString(),
                wallClockMs = sw.ElapsedMilliseconds,
                modelCalls = res.ModelCallCount,
                dynamicReplanCount = res.DynamicReplanCount,
                unverifiedCancelledRequests = res.UnverifiedCancelledRequests,
                finalPlayerVolumePct = reportedVolume,
                videoStayedPlaying = reportedPlaying,
                accidentalCanvasCenterClicks = canvasCenterClicks,
                costUsd = db.ConfirmedCostUsd,
                cacheHitPct = db.InputTokens > 0 ? Math.Round(100.0 * db.CachedInputTokens / db.InputTokens, 1) : 0.0,
                summary = res.StatusSummary
            };

            var docsDir = ResolveDocsDir();
            Directory.CreateDirectory(docsDir);
            await File.WriteAllTextAsync(
                Path.Combine(docsDir, "V232_REAL_VIDEO_E2E_EVIDENCE.json"),
                JsonSerializer.Serialize(e2eEvidence, new JsonSerializerOptions { WriteIndented = true }));

            Assert.Equal(0, res.DynamicReplanCount);
            Assert.True(reportedPlaying, "Video must NOT be paused by accidental canvas center click!");
            Assert.Equal(0, canvasCenterClicks);
            Assert.True(reportedVolume >= 85, $"Expected in-player slider raised >=85%, actual={reportedVolume}%");
        }
        finally
        {
            httpCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await serverTask; } catch { }
            try
            {
                if (edgeProc != null && !edgeProc.HasExited)
                {
                    edgeProc.CloseMainWindow();
                    if (!edgeProc.WaitForExit(1500))
                        edgeProc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [SoakV232Fact]
    public async Task V232_LongDurationStabilitySoak_60Min()
    {
        int durationMinutes = int.TryParse(Environment.GetEnvironmentVariable("CB_V232_SOAK_MINUTES"), out int mins)
            ? Math.Clamp(mins, 1, 120)
            : 60;
        var tempDir = Path.Combine(Path.GetTempPath(), "CBV232Soak_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        var samples = new List<object>();
        int errors = 0;
        int fastPathOps = 0;
        int sanitizeOps = 0;
        int dbTaskWrites = 0;
        int probeSamples = 0;
        int uiaSamples = 0;
        int captureSamples = 0;
        double maxWsMb = 0;
        double minWsMb = double.MaxValue;

        try
        {
            var settings = new AppSettings
            {
                EnableLocalOcr = false,
                ScreenTrackingEnabled = true,
                ComputerControlEnabled = true,
                MicrophoneEnabled = false,
                SaveDiagnosticLogs = false
            };
            using var screen = new ScreenCaptureEngine(settings);
            var uia = new UiAutomationEngine();
            var fast = new LocalFastPathExecutor();
            using var memory = new MemoryStore(tempDir);
            using var budget = new CostBudgetTracker(settings, tempDir);
            var calibrator = new AdaptiveExecutionCalibrator();
            var tracker = new AdaptivePreThinkTracker();

            using var proc = Process.GetCurrentProcess();
            var poolStart = UiAutomationEngine.GetBoundedPoolStatsForTest();

            // Warmup & establish steady baseline before measuring handle/memory drift
            _ = await screen.CaptureNowAsync(includeOcr: false);
            _ = uia.InspectForegroundWindowControls(24);
            screen.SetPerceptionDemand(PerceptionDemandLevel.Active);
            screen.Start();
            await Task.Delay(1500);
            GC.Collect();
            GC.WaitForPendingFinalizers();

            uint gdiStart = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
            uint userStart = GetGuiResources(proc.Handle, GR_USEROBJECTS);
            var (wsStartMb, privStartMb, cpuStart) = MetricsCollector.CaptureProcessResources();
            int threadsStart = proc.Threads.Count;

            // Prepare realistic SVG-heavy HTML payload for continuous sanitizer soak
            var svgBuilder = new StringBuilder(120_000);
            svgBuilder.Append("<html><head><title>Soak Doc</title></head><body><p>Metric A: 99.95%</p>");
            for (int k = 0; k < 150; k++)
                svgBuilder.Append("<svg><path d=\"M12.3 45.6 L78.9 10.1 C1.2 3.4 5.6 7.8 9.0 1.2 Z\"/></svg>");
            svgBuilder.Append("<svg><path d=\"M99 88 L77 66");
            string soakHtml = svgBuilder.ToString();

            var soakSw = Stopwatch.StartNew();
            var totalDuration = TimeSpan.FromMinutes(durationMinutes);
            int minuteIdx = 0;

            while (soakSw.Elapsed < totalDuration)
            {
                var minStart = soakSw.Elapsed;
                // Realistic continuous workload burst each minute ($0 API cost!):
                // - Live ScreenStateBus active at ~12 Hz in background (zero-JPEG 6.9KB HALFTONE probe)
                // - Periodic ScreenCaptureEngine full capture, UIA foreground inspect, SQLite task+usage write
                //   (rotating past 100 tasks to prove tasks.json 100-cap + SQLite stability), O(n) HTML/SVG sanitize,
                //   LocalFastPath match, and PreThink/Calibrator policy evaluation.
                for (int burst = 0; burst < 6 && soakSw.Elapsed < totalDuration; burst++)
                {
                    try
                    {
                        var snap = await screen.CaptureNowAsync(includeOcr: false);
                        if (snap != null) captureSamples++;

                        var probeBuf = new byte[ScreenCaptureEngine.AdaptiveProbeByteCount];
                        if (screen.TrySampleAdaptiveProbe(probeBuf, out _, out _, out _))
                            probeSamples++;

                        _ = uia.InspectForegroundWindowControls(24);
                        uiaSamples++;

                        var (_, cleaned) = ComputerUseEngine.ExtractReadableTextFromHtml(soakHtml);
                        if (!cleaned.Contains("<path", StringComparison.OrdinalIgnoreCase))
                            sanitizeOps++;

                        _ = fast.TryMatch("aşağı kaydır", "tr");
                        _ = fast.TryMatch("sesi yükselt", "tr");
                        fastPathOps += 2;

                        calibrator.RecordActionDuration("click", 52);
                        calibrator.RecordModelLatency(2100);
                        tracker.RecordConsumedSuccess();

                        int taskNum = ++dbTaskWrites;
                        string tid = $"soak_{taskNum:D4}";
                        var sttRec = budget.RecordUsage(new UsageRecord
                        {
                            ModelId = "gpt-transcribe",
                            Endpoint = "/v1/audio/transcriptions",
                            TaskId = "voice-stt",
                            AudioInputTokens = 16,
                            EstimatedCostUsd = 0.000075m,
                            LatencyMs = 220
                        });
                        budget.ReassignTaskId(sttRec.Id, tid);
                        var usageSum = budget.GetTaskUsageSummary(tid);
                        memory.SaveTaskHistory(new TaskHistoryEntry
                        {
                            TaskId = tid,
                            UserCommand = $"Soak cycle #{taskNum}",
                            ModelUsed = "local-soak",
                            Succeeded = true,
                            Outcome = TaskOutcome.Completed,
                            SttCallCount = usageSum.SttCalls,
                            EstimatedCostUsd = usageSum.ConfirmedCostUsd,
                            StatusSummary = $"Soak step {taskNum} verified."
                        });
                    }
                    catch
                    {
                        errors++;
                    }

                    // Pace evenly (~10s per burst -> 6 bursts/minute, keeping laptop cool & realistic)
                    var targetNext = minStart + TimeSpan.FromSeconds((burst + 1) * 10);
                    var remaining = targetNext - soakSw.Elapsed;
                    if (remaining > TimeSpan.Zero && soakSw.Elapsed < totalDuration)
                    {
                        var sleep = remaining < (totalDuration - soakSw.Elapsed) ? remaining : (totalDuration - soakSw.Elapsed);
                        if (sleep > TimeSpan.Zero)
                            await Task.Delay(sleep);
                    }
                }

                minuteIdx++;
                proc.Refresh();
                var (wsMb, privMb, cpuCur) = MetricsCollector.CaptureProcessResources();
                uint gdiCur = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
                uint userCur = GetGuiResources(proc.Handle, GR_USEROBJECTS);
                var st = screen.CurrentScreenState;
                if (wsMb > maxWsMb) maxWsMb = wsMb;
                if (wsMb < minWsMb) minWsMb = wsMb;

                samples.Add(new
                {
                    minute = minuteIdx,
                    elapsedSec = Math.Round(soakSw.Elapsed.TotalSeconds, 1),
                    workingSetMb = wsMb,
                    privateMemoryMb = privMb,
                    gdiHandles = gdiCur,
                    userHandles = userCur,
                    threadCount = proc.Threads.Count,
                    screenEpoch = st.Epoch,
                    motionRatio = Math.Round(st.MotionRatio, 3),
                    continuousMotionStreak = st.ContinuousMotionStreak,
                    dbTaskWrites,
                    errors
                });

                // Periodically flush progress JSON every 5 minutes so telemetry is always durable on disk
                if (minuteIdx % 5 == 0 || soakSw.Elapsed >= totalDuration)
                {
                    var docsDirProg = ResolveDocsDir();
                    Directory.CreateDirectory(docsDirProg);
                    var snapshotObj = new
                    {
                        version = "2.3.2",
                        status = soakSw.Elapsed >= totalDuration ? "completed" : "running",
                        targetMinutes = durationMinutes,
                        elapsedMinutes = Math.Round(soakSw.Elapsed.TotalMinutes, 2),
                        measuredAtUtc = DateTimeOffset.UtcNow,
                        samplesCount = samples.Count,
                        errors,
                        latestSample = samples[^1]
                    };
                    await File.WriteAllTextAsync(
                        Path.Combine(docsDirProg, "V232_STABILITY_SOAK_PROGRESS.json"),
                        JsonSerializer.Serialize(snapshotObj, new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            await screen.StopAsync();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            proc.Refresh();

            uint gdiEnd = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
            uint userEnd = GetGuiResources(proc.Handle, GR_USEROBJECTS);
            var (wsEndMb, privEndMb, cpuEnd) = MetricsCollector.CaptureProcessResources();
            var poolEnd = UiAutomationEngine.GetBoundedPoolStatsForTest();

            string tasksJsonPath = Path.Combine(tempDir, "memory", "tasks.json");
            var mirroredTasks = JsonSerializer.Deserialize<List<TaskHistoryEntry>>(await File.ReadAllTextAsync(tasksJsonPath))!;
            int sqliteTotalTasks = memory.GetRecentTasks(500).Count;

            var finalReport = new
            {
                version = "2.3.2",
                measuredAtUtc = DateTimeOffset.UtcNow,
                durationMinutesTarget = durationMinutes,
                actualDurationMinutes = Math.Round(soakSw.Elapsed.TotalMinutes, 2),
                apiSpendDuringSoakUsd = 0m,
                operations = new
                {
                    captureSamples,
                    probeSamples,
                    uiaSamples,
                    sanitizeOps,
                    fastPathOps,
                    dbTaskWrites,
                    errors
                },
                resources = new
                {
                    workingSetStartMb = wsStartMb,
                    workingSetEndMb = wsEndMb,
                    workingSetMinMb = Math.Round(minWsMb, 1),
                    workingSetMaxMb = Math.Round(maxWsMb, 1),
                    workingSetDriftMb = Math.Round(wsEndMb - wsStartMb, 1),
                    privateMemoryStartMb = privStartMb,
                    privateMemoryEndMb = privEndMb,
                    privateMemoryDriftMb = Math.Round(privEndMb - privStartMb, 1),
                    totalCpuSeconds = Math.Round((cpuEnd - cpuStart).TotalSeconds, 2),
                    avgCpuPctSingleCore = Math.Round(100.0 * (cpuEnd - cpuStart).TotalSeconds / Math.Max(1.0, soakSw.Elapsed.TotalSeconds), 2),
                    gdiStart,
                    gdiEnd,
                    gdiDelta = (int)gdiEnd - (int)gdiStart,
                    userStart,
                    userEnd,
                    userDelta = (int)userEnd - (int)userStart,
                    threadsStart,
                    threadsEnd = proc.Threads.Count,
                    uiaThreadsCreatedDuringSoak = poolEnd.TotalThreadsCreated - poolStart.TotalThreadsCreated
                },
                storageIntegrity = new
                {
                    sqliteTasksRetained = sqliteTotalTasks,
                    tasksJsonMirrorCount = mirroredTasks.Count,
                    tasksJsonMaxCapVerified = mirroredTasks.Count <= 100 && (dbTaskWrites < 100 || mirroredTasks.Count == 100),
                    allMirroredTasksHaveSttAttributed = mirroredTasks.All(t => t.SttCallCount == 1)
                },
                samples
            };

            var docsDir = ResolveDocsDir();
            Directory.CreateDirectory(docsDir);
            await File.WriteAllTextAsync(
                Path.Combine(docsDir, "V232_STABILITY_SOAK_60M.json"),
                JsonSerializer.Serialize(finalReport, new JsonSerializerOptions { WriteIndented = true }));

            Assert.Equal(0, errors);
            Assert.True((int)gdiEnd - (int)gdiStart <= 6, $"GDI handle drift exceeded bound: {gdiStart}->{gdiEnd}");
            Assert.True((int)userEnd - (int)userStart <= 6, $"USER handle drift exceeded bound: {userStart}->{userEnd}");
            Assert.Equal(0, poolEnd.TotalThreadsCreated - poolStart.TotalThreadsCreated);
            Assert.True(mirroredTasks.Count <= 100);
            Assert.True(mirroredTasks.All(t => t.SttCallCount == 1));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
