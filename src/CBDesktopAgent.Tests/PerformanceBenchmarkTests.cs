using System.Diagnostics;
using System.Text.Json;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

public sealed class PerformanceBenchmarkTests
{
    [Fact]
    public async Task MeasureRealWindowsLocalPipelineBenchmarks()
    {
        var metrics = new MetricsCollector();
        var settings = new AppSettings { EnableLocalOcr = true, ImageJpegQuality = 82 };

        // 1. Screen capture without OCR (15 samples)
        using var screen = new ScreenCaptureEngine(settings);
        for (int i = 0; i < 15; i++)
        {
            var snap = await screen.CaptureNowAsync(includeOcr: false);
            Assert.NotNull(snap);
            metrics.RecordMs("screen_capture_no_ocr", snap!.CaptureDurationMs);
        }

        // 2. Screen capture WITH native Windows.Media.Ocr (5 samples)
        for (int i = 0; i < 5; i++)
        {
            var snap = await screen.CaptureNowAsync(includeOcr: true);
            Assert.NotNull(snap);
            metrics.RecordMs("screen_capture_with_ocr", snap!.CaptureDurationMs);
        }

        // 3. UIA foreground tree inspection (10 samples)
        var uia = new UiAutomationEngine();
        for (int i = 0; i < 10; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = uia.InspectForegroundWindowControls(35);
            sw.Stop();
            metrics.RecordMs("uia_foreground_inspect", sw.Elapsed.TotalMilliseconds);
        }

        // 4. Local Fast-Path matching (50 samples)
        var fast = new LocalFastPathExecutor();
        for (int i = 0; i < 50; i++)
        {
            var sw = Stopwatch.StartNew();
            var m = fast.TryMatch("Not defterini aç");
            sw.Stop();
            Assert.True(m.Matched);
            metrics.RecordMs("local_fast_path_match", sw.Elapsed.TotalMilliseconds);
        }

        // 5. SQLite FTS5 memory lookup (25 samples)
        var tempDir = Path.Combine(Path.GetTempPath(), "CBDesktopAgent_Bench_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var mem = new MemoryStore(tempDir);
            for (int i = 0; i < 40; i++)
            {
                mem.UpsertMemory(new MemoryEntry
                {
                    Category = "recipe",
                    Topic = $"Workflow {i}",
                    Keywords = $"excel,report,folder,pdf,task{i}",
                    Content = $"Verified workflow {i} for handling office documents and browser tabs."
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
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, true);
        }

        var (wsMb, privMb, cpu) = MetricsCollector.CaptureProcessResources();
        var report = new
        {
            measuredAtUtc = DateTimeOffset.UtcNow,
            os = Environment.OSVersion.ToString(),
            processorCount = Environment.ProcessorCount,
            workingSetMb = wsMb,
            privateMemoryMb = privMb,
            processCpuSeconds = Math.Round(cpu.TotalSeconds, 2),
            metrics = metrics.GetAllStats()
        };

        var outDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs"));
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(
            Path.Combine(outDir, "BENCHMARK_RESULTS.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }
}
