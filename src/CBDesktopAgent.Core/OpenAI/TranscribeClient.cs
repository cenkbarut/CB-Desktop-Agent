using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Core.OpenAI;

public sealed record TranscriptionResult(
    bool Success,
    string Text,
    double AudioDurationSeconds,
    long LatencyMs,
    decimal EstimatedCostUsd,
    string? ErrorMessage = null);

/// <summary>
/// Ultra-fast, high-accuracy multilingual Speech-to-Text client powered by OpenAI gpt-transcribe ($0.0045/min).
/// - Supports all 12 priority languages (tr, en, de, fr, es, it, pt, ru, hy, ar, zh, ja) + automatic detection.
/// - Zero disk I/O: packages 24 kHz mono PCM16 directly into an in-memory WAV stream.
/// - Never hallucinates tool calls from audio; returns exact user transcript cleanly.
/// </summary>
public sealed class TranscribeClient
{
    private readonly HttpClient _http;
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly CostBudgetTracker _budget;

    private const string DomainPromptHint =
        "Windows bilgisayar komutları: Chrome, Brave, YouTube, Kanal D, Chess.com, Human Benchmark, Aim Trainer, " +
        "Sequence Memory, Reaction Time, Typing Test, Click Speed, Color Match, Save score, Try again, Start, " +
        "New Game, Restart, Play, Pause, Tam ekran, yeni sekme, geri gel, aşağı in, imleci çek, kendini kapat, " +
        "onaylıyorum, dur, durdur, yeterli, iptal, kapat, aç, tıkla, sesi yükselt, sesi kıs, silme, hafıza.";

    public TranscribeClient(HttpClient http, AppSettings settings, DpapiSecretStore secrets, CostBudgetTracker budget)
    {
        _http = http;
        _settings = settings;
        _secrets = secrets;
        _budget = budget;
    }

    public async Task<TranscriptionResult> TranscribePcm24kAsync(
        byte[] pcm24kMonoBytes,
        string taskId = "voice-stt",
        string? languageOverride = null,
        string? dynamicContextHints = null,
        CancellationToken ct = default)
    {
        if (pcm24kMonoBytes == null || pcm24kMonoBytes.Length < 4800) // < 100ms
            return new TranscriptionResult(false, "", 0, 0, 0, "Audio clip too short.");

        var apiKey = _secrets.LoadApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new TranscriptionResult(false, "", 0, 0, 0, "OpenAI API key is not configured.");

        double durationSec = pcm24kMonoBytes.Length / (24000.0 * 2.0);
        decimal estCost = OpenAiPricingCatalog.EstimateTranscriptionCostUsd(durationSec);

        using var reservation = _budget.TryReserve(estCost, out var budgetErr);
        if (reservation == null)
            return new TranscriptionResult(false, "", durationSec, 0, 0, budgetErr);

        var sw = Stopwatch.StartNew();

        byte[] wavBytes = BuildWav24kMono16(pcm24kMonoBytes);
        string combinedPrompt = BuildEffectivePrompt(dynamicContextHints);

        // Try primary gpt-transcribe; transparently fallback to gpt-4o-mini-transcribe if an account hasn't enabled gpt-transcribe yet
        var primary = await SendTranscribeRequestAsync(apiKey, _settings.TranscribeModelId, wavBytes, durationSec, languageOverride, combinedPrompt, ct).ConfigureAwait(false);
        if (!primary.Success && primary.HttpCode is 400 or 404 &&
            !_settings.TranscribeModelId.Equals("gpt-4o-mini-transcribe", StringComparison.OrdinalIgnoreCase))
        {
            primary = await SendTranscribeRequestAsync(apiKey, "gpt-4o-mini-transcribe", wavBytes, durationSec, languageOverride, combinedPrompt, ct).ConfigureAwait(false);
        }

        sw.Stop();
        if (!primary.Success)
            return new TranscriptionResult(false, "", durationSec, sw.ElapsedMilliseconds, 0, primary.Error);

        _budget.RecordUsage(new UsageRecord
        {
            ModelId = primary.ModelUsed,
            Endpoint = "/v1/audio/transcriptions",
            TaskId = taskId,
            AudioInputTokens = (long)Math.Ceiling(durationSec * 16.0), // approx telemetry count
            EstimatedCostUsd = estCost,
            LatencyMs = sw.ElapsedMilliseconds
        });

        return new TranscriptionResult(true, primary.Text, durationSec, sw.ElapsedMilliseconds, estCost);
    }

    public static string BuildEffectivePrompt(string? dynamicContextHints)
    {
        if (string.IsNullOrWhiteSpace(dynamicContextHints))
            return DomainPromptHint;
        var merged = $"{DomainPromptHint} Ekrandaki/hafızadaki isimler: {dynamicContextHints.Trim()}";
        return merged.Length <= 580 ? merged : merged[..580];
    }

    private async Task<(bool Success, string Text, string ModelUsed, int HttpCode, string? Error)> SendTranscribeRequestAsync(
        string apiKey, string modelId, byte[] wavBytes, double durationSec, string? languageOverride, string promptHint, CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wavBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "speech.wav");
            form.Add(new StringContent(modelId), "model");
            form.Add(new StringContent("json"), "response_format");
            form.Add(new StringContent(promptHint), "prompt");

            string lang = !string.IsNullOrWhiteSpace(languageOverride)
                ? languageOverride
                : (_settings.AiCommandLanguage != "auto" ? _settings.AiCommandLanguage : string.Empty);

            if (!string.IsNullOrWhiteSpace(lang))
                form.Add(new StringContent(lang), "language");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_settings.OpenAiBaseUrl.TrimEnd('/')}/audio/transcriptions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = form;

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, "", modelId, (int)resp.StatusCode, $"STT HTTP {(int)resp.StatusCode}: {DpapiSecretStore.RedactSecrets(body)}");

            var node = JsonNode.Parse(body);
            string text = node?["text"]?.GetValue<string>()?.Trim() ?? string.Empty;
            return (true, text, modelId, 200, null);
        }
        catch (Exception ex)
        {
            return (false, "", modelId, 0, DpapiSecretStore.RedactSecrets(ex.Message));
        }
    }

    public static byte[] BuildWav24kMono16(byte[] pcmBytes)
    {
        const int sampleRate = 24000;
        const short channels = 1;
        const short bitsPerSample = 16;
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int dataSize = pcmBytes.Length;

        var wav = new byte[44 + dataSize];
        using var ms = new MemoryStream(wav);
        using var bw = new BinaryWriter(ms, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        bw.Write(pcmBytes);
        return wav;
    }
}
