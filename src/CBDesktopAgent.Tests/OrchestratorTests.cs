using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

// Real orchestrator, local disposable databases and scripted HTTP timing. No network or user inputs.
public sealed class OrchestratorTests : IDisposable
{
    private sealed class Replay : HttpMessageHandler
    {
        public Func<JsonNode, CancellationToken, Task<string>> Reply = (_, _) => Task.FromResult("");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.Content is MultipartFormDataContent ? new JsonObject { ["audio"] = true } :
                JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var body = await Reply(json, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
        }
    }

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("CBReplay");
    private readonly Replay _replay = new();
    private readonly HttpClient _http;
    private readonly AgentOrchestrator _agent;
    private readonly MemoryStore _memory;
    private readonly CostBudgetTracker _budget;
    private readonly ResponsesClient _responses;
    private readonly UserTakeoverMonitor _monitor;
    private readonly AppSettings _settings = new()
    {
        MicrophoneEnabled = false, EnableLocalOcr = false, SaveDiagnosticLogs = false, DailyBudgetUsd = 1
    };

    public OrchestratorTests()
    {
        _http = new(_replay) { Timeout = TimeSpan.FromSeconds(10) };
        var secrets = new DpapiSecretStore(_dir.FullName);
        secrets.SaveApiKey("local-test-only");
        _memory = new(_dir.FullName);
        _budget = new(_settings, _dir.FullName);
        var decisions = new DecisionsClient(_http, _settings, secrets, _budget);
        var fast = new LocalFastPathExecutor();
        var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        _monitor = new UserTakeoverMonitor();
        var safety = new ActionSafetyPolicy();
        _responses = new(_http, _settings, secrets, _budget);
        _agent = new(_settings, secrets, screen, new(_settings), input, uia, _monitor,
            new(_settings, input, uia, screen, safety, new(), _monitor), new(_http, _settings, secrets, _budget),
            new(_settings, secrets, _budget), decisions, _responses, new(_settings, fast, decisions, _memory),
            fast, _memory, _budget, safety, new());
    }

    private static string Event(object item) => "data: " + JsonSerializer.Serialize(item) + "\n\n";
    private static string Reply(string? name = null, object? args = null)
    {
        object[] output = name == null ? [] : [new { type = "function_call", call_id = "c1", name, arguments = JsonSerializer.Serialize(args) }];
        return Event(new { type = "response.completed", response = new { id = "r1", output } });
    }
    private static string Chat(string message) => Event(new { type = "response.output_text.delta", delta = message }) + Reply();
    private const string Steer = """{"answers":[{"name":"mid_task_action","choice":"steer_active_task","confidence":0.99}]}""";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task ChatOnlyNeverExposesToolsEvenWithComputerControl()
    {
        bool tools = false;
        _replay.Reply = (body, _) =>
        {
            if (body["questions"] != null)
                return Task.FromResult("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.36}]}""");
            tools = body["tools"] != null;
            return Task.FromResult(Chat("Önerim"));
        };
        var result = await _agent.SubmitCommandAsync("Tam ekrandan.", InputOrigin.Voice);
        Assert.False(tools);
        Assert.Equal("Önerim", result.StatusSummary);
        Assert.Empty(result.StepsExecuted);
    }

    [Fact]
    public async Task LateSteeringAfterCompletionBecomesASeparateTurn()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var classify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int turns = 0;
        _replay.Reply = async (body, ct) =>
        {
            if (body["questions"] != null)
            {
                decision.TrySetResult();
                await classify.Task.WaitAsync(ct);
                return Steer;
            }
            if (++turns == 1)
            {
                first.TrySetResult();
                await finish.Task.WaitAsync(ct);
            }
            return Reply("mark_task_complete", new { summary = "Görüntü doğrulandı" });
        };
        var a = _agent.SubmitCommandAsync("Dosya adını kontrol et");
        await first.Task.WaitAsync(Timeout);
        var b = _agent.SubmitCommandAsync("Dosya boyutunu kontrol et");
        await decision.Task.WaitAsync(Timeout);
        finish.SetResult();
        await a.WaitAsync(Timeout);
        classify.SetResult();
        var res = await b.WaitAsync(Timeout);
        Assert.Equal(2, turns);
        Assert.Equal("gpt-6-luna", res.ModelUsed);
        Assert.Equal(1, res.ModelCallCount);
        Assert.False(_agent.IsDesktopTaskActive);
    }

    [Fact]
    public async Task ParallelChatThenProhibitionCancelsPendingRequest()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new StringBuilder();
        _agent.ParallelChatUpdated += (delta, _) => chat.Append(delta);
        _replay.Reply = async (body, ct) =>
        {
            if (body["tools"] == null) return Chat("Buradayım");
            started.TrySetResult();
            await Task.Delay(Timeout, ct);
            return Reply();
        };
        var task = _agent.SubmitCommandAsync("Dosya adını kontrol et");
        await started.Task.WaitAsync(Timeout);
        await _agent.SubmitCommandAsync("Beni duyuyor musun?");
        Assert.True(_agent.IsDesktopTaskActive);
        Assert.Equal("Buradayım", chat.ToString());
        await _agent.SubmitCommandAsync("Gönderme.");
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("25", result.StatusSummary);
        Assert.Empty(result.StepsExecuted);
    }

    [Fact]
    public async Task CroppedImageActuallyReachesNextTurn()
    {
        bool cropped = false;
        int count = 0;
        _replay.Reply = (body, _) =>
        {
            if (++count == 1) return Task.FromResult(Reply("request_regional_zoom", new { x = 70, y = 70, width = 320, height = 160 }));
            var context = body["input"]![1]!["content"]![0]!["text"]!.GetValue<string>();
            cropped = context.Contains("320x160") && context.Contains("crop=True") && body["input"]![0]!["call_id"]!.GetValue<string>() == "c1";
            return Task.FromResult(Reply("mark_task_complete", new { summary = "Okundu" }));
        };
        var result = await _agent.SubmitCommandAsync("Dosya adını incele");
        Assert.True(cropped);
        Assert.Equal("Okundu", result.StatusSummary);
    }

    [Fact]
    public async Task NarrationAndTruncatedStreamsNeverCountAsCompletion()
    {
        async Task<ResponsesTurnResult> Run(string data)
        {
            _replay.Reply = (_, _) => Task.FromResult(data);
            return await _responses.RunTurnAsync("gpt-6-luna", "Test", "test", null, true, "t", null, null, null, default);
        }
        var note = await Run(Chat("Deniyorum"));
        Assert.True(note.Success);
        Assert.False(note.TaskCompleted);
        Assert.False((await Run(Event(new { type = "response.output_text.delta", delta = "ok" }))).Success);
        Assert.False((await Run(Reply("execute_desktop_actions", new { actions = new[] { new { type = "click" } } }))).Success);
        Assert.False((await Run(Reply("execute_desktop_actions", new { actions = Enumerable.Repeat(new { type = "wait" }, 7) }))).Success);
    }

    [Fact]
    public async Task ScreenOffDoesNotCaptureOrAct()
    {
        _settings.ScreenTrackingEnabled = false;
        using var screen = new ScreenCaptureEngine(_settings);
        Assert.Null(await screen.CaptureNowAsync());
        Assert.Null(screen.CaptureRegionalCrop(100, 100));
        var result = await _agent.SubmitCommandAsync("Dosya içeriğini kontrol et");
        Assert.False(result.Succeeded);
        Assert.Equal(0, result.ModelCallCount);
    }

    [Fact]
    public void BudgetReservationAndNewestContextArePreserved()
    {
        using var reserve = _budget.TryReserve(0.7m, out _);
        Assert.NotNull(reserve);
        Assert.Null(_budget.TryReserve(0.7m, out _));
        _memory.AddSessionTurn("assistant", new string('x', 200));
        _memory.AddSessionTurn("user", "Benim günlüğüm.md");
        Assert.Contains("Benim günlüğüm.md", _memory.FormatRecentConversation(4, 55));
    }

    [Fact]
    public async Task ReplacementCancelsTheOldRequestBeforeStartingTheNext()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int turns = 0;
        bool cancelled = false;
        _replay.Reply = async (body, ct) =>
        {
            if (++turns == 1)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout, ct); }
                finally { cancelled = ct.IsCancellationRequested; }
            }
            return Reply("mark_task_complete", new { summary = cancelled ? "Yeni hedef" : "Eski hedef" });
        };
        var first = _agent.SubmitCommandAsync("Dosya adını kontrol et");
        await started.Task.WaitAsync(Timeout);
        var second = await _agent.SubmitCommandAsync("Bunu bırak dosya türünü kontrol et").WaitAsync(Timeout);
        Assert.False((await first).Succeeded);
        Assert.Equal("Yeni hedef", second.StatusSummary);
        Assert.Equal(2, turns);
    }

    [Fact]
    public async Task SteeringInvalidatesPendingActionsAndKeepsCorrection()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int turns = 0;
        bool corrected = false;
        _replay.Reply = async (body, ct) =>
        {
            if (body["questions"] != null) return Steer;
            if (++turns == 1)
            {
                waiting.SetResult();
                await proceed.Task.WaitAsync(ct);
                return Reply("execute_desktop_actions", new { actions = new[] { new { type = "wait", wait_ms = 500 } } });
            }
            corrected = body["input"]![0]!["content"]![0]!["text"]!.GetValue<string>().Contains("C3");
            return Reply("mark_task_complete", new { summary = "C3 bulundu" });
        };
        var task = _agent.SubmitCommandAsync("Dosya içindeki B2 satırına bak");
        await waiting.Task.WaitAsync(Timeout);
        var request = await _agent.SubmitCommandAsync("B2 değil C3");
        Assert.Equal("live-steering", request.ModelUsed);
        proceed.SetResult();
        var result = await task.WaitAsync(Timeout);
        Assert.True(corrected);
        Assert.Empty(result.StepsExecuted);
        Assert.Equal("C3 bulundu", result.StatusSummary);
    }

    [Fact]
    public async Task NoApprovalCanBeReusedAfterCancellation()
    {
        using var gate = new CancellationTokenSource();
        using var monitor = new UserTakeoverMonitor();
        using var screen = new ScreenCaptureEngine(_settings);
        var engine = new ComputerUseEngine(_settings, new(), new(), screen, new(), new(), monitor);
        var asked = new TaskCompletionSource<ConfirmationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = engine.ExecuteBatchAsync([new() { Type = "wait", Description = "pay now" }], null,
            req => { asked.SetResult(req); return req.Decision.Task; }, null, gate.Token, "Taslak");
        var pending = await asked.Task.WaitAsync(Timeout);
        gate.Cancel();
        var results = await submitted.WaitAsync(Timeout);
        Assert.False(Assert.Single(results).Success);
        Assert.False(pending.Decision.TrySetResult(true));
    }

    [Fact]
    public async Task OverlappingSpeechRemainsOrderedAndJoinsAnIncompletePhrase()
    {
        _settings.MicrophoneEnabled = true;
        _settings.ScreenTrackingEnabled = false;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<TaskHistoryEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.TaskCompleted += t => done.TrySetResult(t);
        int clips = 0;
        _replay.Reply = async (body, ct) =>
        {
            if (body["audio"] != null)
            {
                if (++clips == 1)
                {
                    first.SetResult();
                    await release.Task.WaitAsync(ct);
                    return """{"text":"Dosyanın adı."}""";
                }
                return """{"text":"Deneme.md olsun."}""";
            }
            if (body["questions"] != null)
                return """{"answers":[{"name":"route_target","choice":"chat_only","confidence":1.0}]}""";
            return Chat("Deneme.md");
        };
        _agent.QueueSpeech(new byte[24000], .5);
        await first.Task.WaitAsync(Timeout);
        _agent.QueueSpeech(new byte[24000], .5);
        release.SetResult();
        var result = await done.Task.WaitAsync(Timeout);
        Assert.Equal(2, clips);
        Assert.Equal("Dosyanın adı Deneme.md olsun.", result.UserCommand);
    }

    [Fact]
    public async Task StaleForegroundAbortsBeforePhysicalInput()
    {
        using var monitor = new UserTakeoverMonitor();
        using var screen = new ScreenCaptureEngine(_settings);
        var engine = new ComputerUseEngine(_settings, new(), new(), screen, new(), new(), monitor);
        var old = new ScreenSnapshot { ActiveWindowHandle = new IntPtr(-1), Width = 1024, Height = 768 };
        var result = await engine.ExecuteBatchAsync([new() { Type = "click", X = 10, Y = 10 }], old,
            _ => Task.FromResult(false), null, default, "A1 seç");
        Assert.True(Assert.Single(result).AbortedByScreenChange);
    }

    [Fact]
    public async Task SelfShutdownRequiresExplicitConfirmation_SupportsVoiceRejection_VoiceApproval_AndUiApproval()
    {
        var shutdownSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int shutdownCount = 0;
        var confirmations = new List<ConfirmationRequest>();
        _agent.ConfirmationRequested += req => confirmations.Add(req);
        _agent.SelfShutdownRequested += () =>
        {
            Interlocked.Increment(ref shutdownCount);
            shutdownSignal.TrySetResult();
        };

        // 1. Ask to shut down -> asks confirmation, does NOT exit yet!
        var ask1 = await _agent.SubmitCommandAsync("Kendini kapatır mısın?");
        Assert.Equal("self-shutdown-confirm", ask1.ModelUsed);
        Assert.Single(confirmations);
        Assert.Equal("self_shutdown", confirmations[0].ActionCategory);
        Assert.Equal(0, Volatile.Read(ref shutdownCount));

        // 2. Reject via voice/text -> cancels cleanly without exiting
        var reject = await _agent.SubmitCommandAsync("Hayır, vazgeçtim");
        Assert.Equal("self-shutdown-cancelled", reject.ModelUsed);
        Assert.True(confirmations[0].Decision.Task.IsCompleted);
        Assert.False(await confirmations[0].Decision.Task);
        Assert.Equal(0, Volatile.Read(ref shutdownCount));

        // 3. Ask again -> confirm via voice/text ("Onaylıyorum") -> exits cleanly!
        var ask2 = await _agent.SubmitCommandAsync("Asistanı kapat");
        Assert.Equal("self-shutdown-confirm", ask2.ModelUsed);
        Assert.Equal(2, confirmations.Count);
        var approve = await _agent.SubmitCommandAsync("Onaylıyorum");
        Assert.Equal("self-shutdown", approve.ModelUsed);
        Assert.True(await confirmations[1].Decision.Task);
        await shutdownSignal.Task.WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref shutdownCount));

        // 4. Ask again -> clicking UI Confirm button directly ALSO triggers shutdown!
        var uiSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.SelfShutdownRequested += () => uiSignal.TrySetResult();
        var ask3 = await _agent.SubmitCommandAsync("Kendini kapat");
        Assert.Equal("self-shutdown-confirm", ask3.ModelUsed);
        Assert.Equal(3, confirmations.Count);
        confirmations[2].Decision.TrySetResult(true);
        await uiSignal.Task.WaitAsync(Timeout);
        Assert.Equal(2, Volatile.Read(ref shutdownCount));
    }

    [Fact]
    public void TakeoverVoicePhrases_ClassifyHandBackVsKeepControlAccurately()
    {
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Ajana bırak"));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Tamam devam et."));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Kaldığın yerden devam et"));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Sende"));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Devral"));
        Assert.True(AgentOrchestrator.IsTakeoverHandBackCommand("Leave to agent"));
        Assert.False(AgentOrchestrator.IsTakeoverHandBackCommand("Kendim devam edeceğim"));
        Assert.False(AgentOrchestrator.IsTakeoverHandBackCommand("Ben devam edeyim"));

        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("Kendim devam edeceğim"));
        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("Bende kalsın."));
        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("Kontrol bende"));
        Assert.True(AgentOrchestrator.IsTakeoverKeepControlCommand("Continue myself"));
        Assert.False(AgentOrchestrator.IsTakeoverKeepControlCommand("Ajana bırak"));
    }

    [Fact]
    public async Task UserTakeover_LeaveToAgentButtonAndVoice_ResumesSeamlesslyWithoutForgettingGoal()
    {
        const string RouteDesktop = """{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""";
        static string DecisionReply(JsonNode body) =>
            body["questions"]?[0]?["name"]?.GetValue<string>() == "mid_task_action" ? Steer : RouteDesktop;

        void ScheduleTakeover(string source)
        {
            _ = Task.Run(async () =>
            {
                for (int k = 0; k < 250; k++)
                {
                    if (_monitor.TriggerTakeoverForTest(source)) break;
                    await Task.Delay(15);
                }
            });
        }

        // Scenario 1: Takeover mid-batch -> click "Ajana bırak" -> resumes with USER_HANDED_BACK_CONTROL and completes cleanly!
        var takeoverShown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeoverCleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.TakeoverPromptShown += s => takeoverShown.TrySetResult(s);
        _agent.TakeoverPromptCleared += () => takeoverCleared.TrySetResult();

        int turns = 0;
        string? resumedPrompt = null;
        _replay.Reply = (body, ct) =>
        {
            if (body["questions"] != null)
                return Task.FromResult(DecisionReply(body));
            turns++;
            if (turns == 1)
            {
                ScheduleTakeover("mouse_move");
                return Task.FromResult(Reply("execute_desktop_actions", new { actions = new[] { new { type = "wait", wait_ms = 2500 } } }));
            }
            resumedPrompt = body["input"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            return Task.FromResult(Reply("mark_task_complete", new { summary = "Kaldığı yerden tamamlandı" }));
        };

        var task1 = _agent.SubmitCommandAsync("Tablodaki raporu düzenle");
        Assert.Equal("mouse_move", await takeoverShown.Task.WaitAsync(Timeout));
        await Task.Delay(80);
        Assert.False(task1.IsCompleted); // Must stay paused awaiting user!
        Assert.True(_agent.IsDesktopTaskActive);

        _agent.ResolveUserTakeover(handBackToAgent: true);
        await takeoverCleared.Task.WaitAsync(Timeout);
        var result1 = await task1.WaitAsync(Timeout);
        Assert.True(result1.Succeeded);
        Assert.Equal("Kaldığı yerden tamamlandı", result1.StatusSummary);
        Assert.NotNull(resumedPrompt);
        Assert.Contains("USER_HANDED_BACK_CONTROL", resumedPrompt);
        Assert.Contains("Tablodaki raporu düzenle", resumedPrompt);
        Assert.DoesNotContain("No visible effect", resumedPrompt);
        Assert.Equal(2, turns);

        // Scenario 2: Takeover mid-batch -> user speaks "Ajana bırak" by VOICE -> resumes with $0 extra mid-task decision call!
        var takeoverShown2 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.TakeoverPromptShown += s => takeoverShown2.TrySetResult(s);
        int turns2 = 0;
        int midTaskDecisionCalls2 = 0;
        _replay.Reply = (body, ct) =>
        {
            if (body["questions"] != null)
            {
                if (body["questions"]?[0]?["name"]?.GetValue<string>() == "mid_task_action") midTaskDecisionCalls2++;
                return Task.FromResult(DecisionReply(body));
            }
            turns2++;
            if (turns2 == 1)
            {
                ScheduleTakeover("mouse_click");
                return Task.FromResult(Reply("execute_desktop_actions", new { actions = new[] { new { type = "wait", wait_ms = 2500 } } }));
            }
            return Task.FromResult(Reply("mark_task_complete", new { summary = "Sesle devam edip bitti" }));
        };

        var task2 = _agent.SubmitCommandAsync("Formu doldurmaya devam et");
        await takeoverShown2.Task.WaitAsync(Timeout);
        var voiceResume = await _agent.SubmitCommandAsync("Ajana bırak", InputOrigin.Voice).WaitAsync(Timeout);
        Assert.Equal("takeover-resume", voiceResume.ModelUsed);
        var result2 = await task2.WaitAsync(Timeout);
        Assert.True(result2.Succeeded);
        Assert.Equal("Sesle devam edip bitti", result2.StatusSummary);
        Assert.Equal(0, midTaskDecisionCalls2); // Voice "Ajana bırak" costs $0 — never calls Decisions!

        // Scenario 3: Takeover mid-batch -> user gives live voice STEERING while paused -> auto-resumes WITH steering instead of killing task!
        var takeoverShown3 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.TakeoverPromptShown += s => takeoverShown3.TrySetResult(s);
        int turns3 = 0;
        string? steeredResumePrompt = null;
        _replay.Reply = (body, ct) =>
        {
            if (body["questions"] != null) return Task.FromResult(DecisionReply(body));
            turns3++;
            if (turns3 == 1)
            {
                ScheduleTakeover("mouse_move");
                return Task.FromResult(Reply("execute_desktop_actions", new { actions = new[] { new { type = "wait", wait_ms = 2500 } } }));
            }
            steeredResumePrompt = body["input"]![0]!["content"]![0]!["text"]!.GetValue<string>();
            return Task.FromResult(Reply("mark_task_complete", new { summary = "Yönlendirmeyle tamamlandı" }));
        };

        var task3 = _agent.SubmitCommandAsync("Mavi butonu bul ve incele");
        await takeoverShown3.Task.WaitAsync(Timeout);
        var steerCmd = await _agent.SubmitCommandAsync("Şimdi yeşil butona geç", InputOrigin.Voice).WaitAsync(Timeout);
        Assert.Equal("live-steering", steerCmd.ModelUsed);
        var result3 = await task3.WaitAsync(Timeout);
        Assert.True(result3.Succeeded);
        Assert.Equal("Yönlendirmeyle tamamlandı", result3.StatusSummary);
        Assert.NotNull(steeredResumePrompt);
        Assert.Contains("USER_HANDED_BACK_CONTROL", steeredResumePrompt);
        Assert.Contains("yeşil butona geç", steeredResumePrompt);

        // Scenario 4: Takeover mid-batch -> user chooses "Kendim devam edeceğim" -> stops cleanly without hanging!
        var takeoverShown4 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.TakeoverPromptShown += s => takeoverShown4.TrySetResult(s);
        _replay.Reply = (body, ct) =>
        {
            if (body["questions"] != null) return Task.FromResult(DecisionReply(body));
            ScheduleTakeover("keyboard_vk_65");
            return Task.FromResult(Reply("execute_desktop_actions", new { actions = new[] { new { type = "wait", wait_ms = 2500 } } }));
        };

        var task4 = _agent.SubmitCommandAsync("Notu kontrol et");
        await takeoverShown4.Task.WaitAsync(Timeout);
        var keepControl = await _agent.SubmitCommandAsync("Kendim devam edeceğim", InputOrigin.Voice).WaitAsync(Timeout);
        Assert.Equal("takeover-keep-control", keepControl.ModelUsed);
        var result4 = await task4.WaitAsync(Timeout);
        Assert.False(result4.Succeeded);
        Assert.Contains("duraklatıldı", result4.StatusSummary);
        Assert.False(_agent.IsDesktopTaskActive);
    }

    public void Dispose()
    {
        _agent.Dispose();
        _budget.Dispose();
        _memory.Dispose();
        _http.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Delete(true);
    }
}
