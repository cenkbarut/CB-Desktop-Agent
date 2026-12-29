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

    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;
        return System.Text.RegularExpressions.Regex.Replace(
            input,
            @"sk-[A-Za-z0-9_\-]{12,}",
            "sk-[REDACTED]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));
    }
}
