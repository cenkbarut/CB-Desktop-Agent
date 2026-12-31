using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using Xunit;

namespace CBDesktopAgent.Tests;

public sealed class V234BehaviorRegressionTests
{
    [Fact]
    public void ModelReceiptUsesImageTargetAndPreservesDisplayTelemetry()
    {
        var receipt = new ActionExecutionResult
        {
            Success = true,
            Message = "click at (494,540).",
            ModelMessage = "click executed for image target (329,360)."
        };
        Assert.DoesNotContain("494,540", AgentOrchestrator.FormatModelActionResult(receipt));
        Assert.Contains("329,360", AgentOrchestrator.FormatModelActionResult(receipt));
        Assert.Contains("494,540", receipt.Message);
    }

    [Fact]
    public void WebLinksSurviveFirstChunkWithoutChangingBodyOffset()
    {
        const string source = "https://example.org/page";
        const string link = "https://example.org/article";
        var html = "<header><p>" + new string('x', 9000) + "</p></header>" +
            "<main><h1>Authoritative result</h1><p>" + new string('y', 8100) + "</p></main>";
        var (_, text) = ComputerUseEngine.ExtractReadableTextFromHtml(html);
        Assert.StartsWith("Authoritative result", text);
        var first = ComputerUseEngine.FormatFetchedWebPage(new Uri(source), "", text, 0, [("Article", link)]);
        var second = ComputerUseEngine.FormatFetchedWebPage(new Uri(source), "", text, 8000, [("Article", link)]);
        Assert.Contains(link, first);
        Assert.Contains("offset=8000", first);
        Assert.DoesNotContain(link, second);
        Assert.Contains("chars=8000-", second);
    }

    [Fact]
    public void SpeculationUsesExpectedLatencyAndActionOrder()
    {
        DesktopAction click = new() { Type = "click" };
        DesktopAction wait = new() { Type = "wait", WaitMs = 10000 };
        Assert.True(AdaptivePreThinkPolicy.HasUnseenUiTransitionWait([click, wait], 1800));
        Assert.False(AdaptivePreThinkPolicy.HasUnseenUiTransitionWait([wait, click], 1800));
        Assert.False(AdaptivePreThinkPolicy.HasUnseenUiTransitionWait([click, wait], 12000));
        Assert.True(AdaptivePreThinkPolicy.HasUnseenUiTransitionWait([new() { Type = "wait_for_screen_change" }], 12000));
        Assert.Null(AgentOrchestrator.ShortenImplicitTransitionWaits([click, wait], "Click, then wait ten seconds.", 1800));
        Assert.Equal(10000, wait.WaitMs);
        Assert.Equal(1800, AgentOrchestrator.ShortenImplicitTransitionWaits([click, wait], "Click to open the panel.", 1800));
        Assert.Equal(1800, wait.WaitMs);
    }

    [Fact]
    public void RoutineResearchStepCanLowerEffortAndRestoreItOnUncertainty()
    {
        Assert.True(AgentOrchestrator.IsRoutineExecutionBatch([new() { Type = "type_text" }], [new() { Success = true }]));
        Assert.False(AgentOrchestrator.IsRoutineExecutionBatch([new() { Type = "fetch_web_page" }], [new() { Success = true }]));
        Assert.False(AgentOrchestrator.IsRoutineExecutionBatch([new() { Type = "click" }], [new() { Success = false }]));
        Assert.Equal("low", AgentOrchestrator.SelectChainedTurnEffort(null, true, false, true));
        Assert.Null(AgentOrchestrator.SelectChainedTurnEffort("low", true, true, true));

        var input = new JsonArray();
        ResponsesClient.AppendChainEffortUpdate(input, "medium", "low", "medium");
        ResponsesClient.AppendChainEffortUpdate(input, "medium", "low", "low");
        ResponsesClient.AppendChainEffortUpdate(input, "medium", "medium", "low");
        Assert.Equal(2, input.Count);
        Assert.Equal("low", input[0]!["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Equal("medium", input[1]!["reasoning"]!["effort"]!.GetValue<string>());
    }

    [Fact]
    public void LargerFreshPromptsReceiveExtraContextWithoutMovingTheNormalLimit()
    {
        Assert.Equal(24_000, AgentOrchestrator.ComputeChainTokenLimit(4_500, false));
        Assert.Equal(29_500, AgentOrchestrator.ComputeChainTokenLimit(13_500, false));
        Assert.Equal(36_000, AgentOrchestrator.ComputeChainTokenLimit(90_000, false));
    }

    [Theory]
    [InlineData("Test yapsana lan.", "tr")]
    [InlineData("Can you open Settings and scroll down please?", "en")]
    public void AmbiguousLoanwordDoesNotOverrideLanguage(string text, string expected)
        => Assert.Equal(expected, LocalizationService.DetectLanguageFromUtterance(text, "tr"));

    [Fact]
    public void RepeatedStopRecognizedWithoutRouting()
    {
        var stop = AgentOrchestrator.ParseStopOrCompoundCommand("Tamam lan dur dur.");
        Assert.True(stop.IsStop);
        Assert.Null(stop.FollowupCommand);
        Assert.False(AgentOrchestrator.ParseStopOrCompoundCommand("Press the Stop button twice").IsStop);
    }

    [Fact]
    public void HonestOutcomeRejectsUnverifiedSuccessClaim()
        => Assert.NotEqual(TaskOutcome.Completed, AgentOrchestrator.EvaluateHonestTaskOutcome(true, "completed",
            "Ba\u015far\u0131l\u0131 oldu\u011funu s\u00f6yleyemem.", false, 1, false, false));
}
