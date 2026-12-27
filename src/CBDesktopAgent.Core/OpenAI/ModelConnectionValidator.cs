using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;

namespace CBDesktopAgent.Core.OpenAI;

/// <summary>
/// Validates the user's BYOK OpenAI API key and verifies model/endpoint accessibility
/// during First-Run Setup Wizard and Settings without causing unnecessary API charges.
/// </summary>
public sealed class ModelConnectionValidator
{
    private readonly HttpClient _http;
    private readonly AppSettings _settings;

    public ModelConnectionValidator(HttpClient http, AppSettings settings)
    {
        _http = http;
        _settings = settings;
    }

    public async Task<ModelValidationResult> ValidateAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ModelValidationResult { KeyValid = false, ErrorMessage = "API key is empty." };

        var warnings = new List<string>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_settings.OpenAiBaseUrl.TrimEnd('/')}/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                string err = code == 401
                    ? "Invalid OpenAI API key (HTTP 401)."
                    : $"OpenAI connection failed (HTTP {code}): {DpapiSecretStore.RedactSecrets(body[..Math.Min(body.Length, 200)])}";
                return new ModelValidationResult { KeyValid = false, ErrorMessage = err };
            }

            var doc = JsonNode.Parse(body);
            var availableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc?["data"] is JsonArray arr)
            {
                foreach (var m in arr)
                {
                    var id = m?["id"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(id)) availableIds.Add(id);
                }
            }

            bool hasRealtime = availableIds.Contains(_settings.RealtimeModelId) || availableIds.Any(x => x.StartsWith("gpt-realtime", StringComparison.OrdinalIgnoreCase));
            bool hasLuna = availableIds.Contains(_settings.DefaultComputerUseModelId);
            bool hasTerra = availableIds.Contains(_settings.AdvancedComputerUseModelId);
            bool hasDecisions = hasLuna;

            if (!hasRealtime) warnings.Add($"Model '{_settings.RealtimeModelId}' not listed on this account.");
            if (!hasLuna) warnings.Add($"Model '{_settings.DefaultComputerUseModelId}' not listed on this account.");
            if (!hasTerra) warnings.Add($"Model '{_settings.AdvancedComputerUseModelId}' not listed on this account.");

            return new ModelValidationResult
            {
                KeyValid = true,
                RealtimeAccessible = hasRealtime,
                DecisionsAccessible = hasDecisions,
                LunaAccessible = hasLuna,
                TerraAccessible = hasTerra,
                Warnings = warnings,
                Summary = warnings.Count == 0
                    ? "API key verified. All required CB Desktop Agent models are accessible."
                    : $"API key verified with {warnings.Count} model availability note(s)."
            };
        }
        catch (HttpRequestException ex)
        {
            return new ModelValidationResult { KeyValid = false, ErrorMessage = $"Network error: {ex.Message}" };
        }
        catch (TaskCanceledException)
        {
            return new ModelValidationResult { KeyValid = false, ErrorMessage = "Connection timed out." };
        }
        catch (Exception ex)
        {
            return new ModelValidationResult { KeyValid = false, ErrorMessage = DpapiSecretStore.RedactSecrets(ex.Message) };
        }
    }
}
