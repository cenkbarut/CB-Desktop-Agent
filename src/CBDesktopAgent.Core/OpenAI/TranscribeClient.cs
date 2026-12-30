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
    string? ErrorMessage = null,
    long UsageRecordId = 0);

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
    private string? _sessionFallbackModelKey;
    private string? _sessionFallbackModelId;

    // Language-neutral global app/brand hints (NEVER biases non-Turkish speech toward Turkish words when language == "auto"!)
    private const string NeutralDomainPromptHint =
        "Desktop commands & apps: Chrome, Brave, Edge, Firefox, YouTube, ChatGPT, Gmail, WhatsApp, Telegram, Steam, Minecraft, Chess.com, Lichess, VS Code, Notepad.";

    private static string GetLanguageMatchedPromptHint(string? langCode)
    {
        var code = (langCode ?? "auto").Trim().ToLowerInvariant();
        if (code.Length > 2 && code.Contains('-')) code = code[..2];
        return code switch
        {
            "tr" => NeutralDomainPromptHint + " Komutlar: tam ekran, yeni sekme, geri gel, aşağı in, yukarı çık, kendini kapat, onaylıyorum, dur, durdur, iptal, kapat, aç, tıkla, sesi yükselt, sesi kıs.",
            "en" => NeutralDomainPromptHint + " Commands: full screen, new tab, go back, scroll down, scroll up, close yourself, confirm, stop, cancel, close, open, click, volume up, volume down.",
            "de" => NeutralDomainPromptHint + " Befehle: Vollbild, neuer Tab, zurück, runterscrollen, hochscrollen, bestätigen, stopp, abbrechen, schließen, öffnen, lauter, leiser.",
            "fr" => NeutralDomainPromptHint + " Commandes : plein écran, nouvel onglet, retour, défiler, confirmer, arrêter, annuler, fermer, ouvrir, volume.",
            "es" => NeutralDomainPromptHint + " Comandos: pantalla completa, nueva pestaña, atrás, bajar, subir, confirmar, detener, cancelar, cerrar, abrir, volumen.",
            "it" => NeutralDomainPromptHint + " Comandi: schermo intero, nuova scheda, indietro, scorri, conferma, stop, annulla, chiudi, apri, volume.",
            "pt" => NeutralDomainPromptHint + " Comandos: tela cheia, nova aba, voltar, rolar, confirmar, parar, cancelar, fechar, abrir, volume.",
            "ru" => NeutralDomainPromptHint + " Команды: полный экран, новая вкладка, назад, прокрутить, подтвердить, стоп, отмена, закрыть, открыть, громкость.",
            "hy" => NeutralDomainPromptHint + " Հրամաններ՝ նոր ներդիր, հետ, իջեցնել, հաստատել, կանգ, փակել, բացել, ձայն։",
            "ar" => NeutralDomainPromptHint + " أوامر: تبويب جديد، رجوع، تمرير، تأكيد، توقف، إلغاء، إغلاق، فتح، الصوت.",
            "zh" => NeutralDomainPromptHint + " 命令：全屏、新标签页、后退、向下滚动、向上滚动、确认、停止、取消、关闭、打开、音量。",
            "ja" => NeutralDomainPromptHint + " コマンド：全画面、新しいタブ、戻る、スクロール、確認、停止、キャンセル、閉じる、開く、音量。",
            _ => NeutralDomainPromptHint
        };
    }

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
        decimal estCost = OpenAiPricingCatalog.EstimateTranscriptionCostUsd(durationSec, _settings.TranscribeModelId);

        using var reservation = _budget.TryReserve(estCost, out var budgetErr);
        if (reservation == null)
            return new TranscriptionResult(false, "", durationSec, 0, 0, budgetErr);

        var sw = Stopwatch.StartNew();

        byte[] wavBytes = BuildWav24kMono16(pcm24kMonoBytes);
        string effectiveLang = !string.IsNullOrWhiteSpace(languageOverride) ? languageOverride : _settings.AiCommandLanguage;
        string combinedPrompt = BuildEffectivePrompt(dynamicContextHints, effectiveLang);

        // Session fallback cache: if primary model returned 400/404 earlier in this session, skip repeating the failed round-trip!
        string modelKey = $"{_settings.OpenAiBaseUrl}|{_settings.TranscribeModelId}";
        string initialModel = string.Equals(_sessionFallbackModelKey, modelKey, StringComparison.OrdinalIgnoreCase) &&
                              !string.IsNullOrWhiteSpace(_sessionFallbackModelId)
            ? _sessionFallbackModelId!
            : _settings.TranscribeModelId;

        var primary = await SendTranscribeRequestAsync(apiKey, initialModel, wavBytes, durationSec, languageOverride, combinedPrompt, ct).ConfigureAwait(false);
        if (!primary.Success && primary.HttpCode is 400 or 404 &&
            !initialModel.Equals("gpt-4o-mini-transcribe", StringComparison.OrdinalIgnoreCase))
        {
            primary = await SendTranscribeRequestAsync(apiKey, "gpt-4o-mini-transcribe", wavBytes, durationSec, languageOverride, combinedPrompt, ct).ConfigureAwait(false);
            if (primary.Success)
            {
                _sessionFallbackModelKey = modelKey;
                _sessionFallbackModelId = "gpt-4o-mini-transcribe";
            }
        }

        sw.Stop();
        if (!primary.Success)
            return new TranscriptionResult(false, "", durationSec, sw.ElapsedMilliseconds, 0, primary.Error);

        decimal actualCost = OpenAiPricingCatalog.EstimateTranscriptionCostUsd(durationSec, primary.ModelUsed);
        var recorded = _budget.RecordUsage(new UsageRecord
        {
            ModelId = primary.ModelUsed,
            Endpoint = "/v1/audio/transcriptions",
            TaskId = taskId,
            AudioInputTokens = (long)Math.Ceiling(durationSec * 16.0), // approx telemetry count
            EstimatedCostUsd = actualCost,
            LatencyMs = sw.ElapsedMilliseconds
        });

        return new TranscriptionResult(true, primary.Text, durationSec, sw.ElapsedMilliseconds, actualCost, null, recorded.Id);
    }

    public static string BuildEffectivePrompt(string? dynamicContextHints, string? languageCode = "auto")
    {
        string baseHint = GetLanguageMatchedPromptHint(languageCode);
        if (string.IsNullOrWhiteSpace(dynamicContextHints))
            return baseHint;
        var safeHints = DpapiSecretStore.RedactSecrets(dynamicContextHints.Trim());
        var merged = $"{baseHint} Visible UI: {safeHints}";
        return merged.Length <= 580 ? merged : merged[..580];
    }

    private async Task<(bool Success, string Text, string ModelUsed, int HttpCode, string? Error)> SendTranscribeRequestAsync(
        string apiKey, string modelId, byte[] wavBytes, double durationSec, string? languageOverride, string promptHint, CancellationToken ct)
    {
        const int maxAttempts = 2;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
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

                string primaryLanguage = lang.Trim().Split('-', '_')[0].ToLowerInvariant();
                if (primaryLanguage.Length == 2 && primaryLanguage.All(char.IsAsciiLetter))
                    form.Add(new StringContent(primaryLanguage), "language");

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{_settings.OpenAiBaseUrl.TrimEnd('/')}/audio/transcriptions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                req.Content = form;

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await _http.SendAsync(req, deadline.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode)
                {
                    if ((statusCode == 429 || statusCode >= 500) && attempt + 1 < maxAttempts)
                    {
                        var retryAfter = resp.Headers.RetryAfter;
                        var delay = retryAfter?.Delta ??
                            (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromMilliseconds(350));
                        if (delay <= TimeSpan.FromSeconds(5))
                        {
                            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                    return (false, "", modelId, statusCode, $"STT HTTP {statusCode}: {DpapiSecretStore.RedactSecrets(body)}");
                }

                var node = JsonNode.Parse(body);
                string text = node?["text"]?.GetValue<string>()?.Trim() ?? string.Empty;
                return (true, text, modelId, 200, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (false, "", modelId, 0, "Transcription canceled.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt + 1 < maxAttempts)
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }
                return (false, "", modelId, 0, Localization.LocalizationService.GetForLanguage(_settings.UiLanguage, "msg_net_timeout"));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (attempt + 1 < maxAttempts)
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }
                return (false, "", modelId, 0, DpapiSecretStore.RedactSecrets(ex.Message));
            }
            catch (Exception ex)
            {
                return (false, "", modelId, 0, DpapiSecretStore.RedactSecrets(ex.Message));
            }
        }
        return (false, "", modelId, 0, "STT request failed.");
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
