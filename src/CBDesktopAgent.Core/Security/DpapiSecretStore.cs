using System.Security.Cryptography;
using System.Text;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Security;

/// <summary>
/// Stores and retrieves the user's OpenAI API key encrypted with Windows DPAPI (CurrentUser scope).
/// Never writes plaintext keys to logs, settings, or memory files.
/// </summary>
public sealed class DpapiSecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CBDesktopAgent.v1.CenkBarut.DPAPI.Entropy");
    private readonly string _secretFilePath;

    public DpapiSecretStore(string? rootDir = null)
    {
        var dir = rootDir ?? AppSettings.GetAppDataRoot();
        Directory.CreateDirectory(dir);
        _secretFilePath = Path.Combine(dir, "openai_key.dpapi");
    }

    public bool HasApiKey() => File.Exists(_secretFilePath) && new FileInfo(_secretFilePath).Length > 0;

    public void SaveApiKey(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty.", nameof(apiKey));

        var trimmed = apiKey.Trim();
        var plainBytes = Encoding.UTF8.GetBytes(trimmed);
        try
        {
            var protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
            var tmp = _secretFilePath + ".tmp";
            File.WriteAllBytes(tmp, protectedBytes);
            File.Move(tmp, _secretFilePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public string? LoadApiKey()
    {
        if (!HasApiKey())
            return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(_secretFilePath);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch
        {
            return null;
        }
    }

    public void DeleteApiKey()
    {
        if (File.Exists(_secretFilePath))
            File.Delete(_secretFilePath);
    }

    public string GetMaskedPreview()
    {
        var key = LoadApiKey();
        if (string.IsNullOrEmpty(key))
            return string.Empty;
        if (key.Length <= 10)
            return "****";
        return $"{key[..5]}...{key[^4..]}";
    }

    private static readonly TimeSpan RedactTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly (System.Text.RegularExpressions.Regex Pattern, string Replacement)[] SecretPatterns =
    {
        (new(@"sk-[A-Za-z0-9_\-]{12,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "sk-[REDACTED]"),
        (new(@"\bBearer\s+[A-Za-z0-9\-._~+/]+=*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "Bearer [REDACTED]"),
        (new(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "[REDACTED_GH_TOKEN]"),
        (new(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "[REDACTED_AWS_KEY]"),
        (new(@"\bAIza[0-9A-Za-z\-_]{20,}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "[REDACTED_GOOGLE_KEY]"),
        (new(@"\bxox[baprs]-[0-9A-Za-z\-]{10,}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "[REDACTED_SLACK_TOKEN]"),
        (new(@"\beyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled, RedactTimeout), "[REDACTED_JWT]")
    };

    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;
        string current = input;
        foreach (var (pattern, replacement) in SecretPatterns)
        {
            try
            {
                current = pattern.Replace(current, replacement);
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return "[REDACTED_ON_TIMEOUT]";
            }
        }
        return current;
    }
}
