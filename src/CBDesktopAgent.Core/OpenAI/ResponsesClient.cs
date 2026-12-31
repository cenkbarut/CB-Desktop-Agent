using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Core.OpenAI;

public sealed record ToolCallOutputItem(string CallId, string Output, bool Native = false);

public sealed record TemporalCaptureRequest(
    int X,
    int Y,
    int W,
    int H,
    int DurationMs,
    int MaxFrames,
    int? ClickFirstX,
    int? ClickFirstY,
    List<(int X, int Y)>? ClickSequenceBeforeWatch = null);

public sealed class ResponsesTurnResult
{
    public bool Success { get; init; }
    public string ResponseId { get; init; } = string.Empty;
    public string AssistantText { get; init; } = string.Empty;
    public List<DesktopAction> PlannedActions { get; init; } = new();
    public List<string> ToolCallIds { get; init; } = new();
    public bool TaskCompleted { get; init; }
    public string? CompletionSummary { get; init; }
    public string? CompletionOutcome { get; init; }
    public HashSet<string> NativeIds { get; init; } = new();
    public bool RequestEscalationToTerra { get; init; }
    public string? EscalationReason { get; init; }
    public (int X, int Y, int W, int H)? RequestedCropRegion { get; init; }
    public bool RequestedCropShowGrid { get; init; }
    public TemporalCaptureRequest? RequestedTemporalCapture { get; init; }
    public List<(string Topic, string Content, string Keywords)> MemorySaves { get; init; } = new();
    public string? ProgressNote { get; init; }
    public UsageRecord? Usage { get; init; }
    public long FirstTokenMs { get; init; }
    public long TotalLatencyMs { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool TransportInterrupted { get; init; }
    public int HttpStatusCode { get; init; }
}

/// <summary>
/// Streaming OpenAI Responses API (/v1/responses) client for GPT-6 Luna (medium) and GPT-6.1 Terra (medium).
/// - Properly pairs function_call_output items for every prior call_id when chaining with previous_response_id!
/// - Enforces reasoning: { effort: "medium" } per product doctrine.
/// - Prompt-cache friendly static instructions + prompt_cache_key.
/// - Parses nested SSE error messages accurately (never masks real errors).
/// </summary>
public sealed class ResponsesClient
{
    private readonly HttpClient _http;
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly CostBudgetTracker _budget;
    private double _rollingChainedCacheRatio = 0.82;
    private long _lastObservedChainedInputTokens = 11_000;

    // Adaptive SSE Idle Watchdog: prevents indefinite hangs on half-open TCP sockets while allowing
    // valid deep reasoning turns (medium/high) enough headroom before the first output delta arrives.
    internal static int SseIdleTimeoutMs { get; set; } = 25_000;
    private const int StaticToolSchemaMaxActions = 16;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        Converters = { new RoundingNullableIntConverter() }
    };

    /// <summary>
    /// Safely rounds floating-point coordinates/timings (e.g. 953.5 or 500.0 emitted in low-reasoning Turbo mode)
    /// into int? instead of crashing with JsonException ("Invalid tool response.").
    /// </summary>
    private sealed class RoundingNullableIntConverter : System.Text.Json.Serialization.JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt32(out int i)) return i;
                if (reader.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
                    return (int)Math.Round(d);
            }
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                    return (int)Math.Round(d);
                // Gracefully extract leading number from LLM strings like "500ms", "120px", "+180" instead of failing the turn!
                var m = System.Text.RegularExpressions.Regex.Match(s, @"^[+-]?\d+(?:\.\d+)?");
                if (m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d2))
                    return (int)Math.Round(d2);
                return null;
            }
            throw new JsonException($"Invalid integer token: {reader.TokenType}");
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value.HasValue) writer.WriteNumberValue(value.Value);
            else writer.WriteNullValue();
        }
    }

    /// <summary>
    /// Creates a shared HTTP/2-capable, keep-alive, gzip/brotli-compressed HttpClient to eliminate cold TLS handshakes
    /// and minimize streaming latency on OpenAI API calls.
    /// </summary>
    public static HttpClient CreateOptimizedHttpClient(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(75)
        };
    }

    public ResponsesClient(HttpClient http, AppSettings settings, DpapiSecretStore secrets, CostBudgetTracker budget)
    {
        _http = http;
        _settings = settings;
        _secrets = secrets;
        _budget = budget;
    }

    public async Task<ResponsesTurnResult> RunTurnAsync(
        string modelId,
        string systemInstructions,
        string userContextMessage,
        ScreenSnapshot? screenshot,
        bool includeComputerTools,
        string taskId,
        string? previousResponseId,
        IReadOnlyList<ToolCallOutputItem>? priorToolOutputs,
        Action<string>? onTextDelta,
        CancellationToken ct,
        string? reasoningEffortOverride = null,
        int maxActionsPerTurn = 6,
        string? imageDetailOverride = null,
        string? responseLanguage = null,
        bool useChainEffortUpdate = false,
        string? previousChainEffort = null,
        string? chainRequestEffort = null)
    {
        var apiKey = _secrets.LoadApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ResponsesTurnResult { Success = false, ErrorMessage = "OpenAI API key is not configured." };

        decimal estimatedReserve = modelId.Contains("terra", StringComparison.OrdinalIgnoreCase) ? 0.015m : 0.002m;
        using var reservation = _budget.TryReserve(estimatedReserve, out var budgetErr);
        if (reservation == null)
            return new ResponsesTurnResult { Success = false, ErrorMessage = budgetErr };


        if (!_settings.ScreenTrackingEnabled) screenshot = null;
        bool tryNative = includeComputerTools && _settings.PreferNativeComputerTool &&
                         modelId.Contains("terra", StringComparison.OrdinalIgnoreCase);

        var result = await ExecuteStreamingRequestAsync(
            apiKey, modelId, systemInstructions, userContextMessage, screenshot,
            includeComputerTools, tryNative, taskId, previousResponseId, priorToolOutputs, onTextDelta, ct,
            reasoningEffortOverride, maxActionsPerTurn, imageDetailOverride, responseLanguage,
            useChainEffortUpdate, previousChainEffort, chainRequestEffort).ConfigureAwait(false);

        // Automatic fallback if native computer_use_preview tool is rejected
        if (!result.Success && includeComputerTools && tryNative && result.HttpStatusCode is 400 or 404 &&
            (result.ErrorMessage?.Contains("computer", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            result = await ExecuteStreamingRequestAsync(
                apiKey, modelId, systemInstructions, userContextMessage, screenshot,
                includeComputerTools, tryNativeComputerTool: false, taskId, previousResponseId, priorToolOutputs, onTextDelta, ct,
                reasoningEffortOverride, maxActionsPerTurn, imageDetailOverride, responseLanguage,
            useChainEffortUpdate, previousChainEffort, chainRequestEffort).ConfigureAwait(false);
        }

        return result;
    }

    internal static bool SupportsChainEffortUpdate(string modelId, string baseUrl)
        => modelId.StartsWith("gpt-6-", StringComparison.OrdinalIgnoreCase) &&
           string.Equals(baseUrl.TrimEnd('/'), "https://api.openai.com/v1", StringComparison.OrdinalIgnoreCase);

    internal static void AppendChainEffortUpdate(JsonArray input, string defaultEffort, string desiredEffort,
        string? previousEffort)
    {
        if (string.Equals(desiredEffort, previousEffort ?? defaultEffort, StringComparison.OrdinalIgnoreCase))
            return;
        input.Add(new JsonObject
        {
            ["type"] = "configuration_update",
            ["reasoning"] = new JsonObject { ["effort"] = desiredEffort }
        });
    }

    private async Task<ResponsesTurnResult> ExecuteStreamingRequestAsync(
        string apiKey,
        string modelId,
        string systemInstructions,
        string userContextMessage,
        ScreenSnapshot? screenshot,
        bool includeComputerTools,
        bool tryNativeComputerTool,
        string taskId,
        string? previousResponseId,
        IReadOnlyList<ToolCallOutputItem>? priorToolOutputs,
        Action<string>? onTextDelta,
        CancellationToken ct,
        string? reasoningEffortOverride = null,
        int maxActionsPerTurn = 6,
        string? imageDetailOverride = null,
        string? responseLanguage = null,
        bool useChainEffortUpdate = false,
        string? previousChainEffort = null,
        string? chainRequestEffort = null)
    {
        var sw = Stopwatch.StartNew();
        long firstTokenMs = 0;

        var inputArr = new JsonArray();

        string? cachedScreenshotDataUrl = null;
        string GetScreenshotDataUrl()
            => cachedScreenshotDataUrl ??= $"data:image/jpeg;base64,{Convert.ToBase64String(screenshot!.JpegBytes)}";

        // CRITICAL: When chaining previous_response_id after function_call(s), MUST supply function_call_output for every call_id!
        if (!string.IsNullOrWhiteSpace(previousResponseId) && priorToolOutputs != null && priorToolOutputs.Count > 0)
        {
            foreach (var to in priorToolOutputs)
            {
                if (string.IsNullOrWhiteSpace(to.CallId)) continue;
                if (to.Native)
                {
                    if (screenshot == null) return new() { ErrorMessage = "Missing computer output image." };
                    inputArr.Add(new JsonObject
                    {
                        ["type"] = "computer_call_output", ["call_id"] = to.CallId,
                        ["output"] = new JsonObject { ["type"] = "computer_screenshot",
                            ["image_url"] = GetScreenshotDataUrl() }
                    });
                }
                else inputArr.Add(new JsonObject
                {
                    ["type"] = "function_call_output", ["call_id"] = to.CallId, ["output"] = to.Output
                });
            }
        }

        var effort = string.IsNullOrWhiteSpace(reasoningEffortOverride) ? _settings.ReasoningEffort : reasoningEffortOverride;
        if (useChainEffortUpdate && !string.IsNullOrWhiteSpace(previousResponseId) &&
            SupportsChainEffortUpdate(modelId, _settings.OpenAiBaseUrl))
        {
            var baseEffort = chainRequestEffort ?? _settings.ReasoningEffort;
            AppendChainEffortUpdate(inputArr, baseEffort, effort, previousChainEffort ?? _settings.ReasoningEffort);
            effort = baseEffort;
        }

        var contentArr = new JsonArray
        {
            new JsonObject { ["type"] = "input_text", ["text"] = userContextMessage }
        };

        if (screenshot != null && screenshot.JpegBytes.Length > 0 && priorToolOutputs?.Any(t => t.Native) != true)
        {
            var detail = !string.IsNullOrWhiteSpace(imageDetailOverride)
                ? imageDetailOverride
                : (includeComputerTools ? "high" : "auto");
            contentArr.Add(new JsonObject
            {
                ["type"] = "input_image",
                ["detail"] = detail,
                ["image_url"] = GetScreenshotDataUrl()
            });
        }

        inputArr.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = contentArr
        });

        var payload = new JsonObject
        {
            ["model"] = modelId,
            ["instructions"] = systemInstructions,
            ["reasoning"] = new JsonObject { ["effort"] = effort },
            ["stream"] = true,
            ["prompt_cache_key"] = $"cb-desktop-agent-v1-{modelId}",
            ["input"] = inputArr
        };

        if (!string.IsNullOrWhiteSpace(previousResponseId))
            payload["previous_response_id"] = previousResponseId;

        if (includeComputerTools)
            payload["tools"] = BuildToolsSchema(screenshot, tryNativeComputerTool, maxActionsPerTurn);

        int maxRetries = 2;
        string clientRequestId = Guid.NewGuid().ToString("N")[..16];
        bool hasPreviousResponseId = !string.IsNullOrWhiteSpace(previousResponseId);
        int textCharsSent = (systemInstructions?.Length ?? 0) + (userContextMessage?.Length ?? 0) +
            (priorToolOutputs?.Sum(o => o.Output?.Length ?? 0) ?? 0);
        bool hasImageSent = screenshot is { JpegBytes.Length: > 0 };
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            bool receivedSuccessfulHeaders = false;
            bool httpDispatched = false;
            bool usageRecorded = false;
            var cancelledTextChars = 0;
            var cancelledItemCount = 0;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{_settings.OpenAiBaseUrl.TrimEnd('/')}/responses")
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

                httpDispatched = true;
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    int code = (int)resp.StatusCode;

                    if ((code == 429 || code >= 500) && attempt < maxRetries)
                    {
                        var retryAfter = resp.Headers.RetryAfter;
                        var delay = retryAfter?.Delta ??
                            (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromMilliseconds(750 * (attempt + 1)));
                        if (delay <= TimeSpan.FromSeconds(5))
                        {
                            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                            continue;
                        }
                    }

                    sw.Stop();
                    string? httpErrCode = TryExtractJsonErrorCode(errBody);
                    return new ResponsesTurnResult
                    {
                        Success = false,
                        HttpStatusCode = code,
                        TotalLatencyMs = sw.ElapsedMilliseconds,
                        ErrorCode = httpErrCode,
                        ErrorMessage = FormatFriendlyApiError(code, errBody)
                    };
                }

                receivedSuccessfulHeaders = true;
                var textBuilder = new StringBuilder();
                var actions = new List<DesktopAction>();
                var toolCallIds = new List<string>();
                var memorySaves = new List<(string Topic, string Content, string Keywords)>();
                bool taskCompleted = false;
                string? summary = null;
                string? completionOutcome = null;
                var nativeIds = new HashSet<string>();
                var items = new Dictionary<string, JsonNode>();
                bool escalateToTerra = false;
                string? escalationReason = null;
                string? progressNote = null;
                (int X, int Y, int W, int H)? cropReq = null;
                bool cropShowGrid = false;
                TemporalCaptureRequest? temporalReq = null;
                string responseId = string.Empty;
                UsageRecord? usageRecord = null;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                // Adaptive per-line SSE idle watchdog:
                // - Before first output delta on medium/high reasoning turns, allow extended headroom (45s unless lowered for tests)
                //   so valid deep reasoning is never prematurely cut.
                // - Once tokens/items flow (or on low effort), enforce crisp SseIdleTimeoutMs (25s default) per SSE line!
                bool hasReceivedMeaningfulOutput = false;
                int baseIdleMs = Math.Clamp(SseIdleTimeoutMs, 50, 120_000);
                int preOutputIdleMs = (baseIdleMs >= 5_000 && !string.Equals(effort, "low", StringComparison.OrdinalIgnoreCase))
                    ? Math.Max(baseIdleMs, 45_000)
                    : baseIdleMs;

                string? line;
                while (true)
                {
                    using var lineWatchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lineWatchdog.CancelAfter(hasReceivedMeaningfulOutput ? baseIdleMs : preOutputIdleMs);
                    line = await reader.ReadLineAsync(lineWatchdog.Token).ConfigureAwait(false);
                    if (line == null) break;

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                        continue;

                    var data = line["data:".Length..].Trim();
                    if (string.IsNullOrEmpty(data) || data == "[DONE]")
                        continue;

                    JsonObject? evt;
                    try { evt = JsonNode.Parse(data) as JsonObject; } catch (JsonException) { continue; }
                    if (evt == null) continue;

                    string evtType = evt["type"]?.GetValue<string>() ?? string.Empty;

                    if (evtType == "response.output_text.delta")
                    {
                        hasReceivedMeaningfulOutput = true;
                        var delta = evt["delta"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(delta))
                        {
                            if (firstTokenMs == 0) firstTokenMs = sw.ElapsedMilliseconds;
                            textBuilder.Append(delta);
                            cancelledTextChars = textBuilder.Length;
                            onTextDelta?.Invoke(delta);
                        }
                    }
                    else if (evtType == "response.output_item.done")
                    {
                        hasReceivedMeaningfulOutput = true;
                        var item = evt["item"];
                        if (item?["call_id"]?.GetValue<string>() is string id)
                        {
                            items[id] = item;
                            cancelledItemCount = items.Count;
                        }
                    }
                    else if (evtType is "response.completed" or "response.failed" or "response.incomplete" or "error")
                    {
                        var respNode = evt["response"] as JsonObject;
                        if (respNode?["usage"] is JsonObject u)
                        {
                            long inTok = u["input_tokens"]?.GetValue<long>() ?? 0;
                            long cachedTok = u["input_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0;
                            if (hasPreviousResponseId && inTok >= 2000)
                            {
                                double ratio = Math.Clamp((double)cachedTok / inTok, 0.0, 0.98);
                                _rollingChainedCacheRatio = (_rollingChainedCacheRatio * 0.75) + (ratio * 0.25);
                                _lastObservedChainedInputTokens = (long)((_lastObservedChainedInputTokens * 0.65) + (inTok * 0.35));
                            }
                            usageRecord = _budget.RecordUsage(new UsageRecord
                            {
                                ModelId = modelId,
                                Endpoint = "/v1/responses",
                                TaskId = taskId,
                                ClientRequestId = clientRequestId,
                                IsEstimatedCancelled = false,
                                InputTokens = inTok,
                                CachedInputTokens = cachedTok,
                                CacheWriteTokens = u["input_tokens_details"]?["cache_write_tokens"]?.GetValue<long>() ?? 0,
                                OutputTokens = u["output_tokens"]?.GetValue<long>() ?? 0,
                                ReasoningTokens = u["output_tokens_details"]?["reasoning_tokens"]?.GetValue<long>() ?? 0,
                                LatencyMs = sw.ElapsedMilliseconds
                            });
                            usageRecorded = true;
                        }

                        if (evtType == "response.completed")
                        {
                            responseId = respNode?["id"]?.GetValue<string>() ?? string.Empty;
                            if (respNode?["output"] is JsonArray outArr)
                            {
                                foreach (var item in outArr)
                                {
                                    if (item?["call_id"]?.GetValue<string>() is string id) items[id] = item;
                                    // Fallback text extraction if server batched message output without text deltas
                                    if (textBuilder.Length == 0 && item?["type"]?.GetValue<string>() == "message" &&
                                        item["content"] is JsonArray cArr)
                                    {
                                        foreach (var part in cArr)
                                        {
                                            var txt = part?["text"]?.GetValue<string>();
                                            if (!string.IsNullOrEmpty(txt))
                                            {
                                                if (firstTokenMs == 0) firstTokenMs = sw.ElapsedMilliseconds;
                                                textBuilder.Append(txt);
                                            }
                                        }
                                    }
                                }
                            }
                            break;
                        }

                        if (evtType == "response.incomplete")
                        {
                            string? reason = (respNode?["incomplete_details"] as JsonObject)?["reason"]?.GetValue<string>();
                            string key = reason switch
                            {
                                "content_filter" => "msg_response_filtered",
                                "max_output_tokens" => "msg_response_token_limit",
                                _ => "msg_response_interrupted"
                            };
                            bool recoverableIncomplete = !string.Equals(reason, "content_filter", StringComparison.OrdinalIgnoreCase);
                            return new ResponsesTurnResult
                            {
                                Success = false,
                                TotalLatencyMs = sw.ElapsedMilliseconds,
                                Usage = usageRecord,
                                TransportInterrupted = recoverableIncomplete,
                                ErrorCode = string.IsNullOrWhiteSpace(reason) ? null : reason,
                                ErrorMessage = Localization.LocalizationService.GetForLanguage(responseLanguage ?? _settings.UiLanguage, key)
                            };
                        }

                        // Preserve real redacted failure diagnostics for response.failed / error events
                        // and mark transient server/chain errors as recoverable so AgentOrchestrator can self-heal!
                        var errObj = (respNode?["error"] as JsonObject) ?? (evt["error"] as JsonObject);
                        string errCode = errObj?["code"]?.GetValue<string>() ?? string.Empty;
                        string errMsg = errObj?["message"]?.GetValue<string>() ?? string.Empty;
                        string safeErr = DpapiSecretStore.RedactSecrets(
                            !string.IsNullOrWhiteSpace(errMsg)
                                ? (string.IsNullOrWhiteSpace(errCode) ? errMsg : $"{errCode}: {errMsg}")
                                : Localization.LocalizationService.GetForLanguage(responseLanguage ?? _settings.UiLanguage, "msg_response_interrupted"));

                        bool isPolicyRejection = IsPolicyRejectionError(errCode, errMsg);
                        bool isRecoverable = !isPolicyRejection && (
                            errCode.Contains("server", StringComparison.OrdinalIgnoreCase) ||
                            errCode.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                            errCode.Contains("not_found", StringComparison.OrdinalIgnoreCase) ||
                            errCode.Contains("previous_response", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("previous_response_id", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("server error", StringComparison.OrdinalIgnoreCase) ||
                            errMsg.Contains("incomplete", StringComparison.OrdinalIgnoreCase) ||
                            string.IsNullOrWhiteSpace(errMsg));

                        return new ResponsesTurnResult
                        {
                            Success = false,
                            TotalLatencyMs = sw.ElapsedMilliseconds,
                            Usage = usageRecord,
                            TransportInterrupted = isRecoverable,
                            ErrorCode = string.IsNullOrWhiteSpace(errCode) ? null : errCode,
                            ErrorMessage = Truncate(safeErr, 280)
                        };
                    }
                }

                sw.Stop();
                if (responseId.Length == 0) return new() { Usage = usageRecord, TransportInterrupted = true, TotalLatencyMs = sw.ElapsedMilliseconds, ErrorMessage = Localization.LocalizationService.GetForLanguage(responseLanguage ?? _settings.UiLanguage, "msg_response_interrupted") };
                try
                {
                    foreach (var (id, item) in items)
                    {
                        if (item["type"]?.GetValue<string>() == "computer_call")
                        {
                            if (item["pending_safety_checks"] is JsonArray { Count: > 0 })
                                return new() { ErrorMessage = "Computer safety check requires user review." };
                            nativeIds.Add(id);
                        }
                        if (item["name"]?.GetValue<string>() == "mark_task_complete")
                        {
                            var compArgs = ParseJsonLenient(item["arguments"]?.GetValue<string>() ?? "{}");
                            summary = compArgs?["summary"]?.GetValue<string>();
                            completionOutcome = compArgs?["outcome"]?.GetValue<string>();
                        }
                        if (item["name"]?.GetValue<string>() == "request_regional_zoom")
                        {
                            var zArgs = ParseJsonLenient(item["arguments"]?.GetValue<string>() ?? "{}");
                            if (zArgs?["show_grid"] != null)
                            {
                                try { cropShowGrid = zArgs["show_grid"]!.GetValue<bool>(); }
                                catch { cropShowGrid = string.Equals(zArgs["show_grid"]!.ToString(), "true", StringComparison.OrdinalIgnoreCase); }
                            }
                        }
                        ParseCompletedOutputItem(item, screenshot, actions, toolCallIds, memorySaves,
                            ref taskCompleted, ref escalateToTerra, ref escalationReason, ref cropReq, ref progressNote, maxActionsPerTurn, ref temporalReq);
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
                {
                    return new() { ErrorMessage = $"Invalid tool response ({Truncate(ex.Message, 140)})." };
                }
                // Resolve benign multi-tool combinations cleanly instead of failing the whole task:
                // e.g. if model emits execute_desktop_actions + mark_task_complete in one turn, run actions first and verify on next turn!
                if (actions.Count > 0)
                {
                    taskCompleted = false;
                    summary = null;
                    completionOutcome = null;
                    cropReq = null;
                    temporalReq = null;
                    escalateToTerra = false;
                }
                // In live multi-action mode (maxActionsPerTurn > 6), salvage all valid actions cleanly instead of crashing the turn
                // over a single stray malformed sub-action; keep strict all-or-nothing validation when maxActionsPerTurn <= 6.
                if (maxActionsPerTurn > 6 && actions.Count > 1 && actions.Any(a => !ValidAction(a)))
                {
                    var validOnly = actions.Where(ValidAction).Take(maxActionsPerTurn).ToList();
                    if (validOnly.Count > 0)
                    {
                        actions.Clear();
                        actions.AddRange(validOnly);
                    }
                }
                if (actions.Count > maxActionsPerTurn || (!includeComputerTools && items.Count != 0) ||
                    (actions.Count == 0 && items.Count > 1 && escalateToTerra && cropReq != null) ||
                    actions.Any(a => !ValidAction(a)))
                    return new() { ErrorMessage = "Conflicting or invalid tool calls." };
                return new ResponsesTurnResult
                {
                    Success = true,
                    ResponseId = responseId,
                    AssistantText = textBuilder.ToString().Trim(),
                    PlannedActions = actions,
                    ToolCallIds = toolCallIds.Distinct().ToList(),
                    TaskCompleted = taskCompleted && !string.IsNullOrWhiteSpace(summary),
                    CompletionSummary = summary,
                    CompletionOutcome = completionOutcome,
                    NativeIds = nativeIds,
                    RequestEscalationToTerra = escalateToTerra,
                    EscalationReason = escalationReason,
                    RequestedCropRegion = cropReq,
                    RequestedCropShowGrid = cropShowGrid,
                    RequestedTemporalCapture = temporalReq,
                    MemorySaves = memorySaves,
                    ProgressNote = progressNote,
                    Usage = usageRecord,
                    FirstTokenMs = firstTokenMs,
                    TotalLatencyMs = sw.ElapsedMilliseconds,
                    HttpStatusCode = 200
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sw.Stop();
                if (httpDispatched && !usageRecorded)
                {
                    var (estIn, estCached, estOut) = EstimateCancelledTurnTokens(
                        textCharsSent,
                        hasImageSent,
                        includeComputerTools,
                        hasPreviousResponseId,
                        receivedSuccessfulHeaders,
                        cancelledTextChars,
                        cancelledItemCount,
                        sw.ElapsedMilliseconds,
                        _rollingChainedCacheRatio,
                        _lastObservedChainedInputTokens);
                    try
                    {
                        _budget.RecordUsage(new UsageRecord
                        {
                            ModelId = modelId,
                            Endpoint = "/v1/responses#cancelled",
                            TaskId = taskId,
                            ClientRequestId = clientRequestId,
                            IsEstimatedCancelled = true,
                            InputTokens = estIn,
                            CachedInputTokens = estCached,
                            OutputTokens = estOut,
                            LatencyMs = sw.ElapsedMilliseconds
                        });
                    }
                    catch { }
                }
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                if (httpDispatched && !usageRecorded)
                {
                    var (estIn, estCached, estOut) = EstimateCancelledTurnTokens(
                        textCharsSent,
                        hasImageSent,
                        includeComputerTools,
                        hasPreviousResponseId,
                        receivedSuccessfulHeaders,
                        cancelledTextChars,
                        cancelledItemCount,
                        sw.ElapsedMilliseconds,
                        _rollingChainedCacheRatio,
                        _lastObservedChainedInputTokens);
                    try
                    {
                        _budget.RecordUsage(new UsageRecord
                        {
                            ModelId = modelId,
                            Endpoint = "/v1/responses#cancelled",
                            TaskId = taskId,
                            ClientRequestId = clientRequestId,
                            IsEstimatedCancelled = true,
                            InputTokens = estIn,
                            CachedInputTokens = estCached,
                            OutputTokens = estOut,
                            LatencyMs = sw.ElapsedMilliseconds
                        });
                    }
                    catch { }
                }
                return new ResponsesTurnResult
                {
                    Success = false,
                    TotalLatencyMs = sw.ElapsedMilliseconds,
                    TransportInterrupted = true,
                    ErrorMessage = FormatFriendlyNetworkError("Request timed out.", responseLanguage ?? _settings.UiLanguage)
                };
            }
            catch (Exception ex) when (!receivedSuccessfulHeaders && attempt < maxRetries &&
                                       ex is HttpRequestException or IOException)
            {
                await Task.Delay(600 * (attempt + 1), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return new ResponsesTurnResult
                {
                    Success = false,
                    TotalLatencyMs = sw.ElapsedMilliseconds,
                    ErrorMessage = Localization.LocalizationService.GetForLanguage(responseLanguage ?? _settings.UiLanguage, "msg_response_interrupted")
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                sw.Stop();
                return new ResponsesTurnResult
                {
                    Success = false,
                    TotalLatencyMs = sw.ElapsedMilliseconds,
                    TransportInterrupted = receivedSuccessfulHeaders,
                    ErrorMessage = FormatFriendlyNetworkError(ex.Message, responseLanguage ?? _settings.UiLanguage)
                };
            }
        }

        sw.Stop();
        return new ResponsesTurnResult { Success = false, TotalLatencyMs = sw.ElapsedMilliseconds, ErrorMessage = "Failed after retries." };
    }

    internal static (long InputTokens, long CachedInputTokens, long OutputTokens) EstimateCancelledTurnTokens(
        int textCharsSent,
        bool hasImageSent,
        bool includeComputerTools,
        bool hasPreviousResponseId,
        bool receivedHeaders,
        int observedOutputChars,
        int observedOutputItems,
        long elapsedMs,
        double rollingChainedCacheRatio = 0.82,
        long lastObservedChainedInputTokens = 11_000)
    {
        long deltaTextTokens = Math.Max(64, textCharsSent / 4);
        long imageTokens = hasImageSent ? 1150 : 0;
        long toolSchemaTokens = includeComputerTools ? 2400 : 0;
        long estInput = hasPreviousResponseId
            ? Math.Max(lastObservedChainedInputTokens, deltaTextTokens + imageTokens + toolSchemaTokens)
            : deltaTextTokens + imageTokens + toolSchemaTokens;

        double cacheRatio = hasPreviousResponseId ? Math.Clamp(rollingChainedCacheRatio, 0.50, 0.92) : 0.0;
        long estCached = (long)Math.Round(estInput * cacheRatio);
        if (hasImageSent && estInput - estCached < imageTokens)
            estCached = Math.Max(0, estInput - imageTokens);

        long observedOutTok = (observedOutputChars / 4) + (observedOutputItems * 32L);
        long partialReasoningEst = (receivedHeaders && elapsedMs >= 600)
            ? Math.Clamp(elapsedMs / 40, 12, 160)
            : (elapsedMs >= 300 ? 12 : 0);
        long estOutput = Math.Max(observedOutTok, partialReasoningEst);

        return (estInput, Math.Clamp(estCached, 0, estInput), estOutput);
    }

    internal static void ParseCompletedOutputItem(
        JsonNode item,
        ScreenSnapshot? screenshot,
        List<DesktopAction> actions,
        List<string> toolCallIds,
        List<(string Topic, string Content, string Keywords)> memorySaves,
        ref bool taskCompleted,
        ref bool escalateToTerra,
        ref string? escalationReason,
        ref (int X, int Y, int W, int H)? cropReq,
        int maxActionsPerTurn = 6)
    {
        string? ignoredNote = null;
        ParseCompletedOutputItem(item, screenshot, actions, toolCallIds, memorySaves,
            ref taskCompleted, ref escalateToTerra, ref escalationReason, ref cropReq, ref ignoredNote, maxActionsPerTurn);
    }

    internal static void ParseCompletedOutputItem(
        JsonNode item,
        ScreenSnapshot? screenshot,
        List<DesktopAction> actions,
        List<string> toolCallIds,
        List<(string Topic, string Content, string Keywords)> memorySaves,
        ref bool taskCompleted,
        ref bool escalateToTerra,
        ref string? escalationReason,
        ref (int X, int Y, int W, int H)? cropReq,
        ref string? progressNote,
        int maxActionsPerTurn = 6)
    {
        (int X, int Y, int W, int H, int DurationMs, int MaxFrames, int? ClickFirstX, int? ClickFirstY)? ignoredTemporal = null;
        ParseCompletedOutputItem(item, screenshot, actions, toolCallIds, memorySaves,
            ref taskCompleted, ref escalateToTerra, ref escalationReason, ref cropReq, ref progressNote, maxActionsPerTurn, ref ignoredTemporal);
    }

    internal static void ParseCompletedOutputItem(
        JsonNode item,
        ScreenSnapshot? screenshot,
        List<DesktopAction> actions,
        List<string> toolCallIds,
        List<(string Topic, string Content, string Keywords)> memorySaves,
        ref bool taskCompleted,
        ref bool escalateToTerra,
        ref string? escalationReason,
        ref (int X, int Y, int W, int H)? cropReq,
        ref string? progressNote,
        int maxActionsPerTurn,
        ref (int X, int Y, int W, int H, int DurationMs, int MaxFrames, int? ClickFirstX, int? ClickFirstY)? temporalReq)
    {
        TemporalCaptureRequest? parsedTemp = null;
        ParseCompletedOutputItem(item, screenshot, actions, toolCallIds, memorySaves,
            ref taskCompleted, ref escalateToTerra, ref escalationReason, ref cropReq, ref progressNote, maxActionsPerTurn, ref parsedTemp);
        if (parsedTemp != null)
            temporalReq = (parsedTemp.X, parsedTemp.Y, parsedTemp.W, parsedTemp.H, parsedTemp.DurationMs, parsedTemp.MaxFrames, parsedTemp.ClickFirstX, parsedTemp.ClickFirstY);
    }

    internal static void ParseCompletedOutputItem(
        JsonNode item,
        ScreenSnapshot? screenshot,
        List<DesktopAction> actions,
        List<string> toolCallIds,
        List<(string Topic, string Content, string Keywords)> memorySaves,
        ref bool taskCompleted,
        ref bool escalateToTerra,
        ref string? escalationReason,
        ref (int X, int Y, int W, int H)? cropReq,
        ref string? progressNote,
        int maxActionsPerTurn,
        ref TemporalCaptureRequest? temporalReq)
    {
        var itemType = item["type"]?.GetValue<string>() ?? string.Empty;
        var callId = item["call_id"]?.GetValue<string>();

        if (itemType == "computer_call")
        {
            if (!string.IsNullOrWhiteSpace(callId)) toolCallIds.Add(callId);
            var act = item["action"] ?? throw new JsonException();
            if (act != null)
            {
                var mapped = MapNativeComputerAction(act, screenshot, callId) ?? throw new JsonException();
                actions.Add(mapped);
            }
            return;
        }

        if (itemType != "function_call")
            return;

        if (!string.IsNullOrWhiteSpace(callId)) toolCallIds.Add(callId);

        string fnName = item["name"]?.GetValue<string>() ?? string.Empty;
        string argsJson = item["arguments"]?.GetValue<string>() ?? "{}";
        {
            var args = ParseJsonLenient(argsJson);
            if (args == null) throw new JsonException();

            if (fnName == "execute_desktop_actions" && args["actions"] is JsonArray arr)
            {
                var topNote = args["progress_note"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(topNote))
                    progressNote = topNote;
                if (arr.Count < 1) throw new JsonException("Empty actions array.");
                // Strict cap for standard 6-action mode (preserves exact validation tests);
                // in Turbo/Continuous mode (maxActionsPerTurn > 6), gracefully execute up to maxActionsPerTurn instead of crashing mid-game!
                if (maxActionsPerTurn <= 6 && arr.Count > maxActionsPerTurn)
                    throw new JsonException($"Too many actions ({arr.Count} > {maxActionsPerTurn}).");

                int takeLimit = Math.Min(arr.Count, maxActionsPerTurn);
                for (int idx = 0; idx < takeLimit; idx++)
                {
                    var aNode = arr[idx];
                    if (aNode == null) continue;
                    var a = JsonSerializer.Deserialize<DesktopAction>(aNode.ToJsonString(), JsonOpts);
                    if (a != null)
                    {
                        // Support singular "key" property if LLM emitted {"type":"hotkey","key":"LEFT"} instead of "keys":["LEFT"]
                        if ((a.Keys == null || a.Keys.Count == 0) && aNode["key"] != null)
                        {
                            var singleKeyStr = aNode["key"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(singleKeyStr))
                                a.Keys = new List<string> { singleKeyStr.Trim() };
                        }
                        NormalizeActionFields(a);
                        // UIA and keyboard actions must never inherit incidental visual coordinates.
                        if (a.Type is not ("click" or "double_click" or "right_click" or "middle_click" or "rapid_click" or "mouse_hold" or "move" or "drag" or "scroll" or
                            "continuous_scroll" or "window_move" or "window_resize" or "watch_and_click_change"))
                            a.X = a.Y = null;
                        if (string.IsNullOrWhiteSpace(a.TargetAutomationId)) a.TargetAutomationId = null;
                        if (string.IsNullOrWhiteSpace(a.TargetControlType)) a.TargetControlType = null;
                        if (string.IsNullOrWhiteSpace(a.TargetName)) a.TargetName = null;
                        a.CallId = callId;
                        // CRITICAL: Never stamp composite temporal storyboard dimensions (e.g. 778x252) onto actions!
                        // Storyboard click=(x,y) coords are ALREADY in full-screen 1:1 space (currentSnap).
                        if (screenshot != null && !screenshot.IsTemporalStoryboard)
                        {
                            a.SourceImageWidth = screenshot.Width;
                            a.SourceImageHeight = screenshot.Height;
                        }

                        // If model put a sequence of non-modifier keys into one hotkey (e.g. ["LEFT","UP","LEFT","UP","LEFT","UP"] in Turbo game mode),
                        // expand cleanly into sequential single-key actions instead of failing ValidAction!
                        if (a.Type == "hotkey" && a.Keys is { Count: > 1 } seqKeys && !seqKeys.Any(IsModifierKeyName))
                        {
                            foreach (var singleKey in seqKeys)
                            {
                                if (actions.Count >= maxActionsPerTurn) break;
                                actions.Add(new DesktopAction
                                {
                                    Type = "hotkey",
                                    Keys = new List<string> { singleKey },
                                    CallId = callId,
                                    Description = a.Description
                                });
                            }
                        }
                        else if (actions.Count < maxActionsPerTurn)
                        {
                            actions.Add(a);
                        }
                    }
                }
            }
            else if (fnName == "request_regional_zoom")
            {
                int ReadRoundedInt(JsonNode? n, int fallback)
                {
                    if (n == null) return fallback;
                    try { return (int)Math.Round(n.GetValue<double>()); }
                    catch
                    {
                        return double.TryParse(n.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                            ? (int)Math.Round(d) : fallback;
                    }
                }
                int x = ReadRoundedInt(args["x"], 0);
                int y = ReadRoundedInt(args["y"], 0);
                int w = ReadRoundedInt(args["width"], 640);
                int h = ReadRoundedInt(args["height"], 400);
                cropReq = (x, y, w, h);
            }
            else if (fnName == "capture_temporal_events")
            {
                int x = ReadRoundedNullableInt(args["x"]) ?? 0;
                int y = ReadRoundedNullableInt(args["y"]) ?? 0;
                int w = ReadRoundedNullableInt(args["width"]) ?? (screenshot?.Width ?? 900);
                int h = ReadRoundedNullableInt(args["height"]) ?? (screenshot?.Height ?? 600);
                int dur = ReadRoundedNullableInt(args["duration_ms"]) ?? 3500;
                int maxF = ReadRoundedNullableInt(args["max_frames"]) ?? 6;
                int? cfx = ReadRoundedNullableInt(args["click_first_x"]);
                int? cfy = ReadRoundedNullableInt(args["click_first_y"]);
                // Never treat placeholder 0 or negative coordinates as an intentional click_first target!
                if (!cfx.HasValue || !cfy.HasValue || cfx.Value <= 0 || cfy.Value <= 0)
                {
                    cfx = null;
                    cfy = null;
                }
                List<(int X, int Y)>? clickSeq = null;
                if (args["click_sequence_before_watch"] is JsonArray seqArr && seqArr.Count > 0)
                {
                    clickSeq = new List<(int X, int Y)>();
                    foreach (var pt in seqArr)
                    {
                        if (pt == null) continue;
                        int? px = ReadRoundedNullableInt(pt["x"]);
                        int? py = ReadRoundedNullableInt(pt["y"]);
                        if (px is > 0 && py is > 0)
                            clickSeq.Add((px.Value, py.Value));
                        if (clickSeq.Count >= 16) break;
                    }
                    if (clickSeq.Count == 0) clickSeq = null;
                }
                temporalReq = new TemporalCaptureRequest(x, y, w, h, dur, maxF, cfx, cfy, clickSeq);
            }
            else if (fnName == "escalate_to_terra")
            {
                escalateToTerra = true;
                escalationReason = args["reason"]?.GetValue<string>() ?? "Complex interface requires Terra Medium.";
            }
            else if (fnName == "mark_task_complete")
            {
                taskCompleted = true;
            }
            else if (fnName == "save_memory")
            {
                var topic = args["topic"]?.GetValue<string>() ?? "Preference";
                var content = args["content"]?.GetValue<string>() ?? "";
                var kw = args["keywords"]?.GetValue<string>() ?? topic;
                if (!string.IsNullOrWhiteSpace(content))
                    memorySaves.Add((topic, content, kw));
            }
            else throw new JsonException();
        }

    }

    /// <summary>
    /// Parses LLM tool-call JSON leniently: tolerates duplicate keys (e.g. {"x":10,"y":20,"y":25} emitted during fast Paint drags)
    /// via last-key-wins instead of throwing ArgumentException ("An item with the same key has already been added").
    /// </summary>
    internal static JsonNode? ParseJsonLenient(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return ConvertElementToNode(doc.RootElement);
    }

    private static JsonNode? ConvertElementToNode(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => BuildLenientObject(el),
        JsonValueKind.Array => BuildLenientArray(el),
        JsonValueKind.String => JsonValue.Create(el.GetString()),
        JsonValueKind.Number => el.TryGetInt32(out int i) ? JsonValue.Create(i)
            : (el.TryGetInt64(out long l) ? JsonValue.Create(l) : JsonValue.Create(el.GetDouble())),
        JsonValueKind.True => JsonValue.Create(true),
        JsonValueKind.False => JsonValue.Create(false),
        _ => null
    };

    private static JsonObject BuildLenientObject(JsonElement el)
    {
        var obj = new JsonObject();
        foreach (var prop in el.EnumerateObject())
            obj[prop.Name] = ConvertElementToNode(prop.Value);
        return obj;
    }

    private static JsonArray BuildLenientArray(JsonElement el)
    {
        var arr = new JsonArray();
        foreach (var item in el.EnumerateArray())
            arr.Add(ConvertElementToNode(item));
        return arr;
    }

    private static int? ReadRoundedNullableInt(JsonNode? n)
    {
        if (n == null) return null;
        try { return (int)Math.Round(n.GetValue<double>()); }
        catch
        {
            return double.TryParse(n.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                ? (int)Math.Round(d) : null;
        }
    }

    private static DesktopAction? MapNativeComputerAction(JsonNode act, ScreenSnapshot? screenshot, string? callId)
    {
        string type = act["type"]?.GetValue<string>() ?? string.Empty;
        int? srcW = (screenshot != null && !screenshot.IsTemporalStoryboard) ? screenshot.Width : null;
        int? srcH = (screenshot != null && !screenshot.IsTemporalStoryboard) ? screenshot.Height : null;
        return type switch
        {
            "click" => new DesktopAction
            {
                Type = act["button"]?.GetValue<string>() == "right" ? "right_click" : "click",
                X = ReadRoundedNullableInt(act["x"]),
                Y = ReadRoundedNullableInt(act["y"]),
                SourceImageWidth = srcW,
                SourceImageHeight = srcH,
                CallId = callId
            },
            "double_click" => new DesktopAction
            {
                Type = "double_click",
                X = ReadRoundedNullableInt(act["x"]),
                Y = ReadRoundedNullableInt(act["y"]),
                SourceImageWidth = srcW,
                SourceImageHeight = srcH,
                CallId = callId
            },
            "move" => new DesktopAction
            {
                Type = "move",
                X = ReadRoundedNullableInt(act["x"]),
                Y = ReadRoundedNullableInt(act["y"]),
                SourceImageWidth = srcW,
                SourceImageHeight = srcH,
                CallId = callId
            },
            "scroll" => new DesktopAction
            {
                Type = "scroll",
                X = ReadRoundedNullableInt(act["x"]),
                Y = ReadRoundedNullableInt(act["y"]),
                DeltaX = ReadRoundedNullableInt(act["scroll_x"]) ?? 0,
                DeltaY = ReadRoundedNullableInt(act["scroll_y"]) ?? 300,
                SourceImageWidth = srcW,
                SourceImageHeight = srcH,
                CallId = callId
            },
            "type" => new DesktopAction { Type = "type_text", Text = act["text"]?.GetValue<string>(), CallId = callId },
            "keypress" => new DesktopAction
            {
                Type = "hotkey",
                Keys = act["keys"] is JsonArray ka ? ka.Select(k => k?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() : new List<string>(),
                CallId = callId
            },
            "wait" => new DesktopAction { Type = "wait", WaitMs = 800, CallId = callId },
            _ => null
        };
    }

    private static bool IsModifierKeyName(string? key)
    {
        var k = (key ?? string.Empty).Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
        return k is "ctrl" or "control" or "lctrl" or "rctrl" or "alt" or "menu" or "lalt" or "ralt" or "shift" or "lshift" or "rshift" or "win" or "windows" or "super" or "meta" or "lwin" or "rwin";
    }

    internal static void NormalizeActionFields(DesktopAction a)
    {
        a.Type = (a.Type ?? string.Empty).Trim().ToLowerInvariant();

        // Normalize common LLM action aliases cleanly
        if (a.Type == "type") a.Type = "type_text";
        else if (a.Type is "keypress" or "key_press" or "press_key" or "press") a.Type = "hotkey";

        // Normalize pure target_name click (no coordinates) -> ui_invoke
        if (a.Type == "click" && a.X == null && a.Y == null &&
            (!string.IsNullOrWhiteSpace(a.TargetName) || !string.IsNullOrWhiteSpace(a.TargetAutomationId)))
            a.Type = "ui_invoke";

        // Normalize combined hotkey/hold_keys strings like ["Alt+H"] or text: "W+D" -> ["W", "D"]
        if (a.Type is "hotkey" or "hold_keys")
        {
            var rawKeys = (a.Keys != null && a.Keys.Count > 0)
                ? a.Keys
                : (!string.IsNullOrWhiteSpace(a.Text) ? new List<string> { a.Text } : new List<string>());
            a.Keys = rawKeys
                .SelectMany(k => (k ?? string.Empty).Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(k => k.Length > 0)
                .ToList();
        }

        // Normalize text -> target_name fallback for window commands
        if (a.Type is "focus_window" or "close_all_windows" && string.IsNullOrWhiteSpace(a.TargetName) && !string.IsNullOrWhiteSpace(a.Text))
            a.TargetName = a.Text.Trim();

        // Normalize text -> app_or_path fallback for app/file commands
        if (a.Type is "open_app" or "read_text_file" or "list_directory" && string.IsNullOrWhiteSpace(a.AppOrPath) && !string.IsNullOrWhiteSpace(a.Text))
            a.AppOrPath = a.Text.Trim();
        if (a.Type == "list_directory" && string.IsNullOrWhiteSpace(a.AppOrPath))
            a.AppOrPath = "desktop";

        // Never treat (0,0) or non-positive click_first coordinates as an intentional trigger click
        if (!a.ClickFirstX.HasValue || !a.ClickFirstY.HasValue || a.ClickFirstX.Value <= 0 || a.ClickFirstY.Value <= 0)
        {
            a.ClickFirstX = null;
            a.ClickFirstY = null;
        }

        // Normalize text -> url fallback for navigate_url & fetch_web_page
        if (a.Type is "navigate_url" or "fetch_web_page" && string.IsNullOrWhiteSpace(a.Url))
            a.Url = (a.AppOrPath ?? a.Text)?.Trim();

        // Normalize rapid_click mode='continuous' -> continuous=true
        if (a.Type == "rapid_click" && string.Equals(a.Mode, "continuous", StringComparison.OrdinalIgnoreCase))
            a.Continuous = true;

        // Normalize set_volume from text ("50%") if delta_y omitted
        if (a.Type == "set_volume" && !a.DeltaY.HasValue && !string.IsNullOrWhiteSpace(a.Text))
        {
            var digits = a.Text.Replace("%", "").Trim();
            if (int.TryParse(digits, out int pct))
                a.DeltaY = Math.Clamp(pct, 0, 100);
        }
    }

    internal static bool ValidAction(DesktopAction a) => a.Type switch
    {
        "click" or "double_click" or "right_click" or "middle_click" =>
            (a.X >= 0 && a.Y >= 0) ||
            (!a.X.HasValue && !a.Y.HasValue && (!string.IsNullOrWhiteSpace(a.Button) || a.Type is "right_click" or "middle_click" or "double_click")),
        "rapid_click" or "move" => a.X >= 0 && a.Y >= 0,
        "drag" => a.X >= 0 && a.Y >= 0 && a.EndX >= 0 && a.EndY >= 0,
        "ui_invoke" or "ui_set_value" => (!string.IsNullOrWhiteSpace(a.TargetName) ||
            !string.IsNullOrWhiteSpace(a.TargetAutomationId)) && (a.Type != "ui_set_value" || a.Text != null),
        "focus_window" or "close_all_windows" => !string.IsNullOrWhiteSpace(a.TargetName),
        "browser_tabs" => true,
        "navigate_url" or "fetch_web_page" => !string.IsNullOrWhiteSpace(a.Url) || !string.IsNullOrWhiteSpace(a.AppOrPath) || !string.IsNullOrWhiteSpace(a.Text),
        "type_text" => !string.IsNullOrEmpty(a.Text),
        "hotkey" or "hold_keys" => a.Keys is { Count: > 0 and <= 5 } && a.Keys.All(k => Automation.NativeInputEngine.TryMapVirtualKey(k, out _)),
        "mouse_delta" => (a.DeltaX ?? 0) != 0 || (a.DeltaY ?? 0) != 0,
        "mouse_hold" => (!a.X.HasValue && !a.Y.HasValue) || (a.X >= 0 && a.Y >= 0),
        "open_app" => !string.IsNullOrWhiteSpace(a.AppOrPath),
        "read_text_file" => !string.IsNullOrWhiteSpace(a.AppOrPath),
        "write_text_file" => !string.IsNullOrWhiteSpace(a.AppOrPath) && a.Text != null,
        "list_directory" or "read_clipboard" => true,
        "window_resize" => a.Width > 0 || a.Height > 0,
        "window_move" => a.X.HasValue && a.Y.HasValue,
        "set_volume" => a.DeltaY is >= 0 and <= 100,
        "copy_latest_download" => true,
        "scroll" or "continuous_scroll" or "select_all" or "copy" or "paste" or "delete_selection" or
        "wait" or "wait_for_screen_change" or "watch_and_click_change" or "volume_up" or "volume_down" or "volume_mute" or "close_window" or "maximize_window" => true,
        _ => false
    };
    internal static string BuildToolsSchemaJsonForTest(ScreenSnapshot? screenshot, bool includeNativeComputerTool, int maxActionsPerTurn = 6)
        => BuildToolsSchema(screenshot, includeNativeComputerTool, maxActionsPerTurn).ToJsonString();

    private static JsonArray BuildToolsSchema(ScreenSnapshot? screenshot, bool includeNativeComputerTool, int maxActionsPerTurn = 6)
    {
        // Keep tool schema strictly static (constant maxItems=16) regardless of normal vs turbo maxActionsPerTurn
        // so switching gears NEVER invalidates OpenAI's prompt cache prefix! Runtime maxActionsPerTurn is still enforced in C#.
        _ = maxActionsPerTurn;
        var tools = new JsonArray();

        if (includeNativeComputerTool && screenshot != null)
        {
            tools.Add(new JsonObject
            {
                ["type"] = "computer_use_preview",
                ["display_width"] = screenshot.Width,
                ["display_height"] = screenshot.Height,
                ["environment"] = "windows"
            });
        }

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "execute_desktop_actions",
            ["strict"] = false,
            ["description"] = "Execute 1-16 actions on a stable target (follow turn budget instructions). Omit unused fields. Provide target_name for UIA, keys for hotkey, app_or_path for launch/file ops, delta_y for volume percent or wheel magnitude. For multi-item tasks, pass a brief progress_note summarizing findings/progress so memory persists across turns.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["progress_note"] = new JsonObject { ["type"] = "string", ["description"] = "Optional concise working-memory note of verified facts read so far, completed items, and next sub-steps (preserved across compaction)." },
                    ["actions"] = new JsonObject
                    {
                        ["type"] = "array", ["minItems"] = 1, ["maxItems"] = StaticToolSchemaMaxActions,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object", ["additionalProperties"] = false,
                            ["properties"] = new JsonObject
                            {
                                ["type"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["enum"] = new JsonArray(
                                        "ui_invoke", "ui_set_value", "click", "double_click", "right_click", "middle_click", "rapid_click",
                                        "mouse_hold", "mouse_delta", "move", "drag", "scroll", "continuous_scroll", "type_text", "hotkey", "hold_keys", "select_all",
                                        "copy", "paste", "delete_selection", "open_app", "navigate_url", "fetch_web_page", "copy_latest_download",
                                        "list_directory", "read_text_file", "write_text_file", "read_clipboard",
                                        "focus_window", "browser_tabs", "maximize_window", "window_move", "window_resize",
                                        "close_window", "close_all_windows", "wait", "wait_for_screen_change",
                                        "watch_and_click_change", "volume_up", "volume_down", "volume_mute", "set_volume")
                                },
                                ["x"] = new JsonObject { ["type"] = "integer" },
                                ["y"] = new JsonObject { ["type"] = "integer" },
                                ["end_x"] = new JsonObject { ["type"] = "integer" },
                                ["end_y"] = new JsonObject { ["type"] = "integer" },
                                ["target_control_type"] = new JsonObject { ["type"] = "string" },
                                ["width"] = new JsonObject { ["type"] = "integer" },
                                ["height"] = new JsonObject { ["type"] = "integer" },
                                ["interval_ms"] = new JsonObject { ["type"] = "integer" },
                                ["delta_x"] = new JsonObject { ["type"] = "integer" },
                                ["expected_effect"] = new JsonObject { ["type"] = "string" },
                                ["delta_y"] = new JsonObject { ["type"] = "integer", ["description"] = "Positive pixel/wheel magnitude (e.g. 600); combine with direction='down' or 'up'." },
                                ["direction"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("down", "up", "left", "right") },
                                ["speed"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("slow", "medium", "fast") },
                                ["text"] = new JsonObject { ["type"] = "string" },
                                ["keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                                ["target_name"] = new JsonObject { ["type"] = "string", ["description"] = "UIA control/window name, OR app/browser name ('youtube', 'chrome', 'brave', 'spotify', game) for per-app volume_up/volume_down/volume_mute/set_volume without switching windows or pausing videos!" },
                                ["target_automation_id"] = new JsonObject { ["type"] = "string" },
                                ["app_or_path"] = new JsonObject { ["type"] = "string", ["description"] = "App name/path, URL, or user-profile file/folder path (supports Desktop\\..., Documents\\..., Downloads\\..., %USERPROFILE%)." },
                                ["arguments"] = new JsonObject { ["type"] = "string" },
                                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("create", "overwrite", "append", "replace", "keystrokes", "auto", "centroid", "fixed", "list", "switch", "close_matching", "keep_only", "continuous", "refresh"), ["description"] = "write_text_file: create/overwrite/append/replace; fetch_web_page: refresh; type_text: keystrokes/auto; watch_and_click_change: centroid (new target center) or fixed (ROI center); browser_tabs: list/switch/close_matching/keep_only; rapid_click: continuous (until stopped/takeover)." },
                                ["repeat_count"] = new JsonObject { ["type"] = "integer", ["description"] = "For watch_and_click_change: target visual-change clicks to execute locally at ~40-120ms ($0 cost, 1..45; auto-stops on results screen)." },
                                ["click_first_x"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional screenshot X (>0) to click INSIDE watch_and_click_change immediately before watching (e.g. Aim Trainer Target #1 or Reaction Time Start). OMIT completely if not needed; NEVER pass 0." },
                                ["click_first_y"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional screenshot Y (>0) to click INSIDE watch_and_click_change immediately before watching. OMIT completely if not needed; NEVER pass 0." },
                                ["wait_transitions"] = new JsonObject { ["type"] = "integer", ["description"] = "For watch_and_click_change mode='fixed': number of color/state transitions to wait for after click_first (default 1; Reaction Time blue->red settles automatically before watching red->green)." },
                                ["keep_tabs"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For browser_tabs mode='keep_only': list of tab title keywords to KEEP (e.g. ['Daha 17', 'Kanal D']); surgically closes all other tabs ONLY after verifying every keep target exists!" },
                                ["target_tabs"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For browser_tabs mode='close_matching': list of tab title keywords to close." },
                                ["tab_index"] = new JsonObject { ["type"] = "integer", ["description"] = "For browser_tabs mode='switch': exact 1-based tab number from OPEN_TABS list (e.g. 5) so similar titles never collide!" },
                                ["url"] = new JsonObject { ["type"] = "string", ["description"] = "For navigate_url (direct URL or search query) OR fetch_web_page (public HTTP(S) URL. Batch independent source reads together. Successful pages may be reused during the task; set mode=refresh for a current reading when needed.)." },
                                ["offset"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional 0-based character offset for fetch_web_page when reading subsequent chunks of a long web document. Use the next offset in the tool result." },
                                ["new_tab"] = new JsonObject { ["type"] = "boolean", ["description"] = "For navigate_url: set true ONCE on your first search/site so the user's open tabs are preserved, then set false to reuse that same research tab for follow-up searches/links!" },
                                ["duration_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Duration in ms: for rapid_click (200..10000), hold_keys (100..3000, e.g. 750ms diagonal WASD move), or mouse_hold (100..4000, e.g. 900ms mining/attack)." },
                                ["button"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("left", "right", "middle"), ["description"] = "For mouse_hold: which mouse button to hold down ('left' for mining/attack, 'right' for aim/place/eat)." },
                                ["steps"] = new JsonObject { ["type"] = "integer", ["description"] = "For mouse_delta: smooth interpolation steps (1..24) for 3D camera rotation (dx=delta_x, dy=delta_y)." },
                                ["continuous"] = new JsonObject { ["type"] = "boolean", ["description"] = "For rapid_click: set true when user asks to click continuously / endlessly until stopped ('hiç durmadan', 'dur diyene kadar seri tıkla') — runs locally at ~45-50 CPS ($0 cost, zero cloud pauses) until stopped or takeover!" },
                                ["find_text"] = new JsonObject { ["type"] = "string", ["description"] = "Exact substring to replace when write_text_file mode='replace'." },
                                ["start_line"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based start line for read_text_file." },
                                ["max_lines"] = new JsonObject { ["type"] = "integer", ["description"] = "Max lines to read for read_text_file (default 220, max 400)." },
                                ["open_after"] = new JsonObject { ["type"] = "boolean", ["description"] = "For write_text_file: open the saved file in editor right after writing." },
                                ["wait_ms"] = new JsonObject { ["type"] = "integer" },
                                ["timeout_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Max wait ms for wait_for_screen_change (default 12000; wakes immediately on visual change at $0 cost)." },
                                ["description"] = new JsonObject { ["type"] = "string" }
                            },
                            ["required"] = new JsonArray("type")
                        }
                    }
                },
                ["required"] = new JsonArray("actions")
            }
        });

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "request_regional_zoom",
            ["description"] = "Request a high-resolution crop around (x, y) to inspect tiny text, board squares, or controls clearly before clicking. Set show_grid=true to overlay a clean 100px pixel-coordinate ruler on the crop image for +-2px clicking precision.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["x"] = new JsonObject { ["type"] = "integer" },
                    ["y"] = new JsonObject { ["type"] = "integer" },
                    ["width"] = new JsonObject { ["type"] = "integer" },
                    ["height"] = new JsonObject { ["type"] = "integer" },
                    ["show_grid"] = new JsonObject { ["type"] = "boolean", ["description"] = "Overlay lightweight 100px pixel ruler lines on the returned crop image for +-2px precision (great for chessboards, small icons, grids, sliders)." }
                },
                ["required"] = new JsonArray("x", "y")
            }
        });

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "capture_temporal_events",
            ["description"] = "Watch a screen region locally at ~20 FPS ($0 cost) to capture fleeting visual events (flashing sequence/memory tiles, disappearing Windows toasts/error pop-ups, quick animations) into ONE numbered Storyboard image + chronological click=(x,y) coordinates. Optionally pass click_first_x/y to click a Start/trigger button right before recording begins!",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["x"] = new JsonObject { ["type"] = "integer", ["description"] = "ROI left X in screenshot coordinates." },
                    ["y"] = new JsonObject { ["type"] = "integer", ["description"] = "ROI top Y in screenshot coordinates." },
                    ["width"] = new JsonObject { ["type"] = "integer", ["description"] = "ROI width in screenshot coordinates." },
                    ["height"] = new JsonObject { ["type"] = "integer", ["description"] = "ROI height in screenshot coordinates." },
                    ["duration_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Watch duration in ms (600..8000, default 3500)." },
                    ["max_frames"] = new JsonObject { ["type"] = "integer", ["description"] = "Max distinct flash/change key frames to record (2..9, default 6)." },
                    ["click_first_x"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional screenshot X (>0) to click immediately before starting recording (e.g. Start button). OMIT completely if no pre-click is needed — NEVER pass 0." },
                    ["click_first_y"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional screenshot Y (>0) to click immediately before starting recording. OMIT completely if no pre-click is needed — NEVER pass 0." },
                    ["click_sequence_before_watch"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "For multi-level sequence memory: click this ordered list of [{x,y}, ...] answer tiles locally (~75ms apart) and IMMEDIATELY start recording the next level's flashes with 0ms cloud gap!",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["x"] = new JsonObject { ["type"] = "integer" },
                                ["y"] = new JsonObject { ["type"] = "integer" }
                            },
                            ["required"] = new JsonArray("x", "y")
                        }
                    }
                },
                ["required"] = new JsonArray("x", "y", "width", "height")
            }
        });

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "escalate_to_terra",
            ["description"] = "Escalate only after different methods failed to resolve a genuine obstacle.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["reason"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("reason")
            }
        });

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "mark_task_complete",
            ["description"] = "Call only after verifying the user's goal is achieved (or when honestly reporting a partial/failed blocker). CRITICAL: 'summary' IS the final message shown directly to the user! Set 'outcome' honestly ('completed' ONLY if verified complete; 'partial', 'failed', or 'unverified' if anything could not be completed or verified). For research, news, price, analysis, or reading tasks, NEVER write a vague 1-line status — ALWAYS put COMPLETE, bullet-pointed verified findings inside 'summary'!",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "Complete user-facing final report/answer with all verified findings, numbers, bullets, and source names (NOT a vague meta-status!)." },
                    ["outcome"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("completed", "partial", "failed", "unverified"),
                        ["description"] = "Honest verification status: 'completed' only when fully verified; 'partial', 'failed', or 'unverified' when incomplete or blocked."
                    }
                },
                ["required"] = new JsonArray("summary")
            }
        });

        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = "save_memory",
            ["description"] = "Save a lasting user preference, fact, or helpful note into persistent local memory.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["topic"] = new JsonObject { ["type"] = "string" },
                    ["content"] = new JsonObject { ["type"] = "string" },
                    ["keywords"] = new JsonObject { ["type"] = "string" }
                },
                ["required"] = new JsonArray("topic", "content")
            }
        });

        return tools;
    }

    internal static bool IsPolicyRejectionError(string? errorCode, string? errorMessage)
    {
        if (!string.IsNullOrWhiteSpace(errorCode) &&
            (errorCode.Equals("invalid_prompt", StringComparison.OrdinalIgnoreCase) ||
             errorCode.Equals("content_filter", StringComparison.OrdinalIgnoreCase) ||
             errorCode.Equals("content_policy_violation", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (!string.IsNullOrWhiteSpace(errorMessage) &&
            (errorMessage.Contains("invalid_prompt", StringComparison.OrdinalIgnoreCase) ||
             errorMessage.Contains("violating our usage policy", StringComparison.OrdinalIgnoreCase) ||
             errorMessage.Contains("content_filter", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static string? TryExtractJsonErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var node = JsonNode.Parse(body);
            return node?["error"]?["code"]?.GetValue<string>()
                ?? node?["code"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private static string FormatFriendlyApiError(int code, string body)
    {
        var safe = DpapiSecretStore.RedactSecrets(body);
        return code switch
        {
            401 => "Invalid OpenAI API key (HTTP 401). Please update your key in Settings.",
            402 => "Insufficient OpenAI API balance/billing (HTTP 402).",
            403 => $"Model or endpoint access denied (HTTP 403): {Truncate(safe, 240)}",
            404 => $"Requested OpenAI model/endpoint not found (HTTP 404): {Truncate(safe, 240)}",
            429 => "OpenAI rate limit reached (HTTP 429). Retrying briefly.",
            >= 500 => $"OpenAI server error (HTTP {code}).",
            _ => $"OpenAI API error (HTTP {code}): {Truncate(safe, 240)}"
        };
    }

    internal static string FormatFriendlyNetworkError(string? rawError, string? uiLanguage = "en")
    {
        var safe = DpapiSecretStore.RedactSecrets(rawError ?? string.Empty);

        if (safe.Contains("Bilinen böyle bir ana bilgisayar yok", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("No such host is known", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("NameResolutionFailure", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("nodename nor servname", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("network is unreachable", StringComparison.OrdinalIgnoreCase))
        {
            return Localization.LocalizationService.GetForLanguage(uiLanguage, "msg_net_offline");
        }

        if (safe.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("zaman aşımı", StringComparison.OrdinalIgnoreCase))
        {
            return Localization.LocalizationService.GetForLanguage(uiLanguage, "msg_net_timeout");
        }

        if (safe.Contains("actively refused", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            safe.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase))
        {
            return Localization.LocalizationService.GetForLanguage(uiLanguage, "msg_net_interrupted");
        }

        return safe.Length > 0 ? Truncate(safe, 240) : Localization.LocalizationService.GetForLanguage(uiLanguage, "msg_net_generic");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
