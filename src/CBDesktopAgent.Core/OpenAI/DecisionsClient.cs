using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Core.OpenAI;

public sealed record DecisionQuestion(
    string Type, // predicate, choice, score
    string Name,
    string Instructions,
    List<(string Value, string Description)>? Choices = null,
    List<(int Value, string Label)>? Levels = null);

public sealed record DecisionAnswer(
    string Type,
    string Name,
    double? Probability,
    string? Choice,
    double? Confidence,
    double? Score);

public sealed record DecisionsApiResult(
    bool Success,
    Dictionary<string, DecisionAnswer> Answers,
    long LatencyMs,
    string? ErrorMessage = null);

/// <summary>
/// Client for OpenAI POST /v1/decisions (model: gpt-6-luna).
/// Provides ultra-low-latency structured routing, intent classification, screen-change evaluation,
/// escalation decisions, risk gating, and memory-save evaluation.
/// </summary>
public sealed class DecisionsClient
{
    private readonly HttpClient _http;
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly CostBudgetTracker _budget;

    public DecisionsClient(HttpClient http, AppSettings settings, DpapiSecretStore secrets, CostBudgetTracker budget)
    {
        _http = http;
        _settings = settings;
        _secrets = secrets;
        _budget = budget;
    }

    public async Task<DecisionsApiResult> EvaluateAsync(
        string inputEvidence,
        IReadOnlyList<DecisionQuestion> questions,
        string taskId,
        byte[]? optionalImageJpeg = null,
        CancellationToken ct = default)
    {
        var apiKey = _secrets.LoadApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new DecisionsApiResult(false, new(), 0, "OpenAI API key is not configured.");

        using var reservation = _budget.TryReserve(0.0005m, out var budgetErr);
        if (reservation == null)
            return new DecisionsApiResult(false, new(), 0, budgetErr);

        var sw = Stopwatch.StartNew();

        var qArray = new JsonArray();
        foreach (var q in questions)
        {
            var qObj = new JsonObject
            {
                ["type"] = q.Type,
                ["name"] = q.Name,
                ["instructions"] = q.Instructions
            };
            if (q.Type == "choice" && q.Choices != null)
            {
                var cArr = new JsonArray();
                foreach (var (val, desc) in q.Choices)
                    cArr.Add(new JsonObject { ["value"] = val, ["description"] = desc });
                qObj["choices"] = cArr;
            }
            else if (q.Type == "score" && q.Levels != null)
            {
                var lArr = new JsonArray();
                foreach (var (val, label) in q.Levels)
                    lArr.Add(new JsonObject { ["value"] = val, ["label"] = label });
                qObj["levels"] = lArr;
            }
            qArray.Add(qObj);
        }

        JsonNode inputNode;
        if (optionalImageJpeg != null && optionalImageJpeg.Length > 0)
        {
            inputNode = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "input_text", ["text"] = inputEvidence },
                        new JsonObject
                        {
                            ["type"] = "input_image",
                            ["image_url"] = $"data:image/jpeg;base64,{Convert.ToBase64String(optionalImageJpeg)}"
                        }
                    }
                }
            };
        }
        else
        {
            inputNode = JsonValue.Create(inputEvidence)!;
        }

        var payload = new JsonObject
        {
            ["model"] = _settings.DecisionsModelId,
            ["input"] = inputNode,
            ["questions"] = qArray
        };

        try
        {
            // Enforce a crisp 2.5s per-request ceiling so a transient OpenAI Decisions stall NEVER freezes mid-task steering for 14+ seconds!
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2500);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_settings.OpenAiBaseUrl.TrimEnd('/')}/decisions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DecisionsApiResult(false, new(), sw.ElapsedMilliseconds,
                    $"Decisions API HTTP {(int)resp.StatusCode}: {DpapiSecretStore.RedactSecrets(body)}");
            }

            var doc = JsonNode.Parse(body);
            var answers = new Dictionary<string, DecisionAnswer>(StringComparer.OrdinalIgnoreCase);

            if (doc?["answers"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    if (node == null) continue;
                    string name = node["name"]?.GetValue<string>() ?? "";
                    string type = node["type"]?.GetValue<string>() ?? "";
                    answers[name] = new DecisionAnswer(
                        Type: type,
                        Name: name,
                        Probability: node["probability"]?.GetValue<double>(),
                        Choice: node["choice"]?.GetValue<string>(),
                        Confidence: node["confidence"]?.GetValue<double>(),
                        Score: node["score"]?.GetValue<double>());
                }
            }

            if (doc?["usage"] is JsonObject u)
            {
                _budget.RecordUsage(new UsageRecord
                {
                    ModelId = _settings.DecisionsModelId,
                    Endpoint = "/v1/decisions",
                    TaskId = taskId,
                    InputTokens = u["input_tokens"]?.GetValue<long>() ?? 0,
                    CachedInputTokens = u["input_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0,
                    CacheWriteTokens = u["input_tokens_details"]?["cache_write_tokens"]?.GetValue<long>() ?? 0,
                    OutputTokens = u["output_tokens"]?.GetValue<long>() ?? 0,
                    ReasoningTokens = u["output_tokens_details"]?["reasoning_tokens"]?.GetValue<long>() ?? 0,
                    LatencyMs = sw.ElapsedMilliseconds
                });
            }

            return new DecisionsApiResult(true, answers, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DecisionsApiResult(false, new(), sw.ElapsedMilliseconds, DpapiSecretStore.RedactSecrets(ex.Message));
        }
    }
}
