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

        _steps = new[]
        {
            Step1Welcome, Step2Language, Step3ApiKey, Step4Validate,
            Step5Models, Step6Hardware, Step7Budget, Step8Permissions, Step9Ready
        };

        PopulateLanguages();
        PopulateHardware();
        ApplyLocalization();
        ShowStep(0);
    }

    private void PopulateLanguages()
    {
        CmbUiLang.Items.Clear();
        CmbAiLang.Items.Clear();
        CmbAiLang.Items.Add(new ComboBoxItem { Content = "Auto (Match User Speech/Text)", Tag = "auto" });

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var uiItem = new ComboBoxItem { Content = $"{lang.NativeName} ({lang.EnglishName})", Tag = lang.Code };
            CmbUiLang.Items.Add(uiItem);
            if (lang.Code == _settings.UiLanguage) CmbUiLang.SelectedItem = uiItem;

            var aiItem = new ComboBoxItem { Content = $"{lang.NativeName} ({lang.EnglishName})", Tag = lang.Code };
            CmbAiLang.Items.Add(aiItem);
            if (lang.Code == _settings.AiCommandLanguage) CmbAiLang.SelectedItem = aiItem;
        }

        if (CmbUiLang.SelectedIndex < 0) CmbUiLang.SelectedIndex = 0;
        if (CmbAiLang.SelectedIndex < 0) CmbAiLang.SelectedIndex = 0;
    }

    private void PopulateHardware()
    {
        _mics = WasapiAudioEngine.ListMicrophoneDevices();
        CmbWizardMic.Items.Clear();
        CmbWizardMic.Items.Add("System Default Microphone");
        foreach (var m in _mics) CmbWizardMic.Items.Add(m.Name + (m.IsDefault ? " (Default)" : ""));
        CmbWizardMic.SelectedIndex = 0;

        ChkWizMic.IsChecked = _settings.MicrophoneEnabled;
        ChkWizScreen.IsChecked = _settings.ScreenTrackingEnabled;
        ChkWizSysAudio.IsChecked = _settings.SystemAudioEnabled;
        ChkWizControl.IsChecked = _settings.ComputerControlEnabled;
        TxtDailyBudget.Text = _settings.DailyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        TxtMonthlyBudget.Text = _settings.MonthlyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        ChkPauseBudget.IsChecked = _settings.PausePaidTasksWhenBudgetExceeded;
    }

    private void ApplyLocalization()
    {
        Title = _loc["wizard_title"];
        FlowDirection = _loc.CurrentFlowDirection;
        TxtWelcomeDesc.Text = _loc["wizard_welcome_desc"];
        LblKeyPrompt.Text = _loc["wizard_key_label"];
        BtnValidateNow.Content = _loc["wizard_test_key"];
        TxtBudgetNote.Text = _loc["wizard_budget_note"];
        BtnBack.Content = _loc["wizard_back"];
        BtnNext.Content = _stepIndex == _steps.Length - 1 ? _loc["wizard_finish"] : _loc["wizard_next"];
    }

    private void ShowStep(int idx)
    {
        _stepIndex = Math.Clamp(idx, 0, _steps.Length - 1);
        for (int i = 0; i < _steps.Length; i++)
            _steps[i].Visibility = i == _stepIndex ? Visibility.Visible : Visibility.Collapsed;

        StepProgress.Value = _stepIndex + 1;
        string[] stepKeys =
        {
            "wizard_step_welcome", "wizard_step_lang", "wizard_step_key", "wizard_step_verify",
            "wizard_step_verify", "wizard_step_hardware", "wizard_step_budget", "wizard_step_permissions", "wizard_step_ready"
        };
        LblStepTitle.Text = LocalizationService.FormatForLanguage(_loc.CurrentLanguageCode, "wiz_step_fmt", _stepIndex + 1, _steps.Length, _loc[stepKeys[_stepIndex]]);
        BtnBack.IsEnabled = _stepIndex > 0;
        BtnNext.Content = _stepIndex == _steps.Length - 1 ? _loc["wizard_finish"] : _loc["wizard_next"];

        if (_stepIndex == 4) UpdateModelCheckText();
    }

    private void CmbUiLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbUiLang.SelectedItem is ComboBoxItem item && item.Tag is string code)
        {
            _settings.UiLanguage = code;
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
            TxtValidateStatus.Text = "Please enter an OpenAI API key on Step 3 first (or continue in local-only mode and add a key later in Settings).";
            return;
        }

        BtnValidateNow.IsEnabled = false;
        TxtValidateStatus.Text = "Validating API key and querying accessible models...";
        try
        {
            _lastValidation = await _validator.ValidateAsync(key);
            if (_lastValidation.KeyValid)
            {
                _secrets.SaveApiKey(key);
                TxtValidateStatus.Text = "✓ " + _lastValidation.Summary;
            }
            else
            {
                TxtValidateStatus.Text = "✗ " + (_lastValidation.ErrorMessage ?? "Validation failed.");
            }
        }
        finally
        {
            BtnValidateNow.IsEnabled = true;
        }
    }

    private void UpdateModelCheckText()
    {
        if (_lastValidation == null)
        {
            TxtModelCheckSummary.Text =
                "Configured OpenAI Model Cadre:\n" +
                $"• Voice / Realtime: {_settings.RealtimeModelId} (Text output ONLY)\n" +
                $"• Decisions API: {_settings.DecisionsModelId} (/v1/decisions)\n" +
                $"• Default Computer Use: {_settings.DefaultComputerUseModelId} (Reasoning: medium)\n" +
                $"• Advanced Computer Use: {_settings.AdvancedComputerUseModelId} (Reasoning: medium)\n\n" +
                "Status: Not yet validated online. You can validate on Step 4 or anytime later in Settings -> API & Models.";
            return;
        }

        string Mark(bool ok) => ok ? "[OK]" : "[Not listed on account]";
        TxtModelCheckSummary.Text =
            $"Key Status: {(_lastValidation.KeyValid ? "Valid (Encrypted via DPAPI)" : "Invalid")}\n\n" +
            $"• {_settings.RealtimeModelId}: {Mark(_lastValidation.RealtimeAccessible)}\n" +
            $"• /v1/decisions ({_settings.DecisionsModelId}): {Mark(_lastValidation.DecisionsAccessible)}\n" +
            $"• {_settings.DefaultComputerUseModelId} (Medium): {Mark(_lastValidation.LunaAccessible)}\n" +
            $"• {_settings.AdvancedComputerUseModelId} (Medium): {Mark(_lastValidation.TerraAccessible)}\n\n" +
            (_lastValidation.Warnings.Count > 0 ? "Notes:\n- " + string.Join("\n- ", _lastValidation.Warnings) : "All required models are accessible.");
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => ShowStep(_stepIndex - 1);

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_stepIndex == 2 && !string.IsNullOrWhiteSpace(PwdApiKey.Password))
        {
            try { _secrets.SaveApiKey(PwdApiKey.Password.Trim()); } catch { }
        }

        if (_stepIndex < _steps.Length - 1)
        {
            ShowStep(_stepIndex + 1);
            return;
        }

        // Save all wizard choices
        if (CmbUiLang.SelectedItem is ComboBoxItem ui && ui.Tag is string uCode) _settings.UiLanguage = uCode;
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
