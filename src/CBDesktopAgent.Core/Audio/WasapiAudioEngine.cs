using System.Buffers;
using CBDesktopAgent.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CBDesktopAgent.Core.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

/// <summary>
/// Native Windows WASAPI Microphone & WASAPI Loopback System Audio capture engine.
/// - Stateful streaming resampler to 24 kHz mono PCM16 (zero per-chunk artifacts, non-blocking callbacks).
/// - Fast utterance assembler for gpt-transcribe (~340ms end-of-speech) AND continuous streaming for Realtime Mini.
/// - Acoustic Echo Gate: when system audio (YouTube/media) is playing, raises mic trigger floor to prevent speaker bleed.
/// - Bounded in-memory 15-second system audio rolling buffer for on-demand media/meeting analysis (never persisted to disk).
/// - Native Windows WASAPI Master Volume control. ZERO TTS / ZERO AI audio output.
/// </summary>
public sealed class WasapiAudioEngine : IDisposable
{
    private const int TargetSampleRate = 24000;
    private const int MaxSystemAudioBufferBytes = TargetSampleRate * 2 * 15; // 15s rolling RAM buffer
    private readonly AppSettings _settings;
    private readonly AdaptiveVoiceDetector _vad = new();
    private readonly object _micLock = new();
    private readonly object _sysLock = new();

    private WasapiCapture? _micCapture;
    private MMDevice? _micDevice;
    private volatile string? _activeMicDeviceId;
    private WasapiLoopbackCapture? _loopbackCapture;
    private readonly Queue<byte[]> _preSpeechRing = new();
    private int _preSpeechBytes;
    private int _voicedSpeechBytes;
    private int _lastVoicedByteOffset;
    private readonly MemoryStream _utteranceBuffer = new(192000);
    private readonly Queue<byte[]> _systemAudioRing = new();
    private int _systemAudioRingBytes;

    private bool _micSpeaking;
    private volatile bool _micDesiredRunning;
    private volatile bool _sysDesiredRunning;
    private volatile bool _disposed;
    private long _micDesiredEpoch;
    private long _sysDesiredEpoch;
    public volatile bool FastLiveTaskMode;

    internal static int ComputeEffectiveVadSilenceEndMs(int configuredSilenceEndMs, bool isSttMode, bool fastLiveTaskMode)
    {
        if (!isSttMode)
            return Math.Clamp(configuredSilenceEndMs + 100, 350, 1200);
        if (fastLiveTaskMode)
            return Math.Clamp(Math.Min(configuredSilenceEndMs, 360), 260, 460);
        return Math.Clamp(configuredSilenceEndMs, 260, 1200);
    }
    private int _micRecoveryActive;
    private int _sysRecoveryActive;
    private MMDeviceEnumerator? _deviceWatcherEnumerator;
    private DeviceNotificationCallback? _deviceWatcherCallback;
    private DateTimeOffset _lastVoiceDetectedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _speechStartedAt = DateTimeOffset.MinValue;
    // 600ms trailing silence strictly exceeds OpenAI Realtime server_vad max silence_duration_ms (500ms),
    // permanently eliminating Dual-VAD deadlocks!
    private static readonly byte[] RealtimeSilenceTailBytes = new byte[TargetSampleRate * 2 * 600 / 1000];
    internal static int RealtimeSilenceTailMs => RealtimeSilenceTailBytes.Length * 1000 / (TargetSampleRate * 2);

    // Stateful anti-aliased resampler state (persists smoothly across WASAPI callbacks)
    private double _micResamplePos;
    private float _micPrevSample;
    private float[] _micMonoScratch = Array.Empty<float>();
    private double _sysResamplePos;
    private float _sysPrevSample;
    private float[] _sysMonoScratch = Array.Empty<float>();

    public bool IsMicrophoneRunning { get; private set; }
    public bool IsSystemAudioRunning { get; private set; }
    public double CurrentMicLevel { get; private set; }
    public double CurrentSystemAudioLevel { get; private set; }
    public bool IsUserSpeaking => _micSpeaking;

    public event Action<byte[], AudioSourceKind>? Pcm24kAudioChunkReady;
    public event Action<byte[], double, long>? UserUtteranceCaptured; // (pcm24kBytes, durationSec, vadLatencyMs)
    public event Action? UserSpeechStarted;
    public event Action<long>? UserSpeechEnded;
    public event Action<double>? MicLevelChanged;
    public event Action<double>? SystemAudioLevelChanged;
    public event Action<string>? AudioError;
    public event Action<bool>? MicrophoneRunningChanged;

    public WasapiAudioEngine(AppSettings settings)
    {
        _settings = settings;
        TryRegisterDeviceHotplugWatcher();
    }

    private void TryRegisterDeviceHotplugWatcher()
    {
        try
        {
            _deviceWatcherEnumerator = new MMDeviceEnumerator();
            _deviceWatcherCallback = new DeviceNotificationCallback(this);
            _deviceWatcherEnumerator.RegisterEndpointNotificationCallback(_deviceWatcherCallback);
        }
        catch
        {
            try { _deviceWatcherEnumerator?.Dispose(); } catch { }
            _deviceWatcherEnumerator = null;
            _deviceWatcherCallback = null;
        }
    }

    private void OnAudioDeviceTopologyChanged(DataFlow? flow, string? deviceId, DeviceState? newState = null)
    {
        if (_disposed) return;

        // Only restart a healthy running microphone when:
        // 1) Windows changed the default Capture endpoint while using System Default, OR
        // 2) The changed deviceId IS our currently active or selected microphone, OR
        // 3) The microphone is currently down and a device just became Active!
        // Never tear down an active mic because an unrelated HDMI monitor or Bluetooth speaker changed state!
        if (_micDesiredRunning)
        {
            string? activeId = _activeMicDeviceId;
            string selectedId = _settings.SelectedMicrophoneDeviceId ?? string.Empty;
            bool isTargetMic = !string.IsNullOrEmpty(deviceId) &&
                ((!string.IsNullOrEmpty(activeId) && string.Equals(activeId, deviceId, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrEmpty(selectedId) && string.Equals(selectedId, deviceId, StringComparison.OrdinalIgnoreCase)));
            bool defaultCaptureSwitched = flow == DataFlow.Capture && string.IsNullOrWhiteSpace(selectedId);
            bool micOfflineAndDeviceAppeared = !IsMicrophoneRunning && newState is null or DeviceState.Active;

            if (defaultCaptureSwitched || isTargetMic || micOfflineAndDeviceAppeared)
                ScheduleMicRecovery(immediateRestart: true);
        }

        if (_sysDesiredRunning && (flow == DataFlow.Render || (!IsSystemAudioRunning && newState is null or DeviceState.Active)))
        {
            ScheduleSystemRecovery(immediateRestart: true);
        }
    }

    private sealed class DeviceNotificationCallback(WasapiAudioEngine owner) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            if (newState is DeviceState.Active or DeviceState.Unplugged or DeviceState.Disabled or DeviceState.NotPresent)
                owner.OnAudioDeviceTopologyChanged(null, deviceId, newState);
        }

        public void OnDeviceAdded(string pwstrDeviceId)
            => owner.OnAudioDeviceTopologyChanged(null, pwstrDeviceId, DeviceState.Active);

        public void OnDeviceRemoved(string deviceId)
            => owner.OnAudioDeviceTopologyChanged(null, deviceId, DeviceState.NotPresent);

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role is Role.Console or Role.Multimedia)
                owner.OnAudioDeviceTopologyChanged(flow, defaultDeviceId, DeviceState.Active);
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    private static MMDevice GetPreferredCaptureDevice(MMDeviceEnumerator enumerator)
    {
        // Prefer Console / Multimedia roles over Communications to prevent Windows Communications ducking
        // or Bluetooth HFP profile switching from cutting background music/video audio!
        foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
        {
            try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role); }
            catch { }
        }
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
    }

    public static List<AudioDeviceInfo> ListMicrophoneDevices()
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = GetPreferredCaptureDevice(enumerator);
                defaultId = def.ID;
            }
            catch { }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var d in devices)
            {
                result.Add(new AudioDeviceInfo(d.ID, d.FriendlyName, d.ID == defaultId));
                d.Dispose();
            }
        }
        catch { }
        return result;
    }

    public static (bool Success, int NewPercent, string Message) AdjustMasterVolume(float deltaRatio, string? languageCode = null)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var vol = dev.AudioEndpointVolume;
            if (vol.Mute && deltaRatio > 0) vol.Mute = false;
            float next = Math.Clamp(vol.MasterVolumeLevelScalar + deltaRatio, 0f, 1f);
            vol.MasterVolumeLevelScalar = next;
            int pct = (int)Math.Round(next * 100);
            return (true, pct, Localization.LocalizationService.FormatForLanguage(languageCode ?? "en", "msg_vol_set", pct));
        }
        catch (Exception ex)
        {
            return (false, 0, $"Volume error: {ex.Message}");
        }
    }

    public static (bool Success, int NewPercent, string Message) SetMasterVolumePercent(int percent, string? languageCode = null)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var vol = dev.AudioEndpointVolume;
            float scalar = Math.Clamp(percent / 100f, 0f, 1f);
            if (scalar > 0 && vol.Mute) vol.Mute = false;
            vol.MasterVolumeLevelScalar = scalar;
            int pct = (int)Math.Round(scalar * 100);
            return (true, pct, Localization.LocalizationService.FormatForLanguage(languageCode ?? "en", "msg_vol_set", pct));
        }
        catch (Exception ex)
        {
            return (false, 0, $"Volume error: {ex.Message}");
        }
    }

    public static (bool Success, bool IsMuted, string Message) SetMasterMute(bool muted = true, string? languageCode = null)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var vol = dev.AudioEndpointVolume;
            vol.Mute = muted;
            var lang = languageCode ?? "en";
            int pct = (int)Math.Round(vol.MasterVolumeLevelScalar * 100);
            return (true, vol.Mute, vol.Mute
                ? Localization.LocalizationService.GetForLanguage(lang, "msg_vol_muted")
                : Localization.LocalizationService.FormatForLanguage(lang, "msg_vol_unmuted", pct));
        }
        catch (Exception ex)
        {
            return (false, false, $"Mute error: {ex.Message}");
        }
    }

    /// <summary>
    /// Adjusts or sets Windows per-application audio session volume (ISimpleAudioVolume) in &lt;20ms at $0 cost
    /// WITHOUT switching windows or clicking inside video players (eliminates accidental YouTube play/pause toggles!).
    /// Automatically maps web media targets ("youtube", "twitch", "netflix", "video") to the active playing browser session.
    /// </summary>
    public static (bool Success, int NewPercent, string Message) AdjustAppVolume(
        string appQuery,
        float? deltaRatio = null,
        int? absolutePercent = null,
        bool? mute = null,
        string? languageCode = null)
    {
        var q = (appQuery ?? string.Empty).Trim().ToLowerInvariant();
        if (q.Length == 0)
            return (false, 0, "Empty app volume target.");

        bool isWebMediaAlias = q is "youtube" or "yt" or "twitch" or "netflix" or "kick" or "video" or "browser" or "tarayıcı" or "tarayici";
        var browserProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome", "brave", "msedge", "firefox", "opera", "vivaldi", "arc" };

        var heldSessions = new List<AudioSessionControl>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = dev.AudioSessionManager.Sessions;

            var matched = new List<(AudioSessionControl Session, string Label, bool IsActive)>();
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                heldSessions.Add(s);
                uint pid = s.GetProcessID;
                string procName = string.Empty;
                string winTitle = string.Empty;
                if (pid > 0)
                {
                    try
                    {
                        using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                        procName = p.ProcessName ?? string.Empty;
                        winTitle = p.MainWindowTitle ?? string.Empty;
                    }
                    catch { }
                }
                string disp = s.DisplayName ?? string.Empty;
                bool active = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                bool directHit =
                    (!string.IsNullOrEmpty(procName) && (procName.Contains(q, StringComparison.OrdinalIgnoreCase) || q.Contains(procName, StringComparison.OrdinalIgnoreCase))) ||
                    (!string.IsNullOrEmpty(disp) && disp.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(winTitle) && winTitle.Contains(q, StringComparison.OrdinalIgnoreCase));

                if (directHit || (isWebMediaAlias && !string.IsNullOrEmpty(procName) && browserProcs.Contains(procName)))
                {
                    string label = !string.IsNullOrEmpty(procName) ? procName : (disp.Length > 0 ? disp : q);
                    matched.Add((s, label, active));
                }
            }

            // If web media alias matched multiple browsers, prefer actively playing sessions first!
            var targets = matched.Any(m => m.IsActive) ? matched.Where(m => m.IsActive).ToList() : matched;
            if (targets.Count == 0)
                return (false, 0, $"No Windows audio session found for '{q}'.");

            int prevPct = -1;
            int finalPct = 0;
            string matchedLabel = isWebMediaAlias ? q : targets[0].Label;
            foreach (var (s, _, _) in targets)
            {
                var sv = s.SimpleAudioVolume;
                int before = (int)Math.Round(sv.Volume * 100);
                if (before > prevPct) prevPct = before;
                if (mute.HasValue)
                {
                    sv.Mute = mute.Value;
                    finalPct = (int)Math.Round(sv.Volume * 100);
                }
                else if (absolutePercent.HasValue)
                {
                    float scalar = Math.Clamp(absolutePercent.Value / 100f, 0f, 1f);
                    if (scalar > 0 && sv.Mute) sv.Mute = false;
                    sv.Volume = scalar;
                    finalPct = (int)Math.Round(scalar * 100);
                }
                else if (deltaRatio.HasValue)
                {
                    if (deltaRatio.Value > 0 && sv.Mute) sv.Mute = false;
                    float next = Math.Clamp(sv.Volume + deltaRatio.Value, 0f, 1f);
                    sv.Volume = next;
                    finalPct = (int)Math.Round(next * 100);
                }
            }

            var lang = languageCode ?? "en";
            bool isWebOrMediaApp = isWebMediaAlias ||
                targets.Any(t => browserProcs.Contains(t.Label) ||
                    t.Label.Contains("spotify", StringComparison.OrdinalIgnoreCase) ||
                    t.Label.Contains("vlc", StringComparison.OrdinalIgnoreCase) ||
                    t.Label.Contains("mpv", StringComparison.OrdinalIgnoreCase));
            return (true, finalPct, FormatAppVolumeResultMessage(lang, matchedLabel, Math.Max(0, prevPct), finalPct, deltaRatio, absolutePercent, mute, isWebOrMediaApp));
        }
        catch (Exception ex)
        {
            return (false, 0, $"App volume error ({appQuery}): {ex.Message}");
        }
        finally
        {
            foreach (var session in heldSessions) session.Dispose();
        }
    }

    internal static string FormatAppVolumeResultMessage(
        string languageCode,
        string matchedLabel,
        int prevPct,
        int finalPct,
        float? deltaRatio,
        int? absolutePercent,
        bool? mute,
        bool isWebOrMediaApp = false)
    {
        string baseMsg = Localization.LocalizationService.FormatForLanguage(languageCode, "msg_app_vol_set", matchedLabel, finalPct);
        if (mute.HasValue) return baseMsg;

        bool requestedRaise = (deltaRatio.HasValue && deltaRatio.Value > 0f) || (absolutePercent.HasValue && absolutePercent.Value >= 100);
        bool requestedLower = (deltaRatio.HasValue && deltaRatio.Value < 0f) || (absolutePercent.HasValue && absolutePercent.Value <= 0);

        if (requestedRaise && prevPct >= 100 && finalPct >= 100)
        {
            return baseMsg + " [OS_MIXER_AT_MAX: Windows app mixer is already 100%. Note: in-app/web player internal volume sliders are independent — inspect and raise the player's own volume slider if not at maximum.]";
        }
        if (requestedRaise && isWebOrMediaApp && finalPct >= 100)
        {
            return baseMsg + " [OS_MIXER_REACHED_MAX: Windows app mixer is now 100%. If audio is still quiet, inspect the web/media player's own internal volume slider.]";
        }
        if (requestedLower && prevPct <= 0 && finalPct <= 0)
        {
            return baseMsg + " [OS_MIXER_AT_MIN: Windows app mixer is already 0%.]";
        }
        return baseMsg;
    }

    public static List<string> GetActiveAudioSessionNames()
    {
        var list = new List<string>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = dev.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                using var s = sessions[i];
                if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                {
                    var name = s.DisplayName;
                    if (string.IsNullOrWhiteSpace(name) && s.GetProcessID > 0)
                    {
                        try { using var p = System.Diagnostics.Process.GetProcessById((int)s.GetProcessID); name = p.ProcessName; } catch { }
                    }
                    if (!string.IsNullOrWhiteSpace(name)) list.Add(name);
                }
            }
        }
        catch { }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Returns an in-memory snapshot of the last <=15s of active system audio (strictly non-authoritative media context).
    /// </summary>
    public byte[] SnapshotRecentSystemAudioPcm24k()
    {
        lock (_sysLock)
        {
            if (_systemAudioRing.Count == 0) return Array.Empty<byte>();
            using var ms = new MemoryStream(_systemAudioRingBytes);
            foreach (var chunk in _systemAudioRing)
                ms.Write(chunk, 0, chunk.Length);
            return ms.ToArray();
        }
    }

    public void StartMicrophone(bool forceRestart = false)
        => StartMicrophoneCore(forceRestart, isRecovery: false, expectedEpoch: 0);

    /// <summary>
    /// Atomic recovery entry point: validates _micDesiredRunning and epoch strictly INSIDE _micLock
    /// so a concurrent StopMicrophone() privacy toggle can NEVER be raced or undone by recovery!
    /// </summary>
    internal bool TryStartMicrophoneFromRecovery(long expectedEpoch)
        => StartMicrophoneCore(forceRestart: true, isRecovery: true, expectedEpoch: expectedEpoch);

    internal long MicDesiredEpochForTest => Volatile.Read(ref _micDesiredEpoch);

    private bool StartMicrophoneCore(bool forceRestart, bool isRecovery, long expectedEpoch)
    {
        bool? notifyRunning = null;
        string? errorToRaise = null;
        bool started = false;
        lock (_micLock)
        {
            if (_disposed) return false;
            if (isRecovery)
            {
                if (!_micDesiredRunning || _micDesiredEpoch != expectedEpoch)
                    return false;
            }
            else
            {
                _micDesiredRunning = true;
                _micDesiredEpoch++;
            }

            if (IsMicrophoneRunning)
            {
                if (!forceRestart) return true;
                if (StopMicrophoneInternal()) notifyRunning = false;
            }
            try
            {
                _micResamplePos = 0;
                _micPrevSample = 0;
                _vad.Reset();
                _preSpeechRing.Clear();
                _preSpeechBytes = 0;
                _voicedSpeechBytes = 0;
                _utteranceBuffer.SetLength(0);
                _micSpeaking = false;

                using var enumerator = new MMDeviceEnumerator();
                MMDevice? device = null;
                if (!string.IsNullOrWhiteSpace(_settings.SelectedMicrophoneDeviceId))
                {
                    try
                    {
                        var candidate = enumerator.GetDevice(_settings.SelectedMicrophoneDeviceId);
                        if (candidate.State == DeviceState.Active)
                            device = candidate;
                        else
                            candidate.Dispose();
                    }
                    catch { }
                }
                device ??= GetPreferredCaptureDevice(enumerator);

                _micDevice = device;
                _activeMicDeviceId = device.ID;
                _micCapture = new WasapiCapture(device);
                _micCapture.DataAvailable += OnMicDataAvailable;
                _micCapture.RecordingStopped += OnMicRecordingStopped;
                _micCapture.StartRecording();
                IsMicrophoneRunning = true;
                notifyRunning = true;
                started = true;
            }
            catch (Exception ex)
            {
                errorToRaise = $"Microphone init error: {ex.Message}";
                if (StopMicrophoneInternal()) notifyRunning = false;
            }
        }
        if (errorToRaise != null) AudioError?.Invoke(errorToRaise);
        if (notifyRunning.HasValue) MicrophoneRunningChanged?.Invoke(notifyRunning.Value);
        return started;
    }

    public void StopMicrophone()
    {
        bool notifyStopped;
        lock (_micLock)
        {
            _micDesiredRunning = false;
            _micDesiredEpoch++;
            notifyStopped = StopMicrophoneInternal();
        }
        if (notifyStopped) MicrophoneRunningChanged?.Invoke(false);
    }

    private bool StopMicrophoneInternal()
    {
        if (_micCapture != null)
        {
            try
            {
                _micCapture.DataAvailable -= OnMicDataAvailable;
                _micCapture.RecordingStopped -= OnMicRecordingStopped;
                _micCapture.StopRecording();
                _micCapture.Dispose();
            }
            catch { }
            _micCapture = null;
        }
        _micDevice?.Dispose();
        _micDevice = null;
        _activeMicDeviceId = null;
        bool wasRunning = IsMicrophoneRunning;
        IsMicrophoneRunning = false;
        _micSpeaking = false;
        _voicedSpeechBytes = 0;
        _preSpeechRing.Clear();
        _preSpeechBytes = 0;
        _utteranceBuffer.SetLength(0);
        CurrentMicLevel = 0;
        return wasRunning;
    }

    public void StartSystemAudio() => StartSystemAudioCore(isRecovery: false, expectedEpoch: 0);

    private bool StartSystemAudioCore(bool isRecovery, long expectedEpoch)
    {
        string? errorToRaise = null;
        bool started = false;
        lock (_sysLock)
        {
            if (_disposed) return false;
            if (isRecovery)
            {
                if (!_sysDesiredRunning || _sysDesiredEpoch != expectedEpoch)
                    return false;
                StopSystemAudioInternal();
            }
            else
            {
                _sysDesiredRunning = true;
                _sysDesiredEpoch++;
                if (IsSystemAudioRunning) return true;
            }
            try
            {
                _sysResamplePos = 0;
                _sysPrevSample = 0;
                _systemAudioRing.Clear();
                _systemAudioRingBytes = 0;
                _loopbackCapture = new WasapiLoopbackCapture();
                _loopbackCapture.DataAvailable += OnSystemDataAvailable;
                _loopbackCapture.RecordingStopped += OnSystemRecordingStopped;
                _loopbackCapture.StartRecording();
                IsSystemAudioRunning = true;
                started = true;
            }
            catch (Exception ex)
            {
                errorToRaise = $"System audio loopback error: {ex.Message}";
                StopSystemAudioInternal();
            }
        }
        if (errorToRaise != null) AudioError?.Invoke(errorToRaise);
        return started;
    }

    public void StopSystemAudio()
    {
        lock (_sysLock)
        {
            _sysDesiredRunning = false;
            _sysDesiredEpoch++;
            StopSystemAudioInternal();
        }
    }

    private void StopSystemAudioInternal()
    {
        if (_loopbackCapture != null)
        {
            try
            {
                _loopbackCapture.DataAvailable -= OnSystemDataAvailable;
                _loopbackCapture.RecordingStopped -= OnSystemRecordingStopped;
                _loopbackCapture.StopRecording();
                _loopbackCapture.Dispose();
            }
            catch { }
            _loopbackCapture = null;
        }
        IsSystemAudioRunning = false;
        _systemAudioRing.Clear();
        _systemAudioRingBytes = 0;
        CurrentSystemAudioLevel = 0;
        _vad.ClearSystemAudio();
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || !Monitor.TryEnter(_micLock)) return;

        // Collect all external event dispatches and invoke strictly OUTSIDE _micLock (eliminates re-entrant deadlock risk!)
        double? emitLevel = null;
        bool emitSpeechStarted = false;
        long? emitSpeechEndedMs = null;
        (byte[] Bytes, double DurationSec, long SilenceMs)? emitUtterance = null;
        List<byte[]>? emitRealtimeChunks = null;
        string? emitError = null;

        try
        {
            if (_micCapture == null || !ReferenceEquals(sender, _micCapture) || _disposed) return;
            var (pcm24k, rms) = ResampleToPcm24kMono(
                e.Buffer, e.BytesRecorded, _micCapture.WaveFormat,
                _settings.EnableNoiseGate, ref _micResamplePos, ref _micPrevSample, ref _micMonoScratch);

            CurrentMicLevel = rms;
            emitLevel = rms;

            if (pcm24k.Length == 0) return;

            var now = DateTimeOffset.UtcNow;

            bool isSpeech = _vad.ProcessMicFrame(
                micRms: rms,
                isSystemAudioRunning: IsSystemAudioRunning,
                echoGateEnabled: _settings.EnableSpeakerEchoGate,
                configuredVadThreshold: _settings.VadEnergyThreshold,
                currentlySpeaking: _micSpeaking,
                fastLiveTaskMode: FastLiveTaskMode);
            bool isSttMode = _settings.VoiceEngine == VoiceEngineMode.TranscribeStt;

            if (isSpeech)
            {
                _lastVoiceDetectedAt = now;
                if (!_micSpeaking)
                {
                    _micSpeaking = true;
                    _speechStartedAt = now;
                    _utteranceBuffer.SetLength(0);
                    _voicedSpeechBytes = 0;
                    if (!isSttMode)
                        emitSpeechStarted = true;

                    while (_preSpeechRing.Count > 0)
                    {
                        var buffered = _preSpeechRing.Dequeue();
                        _preSpeechBytes -= buffered.Length;
                        if (isSttMode) _utteranceBuffer.Write(buffered, 0, buffered.Length);
                        else (emitRealtimeChunks ??= new List<byte[]>(8)).Add(buffered);
                    }
                }

                if (isSttMode)
                {
                    var previousVoicedBytes = _voicedSpeechBytes;
                    _voicedSpeechBytes += pcm24k.Length;
                    if (!HasEnoughVoicedAudio(previousVoicedBytes) && HasEnoughVoicedAudio(_voicedSpeechBytes))
                        emitSpeechStarted = true;
                    _utteranceBuffer.Write(pcm24k, 0, pcm24k.Length);
                    _lastVoicedByteOffset = (int)_utteranceBuffer.Length;
                    // Cap single utterance at 25 seconds so runaway noise can never stall or waste money
                    if ((now - _speechStartedAt).TotalSeconds >= 25.0)
                        emitUtterance = DequeueSttUtteranceLocked(now, out emitSpeechEndedMs);
                }
                else
                {
                    (emitRealtimeChunks ??= new List<byte[]>(2)).Add(pcm24k);
                }
            }
            else if (_micSpeaking)
            {
                if (isSttMode) _utteranceBuffer.Write(pcm24k, 0, pcm24k.Length);
                else (emitRealtimeChunks ??= new List<byte[]>(2)).Add(pcm24k);

                double silenceMs = (now - _lastVoiceDetectedAt).TotalMilliseconds;
                int endWindowMs = ComputeEffectiveVadSilenceEndMs(_settings.VadSilenceEndMs, isSttMode, FastLiveTaskMode);

                if (silenceMs >= endWindowMs)
                {
                    if (isSttMode)
                    {
                        emitUtterance = DequeueSttUtteranceLocked(now, out emitSpeechEndedMs);
                    }
                    else
                    {
                        _micSpeaking = false;
                        // Feed 600ms trailing silence (> 500ms server_vad max) so Realtime server_vad closes deterministically!
                        (emitRealtimeChunks ??= new List<byte[]>(2)).Add(RealtimeSilenceTailBytes);
                        emitSpeechEndedMs = (long)silenceMs;
                    }
                }
            }
            else
            {
                _preSpeechRing.Enqueue(pcm24k);
                _preSpeechBytes += pcm24k.Length;
                int limit = Math.Clamp(_settings.VadPreSpeechBufferMs, 100, 1000) * (TargetSampleRate * 2 / 1000);
                while (_preSpeechRing.TryPeek(out var head) && _preSpeechBytes - head.Length >= limit)
                    _preSpeechBytes -= _preSpeechRing.Dequeue().Length;
            }
        }
        catch (Exception ex)
        {
            emitError = $"Mic processing error: {ex.Message}";
        }
        finally
        {
            Monitor.Exit(_micLock);
        }

        // Dispatch all events cleanly OUTSIDE _micLock!
        if (emitLevel.HasValue) MicLevelChanged?.Invoke(emitLevel.Value);
        if (emitSpeechStarted) Task.Run(() => UserSpeechStarted?.Invoke());
        if (emitRealtimeChunks != null)
        {
            foreach (var chunk in emitRealtimeChunks)
                Pcm24kAudioChunkReady?.Invoke(chunk, AudioSourceKind.Microphone);
        }
        if (emitUtterance is { } utt)
        {
            if (emitSpeechEndedMs.HasValue) UserSpeechEnded?.Invoke(emitSpeechEndedMs.Value);
            UserUtteranceCaptured?.Invoke(utt.Bytes, utt.DurationSec, utt.SilenceMs);
        }
        else if (emitSpeechEndedMs.HasValue)
        {
            long sMs = emitSpeechEndedMs.Value;
            Task.Run(() => UserSpeechEnded?.Invoke(sMs));
        }
        if (emitError != null) AudioError?.Invoke(emitError);
    }

    private (byte[] Bytes, double DurationSec, long SilenceMs)? DequeueSttUtteranceLocked(DateTimeOffset now, out long? endedMs)
    {
        _micSpeaking = false;
        long silenceMs = (long)(now - _lastVoiceDetectedAt).TotalMilliseconds;
        bool hasSpeech = HasEnoughVoicedAudio(_voicedSpeechBytes);
        _voicedSpeechBytes = 0;
        // VAD already waited for the sentence boundary. Retain the end of the
        // utterance plus a short acoustic tail, without sending the full waiting period.
        if (hasSpeech)
            _utteranceBuffer.SetLength(GetSttPayloadLength((int)_utteranceBuffer.Length, _lastVoicedByteOffset));
        var bytes = hasSpeech ? _utteranceBuffer.ToArray() : [];
        _lastVoicedByteOffset = 0;
        _utteranceBuffer.SetLength(0);

        if (!hasSpeech)
        {
            endedMs = null;
            return null;
        }
        endedMs = silenceMs;
        return (bytes, bytes.Length / (TargetSampleRate * 2.0), silenceMs);
    }

    internal static int GetSttPayloadLength(int capturedBytes, int lastVoicedByteOffset)
    {
        const int tailBytes = TargetSampleRate * sizeof(short) * 200 / 1000;
        return lastVoicedByteOffset is > 0 && lastVoicedByteOffset < capturedBytes
            ? lastVoicedByteOffset + Math.Min(tailBytes, capturedBytes - lastVoicedByteOffset)
            : capturedBytes;
    }

    internal static bool HasEnoughVoicedAudio(int pcmBytes)
        => pcmBytes >= TargetSampleRate * sizeof(short) * 160 / 1000;

    private void OnSystemDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || !Monitor.TryEnter(_sysLock)) return;
        double? emitSysLevel = null;
        byte[]? emitSysChunk = null;
        try
        {
            if (_loopbackCapture == null || !ReferenceEquals(sender, _loopbackCapture) || _disposed) return;
            var (pcm24k, rms) = ResampleToPcm24kMono(
                e.Buffer, e.BytesRecorded, _loopbackCapture.WaveFormat,
                applyNoiseGate: false, ref _sysResamplePos, ref _sysPrevSample, ref _sysMonoScratch);

            CurrentSystemAudioLevel = rms;
            _vad.OnSystemAudioFrame(rms);
            emitSysLevel = rms;

            if (rms >= 0.01 && pcm24k.Length > 0)
            {
                _systemAudioRing.Enqueue(pcm24k);
                _systemAudioRingBytes += pcm24k.Length;
                while (_systemAudioRingBytes > MaxSystemAudioBufferBytes && _systemAudioRing.Count > 0)
                {
                    var old = _systemAudioRing.Dequeue();
                    _systemAudioRingBytes -= old.Length;
                }
                emitSysChunk = pcm24k;
            }
        }
        catch { }
        finally { Monitor.Exit(_sysLock); }

        if (emitSysLevel.HasValue) SystemAudioLevelChanged?.Invoke(emitSysLevel.Value);
        if (emitSysChunk != null) Pcm24kAudioChunkReady?.Invoke(emitSysChunk, AudioSourceKind.SystemLoopback);
    }

    private void OnMicRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool shouldRecover;
        lock (_micLock)
        {
            if (!ReferenceEquals(sender, _micCapture)) return;
            IsMicrophoneRunning = false;
            _micSpeaking = false;
            shouldRecover = _micDesiredRunning && !_disposed;
        }
        if (e.Exception != null)
            AudioError?.Invoke($"Microphone disconnected/stopped: {e.Exception.Message}");

        if (shouldRecover)
        {
            MicrophoneRunningChanged?.Invoke(false);
            ScheduleMicRecovery(immediateRestart: false);
        }
    }

    private void ScheduleMicRecovery(bool immediateRestart)
    {
        if (Interlocked.CompareExchange(ref _micRecoveryActive, 1, 0) != 0)
            return;

        long capturedEpoch;
        lock (_micLock)
        {
            if (!_micDesiredRunning || _disposed)
            {
                Volatile.Write(ref _micRecoveryActive, 0);
                return;
            }
            capturedEpoch = _micDesiredEpoch;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                int[] delays = immediateRestart ? [350, 1200, 2500, 5000] : [1000, 2000, 4000, 8000];
                foreach (int delayMs in delays)
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (!_micDesiredRunning || _disposed) return;
                    if (!immediateRestart && IsMicrophoneRunning) return;

                    if (TryStartMicrophoneFromRecovery(capturedEpoch)) return;
                    if (!_micDesiredRunning || _disposed || Volatile.Read(ref _micDesiredEpoch) != capturedEpoch) return;
                    immediateRestart = false;
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _micRecoveryActive, 0);
            }
        });
    }

    private void OnSystemRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool shouldRecover;
        lock (_sysLock)
        {
            if (!ReferenceEquals(sender, _loopbackCapture)) return;
            IsSystemAudioRunning = false;
            shouldRecover = _sysDesiredRunning && !_disposed;
        }
        if (e.Exception != null)
            AudioError?.Invoke($"System audio stopped: {e.Exception.Message}");

        if (shouldRecover)
            ScheduleSystemRecovery(immediateRestart: false);
    }

    private void ScheduleSystemRecovery(bool immediateRestart)
    {
        if (Interlocked.CompareExchange(ref _sysRecoveryActive, 1, 0) != 0)
            return;

        long capturedEpoch;
        lock (_sysLock)
        {
            if (!_sysDesiredRunning || _disposed)
            {
                Volatile.Write(ref _sysRecoveryActive, 0);
                return;
            }
            capturedEpoch = _sysDesiredEpoch;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                int[] delays = immediateRestart ? [400, 1500, 3000] : [1000, 2000, 4000];
                foreach (int delayMs in delays)
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (!_sysDesiredRunning || _disposed) return;
                    if (!immediateRestart && IsSystemAudioRunning) return;

                    if (StartSystemAudioCore(isRecovery: true, expectedEpoch: capturedEpoch)) return;
                    if (!_sysDesiredRunning || _disposed || Volatile.Read(ref _sysDesiredEpoch) != capturedEpoch) return;
                    immediateRestart = false;
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _sysRecoveryActive, 0);
            }
        });
    }

    internal static (byte[] Pcm16Bytes, double Rms) ResampleToPcm24kMono(
        byte[] buffer, int bytesRecorded, WaveFormat fmt, bool applyNoiseGate,
        ref double resamplePos, ref float prevSample)
    {
        float[] scratch = Array.Empty<float>();
        return ResampleToPcm24kMono(buffer, bytesRecorded, fmt, applyNoiseGate, ref resamplePos, ref prevSample, ref scratch);
    }

    internal static (byte[] Pcm16Bytes, double Rms) ResampleToPcm24kMono(
        byte[] buffer, int bytesRecorded, WaveFormat fmt, bool applyNoiseGate,
        ref double resamplePos, ref float prevSample, ref float[] monoScratch)
    {
        int channels = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        int frameBytes = channels * bytesPerSample;
        if (frameBytes <= 0) return (Array.Empty<byte>(), 0.0);

        int frameCount = bytesRecorded / frameBytes;
        if (frameCount <= 0) return (Array.Empty<byte>(), 0.0);

        if (monoScratch.Length < frameCount)
            monoScratch = new float[frameCount];
        var mono = monoScratch;
        double sumSq = 0;

        var format = fmt is WaveFormatExtensible extended ? extended.ToStandardWaveFormat().Encoding : fmt.Encoding;
        bool isFloat = format == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4;
        if (!isFloat && (format != WaveFormatEncoding.Pcm || bytesPerSample is < 2 or > 4))
            return ([], 0);

        for (int i = 0; i < frameCount; i++)
        {
            float acc = 0;
            for (int c = 0; c < channels; c++)
            {
                int offset = i * frameBytes + c * bytesPerSample;
                float sample = isFloat ? BitConverter.ToSingle(buffer, offset) : bytesPerSample switch
                {
                    2 => BitConverter.ToInt16(buffer, offset) / 32768f,
                    3 => ((buffer[offset] << 8) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 24)) / 2147483648f,
                    _ => BitConverter.ToInt32(buffer, offset) / 2147483648f
                };
                acc += float.IsFinite(sample) ? sample : 0;
            }
            float value = acc / channels;
            sumSq += value * value;
            mono[i] = value;
        }

        double rms = Math.Sqrt(sumSq / frameCount);
        if (applyNoiseGate && rms < 0.0025)
            Array.Clear(mono, 0, frameCount);

        double ratio = (double)fmt.SampleRate / TargetSampleRate;
        int estOut = Math.Max(1, (int)Math.Ceiling((frameCount - resamplePos) / ratio) + 2);
        var pcm = new byte[estOut * 2];
        int outCount = 0;

        double pos = resamplePos;
        bool useBoxcarAntiAlias = ratio >= 1.5; // Anti-aliasing boxcar pre-filter for 48kHz->24kHz / 44.1kHz->24kHz decimation!
        int boxWidth = useBoxcarAntiAlias ? Math.Max(2, (int)Math.Round(ratio)) : 1;

        while (pos < frameCount)
        {
            int idx = (int)Math.Floor(pos);
            float sampleOut;
            if (useBoxcarAntiAlias)
            {
                int wStart = Math.Clamp(idx, 0, frameCount - 1);
                int wEnd = Math.Min(frameCount - 1, wStart + boxWidth - 1);
                float sum = 0f;
                int cnt = 0;
                for (int k = wStart; k <= wEnd; k++)
                {
                    sum += mono[k];
                    cnt++;
                }
                sampleOut = cnt > 0 ? sum / cnt : mono[wStart];
            }
            else
            {
                double frac = pos - idx;
                float s0 = idx <= 0 ? prevSample : mono[idx - 1];
                float s1 = mono[Math.Min(idx, frameCount - 1)];
                sampleOut = (float)(s0 + (s1 - s0) * frac);
            }

            short v = (short)Math.Clamp(sampleOut * 32767f, short.MinValue, short.MaxValue);
            int dst = outCount * 2;
            if (dst + 1 < pcm.Length)
            {
                pcm[dst] = (byte)(v & 0xFF);
                pcm[dst + 1] = (byte)((v >> 8) & 0xFF);
                outCount++;
            }
            pos += ratio;
        }

        resamplePos = pos - frameCount;
        prevSample = mono[frameCount - 1];

        if (outCount * 2 != pcm.Length)
            Array.Resize(ref pcm, outCount * 2);
        return (pcm, rms);
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            if (_deviceWatcherEnumerator != null && _deviceWatcherCallback != null)
                _deviceWatcherEnumerator.UnregisterEndpointNotificationCallback(_deviceWatcherCallback);
        }
        catch { }
        try { _deviceWatcherEnumerator?.Dispose(); } catch { }
        _deviceWatcherEnumerator = null;
        _deviceWatcherCallback = null;
        StopMicrophone();
        StopSystemAudio();
        _utteranceBuffer.Dispose();
    }
}
