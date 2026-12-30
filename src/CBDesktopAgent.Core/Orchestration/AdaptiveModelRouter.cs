using System.Text.RegularExpressions;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Core.Orchestration;

public enum MidTaskSpeechAction
{
    IgnoreNoise,
    SteerActiveTask,
    ParallelChat,
    ReplaceNewTask,
    StopAndAcknowledge,
    Clarify
}

/// <summary>
/// Adaptive Model Router implementing Paths A-F + Decisions API Multitasking & Low-Confidence Noise Gates.
/// - Uses Decisions API (/v1/decisions, gpt-6-luna) where judgment truly matters:
///   1. Filtering accidental noise / low-confidence mumbling (never acts unless clearly commanded!).
///   2. Active-task multitasking classification (steer vs parallel chat vs replace vs ignore).
///   3. Ambiguous command routing (Path E).
/// </summary>
public sealed class AdaptiveModelRouter
{
    private readonly AppSettings _settings;
    private readonly LocalFastPathExecutor _localFast;
    private readonly DecisionsClient _decisions;
    private readonly MemoryStore _memory;

    private static readonly Regex ComplexIndicators = new(
        @"\b(kurulum sihirbazı|installer|wizard|excel.*makro|birden fazla|adım adım|compare|karşılaştır|scrape|tablo doldur|form doldur|otomasyon|workflow|troubleshoot|hata ayıkla|debug|karmaşık|complex|multi-step|all files|tüm dosyaları)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ChatOnlyIndicators = new(
        @"(^(alo|merhaba|selam|selamün\s*aleyküm|selamın\s*aleyküm|günaydın|iyi akşamlar|nasılsın|iyi misin|nasıl gidiyor|teşekkür|sağ ol|hello|hi|hey|thanks|thank you|hallo|guten\s+tag|danke|bonjour|salut|merci|hola|gracias|ciao|grazie|olá|obrigado|привет|здравствуй|спасибо|բարև|շնորհակալություն|dinliyor musun|oradasın mı|burada mısın|beni duyuyor musun|cevap ver|ne görüyorsun|şu an ne görüyorsun|ekranda ne var|ekranda ne görüyorsun|what do you see|explain|açıkla|nedir|neden|kimdir|özetle|summarize|translate|e hadi)\b|^(?:مرحبا|أهلا|أهلاً|شكرا|شكراً|你好|您好|谢谢|こんにちは|おはよう|こんばんは|ありがとう)|\b(hafızanda|neleri hatırlıyorsun|beni hatırlıyor musun|hafızan var mı|dinliyor musun|burada mısın|cevap verecek misin)\b|\b(?:ingilizceye|türkçeye|almancaya|fransızcaya|ispanyolcaya|italyancaya|rusçaya|arapçaya|japoncaya|çinceye|diline|metni|yazıyı|cümleyi)\s+çevir\w*\b|\bçevir\w*\s+(?:ingilizce|türkçe|almanca|fransızca|ispanyolca|rusça|arapça)\w*\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsLanguageTranslationRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text.Trim(),
            @"(?i)(?:\btranslate\b|\b(?:ingilizceye|türkçeye|almancaya|fransızcaya|ispanyolcaya|italyancaya|rusçaya|arapçaya|japoncaya|çinceye|diline|metni|yazıyı|cümleyi|bunu\s+(?:ingilizce|türkçe|almanca|fransızca)\w*)\s+çevir\w*\b|\bçevir\w*\s+(?:ingilizce|türkçe|almanca|fransızca|ispanyolca|rusça|arapça)\w*\b)",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(120));
    }

    private static readonly Regex RoutineDesktopIndicators = new(
        @"(?:\b(tıkla\w*|click\w*|yaz\w*|type|çiz\w*|çizgi|çizim|ekle\w*|işaretle\w*|belirt\w*|draw|mark|sil\w*|delete|seç\w*|select|kaydet\w*|save|klasör\w*|folder|dosya\w*|file|not defteri|notepad|tarayıcı\w*|browser|sekme\w*|tab|ara|arat\w*|araştır\w*|search|scroll|kaydır\w*|aşağı\s+in\w*|indir\w*|yukarı\s+çık\w*|yorumlar\w*|pencere\w*|window|büyüt\w*|küçült\w*|kopyala\w*|copy|yapıştır\w*|paste|aç|açar\s*mısın|açıyor\s*musun|açıp|open|kapat\w*|close|gönder\w*|send|mail|e-posta|mesaj\w*|message|beğen\w*|profil\w*|chrome|brave|firefox|youtube|chess|tradingview|gocharting|gir\w*|geç\w*|gelir\s*misin|sürükle\w*|taşı\w*|doldur\w*|düzenle\w*|güncelle\w*|değiştir\w*|sırala\w*|filtrele\w*|bas\w*|başla\w*|oluştur\w*|kur\w*|yükle\w*|devam\s+et\w*|devam\s+eder\s*misin|tamamla\w*|bitir\w*|tekrar\s+dene\w*|oyna\w*|kazan\w*|hamle|daha\s+hızlı|hızlan\w*|dur\s+diyene\s+kadar|tüm\s+testler\w*|bütün\s+testler\w*|hepsini\s+yap\w*|testleri\s+yap\w*|testi\s+yap\w*|bu\s+testi|yapar\s*mısın|çöz\w*|kontrol\s+et\w*|bizzat\s+bak\w*|masaüstü\w*|visual\s+studio|vscode|siteye\s+gir\w*|kamera\w*|döndür\w*|nişan\w*|arkana\s+bak|etrafına\s+bak|play|win|continue|create|move|finish|upload|edit|update|sort|filter|rotate|turn\s+(?:around|left|right|camera)|aim|öffne\w*|schließ\w*|klick\w*|such\w*|ouvre|ouvrez|ferme|fermez|clique|cliquez|cherche|abre|cierra|busca|apri|chiudi|cerca|abra|feche|pesquis\w*|открой|закрой|нажми|найди|բացիր|փակիր|սեղմիր|փնտրիր)\b|افتح|أغلق|انقر|ابحث|مرر|打开|关闭|点击|搜索|滚动|输入|复制|粘贴|保存|删除|開いて|開く|閉じて|閉じる|クリック|検索|スクロール|入力|コピー|貼り付け)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AffirmativeContinuationRegex = new(
        @"^(?:(?:evet|tamam|olur|peki|hadi|kanka|abi|aynen|yes|yeah|ok|okay|sure|go\s+ahead)\b[\s,]*){1,3}(?:(?:hızlıca|hızlı|çabuk|hemen|seri|şimdi|lütfen|bakalım|ol|izin\s+veriyorum|başla\w*|devam(?:\s+et\w*)?|yap\w*|onu\s+sen\s+yap\w*|sen\s+yap\w*|yapabilirsin|ilerle\w*|start|begin|proceed|continue|do\s+it|go\s+ahead|quickly|fast|now)[\s,.!?]*){0,4}$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsAffirmativeTaskContinuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = text.Trim().TrimEnd('.', '!', '?');
        if (clean.Length == 0 || clean.Length > 72) return false;
        return AffirmativeContinuationRegex.IsMatch(clean);
    }

    private static readonly Regex ReadOnlyScreenQuestionRegex = new(
        @"(?i)\b(ne\s+var|neler\s+var|ne\s+buldun|neler\s+buldun|ne\s+yaptın|neler\s+yaptın|şu\s+ana\s+kadar\s+ne|ne\s+yazmış|ne\s+yazıyor|ne\s+diyor|kim\s+yazmış|hangi\s+sekmeler|hangi\s+tarayıcı\w*|hangi\s+sekmedeyiz|hangi\s+sayfadayız|hangi\s+uygulama\w*|kaç\s+tane|ne\s+yorumlar(?:\s+gelmiş)?|yorumlarda\s+ne\s+var|ekranda\s+ne|what\s+is\s+on|what\s+did\s+\w+\s+write|what\s+did\s+you\s+(?:find|do)|what\s+does\s+it\s+say|what\s+comments?)\b",
        RegexOptions.Compiled);

    private static readonly Regex PureCapabilityOrOpinionQuestionRegex = new(
        @"(?i)(?:\b[a-zçğıöşü]{2,}(?:abiliyor|ebiliyor)\s+muyuz\b|\b[a-zçğıöşü]{2,}(?:abildin|ebildin|abişdin|ebişdin)\s+mi\b|\b(?:hızlı|güzel|iyi|doğru|yavaş)\s+mı\s+\w+\s+sence\b|\b(?:niye|neden)\b.*\balgılanıyor\b)",
        RegexOptions.Compiled);

    private static readonly Regex MidTaskStatusQuestionRegex = new(
        @"(?i)^(?:(?:hâlâ|hala|ee|e|kanka|ya)\s+)?(?:bulamadın\s*mı|bulamadım\s*mı|bitti\s*mi|oldu\s*mu|yaptın\s*mı|neredesin|ne\s+durumdasın|ne\s+yapıyorsun|niye\s+yapamıyorsun|neyi\s+gecikmeli\s+yapıyorsun|niye\s+gecikmeli\w*|niye\s+algılamıyorsun|neden\s+algılamıyorsun|niye\s+yavaş\w*|neden\s+yavaş\w*|did\s+you\s+find|are\s+you\s+done|what\s+are\s+you\s+doing|why\s+so\s+slow)\b",
        RegexOptions.Compiled);

    // Mid-task frustrated objection to an unwanted or repeated action ("Ya niye bir daha basıyorsun?", "İkinci defa yap demedim", "Bir kere yaptın yeterli")
    // -> MUST immediately halt the faulty action loop and acknowledge naturally instead of echoing or chatting while the unwanted task keeps running!
    private static readonly Regex MidTaskFrustrationStopRegex = new(
        @"(?i)(?:^(?:hayır\s*,?\s*hayır|yok\s*,?\s*hayır|dur\s*,?\s*yanlış|no\s*,?\s*no|stop\s*,?\s*wrong|nein\s*,?\s*nein|non\s*,?\s*non|нет\s*,?\s*нет)\b|\b(?:niye|neden)\s+(?:bir\s*daha|birdaha|tekrar|yine|hâlâ|hala|sürekli|hep|ikinci(?:\s+(?:defa|kez|test\w*))?)\s+(?:bas\w*|tıkla\w*|aç\w*|kapat\w*|kaydır\w*|sil\w*|yap\w*)\b|\b(?:niye|neden)\s+(?:basıyorsun|tıklıyorsun|açtın|kapattın|kapatıyorsun|sildin|böyle\s+yapıyorsun)\b|\b(?:ikinci\s+(?:defa|kez|testi?)\s+(?:yap\s+demedim|istemedim)|bir\s+kere\s+yaptın\s+yeterli|(?:yap|aç|bas|tıkla|yeniden\s+aç|tekrar\s+aç|baştan\s+aç)\s+demedim(?:\s+(?:kanka|abi|sana))*)\b|\b(?:yanlış\s+(?:bastın|tıkladın|açtın|kapattın|yere\s+bastın|yaptın)|saçmalıyorsun|kafayı\s+yedin|sapıtıyorsun|ne\s+saçmalıyorsun)\b|\b(?:why\s+are\s+you\s+(?:clicking|pressing|closing|opening|doing)\s+(?:again|that|a\s+second)|don'?t\s+(?:do|reopen|open)\s+(?:it|that)\s+(?:again|a\s+second)|i\s+didn'?t\s+(?:say|ask|tell)\s+(?:you\s+)?to\s+(?:reopen|restart|open\s+again)|once\s+(?:was|is)\s+enough|stop\s+(?:clicking|pressing)|wrong\s+(?:button|window|tab)|warum\s+klickst|falscher\s+knopf|pourquoi\s+tu\s+cliques|mauvais\s+bouton|por\s+qu[eé]\s+haces\s+clic|bot[oó]n\s+equivocado|perch[eé]\s+clicchi|por\s+que\s+voc[eê]\s+clica|почему\s+ты\s+нажимаешь|не\s+туда|ինչու\s+ես\s+սեղմում)\b|لماذا\s+تنقر|为什么点|点错了|なんで押す|間違えた)",
        RegexOptions.Compiled);

    internal static bool IsUrgentObjectionWithCorrection(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (!Regex.IsMatch(trimmed, @"(?i)^(?:hayır\s*,?\s*hayır|dur\s*,?\s*yanlış|no\s*,?\s*no|stop\s*,?\s*wrong|nein\s*,?\s*nein|non\s*,?\s*non)\b"))
            return false;
        var rest = Regex.Replace(trimmed, @"(?i)^(?:hayır\s*,?\s*hayır|dur\s*,?\s*yanlış|no\s*,?\s*no|stop\s*,?\s*wrong|nein\s*,?\s*nein|non\s*,?\s*non)[,!.\s]*", "").Trim();
        return CountEffectiveSemanticWords(rest) >= 2 &&
               (RoutineDesktopIndicators.IsMatch(rest) || ExplicitImperativeActionRegex.IsMatch(rest) ||
                Regex.IsMatch(rest, @"(?i)\b(gel|dön|aç|kapat|çık|bırak|geri|come|go|open|close|back)\b"));
    }

    internal static bool IsMidTaskPassiveWaitNudge(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text.Trim(),
            @"(?i)\b(?:hadi\s+niye\s+(?:duruyorsun|bekliyorsun|bekliyon)|niye\s+(?:duruyorsun|duruyon|bekliyorsun|bekliyon)|on\s+saniye\s+geçti|süre\s+geçti|why\s+are\s+you\s+(?:waiting|paused|stopping)|hurry\s+up|keep\s+going)\b");
    }

    internal static bool IsMidTaskFrustrationStop(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (!MidTaskFrustrationStopRegex.IsMatch(trimmed)) return false;
        // If user objected AND immediately gave a clear corrective command ("Hayır, hayır. Kütüphaneye gel", "Yanlış bastın, geri gel"),
        // let ReplaceNewTask immediately cancel the faulty action and execute the correction!
        if (IsUrgentObjectionWithCorrection(trimmed))
            return false;
        var stripped = StripNegatedTurkishReportVerbs(trimmed);
        if (Regex.IsMatch(stripped, @"(?i)\b(?:yerine|şimdi|hadi)\s+(?:aç\w*|tıkla\w*|geri\s+gel|aşağı\s+in|yukarı\s+çık|kapat\w*)\b"))
            return false;
        return true;
    }

    private static readonly Regex ExplicitImperativeActionRegex = new(
        @"(?i)\b(tıkla\w*|click\w*|aç(?:ar\s*mısın|abilir\s*misin|ıp|\s|$)|open|kapat\w*|close|kaydır\w*|scroll|doldur\w*|fill|sil(?:er|in|\s|$)|delete|gönder\w*|send|bas(?:ar\s*mısın|\s|$)|press|seç\w*|select|düzenle\w*|edit|güncelle\w*|update|sırala\w*|sort|filtrele\w*|filter|oynat\w*|durdur\w*|yapıştır\w*|paste|kopyala\w*|copy|sürükle\w*|taşı\w*|oluştur\w*|kur\w*|yükle\w*|yazar\s*mısın|yaz(?:sana|abilir\s*misin|ıp)|type|write|gelir\s*misin|geç\w*|git)\b",
        RegexOptions.Compiled);

    private static readonly Regex ConversationalCommentaryRegex = new(
        @"(?i)(?:\b(?:helal\s+olsun|aferin|eline\s+sağlık|bravo|harikasın|süpersin|güzel\s+geçti|iyi\s+geçti|anladığım\s+kadarıyla|sıkıntı\s+yaşıyorsun|açacağım|göstereceğim|deneyeceğim|bakacağım|alacağım|geçemedik|yapamadık|yapamadım|yapamadın|boş\s*ver|boşver|bırak\s+gitsin|neyse\s+bırak|vazgeçtim|kaldın\s+sen|ama\s+neyse|görev\s+başarısız|başarısız|hatalı|yanlış\s+(?:yaptın|anladın|kapattın|açtın|tıkladın|seçtin|bastın)|sapıtıyorsun|kafayı\s+yedin|saçmalıyorsun|niye\s+böyle|niye\s+bir\s*daha\s+bas\w*|niye\s+kapatıyorsun|niye\s+algılamıyorsun|neyi\s+gecikmeli\s+yapıyorsun|ne\s+alaka|neyi\s+yanlış\s+anlıyorsun|never\s*mind|forget\s+it|leave\s+it|drop\s+it|task\s+failed|you\s+didn'?t|that\s+was\s+wrong|why\s+are\s+you\s+clicking)\b)",
        RegexOptions.Compiled);

    // Strip negated Turkish/English report verbs ("kapatmadı", "açmadı", "yapmadı", "didn't close")
    // before checking affirmative RoutineDesktopIndicators so post-task failure critiques NEVER launch new rogue actions!
    private static readonly Regex NegatedTurkishReportVerbRegex = new(
        @"(?i)\b(?:[a-zçğıöşü]{2,}(?:madı\w*|medi\w*|mamış\w*|memiş\w*|mıyor\w*|miyor\w*|muyor\w*|müyor\w*)|(?:didn'?t|did\s+not|failed\s+to)\s+[a-z]{2,})\b",
        RegexOptions.Compiled);

    internal static string StripNegatedTurkishReportVerbs(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : NegatedTurkishReportVerbRegex.Replace(text, " ");

    internal static bool IsVagueCutOffUtterance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = Regex.Replace(text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?'), @"\s+", " ");
        // Catch cut-off "bir şey yap(ma)" or "ben bildiriyorum, bir şey yap" with no actual target/app!
        return Regex.IsMatch(clean, @"^(?:(?:ben\s+)?bildiriyorum[, ]+)?(?:bir\s+şey|bi\s*şey|bişey)\s+yap$");
    }

    internal static bool IsConversationalCommentary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (IsVagueCutOffUtterance(trimmed)) return true;
        if (!ConversationalCommentaryRegex.IsMatch(trimmed)) return false;
        // Strip negated past/progressive verbs first ("kapatmadı" is NOT an imperative "kapat"!)
        var stripped = StripNegatedTurkishReportVerbs(trimmed);
        // If user ALSO gave an explicit imperative or alternative-seeking command ("boş ver, Excel yerine başka bir alternatif bul", "başka test açacağım, hadi başla"), let desktop routing win!
        if (Regex.IsMatch(stripped, @"(?i)\b(başla\w*|tıklar\s*mısın|yapar\s*mısın|açar\s*mısın|aç\s*$|aç\s+bakalım|kapat(?:ır\s*mısın|\s+şimdi|\s+tekrar|$)|yazar\s*mısın|kaydır\w*|durdur\w*|devam\s+et|tekrar\s+(?:yap|dene|kapat|aç)|dene\s*$|bul(?:ur\s*musun|sana|\s*$|\b)|geç(?:er\s*misin|\s*$)|kullan(?:ır\s*mısın|\s*$)|alternatif\w*\s+(?:bul\w*|aç\w*|kullan\w*|dene\w*|geç\w*)|yerine\s+\S+\s+(?:bul\w*|aç\w*|kullan\w*|yap\w*|dene\w*|geç\w*)|start|click|open|find|use|switch\s+to|try\s+\w+)\b"))
            return false;
        return true;
    }

    private static readonly Regex DeferredSequentialFollowUpRegex = new(
        @"(?i)\b(?:sonra|bitince|ardından|ondan\s+sonra|bittiğinde|devamında|then|after\s+that|afterwards|once\s+done|when\s+done|next)\b",
        RegexOptions.Compiled);

    private static readonly Regex ClearControlOrActionCommandRegex = new(
        @"(?i)\b(?:aç(?:ar\s*mısın|abilir\s*misin|sana|\s*$|\b)|kıs(?:ar\s*mısın|abilir\s*misin|sana|\s*$|\b)|yükselt\w*|artır\w*|azalt\w*|kapat(?:ır\s*mısın|abilir\s*misin|sana|\s*$|\b)|çık(?:ar\s*mısın|abilir\s*misin|sana|\s*$|\b)|göster\w*|getir\w*|kaydet\w*|indir(?:ir\s*misin|sana|\s*$)|tıkla\w*|yaz(?:ar\s*mısın|sana)|bul(?:ur\s*musun|sana)|ara(?:r\s*mısın|sana)|oynat\w*|durdur\w*|sesi\w*|open|close|exit|leave|go\s+back|turn\s+(?:up|down)|louder|quieter|volume|mute|unmute|show|save|download|click|play|pause)\b",
        RegexOptions.Compiled);

    internal static MidTaskSpeechAction ResolveMidTaskDecision(
        string chosen,
        double conf,
        double noiseProb,
        string lowerUtterance,
        InputOrigin origin = InputOrigin.Voice)
    {
        bool isTyped = origin == InputOrigin.Text;

        // Frustrated user objection to an unwanted/repeated click ("Ya niye bir daha basıyorsun?") NEVER steers!
        if (IsMidTaskFrustrationStop(lowerUtterance))
            return MidTaskSpeechAction.StopAndAcknowledge;

        // Urgent objection paired with a corrective action ("Hayır, hayır. Kütüphaneye gel") immediately replaces the faulty task!
        if (IsUrgentObjectionWithCorrection(lowerUtterance))
            return MidTaskSpeechAction.ReplaceNewTask;

        // Explicitly typed text is NEVER accidental microphone background static — never silently drop it as IgnoreNoise!
        if (!isTyped && (noiseProb >= 0.72 || chosen == "ignore_noise"))
            return MidTaskSpeechAction.IgnoreNoise;

        var strippedUtterance = StripNegatedTurkishReportVerbs(lowerUtterance);
        int semanticWords = CountEffectiveSemanticWords(lowerUtterance);
        bool isCleanLowNoiseSpeech = noiseProb < 0.15;
        bool isDeferredSequential = DeferredSequentialFollowUpRegex.IsMatch(lowerUtterance) &&
            (ClearControlOrActionCommandRegex.IsMatch(strippedUtterance) || ExplicitImperativeActionRegex.IsMatch(strippedUtterance));
        bool hasClearControlOrAction = ClearControlOrActionCommandRegex.IsMatch(strippedUtterance);

        // High ambient noise with low confidence -> still filter safely!
        if (!isTyped && noiseProb >= 0.45 && conf < 0.50 && !InstantMidTaskSwitchRegex.IsMatch(lowerUtterance))
            return MidTaskSpeechAction.IgnoreNoise;

        // Single-word meaningless filler with low confidence -> still filter safely!
        if (!isTyped && semanticWords <= 1 && conf < 0.45 && !ExplicitMidTaskSteerKeywords.IsMatch(lowerUtterance) && !InstantMidTaskSwitchRegex.IsMatch(lowerUtterance))
            return MidTaskSpeechAction.IgnoreNoise;

        // Zero-noise deferred follow-up while a task is running (e.g. "Sonra aç.", "Bitince öne getir", "Then open it"):
        // NEVER drop as IgnoreNoise and NEVER destructively cancel the in-progress task — steer/queue it cleanly!
        if (isCleanLowNoiseSpeech && isDeferredSequential && semanticWords >= 2)
            return MidTaskSpeechAction.SteerActiveTask;

        // Principled Zero-Noise Protection (v2.3.3): when Decisions explicitly confirmed clean speech (chosen != "ignore_noise")
        // with >= 2 semantic words and meaningful confidence (>= 0.25), NEVER silently swallow genuine user requests
        // (zero-noise < 0.05, polite/question requests, or clear action verbs) while still filtering passive low-conf
        // background remarks like "bir şey oldu" (noise=0.10, no request/question/action signal)!
        bool looksLikeGenuineRequest = lowerUtterance.TrimEnd().EndsWith('?') ||
            Regex.IsMatch(lowerUtterance, @"(?i)\b(?:mısın|misin|musun|müsün|lütfen|please|can\s+you|could\s+you|would\s+you)\b") ||
            hasClearControlOrAction ||
            ExplicitImperativeActionRegex.IsMatch(strippedUtterance) ||
            InstantMidTaskSwitchRegex.IsMatch(lowerUtterance);
        if (!isTyped && isCleanLowNoiseSpeech && semanticWords >= 2 && conf >= 0.25 &&
            (noiseProb < 0.05 || looksLikeGenuineRequest))
        {
            if (chosen == "parallel_chat")
                return MidTaskSpeechAction.ParallelChat;
            if (chosen == "steer_active_task")
            {
                if (conf < 0.65 && Regex.IsMatch(lowerUtterance, @"(?i)\b(?:niye|neden|why)\b") &&
                    !ExplicitMidTaskSteerKeywords.IsMatch(lowerUtterance))
                    return MidTaskSpeechAction.ParallelChat;
                return MidTaskSpeechAction.SteerActiveTask;
            }
            if (chosen == "replace_new_task")
            {
                bool isInstantSwitch = InstantMidTaskSwitchRegex.IsMatch(lowerUtterance);
                bool hasClearSwitch = isInstantSwitch ||
                                      ExplicitImperativeActionRegex.IsMatch(strippedUtterance) ||
                                      hasClearControlOrAction;
                return (isInstantSwitch || conf >= 0.50 || (conf >= 0.40 && hasClearSwitch))
                    ? MidTaskSpeechAction.ReplaceNewTask
                    : MidTaskSpeechAction.SteerActiveTask;
            }
        }

        if (!isTyped && chosen == "steer_active_task" && conf < 0.45 && !ExplicitMidTaskSteerKeywords.IsMatch(lowerUtterance))
        {
            if (isCleanLowNoiseSpeech && conf >= 0.20 && semanticWords >= 2 && hasClearControlOrAction)
                return MidTaskSpeechAction.SteerActiveTask;
            return MidTaskSpeechAction.IgnoreNoise;
        }

        // Prevent rhetorical "niye/neden ...?" complaints from being echoed as SteerActiveTask
        if (chosen == "steer_active_task" && conf < 0.65 &&
            Regex.IsMatch(lowerUtterance, @"(?i)\b(?:niye|neden|why)\b") &&
            !ExplicitMidTaskSteerKeywords.IsMatch(lowerUtterance))
            return MidTaskSpeechAction.ParallelChat;

        // Guard active tasks against ultra-low-confidence (<0.55) misheard VOICE STT glitches killing a running task (e.g. "Bir sayfa indi." conf=0.15),
        // WHILE preserving zero-noise (noiseProb < 0.15) clear user commands (e.g. "YouTube'un sesini biraz açar mısın?" conf=0.24)
        // by routing them non-destructively to SteerActiveTask (or ReplaceNewTask at conf >= 0.45) instead of silently swallowing them!
        if (chosen == "replace_new_task")
        {
            bool hasClearSwitchOrVerb = InstantMidTaskSwitchRegex.IsMatch(lowerUtterance) ||
                                        ExplicitImperativeActionRegex.IsMatch(strippedUtterance) ||
                                        hasClearControlOrAction;
            if (!isTyped && conf < 0.35 && !InstantMidTaskSwitchRegex.IsMatch(lowerUtterance))
            {
                if (isCleanLowNoiseSpeech && conf >= 0.20 && semanticWords >= 2 && hasClearControlOrAction)
                    return MidTaskSpeechAction.SteerActiveTask;
                return MidTaskSpeechAction.IgnoreNoise;
            }
            if (!isTyped && conf < 0.55 && !hasClearSwitchOrVerb)
                return MidTaskSpeechAction.IgnoreNoise;
            if (!isTyped && conf < 0.45 && !InstantMidTaskSwitchRegex.IsMatch(lowerUtterance) && isCleanLowNoiseSpeech && hasClearControlOrAction)
                return MidTaskSpeechAction.SteerActiveTask;
            if (isTyped && conf < 0.40 && !hasClearSwitchOrVerb)
                return MidTaskSpeechAction.SteerActiveTask;
        }

        return chosen switch
        {
            "replace_new_task" => MidTaskSpeechAction.ReplaceNewTask,
            "parallel_chat" => MidTaskSpeechAction.ParallelChat,
            _ => MidTaskSpeechAction.SteerActiveTask
        };
    }

    /// <summary>
    /// Detects requests asking the assistant to display/repeat/summarize a report or answer directly HERE in the chat
    /// overlay (e.g. "raporu bidaha yazsana buraya detaylıca", "söylesene buraya", "write it here") rather than
    /// typing into an external desktop app or cursor position.
    /// </summary>
    internal static bool IsDirectChatDisplayRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        bool mentionsHereChat = Regex.IsMatch(t,
            @"\b(buraya\s+(?:yaz\w*|söyle\w*|at\w*|ver\w*|göster\w*|çıkar\w*|listele\w*|tekrarla\w*)|(?:yaz\w*|söyle\w*|at\w*|ver\w*|göster\w*|çıkar\w*|listele\w*|tekrarla\w*)\s+buraya|(?:rapor\w*|özet\w*|sonuc\w*|sonuç\w*|cevap\w*|cevab\w*|metn\w*|karşılaştırm\w*)\s+.*\bburaya\b|(?:write|show|put|tell|paste|repeat)\s+(?:(?:it|that|the\s+report|the\s+summary)\s+)?here)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!mentionsHereChat) return false;
        // If user explicitly names a desktop target/cursor/editor ("imlece", "not defterine", "chatgpt'ye", "dosyaya"), keep desktop routing!
        bool mentionsExternalTarget = Regex.IsMatch(t,
            @"(?i)\b(imle[cç]\w*|tuttuğum\s+yer\w*|not\s*defter\w*|notepad|word\w*|excel\w*|sheets|tablo\w*|chatgpt|claude|gemini|discord|whatsapp|telegram|dosya\w*|masaüstü\w*|tarayıcı\w*|ekran\w*|oraya|cursor|editor|file)\b");
        return !mentionsExternalTarget;
    }

    internal static bool IsReadOnlyScreenQuestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        // Live world/market/news lookups ("kripto piyasasında ne var ne yok bi bakar mısın?", "dünyada ne var ne yok")
        // require web research tools — NEVER trap them as static "what is on screen" read-only questions!
        if (LiveWebLookupIndicators.IsMatch(trimmed))
            return false;
        if (PureCapabilityOrOpinionQuestionRegex.IsMatch(trimmed) &&
            !Regex.IsMatch(trimmed, @"(?i)\b(tıklar\s*mısın|açar\s*mısın|kapat(?:ır\s*mısın)?|yapar\s*mısın|başla\w*|doldur\s*$|tıkla\s*$)\b"))
            return true;
        if (!ReadOnlyScreenQuestionRegex.IsMatch(trimmed)) return false;
        if (ExplicitImperativeActionRegex.IsMatch(trimmed)) return false;
        return true;
    }

    private static readonly Regex ExplicitMidTaskSteerKeywords = new(
        @"(?i)\b(hızlı|hızlan|yavaş|sağ\w*|sol\w*|yukarı|aşağı|sadece|yalnızca|tıkla\w*|bas\w*|yaz\w*|gönderme|paylaşma|alt\w*|üst\w*|buton\w*|sekme\w*|faster|slower|left|right|up|down|only)\b",
        RegexOptions.Compiled);

    private static readonly Regex LiveWebLookupIndicators = new(
        @"\b(dolar\s+kaç|euro\s+kaç|altın\s+kaç|bitcoin\s+kaç|kur\s+kaç|hava\s+durumu|kaç\s+derece|maç\s+skoru|son\s+dakika|güncel\s+fiyat|bugün\s+.*\s+kaç|(?:kripto|piyasa\w*|borsa\w*|dünya\w*|türkiye\w*|gündem\w*|haberler\w*)\s+.*\b(?:ne\s+var|ne\s+olmuş|neler\s+olmuş|durum\w*\s+ne))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public AdaptiveModelRouter(
        AppSettings settings,
        LocalFastPathExecutor localFast,
        DecisionsClient decisions,
        MemoryStore memory)
    {
        _settings = settings;
        _localFast = localFast;
        _decisions = decisions;
        _memory = memory;
    }

    /// <summary>
    /// Script-aware semantic word counter so non-space-delimited CJK languages (Chinese, Japanese)
    /// receive the exact same Option-A fast-routing behavior as space-delimited languages.
    /// </summary>
    internal static int CountEffectiveSemanticWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int cjkChars = 0;
        var nonCjk = new System.Text.StringBuilder(text.Length);
        foreach (char ch in text)
        {
            bool isCjk = (ch >= '\u4E00' && ch <= '\u9FFF') ||
                         (ch >= '\u3400' && ch <= '\u4DBF') ||
                         (ch >= '\u3040' && ch <= '\u309F') ||
                         (ch >= '\u30A0' && ch <= '\u30FF');
            if (isCjk)
            {
                cjkChars++;
                nonCjk.Append(' ');
            }
            else
            {
                nonCjk.Append(ch);
            }
        }
        int spacedWords = nonCjk.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        int cjkWords = cjkChars == 0 ? 0 : (cjkChars + 1) / 2;
        return spacedWords + cjkWords;
    }

    private static readonly Regex InstantMidTaskSwitchRegex = new(
        @"\b(boş\s*ver|boşver|bunu\s+bırak|neyse\s+çık|çık\s+oradan|oradan\s+çık|buradan\s+çık|kapat\s+orayı|bunu\s+kapat|zip'?i\s+kapat|winrar'?ı\s+kapat|vazgeç\s+.*(aç|kapat|çık|git)|forget\s+it|never\s*mind|close\s+that|vergiss\s+es|schließ\s+das|laisse\s+tomber|ferme\s+ça|olvídalo|cierra\s+eso|lascia\s+perdere|chiudi\s+quello|esquece|fecha\s+isso|забудь|закрой\s+это|մոռացիր|փակիր\s+սա)\b" +
        @"|انسى\s+الأمر|أغلق\s+هذا|算了|关掉这个|忘れて" +
        @"|\b[a-zçğıöşü0-9]{2,}(?:'?(?:dan|den|tan|ten))\s+çık(?:ar\s*mısın|abilir\s*misin|sana)?\b" +
        @"|\b(?:şimdi\s+)?(?:en\s+(?:aşağı\w*|alt\w*|yukarı\w*|üst\w*)\s+(?:in\w*|çık\w*|git\w*|kaydır\w*)|sayfanın\s+en\s+(?:alt\w*|üst\w*)\s+(?:in\w*|çık\w*)|scroll\s+to\s+(?:bottom|top))\b" +
        @"|^neyse[, ]+\S+|^(?:tam\s+ekran(?:a|a\s+al|\s+yap)?|ekranı\s+büyüt(?:ür\s+müsün)?|pencereyi\s+büyüt|büyüt)[.!? ]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Instant <1ms / $0 live coaching & tactical steering bypass (never waits 250-750ms on Decisions API!)
    private static readonly Regex InstantMidTaskSteerRegex = new(
        @"\b(daha\s+hızlı|hızlıca|hızlı\s+(?:oyna\w*|yap\w*|ol\w*|geç\w*|ilerle\w*)|hızlan\w*|çok\s+yavaş|yavaş\s+oyn\w*|oynasana|niye\s+oynam\w*|niye\s+oynayam\w*|yavaşla\w*|sağa|sola|yukarı|aşağı|çapraz|saldır\w*|savun\w*|defans\w*|kaç(?!\s*(?:[?!.]*$|oldu\b))|kaçın\b|uzaklaş\w*|yaklaş\w*|perk\w*|silah\w*|yükselt\w*|geliştir\w*|yayıl\w*|ordu\w*|asker\w*|botlar\w*|stratejik|agresif|sakin\s+oyna|movement|hareket\w*|kamera\w*|çevir\w*|döndür\w*|nişan\w*|360|arkana|etrafına|sen\s+siyahsın|sen\s+beyazsın|siyah\s+sensin|beyaz\s+sensin|sağdaki|soldaki|üstteki|alttaki|ortadaki|faster|play\s+faster|too\s+slow|so\s+slow|slower|go\s+left|go\s+right|attack|defend|dodge|upgrade|expand|turn\s+(?:around|left|right|camera)|rotate|look\s+around|aim)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MidTaskAppOrTaskSwitchGuardRegex = new(
        @"\b(youtube|gmail|whatsapp|telegram|instagram|chatgpt|chrome|brave|edge|steam|minecraft|notepad|not\s+defteri|hesap\s+makinesi|vs\s*code|kapat\w*|çık\w*|başka\s+(?:oyun|video|site|sekme|sayfa)|yeni\s+(?:video|sekme|görev)|en\s+(?:aşağı\w*|alt\w*|yukarı\w*|üst\w*)|open\s+\w+|close\s+\w+|exit\s+\w+|quit\s+\w+|switch\s+to)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsOppositeScrollReversalCommand(string newUtterance, string activeGoal)
    {
        if (string.IsNullOrWhiteSpace(newUtterance) || string.IsNullOrWhiteSpace(activeGoal)) return false;
        bool activeIsScrollUp = Regex.IsMatch(activeGoal, @"(?i)\b(yukarı|üst\w*|scroll\s+up)\b") &&
                                Regex.IsMatch(activeGoal, @"(?i)\b(kaydır\w*|çık\w*|kaldır\w*|scroll)\b");
        bool activeIsScrollDown = Regex.IsMatch(activeGoal, @"(?i)\b(aşağı|alt\w*|scroll\s+down)\b") &&
                                  Regex.IsMatch(activeGoal, @"(?i)\b(kaydır\w*|in\w*|indir\w*|scroll)\b");
        bool newWantsDown = Regex.IsMatch(newUtterance, @"(?i)\b(aşağı\w*|alt\w*|scroll\s+down)\b") &&
                            Regex.IsMatch(newUtterance, @"(?i)\b(in\w*|indir\w*|kaydır\w*|scroll)\b");
        bool newWantsUp = Regex.IsMatch(newUtterance, @"(?i)\b(yukarı\w*|üst\w*|scroll\s+up)\b") &&
                          Regex.IsMatch(newUtterance, @"(?i)\b(çık\w*|kaydır\w*|kaldır\w*|scroll)\b");
        return (activeIsScrollUp && newWantsDown) || (activeIsScrollDown && newWantsUp);
    }

    /// <summary>
    /// Classifies new speech arriving WHILE a desktop task is actively executing (Lossless True Multitasking Gate).
    /// Uses 2 separate Decisions signals (is_garbled_noise + mid_task_action) so real user commands are NEVER dropped
    /// as noise merely because steer vs replace confidence split!
    /// </summary>
    public async Task<(MidTaskSpeechAction Action, string Rationale)> ClassifyMidTaskSpeechAsync(
        string newUtterance,
        string activeGoal,
        string taskId,
        string? recentConversation = null,
        CancellationToken ct = default,
        InputOrigin origin = InputOrigin.Voice)
    {
        var lower = (newUtterance ?? string.Empty).Trim().ToLowerInvariant();
        var alphaNum = new string(lower.Where(char.IsLetterOrDigit).ToArray());
        if (alphaNum.Length == 0)
            return (MidTaskSpeechAction.IgnoreNoise, "Empty utterance; ignored.");

        // 0. Instant <1ms frustration/unwanted-action objection gate ("Ya niye bir daha basıyorsun?", "Yanlış bastın!")
        //    -> immediately halts the unwanted action loop instead of queuing it as coaching!
        if (IsMidTaskFrustrationStop(lower))
            return (MidTaskSpeechAction.StopAndAcknowledge, "User objected to unwanted/repeated mid-task action -> stopping cleanly.");

        // 0b. Urgent objection with corrective instruction ("Hayır, hayır. Kütüphaneye gel") -> cancel faulty action & pivot immediately!
        if (IsUrgentObjectionWithCorrection(lower))
            return (MidTaskSpeechAction.ReplaceNewTask, "Urgent objection with corrective instruction -> cancelling faulty action and pivoting immediately.");

        // 1. Instant <1ms fast-check for unmistakable abandon/exit/switch/scroll-reversal commands -> cancel old task & run new one immediately!
        if (InstantMidTaskSwitchRegex.IsMatch(lower) || IsOppositeScrollReversalCommand(lower, activeGoal))
            return (MidTaskSpeechAction.ReplaceNewTask, "Immediate mid-task exit/switch/direction-reversal command detected -> replacing active task.");

        // 1b. Instant <1ms passive-wait scolding nudge ("Hadi niye duruyorsun/bekliyorsun?") -> immediately preempt wait & resume!
        if (IsMidTaskPassiveWaitNudge(lower))
            return (MidTaskSpeechAction.SteerActiveTask, "Passive-wait nudge detected -> preempting wait and resuming immediately.");

        // 2. Instant <1ms fast-check for unmistakable parallel chat / live status questions (never swallowed into SteerActiveTask!)
        if (MidTaskStatusQuestionRegex.IsMatch(lower) ||
            IsLanguageTranslationRequest(lower) ||
            Regex.IsMatch(lower, @"^(?:saat\s+kaç|(?:dolar|euro|sterlin|altın)\s+kaç(?:\s+oldu)?)[?!.\s]*$") ||
            (ChatOnlyIndicators.IsMatch(lower) && !RoutineDesktopIndicators.IsMatch(lower) && !LiveWebLookupIndicators.IsMatch(lower)))
            return (MidTaskSpeechAction.ParallelChat, "Unmistakable parallel chat/status question while task runs.");

        // 2b. Instant <1ms / $0 fast-check for unmistakable in-task coaching / tactical refinement (skips Decisions API completely!)
        if ((lower.TrimEnd('.', '!').Trim() == "kaç" || (InstantMidTaskSteerRegex.IsMatch(lower) && !IsLanguageTranslationRequest(lower))) &&
            !MidTaskAppOrTaskSwitchGuardRegex.IsMatch(lower))
            return (MidTaskSpeechAction.SteerActiveTask, "Direct live coaching/steering directive (0ms Decisions bypass).");

        // 3. Use Decisions API (~200ms, $0.00003) with full recent conversation + dedicated noise predicate!
        var evidence =
            $"CURRENTLY RUNNING DESKTOP TASK: \"{activeGoal}\"\n" +
            (string.IsNullOrWhiteSpace(recentConversation) ? "" : $"RECENT CONVERSATION:\n{recentConversation}\n") +
            $"NEW SPEECH HEARD FROM USER WHILE TASK IS RUNNING: \"{newUtterance}\"";

        var questions = new List<DecisionQuestion>
        {
            new("predicate", "is_garbled_noise",
                "Is this utterance ONLY meaningless accidental background static, mic check noise ('Test test'), or garbled non-words rather than a real user command, exit request, correction, or question in ANY language?"),
            new("choice", "mid_task_action",
                "While the desktop task is actively running, classify the user's new utterance accurately (in ANY language). CRITICAL: If the user asks for a DIFFERENT task, target, video, page, app, or exit/close command, ALWAYS choose replace_new_task so the old task stops cleanly! If the user asks a status/time/memory question, choose parallel_chat. Choose steer_active_task ONLY when refining, correcting, or speeding up the EXACT SAME ongoing task.",
                Choices: new()
                {
                    ("steer_active_task", "Refining, correcting, or accelerating the EXACT SAME active task without changing its core goal (e.g. faster, left/right, pick the second one)."),
                    ("parallel_chat", "Conversational/status/time/memory question without changing the running desktop task."),
                    ("replace_new_task", "ANY new distinct task, opposite direction command, target, video, page, app, or exit/close command."),
                    ("ignore_noise", "ONLY accidental background noise, mic test, single filler, or garbled gibberish.")
                })
        };

        var dec = await _decisions.EvaluateAsync(evidence, questions, taskId, ct: ct).ConfigureAwait(false);
        if (dec.Success && dec.Answers.TryGetValue("mid_task_action", out var ans))
        {
            double noiseProb = dec.Answers.TryGetValue("is_garbled_noise", out var nAns)
                ? (nAns.Probability ?? 0.0)
                : 0.0;
            double conf = ans.Confidence ?? 0.0;
            var chosen = ans.Choice ?? "steer_active_task";

            var resolved = ResolveMidTaskDecision(chosen, conf, noiseProb, lower, origin);
            if (resolved == MidTaskSpeechAction.IgnoreNoise)
                return (MidTaskSpeechAction.IgnoreNoise, $"Decisions mid-task filtered (noise={noiseProb:F2}, conf={conf:F2}, choice={chosen}).");

            return resolved switch
            {
                MidTaskSpeechAction.StopAndAcknowledge => (MidTaskSpeechAction.StopAndAcknowledge, $"Frustration/unwanted-action override -> stop cleanly."),
                MidTaskSpeechAction.ReplaceNewTask => (MidTaskSpeechAction.ReplaceNewTask, $"Decisions ({dec.LatencyMs}ms, conf={conf:F2}) -> replace_new_task."),
                MidTaskSpeechAction.ParallelChat => (MidTaskSpeechAction.ParallelChat, $"Decisions ({dec.LatencyMs}ms, conf={conf:F2}) -> parallel_chat."),
                _ => (MidTaskSpeechAction.SteerActiveTask, $"Decisions ({dec.LatencyMs}ms, conf={conf:F2}) -> steer_active_task.")
            };
        }

        // Safe fallback when Decisions unavailable: NEVER trap exit/close/open/switch commands into SteerActiveTask!
        if (Regex.IsMatch(lower, @"(?i)\b(çık\w*|kapat\w*|aç\w*|başka|yeni|exit|quit|close|open)\b"))
            return (MidTaskSpeechAction.ReplaceNewTask, "Fallback explicit exit/switch/open command -> replace_new_task.");
        if (Regex.IsMatch(lower, @"(?i)\b(niye|neden|ne\s+yapıyorsun|why)\b"))
            return (MidTaskSpeechAction.ParallelChat, "Fallback question/complaint -> parallel_chat.");

        return lower.Length <= 55
            ? (MidTaskSpeechAction.SteerActiveTask, "Fallback short mid-task steering.")
            : (MidTaskSpeechAction.ReplaceNewTask, "Fallback new task override.");
    }

    public async Task<RoutingDecision> RouteAsync(
        string userCommand,
        InputOrigin origin,
        ScreenSnapshot? currentScreen,
        int priorFailureCount,
        string taskId,
        CancellationToken ct = default)
    {
        if (priorFailureCount >= 2)
        {
            return new RoutingDecision
            {
                AllowDesktopActions = true,
                Path = RoutingPath.PathD_ComplexTerra,
                PrimaryModel = ModelTier.TerraMedium,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.85,
                EstimatedSuccessProbability = 0.88,
                EstimatedCostUsd = 0.012m,
                EstimatedLatencyMs = 2400,
                Rationale = $"Escalated directly to Terra Medium after {priorFailureCount} prior failure(s)."
            };
        }

        // Path A: Unambiguous local fast-path command -> zero API calls
        var fast = _localFast.TryMatch(userCommand);
        if (fast.Matched)
        {
            return new RoutingDecision
            {
                AllowDesktopActions = true,
                Path = RoutingPath.PathA_LocalFast,
                PrimaryModel = ModelTier.LocalFastPath,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.1,
                EstimatedSuccessProbability = 0.98,
                EstimatedCostUsd = 0m,
                EstimatedLatencyMs = 80,
                Rationale = $"Matched local fast-path: {fast.Description}"
            };
        }

        bool isText = origin == InputOrigin.Text;
        bool asksToInspectTarget = Regex.IsMatch(userCommand,
            @"\b(?:indirilenler\w*|dosya\w*|klasör\w*|e-?posta\w*|emails?|downloads?|files?)\b.*\b(?:oku|kontrol\s+et|incele|bak)\b|\b(?:check|read|inspect|look\s+at)\b.*\b(?:e-?mails?|downloads?|files?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool isReadOnlyQuestion = !asksToInspectTarget &&
            (IsReadOnlyScreenQuestion(userCommand) || IsConversationalCommentary(userCommand));
        string commandForPositiveSignals = StripNegatedTurkishReportVerbs(userCommand);
        bool isDirectChatDisplay = IsDirectChatDisplayRequest(userCommand);
        bool hasComplexSignal = !isReadOnlyQuestion && !isDirectChatDisplay && ComplexIndicators.Matches(commandForPositiveSignals).Select(m => m.Value).Distinct().Count() >= 2;
        bool hasLiveLookupSignal = LiveWebLookupIndicators.IsMatch(userCommand);
        bool isPureSocialChat = AgentOrchestrator.IsPureSocialOrAcknowledgementChat(userCommand);
        bool hasRoutineSignal = !isReadOnlyQuestion && !isDirectChatDisplay && !isPureSocialChat && (asksToInspectTarget || RoutineDesktopIndicators.IsMatch(commandForPositiveSignals) || hasLiveLookupSignal);
        bool hasChatSignal = isReadOnlyQuestion || isDirectChatDisplay || isPureSocialChat || (ChatOnlyIndicators.IsMatch(userCommand) && !hasRoutineSignal);
        if (Regex.IsMatch(userCommand, @"(?i)\b(şimdi buraya ne yazmak istersin|ne düşünüyorsun|ne görüyorsun|what do you see|ne yazmamı önerirsin)\b") &&
            !Regex.IsMatch(userCommand, @"(?i)\b(sonra|ardından|then|ve|and)\b"))
            hasChatSignal = true;

        // Path D: Genuine complex task -> Terra Medium directly
        if (hasComplexSignal && !hasChatSignal)
        {
            return new RoutingDecision
            {
                AllowDesktopActions = true,
                Path = RoutingPath.PathD_ComplexTerra,
                PrimaryModel = ModelTier.TerraMedium,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.85,
                EstimatedSuccessProbability = 0.90,
                EstimatedCostUsd = 0.014m,
                EstimatedLatencyMs = 2600,
                Rationale = "High complexity or multi-step/specialized UI detected; routed directly to Terra Medium."
            };
        }

        // Path B / F: Unmistakable chat or screen/memory Q&A (skips Decisions API for instant response!)
        if (hasChatSignal)
        {
            return new RoutingDecision
            {
                Path = isText ? RoutingPath.PathF_TextDirect : RoutingPath.PathB_ChatOrScreenQa,
                PrimaryModel = ModelTier.LunaMedium,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.25,
                EstimatedSuccessProbability = 0.95,
                EstimatedCostUsd = 0.0005m,
                EstimatedLatencyMs = 900,
                Rationale = isText
                    ? "Text chat/screen Q&A -> Luna Medium directly (no Computer Use loop)."
                    : "Conversational/screen Q&A -> Luna Medium directly (Decisions skipped)."
            };
        }

        // Path C (Context-aware affirmative continuation): if the user replies "evet başla" / "izin veriyorum" / "sen yap"
        // right after a desktop task proposal or clarifying question in recent conversation, execute directly with desktop tools!
        if (IsAffirmativeTaskContinuation(userCommand))
        {
            var recent = _memory.FormatRecentConversation(4, 650);
            if (!string.IsNullOrWhiteSpace(recent) &&
                (RoutineDesktopIndicators.IsMatch(recent) || recent.Contains("?")))
            {
                return new RoutingDecision
                {
                    AllowDesktopActions = true,
                    Path = isText ? RoutingPath.PathF_TextDirect : RoutingPath.PathC_RoutineLuna,
                    PrimaryModel = ModelTier.LunaMedium,
                    UsedDecisionsApi = false,
                    EstimatedComplexity = 0.45,
                    EstimatedSuccessProbability = 0.92,
                    EstimatedCostUsd = 0.0015m,
                    EstimatedLatencyMs = 1400,
                    Rationale = "Affirmative continuation of recent desktop task/question -> Luna Medium directly."
                };
            }
        }

        // Path C: Clearly phrased routine desktop command (require at least 2 words for voice so single stray words hit Decisions noise gate!)
        int wordCount = CountEffectiveSemanticWords(userCommand);
        if (hasRoutineSignal && (isText || wordCount >= 2) &&
            !Regex.IsMatch(userCommand, @"(?i)\b(neden|ne yazmak|nasıl yapılır|ne görüyorsun|ne düşünüyorsun|yapabilir misin diye|what is|how do I)\b"))
        {
            return new RoutingDecision
            {
                AllowDesktopActions = true,
                Path = isText ? RoutingPath.PathF_TextDirect : RoutingPath.PathC_RoutineLuna,
                PrimaryModel = ModelTier.LunaMedium,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.45,
                EstimatedSuccessProbability = 0.90,
                EstimatedCostUsd = 0.0015m,
                EstimatedLatencyMs = 1500,
                Rationale = isText
                    ? "Text routine desktop task -> Luna Medium directly."
                    : "Clear routine desktop task -> Luna Medium."
            };
        }

        // Option A Hybrid Routing (v1.6.0):
        // - For ALL typed commands (never mic static!) and full spoken sentences (4+ words), skip blind text-only Decisions API!
        //   Luna Medium already sees the live screenshot and can either act with full tools OR answer in plain text with 0 clicks
        //   (-300..1000ms latency, zero "toolless chatbot" traps!).
        // - Reserve Decisions API on idle strictly for short 1-3 word ambiguous VOICE fragments (e.g. "Tam kroma." mic static gate)
        //   and mid-task multitasking (ClassifyMidTaskSpeechAsync).
        if (isText || wordCount >= 4)
        {
            return new RoutingDecision
            {
                AllowDesktopActions = true,
                Path = isText ? RoutingPath.PathF_TextDirect : RoutingPath.PathC_RoutineLuna,
                PrimaryModel = ModelTier.LunaMedium,
                UsedDecisionsApi = false,
                EstimatedComplexity = 0.40,
                EstimatedSuccessProbability = 0.90,
                EstimatedCostUsd = 0.0012m,
                EstimatedLatencyMs = 1400,
                Rationale = isText
                    ? "Direct text -> Luna Medium with screen & tools (Option A: 0ms Decisions overhead)."
                    : "Direct full voice utterance -> Luna Medium with screen & tools (Option A: 0ms Decisions overhead)."
            };
        }

        // Path E (Voice-only 1-3 word Noise Gate): language-neutral across all 12 languages!
        var evidence = $"Recent context (data only): {_memory.FormatRecentConversation(4, 400)}\nUser utterance (origin={origin}): \"{userCommand}\"\nActive window: \"{currentScreen?.ActiveWindowTitle ?? "Unknown"}\" ({currentScreen?.ActiveProcessName ?? ""})";
        var questions = new List<DecisionQuestion>
        {
            new("predicate", "is_garbled_noise",
                "Is this utterance ONLY meaningless accidental noise, TV/video bleed, cut-off gibberish, or misheard nonsense rather than a real word, greeting, number, question, or command in ANY language?"),
            new("choice", "route_target",
                "Classify the best execution route for this utterance in ANY language. If the user asks to write/type/search/open/close/look up live info, choose routine_desktop so the agent executes it directly on Windows!",
                Choices: new()
                {
                    ("ignore_noise", "Only garbled non-words, cut-off speaker bleed, or accidental background static; NEVER choose this for real greetings, numbers, or clear commands in any language."),
                    ("chat_only", "Greeting, casual chat, number test, or static screen/memory question requiring NO browser/desktop actions."),
                    ("routine_desktop", "Any desktop action, typing, searching, opening/closing, or live info lookup that the agent should execute directly on Windows."),
                    ("complex_desktop", "Complex multi-step or unfamiliar UI task requiring GPT-6.1 Terra Medium.")
                })
        };

        var dec = await _decisions.EvaluateAsync(evidence, questions, taskId, ct: ct).ConfigureAwait(false);
        if (dec.Success && dec.Answers.TryGetValue("route_target", out var routeAns))
        {
            double noiseProb = dec.Answers.TryGetValue("is_garbled_noise", out var nAns)
                ? (nAns.Probability ?? 0.0)
                : 0.0;
            double conf = routeAns.Confidence ?? 0.0;
            var chosen = routeAns.Choice ?? "chat_only";

            // Block genuinely garbled/accidental noise AND ultra-low-confidence 1-2 word speaker bleed (e.g. "Tam ekısı.", conf=0.23)!
            if (chosen == "ignore_noise" || (!isText && noiseProb >= 0.72) || (!isText && wordCount <= 2 && conf < 0.30 && noiseProb >= 0.45))
            {
                return new RoutingDecision
                {
                    Path = RoutingPath.PathE_DecisionsClassified,
                    PrimaryModel = ModelTier.LocalFastPath,
                    UsedDecisionsApi = true,
                    ShouldIgnoreAsNoise = true,
                    EstimatedComplexity = 0.0,
                    EstimatedSuccessProbability = 1.0 - noiseProb,
                    Rationale = $"Decisions Noise Gate ({dec.LatencyMs}ms, noise={noiseProb:F2}, conf={conf:F2}, choice={chosen}) -> ignored safely."
                };
            }

            // If desktop action confidence is genuinely too low (< 0.45), answer conversationally instead of making rogue clicks;
            // real action commands (conf >= 0.45 like "Çizer misin?" / "TradingView") MUST retain full desktop tools!
            if (chosen is "routine_desktop" or "complex_desktop" && conf < 0.45)
            {
                return new RoutingDecision
                {
                    Path = RoutingPath.PathE_DecisionsClassified,
                    PrimaryModel = ModelTier.LunaMedium,
                    UsedDecisionsApi = true,
                    EstimatedComplexity = 0.25,
                    EstimatedSuccessProbability = conf,
                    EstimatedCostUsd = 0.0005m,
                    EstimatedLatencyMs = (int)dec.LatencyMs + 800,
                    Rationale = $"Decisions API ({dec.LatencyMs}ms, low desktop conf={conf:F2}) -> chat_only (ask/respond cleanly without rogue clicks)."
                };
            }

            return chosen switch
            {
                "chat_only" => new RoutingDecision
                {
                    Path = RoutingPath.PathE_DecisionsClassified,
                    PrimaryModel = ModelTier.LunaMedium,
                    UsedDecisionsApi = true,
                    EstimatedComplexity = 0.25,
                    EstimatedSuccessProbability = conf,
                    EstimatedCostUsd = 0.0008m,
                    EstimatedLatencyMs = (int)dec.LatencyMs + 900,
                    Rationale = $"Decisions API ({dec.LatencyMs}ms, conf={conf:F2}) -> chat_only (Luna Medium)."
                },
                "complex_desktop" => new RoutingDecision
                {
                    Path = RoutingPath.PathE_DecisionsClassified,
                    AllowDesktopActions = chosen == "complex_desktop",
                    PrimaryModel = conf >= 0.90 ? ModelTier.TerraMedium : ModelTier.LunaMedium,
                    UsedDecisionsApi = true,
                    EstimatedComplexity = 0.85,
                    EstimatedSuccessProbability = conf,
                    EstimatedCostUsd = 0.014m,
                    EstimatedLatencyMs = (int)dec.LatencyMs + 2400,
                    Rationale = $"Decisions API ({dec.LatencyMs}ms, conf={conf:F2}) -> complex_desktop."
                },
                _ => new RoutingDecision
                {
                    Path = RoutingPath.PathE_DecisionsClassified,
                    PrimaryModel = ModelTier.LunaMedium,
                    UsedDecisionsApi = true,
                    AllowDesktopActions = chosen == "routine_desktop",
                    EstimatedComplexity = 0.45,
                    EstimatedSuccessProbability = conf,
                    EstimatedCostUsd = 0.0018m,
                    EstimatedLatencyMs = (int)dec.LatencyMs + 1500,
                    Rationale = $"Decisions API ({dec.LatencyMs}ms, conf={conf:F2}) -> routine_desktop (Luna Medium)."
                }
            };
        }

        // A failed classification never confers permission to act.
        return new RoutingDecision
        {
            Path = RoutingPath.PathB_ChatOrScreenQa,
            PrimaryModel = ModelTier.LunaMedium,
            UsedDecisionsApi = false,
            EstimatedComplexity = 0.45,
            EstimatedSuccessProbability = 0.85,
            EstimatedCostUsd = 0.0018m,
            EstimatedLatencyMs = 1600,
            Rationale = $"Read-only Luna (Decisions fallback: {dec.ErrorMessage ?? "ok"})."
        };
    }
}
