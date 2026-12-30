using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// Comprehensive silent test suite validating all v1.2 systemic architecture upgrades (P1–P6)
/// with ZERO mouse, keyboard, or active browser interference.
/// </summary>
public sealed class V12ArchitectureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("CBV12Test");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _dir.Delete(true); } catch { }
    }

    // ─── P1: Process-Aware Safety Policy & Strict 3rd-Party / Payment Gating ───

    [Theory]
    [InlineData("# Gmail Gelen Kutusu Özeti.txt - Visual Studio Code", "Code")]
    [InlineData("WhatsApp_Notlari.md - Visual Studio Code", "code")]
    [InlineData("ChatGPT_Ders_Notlari.txt - Not Defteri", "notepad")]
    [InlineData("YouTube_Rapor.docx - Word", "WINWORD")]
    [InlineData("Telegram_Analiz.xlsx - Excel", "EXCEL")]
    [InlineData("Gmail_Rapor.txt - Visual Studio Code", null)]
    public void P1_LocalEditorWithMailOrChatInFilename_AllowsEnterAndMultilineTyping(string windowTitle, string? processName)
    {
        var policy = new ActionSafetyPolicy();
        const string goal = "tamam rapora onları da işle eksiklik kalmasın derli toplu";

        var (rMulti, _, msgMulti) = policy.EvaluateAction(
            new DesktopAction { Type = "type_text", Text = "Satır 1\nSatır 2\n- Ödeme özeti\n- E-posta özeti" },
            windowTitle, goal, processName);
        Assert.Equal(ActionRiskLevel.SafeAuto, rMulti);

        var (rEnter, _, msgEnter) = policy.EvaluateAction(
            new DesktopAction { Type = "hotkey", Keys = new() { "Enter" } },
            windowTitle, goal, processName);
        Assert.Equal(ActionRiskLevel.SafeAuto, rEnter);

        Assert.NotNull(msgMulti);
        Assert.NotNull(msgEnter);
    }

    [Fact]
    public void P1_RealEmailDraftingAllowsNewlines_WhileFinalSendAlwaysConfirms()
    {
        var policy = new ActionSafetyPolicy();

        // Multi-line drafting in Gmail body is allowed automatically
        var (rBody, _, _) = policy.EvaluateAction(
            new DesktopAction { Type = "type_text", Text = "Merhaba,\n\nRaporu ekledim.\nİyi çalışmalar." },
            "Yeni İleti - Gmail - Google Chrome", "E-posta taslağı hazırla", "chrome");
        Assert.Equal(ActionRiskLevel.SafeAuto, rBody);

        // Ctrl+Enter in Gmail MUST confirm (or block if "gönderme")
        var (rCtrlEnter, catCe, _) = policy.EvaluateAction(
            new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Enter" } },
            "Yeni İleti - Gmail - Google Chrome", "Bu e-postayı gönder", "chrome");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, rCtrlEnter);
        Assert.Equal("outbound_communication", catCe);

        // Clicking Gönder in Gmail MUST confirm even if user said "gönder"
        var (rSendBtn, _, _) = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Gönder" },
            "Yeni İleti - Gmail - Google Chrome", "Bu maili gönder", "chrome");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, rSendBtn);

        // Clicking Gönder when user said "taslak / gönderme" MUST be Blocked
        var (rSendBlocked, _, _) = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Gönder" },
            "Yeni İleti - Gmail - Google Chrome", "Taslak hazırla ama gönderme", "chrome");
        Assert.Equal(ActionRiskLevel.Blocked, rSendBlocked);
    }

    [Theory]
    [InlineData("WhatsApp - Google Chrome", "chrome", "Mesaj gönder")]
    [InlineData("Telegram", "Telegram", "Telegramdan mesaj at")]
    [InlineData("Instagram • Sohbetler - Google Chrome", "chrome", "Instagramdan yanıtla")]
    [InlineData("ChatGPT - Google Chrome", "chrome", "ChatGPT ile sohbet et ve bunu sor")]
    public void P1_ThirdPartyMessagingAndAiPlatforms_AlwaysConfirmSendAndEnter(string title, string proc, string goal)
    {
        var policy = new ActionSafetyPolicy();

        var (rEnter, _, _) = policy.EvaluateAction(
            new DesktopAction { Type = "hotkey", Keys = new() { "Enter" } }, title, goal, proc);
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, rEnter);

        var (rBtn, _, _) = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Send" }, title, goal, proc);
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, rBtn);
    }

    [Theory]
    [InlineData("Ödeme yap ve kart bilgilerini onayla", "click", "Ödemeyi Onayla")]
    [InlineData("Satın al", "click", "Buy Now")]
    [InlineData("Bu dosyayı kalıcı sil", "hotkey", "")]
    public void P1_PaymentsCardsAndPermanentDelete_AlwaysConfirmEvenIfRequested(string goal, string type, string targetName)
    {
        var policy = new ActionSafetyPolicy();
        var action = type == "hotkey"
            ? new DesktopAction { Type = "hotkey", Keys = new() { "Shift", "Delete" } }
            : new DesktopAction { Type = type, TargetName = targetName, Description = goal };
        var (risk, _, _) = policy.EvaluateAction(action, "Checkout - Google Chrome", goal, "chrome");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, risk);
    }

    // ─── P3: Full-Frame Vision Diff (Left + Right Half + Click Turns) ───

    [Fact]
    public void P3_VisionDiff_DetectsChangeOnRightHalfOfScreenEvenDuringClickTurn()
    {
        static ScreenSnapshot MakeSnap(bool drawRightPatch)
        {
            using var bmp = new Bitmap(320, 180, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(24, 28, 36));
                g.FillRectangle(Brushes.SteelBlue, 20, 20, 60, 40);
                if (drawRightPatch)
                    g.FillRectangle(Brushes.Gold, 220, 40, 80, 100); // Right half only!
            }
            var (hash, _, thumb) = ScreenCaptureEngine.ComputeHashAndDiffFromBitmap(bmp, null);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Jpeg);
            return new ScreenSnapshot
            {
                Width = 320,
                Height = 180,
                PerceptualHash = hash,
                Thumbnail = thumb,
                JpegBytes = ms.ToArray()
            };
        }

        var before = MakeSnap(drawRightPatch: false);
        var after = MakeSnap(drawRightPatch: true);

        // Right-half visual update MUST change dHash AND HasChanged even when the click was on the far left (30,30)!
        Assert.NotEqual(before.PerceptualHash, after.PerceptualHash);
        bool changed = ScreenCaptureEngine.HasChanged(before, after, new[]
        {
            new DesktopAction { Type = "click", X = 30, Y = 30 }
        });
        Assert.True(changed, "Right-half screen change after a left-side click must be detected!");
    }

    [Fact]
    public void P3_ResolveAppOrPathTarget_ExpandsEnvAndKnownFolders()
    {
        var expanded = ActionSafetyPolicy.ExpandKnownPathTokens(@"Desktop\test_rapor.txt");
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), expanded, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("test_rapor.txt", expanded, StringComparison.OrdinalIgnoreCase);

        var envExpanded = ActionSafetyPolicy.ExpandKnownPathTokens(@"%USERPROFILE%\Downloads\demo.html");
        Assert.DoesNotContain("%USERPROFILE%", envExpanded);
    }

    // ─── P5: Safe General Local File Tools (Create / Read / Append / Replace / Security Boundaries) ───

    [Fact]
    public void P5_LocalFileTools_CreateReadAppendReplace_AndBlockUnsafePaths()
    {
        var policy = new ActionSafetyPolicy();
        var filePath = Path.Combine(_dir.FullName, "Gmail Gelen Kutusu Özeti.txt");

        // Safe user/temp path is SafeAuto (no nagging confirmation for task-scoped file edits!)
        var (rWrite, _, _) = policy.EvaluateAction(new DesktopAction
        {
            Type = "write_text_file",
            AppOrPath = filePath,
            Text = "# Özet\n- Mail 1: Şğüöçıİ",
            Mode = "overwrite"
        }, "Visual Studio Code", "Raporu oluştur", "Code");
        Assert.Equal(ActionRiskLevel.SafeAuto, rWrite);

        // Write -> Read -> Append -> Replace
        var (okW, msgW, wp) = ComputerUseEngine.WriteUserTextFileSafely(filePath, "# Özet\n- Mail 1: Şğüöçıİ", "overwrite");
        Assert.True(okW, msgW);
        Assert.Equal(filePath, wp);

        var (okA, msgA, _) = ComputerUseEngine.WriteUserTextFileSafely(filePath, "- Mail 2: Eksiksiz eklendi", "append");
        Assert.True(okA, msgA);

        var (okRep, msgRep, _) = ComputerUseEngine.WriteUserTextFileSafely(filePath, "- Mail 1: Güncellendi Şğüöçıİ", "replace", "- Mail 1: Şğüöçıİ");
        Assert.True(okRep, msgRep);

        var (okR, readOut) = ComputerUseEngine.ReadUserTextFileSafely(filePath, 1, 50);
        Assert.True(okR, readOut);
        Assert.Contains("Mail 1: Güncellendi Şğüöçıİ", readOut);
        Assert.Contains("Mail 2: Eksiksiz eklendi", readOut);

        var (okList, listOut) = ComputerUseEngine.ListUserDirectorySafely(_dir.FullName);
        Assert.True(okList, listOut);
        Assert.Contains("Gmail Gelen Kutusu Özeti.txt", listOut);

        // Security boundaries MUST block system paths, executable writes, and DPAPI/secret files!
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(@"C:\Windows\System32\drivers\etc\hosts", false, out _, out _));
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(@"\\server\share\file.txt", false, out _, out _));
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(Path.Combine(_dir.FullName, "evil.ps1"), true, out _, out _));
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(Path.Combine(_dir.FullName, "run.bat"), true, out _, out _));
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(Path.Combine(_dir.FullName, ".env"), false, out _, out _));
        Assert.False(ActionSafetyPolicy.IsSafeUserFilePath(Path.Combine(AppSettings.GetAppDataRoot(), "openai_key.dpapi"), false, out _, out _));
    }

    // ─── P4 + P6: Task Scratchpad Compaction, Ping-Pong Loop Breaker & Delta-Prompt Economy ───

    [Fact]
    public void P4_PingPongLoopDetector_CatchesOscillatingCyclesAndNormalizesWaits()
    {
        var sigA = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Tab" } },
            new DesktopAction { Type = "wait", WaitMs = 500 }
        });
        var sigA2 = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Tab" } },
            new DesktopAction { Type = "wait", WaitMs = 250 }
        });
        Assert.Equal(sigA, sigA2); // Wait jitter must NOT fool cycle detector!

        var sigB = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "click", X = 1726, Y = 218 }
        });

        Assert.False(AgentOrchestrator.DetectPingPongCycle(new[] { sigA, sigB, sigA }));
        Assert.True(AgentOrchestrator.DetectPingPongCycle(new[] { sigA, sigB, sigA, sigB }));
    }

    private sealed class MockReplayHandler : HttpMessageHandler
    {
        public Func<JsonNode, CancellationToken, Task<string>> Reply = (_, _) => Task.FromResult("");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var body = await Reply(json, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
        }
    }

    [Fact]
    public async Task P4_P6_Orchestrator_DeltaPrompt_ScratchpadCompaction_LocalFileChain_And_NoFalseTerra()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 2 };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        using var memory = new MemoryStore(_dir.FullName);
        memory.AddSessionTurn("user", "Önceki tamamlanmış sohbet kaydı 12345");
        memory.UpsertMemory(new MemoryEntry { Category = "preference", Topic = "Kullanıcı", Keywords = "rapor", Content = "Raporları madde madde sever.", Importance = 4 });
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

        static string SseCompleted(string respId, string fnName, object args, long inputTokens = 4000)
        {
            var evt = new
            {
                type = "response.completed",
                response = new
                {
                    id = respId,
                    output = new object[]
                    {
                        new { type = "function_call", call_id = $"call_{respId}", name = fnName, arguments = JsonSerializer.Serialize(args) }
                    },
                    usage = new
                    {
                        input_tokens = inputTokens,
                        output_tokens = 80
                    }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        var reportFile = Path.Combine(_dir.FullName, "v12_report.txt");
        var capturedPrompts = new List<(int Turn, string Text, bool HasImage, string Model)>();
        int turnNo = 0;

        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");

            turnNo++;
            var inputArr = body["input"]!.AsArray();
            var userMsg = inputArr.Last()!;
            var contentArr = userMsg["content"]!.AsArray();
            string text = contentArr[0]!["text"]!.GetValue<string>();
            bool hasImage = contentArr.Any(c => c?["type"]?.GetValue<string>() == "input_image");
            string model = body["model"]!.GetValue<string>();
            capturedPrompts.Add((turnNo, text, hasImage, model));

            if (turnNo == 1)
            {
                // Turn 1: write file locally + attach working-memory progress_note!
                return Task.FromResult(SseCompleted("r1", "execute_desktop_actions", new
                {
                    progress_note = "Okunan mailler: [1] LTM Anomali, [2] Banka Ekstresi; rapor yazılıyor.",
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = reportFile, text = "Rapor v1.2\n- LTM Anomali\n- Banka Ekstresi", mode = "overwrite" }
                    }
                }, inputTokens: 3500));
            }
            if (turnNo == 2)
            {
                // Turn 2: chained turn right after pure local write -> verify Delta-Prompt & skipped redundant screenshot;
                // return high input_tokens (25000) to force smart compaction on Turn 3!
                return Task.FromResult(SseCompleted("r2", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "read_text_file", app_or_path = reportFile, start_line = 1, max_lines = 20 }
                    }
                }, inputTokens: 25000));
            }

            // Turn 3: post-compaction fresh chain -> MUST carry TASK_SCRATCHPAD with our progress_note!
            return Task.FromResult(SseCompleted("r3", "mark_task_complete", new { summary = "Rapor eksiksiz yazıldı ve doğrulandı." }));
        };

        var result = await agent.SubmitCommandAsync("Masaüstündeki raporu eksiksiz güncelle ve doğrula");
        Assert.True(result.Succeeded, result.StatusSummary);
        Assert.Equal(3, capturedPrompts.Count);

        // Turn 1 (fresh): has full USER GOAL, USER_PATHS, PREVIOUS_COMPLETED_TURNS, RELEVANT_MEMORY, OPEN WINDOWS, and image!
        Assert.Contains("USER GOAL:", capturedPrompts[0].Text);
        Assert.Contains("USER_PATHS:", capturedPrompts[0].Text);
        Assert.Contains("PREVIOUS_COMPLETED_TURNS", capturedPrompts[0].Text);
        Assert.Contains("OPEN WINDOWS:", capturedPrompts[0].Text);
        Assert.True(capturedPrompts[0].HasImage);

        // Turn 2 (chained after pure local write): Delta-Prompt omits PREVIOUS_COMPLETED_TURNS/RELEVANT_MEMORY AND skips redundant image!
        Assert.DoesNotContain("PREVIOUS_COMPLETED_TURNS", capturedPrompts[1].Text);
        Assert.DoesNotContain("RELEVANT_MEMORY:", capturedPrompts[1].Text);
        Assert.DoesNotContain("USER_PATHS:", capturedPrompts[1].Text);
        Assert.False(capturedPrompts[1].HasImage, "Chained turn after pure local file write should skip resending unchanged screenshot!");

        // Turn 3 (compacted after 25k token threshold): carries TASK_SCRATCHPAD with verified findings AND re-attaches fresh image!
        Assert.Contains("TASK_SCRATCHPAD", capturedPrompts[2].Text);
        Assert.Contains("LTM Anomali", capturedPrompts[2].Text);
        Assert.Contains("Banka Ekstresi", capturedPrompts[2].Text);
        Assert.True(capturedPrompts[2].HasImage);

        // Never escalated to expensive Terra!
        Assert.All(capturedPrompts, p => Assert.Equal("gpt-6-luna", p.Model));
        Assert.True(File.Exists(reportFile));
        Assert.Contains("Banka Ekstresi", await File.ReadAllTextAsync(reportFile));
    }

    [Fact]
    public async Task P4_Orchestrator_BreaksPingPongCycleAndNeverEscalatesLocalFileErrorsToTerra()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 2 };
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

        static string SseCall(string id, object[] actions)
        {
            var evt = new
            {
                type = "response.completed",
                response = new
                {
                    id,
                    output = new object[]
                    {
                        new
                        {
                            type = "function_call",
                            call_id = $"c_{id}",
                            name = "execute_desktop_actions",
                            arguments = JsonSerializer.Serialize(new { actions })
                        }
                    }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        var missingFileA = Path.Combine(_dir.FullName, "missing_a.txt");
        var missingFileB = Path.Combine(_dir.FullName, "missing_b.txt");
        var modelsSeen = new List<string>();
        bool sawLoopBreakerPrompt = false;
        int turn = 0;

        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            turn++;
            modelsSeen.Add(body["model"]!.GetValue<string>());
            var lastText = body["input"]!.AsArray().Last()!["content"]![0]!["text"]!.GetValue<string>();
            if (lastText.Contains("LOOP_BREAKER", StringComparison.Ordinal))
                sawLoopBreakerPrompt = true;

            // Oscillate A -> B -> A -> B repeatedly (all local File Not Found errors, zero GUI side effects!)
            var target = (turn % 2 == 1) ? missingFileA : missingFileB;
            return Task.FromResult(SseCall($"r{turn}", new object[]
            {
                new { type = "read_text_file", app_or_path = target }
            }));
        };

        var result = await agent.SubmitCommandAsync("Eksik raporu kontrol et");
        Assert.False(result.Succeeded);
        Assert.True(sawLoopBreakerPrompt, "First A->B->A->B oscillation must inject LOOP_BREAKER guidance.");
        Assert.Contains("döngü", result.StatusSummary, StringComparison.OrdinalIgnoreCase);
        Assert.True(turn <= 10, $"Ping-pong loop breaker must stop quickly, ran {turn} turns.");
        Assert.All(modelsSeen, m => Assert.Equal("gpt-6-luna", m)); // Local file errors must NEVER escalate to Terra!
    }

    // ─── v1.2.1: Q1–Q4 Verification, Natural Multi-Session Media Fast-Path & Live Step Chain ───

    [Theory]
    [InlineData("şu arka plandaki çalan müziği keser misin tamamen", "pause")]
    [InlineData("arka plandaki müziği durdur", "pause")]
    [InlineData("çalan şarkıyı susturur musun", "pause")]
    [InlineData("arkadaki videoyu kapatır mısın", "pause")]
    [InlineData("stop the background music completely", "pause")]
    [InlineData("müziği devam ettirir misin", "play")]
    [InlineData("resume the music", "play")]
    public void Q2_LocalFastPath_MatchesNaturalBackgroundMediaCommands(string command, string expectedState)
    {
        var match = new LocalFastPathExecutor().TryMatch(command);
        Assert.True(match.Matched, $"Expected media fast-path match for: {command}");
        var act = Assert.Single(match.Actions);
        Assert.Equal("media_state", act.Type);
        Assert.Equal(expectedState, act.Text);
    }

    [Theory]
    [InlineData("müzik çalıyor mu?")]
    [InlineData("videonun sesi %40 olsun")]
    [InlineData("arka plandaki müzik güzel mi?")]
    public void Q2_LocalFastPath_DoesNotFalseMatchMediaQuestions(string command)
    {
        var match = new LocalFastPathExecutor().TryMatch(command);
        Assert.False(match.Matched);
    }

    [Fact]
    public void Q4_LiveStepLabel_AdaptsDynamicallyToUserLanguageAndModelDescription()
    {
        // Prefers concise model description in ANY language (Turkish, English, German, Arabic, etc.)
        Assert.Equal("Gmail gelen kutusu okunuyor", AgentOrchestrator.FormatLiveStepLabel(
            new[] { new DesktopAction { Type = "click", Description = "Gmail gelen kutusu okunuyor" } }, "tr", "maillere bak"));
        Assert.Equal("Updating summary report", AgentOrchestrator.FormatLiveStepLabel(
            new[] { new DesktopAction { Type = "write_text_file", Description = "Updating summary report" } }, "en", "update report"));
        Assert.Equal("Bericht wird aktualisiert", AgentOrchestrator.FormatLiveStepLabel(
            new[] { new DesktopAction { Type = "write_text_file", Description = "Bericht wird aktualisiert" } }, "de", "Bericht aktualisieren"));

        // Instant localized fallback when model omits description
        Assert.Contains("rapor.txt", AgentOrchestrator.FormatLiveStepLabel(
            new[] { new DesktopAction { Type = "read_text_file", AppOrPath = @"Desktop\rapor.txt" } }, "tr", "rapora bak"));
        Assert.Contains("Reading", AgentOrchestrator.FormatLiveStepLabel(
            new[] { new DesktopAction { Type = "read_text_file", AppOrPath = @"Desktop\report.txt" } }, "en", "read report"));
    }

    [Fact]
    public async Task Q1_Q4_Orchestrator_PreservesCompletionSummaryAfterPriorSuccessAndEmitsLiveStepChain()
    {
        var replay = new MockReplayHandler();
        using var http = new HttpClient(replay) { Timeout = TimeSpan.FromSeconds(10) };
        var settings = new AppSettings { MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 2 };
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

        var emittedSteps = new List<(string Label, bool MarkDone, bool ClearAll)>();
        agent.StepProgressUpdated += (lbl, done, clr) => emittedSteps.Add((lbl, done, clr));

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

        var outFile = Path.Combine(_dir.FullName, "html_demo.html");
        int turn = 0;
        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            turn++;
            if (turn == 1)
            {
                // Step 1 succeeds (writes HTML file cleanly)
                return Task.FromResult(SseCall("t1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = outFile, text = "<h1>OK</h1>", mode = "overwrite", description = "HTML dosyası kaydediliyor" }
                    }
                }));
            }
            if (turn == 2)
            {
                // Step 2 hits a non-fatal scope guard (e.g., Win+R blocked — exactly like real task 69ed19d003d9!)
                return Task.FromResult(SseCall("t2", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "hotkey", keys = new[] { "Win", "R" }, description = "Doğrulama penceresi deneniyor" }
                    }
                }));
            }
            // Step 3: Model inspects fresh screen and calls mark_task_complete -> MUST NOT be overwritten with "Sonuç doğrulanamadı."!
            return Task.FromResult(SseCall("t3", "mark_task_complete", new { summary = "HTML dosyası başarıyla kaydedildi." }));
        };

        var result = await agent.SubmitCommandAsync("Tek bir HTML dosyası oluştur ve kaydet");
        Assert.True(result.Succeeded, result.StatusSummary);
        Assert.Equal("HTML dosyası başarıyla kaydedildi.", result.StatusSummary);
        Assert.Contains(emittedSteps, e => e.Label == "HTML dosyası kaydediliyor");
        Assert.True(emittedSteps.Last().ClearAll, "Live step chain should cleanly collapse when the task ends.");
    }

    // ─── v1.2.2: Realistic Multi-Page QA Workflow, Router Inflections, Ellipsis Focus & Progress Checkpoint ───

    [Fact]
    public async Task V122_Router_HandlesTurkishInflections_AffirmativeContinuation_And_ContinuousInheritance()
    {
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

        // 1. Real user phrasing with Turkish inflection "tıklayıp" + "tüm testleri yap dur diyene kadar" -> MUST route directly to Luna Desktop (0 Decisions calls!)
        var r1 = await router.RouteAsync(
            "kanka buradan start with ile butona tıklayıp adım adım tüm testleri yap dur diyene kadar bana durma",
            InputOrigin.Text, null, 0, "t-qa-1");
        Assert.True(r1.AllowDesktopActions, "Inflected Turkish command 'tıklayıp ... yap' must route directly to desktop execution.");
        Assert.Equal(ModelTier.LunaMedium, r1.PrimaryModel);
        Assert.Equal(0, decisionCalls);
        Assert.True(AgentOrchestrator.IsContinuousLoopRequested("kanka buradan start with ile butona tıklayıp adım adım tüm testleri yap dur diyene kadar bana durma"));

        // 2. Affirmative reply ("evet başla" / "evet kanka izin veriyorum") after a clarifying question -> MUST route with desktop tools (never read-only chat_only!)
        memory.AddSessionTurn("user", "Start with Basic Elements butonuna tıklayıp tüm testleri yap dur diyene kadar");
        memory.AddSessionTurn("assistant", "Örnek test verileriyle tüm challenge'lara başlayayım mı?");
        var r2 = await router.RouteAsync("evet başla", InputOrigin.Text, null, 0, "t-qa-2");
        Assert.True(r2.AllowDesktopActions, "'evet başla' after a desktop task question must keep desktop tools enabled!");
        Assert.Equal(0, decisionCalls);

        var r3 = await router.RouteAsync("evet kanka izin veriyorum", InputOrigin.Text, null, 0, "t-qa-3");
        Assert.True(r3.AllowDesktopActions);
    }

    [Fact]
    public void V122_FileUploadPingPongFix_And_FocusWindowEllipsisNormalization()
    {
        // Sequential upload of PNG then TXT into the SAME file input MUST have distinct core signatures (never false ping-pong!)
        var clickInput = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "click", X = 756, Y = 840 }
        });
        var typePng = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "click", X = 936, Y = 1054 },
            new DesktopAction { Type = "type_text", Text = "qa-upload-test.png" },
            new DesktopAction { Type = "hotkey", Keys = new() { "Enter" } }
        });
        var typeTxt = AgentOrchestrator.ComputeNormalizedCoreSignature(new[]
        {
            new DesktopAction { Type = "click", X = 926, Y = 1054 },
            new DesktopAction { Type = "type_text", Text = "qa-upload-test.txt" },
            new DesktopAction { Type = "hotkey", Keys = new() { "Enter" } }
        });
        Assert.NotEqual(typePng, typeTxt);
        Assert.False(AgentOrchestrator.DetectPingPongCycle(new[] { clickInput, typePng, clickInput, typeTxt }));

        // Truncated OPEN WINDOWS title with trailing '…' and optional '[proc]' suffix normalizes cleanly for focus_window!
        var (q1, p1) = UiAutomationEngine.NormalizeWindowQuery("Date Picker, Slider and File Upload Practice | Q…");
        Assert.Equal("Date Picker, Slider and File Upload Practice | Q", q1);
        Assert.Null(p1);

        var (q2, p2) = UiAutomationEngine.NormalizeWindowQuery("\"Date Picker, Slider and File Upload Practice | Q…\" [brave]");
        Assert.Equal("Date Picker, Slider and File Upload Practice | Q", q2);
        Assert.Equal("brave", p2);
    }

    [Fact]
    public async Task V122_ProgressDrivenOrchestrator_ExceedsOld35StepCutoffWhenProgressingAndCompletesCleanly()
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
                    },
                    usage = new { input_tokens = 3200, cached_input_tokens = 2400, output_tokens = 60 }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        // Simulate a realistic 40-step non-continuous multi-stage workflow making real progress on every step!
        var logFile = Path.Combine(_dir.FullName, "qa_progress.txt");
        int turn = 0;
        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            turn++;
            if (turn <= 40)
            {
                return Task.FromResult(SseCall($"p{turn}", "execute_desktop_actions", new
                {
                    progress_note = $"Completed QA challenge #{turn}/40",
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = logFile, text = $"step-{turn}", mode = "append", description = $"Challenge #{turn} işleniyor" }
                    }
                }));
            }
            return Task.FromResult(SseCall("p41", "mark_task_complete", new { summary = "40 adımlı QA paketi kesintisiz tamamlandı." }));
        };

        var result = await agent.SubmitCommandAsync("Form ve dosya yükleme görevlerini sırayla tamamla");
        Assert.True(result.Succeeded, result.StatusSummary);
        Assert.Equal("40 adımlı QA paketi kesintisiz tamamlandı.", result.StatusSummary);
        Assert.Equal(41, turn);
        Assert.Contains("step-40", await File.ReadAllTextAsync(logFile));
    }

    // ─── v1.2.3: Dynamic Resilience, Interrupted Progress Memory, HTML5 Drag, Clamping & Safe Workspace Editing ───

    [Fact]
    public void V123_MapImageToScreen_ClampsScrollAndEdgeRounding_WhileGuardingWildClicks()
    {
        var input = new NativeInputEngine();
        var snap = new ScreenSnapshot { Width = 1920, Height = 1200, VirtualLeft = 0, VirtualTop = 0, VirtualWidth = 1920, VirtualHeight = 1200 };

        // 1. Strict default preserves out-of-bounds exception for direct callers
        Assert.Throws<ArgumentOutOfRangeException>(() => input.MapImageToScreen(1920, 600, snap));

        // 2. clampToBounds=true (scroll / move / drag) never throws on edge or outside coordinates (fixes live S262 error!)
        var clampedRight = input.MapImageToScreen(1955, 1240, snap, clampToBounds: true);
        Assert.InRange(clampedRight.X, 0, 1920);
        Assert.InRange(clampedRight.Y, 0, 1200);
        var clampedNeg = input.MapImageToScreen(-30, -15, snap, clampToBounds: true);
        Assert.Equal((0, 0), clampedNeg);

        // 3. edgeTolerancePx=16 (clicks) gracefully handles off-by-one boundary rounding while rejecting wild coordinates
        var edgeClick = input.MapImageToScreen(1920, 1200, snap, edgeTolerancePx: 16);
        Assert.InRange(edgeClick.X, 1915, 1920);
        Assert.InRange(edgeClick.Y, 1195, 1200);
        Assert.Throws<ArgumentOutOfRangeException>(() => input.MapImageToScreen(2050, 600, snap, edgeTolerancePx: 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.MapImageToScreen(-50, 600, snap, edgeTolerancePx: 16));
    }

    [Fact]
    public void V123_BuildDragWaypoints_ProducesHtml5DragStartNudgeAndSmoothSteps()
    {
        // Short vertical sortable drag (exact real coordinates from live run S239)
        var shortDrag = NativeInputEngine.BuildDragWaypoints(692, 574, 692, 483);
        Assert.True(shortDrag.Count >= 11, $"HTML5 drag needs >=11 intermediate steps to trigger dragstart/dragover, got {shortDrag.Count}.");
        Assert.Equal((692, 566), shortDrag[0]); // 8px upward dragstart nudge
        Assert.Equal((692, 483), shortDrag[^1]); // Exact landing on drop target

        // Long horizontal kanban/slider drag
        var longDrag = NativeInputEngine.BuildDragWaypoints(200, 400, 980, 400);
        Assert.InRange(longDrag.Count, 12, 20);
        Assert.Equal((208, 400), longDrag[0]); // 8px rightward dragstart nudge
        Assert.Equal((980, 400), longDrag[^1]);
        for (int i = 1; i < longDrag.Count; i++)
            Assert.True(longDrag[i].X >= longDrag[i - 1].X, "Horizontal drag waypoints must progress monotonically.");

        // Zero-distance edge case
        var zero = NativeInputEngine.BuildDragWaypoints(500, 500, 500, 500);
        Assert.Equal(new[] { (500, 500) }, zero);
    }

    [Fact]
    public void V123_FocusWindowHelpers_InferAppSuffixAndCompoundBrandSegments()
    {
        Assert.Equal("brave", UiAutomationEngine.InferAppHintFromWindowTitle("Switch Windows and Tabs Practice | QA Playground - Brave"));
        Assert.Equal("chrome", UiAutomationEngine.InferAppHintFromWindowTitle("Inbox (3) - Google Chrome"));
        Assert.Equal("msedge", UiAutomationEngine.InferAppHintFromWindowTitle("Dashboard - Microsoft Edge"));
        Assert.Equal("code", UiAutomationEngine.InferAppHintFromWindowTitle("AgentOrchestrator.cs - Visual Studio Code"));
        Assert.Equal("excel", UiAutomationEngine.InferAppHintFromWindowTitle("Bütçe.xlsx - Excel"));
        Assert.Null(UiAutomationEngine.InferAppHintFromWindowTitle("Sadece Notlar"));

        // Truncated compound title preserves site/brand fallback segment when active tab changes (live run S228!)
        var segs = UiAutomationEngine.ExtractCompoundTitleSegments("Switch Windows and Tabs Practice | QA Playground…");
        Assert.Contains("QA Playground", segs);

        var multiSegs = UiAutomationEngine.ExtractCompoundTitleSegments("Sprint Board — Linear — Brave");
        Assert.Contains("Linear", multiSegs);
        Assert.Contains("Brave", multiSegs);
    }

    [Fact]
    public void V123_SafetyPolicy_AllowsWorkspaceEditingDelete_WhilePreservingStrictProtection()
    {
        var policy = new ActionSafetyPolicy();

        // 1. delete_selection inside non-sensitive browser/editor workspace -> SafeAuto
        var wsDeleteSel = policy.EvaluateAction(
            new DesktopAction { Type = "delete_selection" },
            activeWindowTitle: "Deep DOM Practice | QA Playground - Brave",
            userTaskContext: "bu sayfadaki tüm test görevlerini adım adım yap",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, wsDeleteSel.Risk);

        // 2. Clicking in-page "Delete" button inside non-sensitive web workspace during an interactive task -> SafeAuto
        var wsDeleteBtn = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Delete" },
            activeWindowTitle: "Dynamic List Practice | QA Playground - Brave",
            userTaskContext: "bu sayfadaki tüm test görevlerini örnek test verileriyle adım adım yap",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, wsDeleteBtn.Risk);

        // 3. STILL BLOCKED in File Explorer, Gmail, WhatsApp, or when user says "silme"!
        var explorerDel = policy.EvaluateAction(
            new DesktopAction { Type = "delete_selection" },
            activeWindowTitle: "Dosya Gezgini",
            userTaskContext: "tüm görevleri kontrol et",
            activeProcessName: "explorer");
        Assert.Equal(ActionRiskLevel.Blocked, explorerDel.Risk);

        var gmailDel = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Delete" },
            activeWindowTitle: "Gelen Kutusu - Gmail - Brave",
            userTaskContext: "tüm görevleri düzenle",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.Blocked, gmailDel.Risk);

        var explicitNoDel = policy.EvaluateAction(
            new DesktopAction { Type = "delete_selection" },
            activeWindowTitle: "Notes - Brave",
            userTaskContext: "formu düzenle ama hiçbir şeyi silme",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.Blocked, explicitNoDel.Risk);

        // 4. Shift+Delete STILL ALWAYS requires explicit confirmation even in a web workspace!
        var permDel = policy.EvaluateAction(
            new DesktopAction { Type = "hotkey", Keys = new() { "Shift", "Delete" } },
            activeWindowTitle: "Deep DOM Practice | QA Playground - Brave",
            userTaskContext: "bu sayfadaki tüm test görevlerini adım adım yap",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, permDel.Risk);
    }

    [Fact]
    public async Task V123_InterruptedTaskProgressMemory_PreservesContextAcrossTakeoverAndFollowUpReport()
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

        static string SseText(string id, string text)
        {
            var evt = new
            {
                type = "response.completed",
                response = new
                {
                    id,
                    output = new object[]
                    {
                        new { type = "message", content = new object[] { new { type = "output_text", text } } }
                    }
                }
            };
            return "data: " + JsonSerializer.Serialize(evt) + "\n\n";
        }

        var takeoverShown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.TakeoverPromptShown += s => takeoverShown.TrySetResult(s);

        var outFile = Path.Combine(_dir.FullName, "progress_mem.txt");
        int turn = 0;
        string? followUpPromptSent = null;

        replay.Reply = (body, ct) =>
        {
            if (body["questions"] != null)
            {
                var qText = body["input"]?.ToJsonString() ?? "";
                bool isReportQuery = qText.Contains("raporla", StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(isReportQuery
                    ? """{"answers":[{"name":"route_target","choice":"chat_only","confidence":0.95}]}"""
                    : """{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            }

            turn++;
            if (turn == 1)
            {
                return Task.FromResult(SseCall("t1", "execute_desktop_actions", new
                {
                    progress_note = "Dialogs (%100) ve iFrame (%100) tamamlandı; Auth Flows aşamasına geçildi.",
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = outFile, text = "milestone-1", mode = "overwrite" }
                    }
                }));
            }
            if (turn == 2)
            {
                _ = Task.Run(async () =>
                {
                    for (int i = 0; i < 40; i++)
                    {
                        if (monitor.TriggerTakeoverForTest("mouse_move")) break;
                        await Task.Delay(15);
                    }
                });
                return Task.FromResult(SseCall("t2", "execute_desktop_actions", new
                {
                    actions = new object[] { new { type = "wait", wait_ms = 2500 } }
                }));
            }

            // Turn 3: follow-up "şu ana kadar ne yaptın kısaca raporla" chat turn!
            followUpPromptSent = body["input"]!.AsArray().Last()!["content"]![0]!["text"]!.GetValue<string>();
            return Task.FromResult(SseText("t3", "Dialogs ve iFrame tamamlandı, ardından Auth Flows'ta durduruldu."));
        };

        var runningTask = agent.SubmitCommandAsync("Bu sayfadaki tüm test görevlerini adım adım yap, dur diyene kadar durma");
        await takeoverShown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await agent.SubmitCommandAsync("Kendim devam edeceğim", InputOrigin.Voice);
        var interrupted = await runningTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(interrupted.Succeeded);
        Assert.Contains("duraklatıldı", interrupted.StatusSummary);
        Assert.Contains("Dialogs (%100)", interrupted.StatusSummary);

        // Immediately ask what the agent did so far -> MUST receive full preserved progress in PREVIOUS_COMPLETED_TURNS!
        var report = await agent.SubmitCommandAsync("şu ana kadar ne yaptın kısaca raporla?");
        Assert.True(report.Succeeded);
        Assert.NotNull(followUpPromptSent);
        Assert.Contains("Dialogs (%100)", followUpPromptSent!);
        Assert.Contains("Auth Flows", followUpPromptSent!);
    }

    [Fact]
    public void V123_DesktopInstructions_EnforcesDynamicSectionCompletenessRule()
    {
        Assert.Contains("SECTION COMPLETENESS RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("scroll through the ENTIRE current view/section", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("progress_note", AgentOrchestrator.DesktopInstructions);
        Assert.DoesNotContain("randomly.online", AgentOrchestrator.DesktopInstructions, StringComparison.OrdinalIgnoreCase);
    }

    // ─── v1.2.4: Latency & Responsiveness Optimizations (L1-L4, Reasoning Effort Strictly Preserved at Medium) ───

    [Fact]
    public void V124_WaitScheduleAndDoubleWaitElimination_AcceleratesRoutineStepsWithoutBreakingStreamSettle()
    {
        // Short waits (350..899ms) now probe early at 160ms instead of sleeping the full budget!
        var shortWait = ComputerUseEngine.ComputeWaitSchedule(500);
        Assert.Equal(160, shortWait.InitialDelayMs);
        Assert.Equal(70, shortWait.PostChangeSettleMs);
        Assert.False(shortWait.WaitForSettle);

        // Medium waits (900..2999ms) wake cleanly with brief settle
        var medWait = ComputerUseEngine.ComputeWaitSchedule(1500);
        Assert.Equal(200, medWait.InitialDelayMs);
        Assert.False(medWait.WaitForSettle);

        // Long waits (>=3000ms, e.g. AI streaming/downloads) preserve full settle stabilization
        var streamWait = ComputerUseEngine.ComputeWaitSchedule(4000);
        Assert.True(streamWait.WaitForSettle);
        Assert.Equal(850, streamWait.PostChangeSettleMs);

        // Zero double-wait when batch already ended with wait/wait_for_screen_change!
        Assert.Equal(0, AgentOrchestrator.ComputePostBatchVerifyDelayMs(turboMode: false, endedWithWait: true, lastTurnHadMouseClick: true));
        Assert.Equal(95, AgentOrchestrator.ComputePostBatchVerifyDelayMs(turboMode: false, endedWithWait: false, lastTurnHadMouseClick: true));
        Assert.Equal(45, AgentOrchestrator.ComputePostBatchVerifyDelayMs(turboMode: false, endedWithWait: false, lastTurnHadMouseClick: false));
        Assert.Equal(25, AgentOrchestrator.ComputePostBatchVerifyDelayMs(turboMode: true, endedWithWait: false, lastTurnHadMouseClick: true));
    }

    [Fact]
    public void V124_SmartOcrAndEncodingProfile_SkipsHeavyOcrOnRichUiaAndUsesFastRoutineJpeg()
    {
        // Rich UIA tree (e.g. Chrome/Brave/VS Code with >=8 lines) skips ~140ms heavy Windows OCR
        string richTree = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"[Button] Item {i} click=(100,{i * 30})"));
        Assert.True(AgentOrchestrator.HasRichUiaTree(richTree));
        Assert.False(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: true, step: 1, hasRichUiaTree: true));
        Assert.False(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: true, step: 6, hasRichUiaTree: true));

        // Sparse UIA window (Canvas/Game/PDF/Image) STILL gets OCR on step 1 and every 6th step!
        Assert.False(AgentOrchestrator.HasRichUiaTree("No accessible UIA controls."));
        Assert.True(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: true, step: 1, hasRichUiaTree: false));
        Assert.False(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: true, step: 2, hasRichUiaTree: false));
        Assert.True(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: true, step: 6, hasRichUiaTree: false));
        Assert.False(AgentOrchestrator.ShouldRunHeavyOcrForWindow(enableLocalOcr: false, step: 1, hasRichUiaTree: false));

        // Routine capture uses fast Bilinear + leaner JPEG; obstacle/high-detail uses HighQualityBicubic + crisper JPEG
        var routine = ScreenCaptureEngine.ResolveCaptureEncodingProfile(76, highQuality: false);
        Assert.Equal(System.Drawing.Drawing2D.InterpolationMode.Bilinear, routine.Interp);
        Assert.Equal(72, routine.JpegQuality);

        var highQ = ScreenCaptureEngine.ResolveCaptureEncodingProfile(76, highQuality: true);
        Assert.Equal(System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic, highQ.Interp);
        Assert.Equal(82, highQ.JpegQuality);
    }

    [Fact]
    public async Task V124_OptimizedHttpClient_And_DirectRouting_KeepMediumReasoningAndLowerLatency()
    {
        using var optClient = ResponsesClient.CreateOptimizedHttpClient(TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromSeconds(45), optClient.Timeout);
        Assert.Equal("medium", new AppSettings().ReasoningEffort);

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

        // Clear desktop verbs bypass 463ms Decisions API directly to Luna Medium!
        var r1 = await router.RouteAsync("Tablodaki verileri güncelle ve sırala", InputOrigin.Text, null, 0, "t-v124-1");
        Assert.True(r1.AllowDesktopActions);
        Assert.Equal(ModelTier.LunaMedium, r1.PrimaryModel);
        Assert.Equal(0, decisionCalls);

        var r2 = await router.RouteAsync("Formu düzenle ve kaydet", InputOrigin.Text, null, 0, "t-v124-2");
        Assert.True(r2.AllowDesktopActions);
        Assert.Equal(0, decisionCalls);
    }

    [Fact]
    public void V124_DesktopInstructions_IncludesBatchAndWaitHygieneRule()
    {
        Assert.Contains("BATCH & WAIT HYGIENE RULE", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("Do NOT append wait(...)", AgentOrchestrator.DesktopInstructions);
    }

    [Fact]
    public async Task V124_Orchestrator_PreservesMediumReasoningAndCompletesFastBatchCleanly()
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

        var effList = new List<string>();
        var targetFile = Path.Combine(_dir.FullName, "batch_speed.txt");
        int turn = 0;
        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            effList.Add(body["reasoning"]?["effort"]?.GetValue<string>() ?? "");
            turn++;
            if (turn == 1)
            {
                return Task.FromResult(SseCall("s1", "execute_desktop_actions", new
                {
                    actions = new object[]
                    {
                        new { type = "write_text_file", app_or_path = targetFile, text = "satir-1\nsatir-2", mode = "overwrite" },
                        new { type = "read_text_file", app_or_path = targetFile, start_line = 1, max_lines = 10 }
                    }
                }));
            }
            return Task.FromResult(SseCall("s2", "mark_task_complete", new { summary = "Tek turda yazıldı ve doğrulandı." }));
        };

        var res = await agent.SubmitCommandAsync("Dosyayı düzenle ve doğrula");
        Assert.True(res.Succeeded, res.StatusSummary);
        Assert.All(effList, e => Assert.Equal("medium", e)); // Strictly preserves medium reasoning!
        Assert.Equal(2, turn);
    }

    // ─── v1.2.5: Event-Driven Lightweight Watcher, Pre-Action Stale Guard, Smart UIA & Live-Test Bug Fixes ───

    [Fact]
    public void V125_LightweightWatcherMode_ActivatesDuringActingAndThinkingOnly()
    {
        Assert.True(ScreenCaptureEngine.ShouldUseLightweightWatcher(AgentVisualState.Acting));
        Assert.True(ScreenCaptureEngine.ShouldUseLightweightWatcher(AgentVisualState.Thinking));
        Assert.False(ScreenCaptureEngine.ShouldUseLightweightWatcher(AgentVisualState.Idle));
        Assert.False(ScreenCaptureEngine.ShouldUseLightweightWatcher(AgentVisualState.Listening));
    }

    [Fact]
    public void V125_PreActionStaleGuard_DetectsRealPageNavigationWhileIgnoringUnreadBadgeTicks()
    {
        // Unchanged or unread badge counter tick -> NEVER false-aborts!
        Assert.False(ComputerUseEngine.IsSignificantTitleChange(
            "(1) Hastaneye Gitmeyelim - YouTube - Brave",
            "(2) Hastaneye Gitmeyelim - YouTube - Brave"));
        Assert.False(ComputerUseEngine.IsSignificantTitleChange(
            "Sigorta Çalışma Planı - Brave",
            "Sigorta Çalışma Planı - Brave"));

        // Actual page navigation or tab switch while model was thinking -> caught BEFORE clicking stale coordinates!
        Assert.True(ComputerUseEngine.IsSignificantTitleChange(
            "(1) Hastaneye Gitmeyelim - YouTube - Brave",
            "Mr. Beast YouTube'u Nasıl Değiştirdi? - YouTube - Brave"));
        Assert.True(ComputerUseEngine.IsSignificantTitleChange(
            "Sigorta Çalışma Planı - Brave",
            "DeepSeek - Brave"));
    }

    [Fact]
    public void V125_SmartUiaPrioritization_SurfacesAllBrowserTabsFirstAndDeduplicatesNoise()
    {
        var raw = new List<UiElementSummary>
        {
            new("Feed Item 1", "", "ListItem", 100, 300, 400, 40, true),
            new("Play", "btn1", "Button", 200, 500, 40, 40, true),
            new("Play", "btn1", "Button", 202, 501, 40, 40, true), // duplicate within 10px bucket
            new("Search", "sb", "Edit", 300, 60, 400, 32, true),
            new("Sigorta Çalışma Planı", "", "TabItem", 40, 10, 160, 32, true, "[selected]"),
            new("YouTube", "", "TabItem", 210, 10, 160, 32, true, ""),
            new("GitHub", "", "TabItem", 380, 10, 160, 32, true, "")
        };

        var ranked = UiAutomationEngine.PrioritizeAndDeduplicateControls(raw, 6);
        Assert.Equal(6, ranked.Count); // duplicate "Play" collapsed
        Assert.Equal("TabItem", ranked[0].ControlType);
        Assert.Equal("[selected]", ranked[0].StateTag);
        Assert.Equal("TabItem", ranked[1].ControlType);
        Assert.Equal("TabItem", ranked[2].ControlType);
        Assert.Equal("Edit", ranked[3].ControlType); // inputs precede generic buttons/lists
        Assert.Equal("Button", ranked[4].ControlType);
        Assert.Equal("ListItem", ranked[5].ControlType);
    }

    [Fact]
    public async Task V125_LiveTestFixes_ReadOnlyScreenQuestionsRouteToChat_And_LowConfSteerIgnored()
    {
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
        replay.Reply = (_, _) =>
        {
            decisionCalls++;
            // Simulate real 15:03:00 low-confidence STT glitch ("Biraz daha iyi.", conf=0.33)
            return Task.FromResult("""{"answers":[{"name":"is_garbled_noise","probability":0.25},{"name":"mid_task_action","choice":"steer_active_task","confidence":0.33}]}""");
        };

        // 1. Pure screen-reading questions MUST route to read-only Q&A (0 Decisions calls, no desktop tool bloat!)
        foreach (var q in new[] { "Şu an Brave tarayıcısında ne var?", "ChatGPT ne yazmış?", "Ne yorumlar gelmiş?" })
        {
            var r = await router.RouteAsync(q, InputOrigin.Voice, null, 0, "t-q");
            Assert.False(r.AllowDesktopActions, $"Read-only question should NOT open desktop tools: {q}");
            Assert.Equal(ModelTier.LunaMedium, r.PrimaryModel);
        }
        Assert.Equal(0, decisionCalls);

        // 2. Question that ALSO asks for a click ("Emojiler kısmına tıklar mısın? Bir emojilerde ne var?") MUST keep desktop actions!
        var rAct = await router.RouteAsync("Emojiler kısmına tıklar mısın? Bir emojilerde ne var?", InputOrigin.Voice, null, 0, "t-act");
        Assert.True(rAct.AllowDesktopActions);
        Assert.Equal(0, decisionCalls);

        // 3. Low-confidence STT glitch ("Biraz daha iyi.", conf=0.33) MUST be ignored instead of steering/breaking active task!
        var (midAction, _) = await router.ClassifyMidTaskSpeechAsync("Biraz daha iyi.", "Yorumlara gel.", "t-mid");
        Assert.Equal(MidTaskSpeechAction.IgnoreNoise, midAction);
    }

    [Fact]
    public void V125_LiveTestFix_NegationWithAbandonmentAndFollowUp_PreservesActionableCommand()
    {
        // Exact 15:02:06 real live utterance — previously swallowed "Geri gel. Aşağı in biraz bildirimlerde."!
        var extracted = AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint(
            "Sen tıklama, tıklama ona, boş ver. Geri gel. Aşağı in biraz bildirimlerde.");
        Assert.NotNull(extracted);
        Assert.Equal("Geri gel. Aşağı in biraz bildirimlerde", extracted);

        // Pure prohibition without positive follow-up still stops cleanly (returns null)!
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Tıklama ona, boş ver."));
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Gönderme, sakın basma."));
    }

    [Fact]
    public void V125_LiveTestFix_OpenReplyBoxOnly_AllowsSocialReplyButton_WhileKeepingSendStrictlyGated()
    {
        var policy = new ActionSafetyPolicy();

        // 1. Opening the empty reply box on YouTube when explicitly told ONLY to click Reply button -> SafeAuto (no nagging!)
        var openReply = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Yanıtla" },
            activeWindowTitle: "Daha 17 - Büyük Oyun - YouTube - Brave",
            userTaskContext: "Ardından altına yanıtla butonuna basar mısın?",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, openReply.Risk);

        var openReplyConstrained = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Yanıtla" },
            activeWindowTitle: "Daha 17 - Büyük Oyun - YouTube - Brave",
            userTaskContext: "Şu an mesaj paylaşmayacağız. Sadece yanıtla butonuna basacaksın.",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.SafeAuto, openReplyConstrained.Risk);

        // 2. Writing & sending/posting a reply or messaging on WhatsApp/Instagram -> STILL 100% RequiresConfirmation!
        var sendReply = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Yanıtla" },
            activeWindowTitle: "Daha 17 - Büyük Oyun - YouTube - Brave",
            userTaskContext: "Bu yoruma teşekkür yaz ve gönder",
            activeProcessName: "brave");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, sendReply.Risk);

        var instaReply = policy.EvaluateAction(
            new DesktopAction { Type = "click", TargetName = "Yanıtla" },
            activeWindowTitle: "Instagram • Sohbetler - Google Chrome",
            userTaskContext: "Instagramdan yanıtla",
            activeProcessName: "chrome");
        Assert.Equal(ActionRiskLevel.RequiresConfirmation, instaReply.Risk);
    }

    [Theory]
    [InlineData("geri gel", "Alt+Left")]
    [InlineData("önceki sayfaya dön", "Alt+Left")]
    [InlineData("ileri git", "Alt+Right")]
    [InlineData("sayfayı yenile", "F5")]
    [InlineData("yeni sekme aç", "Ctrl+T")]
    [InlineData("pencereyi sola yasla", "Win+Left")]
    [InlineData("sağa yasla", "Win+Right")]
    public void V125_NewZeroCostLocalFastPaths_MatchUnambiguousBrowserAndWindowShortcuts(string command, string expectedKeys)
    {
        var match = new LocalFastPathExecutor().TryMatch(command);
        Assert.True(match.Matched, $"Expected $0 local fast-path match for: {command}");
        var act = Assert.Single(match.Actions);
        Assert.Equal("hotkey", act.Type);
        Assert.Equal(expectedKeys, string.Join("+", act.Keys ?? []));
        Assert.Contains("GROUNDING & MULTI-TAB RULE", AgentOrchestrator.DesktopInstructions);
    }

    // ─── v1.3.0: Physical Keystrokes, Temporal Storyboard, Local Visual Reflex, Short Compaction & Turkish Chat ───

    [Fact]
    public void V130_PhysicalKeystrokePlanner_UsesRealVkAndShiftForAsciiPunctuation_AndUnicodeForTurkish()
    {
        static short MockScanner(char ch) => ch switch
        {
            >= 'a' and <= 'z' => (short)char.ToUpperInvariant(ch),
            >= 'A' and <= 'Z' => (short)((1 << 8) | ch), // Shift + VK
            >= '0' and <= '9' => (short)ch,
            ' ' => 0x20,
            ',' => 0xBC, // VK_OEM_COMMA
            '.' => 0xBE, // VK_OEM_PERIOD
            ';' => 0xBA, // VK_OEM_1
            '!' => (short)((1 << 8) | '1'),
            _ => -1 // Turkish / AltGr -> Unicode fallback
        };

        var plan = NativeInputEngine.PlanKeystrokes("Hi, Çığlık! 2026.", MockScanner);
        Assert.Equal(17, plan.Count);

        // 'H' -> physical VK + Shift
        Assert.False(plan[0].UseUnicode);
        Assert.True(plan[0].Shift);
        Assert.Equal((ushort)'H', plan[0].Vk);

        // ',' -> physical VK_OEM_COMMA (never dropped by Chromium/React typing tests!)
        var comma = plan.Single(p => p.RawChar == ',');
        Assert.False(comma.UseUnicode);
        Assert.Equal((ushort)0xBC, comma.Vk);

        // '.' -> physical VK_OEM_PERIOD
        var period = plan.Single(p => p.RawChar == '.');
        Assert.False(period.UseUnicode);
        Assert.Equal((ushort)0xBE, period.Vk);

        // Turkish diacritics ('Ç', 'ı', 'ğ') -> layout-safe KEYEVENTF_UNICODE!
        foreach (char tr in new[] { 'Ç', 'ı', 'ğ' })
        {
            var steps = plan.Where(p => p.RawChar == tr).ToList();
            Assert.NotEmpty(steps);
            Assert.All(steps, step => Assert.True(step.UseUnicode, $"Turkish char '{tr}' should use layout-independent Unicode."));
        }
    }

    [Fact]
    public void V130_PixelDiffAnalyzer_FindsExactCentroidForFlashingTileToastAndAimTargetWithExclusion()
    {
        using var baseline = new System.Drawing.Bitmap(800, 500, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(baseline))
            g.Clear(System.Drawing.Color.FromArgb(43, 135, 209)); // Human Benchmark blue background

        // 1. Static identical screen -> Changed=false (zero hallucination!)
        using (var same = (System.Drawing.Bitmap)baseline.Clone())
        {
            var noDiff = ScreenCaptureEngine.AnalyzeBitmapPixelDiff(baseline, same);
            Assert.False(noDiff.Changed);
            Assert.Equal(0, noDiff.DiffRatio);
        }

        // 2. Fleeting white flash / Windows toast pop-up centered at (620, 380)
        using (var flash = (System.Drawing.Bitmap)baseline.Clone())
        {
            using (var g = System.Drawing.Graphics.FromImage(flash))
                g.FillRectangle(System.Drawing.Brushes.White, 570, 330, 100, 100);
            var flashDiff = ScreenCaptureEngine.AnalyzeBitmapPixelDiff(baseline, flash, pixelDeltaThreshold: 26, sampleStep: 4);
            Assert.True(flashDiff.Changed);
            Assert.InRange(flashDiff.CenterX, 614, 626);
            Assert.InRange(flashDiff.CenterY, 374, 386);
            Assert.InRange(flashDiff.BoxW, 92, 108);
            Assert.InRange(flashDiff.BoxH, 92, 108);
        }

        // 3. Aim Trainer transition: old target at (200,200) vanishes while new target spawns at (600,350)!
        //    Exclusion radius around last click (200,200) isolates ONLY the newly spawned target at (600,350)!
        using var prevTargetFrame = (System.Drawing.Bitmap)baseline.Clone();
        using (var g = System.Drawing.Graphics.FromImage(prevTargetFrame))
            g.FillEllipse(System.Drawing.Brushes.White, 160, 160, 80, 80); // old target at (200, 200)

        using var nextTargetFrame = (System.Drawing.Bitmap)baseline.Clone();
        using (var g = System.Drawing.Graphics.FromImage(nextTargetFrame))
            g.FillEllipse(System.Drawing.Brushes.White, 560, 310, 80, 80); // new target at (600, 350)

        var isolated = ScreenCaptureEngine.AnalyzeBitmapPixelDiff(
            prevTargetFrame, nextTargetFrame,
            pixelDeltaThreshold: 26, sampleStep: 4,
            excludeX: 200, excludeY: 200, excludeRadiusPx: 75);
        Assert.True(isolated.Changed);
        Assert.InRange(isolated.CenterX, 592, 608);
        Assert.InRange(isolated.CenterY, 342, 358);
    }

    [Fact]
    public void V130_StoryboardComposer_ProducesCleanNumberedGridForMultiFrameFlashes()
    {
        var frames = new List<(System.Drawing.Bitmap Frame, ScreenCaptureEngine.TemporalFrameEvent Meta)>();
        try
        {
            for (int i = 1; i <= 4; i++)
            {
                var bmp = new System.Drawing.Bitmap(320, 200, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Navy);
                    g.FillRectangle(System.Drawing.Brushes.White, i * 50, 50, 45, 45);
                }
                frames.Add((bmp, new ScreenCaptureEngine.TemporalFrameEvent(i, i * 450, 500 + i * 60, 400, 500 + i * 60, 400, 45, 45, 0.08)));
            }

            using var grid = ScreenCaptureEngine.ComposeNumberedStoryboard(frames, tileWidth: 320, tileHeight: 200);
            Assert.True(grid.Width >= 640);
            Assert.True(grid.Height >= 400);
        }
        finally
        {
            foreach (var (bmp, _) in frames) bmp.Dispose();
        }
    }

    [Fact]
    public void V130_ToolSchemaAndParser_SupportsCaptureTemporalEventsAndWatchAndClickChange()
    {
        var snap = new ScreenSnapshot { Width = 1280, Height = 800, VirtualWidth = 1920, VirtualHeight = 1200 };
        var actions = new List<DesktopAction>();
        var callIds = new List<string>();
        var mems = new List<(string, string, string)>();
        bool done = false, esc = false;
        string? escReason = null, progNote = null;
        (int X, int Y, int W, int H)? crop = null;
        (int X, int Y, int W, int H, int DurationMs, int MaxFrames, int? ClickFirstX, int? ClickFirstY)? temporal = null;

        // 1. Parse capture_temporal_events with click_first_x/y
        var tempItem = System.Text.Json.Nodes.JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_temp_1",
            "name": "capture_temporal_events",
            "arguments": "{\"x\":200,\"y\":150,\"width\":700,\"height\":450,\"duration_ms\":4000,\"max_frames\":5,\"click_first_x\":640,\"click_first_y\":440}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(tempItem, snap, actions, callIds, mems,
            ref done, ref esc, ref escReason, ref crop, ref progNote, 12, ref temporal);
        Assert.NotNull(temporal);
        Assert.Equal((200, 150, 700, 450, 4000, 5, (int?)640, (int?)440), temporal!.Value);

        // 2. Parse watch_and_click_change + type_text(mode='keystrokes')
        var actItem = System.Text.Json.Nodes.JsonNode.Parse("""
        {
            "type": "function_call",
            "call_id": "call_act_2",
            "name": "execute_desktop_actions",
            "arguments": "{\"actions\":[{\"type\":\"watch_and_click_change\",\"x\":240,\"y\":180,\"width\":800,\"height\":420,\"mode\":\"centroid\",\"repeat_count\":30,\"timeout_ms\":15000},{\"type\":\"type_text\",\"text\":\"Hello, world.\",\"mode\":\"keystrokes\"}]}"
        }
        """)!;
        ResponsesClient.ParseCompletedOutputItem(actItem, snap, actions, callIds, mems,
            ref done, ref esc, ref escReason, ref crop, ref progNote, 12, ref temporal);
        Assert.Equal(2, actions.Count);
        Assert.Equal("watch_and_click_change", actions[0].Type);
        Assert.Equal(240, actions[0].X);
        Assert.Equal(800, actions[0].Width);
        Assert.Equal(30, actions[0].RepeatCount);
        Assert.Equal("centroid", actions[0].Mode);
        Assert.True(ResponsesClient.ValidAction(actions[0]));
        Assert.Equal("keystrokes", actions[1].Mode);
        Assert.True(ResponsesClient.ValidAction(actions[1]));
    }

    [Fact]
    public void V130_ShortVisualCompaction_NaturalTurbo_And_TurkishCommentaryRouting()
    {
        // Cache-preserving smart compaction (v2.3.1): preserves OpenAI prompt cache chains across 14 steps instead of
        // destructive 5-step Turbo resets, relying primarily on actual token growth (24k/28k)!
        Assert.Equal(14, AgentOrchestrator.GetCompactionIntervalSteps(continuousLoop: true, turboMode: false));
        Assert.Equal(14, AgentOrchestrator.GetCompactionIntervalSteps(continuousLoop: false, turboMode: true));
        Assert.Equal(14, AgentOrchestrator.GetCompactionIntervalSteps(continuousLoop: false, turboMode: false));

        // Natural speed phrases trigger Turbo without breaking routine tasks
        Assert.True(AgentOrchestrator.IsTurboSpeedRequested("bunu seri yap kanka"));
        Assert.True(AgentOrchestrator.IsTurboSpeedRequested("hedefi anında tıkla"));
        Assert.True(AgentOrchestrator.IsTurboSpeedRequested("çabuk bitir"));
        Assert.False(AgentOrchestrator.IsTurboSpeedRequested("raporu masaüstüne kaydet"));

        // Live Vision / Reflex / Keystroke guidance present in DesktopInstructions
        Assert.Contains("capture_temporal_events", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("watch_and_click_change", AgentOrchestrator.DesktopInstructions);
        Assert.Contains("mode='keystrokes'", AgentOrchestrator.DesktopInstructions);
    }

    [Fact]
    public async Task V130_TurkishConversationalCommentary_RoutesToChatWithoutFalseDesktopTriggers()
    {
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

        foreach (var phrase in new[]
        {
            "Test 17'ye kadar geldim. Sayıyı hatırlayıp yazmana helal olsun.",
            "Zaten aynı sitedeydik de farklı bir teste geçemedik ama neyse.",
            "Tamam, bu testler de güzel geçti. Tamam, başka bir test açacağım sana.",
            "Ozan, sen hatırlayıp ve kare seçmede ya da direkt göremediğin için sıkıntı yaşıyorsun, benim anladığım kadarıyla."
        })
        {
            var r = await router.RouteAsync(phrase, InputOrigin.Voice, null, 0, "t-comm");
            Assert.False(r.AllowDesktopActions, $"Conversational commentary must NOT trigger desktop tools: {phrase}");
            Assert.Equal(ModelTier.LunaMedium, r.PrimaryModel);
        }
        Assert.Equal(0, decisionCalls);

        // Explicit imperative alongside commentary STILL routes to desktop execution!
        var rCmd = await router.RouteAsync("Başka bir test açacağım sana, hadi başla", InputOrigin.Voice, null, 0, "t-cmd");
        Assert.True(rCmd.AllowDesktopActions);
    }

    [Fact]
    public async Task V130_Orchestrator_HandlesCaptureTemporalEventsEndToEnd_WithZeroHallucination()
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

        int turn = 0;
        string? secondTurnPrompt = null;
        bool secondTurnHadStoryboardImage = false;

        replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""");
            turn++;
            if (turn == 1)
            {
                return Task.FromResult(SseCall("tm1", "capture_temporal_events", new
                {
                    x = 100, y = 100, width = 360, height = 240, duration_ms = 650, max_frames = 3
                }));
            }
            var content = body["input"]!.AsArray().Last()!["content"]!.AsArray();
            secondTurnPrompt = content[0]!["text"]!.GetValue<string>();
            secondTurnHadStoryboardImage = content.Any(c => c?["type"]?.GetValue<string>() == "input_image");
            return Task.FromResult(SseCall("tm2", "mark_task_complete", new { summary = "Geçici görsel olay taraması tamamlandı." }));
        };

        var result = await agent.SubmitCommandAsync("Ekranda anlık beliren bildirimi veya yanıp sönen kareyi yakala");
        Assert.True(result.Succeeded, result.StatusSummary);
        Assert.Equal(2, turn);
        Assert.NotNull(secondTurnPrompt);
        Assert.Contains("TEMPORAL_STORYBOARD", secondTurnPrompt!);
        Assert.True(secondTurnHadStoryboardImage, "Storyboard image must be delivered to the next vision turn!");
    }
}
