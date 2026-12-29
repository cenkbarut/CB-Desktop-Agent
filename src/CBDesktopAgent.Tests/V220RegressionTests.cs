using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Text;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace CBDesktopAgent.Tests;

public sealed class V220RegressionTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("cb_v220_");

    [Theory]
    [InlineData("İptal.", true)]
    [InlineData("İptal et.", true)]
    [InlineData("İşlemi durdur.", true)]
    [InlineData("Para gönder", false)]
    [InlineData("Para abrir una página", false)]
    [InlineData("Kes yapıştır", false)]
    [InlineData("para, abre la página", true)]
    public void StopParsingKeepsCommandMeaning(string command, bool shouldStop)
        => Assert.Equal(shouldStop, AgentOrchestrator.ParseStopOrCompoundCommand(command).IsStop);

    [Theory]
    [InlineData("hotkey", "rshift", "del", ActionRiskLevel.RequiresConfirmation)]
    [InlineData("hold_keys", "rshift", "delete", ActionRiskLevel.RequiresConfirmation)]
    [InlineData("keypress", "lwin", "r", ActionRiskLevel.Blocked)]
    [InlineData("hold_keys", "rwin", "r", ActionRiskLevel.Blocked)]
    [InlineData("hold_keys", "ralt", "f4", ActionRiskLevel.Blocked)]
    [InlineData("hold_keys", "w", "space", ActionRiskLevel.SafeAuto)]
    public void KeyboardPolicyUsesTheWindowsKeyMapping(string type, string first, string second, ActionRiskLevel risk)
    {
        var action = new DesktopAction { Type = type, Keys = [first, second] };
        Assert.Equal(risk, new ActionSafetyPolicy().EvaluateAction(action, "Notepad", "inspect contents", "notepad").Risk);
    }

    [Fact]
    public void TextCreatePreservesExistingFile()
    {
        string path = Path.Combine(_work.FullName, "existing.txt");
        File.WriteAllText(path, "original");
        var result = ComputerUseEngine.WriteUserTextFileSafely(path, "replacement", "create");
        Assert.False(result.Success);
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("youtube.com", "en", "en")]
    [InlineData("Log in", "en", "en")]
    [InlineData("son video", "tr", "tr")]
    [InlineData("Vieni più giù", "fr", "it")]
    public void LanguageSelectionUsesUtteranceEvidence(string text, string fallback, string expected)
        => Assert.Equal(expected, LocalizationService.DetectLanguageFromUtterance(text, fallback));

    [Theory]
    [InlineData("Sürekli aşağı kaydırma")]
    [InlineData("YouTube'u aç ve dur diyene kadar kaydır")]
    [InlineData("Ses 1 2 3")]
    [InlineData("buradan çık")]
    public void AmbiguousOrNegativeCommandsAvoidLocalSideEffects(string command)
        => Assert.False(new LocalFastPathExecutor().TryMatch(command, "tr").Matched);

    [Fact]
    public async Task SettingsRemainReadableDuringConcurrentSavesAndRecoverFromBackup()
    {
        string root = _work.FullName;
        new AppSettings { FirstRunCompleted = true }.Save(root);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(index => Task.Run(() =>
        {
            new AppSettings { FirstRunCompleted = true, SelectedMonitorIndex = index }.Save(root);
            Assert.True(AppSettings.Load(root).FirstRunCompleted);
        })));
        File.WriteAllText(AppSettings.GetSettingsPath(root), "{");
        Assert.True(AppSettings.Load(root).FirstRunCompleted);
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public async Task IncompleteResponseIsAccountedAndNeverRunsPartialTools()
    {
        var settings = new AppSettings { UiLanguage = "en" };
        var secrets = new DpapiSecretStore(_work.FullName);
        secrets.SaveApiKey("local-test-only");
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        using var handler = new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"type":"response.output_item.done","item":{"type":"function_call","call_id":"fixture","name":"mark_task_complete","arguments":"{}"}}

                data: {"type":"response.incomplete","response":{"id":"fixture-incomplete","error":null,"incomplete_details":{"reason":"content_filter"},"usage":{"input_tokens":300,"output_tokens":20}}}

                """, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var result = await new ResponsesClient(http, settings, secrets, budget).RunTurnAsync(
            "gpt-6-luna", "fixture", "fixture", null, true, "fixture", null, null, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(result.PlannedActions);
        Assert.NotNull(result.Usage);
        Assert.Equal(300, result.Usage.InputTokens);
        Assert.Equal(20, result.Usage.OutputTokens);
        Assert.Contains("content filter", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture-incomplete", result.ErrorMessage);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void ScreenDiffMeasuredWithSameImageAndActionFixture()
    {
        using var beforeBitmap = new Bitmap(640, 360);
        using (var g = Graphics.FromImage(beforeBitmap)) g.Clear(Color.Gray);
        using var afterBitmap = (Bitmap)beforeBitmap.Clone();
        afterBitmap.SetPixel(2, 2, Color.White);
        static byte[] Bytes(Bitmap bmp)
        {
            using var stream = new MemoryStream();
            bmp.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        var before = new ScreenSnapshot { Width = 640, Height = 360, JpegBytes = Bytes(beforeBitmap) };
        var after = new ScreenSnapshot { Width = 640, Height = 360, JpegBytes = Bytes(afterBitmap) };
        DesktopAction[] actions =
        [
            new() { Type = "click", X = 150, Y = 120 },
            new() { Type = "click", X = 245, Y = 138 },
            new() { Type = "click", X = 400, Y = 215 }
        ];
        for (int i = 0; i < 10; i++)
            Assert.False(ScreenCaptureEngine.HasChanged(before, after, actions));

        const int rounds = 7;
        const int samples = 100;
        var durations = new double[rounds];
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        for (int round = 0; round < rounds; round++)
        {
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < samples; i++)
                Assert.False(ScreenCaptureEngine.HasChanged(before, after, actions));
            durations[round] = clock.Elapsed.TotalMilliseconds / samples;
        }
        process.Refresh();
        Array.Sort(durations);
        output.WriteLine(FormattableString.Invariant(
            $"screen_diff median_ms={durations[rounds / 2]:F4} cpu_ms={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0} calls={rounds * samples}"));
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            return Task.FromResult(reply(request));
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _work.Delete(recursive: true);
    }
}
