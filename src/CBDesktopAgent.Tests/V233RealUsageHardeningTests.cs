using System.Net;
using System.Net.Http;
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
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Comprehensive v2.3.3 real-usage hardening, root-cause reproduction & regression test suite covering:
/// - P0.1: 100% steps_json overload bug fix, persisted action brief, historical corruption audit/repair, FirstResponseMs accuracy
/// - P1.3: Cancelled API call estimated cost accounting, confirmed vs estimated separation, budget inclusion, zero double-accounting & reconciliation
/// - P0.2: UAC/SecureDesktop vs ElevatedDesktopApp classification, 12-locale native parity (359 keys), safe automatic resume after manual approval, approval vs denial distinction, zero stale error carryover
/// - P1.1 & P0.3: Homonym 'çevir' camera vs translate routing, 'boş ver ... alternatif bul', noise=0.00 low-conf command protection, urgent 'Hayır, hayır' brake, adaptive priority-weighted directives, ParallelChat taskNotes bridge, game_playbook & task_history hygiene
/// - P0.4 & P1.4: GoalContract incremental updates, evidence-backed file + content integrity & visible error verification, adaptive autonomous continuation (anti-premature-partial + anti-loop), read-only/license lock early detection, hide/uninstall UI intent mismatch guard
/// - P0.3 & P1.2 & UI: Multi-signal pointer-lock detection, pointer-lock absolute click rejection (never silent shot), coordinate-less click validation, closed-loop camera sensitivity calibration, ACCU batch-bias calibration & steering-burst cooldown, responsive OverlayWindow title formatting & zero-overlap layout
/// </summary>
public sealed class V233RealUsageHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppSettings _settings;

    public V233RealUsageHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cb_v233_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _settings = new AppSettings
        {
            UiLanguage = "tr",
            AiCommandLanguage = "auto",
            MicrophoneEnabled = false,
            ScreenTrackingEnabled = false,
            ComputerControlEnabled = true,
            MonthlyBudgetUsd = 12.00m,
            DailyBudgetUsd = 1.50m,
            AutoResumeAfterOsApproval = true
        };
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static string SseCompleted(string respId, string outputItemsJson, long inTok = 1200, long cachedTok = 900, long outTok = 80, long reasTok = 10)
    {
        string payload = "{\"type\":\"response.completed\",\"response\":{\"id\":\"" + respId +
            "\",\"output\":" + outputItemsJson +
            ",\"usage\":{\"input_tokens\":" + inTok +
            ",\"input_tokens_details\":{\"cached_tokens\":" + cachedTok +
            "},\"output_tokens\":" + outTok +
            ",\"output_tokens_details\":{\"reasoning_tokens\":" + reasTok + "}}}}";
        return $"data: {payload}\n\ndata: [DONE]\n\n";
    }

    // ════════════════════════════════════════════════════════════════════════════
    // STAGE 1 — P0.1 Data Integrity & P1.3 Cancelled Cost Accounting
    // ════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void V233_P01_StepsPersistedWithSelectMethodGroup_NeverTruncatesToIndexLength()
    {
        // Reproduces exact v2.3.2 bug where stepResultLines.Select(FormatPersistedStepLine)
        // bound to Enumerable.Select(Func<string,int,string>) passing index 0,1,2 as maxChars!
        var lines = Enumerable.Range(1, 55)
            .Select(i => $"[S{i}/NativeSendInput/mouse_delta(dx=120,dy=0,s=8)] OK: Rotated relative delta ({i * 10},0)")
            .ToList();

        var persistedViaLambda = lines.Select(l => AgentOrchestrator.FormatPersistedStepLine(l)).ToList();

        Assert.Equal(55, persistedViaLambda.Count);
        Assert.DoesNotContain(persistedViaLambda, s => s == "… [truncated]" || s.EndsWith("… [truncated]"));
        Assert.All(persistedViaLambda, s => Assert.Contains("OK:", s));
    }

    [Fact]
    public void V233_P01_FormatPersistedStepLine_CapsOnlyOver600Chars()
    {
        string longLine = new string('A', 750);
        string capped = AgentOrchestrator.FormatPersistedStepLine(longLine);
        Assert.StartsWith(new string('A', 600), capped);
        Assert.EndsWith("… [truncated]", capped);
        Assert.Equal("short", AgentOrchestrator.FormatPersistedStepLine("short"));
    }

    [Fact]
    public void V233_P01_FormatPersistedActionBrief_PreservesKeyActionParameters()
    {
        Assert.Equal("click(420,310)", AgentOrchestrator.FormatPersistedActionBrief(new DesktopAction { Type = "click", X = 420, Y = 310 }));
        Assert.Equal("click(cur)", AgentOrchestrator.FormatPersistedActionBrief(new DesktopAction { Type = "click", Button = "left" }));
        Assert.Equal("mouse_delta(dx=320,dy=-40,s=8)", AgentOrchestrator.FormatPersistedActionBrief(new DesktopAction { Type = "mouse_delta", DeltaX = 320, DeltaY = -40, Steps = 8 }));
        Assert.Equal("mouse_hold(left,cur,250ms)", AgentOrchestrator.FormatPersistedActionBrief(new DesktopAction { Type = "mouse_hold", Button = "left", DurationMs = 250 }));
        Assert.Equal("hold_keys(W+D,700ms)", AgentOrchestrator.FormatPersistedActionBrief(new DesktopAction { Type = "hold_keys", Keys = ["W", "D"], DurationMs = 700 }));
    }

    [Fact]
    public void V233_P01_AuditAndRepairCorruptedStepHistory_AnnotatesHonestyWithoutFabricating()
    {
        using var mem = new MemoryStore(_tempDir);
        mem.SaveTaskHistory(new TaskHistoryEntry
        {
            TaskId = "corrupt_v232",
            UserCommand = "CSGO oyna",
            ModelUsed = "gpt-6-luna",
            Succeeded = false,
            Outcome = TaskOutcome.Partial,
            StatusSummary = "Oyun sırasında kullanıcı durdurdu.",
            StepsExecuted = ["… [truncated]", "[… [truncated]", "[S… [truncated]"]
        });
        mem.SaveTaskHistory(new TaskHistoryEntry
        {
            TaskId = "clean_v233",
            UserCommand = "Hesap makinesini aç",
            ModelUsed = "gpt-6-luna",
            Succeeded = true,
            Outcome = TaskOutcome.Completed,
            StatusSummary = "Açıldı.",
            StepsExecuted = ["[S1/LocalSystemCommand/open_app] OK: Launched calc.exe"]
        });

        var (scanned, corrupted, annotated) = mem.AuditAndRepairCorruptedStepHistory();
        Assert.Equal(2, scanned);
        Assert.Equal(1, corrupted);
        Assert.Equal(1, annotated);

        var tasks = mem.GetRecentTasks(10);
        var repaired = tasks.First(t => t.TaskId == "corrupt_v232");
        Assert.Contains(repaired.StepsExecuted, s => s.Contains("DATA_INTEGRITY_NOTICE"));
        Assert.Contains(repaired.StepsExecuted, s => s.Contains("VERIFIED_SUMMARY"));
        var untouched = tasks.First(t => t.TaskId == "clean_v233");
        Assert.Single(untouched.StepsExecuted);
        Assert.Contains("Launched calc.exe", untouched.StepsExecuted[0]);
    }

    [Fact]
    public async Task V233_P13_CancelledResponsesCall_RecordsEstimatedCost_SeparatesFromConfirmed_AndIncludesInBudget()
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-v233-key-1234567890abcdef");

        using var cts = new CancellationTokenSource();
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            // Simulate request dispatched to OpenAI and cancelled before response.completed arrives
            await Task.Delay(5000, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var http = new HttpClient(handler);
        var client = new ResponsesClient(http, _settings, secrets, budget);

        cts.CancelAfter(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.RunTurnAsync("gpt-6-luna", "System prompt text", "User turn prompt", null,
                includeComputerTools: true, taskId: "task_cancel_1", previousResponseId: "resp_prev_1",
                priorToolOutputs: null, onTextDelta: null, ct: cts.Token));

        var taskSum = budget.GetTaskUsageSummary("task_cancel_1");
        Assert.Equal(0, taskSum.TotalCalls);
        Assert.Equal(1, taskSum.CancelledCalls);
        Assert.Equal(0m, taskSum.ConfirmedCostUsd);
        Assert.True(taskSum.EstimatedCancelledCostUsd > 0m, "Cancelled dispatched call MUST record conservative estimated cost!");
        Assert.Equal(taskSum.EstimatedCancelledCostUsd, taskSum.EstimatedTotalCostUsd);

        var snap = budget.GetBudgetSnapshot();
        Assert.Equal(0m, snap.MonthConfirmedCostUsd);
        Assert.True(snap.MonthEstimatedCancelledCostUsd > 0m);
        Assert.Equal(1, snap.MonthCancelledRequests);
        Assert.Equal(snap.MonthConfirmedCostUsd + snap.MonthEstimatedCancelledCostUsd, snap.MonthCostUsd);
        Assert.Equal(0.0, snap.CacheHitRate); // Estimated cancelled rows must NOT distort verified cache hit rate!
    }

    [Fact]
    public void V233_P13_BudgetEnforcement_IncludesEstimatedCancelledSpend_AndPreventsDoubleAccounting()
    {
        var tightSettings = new AppSettings
        {
            DailyBudgetUsd = 0.05m,
            MonthlyBudgetUsd = 0.10m,
            PausePaidTasksWhenBudgetExceeded = true
        };
        using var budget = new CostBudgetTracker(tightSettings, _tempDir);

        // Record $0.03 confirmed + $0.025 estimated cancelled -> total $0.055 exceeds $0.05 daily limit!
        budget.RecordUsage(new UsageRecord
        {
            ModelId = "gpt-6-luna", Endpoint = "/v1/responses", TaskId = "t_b1",
            ClientRequestId = "req_conf_1", IsEstimatedCancelled = false,
            InputTokens = 1000, CachedInputTokens = 800, OutputTokens = 100, EstimatedCostUsd = 0.03m
        });
        var est = budget.RecordUsage(new UsageRecord
        {
            ModelId = "gpt-6-luna", Endpoint = "/v1/responses#cancelled", TaskId = "t_b1",
            ClientRequestId = "req_canc_1", IsEstimatedCancelled = true,
            InputTokens = 10000, CachedInputTokens = 8000, OutputTokens = 50, EstimatedCostUsd = 0.025m
        });

        Assert.False(budget.CanSpend(0.001m, out _), "Estimated cancelled spend MUST be counted in daily budget limit!");

        // Attempt duplicate estimated-cancelled insert for same ClientRequestId -> ignored (zero double-counting!)
        budget.RecordUsage(new UsageRecord
        {
            ModelId = "gpt-6-luna", Endpoint = "/v1/responses#cancelled", TaskId = "t_b1",
            ClientRequestId = "req_canc_1", IsEstimatedCancelled = true,
            EstimatedCostUsd = 0.025m
        });
        Assert.Equal(1, budget.GetBudgetSnapshot().MonthCancelledRequests);

        // Reconcile the estimated cancelled row with later confirmed billing ($0.012 actual) -> updates in-place, zero double-count!
        bool reconciled = budget.ReconcileEstimatedUsage(est.Id, new UsageRecord
        {
            ModelId = "gpt-6-luna", Endpoint = "/v1/responses", TaskId = "t_b1",
            InputTokens = 9000, CachedInputTokens = 7500, OutputTokens = 20, EstimatedCostUsd = 0.012m
        });
        Assert.True(reconciled);

        var afterSnap = budget.GetBudgetSnapshot();
        Assert.Equal(0, afterSnap.MonthCancelledRequests);
        Assert.Equal(0m, afterSnap.MonthEstimatedCancelledCostUsd);
        Assert.Equal(0.042m, Math.Round(afterSnap.MonthConfirmedCostUsd, 4));
        Assert.Equal(0.042m, Math.Round(afterSnap.MonthCostUsd, 4));
        Assert.True(budget.CanSpend(0.005m, out _), "Reconciling down below daily cap must restore headroom cleanly!");
    }

    // ════════════════════════════════════════════════════════════════════════════
    // STAGE 2 — P0.2 UAC / UIPI Classification & Safe Automatic Resume
    // ════════════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData(true, "", "", 0x2000u, false, 0x2000u, false, false, false, ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)]
    [InlineData(false, "consent", "Kullanıcı Hesabı Denetimi", 0x2000u, false, 0x4000u, true, true, false, ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)]
    [InlineData(false, "consent.exe", "User Account Control", 0x3000u, false, 0x4000u, true, false, false, ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)]
    [InlineData(false, "", "Kullanıcı Hesabı Denetimi", 0x2000u, false, 0x3000u, false, true, false, ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)]
    [InlineData(false, "Taskmgr", "Görev Yöneticisi", 0x2000u, false, 0x3000u, false, false, false, ElevationBoundaryKind.ElevatedDesktopApp)]
    [InlineData(false, "powershell", "Administrator: Windows PowerShell", 0x2000u, false, 0x3000u, false, true, false, ElevationBoundaryKind.ElevatedDesktopApp)]
    [InlineData(false, "ApplicationFrameHost", "Ayarlar", 0x2000u, false, 0x2000u, false, true, true, ElevationBoundaryKind.None)]
    [InlineData(false, "steam", "Steam", 0x2000u, false, 0x2000u, false, false, false, ElevationBoundaryKind.None)]
    public void V233_P02_ClassifyElevationBoundary_DistinguishesUacFromElevatedAppAndAccessibleWindows(
        bool isSecDesk, string proc, string title, uint selfRid, bool selfUi, uint targetRid, bool targetUi, bool tokenDenied, bool immersive, ElevationBoundaryKind expected)
    {
        var kind = ElevationService.ClassifyElevationBoundary(isSecDesk, proc, title, selfRid, selfUi, targetRid, targetUi, tokenDenied, immersive);
        Assert.Equal(expected, kind);
    }

    [Fact]
    public void V233_P02_All12Locales_ContainAllV233Keys_WithNoEnglishLeakInUacOrBudgetMessages()
    {
        string[] newKeys =
        [
            "msg_uac_user_approval_needed",
            "msg_uipi_elevated_app_blocked",
            "msg_uac_auto_resuming",
            "msg_uac_user_denied",
            "set_auto_resume_os_approval",
            "set_budget_confirmed_fmt",
            "set_budget_cancelled_est_fmt",
            "set_budget_total_est_fmt"
        ];

        var en = LocalizationService.LoadLocaleDictionary("en");
        Assert.True(en.Count >= 359, $"Expected >= 359 locale keys, found {en.Count}");
        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = LocalizationService.LoadLocaleDictionary(lang.Code);
            Assert.Equal(en.Count, dict.Count);
            foreach (var k in newKeys)
            {
                Assert.True(dict.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val), $"Missing key '{k}' in {lang.Code}");
                Assert.DoesNotContain("Enable Elevated Execution Mode", val, StringComparison.OrdinalIgnoreCase);
                if (lang.Code != "en")
                    Assert.NotEqual(en[k], val);
            }
        }
    }

    [Fact]
    public void V233_P02_EvaluatePostOsApprovalState_DistinguishesApprovedDeniedAndStillBlocked()
    {
        var uacHwnd = new IntPtr(0x1111);
        Assert.Equal(OsApprovalWaitOutcome.StillBlocked,
            AgentOrchestrator.EvaluatePostOsApprovalState(ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop, uacHwnd,
                new(true, IntPtr.Zero, "", "consent", ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)));

        Assert.Equal(OsApprovalWaitOutcome.DeniedOrCancelled,
            AgentOrchestrator.EvaluatePostOsApprovalState(ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop, uacHwnd,
                new(false, new IntPtr(0x2222), "Steam", "steam", ElevationBoundaryKind.None, "The operation was canceled by the user (Error 1223)")));

        Assert.Equal(OsApprovalWaitOutcome.StillBlocked,
            AgentOrchestrator.EvaluatePostOsApprovalState(ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop, uacHwnd,
                new(false, new IntPtr(0x3333), "Admin Installer", "setup", ElevationBoundaryKind.ElevatedDesktopApp)));

        Assert.Equal(OsApprovalWaitOutcome.ApprovedAndReady,
            AgentOrchestrator.EvaluatePostOsApprovalState(ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop, uacHwnd,
                new(false, new IntPtr(0x4444), "Vampire Survivors", "VampireSurvivors", ElevationBoundaryKind.None)));
    }

    [Theory]
    [InlineData("Onayı verdim.", true, false)]
    [InlineData("Evet dedim", true, false)]
    [InlineData("Tamam, devam et", true, false)]
    [InlineData("Approved", true, false)]
    [InlineData("Reddettim", false, true)]
    [InlineData("Hayır dedim", false, true)]
    [InlineData("İptal ettim", false, true)]
    [InlineData("I declined", false, true)]
    public void V233_P02_OsApprovalUtteranceMatchers_WorkAccurately(string text, bool isApproved, bool isDenied)
    {
        Assert.Equal(isApproved, AgentOrchestrator.IsOsApprovalCompletedUtterance(text));
        Assert.Equal(isDenied, AgentOrchestrator.IsOsApprovalDeniedUtterance(text));
    }

    [Fact]
    public void V233_P02_AutoResumeSetting_DefaultsTrueAndRoundTrips()
    {
        var s = new AppSettings();
        Assert.True(s.AutoResumeAfterOsApproval);
        s.AutoResumeAfterOsApproval = false;
        s.Save(_tempDir);
        var loaded = AppSettings.Load(_tempDir);
        Assert.False(loaded.AutoResumeAfterOsApproval);
    }

    // ════════════════════════════════════════════════════════════════════════════
    // STAGE 3 — P1.1 & P0.3 Router, Homonyms, Voice/Text & Adaptive Memory
    // ════════════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData("Çevir kamerayı", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("Çevir hızlıca.", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("Çevir hadi", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("Çevir, kamerayı çevir.", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("Bunu İngilizceye çevir", MidTaskSpeechAction.ParallelChat)]
    [InlineData("Translate this paragraph", MidTaskSpeechAction.ParallelChat)]
    [InlineData("Hayır, hayır", MidTaskSpeechAction.StopAndAcknowledge)]
    [InlineData("Hayır, hayır. Kütüphaneye gel diyorum", MidTaskSpeechAction.ReplaceNewTask)]
    public async Task V233_P03_P11_HomonymCevirAndUrgentObjections_RouteAccurately(string utterance, MidTaskSpeechAction expected)
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Instant 0ms gate should handle without Decisions API!")));
        var router = new AdaptiveModelRouter(_settings, new LocalFastPathExecutor(), new DecisionsClient(http, _settings, secrets, budget), mem);

        var (action, _) = await router.ClassifyMidTaskSpeechAsync(utterance, "CSGO botlarla oyna", "t_router_1");
        Assert.Equal(expected, action);
    }

    [Fact]
    public async Task V233_P11_BosVerAlternatifBul_RoutesToDesktopExecutionNotChat()
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        using var http = new HttpClient(new StubHttpHandler((_, _) => throw new InvalidOperationException("Should route locally without Decisions!")));
        var router = new AdaptiveModelRouter(_settings, new LocalFastPathExecutor(), new DecisionsClient(http, _settings, secrets, budget), mem);

        Assert.False(AdaptiveModelRouter.IsConversationalCommentary("Tamam o zaman, Excel'i boş ver. Excel yerine başka bir alternatif bul."));
        Assert.True(AdaptiveModelRouter.IsConversationalCommentary("Tamam boş ver."));

        var decision = await router.RouteAsync("Tamam o zaman, Excel'i boş ver. Excel yerine başka bir alternatif bul.", InputOrigin.Voice, null, 0, "t_alt_1");
        Assert.True(decision.AllowDesktopActions);
        Assert.Equal(RoutingPath.PathC_RoutineLuna, decision.Path);
    }

    [Theory]
    [InlineData("steer_active_task", 0.36, 0.00, "tamam, şimdi steam'in ekranına döner misin?", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("replace_new_task", 0.40, 0.00, "tekrardan favori alır mısın?", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("replace_new_task", 0.48, 0.00, "zararsız botları açtım. geri çıkar mısın?", MidTaskSpeechAction.ReplaceNewTask)]
    [InlineData("steer_active_task", 0.29, 0.00, "sonra aç.", MidTaskSpeechAction.SteerActiveTask)]
    [InlineData("replace_new_task", 0.30, 0.04, "sadece.", MidTaskSpeechAction.IgnoreNoise)]
    [InlineData("ignore_noise", 0.80, 0.90, "hımm evet yani", MidTaskSpeechAction.IgnoreNoise)]
    public void V233_P11_ResolveMidTaskDecision_ProtectsCleanLowNoiseCommandsAndFiltersRealNoise(
        string chosen, double conf, double noiseProb, string lowerUtterance, MidTaskSpeechAction expected)
    {
        var actual = AdaptiveModelRouter.ResolveMidTaskDecision(chosen, conf, noiseProb, lowerUtterance, InputOrigin.Voice);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void V233_P21_AdaptiveDirectiveMemory_NotBoundToFixed5Or8Cap_PrioritizesAndConsolidates()
    {
        var directives = new List<string>();
        AgentOrchestrator.MergeActiveDirective(directives, "STRICT CONSTRAINT: Asla gönderme!");
        AgentOrchestrator.MergeActiveDirective(directives, "Dosyayı PDF olarak masaüstüne kaydet");

        // Add 10 distinct non-overlapping directives (> 8!)
        for (int i = 1; i <= 9; i++)
            AgentOrchestrator.MergeActiveDirective(directives, $"Kural {i}: Banka {i} oranını kontrol et");

        Assert.True(directives.Count >= 10, $"Adaptive directive memory must NOT truncate at rigid 5 or 8 limit! Actual={directives.Count}");

        // Repetitive same-topic camera nudges consolidate instead of evicting critical constraints!
        for (int i = 1; i <= 15; i++)
            AgentOrchestrator.MergeActiveDirective(directives, $"Kamerayı çevir {i}");

        Assert.Contains(directives, d => d.Contains("Asla gönderme"));
        Assert.Contains(directives, d => d.Contains("PDF"));
        Assert.Equal(1, directives.Count(d => d.StartsWith("Kamerayı çevir", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void V233_P21_ParallelChatWorkingMemory_GamePlaybookHygiene_AndTaskHistoryRetention()
    {
        var ctx = AgentOrchestrator.BuildParallelChatWorkingMemoryContext(
            "Vampire Survivors oyna",
            ["Seviye 2 yükseltme: Çoğaltıcı seçildi."],
            ["[S14/VisualComputerUse/click(640,420)] OK: Çoğaltıcı seçildi"]);
        Assert.Contains("Çoğaltıcı", ctx);
        Assert.Contains("Vampire Survivors", ctx);

        // Frustrated/emotional phrases must NEVER pollute permanent game_playbook
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "Bak kamerayı döndür, hadi asistanım ya."));
        Assert.False(AgentOrchestrator.IsValidGamePlaybookInsight("KULLANICI", "Niye uymuyorsun dinlemiyor musun!!"));
        Assert.True(AgentOrchestrator.IsValidGamePlaybookInsight("TAKTİK", "Mermi bittiğinde siper arkasında R ile şarjör doldur"));

        // Live-steering floods must NEVER evict real user tasks in MemoryStore pruning!
        using var mem = new MemoryStore(_tempDir);
        for (int i = 0; i < 12; i++)
            mem.SaveTaskHistory(new TaskHistoryEntry { TaskId = $"real_{i}", UserCommand = $"Gerçek görev {i}", ModelUsed = "gpt-6-luna", Succeeded = true, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-60 + i) });
        for (int i = 0; i < 40; i++)
            mem.SaveTaskHistory(new TaskHistoryEntry { TaskId = $"steer_{i}", UserCommand = $"Steer {i}", ModelUsed = "live-steering", Succeeded = true, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10 + i * 0.1) });

        mem.PruneOldTaskHistoryForTest(maxAgeDays: 90, maxRows: 20);
        var remaining = mem.GetRecentTasks(100);
        Assert.Equal(12, remaining.Count(t => t.ModelUsed != "live-steering"));
        Assert.True(remaining.Count(t => t.ModelUsed == "live-steering") <= 10);
    }

    [Theory]
    [InlineData("Steam'e dön", "focus_window")]
    [InlineData("Steam'in ekranına döner misin?", "focus_window")]
    [InlineData("Return to Steam", "focus_window")]
    public void V233_P13_LocalFastPath_FocusWindowZeroCostMatches(string command, string expectedAction)
    {
        var fast = new LocalFastPathExecutor().TryMatch(command);
        Assert.True(fast.Matched);
        Assert.Equal(expectedAction, fast.Actions[0].Type);
    }

    // ════════════════════════════════════════════════════════════════════════════
    // STAGE 4 — P0.4 GoalContract, Evidence Verification, Autonomous Continuation & P1.4 Locks
    // ════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void V233_P04_GoalContract_UpdatesOnlyModifiedRequirement_PreservingUntouchedDeliverables()
    {
        var contract = GoalContract.ExtractFromGoal(
            "Microsoft Excel uygulamasını açıp Türkiye'deki beş farklı bankanın 100 bin TL için 32 günlük mevduat faizlerini araştır, Excel formülüyle hesapla, kaynak bağlantılarını ekle, grafikle göster ve dosyayı masaüstüne kaydet.");

        Assert.Equal(".xlsx", contract.ExpectedFileExtension);
        Assert.Equal("Desktop", contract.TargetDirectoryKind);
        Assert.True(contract.RequiresFormulas);
        Assert.True(contract.RequiresChartOrVisual);
        Assert.True(contract.RequiresSources);
        Assert.Equal(5, contract.RequestedItemCount);

        // User steers ONLY the format ("Excel değil de PDF indirsen") -> Desktop, formulas, chart, sources, 5 banks MUST remain intact!
        contract.ApplyUpdate("Excel değil de PDF indirsen.");
        Assert.Equal(".pdf", contract.ExpectedFileExtension);
        Assert.Equal("Desktop", contract.TargetDirectoryKind);
        Assert.True(contract.RequiresFormulas);
        Assert.True(contract.RequiresChartOrVisual);
        Assert.True(contract.RequiresSources);
        Assert.Equal(5, contract.RequestedItemCount);
        Assert.Contains("Format=.pdf | Location=Desktop", contract.FormatPromptChecklist());
    }

    [Fact]
    public void V233_P04_EvidenceGate_VerifiesFileExistence_HeaderIntegrity_AndVisibleErrors()
    {
        var started = DateTimeOffset.UtcNow;
        var fakeDesktop = Path.Combine(_tempDir, "Desktop");
        Directory.CreateDirectory(fakeDesktop);

        var contract = GoalContract.ExtractFromGoal("5 banka mevduat tablosu yap, PDF olarak masaüstüne kaydet.", started);

        // 1. Missing file -> REJECTED!
        var missing = contract.VerifyCompletionEvidence("Drive'a kaydedildi.", "", "", started, _ => fakeDesktop);
        Assert.False(missing.Passed);
        Assert.Equal("missing_delivered_file", missing.DefectCode);

        // 2. 0-byte empty file -> REJECTED (existence alone is NEVER proof!)
        var pdfPath = Path.Combine(fakeDesktop, "mevduat.pdf");
        File.WriteAllBytes(pdfPath, []);
        var empty = contract.VerifyCompletionEvidence("Kaydedildi.", "", "", started, _ => fakeDesktop);
        Assert.False(empty.Passed);
        Assert.Equal("empty_delivered_file", empty.DefectCode);

        // 3. Invalid non-PDF header -> REJECTED!
        File.WriteAllText(pdfPath, new string('X', 512));
        var badHeader = contract.VerifyCompletionEvidence("Kaydedildi.", "", "", started, _ => fakeDesktop);
        Assert.False(badHeader.Passed);
        Assert.Equal("invalid_pdf_header", badHeader.DefectCode);

        // 4. Valid PDF on disk BUT visible #ERROR! on screen -> REJECTED!
        WriteMinimalPdf(pdfPath);
        var screenErr = contract.VerifyCompletionEvidence("Kaydedildi.", "QNB | #ERROR! | 2588", "", started, _ => fakeDesktop);
        Assert.False(screenErr.Passed);
        Assert.Equal("visible_formula_or_formatting_error", screenErr.DefectCode);

        // 5. Valid PDF + clean screen -> PASSED with verified path!
        var clean = contract.VerifyCompletionEvidence("Masaüstüne PDF kaydedildi.", "QNB | %36 | 2.588,05 TL", "", started, _ => fakeDesktop);
        Assert.True(clean.Passed);
        Assert.Equal(pdfPath, clean.VerifiedArtifactPath);
    }

    [Fact]
    public void V233_P04_AdaptiveAutonomousContinuation_PreventsEarlyPartial_AndStopsInfiniteLoops()
    {
        var contract = GoalContract.ExtractFromGoal("Tablo yap, grafik ekle, masaüstüne PDF kaydet.");

        // 1. Open menu / unfixed cells with headroom -> CONTINUE autonomously!
        var d1 = GoalContract.EvaluateAutonomousContinuation(contract, "G7-G8 formül hatasını henüz düzeltmedim.",
            hasRealExternalBlocker: false, budgetNearOrOverLimit: false, currentStep: 8, maxStepCeiling: 90,
            successfulStepsInTask: 6, successfulStepsAtLastAutoContinue: 0, consecutiveNoEffect: 0, consecutiveFailures: 0,
            autoContinueAttempts: 0, zeroProgressAutoContinues: 0);
        Assert.True(d1.ShouldContinue);

        // 2. Progress-driven continuation BEYOND rigid 2 attempts when each attempt made real progress!
        var d3 = GoalContract.EvaluateAutonomousContinuation(contract, "Grafik eklendi, PDF henüz indirilmedi.",
            hasRealExternalBlocker: false, budgetNearOrOverLimit: false, currentStep: 20, maxStepCeiling: 90,
            successfulStepsInTask: 15, successfulStepsAtLastAutoContinue: 12, consecutiveNoEffect: 0, consecutiveFailures: 0,
            autoContinueAttempts: 3, zeroProgressAutoContinues: 0);
        Assert.True(d3.ShouldContinue);

        // 3. Zero progress after previous auto-continue -> STOP immediately (anti-loop & cost protection!)
        var loopStop = GoalContract.EvaluateAutonomousContinuation(contract, "Hâlâ tamamlanmadı.",
            hasRealExternalBlocker: false, budgetNearOrOverLimit: false, currentStep: 12, maxStepCeiling: 90,
            successfulStepsInTask: 6, successfulStepsAtLastAutoContinue: 6, consecutiveNoEffect: 0, consecutiveFailures: 0,
            autoContinueAttempts: 1, zeroProgressAutoContinues: 1);
        Assert.False(loopStop.ShouldContinue);
        Assert.Equal("zero_progress_after_auto_continue", loopStop.Reason);

        // 4. Real external blocker -> STOP immediately!
        var blockerStop = GoalContract.EvaluateAutonomousContinuation(contract, "Lisanssız ürün engeli.",
            hasRealExternalBlocker: true, budgetNearOrOverLimit: false, currentStep: 5, maxStepCeiling: 90,
            successfulStepsInTask: 3, successfulStepsAtLastAutoContinue: 0, consecutiveNoEffect: 0, consecutiveFailures: 0,
            autoContinueAttempts: 0, zeroProgressAutoContinues: 0);
        Assert.False(blockerStop.ShouldContinue);
        Assert.Equal("real_external_blocker", blockerStop.Reason);
    }

    [Theory]
    [InlineData("Kitap1 - Excel (Lisanssız Ürün)", "", "", true)]
    [InlineData("Book1 - Excel", "Microsoft Office Etkinleştirme Sihirbazı", "", true)]
    [InlineData("Report.xlsx - Read-Only", "", "", true)]
    [InlineData("Google Sheets - Mevduat", "Normal editable table", "", false)]
    public void V233_P14_DetectAppEditLock_CatchesUnlicensedAndReadOnlyEarly(string title, string ocr, string uia, bool expectedLocked)
    {
        var (locked, _) = GoalContract.DetectAppEditLock(title, ocr, uia);
        Assert.Equal(expectedLocked, locked);
    }

    [Fact]
    public void V233_P14_ActionSafetyPolicy_BlocksSteamHideWhenUserAskedToClearSearchText()
    {
        var policy = new ActionSafetyPolicy();
        var hideAction = new DesktopAction { Type = "click", TargetName = "Bu oyunu gizle", Description = "Vampire Survivors'ı gizle" };
        var (risk, _, _) = policy.EvaluateAction(hideAction, "Steam", "Kütüphaneye gel şu Vampire Survivors yazısını da sil", "steam", "tr");
        Assert.Equal(ActionRiskLevel.Blocked, risk);

        // Explicit user request to hide still works (or isn't blocked as intent mismatch)
        var (explicitRisk, _, _) = policy.EvaluateAction(hideAction, "Steam", "Vampire Survivors oyununu kütüphaneden gizle", "steam", "tr");
        Assert.NotEqual(ActionRiskLevel.Blocked, explicitRisk);
    }

    // ════════════════════════════════════════════════════════════════════════════
    // STAGE 5 — P0.3 3D Pointer-Lock, Camera Calibration, ACCU & Overlay UI
    // ════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void V233_P03_MultiSignalPointerLock_NeverReliesOnSingleIndicatorAlone()
    {
        // Single signals alone must NOT false-trigger pointer-lock!
        Assert.False(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: true, clipConfinedToWindow: false, fullscreenOrBorderlessCanvas: false, cursorNearWindowCenter: false).IsPointerLocked);
        Assert.False(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: false, clipConfinedToWindow: true, fullscreenOrBorderlessCanvas: false, cursorNearWindowCenter: false).IsPointerLocked);
        Assert.False(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: false, clipConfinedToWindow: false, fullscreenOrBorderlessCanvas: true, cursorNearWindowCenter: false).IsPointerLocked);

        // Corroborating multi-signals -> accurately detected!
        Assert.True(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: true, clipConfinedToWindow: true, fullscreenOrBorderlessCanvas: false, cursorNearWindowCenter: false).IsPointerLocked);
        Assert.True(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: true, clipConfinedToWindow: false, fullscreenOrBorderlessCanvas: true, cursorNearWindowCenter: false).IsPointerLocked);
        Assert.True(NativeInputEngine.EvaluatePointerLockSignals(cursorHidden: false, clipConfinedToWindow: true, fullscreenOrBorderlessCanvas: true, cursorNearWindowCenter: true).IsPointerLocked);
    }

    [Fact]
    public void V233_P03_ResponsesValidAction_AcceptsCoordinateLessCurrentClick_RejectsInvalidNegative()
    {
        Assert.True(ResponsesClient.ValidAction(new DesktopAction { Type = "click", Button = "left" }));
        Assert.True(ResponsesClient.ValidAction(new DesktopAction { Type = "right_click" }));
        Assert.True(ResponsesClient.ValidAction(new DesktopAction { Type = "click", X = 100, Y = 200 }));
        Assert.False(ResponsesClient.ValidAction(new DesktopAction { Type = "click", X = -5, Y = 100 }));
        Assert.False(ResponsesClient.ValidAction(new DesktopAction { Type = "click", X = 100, Y = null }));
    }

    [Fact]
    public void V233_P03_ClosedLoopCameraCalibration_DetectsZeroRotationAndDampsOvershoot()
    {
        var (boosted, streak, noRot, damped) = ComputerUseEngine.CalibrateCameraSensitivity(1.0, 0, deltaX: 240, deltaY: 0, observedDiffRatio: 0.002);
        Assert.True(noRot);
        Assert.False(damped);
        Assert.Equal(1, streak);
        Assert.True(boosted > 1.0);

        var (dampedScale, streak2, noRot2, overDamped) = ComputerUseEngine.CalibrateCameraSensitivity(1.0, 0, deltaX: 60, deltaY: 0, observedDiffRatio: 0.72);
        Assert.False(noRot2);
        Assert.True(overDamped);
        Assert.Equal(0, streak2);
        Assert.True(dampedScale < 1.0);
    }

    [Fact]
    public void V233_P12_AccuBatchBiasCalibration_AndSteeringBurstCooldown()
    {
        // 1. Batch bias calibration prevents 0ms-overlap speculation on consistently fast desktop batches
        var cal = new AdaptiveExecutionCalibrator();
        var fastBatch = new List<DesktopAction>
        {
            new() { Type = "click", X = 100, Y = 100 },
            new() { Type = "click", X = 200, Y = 200 },
            new() { Type = "click", X = 300, Y = 300 },
            new() { Type = "click", X = 400, Y = 400 },
            new() { Type = "click", X = 500, Y = 500 }
        };
        int initialEst = cal.EstimateBatchDurationMs(fastBatch);
        for (int i = 0; i < 6; i++)
            cal.RecordObservedBatchDuration(fastBatch, 110);
        int calibratedEst = cal.EstimateBatchDurationMs(fastBatch);
        Assert.True(calibratedEst < initialEst, $"Calibrated batch estimate ({calibratedEst}ms) must adapt downward from {initialEst}ms!");

        // 2. Steering burst triggers brief 1-2 turn cooldown without polluting PolicyFaults and recovers immediately!
        var tracker = new AdaptivePreThinkTracker();
        tracker.RecordSteeringBurstCancellation(nowTickMs: 1000, expectedModelLatMs: 2500);
        Assert.True(tracker.TryAllowEligibleBatch(out _), "Single steering interruption must NOT trip cooldown.");
        tracker.RecordSteeringBurstCancellation(nowTickMs: 3500, expectedModelLatMs: 2500);
        Assert.Equal(0, tracker.TotalPolicyFaults);
        Assert.False(tracker.TryAllowEligibleBatch(out var reason));
        Assert.Contains("steering_burst_cooldown", reason);
        Assert.True(tracker.TryAllowEligibleBatch(out _), "Cooldown must automatically release on next turn!");
    }

    [Fact]
    public void V233_P12_AdaptivePreThinkLeadDelay_ReducesRealtimeGameWaitGap()
    {
        var cal = new AdaptiveExecutionCalibrator();
        cal.RecordModelLatency(3100);
        cal.RecordModelLatency(3100);
        cal.RecordModelLatency(3100);

        var gameBatch = new List<DesktopAction>
        {
            new() { Type = "hold_keys", Keys = ["W", "D"], DurationMs = 800 },
            new() { Type = "hold_keys", Keys = ["W", "A"], DurationMs = 800 },
            new() { Type = "hold_keys", Keys = ["S", "D"], DurationMs = 800 }
        };

        var dec = AdaptivePreThinkPolicy.Evaluate(new PreThinkContext(
            TaskId: "t_game_overlap",
            StepIndex: 5,
            PlannedActions: gameBatch,
            ActiveWindowTitle: "Vampire Survivors",
            ActiveProcessName: "VampireSurvivors",
            IsContinuousLoop: true,
            IsRealtimeGame: true,
            IsTerraActive: false,
            IsBudgetNearLimit: false,
            ConsecutiveNoEffect: 0,
            ConsecutiveFailures: 0,
            SuccessfulStepsInTask: 4,
            RecentScreenMotionRatio: 0.20,
            HasActiveAppSkill: false,
            HasPreviousResponseId: true,
            BatchContainsRiskyOrSideEffectAction: false,
            SessionPreThinkStarted: 4,
            SessionPreThinkInvalidated: 0,
            Calibrator: cal));

        Assert.True(dec.ShouldPreThink);
        Assert.True(dec.LeadDelayMs <= 450, $"Adaptive leadDelay ({dec.LeadDelayMs}ms) should start early when model latency is ~3.1s so post-consume wait drops!");
        Assert.True(dec.ExpectedOverlapMs >= 1600);
    }

    [Fact]
    public async Task V233_E2E_Orchestrator_AutoResumesAfterManualUacApproval_AndClearsStaleErrors()
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-v233-uac-1234567890abcdef");
        var audio = new WasapiAudioEngine(_settings);
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        using var takeover = new UserTakeoverMonitor();
        var elevation = new ElevationService();
        var computerUse = new ComputerUseEngine(_settings, input, uia, screen, safety, elevation, takeover);

        int turnNo = 0;
        var handler = new StubHttpHandler((req, _) =>
        {
            turnNo++;
            string body = turnNo == 1
                ? SseCompleted("resp_uac_1", """[{"type":"function_call","call_id":"call_1","name":"execute_desktop_actions","arguments":"{\"actions\":[{\"type\":\"click\",\"x\":500,\"y\":400,\"description\":\"Oyunu başlat\"}]}"}]""")
                : SseCompleted("resp_uac_2", """[{"type":"function_call","call_id":"call_2","name":"mark_task_complete","arguments":"{\"outcome\":\"completed\",\"summary\":\"Vampire Survivors açıldı ve hazır.\"}"}]""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            });
        });
        using var http = new HttpClient(handler);
        var responses = new ResponsesClient(http, _settings, secrets, budget);
        var decisions = new DecisionsClient(http, _settings, secrets, budget);
        var transcribe = new TranscribeClient(http, _settings, secrets, budget);
        var realtime = new RealtimeClient(_settings, secrets, budget);
        var localFast = new LocalFastPathExecutor();
        var router = new AdaptiveModelRouter(_settings, localFast, decisions, mem);
        var metrics = new MetricsCollector();

        _settings.ScreenTrackingEnabled = true;
        using var orch = new AgentOrchestrator(_settings, secrets, screen, audio, input, uia, takeover, computerUse, transcribe, realtime, decisions, responses, router, localFast, mem, budget, safety, metrics);

        int prevPoll = AgentOrchestrator.OsApprovalPollIntervalMs;
        int prevSettle = AgentOrchestrator.OsApprovalSettleMs;
        int prevTimeout = AgentOrchestrator.OsApprovalAutoWaitTimeoutMs;
        try
        {
            AgentOrchestrator.OsApprovalPollIntervalMs = 20;
            AgentOrchestrator.OsApprovalSettleMs = 40;
            AgentOrchestrator.OsApprovalAutoWaitTimeoutMs = 5000;

            int probeCalls = 0;
            orch.OsApprovalProbeOverrideForTest = () =>
            {
                probeCalls++;
                // First 2 probes: UAC still open; probe 3+: user approved and Vampire Survivors is now accessible!
                return probeCalls <= 2
                    ? new AgentOrchestrator.OsApprovalProbeSample(false, new IntPtr(0x9999), "Kullanıcı Hesabı Denetimi", "consent", ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop)
                    : new AgentOrchestrator.OsApprovalProbeSample(false, new IntPtr(0x8888), "Vampire Survivors", "VampireSurvivors", ElevationBoundaryKind.None);
            };

            computerUse.TestActionInterceptor = (_, _) => Task.FromResult<ActionExecutionResult?>(new ActionExecutionResult
            {
                Success = false,
                Blocked = true,
                ElevationBoundary = ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
                Message = LocalizationService.GetForLanguage("tr", "msg_uac_user_approval_needed")
            });

            var result = await orch.SubmitCommandAsync("Vampire Survivors oyununu aç", InputOrigin.Text);

            Assert.True(result.Succeeded, $"Expected auto-resume to complete after manual UAC approval! Got: {result.Outcome} - {result.StatusSummary}");
            Assert.Equal(TaskOutcome.Completed, result.Outcome);
            Assert.Equal(2, turnNo);
            Assert.True(result.FirstResponseMs > 0, "FirstResponseMs must be populated on action/completion!");
            Assert.DoesNotContain("Enable Elevated Execution Mode", result.StatusSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AgentOrchestrator.OsApprovalPollIntervalMs = prevPoll;
            AgentOrchestrator.OsApprovalSettleMs = prevSettle;
            AgentOrchestrator.OsApprovalAutoWaitTimeoutMs = prevTimeout;
        }
    }

    [Fact]
    public async Task V233_E2E_Orchestrator_StopsCleanlyWhenUserDeniesUac()
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-v233-uac-deny-1234567890abcdef");
        var audio = new WasapiAudioEngine(_settings);
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        using var takeover = new UserTakeoverMonitor();
        var elevation = new ElevationService();
        var computerUse = new ComputerUseEngine(_settings, input, uia, screen, safety, elevation, takeover);

        var handler = new StubHttpHandler((_, _) =>
        {
            string body = SseCompleted("resp_uac_deny", """[{"type":"function_call","call_id":"call_1","name":"execute_desktop_actions","arguments":"{\"actions\":[{\"type\":\"click\",\"x\":500,\"y\":400}]}"}]""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
        });
        using var http = new HttpClient(handler);
        var responses = new ResponsesClient(http, _settings, secrets, budget);
        var decisions = new DecisionsClient(http, _settings, secrets, budget);
        var transcribe = new TranscribeClient(http, _settings, secrets, budget);
        var realtime = new RealtimeClient(_settings, secrets, budget);
        var localFast = new LocalFastPathExecutor();
        var router = new AdaptiveModelRouter(_settings, localFast, decisions, mem);
        var metrics = new MetricsCollector();

        _settings.ScreenTrackingEnabled = true;
        using var orch = new AgentOrchestrator(_settings, secrets, screen, audio, input, uia, takeover, computerUse, transcribe, realtime, decisions, responses, router, localFast, mem, budget, safety, metrics);

        int prevPoll = AgentOrchestrator.OsApprovalPollIntervalMs;
        int prevSettle = AgentOrchestrator.OsApprovalSettleMs;
        try
        {
            AgentOrchestrator.OsApprovalPollIntervalMs = 20;
            AgentOrchestrator.OsApprovalSettleMs = 40;
            orch.OsApprovalProbeOverrideForTest = () =>
                new AgentOrchestrator.OsApprovalProbeSample(false, new IntPtr(0x7777), "Steam", "steam", ElevationBoundaryKind.None, "İşlem kullanıcı tarafından iptal edildi (Error 1223)");

            computerUse.TestActionInterceptor = (_, _) => Task.FromResult<ActionExecutionResult?>(new ActionExecutionResult
            {
                Success = false,
                Blocked = true,
                ElevationBoundary = ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
                Message = LocalizationService.GetForLanguage("tr", "msg_uac_user_approval_needed")
            });

            var result = await orch.SubmitCommandAsync("Vampire Survivors oyununu aç", InputOrigin.Text);

            Assert.False(result.Succeeded);
            Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
            Assert.Contains(LocalizationService.GetForLanguage("tr", "msg_uac_user_denied"), result.StatusSummary);
        }
        finally
        {
            AgentOrchestrator.OsApprovalPollIntervalMs = prevPoll;
            AgentOrchestrator.OsApprovalSettleMs = prevSettle;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V233_E2E_Orchestrator_EvidenceGateAndAutonomousContinuation_DeliverVerifiedDesktopPdf(bool createArtifact)
    {
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-v233-evid-1234567890abcdef");
        var audio = new WasapiAudioEngine(_settings);
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        using var takeover = new UserTakeoverMonitor();
        var elevation = new ElevationService();
        var computerUse = new ComputerUseEngine(_settings, input, uia, screen, safety, elevation, takeover);

        var fakeDesktop = Path.Combine(_tempDir, "FakeDesktop");
        Directory.CreateDirectory(fakeDesktop);
        int turnNo = 0;

        var handler = new StubHttpHandler((_, _) =>
        {
            turnNo++;
            string body;
            if (turnNo == 1)
            {
                // Model tries to stop early with Partial! Autonomous Continuation Guard must push it to finish!
                body = SseCompleted("resp_ev_1", """[{"type":"function_call","call_id":"call_1","name":"mark_task_complete","arguments":"{\"outcome\":\"partial\",\"summary\":\"Grafik menüsü açık, PDF henüz indirilmedi.\"}"}]""");
            }
            else if (turnNo == 2)
            {
                // Model tries to claim Completed WITHOUT saving the PDF on Desktop -> Evidence Gate must reject!
                body = SseCompleted("resp_ev_2", """[{"type":"function_call","call_id":"call_2","name":"mark_task_complete","arguments":"{\"outcome\":\"completed\",\"summary\":\"Tablo Drive'a kaydedildi ve tamamlandı.\"}"}]""");
            }
            else
            {
                // Now real PDF file is actually written on Desktop -> Evidence Gate accepts!
                if (createArtifact)
                    WriteMinimalPdf(Path.Combine(fakeDesktop, "banka_mevduat.pdf"));
                body = SseCompleted("resp_ev_3", """[{"type":"function_call","call_id":"call_3","name":"mark_task_complete","arguments":"{\"outcome\":\"completed\",\"summary\":\"5 bankanın mevduat tablosu ve grafiği masaüstüne banka_mevduat.pdf olarak kaydedildi.\"}"}]""");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
        });
        using var http = new HttpClient(handler);
        var responses = new ResponsesClient(http, _settings, secrets, budget);
        var decisions = new DecisionsClient(http, _settings, secrets, budget);
        var transcribe = new TranscribeClient(http, _settings, secrets, budget);
        var realtime = new RealtimeClient(_settings, secrets, budget);
        var localFast = new LocalFastPathExecutor();
        var router = new AdaptiveModelRouter(_settings, localFast, decisions, mem);
        var metrics = new MetricsCollector();

        _settings.ScreenTrackingEnabled = true;
        using var orch = new AgentOrchestrator(_settings, secrets, screen, audio, input, uia, takeover, computerUse, transcribe, realtime, decisions, responses, router, localFast, mem, budget, safety, metrics);
        orch.GoalContractDirectoryResolverForTest = _ => fakeDesktop;

        var result = await orch.SubmitCommandAsync("5 bankanın mevduat tablosunu yap, grafik ekle ve PDF olarak masaüstüne kaydet", InputOrigin.Text);

        Assert.Equal(createArtifact, result.Succeeded);
        Assert.Equal(createArtifact ? TaskOutcome.Completed : TaskOutcome.Unverified, result.Outcome);
        Assert.Equal(createArtifact ? 3 : 4, turnNo);
        if (createArtifact)
            Assert.Contains("banka_mevduat.pdf", result.StatusSummary);
    }

    [Fact]
    public void V233_UI_OverlayActiveContextLabel_StripsBrowserSuffixAndPreservesFullTooltipForLongTitles()
    {
        string longTitle = "Türkiye 2026 Güncel 32 Günlük Banka Mevduat Faiz Oranları Karşılaştırma ve Detaylı Analiz Tablosu — Çok Uzun Sayfa Başlığı Testi - Google Chrome";
        var (display, tooltip) = ResponseTextFormatter.FormatActiveContextLabel(longTitle, "chrome");

        Assert.DoesNotContain("- Google Chrome", display);
        Assert.Contains("Türkiye 2026", display);
        Assert.Contains("[chrome]", tooltip);
        Assert.Contains("Google Chrome", tooltip);

        // Fallback to process name when window title is blank (e.g. DirectX game init)
        var (fallbackDisp, fallbackTip) = ResponseTextFormatter.FormatActiveContextLabel("", "Brotato");
        Assert.Equal("Brotato", fallbackDisp);
        Assert.Equal("Brotato", fallbackTip);
    }

    [Fact]
    public async Task V233_P03_PointerLockedAbsoluteClick_IsRejectedWithoutSilentStrayShot()
    {
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        var elevation = new ElevationService();
        using var takeover = new UserTakeoverMonitor();
        var engine = new ComputerUseEngine(_settings, input, uia, screen, safety, elevation, takeover)
        {
            PointerLockDetectorOverrideForTest = (_, _) =>
                new NativeInputEngine.PointerLockAssessment(true, 3, CursorHidden: true, ClipConfinedToWindow: true, FullscreenOrBorderlessCanvas: true, CursorNearWindowCenter: true)
        };

        _settings.ScreenTrackingEnabled = true;
        var (liveHwnd, liveTitle, _) = ScreenCaptureEngine.GetActiveWindowInfo();
        Assert.NotEqual(IntPtr.Zero, liveHwnd);
        var snap = new ScreenSnapshot
        {
            Width = 1280, Height = 720, VirtualWidth = 1920, VirtualHeight = 1080,
            ActiveWindowHandle = liveHwnd, ActiveWindowTitle = liveTitle, ActiveProcessName = "csgo"
        };
        var batch = new List<DesktopAction> { new() { Type = "click", X = 640, Y = 360 } };
        var res = await engine.ExecuteBatchAsync(batch, snap, _ => Task.FromResult(false), null, CancellationToken.None, "CSGO oyna");

        Assert.Single(res);
        Assert.False(res[0].Success);
        Assert.Contains("POINTER_LOCK_ABSOLUTE_CLICK_REJECTED", res[0].Message);
    }

    [Fact]
    public async Task V233_P02_ManualApprovalUtterance_ResumesOriginalGoalWhenAutoResumeDisabled()
    {
        _settings.AutoResumeAfterOsApproval = false;
        _settings.ScreenTrackingEnabled = true;
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var mem = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-v233-uac-manual-1234567890abcdef");
        var audio = new WasapiAudioEngine(_settings);
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        using var takeover = new UserTakeoverMonitor();
        var elevation = new ElevationService();
        var computerUse = new ComputerUseEngine(_settings, input, uia, screen, safety, elevation, takeover);

        int turnNo = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            turnNo++;
            string body = turnNo == 1
                ? SseCompleted("resp_m1", """[{"type":"function_call","call_id":"call_1","name":"execute_desktop_actions","arguments":"{\"actions\":[{\"type\":\"click\",\"x\":500,\"y\":400}]}"}]""")
                : SseCompleted("resp_m2", """[{"type":"function_call","call_id":"call_2","name":"mark_task_complete","arguments":"{\"outcome\":\"completed\",\"summary\":\"Oyun devam ettirildi ve açıldı.\"}"}]""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
        });
        using var http = new HttpClient(handler);
        var responses = new ResponsesClient(http, _settings, secrets, budget);
        var decisions = new DecisionsClient(http, _settings, secrets, budget);
        var transcribe = new TranscribeClient(http, _settings, secrets, budget);
        var realtime = new RealtimeClient(_settings, secrets, budget);
        var localFast = new LocalFastPathExecutor();
        var router = new AdaptiveModelRouter(_settings, localFast, decisions, mem);
        var metrics = new MetricsCollector();

        using var orch = new AgentOrchestrator(_settings, secrets, screen, audio, input, uia, takeover, computerUse, transcribe, realtime, decisions, responses, router, localFast, mem, budget, safety, metrics);

        computerUse.TestActionInterceptor = (_, _) => Task.FromResult<ActionExecutionResult?>(new ActionExecutionResult
        {
            Success = false,
            Blocked = true,
            ElevationBoundary = ElevationBoundaryKind.OsSecurityConsentOrSecureDesktop,
            Message = LocalizationService.GetForLanguage("tr", "msg_uac_user_approval_needed")
        });

        var first = await orch.SubmitCommandAsync("Vampire Survivors oyununu aç", InputOrigin.Text);
        Assert.Equal(TaskOutcome.Partial, first.Outcome);

        // User approves manually and says "Onayı verdim." -> bypasses Decisions API (0ms) and resumes original goal!
        computerUse.TestActionInterceptor = null;
        var resumed = await orch.SubmitCommandAsync("Onayı verdim.", InputOrigin.Voice);
        Assert.True(resumed.Succeeded, $"Expected 'Onayı verdim.' to resume original goal! Got: {resumed.Outcome} - {resumed.StatusSummary}");
        Assert.Equal(2, turnNo);
    }

    [Fact]
    public void V233_P13_EstimateCancelledTurnTokens_ScalesCorrectlyForChainedAndImageTurns()
    {
        var (inUnchained, cachedUnchained, outUnchained) = ResponsesClient.EstimateCancelledTurnTokens(
            textCharsSent: 4000, hasImageSent: true, includeComputerTools: true,
            hasPreviousResponseId: false, receivedHeaders: true, observedOutputChars: 0, observedOutputItems: 0, elapsedMs: 1200);
        Assert.True(inUnchained >= 4000);
        Assert.Equal(0, cachedUnchained);
        Assert.True(outUnchained >= 12);

        var (inChained, cachedChained, outChained) = ResponsesClient.EstimateCancelledTurnTokens(
            textCharsSent: 1200, hasImageSent: true, includeComputerTools: true,
            hasPreviousResponseId: true, receivedHeaders: true, observedOutputChars: 200, observedOutputItems: 1, elapsedMs: 1500,
            rollingChainedCacheRatio: 0.85, lastObservedChainedInputTokens: 14000);
        Assert.Equal(14000, inChained);
        Assert.True(cachedChained >= 10000 && cachedChained <= inChained - 1150);
        Assert.True(outChained >= 82);
    }

    [Fact]
    public void V233_UI_StatusBarGridLayout_PreventsLongWindowTitleOverlapAcrossWidthsAndRtl()
    {
        Exception? threadEx = null;
        var t = new Thread(() =>
        {
            try
            {
                // Verify WPF Grid 2-column layout behavior with 220-char title at 316px (compact), 430px (expanded), and RTL Arabic!
                foreach (var (cardWidth, flowDir) in new[] { (316.0, System.Windows.FlowDirection.LeftToRight), (430.0, System.Windows.FlowDirection.LeftToRight), (316.0, System.Windows.FlowDirection.RightToLeft) })
                {
                    var grid = new System.Windows.Controls.Grid { Width = cardWidth - 20, FlowDirection = flowDir };
                    grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });

                    var left = new System.Windows.Controls.TextBlock
                    {
                        Text = "Hazır • STT ✓ • " + new string('W', 220),
                        TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
                        TextWrapping = System.Windows.TextWrapping.NoWrap,
                        FontSize = 10
                    };
                    System.Windows.Controls.Grid.SetColumn(left, 0);

                    var right = new System.Windows.Controls.TextBlock
                    {
                        Text = "~$2.36 / $12  ≡ ⌨ ⧉ ⤢ —",
                        FontSize = 10
                    };
                    System.Windows.Controls.Grid.SetColumn(right, 1);

                    grid.Children.Add(left);
                    grid.Children.Add(right);
                    grid.Measure(new System.Windows.Size(cardWidth - 20, 40));
                    grid.Arrange(new System.Windows.Rect(0, 0, cardWidth - 20, 24));

                    Assert.True(right.ActualWidth > 60, "Right counters/buttons must retain full unclipped width!");
                    Assert.True(left.ActualWidth + right.ActualWidth <= (cardWidth - 20) + 0.5,
                        $"Long title must NEVER overflow/overlap right controls! Left={left.ActualWidth:F1}, Right={right.ActualWidth:F1}, Total={cardWidth - 20:F1}");
                }
            }
            catch (Exception ex) { threadEx = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.Null(threadEx);
    }

    [Fact]
    public async Task RealtimeStopDoesNotWaitForEarlierTranscriptTask()
    {
        _settings.ScreenTrackingEnabled = true;
        using var budget = new CostBudgetTracker(_settings, _tempDir);
        using var memory = new MemoryStore(_tempDir);
        var secrets = new DpapiSecretStore(_tempDir);
        secrets.SaveApiKey("sk-test-isolated-realtime-0987654321");
        using var audio = new WasapiAudioEngine(_settings);
        using var screen = new ScreenCaptureEngine(_settings);
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        var safety = new ActionSafetyPolicy();
        using var takeover = new UserTakeoverMonitor();
        var motor = new ComputerUseEngine(_settings, input, uia, screen, safety, new ElevationService(), takeover);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/decisions", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"answers":[{"name":"route_target","choice":"routine_desktop","confidence":0.99}]}""")
                };
            started.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
            throw new InvalidOperationException("The pending model call was not cancelled.");
        });
        using var http = new HttpClient(handler);
        var decisions = new DecisionsClient(http, _settings, secrets, budget);
        using var realtime = new RealtimeClient(_settings, secrets, budget);
        var fast = new LocalFastPathExecutor();
        using var agent = new AgentOrchestrator(_settings, secrets, screen, audio, input, uia, takeover,
            motor, new TranscribeClient(http, _settings, secrets, budget), realtime, decisions,
            new ResponsesClient(http, _settings, secrets, budget),
            new AdaptiveModelRouter(_settings, fast, decisions, memory), fast, memory, budget, safety, new MetricsCollector());
        _settings.MicrophoneEnabled = true;
        _settings.VoiceEngine = VoiceEngineMode.RealtimeMini;
        agent.QueueRealtimeTranscript("Select the requested area by dragging from 150,220 to 450,220.");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        agent.QueueRealtimeTranscript("Stop, stop.");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static void WriteMinimalPdf(string path)
    {
        var document = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        foreach (var body in new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>",
            "<< /Length 0 >>\nstream\nendstream"
        })
        {
            offsets.Add(document.Length);
            document.Append($"{offsets.Count - 1} 0 obj\n{body}\nendobj\n");
        }
        int xref = document.Length;
        document.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int offset in offsets.Skip(1))
            document.Append($"{offset:D10} 00000 n \n");
        document.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllText(path, document.ToString(), Encoding.ASCII);
    }

}
