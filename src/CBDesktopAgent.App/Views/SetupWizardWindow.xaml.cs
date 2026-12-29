using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Security;

namespace CBDesktopAgent.App.Views;

public partial class SetupWizardWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly LocalizationService _loc;
    private readonly ModelConnectionValidator _validator;
    private readonly StackPanel[] _steps;
    private readonly string _initialUiLanguage;
    private int _stepIndex;
    private ModelValidationResult? _lastValidation;
    private List<AudioDeviceInfo> _mics = new();

    public bool Completed { get; private set; }

    public SetupWizardWindow(
        AppSettings settings,
        DpapiSecretStore secrets,
        LocalizationService loc,
        ModelConnectionValidator validator)
    {
        InitializeComponent();
        _settings = settings;
        _secrets = secrets;
        _loc = loc;
        _validator = validator;
        _initialUiLanguage = settings.UiLanguage;

        _steps = new[]
        {
            Step1Welcome, Step2Language, Step3ApiKey, Step4Validate,
            Step5Models, Step6Hardware, Step7Budget, Step8Permissions, Step9Ready
        };

        Closed += (_, _) =>
        {
            if (!Completed && !string.Equals(_loc.CurrentLanguageCode, _initialUiLanguage, StringComparison.OrdinalIgnoreCase))
            {
                _settings.UiLanguage = _initialUiLanguage;
                _loc.SetLanguage(_initialUiLanguage);
            }
        };

        PopulateLanguages();
        PopulateHardware();
        ApplyLocalization();
        ShowStep(0);
    }

    private void PopulateLanguages()
    {
        int prevAiIndex = CmbAiLang.SelectedIndex;
        string? selectedAiTag = (CmbAiLang.SelectedItem as ComboBoxItem)?.Tag as string ?? _settings.AiCommandLanguage;

        CmbUiLang.Items.Clear();
        CmbAiLang.Items.Clear();
        var autoItem = new ComboBoxItem { Content = _loc["wiz_ai_lang_auto"], Tag = "auto" };
        CmbAiLang.Items.Add(autoItem);
        if (selectedAiTag == "auto") CmbAiLang.SelectedItem = autoItem;

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var uiItem = new ComboBoxItem { Content = $"{lang.NativeName} ({lang.EnglishName})", Tag = lang.Code };
            CmbUiLang.Items.Add(uiItem);
            if (lang.Code == _loc.CurrentLanguageCode) CmbUiLang.SelectedItem = uiItem;

            var aiItem = new ComboBoxItem { Content = $"{lang.NativeName} ({lang.EnglishName})", Tag = lang.Code };
            CmbAiLang.Items.Add(aiItem);
            if (lang.Code == selectedAiTag) CmbAiLang.SelectedItem = aiItem;
        }

        if (CmbUiLang.SelectedIndex < 0) CmbUiLang.SelectedIndex = 0;
        if (CmbAiLang.SelectedIndex < 0) CmbAiLang.SelectedIndex = prevAiIndex >= 0 ? Math.Min(prevAiIndex, CmbAiLang.Items.Count - 1) : 0;
    }

    private void PopulateHardware()
    {
        int prevMicIdx = CmbWizardMic.SelectedIndex;
        _mics = WasapiAudioEngine.ListMicrophoneDevices();
        CmbWizardMic.Items.Clear();
        CmbWizardMic.Items.Add(_loc["wiz_mic_default"]);
        foreach (var m in _mics)
            CmbWizardMic.Items.Add(m.IsDefault ? $"{m.Name} {_loc["wiz_default_tag"]}" : m.Name);
        CmbWizardMic.SelectedIndex = prevMicIdx >= 0 && prevMicIdx < CmbWizardMic.Items.Count ? prevMicIdx : 0;

        ChkWizMic.IsChecked = _settings.MicrophoneEnabled;
        ChkWizScreen.IsChecked = _settings.ScreenTrackingEnabled;
        ChkWizSysAudio.IsChecked = _settings.SystemAudioEnabled;
        ChkWizControl.IsChecked = _settings.ComputerControlEnabled;
        TxtDailyBudget.Text = _settings.DailyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        TxtMonthlyBudget.Text = _settings.MonthlyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        ChkPauseBudget.IsChecked = _settings.PausePaidTasksWhenBudgetExceeded;
    }

    private void RefreshStepTitle()
    {
        string[] stepKeys =
        {
            "wizard_step_welcome", "wizard_step_lang", "wizard_step_key", "wizard_step_verify",
            "wizard_step_verify", "wizard_step_hardware", "wizard_step_budget", "wizard_step_permissions", "wizard_step_ready"
        };
        LblStepTitle.Text = LocalizationService.FormatForLanguage(_loc.CurrentLanguageCode, "wiz_step_fmt", _stepIndex + 1, _steps.Length, _loc[stepKeys[_stepIndex]]);
    }

    private void ApplyLocalization()
    {
        Title = _loc["wizard_title"];
        FlowDirection = _loc.CurrentFlowDirection;
        LblWizSubtitle.Text = _loc["app_subtitle"];

        // Step 1
        TxtWelcomeDesc.Text = _loc["wizard_welcome_desc"];
        TxtWizWelcomeB1.Text = _loc["wiz_welcome_b1"];
        TxtWizWelcomeB2.Text = _loc["wiz_welcome_b2"];
        TxtWizWelcomeB3.Text = _loc["wiz_welcome_b3"];

        // Step 2
        LblWizUiLang.Text = _loc["set_lbl_ui_lang"];
        LblWizAiLang.Text = _loc["set_lbl_ai_lang"];
        TxtWizLangNote.Text = _loc["set_lang_note"];
        if (CmbAiLang.Items.Count > 0 && CmbAiLang.Items[0] is ComboBoxItem autoItem)
            autoItem.Content = _loc["wiz_ai_lang_auto"];

        // Step 3
        LblKeyPrompt.Text = _loc["wizard_key_label"];
        TxtWizKeyB1.Text = _loc["wiz_key_b1"];
        TxtWizKeyB2.Text = _loc["wiz_key_b2"];
        TxtWizKeyB3.Text = _loc["wiz_key_b3"];

        // Step 4
        LblWizValidateHdr.Text = _loc["wiz_val_hdr"];
        BtnValidateNow.Content = _loc["wizard_test_key"];
        if (_lastValidation == null)
            TxtValidateStatus.Text = _loc["wiz_val_prompt"];

        // Step 5
        LblWizModelsHdr.Text = _loc["wiz_models_hdr"];

        // Step 6
        LblWizHwHdr.Text = _loc["wiz_hw_hdr"];
        LblWizMicDev.Text = _loc["set_lbl_mic_device"];
        ChkWizMic.Content = _loc["set_chk_mic"];
        ChkWizScreen.Content = _loc["set_chk_screen"];
        ChkWizSysAudio.Content = _loc["set_chk_sysaudio"];
        ChkWizControl.Content = _loc["set_chk_control"];
        if (CmbWizardMic.Items.Count > 0)
            CmbWizardMic.Items[0] = _loc["wiz_mic_default"];

        // Step 7
        LblWizBudgetHdr.Text = _loc["wiz_budget_hdr"];
        LblWizDaily.Text = _loc["set_lbl_daily"];
        LblWizMonthly.Text = _loc["set_lbl_monthly"];
        ChkPauseBudget.Content = _loc["set_chk_pause_budget"];
        TxtBudgetNote.Text = _loc["wizard_budget_note"];

        // Step 8 & 9
        LblWizPermHdr.Text = _loc["wiz_perm_hdr"];
        TxtWizPermBody.Text = _loc["wiz_perm_body"];
        LblWizReadyHdr.Text = _loc["wiz_ready_hdr"];
        TxtWizReadyBody.Text = _loc["wiz_ready_body"];

        RefreshStepTitle();
        BtnBack.Content = _loc["wizard_back"];
        BtnNext.Content = _stepIndex == _steps.Length - 1 ? _loc["wizard_finish"] : _loc["wizard_next"];
        if (_stepIndex == 4) UpdateModelCheckText();
    }

    private void ShowStep(int idx)
    {
        _stepIndex = Math.Clamp(idx, 0, _steps.Length - 1);
        for (int i = 0; i < _steps.Length; i++)
            _steps[i].Visibility = i == _stepIndex ? Visibility.Visible : Visibility.Collapsed;

        StepProgress.Value = _stepIndex + 1;
        RefreshStepTitle();
        BtnBack.IsEnabled = _stepIndex > 0;
        BtnNext.Content = _stepIndex == _steps.Length - 1 ? _loc["wizard_finish"] : _loc["wizard_next"];

        if (_stepIndex == 4) UpdateModelCheckText();
    }

    private void CmbUiLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbUiLang.SelectedItem is ComboBoxItem item && item.Tag is string code &&
            !string.Equals(_loc.CurrentLanguageCode, code, StringComparison.OrdinalIgnoreCase))
        {
            _loc.SetLanguage(code);
            ApplyLocalization();
        }
    }

    private async void BtnValidateNow_Click(object sender, RoutedEventArgs e)
    {
        var key = PwdApiKey.Password.Trim();
        if (string.IsNullOrEmpty(key))
            key = _secrets.LoadApiKey() ?? string.Empty;

        if (string.IsNullOrEmpty(key))
        {
            TxtValidateStatus.Text = _loc["wiz_val_no_key"];
            return;
        }

        BtnValidateNow.IsEnabled = false;
        TxtValidateStatus.Text = _loc["wiz_val_running"];
        try
        {
            _lastValidation = await _validator.ValidateAsync(key);
            if (!IsLoaded) return;
            if (_lastValidation.KeyValid)
            {
                _secrets.SaveApiKey(key);
                TxtValidateStatus.Text = "✓ " + _lastValidation.Summary;
            }
            else
            {
                TxtValidateStatus.Text = "✗ " + (_lastValidation.ErrorMessage ?? _loc["wiz_val_failed"]);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded) TxtValidateStatus.Text = "✗ " + ex.Message;
        }
        finally
        {
            if (IsLoaded) BtnValidateNow.IsEnabled = true;
        }
    }

    private void UpdateModelCheckText()
    {
        var lang = _loc.CurrentLanguageCode;
        if (_lastValidation == null)
        {
            TxtModelCheckSummary.Text = LocalizationService.FormatForLanguage(
                lang,
                "wiz_models_not_validated_fmt",
                _settings.TranscribeModelId,
                _settings.DecisionsModelId,
                _settings.DefaultComputerUseModelId,
                _settings.AdvancedComputerUseModelId);
            return;
        }

        string Mark(bool ok) => ok ? _loc["wiz_models_ok"] : _loc["wiz_models_not_listed"];
        string keyState = _lastValidation.KeyValid ? _loc["wiz_models_key_valid"] : _loc["wiz_models_key_invalid"];
        TxtModelCheckSummary.Text =
            LocalizationService.FormatForLanguage(lang, "wiz_models_status_fmt", keyState) + "\n\n" +
            $"• {_settings.TranscribeModelId}: {Mark(_lastValidation.KeyValid)}\n" +
            $"• /v1/decisions ({_settings.DecisionsModelId}): {Mark(_lastValidation.DecisionsAccessible)}\n" +
            $"• {_settings.DefaultComputerUseModelId} (Medium): {Mark(_lastValidation.LunaAccessible)}\n" +
            $"• {_settings.AdvancedComputerUseModelId} (Medium): {Mark(_lastValidation.TerraAccessible)}\n\n" +
            (_lastValidation.Warnings.Count > 0
                ? $"{_loc["wiz_models_notes"]}\n- " + string.Join("\n- ", _lastValidation.Warnings)
                : _loc["wiz_models_all_ok"]);
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => ShowStep(_stepIndex - 1);

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_stepIndex < _steps.Length - 1)
        {
            ShowStep(_stepIndex + 1);
            return;
        }

        if (!string.IsNullOrWhiteSpace(PwdApiKey.Password))
        {
            try { _secrets.SaveApiKey(PwdApiKey.Password.Trim()); } catch { }
        }

        // Save all wizard choices only on final Launch
        if (CmbUiLang.SelectedItem is ComboBoxItem ui && ui.Tag is string uCode)
        {
            _settings.UiLanguage = uCode;
            _loc.SetLanguage(uCode);
        }
        if (CmbAiLang.SelectedItem is ComboBoxItem ai && ai.Tag is string aCode) _settings.AiCommandLanguage = aCode;

        if (CmbWizardMic.SelectedIndex > 0 && CmbWizardMic.SelectedIndex - 1 < _mics.Count)
            _settings.SelectedMicrophoneDeviceId = _mics[CmbWizardMic.SelectedIndex - 1].Id;
        else
            _settings.SelectedMicrophoneDeviceId = null;

        _settings.MicrophoneEnabled = ChkWizMic.IsChecked == true;
        _settings.ScreenTrackingEnabled = ChkWizScreen.IsChecked == true;
        _settings.SystemAudioEnabled = ChkWizSysAudio.IsChecked == true;
        _settings.ComputerControlEnabled = ChkWizControl.IsChecked == true;

        if (decimal.TryParse(TxtDailyBudget.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d >= 0)
            _settings.DailyBudgetUsd = d;
        if (decimal.TryParse(TxtMonthlyBudget.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var m) && m >= 0)
            _settings.MonthlyBudgetUsd = m;
        _settings.PausePaidTasksWhenBudgetExceeded = ChkPauseBudget.IsChecked == true;

        _settings.FirstRunCompleted = true;
        _settings.Save();
        Completed = true;
        DialogResult = true;
        Close();
    }
}
