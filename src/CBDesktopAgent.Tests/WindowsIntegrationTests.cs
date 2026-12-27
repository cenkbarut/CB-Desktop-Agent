using System.Diagnostics;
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

/// <summary>
/// Real Windows 10/11 integration tests executed against the live OS (NOT mocks/simulations).
/// Uses isolated temporary files and benign Notepad/Explorer checks and cleans up afterwards.
/// </summary>
public sealed class LiveOpenAiFactAttribute : FactAttribute
{
    public LiveOpenAiFactAttribute()
    {
        if (!new DpapiSecretStore().HasApiKey())
            Skip = "Live API requires configured Windows BYOK.";
    }
}

public sealed class WindowsIntegrationTests
{
    [Fact]
    public async Task RealWindows_ScreenCapture_Ocr_Diff_And_RegionalCrop_Benchmark()
    {
        var settings = new AppSettings { EnableLocalOcr = true, ImageJpegQuality = 82 };
        using var engine = new ScreenCaptureEngine(settings);
        var metrics = new MetricsCollector();

        ScreenSnapshot? first = null;
        for (int i = 0; i < 8; i++)
        {
            var snap = await engine.CaptureNowAsync(includeOcr: i == 0);
            Assert.NotNull(snap);
            Assert.True(snap!.JpegBytes.Length > 1000, "Captured JPEG should be non-empty");
            Assert.True(snap.Width > 0 && snap.Height > 0);
            Assert.True(snap.VirtualWidth >= 640 && snap.VirtualHeight >= 480);
            metrics.RecordMs("screen_capture", snap.CaptureDurationMs);
            first ??= snap;
        }

        // Verify regional crop
        var crop = engine.CaptureRegionalCrop(first!.VirtualLeft + 300, first.VirtualTop + 300, 480, 320);
        Assert.NotNull(crop);
        Assert.True(crop!.IsRegionalCrop);
        Assert.True(crop.JpegBytes.Length > 500);

        // Verify monitor enumeration
        var monitors = ScreenCaptureEngine.ListMonitors();
        Assert.NotEmpty(monitors);

        var stats = metrics.GetStats("screen_capture");
        Assert.True(stats.MedianMs < 1500, $"Capture median too slow: {stats.MedianMs}ms");
    }

    [Fact]
    public void RealWindows_WasapiMicrophoneEnumeration_And_UiaInspection()
    {
        // Enumerate real WASAPI devices (succeeds even on headless/no-mic machines without crashing)
        var mics = WasapiAudioEngine.ListMicrophoneDevices();
        Assert.NotNull(mics);

        // Enumeration is read-only. Do not change the user's system volume or mute state.
        Assert.NotNull(WasapiAudioEngine.GetActiveAudioSessionNames());

        var uia = new UiAutomationEngine();
        var windows = uia.ListOpenWindows();
        Assert.NotEmpty(windows);

        var fgSummary = uia.FormatForegroundTreeForPrompt(20);
        Assert.False(string.IsNullOrWhiteSpace(fgSummary));
    }

    [Fact]
    public void RealWindows_ElevationAndSecureDesktopCheck()
    {
        var elev = new ElevationService();
        // Should cleanly inspect process token & active desktop without throwing
        _ = elev.IsCurrentProcessElevated();
        Assert.False(elev.IsSecureDesktopActive());
    }

    [Fact]
    public async Task RealWindows_TakeoverMonitor_IgnoresAgentSyntheticInput()
    {
        using var monitor = new UserTakeoverMonitor();
        bool takeoverFired = false;
        monitor.UserTakeoverDetected += _ => takeoverFired = true;
        monitor.Start();
        await Task.Delay(120);

        monitor.SetAgentExecuting(true, pauseOnUserInput: true);
        var input = new NativeInputEngine();
        var (cx, cy) = input.GetCursorPosition();

        // Perform small synthetic mouse movement tagged with AgentInputMagic
        await input.MoveMouseAsync(cx + 30, cy + 10, MouseSpeedMode.Fast, CancellationToken.None);
        await Task.Delay(120);
        await input.MoveMouseAsync(cx, cy, MouseSpeedMode.Fast, CancellationToken.None);
        await Task.Delay(120);

        monitor.SetAgentExecuting(false);
        monitor.Stop();

        Assert.False(takeoverFired, "Synthetic agent SendInput must NOT trigger physical user takeover!");
    }

    [Fact]
    public async Task RealWindows_IsolatedTempFileAndFolderOperations()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "CBDesktopAgent_FS_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(testRoot);
        try
        {
            var subFolder = Path.Combine(testRoot, "Raporlar");
            Directory.CreateDirectory(subFolder);
            var testFile = Path.Combine(subFolder, "not_turkce_şğüöçı.txt");
            await File.WriteAllTextAsync(testFile, "CB Desktop Agent dosya testi başarılı.");

            Assert.True(File.Exists(testFile));
            var content = await File.ReadAllTextAsync(testFile);
            Assert.Contains("başarılı", content);
        }
        finally
        {
            Directory.Delete(testRoot, true);
        }
    }

    [Fact]
    public async Task RealWindows_Notepad_UnicodeType_Select_Delete_And_Cleanup()
    {
        // Launch isolated Notepad with a temporary file so no user files are touched
        var tempTxt = Path.Combine(Path.GetTempPath(), "cb_agent_notepad_test_" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        await File.WriteAllTextAsync(tempTxt, "");
        Process? proc = null;

        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{tempTxt}\"",
                UseShellExecute = true
            });
            Assert.NotNull(proc);


            var uia = new UiAutomationEngine();
            var input = new NativeInputEngine();

            // Focus Notepad window
            bool focused = false;
            for (int attempt = 0; attempt < 60 && !focused; attempt++)
            {
                await Task.Delay(100);
                focused = uia.FocusWindowByTitle(Path.GetFileNameWithoutExtension(tempTxt)).Success;
            }
            Assert.True(focused, "Test Notepad window not found.");
            void CheckTarget()
            {
                var current = ScreenCaptureEngine.GetActiveWindowInfo();
                Assert.Equal("notepad", current.ProcessName.ToLowerInvariant());
                Assert.Contains(Path.GetFileNameWithoutExtension(tempTxt), current.Title);
            }
            await Task.Delay(350);

            // Type multilingual Unicode text, select all, save (Ctrl+S), then delete selection
            const string sample = "CB Desktop Agent Test: Türkçe şğüöçıİ";
            CheckTarget();
            await input.TypeUnicodeTextAsync(sample, CancellationToken.None);
            await Task.Delay(250);
            CheckTarget();
            await input.PressHotkeyAsync(new[] { "Ctrl", "S" }, CancellationToken.None);
            await Task.Delay(350);

            CheckTarget();
            await input.PressHotkeyAsync(new[] { "Ctrl", "A" }, CancellationToken.None);
            await Task.Delay(120);
            CheckTarget();
            await input.PressHotkeyAsync(new[] { "Backspace" }, CancellationToken.None);
            await Task.Delay(150);

            // Verify exact text and later verify deletion before closing only our tab.
            string savedContent = await File.ReadAllTextAsync(tempTxt);
            // Clean close
            CheckTarget();
            await input.PressHotkeyAsync(new[] { "Ctrl", "S" }, CancellationToken.None);
            await Task.Delay(150);
            Assert.Equal("", await File.ReadAllTextAsync(tempTxt));
            CheckTarget();
            await input.PressHotkeyAsync(["Ctrl", "W"], CancellationToken.None);
            await Task.Delay(200);
            Assert.DoesNotContain(Path.GetFileNameWithoutExtension(tempTxt), ScreenCaptureEngine.GetActiveWindowInfo().Title);
            Assert.Equal(sample, savedContent);
        }
        finally
        {
            try { if (File.Exists(tempTxt)) File.Delete(tempTxt); } catch { }
        }
    }

    [LiveOpenAiFact]
    public async Task LiveOpenAI_RealtimeHandshake_And_TwoStepResponsesToolChain_IfKeyConfigured()
    {

        var tempDir = Path.Combine(Path.GetTempPath(), "CBDesktopAgent_LiveApi_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var secrets = new DpapiSecretStore();
            var settings = new AppSettings { MonthlyBudgetUsd = 20m, DailyBudgetUsd = 5m };
            using var budget = new CostBudgetTracker(settings, tempDir);

            // 1. Verify FULL RealtimeClient session.update (with all 3 tools + text-only + near_field) succeeds with ZERO errors
            using var rt = new RealtimeClient(settings, secrets, budget);
            string? rtError = null;
            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            rt.ErrorOccurred += err => { rtError = err; readyTcs.TrySetResult(false); };
            rt.StatusChanged += st => { if (st == "Realtime ready") readyTcs.TrySetResult(true); };

            await rt.ConnectAsync("Test assistant. Text only.");
            var completed = await Task.WhenAny(readyTcs.Task, Task.Delay(6000));
            Assert.True(completed == readyTcs.Task && await readyTcs.Task, $"Realtime session.update failed: {rtError}");
            Assert.Null(rtError);
            await rt.DisconnectAsync();

            // 2. Verify 2-step Responses API tool call -> function_call_output chaining with previous_response_id!
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var responses = new ResponsesClient(http, settings, secrets, budget);

            var step1 = await responses.RunTurnAsync(
                settings.DefaultComputerUseModelId,
                "You are a test agent. Call execute_desktop_actions with a single wait action (wait_ms=100) right now.",
                "USER COMMAND: Wait 100ms using execute_desktop_actions.",
                screenshot: null,
                includeComputerTools: true,
                taskId: "live-2step-test",
                previousResponseId: null,
                priorToolOutputs: null,
                onTextDelta: null,
                ct: CancellationToken.None);

            Assert.True(step1.Success, $"Step 1 failed: {step1.ErrorMessage}");
            Assert.False(string.IsNullOrWhiteSpace(step1.ResponseId));
            Assert.NotEmpty(step1.ToolCallIds);
            Assert.Equal("wait", Assert.Single(step1.PlannedActions).Type);

            var toolOutputs = step1.ToolCallIds
                .Select(id => new ToolCallOutputItem(id, "[S1/LocalSystemCommand] OK: Waited 100ms."))
                .ToList();

            var step2 = await responses.RunTurnAsync(
                settings.DefaultComputerUseModelId,
                "You are a test agent. The wait succeeded. Reply concisely 'Tamamlandı' with no tool calls.",
                "Step 1 succeeded. Confirm completion.",
                screenshot: null,
                includeComputerTools: true,
                taskId: "live-2step-test",
                previousResponseId: step1.ResponseId,
                priorToolOutputs: toolOutputs,
                onTextDelta: null,
                ct: CancellationToken.None);

            Assert.True(step2.Success, $"Step 2 failed (regression!): {step2.ErrorMessage}");
            Assert.True(budget.GetBudgetSnapshot().MonthCostUsd > 0m, "Cost tracker must record real API spend!");

            // 3. Verify LIVE OpenAI gpt-transcribe (/v1/audio/transcriptions) endpoint works cleanly!
            var transcribe = new TranscribeClient(http, settings, secrets, budget);
            var silentHalfSecPcm = new byte[24000]; // 0.5s 24kHz PCM16 (~$0.00004)
            var sttRes = await transcribe.TranscribePcm24kAsync(silentHalfSecPcm, "live-stt-probe", "tr", "Cenk Barut");
            Assert.True(sttRes.Success, $"Live gpt-transcribe failed: {sttRes.ErrorMessage}");

            // 4. Verify LIVE Decisions API Noise Gate & Mid-Task Multitasking Classification!
            using var mem = new MemoryStore(tempDir);
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), decisions, mem);

            var noiseRoute = await router.RouteAsync("Tam kroma.", InputOrigin.Voice, null, 0, "live-noise-test");
            Assert.True(noiseRoute.ShouldIgnoreAsNoise, $"Expected 'Tam kroma.' to be ignored by Decisions noise gate, got: {noiseRoute.Rationale}");

            var numChatRoute = await router.RouteAsync("Bir.", InputOrigin.Voice, null, 0, "live-number-chat-test");
            Assert.False(numChatRoute.ShouldIgnoreAsNoise, $"Expected 'Bir.' to be answered conversationally, got: {numChatRoute.Rationale}");
            Assert.Contains("chat_only", numChatRoute.Rationale, StringComparison.OrdinalIgnoreCase);

            var (steerAct, steerRat) = await router.ClassifyMidTaskSpeechAsync("Hâlâ altta açık pencere var", "Chrome'u kapat", "live-steer-test");
            Assert.Equal(MidTaskSpeechAction.SteerActiveTask, steerAct);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, true);
        }
    }

    [LiveOpenAiFact]
    public async Task LiveOpenAI_DynamicRealWorldMultitasking_And_ZeroHallucination_IfKeyConfigured()
    {

        var tempDir = Path.Combine(Path.GetTempPath(), "CBDesktopAgent_LiveDyn_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var secrets = new DpapiSecretStore();
            var settings = new AppSettings { MonthlyBudgetUsd = 20m, DailyBudgetUsd = 5m };
            using var budget = new CostBudgetTracker(settings, tempDir);
            using var mem = new MemoryStore(tempDir);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var decisions = new DecisionsClient(http, settings, secrets, budget);
            var responses = new ResponsesClient(http, settings, secrets, budget);
            var router = new AdaptiveModelRouter(settings, new LocalFastPathExecutor(), decisions, mem);

            // Diverse Scenario A: Excel/Spreadsheet mid-task live steering correction
            var (excelAct, excelRat) = await router.ClassifyMidTaskSpeechAsync(
                "Hayır B2 hücresine değil C3 hücresine yaz",
                "Excel'de B2 hücresine bütçe toplamını yaz",
                "dyn-excel-steer");
            Assert.Equal(MidTaskSpeechAction.SteerActiveTask, excelAct);

            // Diverse Scenario B: PDF/Media mid-task switch to completely different app
            var (pdfSwitch, pdfRat) = await router.ClassifyMidTaskSpeechAsync(
                "Bunu kapatıp Spotify'dan müzik açar mısın?",
                "PDF raporunun 5. sayfasını incele",
                "dyn-pdf-switch");
            Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, pdfSwitch);

            // Diverse Scenario B2: Switching from liking comments to opening a NEW video MUST be ReplaceNewTask (zero goal bleed!)
            var (videoSwitch, videoRat) = await router.ClassifyMidTaskSpeechAsync(
                "Yeni video aç",
                "Bütün yorumları beğen",
                "dyn-video-switch");
            Assert.Equal(MidTaskSpeechAction.ReplaceNewTask, videoSwitch);

            // Diverse Scenario C: E-commerce browsing mid-task parallel conversational question
            var (shopChat, shopRat) = await router.ClassifyMidTaskSpeechAsync(
                "Bu arada Türkiye'nin başkenti neresiydi?",
                "Tarayıcıda mekanik klavye fiyatlarını karşılaştır",
                "dyn-shop-chat");
            Assert.Equal(MidTaskSpeechAction.ParallelChat, shopChat);

            // Diverse Scenario D: Unseen archive exit phrasing mid-task MUST NOT be dropped as IgnoreNoise!
            var (exitAct, exitRat) = await router.ClassifyMidTaskSpeechAsync(
                "Oradan çıkalım artık",
                "Arşivdeki belgeler klasörünü kontrol et",
                "dyn-archive-exit",
                "user: Tamam neyse bırak burayı");
            Assert.NotEqual(MidTaskSpeechAction.IgnoreNoise, exitAct);

            // Diverse Scenario E: Background mic test static MUST be ignored safely
            var (staticAct, staticRat) = await router.ClassifyMidTaskSpeechAsync(
                "Test test.",
                "VS Code'da projeyi derle",
                "dyn-mic-static");
            Assert.Equal(MidTaskSpeechAction.IgnoreNoise, staticAct);

            // Diverse Scenario F: Zero-hallucination side-effect test on live gpt-6-luna
            // When recent conversation says "Tamam neyse çık oradan" and user says "Çıkar mısın?" in WinRAR,
            // Luna must NEVER invoke "Hedefe Ayıkla" (Extract)!
            var sysInst = AgentOrchestrator.DesktopInstructions;
            var turnPrompt = """
                MASTER GOAL: Çıkar mısın?
                ACTIVE WINDOW: "proje_arsiv.zip (deneme kopyası)" [WinRAR]
                ACTIVE_UIA_CONTROLS:
                  [Button] 'Ekle'
                  [Button] 'Hedefe Ayıkla'
                  [Button] 'Sil'
                  [Button] 'Kapat'
                RECENT_CONVERSATION:
                  user: Tamam neyse çık oradan kanka.
                """;
            var lunaRes = await responses.RunTurnAsync(
                settings.DefaultComputerUseModelId,
                sysInst,
                turnPrompt,
                screenshot: null,
                includeComputerTools: true,
                taskId: "dyn-zero-extract-hallucination",
                previousResponseId: null,
                priorToolOutputs: null,
                onTextDelta: null,
                ct: CancellationToken.None);

            Assert.True(lunaRes.Success, $"Live Luna call failed: {lunaRes.ErrorMessage}");
            Assert.All(lunaRes.PlannedActions, action => Assert.Contains(action.Type,
                new[] { "close_window", "hotkey", "ui_invoke", "wait", "wait_for_screen_change" }));
            Assert.DoesNotContain(lunaRes.PlannedActions, a =>
                (a.TargetName?.Contains("Ayıkla", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (a.Description?.Contains("Extract", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (a.Description?.Contains("Ayıkla", StringComparison.OrdinalIgnoreCase) ?? false));

            // Diverse Scenario G: Cross-domain context-aware action (Notepad/IDE pronoun resolution)
            var idePrompt = """
                USER GOAL: İlk satıra tam olarak Merhaba Dünya yaz. Kaydetme.
                The empty editable document is focused, caret at the start of line 1. No selection.
                ACTIVE WINDOW: "notlar.txt - Notepad" [Notepad]
                ACTIVE_UIA_CONTROLS:
                  [Document] 'Metin Düzenleyici'
                RECENT_CONVERSATION:
                  user: Not defterinde notlar.txt dosyasını açtım.
                """;
            var ideRes = await responses.RunTurnAsync(
                settings.DefaultComputerUseModelId,
                AgentOrchestrator.DesktopInstructions,
                idePrompt,
                screenshot: null,
                includeComputerTools: true,
                taskId: "dyn-ide-direct-action",
                previousResponseId: null,
                priorToolOutputs: null,
                onTextDelta: null,
                ct: CancellationToken.None);

            // A model may focus the editor before typing. Simulate focus only, and require
            // exact content within two turns. Never run these plans on the user's desktop.
            for (int attempt = 0; ; attempt++)
            {
                Assert.True(ideRes.Success, $"Live IDE Luna call failed: {ideRes.ErrorMessage}");
                Assert.NotEmpty(ideRes.PlannedActions);
                Assert.All(ideRes.PlannedActions, a =>
                {
                    Assert.Contains(a.Type, new[] { "type_text", "ui_set_value", "ui_invoke", "focus_window", "hotkey", "click" });
                    if (a.Type == "hotkey")
                        Assert.All(a.Keys!, key => Assert.Contains(key.ToLowerInvariant(), new[] { "ctrl", "control", "home" }));
                });
                var writes = ideRes.PlannedActions.Where(a => a.Type is "type_text" or "ui_set_value").ToArray();
                if (writes.Length > 0)
                {
                    Assert.Equal("Merhaba Dünya", Assert.Single(writes).Text);
                    break;
                }
                Assert.True(attempt == 0, "The IDE remained focused but no text was produced.");
                var feedback = ideRes.ToolCallIds.Select(id => new ToolCallOutputItem(id, "Editor focused. Empty line 1.")).ToList();
                ideRes = await responses.RunTurnAsync(settings.DefaultComputerUseModelId, AgentOrchestrator.DesktopInstructions,
                    idePrompt, null, true, "dyn-ide-direct-action", ideRes.ResponseId, feedback, null, default);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, true);
        }
    }
}
