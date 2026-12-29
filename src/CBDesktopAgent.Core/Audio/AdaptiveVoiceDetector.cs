namespace CBDesktopAgent.Core.Audio;

/// <summary>
/// Hardware-agnostic, self-calibrating Voice Activity & Acoustic Coupling Detector.
/// Automatically adapts between:
/// - Headsets / earphones (zero speaker bleed -> coupling stays ~0, ultra-sensitive even during loud videos)
/// - Laptop built-in speakers + mic (e.g. Huawei / Ultrabooks -> measures real physical speaker-to-mic bleed ratio
///   and tracks just above actual bleed while always letting human speech break through)
/// - External desk speakers and variable room noise
/// - Hot-switching devices mid-session (fast downward coupling decay < 0.5s).
/// </summary>
public sealed class AdaptiveVoiceDetector
{
    private double _ambientNoiseFloor = 0.0025;
    private readonly object _systemLock = new();
    private double _sysEnvelope;
    private long _lastSystemFrameTick;
    private double _acousticCouplingGain; // Starts at 0.0 (assumes zero bleed until physically measured on mic!)

    public double AmbientNoiseFloor => _ambientNoiseFloor;
    public double SystemAudioEnvelope
    {
        get
        {
            lock (_systemLock)
            {
                double elapsed = Math.Max(0, Environment.TickCount64 - _lastSystemFrameTick - 180);
                return _sysEnvelope * Math.Exp(-elapsed / 150d);
            }
        }
    }
    public double AcousticCouplingGain => _acousticCouplingGain;
    public double LastTriggerThreshold { get; private set; } = 0.0072;

    public void Reset()
    {
        _ambientNoiseFloor = 0.0025;
        ClearSystemAudio();
        _acousticCouplingGain = 0.0;
        LastTriggerThreshold = 0.0072;
    }

    public void OnSystemAudioFrame(double sysRms)
    {
        lock (_systemLock)
        {
            double prior = SystemAudioEnvelope;
            _lastSystemFrameTick = Environment.TickCount64;
            double weight = sysRms > prior ? 0.65 : 0.14;
            _sysEnvelope = prior * (1 - weight) + sysRms * weight;
            if (_sysEnvelope < 0.001)
                _sysEnvelope = 0.0;
        }
    }

    public void ClearSystemAudio()
    {
        lock (_systemLock)
        {
            _sysEnvelope = 0;
            _lastSystemFrameTick = 0;
        }
    }

    /// <summary>
    /// Evaluates a single ~20ms microphone frame and returns whether user speech is present.
    /// Uses hysteresis (lower hold threshold once speaking) so trailing syllables are never clipped.
    /// </summary>
    public bool ProcessMicFrame(
        double micRms,
        bool isSystemAudioRunning,
        bool echoGateEnabled,
        double configuredVadThreshold,
        bool currentlySpeaking,
        bool fastLiveTaskMode = false)
    {
        double baseMin = Math.Clamp(configuredVadThreshold * 0.48, 0.005, 0.028);
        double activeSysEnv = isSystemAudioRunning ? SystemAudioEnvelope : 0.0;

        // 1. Update room ambient floor only when system audio is quiet (so speaker bleed never pollutes room floor)
        if (activeSysEnv < 0.015)
        {
            if (micRms < _ambientNoiseFloor)
                _ambientNoiseFloor = _ambientNoiseFloor * 0.90 + micRms * 0.10;
            else if (!currentlySpeaking && micRms < Math.Max(baseMin * 1.6, _ambientNoiseFloor * 2.2))
                _ambientNoiseFloor = _ambientNoiseFloor * 0.985 + micRms * 0.015;
            _ambientNoiseFloor = Math.Clamp(_ambientNoiseFloor, 0.001, 0.018);
        }

        // 2. Measure REAL physical speaker-to-mic acoustic bleed ratio when system audio is actively playing
        if (echoGateEnabled && activeSysEnv >= 0.020)
        {
            double excessMic = Math.Max(0.0, micRms - _ambientNoiseFloor);
            double instantGain = excessMic / activeSysEnv;

            if (instantGain < _acousticCouplingGain)
            {
                // Smooth downward adaptation: switching from laptop speakers to headset drops coupling rapidly (<0.5s)!
                _acousticCouplingGain = _acousticCouplingGain * 0.86 + instantGain * 0.14;
            }
            else if (instantGain <= 0.52)
            {
                // Gentle upward adaptation across full ultrabook speaker-to-mic coupling range (up to 0.48 cap)
                // while rejecting close-mic human speech spikes so real voice always breaks through!
                double expectedBleedNow = _acousticCouplingGain * activeSysEnv + _ambientNoiseFloor;
                bool looksLikeSpeechSpike = currentlySpeaking && micRms > Math.Max(baseMin * 2.0, expectedBleedNow * 1.85);
                if (!looksLikeSpeechSpike)
                    _acousticCouplingGain = _acousticCouplingGain * 0.92 + instantGain * 0.08;
            }

            _acousticCouplingGain = Math.Clamp(_acousticCouplingGain, 0.0, 0.48);
        }
        else if (!isSystemAudioRunning)
        {
            // Decay coupling gently when system audio monitor is off
            _acousticCouplingGain *= 0.95;
        }

        // 3. Compute adaptive trigger threshold:
        //    - Headset (coupling ~0.00): stays right at baseMin (~0.0072) even at 100% video volume!
        //    - Laptop speakers while idle watching loud video: tracks 1.45x bleed up to 0.085 (smooth attenuation) so loud speaker bleed doesn't wake agent!
        //    - Laptop speakers during active live task/game coaching (fastLiveTaskMode): capped at 0.036 so live coaching voice breaks through!
        double ambientTrigger = _ambientNoiseFloor * 2.15;
        double predictedBleed = (echoGateEnabled && isSystemAudioRunning) ? (_acousticCouplingGain * activeSysEnv) : 0.0;
        double echoCap = fastLiveTaskMode ? 0.036 : 0.085;
        double echoMult = fastLiveTaskMode ? 1.38 : 1.45;
        double echoTrigger = predictedBleed > 0.0025
            ? Math.Min(echoCap, predictedBleed * echoMult + _ambientNoiseFloor)
            : 0.0;

        double triggerThreshold = Math.Max(baseMin, Math.Max(ambientTrigger, echoTrigger));
        LastTriggerThreshold = triggerThreshold;

        // Hysteresis: once speech started, hold down to 72% of trigger so natural trailing syllables aren't clipped
        double effectiveThreshold = currentlySpeaking ? triggerThreshold * 0.72 : triggerThreshold;
        return micRms >= effectiveThreshold;
    }
}
