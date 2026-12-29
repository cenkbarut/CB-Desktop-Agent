using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Phase 2 (P1.1 - P1.4) verification suite:
/// - ScreenStateBus dynamic cadence (1-30 Hz) &amp; ZERO full-JPEG encodes during wait/wait_for_screen_change
/// - Direct LockBits -> SoftwareBitmap OCR (no PNG round-trip), HighResolutionTimerScope, WGC safe fallback
/// - ResponseTextFormatter regex-timeout safety
/// - diagnostics.log 5MB rotation, SQLite Dispose handle release + retention pruning, budget warning dedup
///   &amp; reservation double-count fix, LocalFastPathExecutor Turkish 'I' + negation + 500-sample latency, MetricsCollector NaN/P99
/// </summary>
public sealed class V230Phase2PerformanceAndPerceptionTests : IDisposable
{
    private readonly DirectoryInfo _work;

    public V230Phase2PerformanceAndPerceptionTests()
    {
        _work = Directory.CreateTempSubdirectory("CBV230P2");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _work.Delete(true); } catch { }
    }

    // ─── P1.1: ScreenStateBus & Zero-JPEG Wait Loops ───

    [Fact]
    public void P11_ScreenStateBus_DynamicFrequencyScalingAndLockFreeEventPublication()
    {
        Assert.Equal(500, ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Idle, PerceptionDemandLevel.Idle));
        Assert.InRange(ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Acting, PerceptionDemandLevel.Idle), 66, 100); // 10-15 Hz
        Assert.InRange(ScreenCaptureEngine.ComputeProbeIntervalMs(AgentVisualState.Acting, PerceptionDemandLevel.HighFrequency), 33, 50); // 20-30 Hz

        var settings = new AppSettings { ScreenTrackingEnabled = true, EnableLocalOcr = false };
        using var screen = new ScreenCaptureEngine(settings);

        ScreenStateSnapshot? observed = null;
        screen.ScreenStateChanged += s => observed = s;

        long epochBefore = screen.ScreenEpoch;
        screen.PublishSyntheticScreenStateForTest(new IntPtr(0x1234), "Chess - Lichess", "brave", 0.42, isStable: false);

        Assert.Equal(epochBefore + 1, screen.ScreenEpoch);
        Assert.NotNull(observed);
        Assert.Equal("Chess - Lichess", observed!.ActiveTitle);
        Assert.Equal(0.42, observed.MotionRatio, 3);
        Assert.Equal(observed.Epoch, screen.CurrentScreenState.Epoch);
    }

    [Fact]
    public async Task P11_WaitAndWaitForScreenChange_PerformZeroFullJpegEncodes()
    {
        var settings = new AppSettings { ScreenTrackingEnabled = true, ComputerControlEnabled = true, EnableLocalOcr = false };
        using var screen = new ScreenCaptureEngine(settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        var elevation = new ElevationService();
        using var takeover = new UserTakeoverMonitor();
        var cu = new ComputerUseEngine(settings, input, uia, screen, safety, elevation, takeover);

        var snap = new ScreenSnapshot
        {
            Width = 1280,
            Height = 720,
            VirtualWidth = 1920,
            VirtualHeight = 1080,
            ActiveWindowHandle = IntPtr.Zero,
            ActiveWindowTitle = "Test"
        };

        long jpegBefore = screen.FullJpegEncodeCount;
        var res = await cu.ExecuteBatchAsync(
            new[] { new DesktopAction { Type = "wait", WaitMs = 450 } },
            snap,
            _ => Task.FromResult(false),
            null,
            CancellationToken.None);

        Assert.Single(res);
        Assert.True(res[0].Success);
        Assert.Equal(jpegBefore, screen.FullJpegEncodeCount); // Strictly ZERO full JPEG encodes!
    }

    // ─── P1.2: Direct LockBits -> SoftwareBitmap OCR, HighResTimer & WGC Safe Fallback ───

    [Fact]
    public async Task P12_DirectLockBitsSoftwareBitmapAndLiveOcr_SucceedsCleanly()
    {
        using var bmp = new Bitmap(320, 120, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            using var font = new Font("Segoe UI", 22f, FontStyle.Bold);
            g.DrawString("ACCU TEST 2026", font, Brushes.Black, 12, 32);
        }

        using var sb = ScreenCaptureEngine.CreateBgraSoftwareBitmapDirect(bmp);
        Assert.Equal(320, sb.PixelWidth);
        Assert.Equal(120, sb.PixelHeight);

        var settings = new AppSettings { ScreenTrackingEnabled = true, EnableLocalOcr = true };
        using var screen = new ScreenCaptureEngine(settings);
        var snap = await screen.CaptureNowAsync(includeOcr: true);
        Assert.NotNull(snap);
        Assert.True(snap!.JpegBytes.Length > 500);
    }

    [Fact]
    public void P12_HighResolutionTimerScope_RefCountsCleanlyAndWgcFallbackHandlesInvalidHwndSafely()
    {
        using (var outer = new HighResolutionTimerScope(1))
        {
            Assert.True(HighResolutionTimerScope.IsActive);
            using (var inner = new HighResolutionTimerScope(1))
            {
                Assert.True(HighResolutionTimerScope.IsActive);
            }
            Assert.True(HighResolutionTimerScope.IsActive);
        }
        Assert.False(HighResolutionTimerScope.IsActive);

        // Invalid/zero HWND must safely return null with zero crash
        Assert.Null(WgcFrameCapture.TryCaptureWindowSingleFrame(IntPtr.Zero, timeoutMs: 120));
        Assert.Null(WgcFrameCapture.TryCaptureWindowSingleFrame(new IntPtr(0x777777), timeoutMs: 120));
    }

    // ─── P1.3: ResponseTextFormatter Regex Timeout Protection ───

    [Fact]
    public void P13_ResponseTextFormatter_HandlesLargePathologicalMarkdownFast()
    {
        var pathological = new string('*', 2000) + " " + new string('`', 2000) + "\n" +
                           string.Join("\n", Enumerable.Range(1, 80).Select(i => $"| **Row {i}** | `val_{i}` | [link](https://example.com/{i}) |"));
        var sw = Stopwatch.StartNew();
        string formatted = ResponseTextFormatter.FormatForCompactDisplay(pathological);
        sw.Stop();

        Assert.False(string.IsNullOrWhiteSpace(formatted));
        Assert.True(sw.ElapsedMilliseconds < 500, $"Formatting took {sw.ElapsedMilliseconds}ms");
    }

    // ─── P1.4: Log Rotation, SQLite Dispose & Retention, Budget Dedup/Reserve, FastPath & Metrics ───

    [Fact]
    public void P14_DiagnosticsLogRotation_RotatesAndKeepsMaxTwoArchives()
    {
        string logPath = Path.Combine(_work.FullName, "diagnostics.log");
        File.WriteAllText(logPath, new string('A', 2048));
        AgentOrchestrator.RotateLogFileIfNeeded(logPath, maxBytes: 1024, maxArchives: 2);
        Assert.False(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));

        File.WriteAllText(logPath, new string('B', 2048));
        AgentOrchestrator.RotateLogFileIfNeeded(logPath, maxBytes: 1024, maxArchives: 2);
        Assert.True(File.Exists(logPath + ".1"));
        Assert.True(File.Exists(logPath + ".2"));
        Assert.Contains('B', File.ReadAllText(logPath + ".1"));
        Assert.Contains('A', File.ReadAllText(logPath + ".2"));

        File.WriteAllText(logPath, new string('C', 2048));
        AgentOrchestrator.RotateLogFileIfNeeded(logPath, maxBytes: 1024, maxArchives: 2);
        Assert.False(File.Exists(logPath + ".3"));
        Assert.Contains('C', File.ReadAllText(logPath + ".1"));
        Assert.Contains('B', File.ReadAllText(logPath + ".2"));
    }

    [Fact]
    public void P14_SqliteStores_ReleaseFileLocksOnDisposeAndPruneOldTaskHistory()
    {
        var isolatedDir = Directory.CreateTempSubdirectory("CBV230DbLock");
        try
        {
            using (var mem = new MemoryStore(isolatedDir.FullName))
            {
                // Insert 1 old (>90d) entry and 15 recent entries, then prune with maxRows=10
                mem.SaveTaskHistory(new TaskHistoryEntry
                {
                    TaskId = "ancient_task",
                    UserCommand = "old",
                    StartedAt = DateTimeOffset.UtcNow.AddDays(-120),
                    Succeeded = true
                });
                for (int i = 0; i < 15; i++)
                {
                    mem.SaveTaskHistory(new TaskHistoryEntry
                    {
                        TaskId = $"recent_{i:D2}",
                        UserCommand = $"cmd {i}",
                        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-15 + i),
                        Succeeded = true
                    });
                }
                int removed = mem.PruneOldTaskHistoryForTest(maxAgeDays: 90, maxRows: 10);
                Assert.True(removed >= 6);
                var remaining = mem.GetRecentTasks(50);
                Assert.Equal(10, remaining.Count);
                Assert.DoesNotContain(remaining, t => t.TaskId == "ancient_task");
            }

            // Dispose() MUST release the SQLite pool for this DB without needing ClearAllPools()!
            File.Delete(Path.Combine(isolatedDir.FullName, "memory", "memory.db"));

            using (var budget = new CostBudgetTracker(new AppSettings(), isolatedDir.FullName))
            {
                budget.RecordUsage(new UsageRecord { ModelId = "gpt-6-luna", InputTokens = 100, OutputTokens = 20 });
            }
            File.Delete(Path.Combine(isolatedDir.FullName, "usage_budget.db"));
        }
        finally
        {
            try { isolatedDir.Delete(true); } catch { }
        }
    }

    [Fact]
    public void P14_CostBudgetTracker_DeduplicatesWarningsAndPreventsReservationDoubleCounting()
    {
        var settings = new AppSettings
        {
            DailyBudgetUsd = 0.10m,
            MonthlyBudgetUsd = 1.00m,
            BudgetWarningRatio = 0.80,
            PausePaidTasksWhenBudgetExceeded = true
        };
        using var budget = new CostBudgetTracker(settings, _work.FullName);

        int warnings = 0;
        budget.BudgetWarningRaised += _ => warnings++;

        // Reserve $0.05 -> record $0.05 inside the reservation -> in-flight reserve must drop to $0.00 (no double-counting!)
        using (var res = budget.TryReserve(0.05m, out var err))
        {
            Assert.NotNull(res);
            Assert.Null(err);
            Assert.Equal(0.05m, budget.InFlightReservedUsdForTest);

            budget.RecordUsage(new UsageRecord { ModelId = "gpt-6-luna", EstimatedCostUsd = 0.05m });
            Assert.Equal(0.00m, budget.InFlightReservedUsdForTest);
            // Remaining daily headroom is $0.05 -> a $0.04 check MUST succeed (would fail if double-counted!)
            Assert.True(budget.CanSpend(0.04m, out _));
        }

        // Cross 80% warning threshold twice -> warning fires ONLY ONCE for the near_daily band!
        budget.RecordUsage(new UsageRecord { ModelId = "gpt-6-luna", EstimatedCostUsd = 0.035m });
        budget.RecordUsage(new UsageRecord { ModelId = "gpt-6-luna", EstimatedCostUsd = 0.005m });
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void P14_LocalFastPathExecutor_HandlesTurkishUppercaseI_Negation_And500SampleLatency()
    {
        var fast = new LocalFastPathExecutor();

        // Turkish uppercase 'I' -> 'ı' normalization: "AŞAĞI KAYDIR" MUST match scroll down!
        var upperScroll = fast.TryMatch("AŞAĞI KAYDIR", "tr");
        Assert.True(upperScroll.Matched);
        Assert.Equal("scroll", upperScroll.Actions[0].Type);
        Assert.Equal("down", upperScroll.Actions[0].Direction);

        // Negation: "kaydırmaya devam etme" MUST be rejected!
        Assert.False(fast.TryMatch("kaydırmaya devam etme", "tr").Matched);
        Assert.False(fast.TryMatch("aşağı kaydırmaya devam etme", "tr").Matched);

        // 500-sample latency check after warmup -> MaxMs <= 5ms!
        string[] samples = { "AŞAĞI KAYDIR", "sesi yükselt", "youtube aç", "yeni sekme aç", "kaydırmaya devam etme", "bu uzun ve karmaşık bir masaüstü görevi açıklamasıdır lütfen ekranı incele" };
        foreach (var s in samples) fast.TryMatch(s, "tr"); // warmup

        double maxMs = 0;
        var sw = new Stopwatch();
        for (int i = 0; i < 500; i++)
        {
            sw.Restart();
            fast.TryMatch(samples[i % samples.Length], "tr");
            sw.Stop();
            double ms = sw.Elapsed.TotalMilliseconds;
            if (ms > maxMs) maxMs = ms;
        }
        Assert.True(maxMs <= 5.0, $"LocalFastPathExecutor max latency was {maxMs:F2}ms (target <= 5.0ms)");
    }

    [Fact]
    public void P14_MetricsCollector_RejectsNaNAndInfinity()
    {
        var mc = new MetricsCollector();
        mc.RecordMs("test_op", double.NaN);
        mc.RecordMs("test_op", double.PositiveInfinity);
        mc.RecordMs("test_op", double.NegativeInfinity);
        mc.RecordMs("test_op", -5.0);
        mc.RecordMs("test_op", 10.0);
        mc.RecordMs("test_op", 20.0);
        mc.RecordMs("test_op", 30.0);

        var stats = mc.GetStats("test_op");
        Assert.Equal(3, stats.SampleCount);
        Assert.Equal(20.0, stats.MedianMs);
        Assert.Equal(30.0, stats.MaxMs);
    }
}
