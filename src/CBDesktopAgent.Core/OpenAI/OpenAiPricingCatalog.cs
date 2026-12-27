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

    public static decimal EstimateTranscriptionCostUsd(double durationSeconds)
    {
        if (durationSeconds <= 0) return 0m;
        return Math.Round((decimal)(durationSeconds / 60.0) * TranscribePerMinuteUsd, 6, MidpointRounding.AwayFromZero);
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
        long uncachedInput = Math.Max(0, usage.InputTokens - usage.CachedInputTokens);
        long uncachedAudio = Math.Max(0, usage.AudioInputTokens - usage.AudioCachedTokens);

        // Reasoning tokens are billed as output tokens per OpenAI spec
        decimal cost =
            (uncachedInput * r.InputPerMillionUsd / 1_000_000m) +
            (usage.CachedInputTokens * r.CachedInputPerMillionUsd / 1_000_000m) +
            (usage.OutputTokens * r.OutputPerMillionUsd / 1_000_000m) +
            (uncachedAudio * r.AudioInputPerMillionUsd / 1_000_000m) +
            (usage.AudioCachedTokens * r.AudioCachedPerMillionUsd / 1_000_000m) +
            (usage.ImageInputTokens * r.ImageInputPerMillionUsd / 1_000_000m);

        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }
}
