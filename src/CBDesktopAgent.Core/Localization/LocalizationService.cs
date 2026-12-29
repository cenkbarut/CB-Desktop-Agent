using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace CBDesktopAgent.Core.Localization;

public sealed record LanguageOption(string Code, string NativeName, string EnglishName, bool IsRtl);

/// <summary>
/// Extensible JSON-backed localization service supporting 12 priority languages
/// (TR, EN, DE, FR, ES, IT, PT, RU, HY, AR, ZH, JA) + external user-dropped locale JSON files.
/// UI language and AI command language are managed independently.
/// </summary>
public sealed class LocalizationService
{
    public static readonly IReadOnlyList<LanguageOption> SupportedLanguages = new List<LanguageOption>
    {
        new("tr", "Türkçe", "Turkish", false),
        new("en", "English", "English", false),
        new("de", "Deutsch", "German", false),
        new("fr", "Français", "French", false),
        new("es", "Español", "Spanish", false),
        new("it", "Italiano", "Italian", false),
        new("pt", "Português", "Portuguese", false),
        new("ru", "Русский", "Russian", false),
        new("hy", "Հայերեն", "Armenian", false),
        new("ar", "العربية", "Arabic", true),
        new("zh", "中文", "Chinese", false),
        new("ja", "日本語", "Japanese", false),
    };

    private Dictionary<string, string> _current = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _fallbackEn = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, string>> CachedLocales = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Thread-safe, zero-allocation cached localized string lookup for any of the 12 supported languages
    /// (with clean English fallback for unknown codes — NEVER falls back to Turkish for non-Turkish users!).
    /// </summary>
    public static string GetForLanguage(string? languageCode, string key)
    {
        var code = NormalizeLanguageCode(languageCode);
        var dict = CachedLocales.GetOrAdd(code, LoadLocaleDictionary);
        if (dict.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            return val;
        var en = CachedLocales.GetOrAdd("en", LoadLocaleDictionary);
        return en.TryGetValue(key, out var fb) && !string.IsNullOrEmpty(fb) ? fb : key;
    }

    public static string FormatForLanguage(string? languageCode, string key, params object[] args)
    {
        var template = GetForLanguage(languageCode, key);
        try { return args.Length > 0 ? string.Format(template, args) : template; }
        catch { return template; }
    }

    public static string NormalizeLanguageCode(string? code)
    {
        var norm = (code ?? "en").Trim().ToLowerInvariant();
        if (norm.Length > 2 && norm.Contains('-')) norm = norm[..2];
        return SupportedLanguages.Any(l => l.Code == norm) ? norm : "en";
    }

    public string CurrentLanguageCode { get; private set; } = "en";
    public bool IsRightToLeft => SupportedLanguages.FirstOrDefault(l => l.Code == CurrentLanguageCode)?.IsRtl ?? false;
    public System.Windows.FlowDirection CurrentFlowDirection => IsRightToLeft ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;

    public event Action<string>? LanguageChanged;

    public LocalizationService(string? initialLanguageCode = null)
    {
        _fallbackEn = LoadLocaleDictionary("en");
        SetLanguage(string.IsNullOrWhiteSpace(initialLanguageCode) ? "en" : initialLanguageCode);
    }

    public void SetLanguage(string code)
    {
        var normalized = (code ?? "en").Trim().ToLowerInvariant();
        if (normalized.Length > 2 && normalized.Contains('-'))
            normalized = normalized[..2];

        var dict = LoadLocaleDictionary(normalized);
        if (dict.Count == 0 && normalized != "en")
        {
            normalized = "en";
            dict = _fallbackEn;
        }

        _current = dict;
        CurrentLanguageCode = normalized;
        LanguageChanged?.Invoke(normalized);
    }

    public string Get(string key)
    {
        if (_current.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            return val;
        if (_fallbackEn.TryGetValue(key, out var fb) && !string.IsNullOrEmpty(fb))
            return fb;
        return key;
    }

    public string this[string key] => Get(key);

    public static Dictionary<string, string> LoadLocaleDictionary(string code)
    {
        // First allow extensible external JSON overrides in LocalAppData\CBDesktopAgent\locales\<code>.json
        try
        {
            var extPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CBDesktopAgent", "locales", $"{code}.json");
            if (File.Exists(extPath))
            {
                var extJson = File.ReadAllText(extPath);
                var extDict = JsonSerializer.Deserialize<Dictionary<string, string>>(extJson);
                if (extDict != null && extDict.Count > 0)
                    return new Dictionary<string, string>(extDict, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }

        // Load embedded resource locale JSON
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($".{code}.json", StringComparison.OrdinalIgnoreCase));
        if (resName == null)
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream == null)
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        return new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
    }
}
