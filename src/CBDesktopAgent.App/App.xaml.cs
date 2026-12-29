using System.Net.Http;
using System.Windows;
using CBDesktopAgent.App.Views;
using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Automation;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using CBDesktopAgent.Core.Vision;
using Microsoft.Win32;

namespace CBDesktopAgent.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private HttpClient? _httpClient;
    private AppSettings _settings = null!;
    private DpapiSecretStore _secrets = null!;
    private LocalizationService _loc = null!;
    private MemoryStore _memory = null!;
    private CostBudgetTracker _budget = null!;
    private ActionSafetyPolicy _safety = null!;
    private ElevationService _elevation = null!;
    private ScreenCaptureEngine _screen = null!;
    private WasapiAudioEngine _audio = null!;
    private NativeInputEngine _input = null!;
    private UiAutomationEngine _uia = null!;
    private UserTakeoverMonitor _takeover = null!;
    private ComputerUseEngine _computerUse = null!;
    private TranscribeClient _transcribe = null!;
    private RealtimeClient _realtime = null!;
    private DecisionsClient _decisions = null!;
    private ResponsesClient _responses = null!;
    private ModelConnectionValidator _validator = null!;
    private AdaptiveModelRouter _router = null!;
    private LocalFastPathExecutor _localFast = null!;
    private MetricsCollector _metrics = null!;
    private AgentOrchestrator _orchestrator = null!;

    private OverlayWindow? _overlay;
    private ClickRippleWindow? _clickRipple;
    private SettingsWindow? _settingsWindow;
    private HistoryDrawerWindow? _historyWindow;
    private TrayIconService? _tray;
    private int _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            await StartApplicationAsync(e);
        }
        catch (Exception ex)
        {
            LogCrashSafe(ex);
            await ShutdownCleanlyAsync(exitCode: 1);
        }
    }

    private async Task StartApplicationAsync(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Component error resilience across WPF, WinForms Tray, AppDomain & async Tasks (never show Microsoft .NET JIT crash dialog!)
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, args) => LogCrashSafe(args.Exception);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            LogCrashSafe(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrashSafe(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            LogCrashSafe(args.Exception);
        };

        bool isHandoff = e.Args.Contains("--elevated-session") || e.Args.Contains("--standard-session");
        bool createdNew = false;
        for (int attempt = 0; attempt < (isHandoff ? 10 : 1); attempt++)
        {
            try
            {
                _singleInstanceMutex = new Mutex(true, "CBDesktopAgent_SingleInstance_v1", out createdNew);
                if (createdNew || !isHandoff) break;
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
            catch (UnauthorizedAccessException) when (isHandoff)
            {
                // Elevated session holds High-IL mutex while shutting down; wait briefly for handoff release!
                _singleInstanceMutex = null;
            }
            await Task.Delay(250);
        }
        if (!createdNew && !isHandoff)
        {
            string msgLang = "en";
            try { msgLang = AppSettings.Load().UiLanguage; } catch { }
            System.Windows.MessageBox.Show(
                LocalizationService.GetForLanguage(msgLang, "msg_already_running"),
                "CB Desktop Agent",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        InitializeServices();

        if (!_settings.FirstRunCompleted || e.Args.Contains("--setup"))
        {
            var wizard = new SetupWizardWindow(_settings, _secrets, _loc, _validator);
            bool? res = wizard.ShowDialog();
            if (res != true && !_settings.FirstRunCompleted)
            {
                await ShutdownCleanlyAsync();
                return;
            }
        }

        LaunchMainOverlay();
        await _orchestrator.StartAsync();
    }

    private void InitializeServices()
    {
        _settings = AppSettings.Load();
        _secrets = new DpapiSecretStore();
        _loc = new LocalizationService(_settings.UiLanguage);
        _httpClient = ResponsesClient.CreateOptimizedHttpClient(TimeSpan.FromSeconds(75));

        _memory = new MemoryStore();
        _budget = new CostBudgetTracker(_settings);
        _safety = new ActionSafetyPolicy();
        _elevation = new ElevationService();
        _screen = new ScreenCaptureEngine(_settings);
        _audio = new WasapiAudioEngine(_settings);
        _input = new NativeInputEngine();
        _uia = new UiAutomationEngine();
        _takeover = new UserTakeoverMonitor();
        _computerUse = new ComputerUseEngine(_settings, _input, _uia, _screen, _safety, _elevation, _takeover);

        _transcribe = new TranscribeClient(_httpClient, _settings, _secrets, _budget);
        _realtime = new RealtimeClient(_settings, _secrets, _budget);
        _decisions = new DecisionsClient(_httpClient, _settings, _secrets, _budget);
        _responses = new ResponsesClient(_httpClient, _settings, _secrets, _budget);
        _validator = new ModelConnectionValidator(_httpClient, _settings);
        _localFast = new LocalFastPathExecutor();
        _router = new AdaptiveModelRouter(_settings, _localFast, _decisions, _memory);
        _metrics = new MetricsCollector();

        _orchestrator = new AgentOrchestrator(
            _settings, _secrets, _screen, _audio, _input, _uia, _takeover,
            _computerUse, _transcribe, _realtime, _decisions, _responses, _router,
            _localFast, _memory, _budget, _safety, _metrics);
        _orchestrator.SelfShutdownRequested += OnSelfShutdownRequested;
    }

    private void OnSelfShutdownRequested()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() => _ = ShutdownCleanlyAsync());
    }

    private OverlayWindow CreateOverlayWindow()
        => new(
            _settings, _loc, _orchestrator, _audio, _screen, _budget, _elevation,
            OpenSettings, OpenHistory, () => _ = ShutdownCleanlyAsync());

    private void LaunchMainOverlay()
    {
        _overlay = CreateOverlayWindow();
        _clickRipple = new ClickRippleWindow();
        ComputerUseEngine.ClickVisualFeedbackRequested += OnAgentClickRipple;

        _tray = new TrayIconService(
            _loc,
            ToggleOverlayVisibility,
            OpenSettings,
            OpenHistory,
            () => _orchestrator.EmergencyStop(),
            () => _ = ShutdownCleanlyAsync());

        _overlay.Show();
    }

    private void OnAgentClickRipple(int x, int y, bool isRightClick)
    {
        PostWhileRunning(() => _clickRipple?.PulseAtPhysicalScreenPoint(x, y, isRightClick));
    }

    private void PostWhileRunning(Action callback)
    {
        if (Volatile.Read(ref _isShuttingDown) != 0 || Dispatcher.HasShutdownStarted)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _isShuttingDown) == 0)
                callback();
        });
    }

    private void ToggleOverlayVisibility()
    {
        PostWhileRunning(() =>
        {
            try
            {
                if (_overlay == null || _overlay.IsClosed)
                {
                    _overlay = CreateOverlayWindow();
                    _overlay.EnsureVisibleAndTopmost(activate: true);
                    return;
                }

                if (_overlay.IsVisible && _overlay.WindowState != WindowState.Minimized)
                    _overlay.Hide();
                else
                    _overlay.EnsureVisibleAndTopmost(activate: true);
            }
            catch (Exception ex)
            {
                LogCrashSafe(ex);
                try
                {
                    _overlay = CreateOverlayWindow();
                    _overlay.EnsureVisibleAndTopmost(activate: true);
                }
                catch { }
            }
        });
    }

    private void OpenSettings()
    {
        PostWhileRunning(() =>
        {
            try
            {
                if (_settingsWindow != null && _settingsWindow.IsLoaded)
                {
                    _settingsWindow.Activate();
                    return;
                }
                var prevMicId = _settings.SelectedMicrophoneDeviceId;
                var prevVoiceEngine = _settings.VoiceEngine;
                _settingsWindow = new SettingsWindow(
                    _settings, _secrets, _loc, _validator, _memory, _budget, _elevation, _screen, _orchestrator,
                    () =>
                    {
                        _overlay?.ApplyAppearance();
                        _overlay?.ApplyLocalization();
                        _overlay?.RestoreSavedPosition();
                        if (!_settings.ComputerControlEnabled || !_settings.ScreenTrackingEnabled)
                            _orchestrator.StopCurrentTaskGracefully(quiet: true);
                        if (_settings.ScreenTrackingEnabled) _screen.Start();
                        else _ = _screen.StopAsync();
                        if (_settings.SystemAudioEnabled) _audio.StartSystemAudio();
                        else _audio.StopSystemAudio();
                        bool micConfigChanged = !string.Equals(prevMicId, _settings.SelectedMicrophoneDeviceId, StringComparison.Ordinal) ||
                                                prevVoiceEngine != _settings.VoiceEngine;
                        prevMicId = _settings.SelectedMicrophoneDeviceId;
                        prevVoiceEngine = _settings.VoiceEngine;
                        _ = _orchestrator.SetMicrophoneEnabledAsync(_settings.MicrophoneEnabled, forceRestart: micConfigChanged);
                    },
                    () =>
                    {
                        var wiz = new SetupWizardWindow(_settings, _secrets, _loc, _validator);
                        if (wiz.ShowDialog() == true)
                        {
                            _overlay?.ApplyAppearance();
                            _overlay?.ApplyLocalization();
                            _settingsWindow?.ReloadFromSettings();
                            if (_settings.ScreenTrackingEnabled) _screen.Start();
                            else _ = _screen.StopAsync();
                            if (_settings.SystemAudioEnabled) _audio.StartSystemAudio();
                            else _audio.StopSystemAudio();
                            _ = _orchestrator.SetMicrophoneEnabledAsync(_settings.MicrophoneEnabled, forceRestart: true);
                        }
                    },
                    SetWindowsStartupRegistry,
                    () => _ = ShutdownCleanlyAsync());
                _settingsWindow.Show();
            }
            catch (Exception ex)
            {
                LogCrashSafe(ex);
            }
        });
    }

    private void OpenHistory()
    {
        PostWhileRunning(() =>
        {
            try
            {
                if (_historyWindow != null && _historyWindow.IsLoaded)
                {
                    _historyWindow.Activate();
                    return;
                }
                _historyWindow = new HistoryDrawerWindow(_memory, _loc);
                _historyWindow.Show();
            }
            catch (Exception ex)
            {
                LogCrashSafe(ex);
            }
        });
    }

    private static void SetWindowsStartupRegistry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            const string appName = "CBDesktopAgent";
            if (enable && !string.IsNullOrEmpty(Environment.ProcessPath))
                key.SetValue(appName, $"\"{Environment.ProcessPath}\"");
            else
                key.DeleteValue(appName, throwOnMissingValue: false);
        }
        catch { }
    }

    private async Task ShutdownCleanlyAsync(int exitCode = 0)
    {
        if (Interlocked.Exchange(ref _isShuttingDown, 1) != 0)
            return;
        try
        {
            if (_orchestrator != null)
            {
                _orchestrator.SelfShutdownRequested -= OnSelfShutdownRequested;
                await _orchestrator.StopAllAsync();
            }
        }
        catch { }

        try
        {
            ComputerUseEngine.ClickVisualFeedbackRequested -= OnAgentClickRipple;
            try { _clickRipple?.Close(); } catch { }
            DisposeSafely(_tray);
            if (_overlay != null)
            {
                _overlay.AllowActualClose = true;
                try { if (!_overlay.IsClosed) _overlay.Close(); } catch { }
            }
            try { _settingsWindow?.Close(); } catch { }
            try { _historyWindow?.Close(); } catch { }
            DisposeSafely(_orchestrator);
            DisposeSafely(_audio);
            DisposeSafely(_screen);
            DisposeSafely(_takeover);
            DisposeSafely(_realtime);
            DisposeSafely(_memory);
            DisposeSafely(_budget);
            DisposeSafely(_httpClient);
            DisposeSafely(_singleInstanceMutex);
        }
        finally
        {
            Shutdown(exitCode);
        }
    }

    private static void DisposeSafely(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception ex) { LogCrashSafe(ex); }
    }

    private static void LogCrashSafe(Exception ex)
    {
        try
        {
            var path = Path.Combine(AppSettings.GetAppDataRoot(), "diagnostics.log");
            var msg = $"[{DateTimeOffset.Now:O}] {DpapiSecretStore.RedactSecrets(ex.ToString())}\n";
            File.AppendAllText(path, msg);
        }
        catch { }
    }
}
