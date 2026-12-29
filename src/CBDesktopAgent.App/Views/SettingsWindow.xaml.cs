using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly LocalizationService _loc;
    private readonly ModelConnectionValidator _validator;
    private readonly MemoryStore _memory;
    private readonly CostBudgetTracker _budget;
    private readonly ElevationService _elevation;
    private readonly ScreenCaptureEngine _screen;
    private readonly AgentOrchestrator _orchestrator;
    private readonly Action _onSettingsApplied;
    private readonly Action _onRerunWizard;
    private readonly Action<bool> _onSetWindowsStartup;
    private readonly Action _onRequestShutdown;

    private List<AudioDeviceInfo> _mics = new();

    public SettingsWindow(
        AppSettings settings,
        DpapiSecretStore secrets,
        LocalizationService loc,
        ModelConnectionValidator validator,
        MemoryStore memory,
        CostBudgetTracker budget,
        ElevationService elevation,
        ScreenCaptureEngine screen,
        AgentOrchestrator orchestrator,
        Action onSettingsApplied,
        Action onRerunWizard,
        Action<bool> onSetWindowsStartup,
        Action? onRequestShutdown = null)
    {
        InitializeComponent();
        _settings = settings;
        _secrets = secrets;
        _loc = loc;
        _validator = validator;
        _memory = memory;
        _budget = budget;
        _elevation = elevation;
        _screen = screen;
        _orchestrator = orchestrator;
        _onSettingsApplied = onSettingsApplied;
        _onRerunWizard = onRerunWizard;
        _onSetWindowsStartup = onSetWindowsStartup;
        _onRequestShutdown = onRequestShutdown ?? (() => System.Windows.Application.Current.Shutdown());

        LoadIntoUi();
    }

    private static string GetAppVersionString()
    {
        var v = typeof(SettingsWindow).Assembly.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "2.1.0";
    }

    private void ApplySettingsLocalization()
    {
        string ver = GetAppVersionString();
        Title = _loc["settings_title"];
        FlowDirection = _loc.CurrentFlowDirection;
        LblVersionBadge.Text = $"v{ver}";
        LblAboutVersion.Text = $"v{ver} (Windows 10 / 11 x64)";

        TabGeneral.Header = _loc["tab_general"];
        TabLanguage.Header = _loc["tab_language"];
        TabApi.Header = _loc["tab_api"];
        TabAudio.Header = _loc["tab_audio"];
        TabScreen.Header = _loc["tab_screen"];
        TabControl.Header = _loc["tab_control"];
        TabAppearance.Header = _loc["tab_appearance"];
        TabMemory.Header = _loc["tab_memory"];
        TabHistory.Header = _loc["tab_history"];
        TabBudget.Header = _loc["tab_budget"];
        TabDiagnostics.Header = _loc["tab_diagnostics"];
        TabAbout.Header = _loc["tab_about"];
        BtnSaveSettings.Content = _loc["save_settings"];
        BtnEnableElevated.Content = _loc["btn_enable_elevated"];
        BtnRevokeElevated.Content = _loc["btn_revoke_elevated"];

        // v2.1.0 (L2): Full 12-language localization of all SettingsWindow interior controls
        LblSecGeneral.Text = _loc["set_sec_general"];
        ChkStartWithWindows.Content = _loc["set_chk_autostart"];
        ChkMinimizeToTray.Content = _loc["set_chk_tray"];
        ChkSaveDiagnostics.Content = _loc["set_chk_diag"];
        BtnRerunWizard.Content = _loc["set_btn_wizard"];

        LblSecLang.Text = _loc["set_sec_lang"];
        LblUiLang.Text = _loc["set_lbl_ui_lang"];
        LblAiLang.Text = _loc["set_lbl_ai_lang"];
        LblLangNote.Text = _loc["set_lang_note"];

        LblSecApi.Text = _loc["set_sec_api"];
        BtnSaveKey.Content = _loc["set_btn_save"];
        BtnTestKey.Content = _loc["set_btn_test"];
        BtnDeleteKey.Content = _loc["set_btn_delete"];
        LblSecModelArch.Text = _loc["set_sec_model_arch"];

        LblSecAudio.Text = _loc["set_sec_audio"];
        ChkSetMic.Content = _loc["set_chk_mic"];
        LblVoiceEngine.Text = _loc["set_lbl_voice_engine"];
        LblMicDevice.Text = _loc["set_lbl_mic_device"];
        ChkSetSysAudio.Content = _loc["set_chk_sysaudio"];
        ChkNoiseGate.Content = _loc["set_chk_noisegate"];
        ChkEchoGate.Content = _loc["set_chk_echogate"];
        LblVadThreshold.Text = _loc["set_lbl_vad"];
        LblTtsNote.Text = _loc["set_tts_note"];

        LblSecScreen.Text = _loc["set_sec_screen"];
        ChkSetScreen.Content = _loc["set_chk_screen"];
        ChkLocalOcr.Content = _loc["set_chk_ocr"];
        ChkExcludeOverlay.Content = _loc["set_chk_exclude"];
        LblMonitor.Text = _loc["set_lbl_monitor"];
        LblIdleFps.Text = _loc["set_lbl_idle_fps"];
        LblSpeakFps.Text = _loc["set_lbl_speak_fps"];
        LblActFps.Text = _loc["set_lbl_act_fps"];

        LblSecControl.Text = _loc["set_sec_control"];
        ChkSetControl.Content = _loc["set_chk_control"];
        ChkPauseUser.Content = _loc["set_chk_takeover"];
        LblMouseSpeed.Text = _loc["set_lbl_mouse_speed"];
        LblEstop.Text = _loc["set_lbl_estop"];
        LblElevatedDesc.Text = _loc["set_elevated_desc"];

        LblSecAppearance.Text = _loc["set_sec_appearance"];
        LblScale.Text = _loc["set_lbl_scale"];
        LblOpacity.Text = _loc["set_lbl_opacity"];
        ChkCompactOrbMode.Content = _loc["set_chk_compact"];
        ChkAutoShrink.Content = _loc["set_chk_autoshrink"];
        BtnResetPos.Content = _loc["set_btn_reset_pos"];

        LblSecMemory.Text = _loc["set_sec_memory"];
        BtnAddMem.Content = _loc["set_btn_add"];
        BtnDelMem.Content = _loc["set_btn_del_sel"];
        BtnExportMem.Content = _loc["set_btn_export"];

        LblSecHistory.Text = _loc["set_sec_history"];

        LblSecBudget.Text = _loc["set_sec_budget"];
        LblDailyBudget.Text = _loc["set_lbl_daily"];
        LblMonthlyBudget.Text = _loc["set_lbl_monthly"];
        ChkSetPauseBudget.Content = _loc["set_chk_pause_budget"];
        LblBudgetNote.Text = _loc["wizard_budget_note"];

        LblSecDiag.Text = _loc["set_sec_diag"];
        BtnRefreshDiag.Content = _loc["set_btn_refresh_diag"];

        LblAboutDev.Text = _loc["set_about_dev"];

        bool elevated = _elevation.IsCurrentProcessElevated();
        LblElevatedStatus.Text = elevated ? _loc["elevated_active"] : _loc["elevated_standard"];

        bool isTurkish = string.Equals(_settings.UiLanguage, "tr", StringComparison.OrdinalIgnoreCase);
        LblAboutArch.Text = isTurkish
            ? "Mimari: .NET 10 / WPF / Windows UI Automation (1:1 Koordinat) / Win32 SendInput / Adaptif Ekran Yakalama + Yerel OCR / WASAPI Uygulama Bazlı & Adaptif Ses / SQLite FTS5 Hafıza / Windows DPAPI Şifreleme.\nModeller: gpt-transcribe (STT), Decisions API (/v1/decisions), GPT-6 Luna Medium (Ana Motor), GPT-6.1 Terra Medium (Esnek Engel Aşma)."
            : "Architecture: .NET 10 / WPF / Windows UI Automation (1:1 Coordinates) / Win32 SendInput / Adaptive Screen Capture + Local OCR / WASAPI Per-App & Adaptive Audio / SQLite FTS5 Memory / Windows DPAPI Encryption.\nModels: gpt-transcribe (STT), Decisions API (/v1/decisions), GPT-6 Luna Medium (Primary Engine), GPT-6.1 Terra Medium (Elastic Obstacle Escalation).";
        TxtModelSpecs.Text = isTurkish
            ? $"• Ses Algılama (STT): {_settings.TranscribeModelId} ($0.0045/dk — 12 dil, varsayılan)\n" +
              $"• Karar & Yönlendirme: {_settings.DecisionsModelId} -> /v1/decisions ($0.10/M in, $0.01/M cache)\n" +
              $"• Ana Bilgisayar Kontrolü: {_settings.DefaultComputerUseModelId} (Reasoning: {_settings.ReasoningEffort}, 12 aksiyon/tur, adaptif görsel)\n" +
              $"• Esnek Zor Engel Yükseltmesi: {_settings.AdvancedComputerUseModelId} (yalnızca 3+ gerçek engelde geçici; 2 temiz adımda Luna'ya döner)"
            : $"• Speech Recognition (STT): {_settings.TranscribeModelId} ($0.0045/min — 12 languages, default)\n" +
              $"• Routing & Noise Gate: {_settings.DecisionsModelId} -> /v1/decisions ($0.10/M in, $0.01/M cache)\n" +
              $"• Primary Computer Control: {_settings.DefaultComputerUseModelId} (Reasoning: {_settings.ReasoningEffort}, 12 actions/turn, adaptive vision)\n" +
              $"• Elastic Obstacle Escalation: {_settings.AdvancedComputerUseModelId} (temporary after 3+ real obstacles; returns to Luna after 2 clean steps)";
    }

    private void LoadIntoUi()
    {
        ApplySettingsLocalization();

        ChkStartWithWindows.IsChecked = _settings.StartWithWindows;
        ChkMinimizeToTray.IsChecked = _settings.MinimizeToTrayOnClose;
        ChkSaveDiagnostics.IsChecked = _settings.SaveDiagnosticLogs;

        CmbSetUiLang.Items.Clear();
        CmbSetAiLang.Items.Clear();
        CmbSetAiLang.Items.Add(new ComboBoxItem { Content = "Auto", Tag = "auto" });
        foreach (var l in LocalizationService.SupportedLanguages)
        {
            var ui = new ComboBoxItem { Content = $"{l.NativeName} ({l.EnglishName})", Tag = l.Code };
            CmbSetUiLang.Items.Add(ui);
            if (l.Code == _settings.UiLanguage) CmbSetUiLang.SelectedItem = ui;

            var ai = new ComboBoxItem { Content = $"{l.NativeName} ({l.EnglishName})", Tag = l.Code };
            CmbSetAiLang.Items.Add(ai);
            if (l.Code == _settings.AiCommandLanguage) CmbSetAiLang.SelectedItem = ai;
        }
        if (CmbSetUiLang.SelectedIndex < 0) CmbSetUiLang.SelectedIndex = 0;
        if (CmbSetAiLang.SelectedIndex < 0) CmbSetAiLang.SelectedIndex = 0;

        var masked = _secrets.GetMaskedPreview();
        LblCurrentKeyMask.Text = string.IsNullOrEmpty(masked) ? "Stored Key: (Not configured)" : $"Stored Key (DPAPI Encrypted): {masked}";

        ChkSetMic.IsChecked = _settings.MicrophoneEnabled;
        CmbVoiceEngine.SelectedIndex = _settings.VoiceEngine == VoiceEngineMode.RealtimeMini ? 1 : 0;
        ChkSetSysAudio.IsChecked = _settings.SystemAudioEnabled;
        ChkNoiseGate.IsChecked = _settings.EnableNoiseGate;
        ChkEchoGate.IsChecked = _settings.EnableSpeakerEchoGate;
        SldVadThreshold.Value = Math.Clamp(_settings.VadEnergyThreshold, 0.005, 0.08);
        _mics = WasapiAudioEngine.ListMicrophoneDevices();
        CmbSetMic.Items.Clear();
        CmbSetMic.Items.Add("System Default");
        int selMic = 0;
        for (int i = 0; i < _mics.Count; i++)
        {
            CmbSetMic.Items.Add(_mics[i].Name);
            if (_mics[i].Id == _settings.SelectedMicrophoneDeviceId) selMic = i + 1;
        }
        CmbSetMic.SelectedIndex = selMic;

        ChkSetScreen.IsChecked = _settings.ScreenTrackingEnabled;
        ChkLocalOcr.IsChecked = _settings.EnableLocalOcr;
        ChkExcludeOverlay.IsChecked = _settings.ExcludeOverlayFromCapture;
        CmbMonitor.Items.Clear();
        CmbMonitor.Items.Add("Auto (Active Foreground Monitor)");
        foreach (var mon in ScreenCaptureEngine.ListMonitors())
            CmbMonitor.Items.Add($"Monitor {mon.Index + 1}: {mon.Bounds.Width}x{mon.Bounds.Height} {(mon.IsPrimary ? "(Primary)" : "")}");
        CmbMonitor.SelectedIndex = _settings.SelectedMonitorIndex >= 0 &&
            _settings.SelectedMonitorIndex < CmbMonitor.Items.Count - 1 ? _settings.SelectedMonitorIndex + 1 : 0;
        TxtIdleFps.Text = _settings.IdleFps.ToString();
        TxtSpeakFps.Text = _settings.SpeakingFps.ToString();
        TxtActFps.Text = _settings.ActingFps.ToString();

        ChkSetControl.IsChecked = _settings.ComputerControlEnabled;
        ChkPauseUser.IsChecked = _settings.PauseOnUserInput;
        CmbMouseSpeed.SelectedIndex = _settings.MouseSpeed switch
        {
            MouseSpeedMode.Natural => 1,
            MouseSpeedMode.Instant => 2,
            _ => 0
        };
        bool elevated = _elevation.IsCurrentProcessElevated();
        LblElevatedStatus.Text = elevated ? _loc["elevated_active"] : _loc["elevated_standard"];
        BtnEnableElevated.IsEnabled = !elevated;
        BtnRevokeElevated.IsEnabled = elevated;

        SldScale.Value = Math.Clamp(_settings.OverlayScale, 0.75, 1.40);
        SldOpacity.Value = Math.Clamp(_settings.OverlayOpacity, 0.50, 1.00);
        ChkCompactOrbMode.IsChecked = _settings.CompactOrbHudMode;
        ChkAutoShrink.IsChecked = _settings.AutoShrinkWhenIdle;

        RefreshMemoryGrid();
        GridTasks.ItemsSource = _memory.GetRecentTasks(80);
        RefreshBudgetView();
        RefreshDiagnostics();
    }

    private void RefreshMemoryGrid()
    {
        GridMemories.ItemsSource = _memory.GetAllMemories(200);
        LblMemPath.Text = $"Memory folder: {_memory.MemoryDirectory}";
    }

    private void RefreshBudgetView()
    {
        var snap = _budget.GetBudgetSnapshot();
        var sb = new StringBuilder();
        sb.AppendLine($"Today Spend: ${snap.TodayCostUsd:F4} / ${snap.DailyLimitUsd:F2}");
        sb.AppendLine($"Month Spend: ${snap.MonthCostUsd:F4} / ${snap.MonthlyLimitUsd:F2}");
        sb.AppendLine($"Prompt Cache Hit Rate: {snap.CacheHitRate * 100:F1}%");
        if (snap.CostByModelMonth.Count > 0)
        {
            sb.AppendLine("Per-Model Month Breakdown:");
            foreach (var kv in snap.CostByModelMonth)
                sb.AppendLine($"  • {kv.Key}: ${kv.Value:F4} ({snap.RequestsByModelMonth.GetValueOrDefault(kv.Key)} requests)");
        }
        TxtBudgetStats.Text = sb.ToString().Trim();
        TxtSetDailyBudget.Text = _settings.DailyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        TxtSetMonthlyBudget.Text = _settings.MonthlyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        ChkSetPauseBudget.IsChecked = _settings.PausePaidTasksWhenBudgetExceeded;
    }

    private void RefreshDiagnostics()
    {
        var (wsMb, privMb, cpu) = MetricsCollector.CaptureProcessResources();
        TxtResourcesSummary.Text = $"RAM: {wsMb:F1} MB (Private {privMb:F1} MB) | CPU Time: {cpu.TotalSeconds:F1}s | Capture FPS: {_screen.CurrentMeasuredFps:F1}";

        var sb = new StringBuilder();
        sb.AppendLine($"=== CB Desktop Agent v{GetAppVersionString()} — Live Telemetry ===");
        sb.AppendLine($"Tasks Completed: {_orchestrator.Metrics.TotalTasks} | Success Rate: {_orchestrator.Metrics.TaskSuccessRate * 100:F1}%");
        sb.AppendLine($"Escalations to Terra: {_orchestrator.Metrics.EscalationsToTerra} | Takeover Events: {_orchestrator.Metrics.TakeoverEvents} | Recoveries: {_orchestrator.Metrics.Recoveries}");
        sb.AppendLine();
        sb.AppendLine("Latency Metrics (Mean / Median / P95 ms):");
        var stats = _orchestrator.Metrics.GetAllStats();
        if (stats.Count == 0)
            sb.AppendLine("  (No samples recorded yet in this session.)");
        else
            foreach (var s in stats)
                sb.AppendLine($"  - {s.MetricName} (n={s.SampleCount}): mean={s.MeanMs}ms, median={s.MedianMs}ms, p95={s.P95Ms}ms");

        sb.AppendLine();
        sb.AppendLine($"Realtime WebSocket Connected: {_orchestrator.IsRealtimeConnected}");
        sb.AppendLine("Recent Diagnostics Log:");
        var diagLines = _orchestrator.GetRecentDiagnostics();
        if (diagLines.Count == 0)
            sb.AppendLine("  (No diagnostic events yet.)");
        else
            foreach (var line in diagLines.TakeLast(30))
                sb.AppendLine("  " + line);

        TxtDiagReport.Text = sb.ToString();
    }

    private void BtnSaveKey_Click(object sender, RoutedEventArgs e)
    {
        var k = PwdNewApiKey.Password.Trim();
        if (string.IsNullOrEmpty(k)) { TxtKeyTestResult.Text = "Enter an API key first."; return; }
        _secrets.SaveApiKey(k);
        PwdNewApiKey.Clear();
        LblCurrentKeyMask.Text = $"Stored Key (DPAPI Encrypted): {_secrets.GetMaskedPreview()}";
        TxtKeyTestResult.Text = "API key encrypted and saved with Windows DPAPI.";
    }

    private async void BtnTestKey_Click(object sender, RoutedEventArgs e)
    {
        var k = string.IsNullOrWhiteSpace(PwdNewApiKey.Password) ? (_secrets.LoadApiKey() ?? "") : PwdNewApiKey.Password.Trim();
        TxtKeyTestResult.Text = "Testing OpenAI API connection...";
        var res = await _validator.ValidateAsync(k);
        TxtKeyTestResult.Text = res.KeyValid ? "✓ " + res.Summary : "✗ " + res.ErrorMessage;
    }

    private void BtnDeleteKey_Click(object sender, RoutedEventArgs e)
    {
        _secrets.DeleteApiKey();
        LblCurrentKeyMask.Text = "Stored Key: (Not configured)";
        TxtKeyTestResult.Text = "Stored API key removed.";
    }

    private void BtnEnableElevated_Click(object sender, RoutedEventArgs e)
    {
        if (_elevation.RequestElevatedRelaunch())
            _onRequestShutdown();
        else
            System.Windows.MessageBox.Show("UAC elevation was cancelled or unavailable.", "CB Desktop Agent", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRevokeElevated_Click(object sender, RoutedEventArgs e)
    {
        if (_elevation.DropElevationToStandardUser())
            _onRequestShutdown();
    }

    private void BtnResetPos_Click(object sender, RoutedEventArgs e)
    {
        _settings.OverlayLeft = -1;
        _settings.OverlayTop = -1;
        _settings.Save();
        _onSettingsApplied();
        TxtSaveStatus.Text = "Overlay position reset.";
    }

    private void BtnAddMem_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtMemTopic.Text) || string.IsNullOrWhiteSpace(TxtMemContent.Text)) return;
        _memory.UpsertMemory(new MemoryEntry
        {
            Category = "preference",
            Topic = TxtMemTopic.Text.Trim(),
            Keywords = TxtMemTopic.Text.Trim(),
            Content = TxtMemContent.Text.Trim(),
            Source = "user_manual",
            Importance = 4
        });
        TxtMemTopic.Clear();
        TxtMemContent.Clear();
        RefreshMemoryGrid();
    }

    private void BtnDelMem_Click(object sender, RoutedEventArgs e)
    {
        if (GridMemories.SelectedItem is MemoryEntry m)
        {
            _memory.DeleteMemory(m.Id);
            RefreshMemoryGrid();
        }
    }

    private void BtnExportMem_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"cb_desktop_agent_memory_{DateTime.Now:yyyyMMdd}.json",
            Filter = "JSON Files (*.json)|*.json"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, _memory.ExportAllToJson(), Encoding.UTF8);
            TxtSaveStatus.Text = $"Memory exported to {dlg.FileName}";
        }
    }

    private void BtnRefreshDiag_Click(object sender, RoutedEventArgs e) => RefreshDiagnostics();
    private void BtnRerunWizard_Click(object sender, RoutedEventArgs e) => _onRerunWizard();

    private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.StartWithWindows = ChkStartWithWindows.IsChecked == true;
        _settings.MinimizeToTrayOnClose = ChkMinimizeToTray.IsChecked == true;
        _settings.SaveDiagnosticLogs = ChkSaveDiagnostics.IsChecked == true;
        _onSetWindowsStartup(_settings.StartWithWindows);

        if (CmbSetUiLang.SelectedItem is ComboBoxItem ui && ui.Tag is string uCode)
        {
            _settings.UiLanguage = uCode;
            _loc.SetLanguage(uCode);
        }
        if (CmbSetAiLang.SelectedItem is ComboBoxItem ai && ai.Tag is string aCode)
            _settings.AiCommandLanguage = aCode;

        _settings.MicrophoneEnabled = ChkSetMic.IsChecked == true;
        _settings.VoiceEngine = CmbVoiceEngine.SelectedIndex == 1 ? VoiceEngineMode.RealtimeMini : VoiceEngineMode.TranscribeStt;
        _settings.SystemAudioEnabled = ChkSetSysAudio.IsChecked == true;
        _settings.EnableNoiseGate = ChkNoiseGate.IsChecked == true;
        _settings.EnableSpeakerEchoGate = ChkEchoGate.IsChecked == true;
        _settings.VadEnergyThreshold = SldVadThreshold.Value;
        _settings.SelectedMicrophoneDeviceId = CmbSetMic.SelectedIndex > 0 && CmbSetMic.SelectedIndex - 1 < _mics.Count
            ? _mics[CmbSetMic.SelectedIndex - 1].Id : null;

        _settings.ScreenTrackingEnabled = ChkSetScreen.IsChecked == true;
        _settings.EnableLocalOcr = ChkLocalOcr.IsChecked == true;
        _settings.ExcludeOverlayFromCapture = ChkExcludeOverlay.IsChecked == true;
        _settings.SelectedMonitorIndex = Math.Max(-1, CmbMonitor.SelectedIndex - 1);
        if (int.TryParse(TxtIdleFps.Text, out var iFps)) _settings.IdleFps = Math.Clamp(iFps, 1, 5);
        if (int.TryParse(TxtSpeakFps.Text, out var sFps)) _settings.SpeakingFps = Math.Clamp(sFps, 4, 15);
        if (int.TryParse(TxtActFps.Text, out var aFps)) _settings.ActingFps = Math.Clamp(aFps, 5, 20);

        _settings.ComputerControlEnabled = ChkSetControl.IsChecked == true;
        _settings.PauseOnUserInput = ChkPauseUser.IsChecked == true;
        _settings.MouseSpeed = CmbMouseSpeed.SelectedIndex switch
        {
            1 => MouseSpeedMode.Natural,
            2 => MouseSpeedMode.Instant,
            _ => MouseSpeedMode.Fast
        };

        _settings.OverlayScale = SldScale.Value;
        _settings.OverlayOpacity = SldOpacity.Value;
        _settings.CompactOrbHudMode = ChkCompactOrbMode.IsChecked == true;
        _settings.AutoShrinkWhenIdle = ChkAutoShrink.IsChecked == true;

        if (decimal.TryParse(TxtSetDailyBudget.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d >= 0)
            _settings.DailyBudgetUsd = d;
        if (decimal.TryParse(TxtSetMonthlyBudget.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var m) && m >= 0)
            _settings.MonthlyBudgetUsd = m;
        _settings.PausePaidTasksWhenBudgetExceeded = ChkSetPauseBudget.IsChecked == true;

        _settings.Save();
        ApplySettingsLocalization();
        _onSettingsApplied();
        RefreshBudgetView();
        TxtSaveStatus.Text = _loc["settings_saved"];
    }
}
