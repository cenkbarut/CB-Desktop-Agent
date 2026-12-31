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

    public static string GetLanguageDisplayName(string? code)
    {
        var norm = NormalizeLanguageCode(code);
        var opt = SupportedLanguages.FirstOrDefault(l => l.Code == norm);
        return opt != null ? $"{opt.EnglishName} ({opt.NativeName})" : "English";
    }

    private static readonly Dictionary<string, HashSet<string>> LatinLanguageVocab = new(StringComparer.Ordinal)
    {
        ["tr"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "ve", "bir", "bu", "şu", "için", "ile", "ama", "fakat", "değil", "mı", "mi", "mu", "mü",
            "mısın", "misin", "musun", "müsün", "aç", "açar", "kapat", "kapatır", "dur", "durdur", "iptal",
            "evet", "hayır", "tamam", "lütfen", "bak", "bakayım", "bakalım", "aşağı", "yukarı", "kaydır", "iner",
            "çık", "çıkar", "ses", "sesi", "sesini", "kıs", "kısar", "yükselt", "sessiz", "ekran", "ekranda", "ne",
            "nasıl", "niye", "neden", "nerede", "hangi", "tıkla", "yaz", "yazar", "ara", "araştır", "bul", "sekme",
            "sekmeyi", "pencere", "geri", "ileri", "yenile", "hızlı", "daha", "biraz", "oyna", "testi",
            "yap", "yapar", "başla", "devam", "bırak", "vazgeçtim", "onaylıyorum", "onayla", "kanka", "oğlum",
            "kontrol", "et", "rapor", "raporu", "dosya", "dosyayı", "eksik", "oku", "okur", "getir", "göster",
            "anlat", "özetle", "seç", "bas", "indir", "büyüt", "küçült", "çalıştır", "oyun", "satranç", "müzik",
            "bilgisayar", "sistem", "burada", "şurada", "bunu", "şunu", "onu", "bana", "sana", "ben", "sen",
            "var", "yok", "gibi", "kadar", "sonra", "önce", "hemen", "merhaba", "selam", "teşekkür", "nedir"
        },
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "this", "that", "what", "why", "how", "where", "which", "who",
            "please", "open", "close", "stop", "cancel", "yes", "no", "scroll", "down", "up", "top", "bottom",
            "volume", "mute", "unmute", "louder", "quieter", "click", "type", "write", "search", "find",
            "screen", "window", "tab", "tabs", "back", "forward", "refresh", "reload", "faster", "slower",
            "play", "pause", "resume", "continue", "start", "finish", "test", "confirm", "approve", "decline",
            "check", "read", "save", "delete", "copy", "paste", "undo", "move", "mouse", "cursor", "away",
            "hello", "thanks", "thank", "can", "you", "your", "show", "tell", "explain", "summarize", "do", "make"
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "der", "die", "das", "und", "für", "mit", "nicht", "bitte", "öffne", "öffnen", "schließe", "schließen",
            "stopp", "halt", "abbrechen", "ja", "nein", "lauter", "leiser", "stumm", "zurück", "vorwärts",
            "aktualisieren", "scrollen", "runterscrollen", "hochscrollen", "klicken", "suchen", "bildschirm",
            "fenster", "schneller", "langsamer", "spielen", "pause", "pausieren", "bestätigen", "was", "wie", "warum", "hallo", "danke"
        },
        ["fr"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "le", "la", "les", "et", "pour", "avec", "pas", "bonjour", "merci", "ouvre", "ouvrir", "ferme", "fermer",
            "arrête", "arrêtez", "annuler", "oui", "non", "retour", "avancer", "actualiser", "descendre", "monter",
            "baisse", "baisser", "monte", "monter", "muet", "cliquer", "chercher", "écran", "fenêtre",
            "onglet", "plus", "vite", "joue", "jouer", "confirmer", "quoi", "comment", "pourquoi"
        },
        ["es"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "el", "los", "las", "con", "hola", "gracias", "abre", "cierra", "cerrar",
            "detente", "detener", "sí", "bajar", "baja", "subir", "volumen", "atrás",
            "adelante", "actualizar", "pantalla", "ventana", "pestaña", "buscar", "clic", "juega",
            "cómo", "qué", "rápido", "poco", "pero", "también", "ahora"
        },
        ["it"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "il", "lo", "gli", "per", "con", "ciao", "grazie", "apri", "aprire", "chiudi", "chiudere",
            "ferma", "fermati", "annulla", "sì", "scorri", "giù", "su", "alza", "abbassa", "muto",
            "indietro", "avanti", "aggiorna", "schermo", "finestra", "scheda", "cerca", "gioca", "conferma", "come", "cosa", "perché"
        },
        ["pt"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "os", "olá", "obrigado", "abra", "feche", "fechar", "pare", "parar",
            "sim", "não", "rolar", "role", "baixo", "cima", "aumentar", "diminuir", "voltar",
            "avançar", "atualizar", "tela", "janela", "aba", "pesquisar", "jogue", "você", "pouco", "agora", "tudo", "fazer", "está"
        }
    };

    /// <summary>
    /// Fast (&lt;0.1 ms, $0) script + lexical utterance language detector across all 12 supported languages.
    /// Returns fallbackLang only when the utterance is script/language-ambiguous (e.g. "OK", "YouTube", "123").
    /// </summary>
    public static string DetectLanguageFromUtterance(string? text, string? fallbackLang = "en")
    {
        var fallback = NormalizeLanguageCode(fallbackLang);
        if (string.IsNullOrWhiteSpace(text)) return fallback;

        text = System.Text.RegularExpressions.Regex.Replace(text.Normalize().Replace('’', '\''),
            @"(?:https?://|www\.)[^\s]+|\b(?:[\p{L}\d-]+\.)+(?:com|org|net|io|edu|gov|dev|co)(?=\b|/)(?:/[^\s]*)?",
            " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        int kana = 0, han = 0, arabic = 0, armenian = 0, cyrillic = 0;
        int trUnique = 0, deUnique = 0, esUnique = 0, ptUnique = 0, frUnique = 0;

        foreach (char ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u309F') || (ch >= '\u30A0' && ch <= '\u30FF')) kana++;
            else if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF')) han++;
            else if (ch >= '\u0600' && ch <= '\u06FF') arabic++;
            else if (ch >= '\u0530' && ch <= '\u058F') armenian++;
            else if (ch >= '\u0400' && ch <= '\u04FF') cyrillic++;
            else if (ch is 'ğ' or 'Ğ' or 'ş' or 'Ş' or 'ı' or 'İ') trUnique++;
            else if (ch == 'ß') deUnique++;
            else if (ch is 'ñ' or 'Ñ' or '¿' or '¡') esUnique++;
            else if (ch is 'ã' or 'Ã' or 'õ' or 'Õ') ptUnique++;
            else if (ch is 'œ' or 'Œ' or 'ê') frUnique++;
        }

        if (kana > 0) return "ja";
        if (han > 0) return "zh";
        if (arabic >= 2) return "ar";
        if (armenian >= 2) return "hy";
        if (cyrillic >= 2) return "ru";

        var scores = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["tr"] = trUnique * 4,
            ["en"] = 0,
            ["de"] = deUnique * 4,
            ["fr"] = frUnique * 3,
            ["es"] = esUnique * 4,
            ["it"] = 0,
            ["pt"] = ptUnique * 4
        };

        var tokens = System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}']+");
        var distinctTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match m in tokens)
        {
            var tok = m.Value.Trim('\'');
            if (tok.Length == 0) continue;
            // Strip Turkish apostrophe suffix ("youtube'u" -> "youtube")
            int apo = tok.IndexOf('\'');
            if (apo > 1)
            {
                var suffix = tok[(apo + 1)..];
                if (suffix is "ı" or "i" or "u" or "ü" or "yı" or "yi" or "yu" or "yü" or "da" or "de" or "ta" or "te" or "dan" or "den" or "tan" or "ten" or "a" or "e" or "ya" or "ye" or "ın" or "in" or "un" or "ün" or "nın" or "nin" or "nun" or "nün")
                    scores["tr"] += 3;
                tok = tok[..apo];
            }
            if (!distinctTokens.Add(tok)) continue;
            foreach (var kv in LatinLanguageVocab)
            {
                if (kv.Value.Contains(tok))
                    scores[kv.Key] += 2;
            }
        }

        string bestLang = fallback;
        int bestScore = 0;
        int secondScore = 0;
        foreach (var kv in scores)
        {
            if (kv.Value > bestScore)
            {
                secondScore = bestScore;
                bestScore = kv.Value;
                bestLang = kv.Key;
            }
            else if (kv.Value > secondScore)
            {
                secondScore = kv.Value;
            }
        }

        // If tied, prefer fallback if it's one of the tied leaders
        if (bestScore == 0) return fallback;
        if (bestScore <= secondScore || (bestLang != fallback && bestScore <= 2 &&
            LatinLanguageVocab.TryGetValue(bestLang, out var winningVocab) &&
            distinctTokens.Where(winningVocab.Contains).All(token =>
                token is "test" or "start" or "ok" or "click" or "pdf" or "excel" or "link" or "video")))
            return fallback;
        return bestLang;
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
