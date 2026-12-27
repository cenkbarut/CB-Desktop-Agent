using System.Globalization;
using System.Text.Json;

namespace CBDesktopAgent.Core.Models;

public sealed class AppSettings
{
    public bool FirstRunCompleted { get; set; }
    public string UiLanguage { get; set; } = DetectDefaultLanguage();
    public string AiCommandLanguage { get; set; } = "auto";

    // Hardware & Control toggles
    public bool MicrophoneEnabled { get; set; } = true;
    public bool ScreenTrackingEnabled { get; set; } = true;
    public bool SystemAudioEnabled { get; set; } = false;
    public bool ComputerControlEnabled { get; set; } = true;
    public string? SelectedMicrophoneDeviceId { get; set; }
    public int SelectedMonitorIndex { get; set; } = -1; // -1 = active/all monitors

    // Models (verified OpenAI 2026 IDs)
    public VoiceEngineMode VoiceEngine { get; set; } = VoiceEngineMode.TranscribeStt;
    public string TranscribeModelId { get; set; } = "gpt-transcribe";
    public string RealtimeModelId { get; set; } = "gpt-realtime-2.1-mini";
    public string DecisionsModelId { get; set; } = "gpt-6-luna";
    public string DefaultComputerUseModelId { get; set; } = "gpt-6-luna";
    public string AdvancedComputerUseModelId { get; set; } = "gpt-6.1-terra";
    public string ReasoningEffort { get; set; } = "medium"; // Luna & Terra stay at medium
    public bool PreferNativeComputerTool { get; set; } = true;
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";

    // Strictly enforced: NO TTS / NO AI audio output
    public bool AllowAudioOutput => false;

    // Input & Control
    public MouseSpeedMode MouseSpeed { get; set; } = MouseSpeedMode.Fast;
    public string EmergencyStopHotkey { get; set; } = "Ctrl+Alt+Shift+Escape";
    public bool PauseOnUserInput { get; set; } = true;
    public bool ElevatedModeRequested { get; set; } = false;

    // Adaptive FPS & Vision
    public int IdleFps { get; set; } = 2;
    public int SpeakingFps { get; set; } = 10;
    public int ActingFps { get; set; } = 15;
    public int ImageJpegQuality { get; set; } = 76;
    public int MaxImageLongEdge { get; set; } = 1280;
    public bool EnableLocalOcr { get; set; } = true;
    public bool ExcludeOverlayFromCapture { get; set; } = true;

    // Audio VAD (540ms silence end prevents natural Turkish pauses from splitting 1 sentence into 2 fragments)
    public double VadEnergyThreshold { get; set; } = 0.014;
    public int VadPreSpeechBufferMs { get; set; } = 300;
    public int VadSilenceEndMs { get; set; } = 540;
    public bool EnableNoiseGate { get; set; } = true;
    public bool EnableSpeakerEchoGate { get; set; } = true;

    // Overlay Appearance & Position
    public double OverlayLeft { get; set; } = -1;
    public double OverlayTop { get; set; } = -1;
    public double OverlayScale { get; set; } = 1.0;
    public double OverlayOpacity { get; set; } = 0.94;
    public bool CompactOrbHudMode { get; set; } = true;
    public bool AutoShrinkWhenIdle { get; set; } = true;
    public int AutoShrinkDelaySeconds { get; set; } = 45;

    // Budget (USD)
    public decimal MonthlyBudgetUsd { get; set; } = 12.00m;
    public decimal DailyBudgetUsd { get; set; } = 1.50m;
    public double BudgetWarningRatio { get; set; } = 0.80;
    public bool PausePaidTasksWhenBudgetExceeded { get; set; } = true;

    // Windows Integration & Privacy
    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool SaveDiagnosticLogs { get; set; } = true;
    public bool PersistRawAudioOrFrames => false; // Privacy guarantee

    public static string DetectDefaultLanguage()
    {
        var twoLetter = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        return twoLetter switch
        {
            "tr" or "en" or "de" or "fr" or "es" or "it" or "pt" or "ru" or "hy" or "ar" or "zh" or "ja" => twoLetter,
            _ => "en"
        };
    }

    public static string GetAppDataRoot()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CBDesktopAgent");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetSettingsPath(string? rootDir = null)
        => Path.Combine(rootDir ?? GetAppDataRoot(), "settings.json");

    public static AppSettings Load(string? rootDir = null)
    {
        try
        {
            var path = GetSettingsPath(rootDir);
            if (!File.Exists(path))
                return new AppSettings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(string? rootDir = null)
    {
        var dir = rootDir ?? GetAppDataRoot();
        Directory.CreateDirectory(dir);
        var path = GetSettingsPath(dir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }
}
