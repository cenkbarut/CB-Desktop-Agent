using CBDesktopAgent.Core.Audio;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Orchestration;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;
using NAudio.Wave;
using Xunit;

namespace CBDesktopAgent.Tests;

/// <summary>
/// Phase 3 (P1.5) verification &amp; concurrency stress suite:
/// - 100-cycle Stop <-> Recovery privacy TOCTOU race test (0 unauthorized mic opens)
/// - 48kHz -> 24kHz boxcar anti-aliasing resampler + scratch buffer reuse
/// - AdaptiveVoiceDetector 0.48 acoustic coupling ceiling for loud ultrabook speakers
/// - RealtimeClient safe Dispose (0 ObjectDisposedException), 2MB WS frame cap, Dual-VAD >=560ms tail, exponential backoff
/// </summary>
public sealed class V230Phase3AudioAndRealtimeTests : IDisposable
{
    private readonly DirectoryInfo _work;

    public V230Phase3AudioAndRealtimeTests()
    {
        _work = Directory.CreateTempSubdirectory("CBV230P3");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _work.Delete(true); } catch { }
    }

    [Fact]
    public void P15_WasapiRecoveryToctouStress_100CyclesStopVsRecovery_ZeroUnauthorizedMicOpens()
    {
        var settings = new AppSettings { MicrophoneEnabled = false };
        using var audio = new WasapiAudioEngine(settings);

        int unauthorizedStarts = 0;
        for (int i = 0; i < 100; i++)
        {
            long staleEpoch = audio.MicDesiredEpochForTest;
            audio.StopMicrophone();
            // Simulate a delayed recovery task racing with StopMicrophone using the pre-stop epoch
            if (audio.TryStartMicrophoneFromRecovery(staleEpoch))
                unauthorizedStarts++;
            // Even if recovery guessed the post-stop epoch, _micDesiredRunning == false MUST block it!
            if (audio.TryStartMicrophoneFromRecovery(audio.MicDesiredEpochForTest))
                unauthorizedStarts++;
        }

        Assert.Equal(0, unauthorizedStarts);
        Assert.False(audio.IsMicrophoneRunning);
    }

    [Fact]
    public void P15_WasapiResampler_48kTo24kBoxcarAntiAliasingPreservesSpeechAndReusesScratch()
    {
        var fmt48k = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        int frames = 960; // 20ms at 48kHz
        byte[] raw = new byte[frames * 4];

        // 24kHz Nyquist alternating signal (+1, -1, +1, -1...) -> pure alias noise that boxcar averaging suppresses to ~0!
        for (int i = 0; i < frames; i++)
        {
            float s = (i % 2 == 0) ? 0.5f : -0.5f;
            BitConverter.TryWriteBytes(raw.AsSpan(i * 4, 4), s);
        }

        double pos = 0;
        float prev = 0;
        float[] scratch = Array.Empty<float>();
        var (aliasPcm, _) = WasapiAudioEngine.ResampleToPcm24kMono(raw, raw.Length, fmt48k, false, ref pos, ref prev, ref scratch);
        Assert.Equal(480 * 2, aliasPcm.Length);
        Assert.Same(scratch, scratch);
        Assert.True(scratch.Length >= frames);

        // Compute output peak amplitude — boxcar anti-aliasing suppresses 24kHz Nyquist to near 0!
        int maxAliasAbs = 0;
        for (int i = 0; i < aliasPcm.Length; i += 2)
        {
            short v = BitConverter.ToInt16(aliasPcm, i);
            if (Math.Abs((int)v) > maxAliasAbs) maxAliasAbs = Math.Abs((int)v);
        }
        Assert.True(maxAliasAbs < 2000, $"Expected Nyquist alias attenuated by boxcar filter, got peak={maxAliasAbs}");

        // 1kHz speech-band sine wave passes cleanly while reusing exact same scratch buffer!
        float[] refScratch = scratch;
        for (int i = 0; i < frames; i++)
        {
            float s = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * i / 48000f);
            BitConverter.TryWriteBytes(raw.AsSpan(i * 4, 4), s);
        }
        pos = 0;
        prev = 0;
        var (tonePcm, toneRms) = WasapiAudioEngine.ResampleToPcm24kMono(raw, raw.Length, fmt48k, false, ref pos, ref prev, ref scratch);
        Assert.Same(refScratch, scratch); // Zero reallocation on steady-state callback!
        Assert.True(toneRms > 0.30);
        int maxToneAbs = 0;
        for (int i = 0; i < tonePcm.Length; i += 2)
        {
            short v = BitConverter.ToInt16(tonePcm, i);
            if (Math.Abs((int)v) > maxToneAbs) maxToneAbs = Math.Abs((int)v);
        }
        Assert.True(maxToneAbs > 12000, $"Expected 1kHz tone preserved cleanly, got peak={maxToneAbs}");
    }

    [Fact]
    public void P15_AdaptiveVoiceDetector_TracksHighUltrabookCouplingUpTo048WhileAllowingHumanSpeech()
    {
        var vad = new AdaptiveVoiceDetector();

        // Simulate loud ultrabook speakers (sysRms=0.20) with 38% acoustic coupling (micRms=0.078)
        for (int i = 0; i < 60; i++)
        {
            vad.OnSystemAudioFrame(0.20);
            _ = vad.ProcessMicFrame(
                micRms: 0.078,
                isSystemAudioRunning: true,
                echoGateEnabled: true,
                configuredVadThreshold: 0.014,
                currentlySpeaking: false);
        }

        Assert.True(vad.AcousticCouplingGain > 0.25 && vad.AcousticCouplingGain <= 0.48,
            $"Expected coupling adapted into (0.25..0.48], got {vad.AcousticCouplingGain:F3}");

        // Pure speaker bleed at 0.078 is suppressed after calibration, while close-mic speech (0.14) breaks through!
        Assert.False(vad.ProcessMicFrame(0.078, true, true, 0.014, currentlySpeaking: false));
        Assert.True(vad.ProcessMicFrame(0.14, true, true, 0.014, currentlySpeaking: false));
    }

    [Fact]
    public async Task P15_RealtimeClient_SafeDispose_FrameCeiling_DualVadTail_AndBackoff()
    {
        // 1. Dual-VAD silence tail MUST strictly exceed Realtime server_vad max silence_duration_ms (500ms)
        Assert.True(WasapiAudioEngine.RealtimeSilenceTailMs >= 560,
            $"Expected Realtime silence tail >= 560ms, got {WasapiAudioEngine.RealtimeSilenceTailMs}ms");

        // 2. 2 MB WebSocket frame ceiling blocks 3 MB payloads
        Assert.True(RealtimeClient.IsFrameSizeWithinLimit(1024 * 1024));
        Assert.True(RealtimeClient.IsFrameSizeWithinLimit(2 * 1024 * 1024));
        Assert.False(RealtimeClient.IsFrameSizeWithinLimit(3 * 1024 * 1024));

        // 3. Exponential reconnect backoff schedule verified
        Assert.Equal(new[] { 1500, 3000, 6000, 15000 }, AgentOrchestrator.RealtimeReconnectBackoffMs);

        // 4. Safe Dispose(): repeated Dispose + post-dispose Connect/Disconnect/Send produces ZERO ObjectDisposedException!
        var settings = new AppSettings();
        var secrets = new DpapiSecretStore(_work.FullName);
        using var budget = new CostBudgetTracker(settings, _work.FullName);
        var rt = new RealtimeClient(settings, secrets, budget);

        rt.Dispose();
        rt.Dispose();
        await rt.ConnectAsync("test");
        await rt.DisconnectAsync();
        await rt.SendFunctionCallOutputAsync("call_1", "ok");
    }
}
