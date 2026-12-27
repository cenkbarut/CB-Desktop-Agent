using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace CBDesktopAgent.Tests;

public class RegressionTests
{
    [Theory]
    [InlineData("Chrome açar mısın?", "open_app")]
    [InlineData("YouTube'u açar mısın?", "open_app")]
    [InlineData("VS Code aç", "open_app")]
    [InlineData("Not Defteri kapat", "close_window")]
    public void DirectCommands(string command, string type)
        => Assert.Equal(type, Assert.Single(new LocalFastPathExecutor().TryMatch(command).Actions).Type);

    [Theory]
    [InlineData("Ses yüzde 20 mi?")]
    [InlineData("Videonun sesi %40 olsun")]
    [InlineData("Chrome aç, YouTube aç")]
    [InlineData("Ses kısık mı?")]
    [InlineData("Gönderme, sadece yaz")]
    public void NoAccidentalFastPath(string command)
        => Assert.False(new LocalFastPathExecutor().TryMatch(command).Matched);

    [Theory]
    [InlineData("bunu bırak hesap makinesini aç", "hesap makinesini aç")]
    [InlineData("bunu iptal et, Chrome aç", "Chrome aç")]
    public void SwitchParsesTarget(string command, string next)
        => Assert.Equal((true, next), AgentOrchestrator.ParseStopOrCompoundCommand(command));

    [Theory]
    [InlineData("ui_invoke", "Hedefe Ayıkla", "Oradan çık")]
    [InlineData("click", "Beğen", "Yorumlara bak")]
    [InlineData("click", "Sil", "Klasörü aç")]
    [InlineData("close_all_windows", "", "Kapat")]
    [InlineData("click", "Gönder", "Yaz ama gönderme")]
    [InlineData("ui_invoke", "Abone ol", "Video aç")]
    [InlineData("click", "Extract here", "Exit archive")]
    public void BlockUnrequestedSideEffects(string type, string label, string goal)
    {
        var risk = new ActionSafetyPolicy().EvaluateAction(new DesktopAction { Type = type, TargetName = label }, "YouTube", goal);
        Assert.NotEqual(ActionRiskLevel.SafeAuto, risk.Risk);
    }

    [Theory]
    [InlineData("Adı.", true)]
    [InlineData("Not defterinin adı şu olsun bak.", true)]
    [InlineData("Aşağı kaydır.", false)]
    [InlineData("Dur!", false)]
    [InlineData("Bunu bırak Chrome aç", false)]
    public void SpeechBoundary(string phrase, bool expected)
        => Assert.Equal(expected, AgentOrchestrator.IsIncomplete(phrase));

    [Fact]
    public void ScaledPixelsAndNegativeMonitorOrigins()
    {
        var input = new NativeInputEngine();
        var snap = new ScreenSnapshot { Width = 1440, Height = 810, VirtualLeft = -2560, VirtualTop = -100,
            VirtualWidth = 2560, VirtualHeight = 1440, DpiScale = 1.5 };
        Assert.Equal((-1280, 620), input.MapImageToScreen(720, 405, snap));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.MapImageToScreen(1440, 810, snap));
        var crop = new ScreenSnapshot { Width = 420, Height = 300, IsRegionalCrop = true, CropOffsetX = -1490, CropOffsetY = 470 };
        Assert.Equal((-1280, 620), input.MapImageToScreen(210, 150, crop));
    }

    [Theory]
    [InlineData("Gönderme, sadece yaz", "Control", "Return")]
    [InlineData("Mesajı taslak olarak yaz", "Enter", null)]
    [InlineData("Sadece arşive bak", "Del", null)]
    public void ShortcutsRespectProhibitions(string goal, string key, string? other)
    {
        var action = new DesktopAction { Type = "hotkey", Keys = other == null ? [key] : [key, other] };
        Assert.NotEqual(ActionRiskLevel.SafeAuto, new ActionSafetyPolicy().EvaluateAction(action, "WhatsApp", goal).Risk);
    }

    [Fact]
    public Task NeverSilentlyAcceptPartialHotkeys()
        => Assert.ThrowsAsync<ArgumentException>(() => new NativeInputEngine().PressHotkeyAsync(["InvalidKey"], default));
}
