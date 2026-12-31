using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Vision;
using Xunit;

namespace CBDesktopAgent.Tests;

public sealed class V234ResearchRecoveryTests
{
    [Fact]
    public void ExpiredOrUnfocusedUiaActionLosesItsAuthority()
    {
        var target = new IntPtr(2);
        Assert.True(UiAutomationEngine.CanApplyUiaAction(target, target, 80, 100, default));
        Assert.False(UiAutomationEngine.CanApplyUiaAction(target, new IntPtr(3), 80, 100, default));
        Assert.False(UiAutomationEngine.CanApplyUiaAction(target, target, 100, 100, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.False(UiAutomationEngine.CanApplyUiaAction(target, target, 80, 100, cancelled.Token));
    }

    [Fact]
    public void LowTokenChainKeepsContextUntilTheStepCeiling()
    {
        Assert.False(AgentOrchestrator.ShouldCompactResponseChain(14, 14, 14, 5000, true, 24000));
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(28, 28, 14, 5000, true, 24000));
        Assert.True(AgentOrchestrator.ShouldCompactResponseChain(14, 14, 14, 13000, true, 24000));
    }

    [Fact]
    public void LiteralTableTextDoesNotSendFocusChangingTabAndNormalizesProviderLineEndings()
    {
        var literal = NativeInputEngine.PlanKeystrokes("North\t9\nWest\t14", literalTabs: true);
        Assert.All(literal.Where(key => key.RawChar == '\t'), key =>
        {
            Assert.True(key.UseUnicode);
            Assert.Equal(0, key.Vk);
        });
        var physical = NativeInputEngine.PlanKeystrokes("North\t9");
        Assert.Contains(physical, key => key.RawChar == '\t' && key.Vk == 0x09 && !key.UseUnicode);
        Assert.True(UiAutomationEngine.HasEquivalentText("North\t9\r\nWest\t14", "North\t9\nWest\t14"));
        Assert.False(UiAutomationEngine.HasEquivalentText("North 9", "North\t9"));
    }

    [Fact]
    public void MultilineTaskSurvivesSeparateProhibitionWithoutTurningItIntoAnAction()
    {
        const string positive = "Research these public sources:\nhttps://example.org/report\n" +
            "Save the five requested rows as a CSV file. This job only has public fetch and read/write for that file.";
        Assert.Equal(positive, AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint(
            positive + "\nDo not open apps or browser tabs."));
        Assert.Null(AgentOrchestrator.ExtractPositiveActionWithProhibitionConstraint("Do not open apps or browser tabs."));
        const string restriction = "\nDo not open apps or browser tabs.";
        var policy = new ActionSafetyPolicy();
        Assert.Equal(ActionRiskLevel.Blocked, policy.EvaluateAction(
            new DesktopAction { Type = "navigate_url", Url = "https://example.org" },
            userTaskContext: positive + restriction).Risk);
        Assert.Equal(ActionRiskLevel.Blocked, policy.EvaluateAction(
            new DesktopAction { Type = "open_app", AppOrPath = "notepad" },
            userTaskContext: positive + restriction).Risk);
        Assert.Equal(ActionRiskLevel.SafeAuto, policy.EvaluateAction(
            new DesktopAction { Type = "fetch_web_page", Url = "https://example.org" },
            userTaskContext: positive + restriction).Risk);
    }

    [Fact]
    public async Task IndependentPublicReadsRetainOrderAndContinuePastUnavailableSource()
    {
        var settings = new AppSettings { ScreenTrackingEnabled = false, ComputerControlEnabled = true };
        using var takeover = new UserTakeoverMonitor();
        using var screen = new ScreenCaptureEngine(settings);
        var engine = new ComputerUseEngine(settings, new NativeInputEngine(), new UiAutomationEngine(), screen,
            new ActionSafetyPolicy(), new ElevationService(), takeover);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstCompleted = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        engine.TestActionInterceptor = async (action, ct) =>
        {
            if (action.Url!.EndsWith("/first"))
            {
                firstStarted.SetResult();
                await secondStarted.Task.WaitAsync(ct);
                firstCompleted = true;
                return new() { Message = "fetch_web_page: source unavailable" };
            }
            if (action.Url.EndsWith("/second"))
            {
                secondStarted.SetResult();
                await firstStarted.Task.WaitAsync(ct);
            }
            if (action.Url.EndsWith("/third")) Assert.True(firstCompleted);
            return new() { Success = true, Message = action.Url };
        };

        var result = await engine.ExecuteBatchAsync(
            [new() { Type = "fetch_web_page", Url = "https://example.org/first" },
             new() { Type = "fetch_web_page", Url = "https://example.net/second" },
             new() { Type = "fetch_web_page", Url = "https://example.org/third" }],
            null, _ => Task.FromResult(false), null, timeout.Token, "Research these public sources.");

        Assert.Collection(result, first => Assert.False(first.Success),
            second => Assert.EndsWith("/second", second.Message), third => Assert.EndsWith("/third", third.Message));
    }

    [Fact]
    public void PublicReadSessionSeparatesOffsetsAndDoesNotSurviveSteeringClear()
    {
        var reads = new WebReadSession();
        const string url = "https://example.org/data";
        reads.Remember(url, 0, new PublicWebPage(new Uri(url), "Report", new string('x', 8100), []));
        Assert.True(reads.TryRead(url, 8000, out var latest, out bool repeated));
        Assert.False(repeated);
        Assert.Contains("chars=8000-8100/8100", latest!.Format(8000));
        Assert.True(reads.TryRead(url, 8000, out _, out repeated));
        Assert.True(repeated);
        Assert.False(reads.TryRead("https://example.org/another", 0, out _, out _));
        reads.Clear();
        Assert.False(reads.TryRead(url, 0, out _, out _));
    }

    [Fact]
    public void FileHeaderAloneAndUnrelatedRecentOutputAreNotDeliveryEvidence()
    {
        var directory = Directory.CreateTempSubdirectory("cb234-evidence-");
        string fakePdf = Path.Combine(directory.FullName, "fake.pdf");
        string otherFile = Path.Combine(directory.FullName, "other.csv");
        try
        {
            File.WriteAllText(fakePdf, "%PDF-1.7\n" + new string('A', 512));
            Assert.Equal("incomplete_pdf_structure", GoalContract.ValidateFileContentIntegrity(fakePdf).DefectCode);

            var start = DateTimeOffset.UtcNow.AddSeconds(-1);
            File.WriteAllText(otherFile, "name,value\nsomething,1");
            var contract = GoalContract.ExtractFromGoal("Save the CSV file to Desktop", start);
            Assert.False(contract.VerifyCompletionEvidence("Saved missing.csv", null, null, start, _ => directory.FullName).Passed);
        }
        finally
        {
            File.Delete(fakePdf);
            File.Delete(otherFile);
            directory.Delete();
        }
    }
}
