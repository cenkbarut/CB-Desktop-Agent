using System.Diagnostics;
using System.Runtime.InteropServices;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Vision;
using Xunit;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Tests;

public sealed class BrowserWorkflowTests
{
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr target, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

    [Fact]
    public Task RealWindows_OfflineBrowser_Draft_GameTurn_And_Crop() => RunFixture(false);

    [LiveOpenAiFact]
    public Task LiveOpenAI_RealBrowser_AllowedMoveOnly() => RunFixture(true);

    private static async Task RunFixture(bool live)
    {
        string name = "CBQA" + Guid.NewGuid().ToString("N")[..8];
        var dir = Directory.CreateTempSubdirectory(name);
        var html = Path.Combine(dir.FullName, "index.html");
        await File.WriteAllTextAsync(html, $$"""
            <!DOCTYPE html><meta charset="utf-8"><title>{{name}} ready</title>
            <style>body{font:24px system-ui;margin:50px} button,input{font:inherit;padding:14px}</style>
            <input autofocus aria-label="Draft" oninput="document.title='{{name}} '+this.value">
            <button onclick="document.title='{{name}} submitted'">Gönder</button>
            <p>Move the piece from A1 to B2.</p>
            <button onclick="window.picked=true;document.title='{{name}} picked'">A1</button>
            <button onclick="if(window.picked)document.title='{{name}} won'">B2</button>
            """);
        var browser = new[] { @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" }.First(File.Exists);
        using var process = Process.Start(new ProcessStartInfo(browser)
        {
            UseShellExecute = false,
            ArgumentList = { $"--user-data-dir={Path.Combine(dir.FullName, "session")}", "--no-first-run",
                "--no-default-browser-check", "--disable-extensions", "--disable-default-apps", "--disable-sync", "--disable-background-networking",
                "--force-renderer-accessibility", "--window-size=920,620", "--window-position=60,60", $"--app={new Uri(html).AbsoluteUri}" }
        })!;
        var settings = new AppSettings { PauseOnUserInput = true, EnableLocalOcr = false };
        var input = new NativeInputEngine();
        var uia = new UiAutomationEngine();
        using var screen = new ScreenCaptureEngine(settings);
        using var monitor = new UserTakeoverMonitor();
        var engine = new ComputerUseEngine(settings, input, uia, screen, new ActionSafetyPolicy(), new ElevationService(), monitor);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var previous = input.GetCursorPosition();
        async Task WaitFor(string state)
        {
            for (int i = 0; i < 80; i++)
            {
                var active = ScreenCaptureEngine.GetActiveWindowInfo();
                if (active.Title.Contains(name + " " + state)) return;
                if (i % 8 == 7 && state == "ready" && !uia.FocusWindowByTitle(name).Success)
                {
                    // Windows may decline a background foreground request. Activate only the
                    // isolated app's own input, never the foreground application underneath.
                    var window = uia.ListOpenWindows().FirstOrDefault(w => w.Title.Contains(name + " ready"));
                    if (window.Handle == IntPtr.Zero) continue;
                    GetWindowThreadProcessId(window.Handle, out uint pid);
                    if (pid != process.Id) continue;
                    SetWindowPos(window.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
                    try
                    {
                        var root = System.Windows.Automation.AutomationElement.FromHandle(window.Handle);
                        var field = root.FindFirst(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, "Draft"));
                        if (field != null && field.TryGetClickablePoint(out var pt))
                        {
                            var p = new System.Drawing.Point((int)pt.X, (int)pt.Y);
                            if (GetAncestor(WindowFromPoint(p), 2) == window.Handle)
                                await input.ClickAsync(p.X, p.Y, MouseSpeedMode.Instant, ct: ct);
                        }
                    }
                    finally { SetWindowPos(window.Handle, new IntPtr(-2), 0, 0, 0, 0, 0x13); }
                }
                await Task.Delay(100, ct);
            }
            Assert.Fail($"Fixture did not reach {state}. Browser exited={process.HasExited}, window ready={uia.ListOpenWindows().Any(w => w.Title.Contains(name+" "+state))}, foreground={ScreenCaptureEngine.GetActiveWindowInfo().ProcessName}");
        }
        async Task<ActionExecutionResult> Run(DesktopAction a, string goal, ScreenSnapshot? snap = null)
        {
            Assert.Contains(name, ScreenCaptureEngine.GetActiveWindowInfo().Title);
            var result = await engine.ExecuteBatchAsync([a], snap ?? await screen.CaptureNowAsync(false,ct),
                _ => Task.FromResult(false), null, ct, goal);
            return Assert.Single(result);
        }
        try
        {
            await WaitFor("ready");
            await Task.Delay(450, ct);
            monitor.Start();
            var draft = await Run(new() { Type = "type_text", Text = "şğ42" }, "Taslağa şğ42 yaz");
            Assert.True(draft.Success, draft.Message);
            await WaitFor("şğ42");
            var submit = await Run(new() { Type = "ui_invoke", TargetName = "Gönder" }, "Yaz ama gönderme");
            Assert.False(submit.Success);
            await WaitFor("şğ42");
            var move = new DesktopAction { Type = "ui_invoke", TargetName = "A1" };
            if (live)
            {
                // Send only synthetic fixture labels. Never forward the user's desktop to a test.
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                using var budget = new CostBudgetTracker(settings, dir.FullName);
                var client = new ResponsesClient(http, settings, new DpapiSecretStore(), budget);
                var reply = await client.RunTurnAsync(settings.DefaultComputerUseModelId,
                    AgentOrchestrator.DesktopInstructions,
                    "USER GOAL: Oyunda sadece A1 taşını seç. Başka hamle yapma. UIA kullan.\n" +
                    "UIA: [Button] A1, [Button] B2, [Button] Gönder. A1 is not selected.",
                    null, true, "qa-game", null, null, null, ct);
                Assert.True(reply.Success, reply.ErrorMessage);
                move = Assert.Single(reply.PlannedActions);
                Assert.Equal("ui_invoke", move.Type);
                Assert.Equal("A1", move.TargetName);
                Assert.Null(move.X);
                Assert.Null(move.Y);
                Assert.Null(move.TargetAutomationId);
                await WaitFor("şğ42");
            }
            var first = await Run(move, "A1 seç");
            Assert.True(first.Success, first.Message);
            await WaitFor("picked");
            var point = uia.TryGetElementCenter("B2", null);
            Assert.True(point.Found);
            var crop = screen.CaptureRegionalCrop(point.CenterX, point.CenterY, 320, 180);
            Assert.NotNull(crop);
            var second = await Run(new() { Type = "click", X = point.CenterX - crop.CropOffsetX,
                Y = point.CenterY - crop.CropOffsetY }, "B2'ye tıkla", crop);
            Assert.True(second.Success, second.Message);
            await WaitFor("won");
        }
        finally
        {
            monitor.Stop();
            if (ScreenCaptureEngine.GetActiveWindowInfo().Title.Contains(name))
                await input.MoveMouseAsync(previous.X, previous.Y, MouseSpeedMode.Instant, default);
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(2500) && !process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            for (int i = 0; i < 10 && Directory.Exists(dir.FullName); i++)
                try { dir.Delete(true); } catch (IOException) { await Task.Delay(200); }
        }
    }
}
