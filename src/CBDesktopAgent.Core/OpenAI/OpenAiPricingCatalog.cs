using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.OpenAI;

public sealed record ModelRates(
    decimal InputPerMillionUsd,
    decimal CachedInputPerMillionUsd,
    decimal OutputPerMillionUsd,
    decimal AudioInputPerMillionUsd = 0m,
    decimal AudioCachedPerMillionUsd = 0m,
    decimal ImageInputPerMillionUsd = 0m);

/// <summary>
/// Verified 2026 OpenAI API pricing table (USD per 1,000,000 tokens, short context tier).
/// Sources verified from official OpenAI API pricing documentation (2026).
/// Note: Local cost estimation is for user budgeting only and is not a server-side OpenAI billing cap.
/// </summary>
public static class OpenAiPricingCatalog
{
    public const string PricingVerificationDate = "2026-12-26";
    public const decimal TranscribePerMinuteUsd = 0.0045m; // Verified 2026 OpenAI gpt-transcribe rate
    public const decimal MiniTranscribePerMinuteUsd = 0.0030m; // OpenAI gpt-4o-mini-transcribe rate
    public const decimal WhisperPerMinuteUsd = 0.0060m; // OpenAI whisper-1 fallback rate

    public static decimal EstimateTranscriptionCostUsd(double durationSeconds)
        => EstimateTranscriptionCostUsd(durationSeconds, null);

    public static decimal EstimateTranscriptionCostUsd(double durationSeconds, string? modelId)
    {
        if (durationSeconds <= 0) return 0m;
        decimal perMin = TranscribePerMinuteUsd;
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            if (modelId.Contains("mini-transcribe", StringComparison.OrdinalIgnoreCase))
                perMin = MiniTranscribePerMinuteUsd;
            else if (modelId.Contains("whisper", StringComparison.OrdinalIgnoreCase))
                perMin = WhisperPerMinuteUsd;
        }
        return Math.Round((decimal)(durationSeconds / 60.0) * perMin, 6, MidpointRounding.AwayFromZero);
    }

    private static readonly Dictionary<string, ModelRates> Rates = new(StringComparer.OrdinalIgnoreCase)
    {
        // GPT-Realtime-2.1 Mini (audio output intentionally disabled -> $0 audio output)
        ["gpt-realtime-2.1-mini"] = new ModelRates(
            InputPerMillionUsd: 0.60m,
            CachedInputPerMillionUsd: 0.06m,
            OutputPerMillionUsd: 2.40m,
            AudioInputPerMillionUsd: 10.00m,
            AudioCachedPerMillionUsd: 0.30m,
            ImageInputPerMillionUsd: 0.80m),

        // GPT-6 Luna (also powers /v1/decisions)
        ["gpt-6-luna"] = new ModelRates(
            InputPerMillionUsd: 0.10m,
            CachedInputPerMillionUsd: 0.01m,
            OutputPerMillionUsd: 0.50m,
            ImageInputPerMillionUsd: 0.10m),

        // GPT-6.1 Terra (advanced Computer Use & visual problem solver)
        ["gpt-6.1-terra"] = new ModelRates(
            InputPerMillionUsd: 1.00m,
            CachedInputPerMillionUsd: 0.05m,
            OutputPerMillionUsd: 5.00m,
            ImageInputPerMillionUsd: 1.00m),
    };

    public static ModelRates GetRates(string modelId)
    {
        if (Rates.TryGetValue(modelId, out var exact))
            return exact;
        if (modelId.Contains("terra", StringComparison.OrdinalIgnoreCase))
            return Rates["gpt-6.1-terra"];
        if (modelId.Contains("realtime", StringComparison.OrdinalIgnoreCase))
            return Rates["gpt-realtime-2.1-mini"];
        return Rates["gpt-6-luna"];
    }

    public static decimal EstimateCostUsd(UsageRecord usage)
    {
        var r = GetRates(usage.ModelId);
        long totalIn = Math.Max(0, usage.InputTokens);
        long cachedIn = Math.Clamp(usage.CachedInputTokens, 0, totalIn);
        long uncachedInput = totalIn - cachedIn;

        long totalAudio = Math.Max(0, usage.AudioInputTokens);
        long cachedAudio = Math.Clamp(usage.AudioCachedTokens, 0, totalAudio);
        long uncachedAudio = totalAudio - cachedAudio;

        long outTokens = Math.Max(0, usage.OutputTokens);
        long imgTokens = Math.Max(0, usage.ImageInputTokens);

        // Reasoning tokens are billed as output tokens per OpenAI spec
        decimal cost =
            (uncachedInput * r.InputPerMillionUsd / 1_000_000m) +
            (cachedIn * r.CachedInputPerMillionUsd / 1_000_000m) +
            (outTokens * r.OutputPerMillionUsd / 1_000_000m) +
            (uncachedAudio * r.AudioInputPerMillionUsd / 1_000_000m) +
            (cachedAudio * r.AudioCachedPerMillionUsd / 1_000_000m) +
            (imgTokens * r.ImageInputPerMillionUsd / 1_000_000m);

        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }
}
