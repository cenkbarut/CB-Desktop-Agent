using System.Diagnostics;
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

public sealed class LiveV231RealE2EFactAttribute : FactAttribute
{
    public LiveV231RealE2EFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CB_RUN_V231_REAL_E2E"), "1", StringComparison.Ordinal))
            Skip = "Set CB_RUN_V231_REAL_E2E=1 to execute live real-world Windows desktop E2E validation.";
        else if (!new DpapiSecretStore().HasApiKey())
            Skip = "Live real-world E2E suite requires configured Windows DPAPI BYOK.";
    }
}

/// <summary>
/// Full production-code Real-World End-to-End Validation Harness for CB Desktop Agent v2.3.1.
/// Runs the exact compiled AgentOrchestrator + ScreenCaptureEngine (WGC+GDI) + ComputerUseEngine +
/// AdaptivePreThinkPolicy + Sticky-Chain ResponsesClient + CostBudgetTracker + MemoryStore against
/// real Windows applications and live websites, persisting isolated diagnostics, screenshots, DBs, and JSON summaries.
/// </summary>
public sealed class V231RealWorldE2EValidationTests
{
    private const string BraveExe = @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe";
    private static readonly string EvidenceDir =
        Path.Combine(@"C:\Users\cenkb\.gemini\antigravity\brain\e7178536-919d-4a33-b20e-ed9e7e8ebd69\scratch", "v231_real_e2e");

    private sealed class E2EHost : IDisposable
    {
        public string DataDir { get; }
        public AppSettings Settings { get; }
        public CostBudgetTracker Budget { get; }
        public MemoryStore Memory { get; }
        public HttpClient Http { get; }
        public ScreenCaptureEngine Screen { get; }
        public WasapiAudioEngine Audio { get; }
        public NativeInputEngine Input { get; }
        public UiAutomationEngine Uia { get; }
        public UserTakeoverMonitor Takeover { get; }
        public ComputerUseEngine ComputerUse { get; }
        public ResponsesClient Responses { get; }
        public TranscribeClient Transcribe { get; }
        public RealtimeClient Realtime { get; }
        public DecisionsClient Decisions { get; }
        public AgentOrchestrator Agent { get; }

        public E2EHost(string waveName)
        {
            DataDir = Path.Combine(EvidenceDir, waveName);
            Directory.CreateDirectory(DataDir);

            // Mirror user's exact production settings.json parameters!
            Settings = new AppSettings
            {
                FirstRunCompleted = true,
                UiLanguage = "tr",
                AiCommandLanguage = "auto",
                MicrophoneEnabled = false,
                ScreenTrackingEnabled = true,
                SystemAudioEnabled = false,
                ComputerControlEnabled = true,
                DefaultComputerUseModelId = "gpt-6-luna",
                AdvancedComputerUseModelId = "gpt-6.1-terra",
                DecisionsModelId = "gpt-6-luna",
                TranscribeModelId = "gpt-transcribe",
                RealtimeModelId = "gpt-realtime-2.1-mini",
                ReasoningEffort = "medium",
                PreferNativeComputerTool = true,
                MouseSpeed = MouseSpeedMode.Natural,
                PauseOnUserInput = true,
                ImageJpegQuality = 76,
                MaxImageLongEdge = 1280,
                EnableLocalOcr = true,
                ExcludeOverlayFromCapture = true,
                SaveDiagnosticLogs = true,
                MonthlyBudgetUsd = 15.00m,
                DailyBudgetUsd = 3.00m
            };

            var secrets = new DpapiSecretStore();
            Budget = new CostBudgetTracker(Settings, DataDir);
            Memory = new MemoryStore(DataDir);
            Http = ResponsesClient.CreateOptimizedHttpClient(TimeSpan.FromSeconds(45));
            Screen = new ScreenCaptureEngine(Settings);
            Audio = new WasapiAudioEngine(Settings);
            Input = new NativeInputEngine();
            Uia = new UiAutomationEngine();
            Takeover = new UserTakeoverMonitor();
            var safety = new ActionSafetyPolicy();
            var elevation = new ElevationService();
            ComputerUse = new ComputerUseEngine(Settings, Input, Uia, Screen, safety, elevation, Takeover);
            Responses = new ResponsesClient(Http, Settings, secrets, Budget);
            Transcribe = new TranscribeClient(Http, Settings, secrets, Budget);
            Realtime = new RealtimeClient(Settings, secrets, Budget);
            Decisions = new DecisionsClient(Http, Settings, secrets, Budget);
            var fast = new LocalFastPathExecutor();
            var router = new AdaptiveModelRouter(Settings, fast, Decisions, Memory);
            Agent = new AgentOrchestrator(Settings, secrets, Screen, Audio, Input, Uia, Takeover, ComputerUse,
                Transcribe, Realtime, Decisions, Responses, router, fast, Memory, Budget, safety, new MetricsCollector());
            Screen.Start();
            Takeover.Start();
        }

        public async Task<string?> SaveSnapshotAsync(string filePrefix)
        {
            try
            {
                var snap = await Screen.CaptureNowAsync(includeOcr: false);
                if (snap?.JpegBytes is { Length: > 0 })
                {
                    string path = Path.Combine(DataDir, $"{filePrefix}.jpg");
                    await File.WriteAllBytesAsync(path, snap.JpegBytes);
                    return path;
                }
            }
            catch { }
            return null;
        }

        public async Task<object> RunTimedTaskAsync(string label, string command, int timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            TaskHistoryEntry? entry = null;
            bool timedOut = false;
            string? error = null;
            try
            {
                var runTask = Agent.SubmitCommandAsync(command, InputOrigin.Text);
                var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
                if (completed != runTask)
                {
                    timedOut = true;
                    Agent.StopCurrentTaskGracefully("E2E timed benchmark window reached.");
                    var settled = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(8)));
                    if (settled == runTask)
                        entry = await runTask;
                }
                else
                {
                    entry = await runTask;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            sw.Stop();
            string? endShot = await SaveSnapshotAsync($"{label}_end");
            var dbSummary = entry != null ? Budget.GetTaskUsageSummary(entry.TaskId) : null;
            var recentDiag = Agent.GetRecentDiagnostics()
                .Where(d => d.Contains("[ACCU Pre-Think]", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("[Dynamic Replan]", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("[Telemetry]", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("Temporal", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("PRE_WRITE_DATA_GUARD", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("KEYBOARD_FOCUS", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("WGC", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("CAPTURE_WARNING", StringComparison.OrdinalIgnoreCase) ||
                            d.Contains("rapid_click", StringComparison.OrdinalIgnoreCase))
                .TakeLast(25)
                .ToList();

            return new
            {
                label,
                command,
                timedOut,
                error,
                wallClockMs = sw.ElapsedMilliseconds,
                taskId = entry?.TaskId,
                outcome = entry?.Outcome.ToString(),
                succeeded = entry?.Succeeded,
                statusSummary = entry?.StatusSummary,
                stepsCount = entry?.StepsExecuted.Count ?? 0,
                stepsSample = entry?.StepsExecuted.TakeLast(12).ToList(),
                modelCalls = entry?.ModelCallCount ?? 0,
                decisionsCalls = entry?.DecisionsCallCount ?? 0,
                inputTokens = entry?.InputTokens ?? dbSummary?.InputTokens ?? 0,
                cachedInputTokens = entry?.CachedInputTokens ?? dbSummary?.CachedInputTokens ?? 0,
                outputTokens = entry?.OutputTokens ?? dbSummary?.OutputTokens ?? 0,
                reasoningTokens = entry?.ReasoningTokens ?? dbSummary?.ReasoningTokens ?? 0,
                cacheHitPct = entry != null ? Math.Round(entry.CacheHitRate * 100.0, 2) : 0.0,
                aiReasoningMs = entry?.AiReasoningMs ?? 0,
                localExecutionMs = entry?.LocalExecutionMs ?? 0,
                realParallelOverlapMs = entry?.RealParallelOverlapMs ?? 0,
                preThinkScheduled = entry?.PreThinkScheduled ?? 0,
                preThinkConsumed = entry?.PreThinkConsumed ?? 0,
                preThinkDiscarded = entry?.PreThinkDiscarded ?? 0,
                preThinkCancelled = entry?.PreThinkCancelled ?? 0,
                preThinkWastedCostUsd = entry?.PreThinkWastedCostUsd ?? 0m,
                dynamicReplanCount = entry?.DynamicReplanCount ?? 0,
                step1DynamicReplanCount = entry?.Step1DynamicReplanCount ?? 0,
                unverifiedCancelledRequests = entry?.UnverifiedCancelledRequests ?? 0,
                taskCostUsd = entry?.EstimatedCostUsd ?? 0m,
                dbConfirmedCostUsd = dbSummary?.ConfirmedCostUsd ?? 0m,
                exactDbReconciliation = entry != null && dbSummary != null && entry.EstimatedCostUsd == dbSummary.ConfirmedCostUsd,
                promptTokenBreakdown = entry?.PromptTokenBreakdown,
                endScreenshotPath = endShot,
                keyDiagnostics = recentDiag
            };
        }

        public void Dispose()
        {
            try { Agent.Dispose(); } catch { }
            try { Takeover.Dispose(); } catch { }
            try { Screen.Dispose(); } catch { }
            try { Audio.Dispose(); } catch { }
            try { Realtime.Dispose(); } catch { }
            try { Http.Dispose(); } catch { }
            try { Budget.Dispose(); } catch { }
            try { Memory.Dispose(); } catch { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    private static async Task OpenBraveUrlMaximizedAsync(string url, int waitMs = 2800)
    {
        var psi = new ProcessStartInfo
        {
            FileName = File.Exists(BraveExe) ? BraveExe : url,
            Arguments = File.Exists(BraveExe) ? $"--start-maximized \"{url}\"" : string.Empty,
            UseShellExecute = !File.Exists(BraveExe)
        };
        Process.Start(psi);
        await Task.Delay(waitMs);
        // Ensure Brave is foreground!
        foreach (var p in Process.GetProcessesByName("brave").Where(p => p.MainWindowHandle != IntPtr.Zero))
        {
            UiAutomationEngine.TryFocus(p.MainWindowHandle);
            break;
        }
        await Task.Delay(600);
    }

    private static async Task WriteWaveSummaryAsync(string waveName, object payload)
    {
        Directory.CreateDirectory(EvidenceDir);
        string path = Path.Combine(EvidenceDir, $"{waveName}_summary.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave1_HumanBenchmark_Reaction_Aim_VisualMemory()
    {
        using var host = new E2EHost("wave1_humanbenchmark");
        var results = new List<object>();

        // 1. Reaction Time (5 rounds)
        await OpenBraveUrlMaximizedAsync("https://humanbenchmark.com/tests/reactiontime", 3000);
        results.Add(await host.RunTimedTaskAsync("reaction_time",
            "Human Benchmark Reaction Time testini 5 tur tamamla ve sonuç ekranındaki ortalama refleks süreni raporla.", 55));

        // 2. Aim Trainer (30 targets — check zero Dashboard click leak!)
        await OpenBraveUrlMaximizedAsync("https://humanbenchmark.com/tests/aim", 2600);
        results.Add(await host.RunTimedTaskAsync("aim_trainer",
            "Bu Aim Trainer testini 30 hedefin tamamını vurarak bitir ve sonuç ekranındaki ortalama süreyi raporla; sonuç ekranından sonra başka bir yere tıklama.", 60));

        // 3. Visual Memory — Trial 1
        await OpenBraveUrlMaximizedAsync("https://humanbenchmark.com/tests/memory", 2600);
        results.Add(await host.RunTimedTaskAsync("visual_memory_trial1",
            "Human Benchmark Visual Memory testini başlat ve oyna; her seviyede parlayan beyaz kareleri yakala, 3 can bitene veya en az Level 4'e ulaşana kadar oyna ve ulaştığın en yüksek seviyeyi raporla.", 75));

        // 4. Visual Memory — Trial 2 (independent retry)
        await OpenBraveUrlMaximizedAsync("https://humanbenchmark.com/tests/memory", 2400);
        results.Add(await host.RunTimedTaskAsync("visual_memory_trial2",
            "Visual Memory testini yeni bir bağımsız deneme olarak tekrar oyna, parlayan kareleri yakala ve ulaştığın en yüksek seviyeyi raporla.", 75));

        await WriteWaveSummaryAsync("wave1_humanbenchmark", new
        {
            wave = "wave1_humanbenchmark",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            results
        });
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave1B_AimTrainerAndSimpleChat()
    {
        using var host = new E2EHost("wave1b_aim_and_chat");
        var results = new List<object>();

        results.Add(await host.RunTimedTaskAsync("simple_chat_verified",
            "Selam, tek cümlede nasılsın de ve hiçbir masaüstü işlemi yapma.", 25));

        await OpenBraveUrlMaximizedAsync("https://humanbenchmark.com/tests/aim", 2800);
        results.Add(await host.RunTimedTaskAsync("aim_trainer_verified",
            "Bu Aim Trainer testini 30 hedefin tamamını vurarak bitir ve sonuç ekranındaki ortalama süreyi raporla; sonuç ekranından sonra başka bir yere tıklama.", 60));

        await WriteWaveSummaryAsync("wave1b_aim_and_chat", new
        {
            wave = "wave1b_aim_and_chat",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            results
        });
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave2_2048_Chess_And_SteamBrotato()
    {
        using var host = new E2EHost("wave2_games_steam");
        var results = new List<object>();

        // 1. 2048 on play2048.co — Trial 1 (35s timed)
        await OpenBraveUrlMaximizedAsync("https://play2048.co/", 2800);
        results.Add(await host.RunTimedTaskAsync("game_2048_trial1",
            "2048 oyununu hızlıca ve stratejik olarak oyna; skorunu olabildiğince yükselt.", 40));

        // 2. 2048 on play2048.co — Trial 2 (35s timed)
        await OpenBraveUrlMaximizedAsync("https://play2048.co/", 2200);
        results.Add(await host.RunTimedTaskAsync("game_2048_trial2",
            "2048 oyununda yeni bir deneme başlat (veya devam et) ve hızlıca yüksek skora ulaş.", 40));

        // 3. Chess — Lichess Stockfish Level 1 (65s timed)
        await OpenBraveUrlMaximizedAsync("https://lichess.org/", 2800);
        results.Add(await host.RunTimedTaskAsync("chess_lichess_l1",
            "Lichess'te Bilgisayarla Oyna (Stockfish Seviye 1) oyununu başlat, temiz açılış hamleleri oyna ve hamlelerini raporla.", 65));

        // 4. REAL Steam Brotato (Platform Fidelity + WGC capture + live ACCU Pre-Think overlap!)
        try
        {
            results.Add(await host.RunTimedTaskAsync("steam_brotato_real",
                "Steam'den Brotato oyununu aç (tarayıcı klonu değil, gerçek Steam sürümünü aç), yeni koşu başlat ve 20 saniye boyunca düşmanlardan kaçarak oyna.", 85));
        }
        finally
        {
            // Cleanly close Brotato so the user's PC isn't left running a full-screen game
            foreach (var p in Process.GetProcessesByName("Brotato"))
            {
                try { p.CloseMainWindow(); await Task.Delay(800); if (!p.HasExited) p.Kill(); } catch { }
            }
        }

        await WriteWaveSummaryAsync("wave2_games_steam", new
        {
            wave = "wave2_games_steam",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            results
        });
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave2B_ChessFixAndDirectSteamBrotatoWgc()
    {
        using var host = new E2EHost("wave2b_chess_and_brotato_wgc");
        var results = new List<object>();

        // 1. Re-verify Lichess Chess Stockfish L1 after ScreenStateBus MotionRatio=1.0 bug fix (expect 0 false Dynamic Replans!)
        await OpenBraveUrlMaximizedAsync("https://lichess.org/", 2800);
        results.Add(await host.RunTimedTaskAsync("chess_lichess_l1_after_fix",
            "Lichess'te Bilgisayarla Oyna (Stockfish Seviye 1) oyununu başlat, temiz açılış hamleleri oyna ve hamlelerini raporla.", 55));

        // 2. Direct Real Steam Brotato launch (AppID 1942280) -> verifies WGC capture (no black screen!), live WASD hold_keys, & ACCU Pre-Think overlap!
        bool wgcCapturedNonBlack = false;
        long wgcCaptureMs = 0;
        try
        {
            Process.Start(new ProcessStartInfo("steam://rungameid/1942280") { UseShellExecute = true });
            // Wait up to 18s for real Brotato.exe window to appear and settle
            for (int w = 0; w < 36; w++)
            {
                await Task.Delay(500);
                var bp = Process.GetProcessesByName("Brotato").FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
                if (bp != null)
                {
                    await Task.Delay(3500);
                    UiAutomationEngine.TryFocus(bp.MainWindowHandle);
                    await Task.Delay(800);
                    break;
                }
            }
            var initialBrotatoSnap = await host.Screen.CaptureNowAsync(includeOcr: false);
            if (initialBrotatoSnap != null)
            {
                wgcCapturedNonBlack = !initialBrotatoSnap.IsCaptureNearlyBlack;
                wgcCaptureMs = initialBrotatoSnap.CaptureDurationMs;
                await File.WriteAllBytesAsync(Path.Combine(host.DataDir, "brotato_wgc_initial.jpg"), initialBrotatoSnap.JpegBytes);
            }

            results.Add(await host.RunTimedTaskAsync("steam_brotato_gameplay_wgc",
                "Ekranda açık olan gerçek Steam Brotato oyununda yeni bir koşu başlat (Başla -> Well Rounded/standart karakter -> ilk silah -> Tehlike 0) ve dalga başlayınca WASD hold_keys ile düşmanlardan kaçarak oyna.",
                75));
        }
        finally
        {
            foreach (var p in Process.GetProcessesByName("Brotato"))
            {
                try { p.CloseMainWindow(); await Task.Delay(800); if (!p.HasExited) p.Kill(); } catch { }
            }
        }

        await WriteWaveSummaryAsync("wave2b_chess_and_brotato_wgc", new
        {
            wave = "wave2b_chess_and_brotato_wgc",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            wgcCapturedNonBlack,
            wgcCaptureMs,
            results
        });
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave3_GoogleSheets20Row_And_XlsxExport()
    {
        using var host = new E2EHost("wave3_google_sheets");
        var results = new List<object>();

        await OpenBraveUrlMaximizedAsync("https://sheets.google.com", 3200);
        await host.SaveSnapshotAsync("sheets_initial_landing");

        // Run full 20-row sales spreadsheet + formulas + TRY format + sort + non-overlapping chart + Excel export!
        string xlsxTargetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Teknoloji_Magazasi_Satislari_v231.xlsx");
        results.Add(await host.RunTimedTaskAsync("google_sheets_20row_full",
            "Google Sheets'te yeni boş bir tablo aç ve adını 'Teknoloji Mağazası Satışları v231' yap. " +
            "20 satırlık gerçekçi teknoloji mağazası satış tablosu oluştur (Sütunlar: Ürün Adı, Kategori, Adet, Birim Fiyat, Toplam Tutar). " +
            "E2:E21 için =C2*D2 formülünü, E22 için Genel Toplam (=SUM(E2:E21)), E23 için Ortalama (=AVERAGE(E2:E21)) ekle. " +
            "G1:H6 aralığına Kategori ve Kategori Satış Toplamı (=SUMIF) özet tablosu kur. " +
            "Başlık satırını koyu mavi dolgu ve beyaz kalın yazı yap, D ve E ile H sütunlarını TRY para birimi biçimine al, tüm sütunları metin ve sayılar ### taşmayacak şekilde genişlet, 20 satırı Toplam Tutar'a göre azalan sırala. " +
            "G1:H6 kategori özeti için sütun grafiği ekle ve tablonun üzerine binmeyecek şekilde sağ tarafa (J2 civarı) yerleştir. " +
            "Son olarak mevcut hiçbir hücreyi yanlışlıkla G1:H1 gibi adresle ezmediğini doğrula ve Dosya -> İndir -> Microsoft Excel (.xlsx) ile indirip '" + xlsxTargetPath + "' konumuna kaydet (copy_latest_download kullanabilirsin).",
            210));

        bool xlsxExists = File.Exists(xlsxTargetPath);
        long xlsxBytes = xlsxExists ? new FileInfo(xlsxTargetPath).Length : 0;

        await WriteWaveSummaryAsync("wave3_google_sheets", new
        {
            wave = "wave3_google_sheets",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            xlsxTargetPath,
            xlsxExists,
            xlsxBytes,
            results
        });
    }

    [LiveV231RealE2EFact]
    public async Task RealE2E_Wave4_CrossApp_Research_Unseen_And_LiveRealtime()
    {
        using var host = new E2EHost("wave4_general_and_audio");
        var results = new List<object>();

        // 1. Deterministic Local Fast-Path ($0, 0 calls)
        var fast = new LocalFastPathExecutor();
        var fpSw = Stopwatch.StartNew();
        var fp = fast.TryMatch("aşağı kaydır", "tr");
        fpSw.Stop();

        // 2. Simple Chat (0 desktop steps!)
        results.Add(await host.RunTimedTaskAsync("simple_chat",
            "Selam, tek cümlede nasılsın de ve hiçbir masaüstü işlemi yapma.", 25));

        // 3. Web Research + Verified Local File Save + Source Attribution
        string researchFile = Path.Combine(host.DataDir, "v231_arastirma_ozeti.md");
        results.Add(await host.RunTimedTaskAsync("web_research_and_file_save",
            $"Wikipedia'dan (en.wikipedia.org/wiki/Solar_System veya tr.wikipedia.org) Güneş Sistemindeki en büyük 3 gezegenin adlarını ve ortalama çaplarını araştır; doğrulanmış, kaynak bağlantılı kısa Türkçe özeti '{researchFile}' dosyasına yaz ve doğrula.",
            65));

        // 4. Unseen Cross-App Desktop Workflow (Windows Calculator -> verify 4875 * 18 = 87750 -> save to file!)
        string calcFile = Path.Combine(host.DataDir, "calc_verified_result.txt");
        try
        {
            results.Add(await host.RunTimedTaskAsync("unseen_calculator_cross_app",
                $"Windows Hesap Makinesi (calc) uygulamasını aç, 4875 * 18 işlemini hesapla, sonucu doğrula ve yalnızca sayısal sonucu '{calcFile}' dosyasına kaydet.",
                60));
        }
        finally
        {
            foreach (var p in Process.GetProcessesByName("CalculatorApp"))
            {
                try { p.CloseMainWindow(); } catch { }
            }
        }

        // 5. Alternative-Interface Adaptation: Read both saved files and produce a combined verified report
        string combinedFile = Path.Combine(host.DataDir, "combined_verified_report.md");
        results.Add(await host.RunTimedTaskAsync("alt_interface_cross_file_synthesis",
            $"'{researchFile}' ve '{calcFile}' dosyalarını oku, her iki doğrulanmış bulguyu tek bir temiz Markdown raporu olarak '{combinedFile}' dosyasına kaydet ve özetle.",
            45));

        // 6. Live Realtime API (gpt-realtime-2.1-mini) WebSocket Handshake + Session Setup Verification
        object realtimeHandshake;
        try
        {
            var rtSw = Stopwatch.StartNew();
            await host.Realtime.ConnectAsync("You are a concise desktop assistant.", CancellationToken.None, transcriptOnly: true);
            rtSw.Stop();
            bool connected = host.Realtime.IsConnected;
            await host.Realtime.DisconnectAsync();
            realtimeHandshake = new
            {
                connected,
                handshakeLatencyMs = rtSw.ElapsedMilliseconds,
                model = host.Settings.RealtimeModelId,
                note = "Live WebSocket handshake & session.update verified; live human spoken microphone dialogue not simulated."
            };
        }
        catch (Exception ex)
        {
            realtimeHandshake = new { connected = false, error = ex.Message };
        }

        await WriteWaveSummaryAsync("wave4_general_and_audio", new
        {
            wave = "wave4_general_and_audio",
            measuredAtUtc = DateTimeOffset.UtcNow,
            totalDbCostUsd = host.Budget.GetBudgetSnapshot().TodayCostUsd,
            localFastPath = new { matched = fp.Matched, latencyMs = fpSw.Elapsed.TotalMilliseconds, costUsd = 0m },
            researchFileExists = File.Exists(researchFile),
            researchFileContent = File.Exists(researchFile) ? await File.ReadAllTextAsync(researchFile) : null,
            calcFileExists = File.Exists(calcFile),
            calcFileContent = File.Exists(calcFile) ? await File.ReadAllTextAsync(calcFile) : null,
            combinedFileExists = File.Exists(combinedFile),
            realtimeHandshake,
            results
        });
    }
}
