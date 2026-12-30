using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;

namespace CBDesktopAgent.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppSettings _settings;
    private readonly LocalizationService _loc;
    private readonly AgentOrchestrator _orchestrator;
    private readonly WasapiAudioEngine _audio;
    private readonly ScreenCaptureEngine _screen;
    private readonly CostBudgetTracker _budget;
    private readonly ElevationService _elevation;
    private readonly Action _openSettings;
    private readonly Action _openHistory;
    private readonly Action _exitApp;

    private readonly DispatcherTimer _typewriterTimer;
    private AgentVisualState _visualState;
    private bool _orbAnimating;
    private readonly DispatcherTimer _idleShrinkTimer;
    private readonly Queue<char> _pendingChars = new();
    private readonly StringBuilder _displayedText = new();
    private readonly StringBuilder _rawResponseText = new();
    private readonly List<(string Label, bool IsDone)> _stepChain = new();
    private ConfirmationRequest? _activeConfirmation;
    private bool _isTextExpanded;
    private bool _isShrunk;
    private bool _isStreaming;
    private long _lastFormatTickMs;
    private long _lastMicLevelUiTickMs;
    private volatile bool _isOverlayVisiblyActive = true;
    private string _lastDispatchedContextKey = string.Empty;
    private string _lastFullContextTitle = string.Empty;
    private DateTimeOffset _lastInteraction = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastParallelChatAt = DateTimeOffset.MinValue;

    public bool AllowActualClose { get; set; }
    public bool IsClosed { get; private set; }

    private Action<string>? _onLangChanged;
    private Action<AgentVisualState>? _onVisualStateChanged;
    private Action<string, bool>? _onAssistantStreamUpdated;
    private Action<string, bool>? _onParallelChat;
    private Action<string, bool, bool>? _onStepProgress;
    private Action<string>? _onTakeoverShown;
    private Action? _onTakeoverCleared;
    private Action<ConfirmationRequest>? _onConfirmationRequested;
    private Action<BudgetSnapshot>? _onBudgetUpdated;
    private Action<string>? _onRealtimeChanged;
    private Action<string>? _onHeardTranscript;
    private Action<ScreenSnapshot>? _onFrameCaptured;
    private Action<ScreenStateSnapshot>? _onScreenStateChanged;
    private Action<double>? _onMicLevel;
    private Action? _onSilentCommandInput;
    private Action<bool>? _onMicRunningChanged;

    public OverlayWindow(
        AppSettings settings,
        LocalizationService loc,
        AgentOrchestrator orchestrator,
        WasapiAudioEngine audio,
        ScreenCaptureEngine screen,
        CostBudgetTracker budget,
        ElevationService elevation,
        Action openSettings,
        Action openHistory,
        Action exitApp)
    {
        InitializeComponent();
        _settings = settings;
        _loc = loc;
        _orchestrator = orchestrator;
        _audio = audio;
        _screen = screen;
        _budget = budget;
        _elevation = elevation;
        _openSettings = openSettings;
        _openHistory = openHistory;
        _exitApp = exitApp;

        _typewriterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _typewriterTimer.Tick += OnTypewriterTick;

        _idleShrinkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _idleShrinkTimer.Tick += OnIdleShrinkTick;
        _idleShrinkTimer.Start();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        LocationChanged += (_, _) => SyncOverlayBoundsForTakeover();
        SizeChanged += (_, _) => { ClampToCurrentWorkArea(); SyncOverlayBoundsForTakeover(); };
        IsVisibleChanged += (_, _) => { _isOverlayVisiblyActive = IsVisible && WindowState != WindowState.Minimized; SyncOverlayBoundsForTakeover(); UpdateOrbAnimation(); };
        StateChanged += (_, _) => { _isOverlayVisiblyActive = IsVisible && WindowState != WindowState.Minimized; UpdateOrbAnimation(); };

        WireEvents();
        ApplyLocalization();
        ApplyVisualState(AgentVisualState.Idle);
        ApplyAppearance();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        ScreenCaptureEngine.OverlayWindowHandle = hwnd;
        if (_settings.ExcludeOverlayFromCapture)
            ScreenCaptureEngine.ExcludeWindowFromCapture(hwnd, true);

        // Apply WS_EX_TOOLWINDOW so overlay doesn't clutter Alt+Tab
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RestoreSavedPosition();
        BtnMic.IsChecked = _settings.MicrophoneEnabled;
        BtnScreen.IsChecked = _settings.ScreenTrackingEnabled;
        BtnSysAudio.IsChecked = _settings.SystemAudioEnabled;
        BtnControl.IsChecked = _settings.ComputerControlEnabled;
        ElevatedBadge.Visibility = _elevation.IsCurrentProcessElevated() ? Visibility.Visible : Visibility.Collapsed;
        UpdateBudgetMini(_budget.GetBudgetSnapshot());
        SyncOverlayBoundsForTakeover();
    }

    private void SyncOverlayBoundsForTakeover()
    {
        try
        {
            if (IsClosed || !IsVisible || WindowState == WindowState.Minimized)
            {
                CBDesktopAgent.Core.Automation.UserTakeoverMonitor.UpdateOverlayScreenBounds(0, 0, 0, 0, visible: false);
                return;
            }
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
                CBDesktopAgent.Core.Automation.UserTakeoverMonitor.UpdateOverlayScreenBounds(rect.Left, rect.Top, rect.Right, rect.Bottom, visible: true);
        }
        catch { }
    }

    private void SafeUi(Action action)
    {
        if (IsClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        try
        {
            if (Dispatcher.CheckAccess())
            {
                if (!IsClosed) action();
            }
            else
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsClosed)
                    {
                        try { action(); } catch { }
                    }
                });
            }
        }
        catch { }
    }

    public void EnsureVisibleAndTopmost(bool activate = false)
    {
        if (IsClosed) return;
        try
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            if (!IsVisible)
                Show();
            ExpandFromShrink();
            Topmost = true;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (activate)
                Activate();
        }
        catch { }
    }

    private void WireEvents()
    {
        _onLangChanged = _ => SafeUi(ApplyLocalization);
        _onVisualStateChanged = state => SafeUi(() => ApplyVisualState(state));
        _onAssistantStreamUpdated = (chunk, isReset) => SafeUi(() =>
        {
            if (WindowState == WindowState.Minimized) EnsureVisibleAndTopmost();
            ExpandFromShrink();
            _lastInteraction = DateTimeOffset.UtcNow;
            if (isReset)
            {
                if (!_orchestrator.IsDesktopTaskActive || (DateTimeOffset.UtcNow - _lastParallelChatAt).TotalSeconds > 10)
                {
                    ParallelText.Text = string.Empty;
                    ParallelText.Visibility = Visibility.Collapsed;
                }
                _pendingChars.Clear();
                _displayedText.Clear();
                _rawResponseText.Clear();
                TxtStreamResponse.Text = string.Empty;
            }
            if (!string.IsNullOrEmpty(chunk))
            {
                _isStreaming = true;
                _rawResponseText.Append(chunk);
                foreach (var ch in chunk) _pendingChars.Enqueue(ch);
                _typewriterTimer.Start();
            }
        });
        _onParallelChat = (chunk, reset) => SafeUi(() =>
        {
            if (reset) ParallelText.Text = string.Empty;
            if (!string.IsNullOrEmpty(chunk))
            {
                _lastParallelChatAt = DateTimeOffset.UtcNow;
                ParallelText.Text += chunk;
            }
            ParallelText.Visibility = ParallelText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
        _orchestrator.ParallelChatUpdated += _onParallelChat;
        _onStepProgress = (label, markPrevDone, clearAll) => SafeUi(() => UpdateStepChain(label, markPrevDone, clearAll));
        _orchestrator.StepProgressUpdated += _onStepProgress;
        _onTakeoverShown = _ => SafeUi(() =>
        {
            EnsureVisibleAndTopmost();
            TakeoverPanel.Visibility = Visibility.Visible;
        });
        _onTakeoverCleared = () => SafeUi(() => TakeoverPanel.Visibility = Visibility.Collapsed);
        _onConfirmationRequested = req => SafeUi(() =>
        {
            EnsureVisibleAndTopmost();
            if (req.Decision.Task.IsCompleted) return;
            _activeConfirmation = req;
            _ = req.Decision.Task.ContinueWith(_ => SafeUi(() =>
            {
                if (_activeConfirmation != req) return;
                ConfirmPanel.Visibility = Visibility.Collapsed;
                _activeConfirmation = null;
            }), TaskScheduler.Default);
            LblConfirmTitle.Text = req.Title;
            LblConfirmDesc.Text = req.Description;
            ConfirmPanel.Visibility = Visibility.Visible;
        });
        _onBudgetUpdated = snap => SafeUi(() => UpdateBudgetMini(snap));
        _onRealtimeChanged = status => SafeUi(() => UpdateLiveTelemetryPill(status));
        _onHeardTranscript = transcript => SafeUi(() =>
        {
            if (WindowState == WindowState.Minimized) EnsureVisibleAndTopmost();
            ExpandFromShrink();
            _lastInteraction = DateTimeOffset.UtcNow;
            LblHeardTranscript.Text = $"🎙 \"{transcript}\"";
            LblHeardTranscript.Visibility = Visibility.Visible;
        });
        _onFrameCaptured = snap =>
        {
            HandleLiveActiveWindowContext(snap.ActiveWindowTitle, snap.ActiveProcessName);
        };
        _onScreenStateChanged = state =>
        {
            if (!_isOverlayVisiblyActive) return;
            HandleLiveActiveWindowContext(state.ActiveTitle, state.ActiveProcess);
        };
        _onMicLevel = rms =>
        {
            if (!_isOverlayVisiblyActive) return;
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref _lastMicLevelUiTickMs);
            if (now - prev < 50) return;
            if (Interlocked.CompareExchange(ref _lastMicLevelUiTickMs, now, prev) != prev) return;
            SafeUi(() =>
            {
                double s = 1.0 + Math.Min(0.32, rms * 5.0);
                AuraScale.ScaleX = s;
                AuraScale.ScaleY = s;
            });
        };
        _onSilentCommandInput = () => SafeUi(() =>
        {
            _lastInteraction = DateTimeOffset.UtcNow;
            EnsureVisibleAndTopmost(activate: true);
            TextInputBar.Visibility = Visibility.Visible;
            TxtUserCommand.Focus();
            TxtUserCommand.SelectAll();
        });
        _onMicRunningChanged = _ => SafeUi(() => UpdateLiveTelemetryPill());

        _loc.LanguageChanged += _onLangChanged;
        _orchestrator.VisualStateChanged += _onVisualStateChanged;
        _orchestrator.AssistantStreamUpdated += _onAssistantStreamUpdated;
        _orchestrator.TakeoverPromptShown += _onTakeoverShown;
        _orchestrator.TakeoverPromptCleared += _onTakeoverCleared;
        _orchestrator.ConfirmationRequested += _onConfirmationRequested;
        _budget.BudgetUpdated += _onBudgetUpdated;
        _orchestrator.RealtimeConnectionChanged += _onRealtimeChanged;
        _orchestrator.HeardTranscriptUpdated += _onHeardTranscript;
        _orchestrator.SilentCommandInputRequested += _onSilentCommandInput;
        _screen.FrameCaptured += _onFrameCaptured;
        _screen.ScreenStateChanged += _onScreenStateChanged;
        _audio.MicLevelChanged += _onMicLevel;
        _audio.MicrophoneRunningChanged += _onMicRunningChanged;
    }

    private void UnwireEvents()
    {
        if (_onLangChanged != null) _loc.LanguageChanged -= _onLangChanged;
        if (_onVisualStateChanged != null) _orchestrator.VisualStateChanged -= _onVisualStateChanged;
        if (_onAssistantStreamUpdated != null) _orchestrator.AssistantStreamUpdated -= _onAssistantStreamUpdated;
        if (_onParallelChat != null) _orchestrator.ParallelChatUpdated -= _onParallelChat;
        if (_onStepProgress != null) _orchestrator.StepProgressUpdated -= _onStepProgress;
        if (_onTakeoverShown != null) _orchestrator.TakeoverPromptShown -= _onTakeoverShown;
        if (_onTakeoverCleared != null) _orchestrator.TakeoverPromptCleared -= _onTakeoverCleared;
        if (_onConfirmationRequested != null) _orchestrator.ConfirmationRequested -= _onConfirmationRequested;
        if (_onBudgetUpdated != null) _budget.BudgetUpdated -= _onBudgetUpdated;
        if (_onRealtimeChanged != null) _orchestrator.RealtimeConnectionChanged -= _onRealtimeChanged;
        if (_onHeardTranscript != null) _orchestrator.HeardTranscriptUpdated -= _onHeardTranscript;
        if (_onSilentCommandInput != null) _orchestrator.SilentCommandInputRequested -= _onSilentCommandInput;
        if (_onFrameCaptured != null) _screen.FrameCaptured -= _onFrameCaptured;
        if (_onScreenStateChanged != null) _screen.ScreenStateChanged -= _onScreenStateChanged;
        if (_onMicLevel != null) _audio.MicLevelChanged -= _onMicLevel;
        if (_onMicRunningChanged != null) _audio.MicrophoneRunningChanged -= _onMicRunningChanged;
    }

    public void ApplyLocalization()
    {
        FlowDirection = _loc.CurrentFlowDirection;
        // Icon-first micro dock & header buttons: expose full 12-language tooltips AND UIA AutomationProperties.Name!
        OrbHandle.ToolTip = _loc["tip_orb"];
        ElevatedBadge.ToolTip = _loc["tip_admin"];
        BtnMic.ToolTip = _loc["btn_mic"];
        System.Windows.Automation.AutomationProperties.SetName(BtnMic, _loc["btn_mic"]);
        BtnScreen.ToolTip = _loc["btn_screen"];
        System.Windows.Automation.AutomationProperties.SetName(BtnScreen, _loc["btn_screen"]);
        BtnSysAudio.ToolTip = _loc["btn_sysaudio"];
        System.Windows.Automation.AutomationProperties.SetName(BtnSysAudio, _loc["btn_sysaudio"]);
        BtnControl.ToolTip = _loc["btn_control"];
        System.Windows.Automation.AutomationProperties.SetName(BtnControl, _loc["btn_control"]);
        BtnStop.ToolTip = $"{_loc["btn_stop"]} (Ctrl+Alt+Shift+Esc)";
        System.Windows.Automation.AutomationProperties.SetName(BtnStop, _loc["btn_stop"]);
        BtnToggleInput.ToolTip = _loc["menu_text_input"];
        BtnQuickInput.ToolTip = _loc["menu_text_input"];
        BtnHistory.ToolTip = _loc["btn_history"];
        BtnSettings.ToolTip = _loc["btn_settings"];
        BtnToggleDetailedHud.ToolTip = _loc["tip_toggle_hud"];
        BtnCopyText.ToolTip = _loc["tip_copy"];
        BtnExpandText.ToolTip = _loc["tip_expand"];
        BtnMinimizeToOrb.ToolTip = _loc["tip_minimize"];
        System.Windows.Automation.AutomationProperties.SetName(TxtUserCommand, _loc["btn_send"]);

        LblTakeoverText.Text = _loc["takeover_notice"];
        BtnLeaveToAgent.Content = _loc["btn_leave_to_agent"];
        BtnContinueMyself.Content = _loc["btn_continue_myself"];
        LblConfirmTitle.Text = _loc["confirm_title_default"];
        BtnApproveAction.Content = _loc["btn_approve"];
        BtnRejectAction.Content = _loc["btn_reject"];
        BtnSendText.Content = _loc["btn_send"];
        LblState.Text = _loc[_visualState switch
        {
            AgentVisualState.Listening => "state_listening",
            AgentVisualState.Thinking => "state_thinking",
            AgentVisualState.Acting => "state_acting",
            AgentVisualState.WaitingUser => "state_waiting",
            AgentVisualState.ErrorOrStopped => "state_stopped",
            _ => "state_idle"
        }];
        if (_displayedText.Length == 0)
            TxtStreamResponse.Text = _loc["greeting_ready"];
    }

    public void ApplyAppearance()
    {
        BtnScreen.IsChecked = _settings.ScreenTrackingEnabled;
        BtnControl.IsChecked = _settings.ComputerControlEnabled;
        BtnMic.IsChecked = _settings.MicrophoneEnabled;
        BtnSysAudio.IsChecked = _settings.SystemAudioEnabled;
        ControlDockBar.Visibility = _settings.CompactOrbHudMode ? Visibility.Collapsed : Visibility.Visible;
        OverlayScaleTransform.ScaleX = Math.Clamp(_settings.OverlayScale, 0.75, 1.45);
        OverlayScaleTransform.ScaleY = Math.Clamp(_settings.OverlayScale, 0.75, 1.45);
        Opacity = Math.Clamp(_settings.OverlayOpacity, 0.45, 1.0);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            ScreenCaptureEngine.ExcludeWindowFromCapture(hwnd, _settings.ExcludeOverlayFromCapture);
    }

    private void ToggleDetailedHudMode()
    {
        _settings.CompactOrbHudMode = !_settings.CompactOrbHudMode;
        _settings.Save();
        ControlDockBar.Visibility = _settings.CompactOrbHudMode ? Visibility.Collapsed : Visibility.Visible;
        ExpandFromShrink();
        _lastInteraction = DateTimeOffset.UtcNow;
    }

    private void BtnToggleDetailedHud_Click(object sender, RoutedEventArgs e)
        => ToggleDetailedHudMode();

    private void UpdateOrbAnimation()
    {
        bool animate = IsVisible && WindowState != WindowState.Minimized &&
            _visualState is AgentVisualState.Thinking or AgentVisualState.Acting or AgentVisualState.WaitingUser;
        if (animate == _orbAnimating) return;
        _orbAnimating = animate;
        OrbSpinAngle.BeginAnimation(RotateTransform.AngleProperty, animate
            ? new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(12))
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            }
            : null);
    }

    private void ApplyVisualState(AgentVisualState state)
    {
        _visualState = state;
        UpdateOrbAnimation();
        (Color c, string key) = state switch
        {
            AgentVisualState.Listening => (Color.FromRgb(16, 232, 154), "state_listening"),     // Green
            AgentVisualState.Thinking => (Color.FromRgb(59, 130, 246), "state_thinking"),       // Blue
            AgentVisualState.Acting => (Color.FromRgb(0, 212, 255), "state_acting"),            // Blue/Cyan
            AgentVisualState.WaitingUser => (Color.FromRgb(245, 158, 11), "state_waiting"),     // Yellow
            AgentVisualState.ErrorOrStopped => (Color.FromRgb(239, 68, 68), "state_stopped"),   // Red
            _ => (Color.FromRgb(16, 232, 154), "state_idle")
        };

        var brush = new SolidColorBrush(c);
        OrbCore.Stroke = brush;
        AuraRing.Stroke = brush;
        OrbSpinRing.Stroke = brush;
        OrbGlow.Color = c;
        StateDot.Fill = brush;
        LblState.Text = _loc[key];

        if (state is AgentVisualState.Thinking or AgentVisualState.Acting or AgentVisualState.WaitingUser)
        {
            _lastInteraction = DateTimeOffset.UtcNow;
            ExpandFromShrink();
        }
        if (state is AgentVisualState.Idle or AgentVisualState.Listening or AgentVisualState.ErrorOrStopped)
        {
            _isStreaming = false;
            if (_pendingChars.Count == 0 && _rawResponseText.Length > 0)
                TxtStreamResponse.Text = ResponseTextFormatter.FormatForCompactDisplay(_rawResponseText.ToString());
        }
    }

    private string _lastWsLabel = "STT ✓";
    private string _lastAppLabel = "";

    private void UpdateStepChain(string label, bool markPrevDone, bool clearAll)
    {
        if (clearAll)
        {
            _stepChain.Clear();
            StepChainList.Children.Clear();
            StepChainPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (markPrevDone && _stepChain.Count > 0)
        {
            var last = _stepChain[^1];
            _stepChain[^1] = (last.Label, true);
        }

        if (!string.IsNullOrWhiteSpace(label))
        {
            var trimmed = label.Trim();
            if (_stepChain.Count == 0 || !string.Equals(_stepChain[^1].Label, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (_stepChain.Count > 0 && !_stepChain[^1].IsDone && !trimmed.StartsWith("↳", StringComparison.Ordinal))
                    _stepChain[^1] = (_stepChain[^1].Label, true);
                _stepChain.Add((trimmed, trimmed.StartsWith("↳", StringComparison.Ordinal)));
            }
            while (_stepChain.Count > 3)
                _stepChain.RemoveAt(0);
        }

        StepChainList.Children.Clear();
        for (int i = 0; i < _stepChain.Count; i++)
        {
            var (stepText, done) = _stepChain[i];
            bool isActive = !done && i == _stepChain.Count - 1;
            string prefix = stepText.StartsWith("↳", StringComparison.Ordinal) ? "" : (done ? "✓ " : "▸ ");
            var tb = new TextBlock
            {
                Text = prefix + stepText,
                FontSize = 11,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                Foreground = isActive
                    ? new SolidColorBrush(Color.FromRgb(125, 211, 252))
                    : new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, i == 0 ? 0 : 1.5, 0, 0)
            };
            StepChainList.Children.Add(tb);
        }

        StepChainPanel.Visibility = _stepChain.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_stepChain.Count > 0)
        {
            _lastInteraction = DateTimeOffset.UtcNow;
            ExpandFromShrink();
        }
    }

    private void HandleLiveActiveWindowContext(string? windowTitle, string? processName)
    {
        if (string.Equals(processName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
            return;
        var (displayLabel, fullTooltip) = FormatActiveContextLabel(windowTitle, processName);
        if (string.IsNullOrEmpty(displayLabel)) return;
        string key = $"{displayLabel}\n{fullTooltip}";
        if (string.Equals(_lastDispatchedContextKey, key, StringComparison.Ordinal)) return;
        _lastDispatchedContextKey = key;
        SafeUi(() => UpdateLiveTelemetryPill(null, displayLabel, fullTooltip));
    }

    internal static (string DisplayLabel, string FullTooltip) FormatActiveContextLabel(string? windowTitle, string? processName)
        => ResponseTextFormatter.FormatActiveContextLabel(windowTitle, processName);

    private void UpdateLiveTelemetryPill(string? wsStatus = null, string? activeApp = null, string? fullContextTooltip = null)
    {
        _lastWsLabel = _orchestrator.VoiceStatusLabel;
        if (!string.IsNullOrWhiteSpace(activeApp))
            _lastAppLabel = activeApp.Trim();
        if (!string.IsNullOrWhiteSpace(fullContextTooltip))
            _lastFullContextTitle = fullContextTooltip.Trim();

        LblLiveTelemetry.Text = string.IsNullOrEmpty(_lastAppLabel)
            ? $" • {_lastWsLabel}"
            : $" • {_lastWsLabel} • {_lastAppLabel}";
        LblLiveTelemetry.ToolTip = string.IsNullOrEmpty(_lastFullContextTitle)
            ? _lastWsLabel
            : $"{_lastWsLabel} • {_lastFullContextTitle}";
    }

    private void UpdateBudgetMini(BudgetSnapshot snap)
    {
        bool hasEstCancelled = snap.MonthEstimatedCancelledCostUsd > 0m;
        string fmt = snap.MonthCostUsd < 0.10m ? $"${snap.MonthCostUsd:F4}" : $"${snap.MonthCostUsd:F2}";
        LblBudgetMini.Text = hasEstCancelled
            ? $"~{fmt} / ${snap.MonthlyLimitUsd:F0}"
            : $"{fmt} / ${snap.MonthlyLimitUsd:F0}";
        LblBudgetMini.Foreground = snap.IsOverLimit
            ? Brushes.OrangeRed
            : snap.IsNearLimit ? Brushes.Goldenrod : new SolidColorBrush(Color.FromRgb(226, 232, 240));

        string lang = _loc.CurrentLanguageCode;
        var tip = new StringBuilder();
        tip.AppendLine(LocalizationService.FormatForLanguage(lang, "set_budget_confirmed_fmt", snap.TodayConfirmedCostUsd, snap.MonthConfirmedCostUsd));
        if (hasEstCancelled || snap.MonthCancelledRequests > 0)
            tip.AppendLine(LocalizationService.FormatForLanguage(lang, "set_budget_cancelled_est_fmt", snap.TodayEstimatedCancelledCostUsd, snap.MonthEstimatedCancelledCostUsd, snap.MonthCancelledRequests));
        tip.Append(LocalizationService.FormatForLanguage(lang, "set_budget_total_est_fmt", snap.TodayCostUsd, snap.MonthCostUsd, snap.DailyLimitUsd, snap.MonthlyLimitUsd));
        LblBudgetMini.ToolTip = tip.ToString();
    }

    private void OnTypewriterTick(object? sender, EventArgs e)
    {
        if (_pendingChars.Count == 0)
        {
            _typewriterTimer.Stop();
            if (!_isStreaming && _rawResponseText.Length > 0)
                TxtStreamResponse.Text = ResponseTextFormatter.FormatForCompactDisplay(_rawResponseText.ToString());
            else if (!_isStreaming && TxtStreamResponse.Text.EndsWith(" ▌"))
                TxtStreamResponse.Text = ResponseTextFormatter.FormatForCompactDisplay(_displayedText.ToString());
            return;
        }

        // Adaptive flush speed so long reports never lag behind the model!
        int batch = _pendingChars.Count > 240 ? 48 : (_pendingChars.Count > 80 ? 18 : (_pendingChars.Count > 25 ? 6 : 2));
        for (int i = 0; i < batch && _pendingChars.Count > 0; i++)
            _displayedText.Append(_pendingChars.Dequeue());

        // Throttle full Markdown-to-card formatting to max once per 120ms during active streaming
        // (eliminates O(N^2) UI-thread regex work on 5,000-char streams; final clean format runs on stream completion!).
        long nowTick = Environment.TickCount64;
        bool streamDone = _pendingChars.Count == 0 && !_isStreaming;
        if (streamDone || nowTick - _lastFormatTickMs >= 120)
        {
            _lastFormatTickMs = nowTick;
            var formatted = ResponseTextFormatter.FormatForCompactDisplay(_displayedText.ToString());
            TxtStreamResponse.Text = streamDone ? formatted : formatted + " ▌";
        }
        else if (_displayedText.Length < 400)
        {
            TxtStreamResponse.Text = _displayedText.ToString() + " ▌";
        }

        // Keep card strictly compact unless user explicitly clicks Expand (⤢) — never bloat across screen!
        if (!_isTextExpanded)
        {
            ResponseScroller.MaxHeight = _displayedText.Length > 240 ? 185 : 145;
            ResponseCard.Width = 316;
        }

        // Only auto-scroll to bottom if user hasn't scrolled up to read earlier lines
        if (ResponseScroller.VerticalOffset >= ResponseScroller.ScrollableHeight - 28)
            ResponseScroller.ScrollToEnd();
    }

    private void OnIdleShrinkTick(object? sender, EventArgs e)
    {
        // Recover overlay visibility/z-order if Win+D ("Show Desktop") minimized or pushed it behind Desktop during active work
        if (_orchestrator.IsDesktopTaskActive && IsVisible)
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        if (!_settings.AutoShrinkWhenIdle || _isShrunk || _orchestrator.IsDesktopTaskActive || IsMouseOver)
            return;
        if (TakeoverPanel.Visibility == Visibility.Visible || ConfirmPanel.Visibility == Visibility.Visible)
            return;
        if (TextInputBar.Visibility == Visibility.Visible && TxtUserCommand.IsKeyboardFocused)
            return;
        if ((DateTimeOffset.UtcNow - _lastInteraction).TotalSeconds >= Math.Max(20, _settings.AutoShrinkDelaySeconds))
        {
            TextInputBar.Visibility = Visibility.Collapsed;
            _isShrunk = true;
            ExpandedBody.Visibility = Visibility.Collapsed;
        }
    }

    private void ExpandFromShrink()
    {
        if (_isShrunk)
        {
            _isShrunk = false;
            ExpandedBody.Visibility = Visibility.Visible;
            ClampToCurrentWorkArea();
        }
    }

    private void BtnMinimizeToOrb_Click(object sender, RoutedEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        TextInputBar.Visibility = Visibility.Collapsed;
        _isShrunk = true;
        ExpandedBody.Visibility = Visibility.Collapsed;
    }

    private void ClampToCurrentWorkArea()
    {
        if (!IsLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        try
        {
            var src = PresentationSource.FromVisual(this);
            double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            var centerPx = new System.Drawing.Point(
                (int)Math.Round((Left + ActualWidth / 2.0) * dpiX),
                (int)Math.Round((Top + ActualHeight / 2.0) * dpiY));
            var scrWa = System.Windows.Forms.Screen.FromPoint(centerPx).WorkingArea;
            double waLeft = scrWa.Left / dpiX;
            double waTop = scrWa.Top / dpiY;
            double waRight = scrWa.Right / dpiX;
            double waBottom = scrWa.Bottom / dpiY;

            if (Left + ActualWidth > waRight - 4)
                Left = Math.Max(waLeft + 4, waRight - ActualWidth - 6);
            if (Top + ActualHeight > waBottom - 4)
                Top = Math.Max(waTop + 4, waBottom - ActualHeight - 6);
            if (Left < waLeft + 4) Left = waLeft + 4;
            if (Top < waTop + 4) Top = waTop + 4;
        }
        catch { }
    }

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        if (e.ClickCount == 2)
        {
            _isShrunk = !_isShrunk;
            ExpandedBody.Visibility = _isShrunk ? Visibility.Collapsed : Visibility.Visible;
            return;
        }

        try
        {
            DragMove();
            SaveCurrentPosition();
        }
        catch { }
    }

    private void Orb_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu { FlowDirection = _loc.CurrentFlowDirection };
        var mHudMode = new MenuItem
        {
            Header = _settings.CompactOrbHudMode ? _loc["menu_detailed_hud"] : _loc["menu_compact_hud"]
        };
        mHudMode.Click += (_, _) => ToggleDetailedHudMode();
        var mWrite = new MenuItem { Header = _loc["menu_text_input"] };
        mWrite.Click += (_, _) =>
        {
            ExpandFromShrink();
            TextInputBar.Visibility = TextInputBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (TextInputBar.Visibility == Visibility.Visible)
            {
                Activate();
                TxtUserCommand.Focus();
            }
        };
        var mSettings = new MenuItem { Header = _loc["btn_settings"] };
        mSettings.Click += (_, _) => _openSettings();
        var mHist = new MenuItem { Header = _loc["btn_history"] };
        mHist.Click += (_, _) => _openHistory();
        var mStop = new MenuItem { Header = _loc["tray_stop"] };
        mStop.Click += (_, _) => _orchestrator.EmergencyStop();
        var mExit = new MenuItem { Header = _loc["tray_exit"] };
        mExit.Click += (_, _) => _exitApp();
        menu.Items.Add(mHudMode);
        menu.Items.Add(mWrite);
        menu.Items.Add(new Separator());
        menu.Items.Add(mSettings);
        menu.Items.Add(mHist);
        menu.Items.Add(new Separator());
        menu.Items.Add(mStop);
        menu.Items.Add(mExit);
        menu.IsOpen = true;
    }

    private async void BtnMic_Click(object sender, RoutedEventArgs e)
    {
        if (CBDesktopAgent.Core.Automation.ComputerUseEngine.IsAgentSynthesizingMouseInput)
        {
            BtnMic.IsChecked = _settings.MicrophoneEnabled;
            return;
        }
        _lastInteraction = DateTimeOffset.UtcNow;
        bool on = BtnMic.IsChecked == true;
        await _orchestrator.SetMicrophoneEnabledAsync(on);
        UpdateLiveTelemetryPill(on ? (_orchestrator.IsRealtimeConnected ? "ready" : "connecting") : "off");
    }

    private void BtnScreen_Click(object sender, RoutedEventArgs e)
    {
        if (CBDesktopAgent.Core.Automation.ComputerUseEngine.IsAgentSynthesizingMouseInput)
        {
            BtnScreen.IsChecked = _settings.ScreenTrackingEnabled;
            return;
        }
        _lastInteraction = DateTimeOffset.UtcNow;
        _settings.ScreenTrackingEnabled = BtnScreen.IsChecked == true;
        _settings.Save();
        if (_settings.ScreenTrackingEnabled) _screen.Start();
        else
        {
            _orchestrator.StopCurrentTaskGracefully(quiet: true);
            _ = _screen.StopAsync();
        }
    }

    private void BtnSysAudio_Click(object sender, RoutedEventArgs e)
    {
        if (CBDesktopAgent.Core.Automation.ComputerUseEngine.IsAgentSynthesizingMouseInput)
        {
            BtnSysAudio.IsChecked = _settings.SystemAudioEnabled;
            return;
        }
        _lastInteraction = DateTimeOffset.UtcNow;
        _settings.SystemAudioEnabled = BtnSysAudio.IsChecked == true;
        _settings.Save();
        if (_settings.SystemAudioEnabled) _audio.StartSystemAudio();
        else _audio.StopSystemAudio();
    }

    private void BtnControl_Click(object sender, RoutedEventArgs e)
    {
        if (CBDesktopAgent.Core.Automation.ComputerUseEngine.IsAgentSynthesizingMouseInput)
        {
            BtnControl.IsChecked = _settings.ComputerControlEnabled;
            return;
        }
        _lastInteraction = DateTimeOffset.UtcNow;
        _settings.ComputerControlEnabled = BtnControl.IsChecked == true;
        if (!_settings.ComputerControlEnabled) _orchestrator.EmergencyStop(_loc["msg_control_disabled"]);
        _settings.Save();
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (CBDesktopAgent.Core.Automation.ComputerUseEngine.IsAgentSynthesizingMouseInput)
            return;
        _lastInteraction = DateTimeOffset.UtcNow;
        _orchestrator.EmergencyStop(_loc["msg_task_stopped"]);
    }

    private void BtnToggleInput_Click(object sender, RoutedEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        ExpandFromShrink();
        bool show = TextInputBar.Visibility != Visibility.Visible;
        TextInputBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            Activate();
            TxtUserCommand.Focus();
        }
    }

    private void BtnHistory_Click(object sender, RoutedEventArgs e) => _openHistory();
    private void BtnSettings_Click(object sender, RoutedEventArgs e) => _openSettings();

    private void BtnExpandText_Click(object sender, RoutedEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        _isTextExpanded = !_isTextExpanded;
        ResponseScroller.MaxHeight = _isTextExpanded ? 340 : 145;
        ResponseCard.Width = _isTextExpanded ? 430 : 316;
        ClampToCurrentWorkArea();
    }

    private void BtnCopyText_Click(object sender, RoutedEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        try
        {
            // Copy clean full raw Markdown response (never trailing typewriter cursor!)
            var text = _rawResponseText.Length > 0
                ? _rawResponseText.ToString()
                : (_displayedText.Length > 0 ? _displayedText.ToString() : TxtStreamResponse.Text);
            if (!string.IsNullOrWhiteSpace(text))
                System.Windows.Clipboard.SetText(text.TrimEnd(' ', '▌'));
        }
        catch { }
    }

    private void ResponseScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _lastInteraction = DateTimeOffset.UtcNow;
        ResponseScroller.ScrollToVerticalOffset(ResponseScroller.VerticalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private void BtnLeaveToAgent_Click(object sender, RoutedEventArgs e)
    {
        TakeoverPanel.Visibility = Visibility.Collapsed;
        // Restore foreground focus directly from the UI thread back to the user's latest active external window
        // BEFORE resuming AgentOrchestrator so the first resumed action never sees CBDesktopAgent in focus!
        if (_screen.LastExternalWindowHandle != IntPtr.Zero)
            CBDesktopAgent.Core.Automation.UiAutomationEngine.TryFocusFastNoBlock(_screen.LastExternalWindowHandle);
        _orchestrator.ResolveUserTakeover(handBackToAgent: true);
    }

    private void BtnContinueMyself_Click(object sender, RoutedEventArgs e)
    {
        TakeoverPanel.Visibility = Visibility.Collapsed;
        _orchestrator.ResolveUserTakeover(handBackToAgent: false);
    }

    private void BtnApproveAction_Click(object sender, RoutedEventArgs e)
    {
        ConfirmPanel.Visibility = Visibility.Collapsed;
        // Restore focus straight back to the external target window from the UI thread BEFORE waking ComputerUseEngine!
        if (_screen.LastExternalWindowHandle != IntPtr.Zero)
            CBDesktopAgent.Core.Automation.UiAutomationEngine.TryFocusFastNoBlock(_screen.LastExternalWindowHandle);
        _activeConfirmation?.Decision.TrySetResult(true);
        _activeConfirmation = null;
    }

    private void BtnRejectAction_Click(object sender, RoutedEventArgs e)
    {
        ConfirmPanel.Visibility = Visibility.Collapsed;
        _activeConfirmation?.Decision.TrySetResult(false);
        _activeConfirmation = null;
    }

    private void BtnSendText_Click(object sender, RoutedEventArgs e) => SubmitTextCommand();

    private void TxtUserCommand_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SubmitTextCommand();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TextInputBar.Visibility = Visibility.Collapsed;
            if (_screen.LastExternalWindowHandle != IntPtr.Zero)
                CBDesktopAgent.Core.Automation.UiAutomationEngine.TryFocusFastNoBlock(_screen.LastExternalWindowHandle);
        }
    }

    private void SubmitTextCommand()
    {
        var cmd = TxtUserCommand.Text.Trim();
        if (string.IsNullOrEmpty(cmd)) return;
        TxtUserCommand.Clear();
        // Auto-collapse input box right after sending so overlay stays ultra-compact and AutoShrink works!
        TextInputBar.Visibility = Visibility.Collapsed;
        _lastInteraction = DateTimeOffset.UtcNow;
        LblHeardTranscript.Text = $"⌨ \"{cmd}\"";
        LblHeardTranscript.Visibility = Visibility.Visible;
        if (_screen.LastExternalWindowHandle != IntPtr.Zero)
            CBDesktopAgent.Core.Automation.UiAutomationEngine.TryFocusFastNoBlock(_screen.LastExternalWindowHandle);
        _ = _orchestrator.SubmitCommandAsync(cmd, InputOrigin.Text);
    }

    public void RestoreSavedPosition()
    {
        var wa = SystemParameters.WorkArea;
        if (!(_settings.OverlayLeft == -1 && _settings.OverlayTop == -1) &&
            _settings.OverlayLeft >= SystemParameters.VirtualScreenLeft - 50 &&
            _settings.OverlayLeft <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            _settings.OverlayTop >= SystemParameters.VirtualScreenTop - 50 &&
            _settings.OverlayTop <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            Left = _settings.OverlayLeft;
            Top = _settings.OverlayTop;
        }
        else
        {
            // Default just below top-right window close/min/max buttons so it never blocks app titlebars!
            Left = wa.Right - 340;
            Top = wa.Top + 44;
        }
    }

    private void SaveCurrentPosition()
    {
        _settings.OverlayLeft = Left;
        _settings.OverlayTop = Top;
        _settings.Save();
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Never allow Alt+F4 (from user or automated desktop tasks) to accidentally close the assistant overlay
        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowActualClose)
        {
            e.Cancel = true;
            if (_settings.MinimizeToTrayOnClose)
                Hide();
            else
                EnsureVisibleAndTopmost();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        try
        {
            CBDesktopAgent.Core.Automation.UserTakeoverMonitor.UpdateOverlayScreenBounds(0, 0, 0, 0, visible: false);
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && ScreenCaptureEngine.OverlayWindowHandle == hwnd)
                ScreenCaptureEngine.OverlayWindowHandle = IntPtr.Zero;
        }
        catch { }
        UnwireEvents();
        _typewriterTimer.Stop();
        _idleShrinkTimer.Stop();
        base.OnClosed(e);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
}
