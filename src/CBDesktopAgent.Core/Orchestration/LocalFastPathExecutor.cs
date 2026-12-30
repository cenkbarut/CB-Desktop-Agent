using System.Text.RegularExpressions;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Orchestration;

public sealed record LocalFastMatch(bool Matched, string Description, List<DesktopAction> Actions);

/// <summary>
/// Path A: Local fast-path executor for well-known, unambiguous Windows commands.
/// Executes in <10ms with ZERO cloud model calls and $0 API cost.
/// Supports natural Turkish & English phrasings, suffixes, and direct WASAPI volume control.
/// </summary>
public sealed class LocalFastPathExecutor
{
    private static readonly Dictionary<string, (string Exe, string Args)> KnownApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = ("notepad.exe", ""),
        ["not defteri"] = ("notepad.exe", ""),
        ["not defterini"] = ("notepad.exe", ""),
        ["calculator"] = ("calc.exe", ""),
        ["hesap makinesi"] = ("calc.exe", ""),
        ["hesap makinesini"] = ("calc.exe", ""),
        ["explorer"] = ("explorer.exe", ""),
        ["file explorer"] = ("explorer.exe", ""),
        ["dosya gezgini"] = ("explorer.exe", ""),
        ["dosya gezginini"] = ("explorer.exe", ""),
        ["paint"] = ("mspaint.exe", ""),
        ["cmd"] = ("cmd.exe", ""),
        ["powershell"] = ("powershell.exe", ""),
        ["wt"] = ("wt.exe", ""),
        ["settings"] = ("ms-settings:", ""),
        ["ayarlar"] = ("ms-settings:", ""),
        ["ayarları"] = ("ms-settings:", ""),
        ["windows ayarları"] = ("ms-settings:", ""),
        ["task manager"] = ("taskmgr.exe", ""),
        ["görev yöneticisi"] = ("taskmgr.exe", ""),
        ["görev yöneticisini"] = ("taskmgr.exe", ""),
        ["edge"] = ("msedge.exe", ""),
        ["chrome"] = ("chrome.exe", ""),
        ["google chrome"] = ("chrome.exe", ""),
        ["brave"] = ("brave.exe", ""),
        ["brave browser"] = ("brave.exe", ""),
        ["firefox"] = ("firefox.exe", ""),
        ["mozilla firefox"] = ("firefox.exe", ""),
        ["tarayıcı"] = ("chrome.exe", ""),
        ["tarayıcıyı"] = ("chrome.exe", ""),
        ["vs code"] = ("Code.exe", ""),
        ["visual studio code"] = ("Code.exe", ""),
        ["steam"] = ("steam", ""),
    };

    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(120);
    private const RegexOptions RxOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly Regex WhitespaceCollapseRx = new(@"\s+", RxOpts, RxTimeout);
    private static readonly Regex PoliteEdgeRx = new(@"^(?:lütfen |please )| (?:lütfen|please)$", RxOpts, RxTimeout);
    private static readonly Regex TrPoliteVerbsRx = new(
        @"\b(?:(aç)(?:ar\s*mısın|armısın|armııns|ar\s*mııns|abilir\s*misin|ıyor\s*musun|sana)|" +
        @"(kapat)(?:ır\s*mısın|abilir\s*misin|sana)|" +
        @"(gel)(?:ir\s*misin|ebilir\s*misin|sene)|" +
        @"(dön)(?:er\s*misin|ebilir\s*misin|sene)|" +
        @"(?:git|gid)(?:er\s*misin|ebilir\s*misin|sene)|" +
        @"(yenile)(?:r\s*misin|yebilir\s*misin|sene)|" +
        @"(geç)(?:er\s*misin|ebilir\s*misin|sene)|" +
        @"(götür)(?:ür\s*müsün|ebilir\s*misin|sene)|" +
        @"(çek)(?:er\s*misin|ebilir\s*misin|sene)|" +
        @"(kıs)(?:ar\s*mısın|abilir\s*misin|sana)|" +
        @"(yükselt)(?:ir\s*misin|ebilir\s*misin|sene))\b", RxOpts, RxTimeout);
    private static readonly Regex TrailingCasualRx = new(@"\s+(?:bakayım|bakalım|kanka|abi|sadece)$", RxOpts, RxTimeout);
    private static readonly Regex LeadingCasualRx = new(@"^(?:kanka|abi|ya)\s+", RxOpts, RxTimeout);
    private static readonly Regex TrailingBirRx = new(@"\s+(?:bir|bi)$", RxOpts, RxTimeout);
    private static readonly Regex LeadingBirDeRx = new(@"^(?:bir\s+de|bi\s+de)\s+", RxOpts, RxTimeout);
    private static readonly Regex DisqualifyCursorRx = new(@"\b(ve|sonra|ama|fakat|yerine|değil|hariç|dışında|mu|mı|mi|mü|tıkla|aç|kapat|yaz|but|instead|except|and|then)\b", RxOpts, RxTimeout);
    private static readonly Regex CursorAsideRx = new(
        @"^(?:(?:lütfen|hadi|tamam|şimdi|bir|bi)\s+){0,2}(?:imleci|imreci|fareyi|mouse'?u|cursor)\s+(?:(?:boş\s+(?:bir\s+)?yere|kenara|sağa|yana|dışarı|oradan|üzerinden|bir|bi)\s+){0,3}(?:çek|götür|kaydır|al|uzaklaştır)(?:\s+(?:bakayım|bakalım|bir|bi|sadece|boş\s+(?:bir\s+)?yere|kenara|sağa|yana|dışarı)){0,4}$", RxOpts, RxTimeout);
    private static readonly Regex DisqualifyCommaScrollRx = new(@"\b(ve|sonra|ama|fakat|yerine|değil|hariç|dışında|mu|mı|mi|mü|tıkla|aç|kapat|yaz|ses|dosya|video|and|then|but|instead|except)\b", RxOpts, RxTimeout);
    private static readonly Regex CommaScrollDownRx = new(@"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:biraz\s+|daha\s+|biraz\s+daha\s+)?aşağı(?:ya)?(?:\s+(?:biraz|daha))*\s+kaydır(?:\s+(?:aşağı(?:ya)?|bakayım|bakalım))*$", RxOpts, RxTimeout);
    private static readonly Regex CommaScrollUpRx = new(@"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:biraz\s+|daha\s+|biraz\s+daha\s+)?yukarı(?:ya)?(?:\s+(?:biraz|daha))*\s+kaydır(?:\s+(?:yukarı(?:ya)?|bakayım|bakalım))*$", RxOpts, RxTimeout);
    private static readonly Regex ScrollNegationRx = new(@"\b(kaydırma|kaydırmayın|kaydırmayalım|devam\s+etme|etme|yapma|don'?t|do\s+not|never)\b", RxOpts, RxTimeout);
    private static readonly Regex ContinuousScrollCueRx = new(@"\b(dur\s+diyene|durdur\s+diyene|durduyaka|sürekli|until\s+i\s+say\s+stop|keep\s+scrolling)\b", RxOpts, RxTimeout);
    private static readonly Regex ContinuousScrollDisqualifyRx = new(@"\b(kaydırma|kaydırmayın|kaydırmayalım|devam\s+etme|etme|yapma|don'?t|do\s+not|never|ve|sonra|and|then|ama|but)\b", RxOpts, RxTimeout);
    private static readonly Regex GeneralDisqualifyRx = new(@"\b(ama|fakat|yerine|değil|hariç|dışında|mu|mı|mi|mü|but|instead|except)\b", RxOpts, RxTimeout);
    private static readonly Regex MediaPauseTrRx = new(
        @"^(?:(?:şu|bu|o|bir|bi)\s+)?(?:(?:arka\s*plan(?:da|daki)?|arkada(?:ki)?|şu\s*an(?:ki)?|çalan|oynayan|açık)\s+){0,3}(?:videoyu|videuyu|video|müziği|müzik|şarkıyı|şarkı|medyayı|medya|oynatmayı)\s+(?:(?:tamamen|hemen|lütfen)\s+)*(?:durdur(?:ur\s*musun|abilir\s*misin|sana)?|duraklat(?:ır\s*mısın|abilir\s*misin|sana)?|kes(?:er\s*misin|ebilir\s*misin|sene)?|sustur(?:ur\s*musun|abilir\s*misin|sana)?|kapat(?:ır\s*mısın|abilir\s*misin|sana)?)(?:\s+(?:tamamen|hemen|bir\s+dakika|bi\s+dakika|lütfen|kanka))?$", RxOpts, RxTimeout);
    private static readonly Regex MediaPlayTrRx = new(
        @"^(?:(?:şu|bu|o|bir|bi)\s+)?(?:(?:arka\s*plan(?:da|daki)?|arkada(?:ki)?)\s+)?(?:videoyu|videuyu|video|müziği|müzik|şarkıyı|şarkı|medyayı|oynatmayı)\s+(?:başlat(?:ır\s*mısın|abilir\s*misin|sana)?|oynat(?:ır\s*mısın|abilir\s*misin|sana)?|devam\s+ettir(?:ir\s*misin|ebilir\s*misin|sene)?)(?:\s+(?:lütfen|kanka))?$", RxOpts, RxTimeout);
    private static readonly Regex MediaPauseEnRx = new(@"^(?:pause|stop)\s+(?:the\s+)?(?:background\s+)?(?:music|video|audio|media|playback|song)(?:\s+completely)?$", RxOpts, RxTimeout);
    private static readonly Regex MediaPlayEnRx = new(@"^(?:play|resume)\s+(?:the\s+)?(?:music|video|media|song)$", RxOpts, RxTimeout);
    private static readonly Regex WantPlayCueRx = new(@"\b(?:oynat|başlat|devam|play|resume)", RxOpts, RxTimeout);
    private static readonly Regex AppVolumeRx = new(
        @"^(?:(?:arka\s*plan(?:da|daki)?|arkada(?:ki)?)\s+)?(youtube|spotify|chrome|brave|edge|firefox|twitch|netflix|steam|vlc)(?:'?[ıiuü]n|'?(?:un|in|ün|nın|nin|nun))?\s+(?:videosunun\s+|müziğinin\s+)?(?:sesi|sesini|volume)\s+(.+)$|" +
        @"^(?:turn\s+(?:up|down)|lower|raise|increase|decrease|mute|unmute|max|full|set)\s+(?:the\s+)?(?:background\s+)?(youtube|spotify|chrome|brave|edge|firefox|twitch|netflix|steam|vlc)(?:\s+(?:volume|audio|sound))?(.*)$", RxOpts, RxTimeout);
    private static readonly Regex VolumeQuestionGuardRx = new(@"\b(?:kısık|kaç|nasıl|ne|niye|neden|değiştirme|kısma|açma|kapatma|why|how)\b", RxOpts, RxTimeout);
    private static readonly Regex MasterVolStartRx = new(@"^(?:(?:windows|sistem|bilgisayar)\s+)?(?:ses(?:i|ini)?|volume|mute|unmute|sessiz|max\s+volume|full\s+volume|turn\s+(?:up|down)\s+(?:the\s+)?volume)\b", RxOpts, RxTimeout);
    private static readonly Regex VolMaxRx = new(@"\b(full+e|maksimum|en\s+yüksek|full|max|tam\s+aç)\b", RxOpts, RxTimeout);
    private static readonly Regex VolUpRx = new(@"\b(yükselt|artır|arttır|aç|turn\s+up|raise|increase)\b", RxOpts, RxTimeout);
    private static readonly Regex VolDownRx = new(@"\b(kıs|azalt|düşür|alçalt|turn\s+down|lower|decrease)\b", RxOpts, RxTimeout);
    private static readonly Regex VolUnmuteRx = new(@"\b(unmute)\b", RxOpts, RxTimeout);
    private static readonly Regex VolMuteRx = new(@"\b(sessiz|kapat|mute)\b", RxOpts, RxTimeout);
    private static readonly Regex NavLeadFillerRx = new(@"^(?:(?:hadi|şimdi)\s+)?(?:bir\s+tane|bi\s+tane|bir|bi)\s+", RxOpts, RxTimeout);
    private static readonly Regex NavRefreshFillerRx = new(@"\b(?:sayfayı|sayfa)\s+(?:bir|bi)\s+yenile$", RxOpts, RxTimeout);
    private static readonly Regex NavDirFillerRx = new(@"\b(?:bir|bi)\s+(geri|ileri|yenile)\b", RxOpts, RxTimeout);
    private static readonly Regex CloseAllChromeRx = new(@"^(?:(?:tüm|bütün) )?chrome(?:'u| pencerelerini)? (?:tamamen |hepsini )?kapat(?:ır mısın)?$", RxOpts, RxTimeout);
    private static readonly Regex CloseAllScopeRx = new(@"\b(tüm|bütün|tamamen|hepsini)\b", RxOpts, RxTimeout);
    private static readonly Regex FocusWindowFastRx = new(
        @"^(?:(?:tamam|şimdi|hadi)\s+)?(?:steam(?:'?(?:e|in\s+ekranına))?|chrome(?:'a)?|brave(?:'e)?|edge(?:'e)?|firefox(?:'a)?|excel(?:'e)?|not\s+defteri(?:ne)?|notepad(?:'e)?|vs\s*code(?:'a)?|discord(?:'a)?|spotify(?:'a)?)\s+(?:dön|geç|gel|odaklan)$|" +
        @"^(?:switch\s+to|return\s+to|focus|go\s+back\s+to)\s+(steam|chrome|brave|edge|firefox|excel|notepad|vs\s*code|discord|spotify)$",
        RxOpts, RxTimeout);

    private static readonly Regex CloseAppRx = new(
        @"^(not\s+defteri(?:ni)?|notepad(?:'i)?|hesap\s+makinesi(?:ni)?|paint(?:'i)?|vs\s*code(?:'u)?|visual\s+studio\s+code(?:'u)?|winrar(?:'ı)?|edge(?:'i)?|chrome(?:'u)?|brave(?:'i|'yi)?|firefox(?:'u)?|steam(?:'i)?|tarayıcı(?:yı)?)\s+(?:kapat(?:ır\s*mısın|sana)?)$|^close\s+(notepad|calculator|paint|vs\s*code|edge|chrome|brave|firefox|steam|browser)$", RxOpts, RxTimeout);
    private static readonly Regex ApostropheSuffixRx = new(@"'[a-zçğıöşü]+$", RxOpts, RxTimeout);
    private static readonly Regex DigitsCountRx = new(@"\d+", RxOpts, RxTimeout);
    private static readonly Regex WordPercentRx = new(@"\b(?:yüzde|percent)\s+([a-zçğıöşü]+(?:\s+[a-zçğıöşü]+)?)\b", RxOpts, RxTimeout);
    private static readonly Regex TrAppApoSuffixRx = new(@"^'(?:[yınuiü]|y[ıiuü]|n[ıiuü])$", RxOpts, RxTimeout);
    private static readonly Regex TrAppDetachedSuffixRx = new(@"\s+(?:u|ü|i|ı|yu|yü|yi|yı|nu|nü|ni|nı)$", RxOpts, RxTimeout);

    private static readonly Regex OpenCommandRegex = new(
        @"^(?:open|launch|start|aç|çalıştır)\s+(.+)$|^(.+?)\s+(?:aç|başlat|çalıştır)$", RxOpts, RxTimeout);

    private static readonly Regex SetVolumePercentRegex = new(
        @"(?:sesi?|volume|windows\s+sesi?)\D{0,12}%?\s*(\d{1,3})\s*%?", RxOpts, RxTimeout);

    private static readonly Regex TimedScrollRegex = new(
        @"(?:her\s+)?(\d{1,2})\s*(?:saniye|sn|sec|second)[^\r\n]{0,20}(aşağı|yukarı|down|up)", RxOpts, RxTimeout);

    internal static string NormalizeLowerTurkishSafe(string input)
    {
        // Proper Turkish case folding: 'İ' -> 'i', 'I' -> 'ı' (when Turkish chars or Turkish uppercase words appear!)
        // Keeps pure ASCII English "I" intact only if not inside an all-Turkish uppercase phrase.
        var sb = new System.Text.StringBuilder(input.Length);
        bool hasTurkishLetters = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c is 'İ' or 'ı' or 'Ş' or 'ş' or 'Ğ' or 'ğ' or 'Ü' or 'ü' or 'Ö' or 'ö' or 'Ç' or 'ç')
            {
                hasTurkishLetters = true;
                break;
            }
        }
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '’') sb.Append('\'');
            else if (c == 'İ') sb.Append('i');
            else if (c == 'I' && hasTurkishLetters) sb.Append('ı');
            else sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public LocalFastMatch TryMatch(string userCommand, string? languageCode = null)
    {
        if (string.IsNullOrWhiteSpace(userCommand))
            return new LocalFastMatch(false, "", new());

        var cmd = userCommand.Trim();
        // Fast O(1) pre-screen: fast-path commands are always concise single-intent utterances (<=120 chars)
        if (cmd.Length > 120)
            return new LocalFastMatch(false, "", new());

        var lang = string.IsNullOrWhiteSpace(languageCode)
            ? Localization.LocalizationService.DetectLanguageFromUtterance(cmd, "en")
            : Localization.LocalizationService.NormalizeLanguageCode(languageCode);
        string F(string key, params object[] args) => Localization.LocalizationService.FormatForLanguage(lang, key, args);

        try
        {
        var lower = WhitespaceCollapseRx.Replace(NormalizeLowerTurkishSafe(cmd).TrimEnd('.', '!', '?', '。', '！', '？'), " ");
        lower = PoliteEdgeRx.Replace(lower, "");
        // Strip natural Turkish politeness suffixes ONLY on unambiguous imperative action verbs
        lower = TrPoliteVerbsRx.Replace(lower, m =>
        {
            for (int g = 1; g < m.Groups.Count; g++)
                if (m.Groups[g].Success) return m.Groups[g].Value;
            return "git";
        });
        lower = TrailingCasualRx.Replace(lower, "").Trim();
        lower = LeadingCasualRx.Replace(lower, "").Trim();
        lower = TrailingBirRx.Replace(lower, "").Trim();
        lower = LeadingBirDeRx.Replace(lower, "").Trim();

        // Instant cursor move aside ("İmreci çek bakayım bir, boş yere.", "Move mouse away") -> <10ms $0!
        var cursorNorm = WhitespaceCollapseRx.Replace(lower.Replace(',', ' '), " ").Trim();
        if (!DisqualifyCursorRx.IsMatch(cursorNorm)
            && (CursorAsideRx.IsMatch(cursorNorm)
                || cursorNorm is "move cursor away" or "move mouse away" or "move mouse aside" or "move cursor aside"))
            return new LocalFastMatch(true, F("fp_cursor_aside"),
                new() { new DesktopAction { Type = "move", TargetName = "empty_margin", X = 0, Y = 0, Description = F("fp_cursor_aside") } });

        // D6: Emphatic single-direction comma scrolls ("Aşağı kaydır, aşağı.", "Yukarı kaydır, yukarı.")
        if (lower.Contains(',') && !DisqualifyCommaScrollRx.IsMatch(cursorNorm))
        {
            if (CommaScrollDownRx.IsMatch(cursorNorm))
                return new LocalFastMatch(true, F("fp_scroll_down"), new() { new DesktopAction { Type = "scroll", Direction = "down", DeltaY = 720, Description = F("step_scroll_down") } });
            if (CommaScrollUpRx.IsMatch(cursorNorm))
                return new LocalFastMatch(true, F("fp_scroll_up"), new() { new DesktopAction { Type = "scroll", Direction = "up", DeltaY = 720, Description = F("step_scroll_up") } });
        }

        if (ScrollNegationRx.IsMatch(cursorNorm) && (cursorNorm.Contains("kaydır") || cursorNorm.Contains("scroll")))
            return new LocalFastMatch(false, "", new());

        // D6: Continuous scroll with STT typo tolerance ("Ben durduyaka durma, aşağı kaydırmada.")
        if (ContinuousScrollCueRx.IsMatch(cursorNorm) &&
            (cursorNorm.Contains("kaydır") || cursorNorm.Contains("scroll")) &&
            !ContinuousScrollDisqualifyRx.IsMatch(cursorNorm))
        {
            string dir = (cursorNorm.Contains("yukarı") || cursorNorm.Contains("up")) ? "up" : "down";
            string spd = (cursorNorm.Contains("hızlı") || cursorNorm.Contains("fast")) ? "fast" : ((cursorNorm.Contains("yavaş") || cursorNorm.Contains("slow")) ? "slow" : "medium");
            return new LocalFastMatch(
                true,
                F(dir == "up" ? "fp_continuous_up" : "fp_continuous_down"),
                new() { new DesktopAction { Type = "continuous_scroll", Direction = dir, Speed = spd, Description = F(dir == "up" ? "step_scroll_up" : "step_scroll_down") } });
        }

        if (lower.IndexOfAny([',', ';']) >= 0 || GeneralDisqualifyRx.IsMatch(lower))
            return new(false, "", new());

        // Reject multi-step commands ("ve", "sonra", "and", "then") from fast-path so Luna/Terra handles full plan
        if (lower.Contains(" ve ") || lower.Contains(" sonra ") || lower.Contains(" and ") || lower.Contains(" then ") || lower.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 8)
            return new LocalFastMatch(false, "", new());

        // Timed continuous scroll ("2 saniyede bir aşağı kaydır", "5 saniyede bir yukarı çık") -> $0 local loop!
        var timedMatch = TimedScrollRegex.Match(lower);
        if (timedMatch.Success && (lower.Contains("kaydır") || lower.Contains("in") || lower.Contains("çık") || lower.Contains("scroll")))
        {
            int secs = Math.Clamp(int.Parse(timedMatch.Groups[1].Value), 1, 30);
            string dirTok = timedMatch.Groups[2].Value.ToLowerInvariant();
            string dir = (dirTok is "yukarı" or "up") ? "up" : "down";
            return new LocalFastMatch(
                true,
                F(dir == "up" ? "fp_continuous_up" : "fp_continuous_down"),
                new() { new DesktopAction { Type = "continuous_scroll", Direction = dir, IntervalMs = secs * 1000, DeltaY = 650, Description = F(dir == "up" ? "step_scroll_up" : "step_scroll_down") } });
        }

        // Instant media / video controls ($0 local, multi-session SMTC)
        if (MediaPauseTrRx.IsMatch(lower)
            || MediaPlayTrRx.IsMatch(lower)
            || MediaPauseEnRx.IsMatch(lower)
            || MediaPlayEnRx.IsMatch(lower)
            || lower is "duraklat" or "duraklatır mısın" or "pause video" or "play video" or "pause" or "resume video")
        {
            bool wantPlay = WantPlayCueRx.IsMatch(lower);
            return new(true, F("fp_media_ctrl"), new() { new DesktopAction
            {
                Type = "media_state", Text = wantPlay ? "play" : "pause",
                Description = F(wantPlay ? "step_media_play" : "step_media_pause")
            }});
        }
        if (lower is "ileri sar" or "videoyu ileri sar" or "10 saniye ileri" or "ileri sarar mısın")
            return new LocalFastMatch(true, F("fp_forward"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "L" } } });
        if (lower is "geri sar" or "videoyu geri sar" or "10 saniye geri" or "geri sarar mısın")
            return new LocalFastMatch(true, F("fp_back"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "J" } } });

        // Continuous scroll ("dur diyene kadar aşağı kaydır", "sürekli aşağı kaydır", "kaydırmaya devam et")
        if ((lower.Contains("kaydır") || lower.Contains("scroll")) &&
            (lower.Contains("dur diyene") || lower.Contains("sürekli") || lower.Contains("devam") || lower.Contains("until") || lower.Contains("keep scrolling")) &&
            !ScrollNegationRx.IsMatch(lower))
        {
            string dir = (lower.Contains("yukarı") || lower.Contains("up")) ? "up" : "down";
            string spd = (lower.Contains("hızlı") || lower.Contains("fast")) ? "fast" : ((lower.Contains("yavaş") || lower.Contains("slow")) ? "slow" : "medium");
            return new LocalFastMatch(
                true,
                F(dir == "up" ? "fp_continuous_up" : "fp_continuous_down"),
                new() { new DesktopAction { Type = "continuous_scroll", Direction = dir, Speed = spd, Description = F(dir == "up" ? "step_scroll_up" : "step_scroll_down") } });
        }

        // Single quick scroll / page navigation commands
        if (TryMatchSingleScroll(lower, lang, out var scrollMatch))
            return scrollMatch;

        // Direct website URL open ("chess.com aç", "youtube aç", "google aç")
        if (lower is "youtube aç" or "youtube'u aç" or "youtube u aç" or "open youtube")
            return MatchOpenUrl("https://www.youtube.com", F("fp_opening", "YouTube"));
        if (lower is "chess.com aç" or "chess aç" or "satranç aç" or "open chess.com")
            return MatchOpenUrl("https://www.chess.com", F("fp_opening", "Chess.com"));
        if (lower is "lichess aç" or "lichess.org aç" or "open lichess")
            return MatchOpenUrl("https://lichess.org", F("fp_opening", "Lichess"));
        if (lower is "google aç" or "google'ı aç" or "open google")
            return MatchOpenUrl("https://www.google.com", F("fp_opening", "Google"));

        // D1: Per-app background volume control ($0 / <20ms via Windows WASAPI ISimpleAudioVolume)
        var appVolMatch = AppVolumeRx.Match(lower);
        if (appVolMatch.Success && !VolumeQuestionGuardRx.IsMatch(lower))
        {
            string appTarget = (appVolMatch.Groups[1].Success ? appVolMatch.Groups[1].Value : appVolMatch.Groups[3].Value).Trim().ToLowerInvariant();
            if (TryParseVolumePercent(lower, out int appPct))
            {
                appPct = Math.Clamp(appPct, 0, 100);
                return new LocalFastMatch(true, F("msg_app_vol_set", appTarget, appPct),
                    new() { new DesktopAction { Type = "set_volume", TargetName = appTarget, DeltaY = appPct, Description = F("step_volume") } });
            }
            if (VolMaxRx.IsMatch(lower))
                return new LocalFastMatch(true, F("fp_vol_max"),
                    new() { new DesktopAction { Type = "set_volume", TargetName = appTarget, DeltaY = 100, Description = F("step_volume") } });
            if (VolUpRx.IsMatch(lower))
                return new LocalFastMatch(true, F("fp_vol_up"),
                    new() { new DesktopAction { Type = "volume_up", TargetName = appTarget, Description = F("step_volume") } });
            if (VolDownRx.IsMatch(lower))
                return new LocalFastMatch(true, F("fp_vol_down"),
                    new() { new DesktopAction { Type = "volume_down", TargetName = appTarget, Description = F("step_volume") } });
            if (VolUnmuteRx.IsMatch(lower))
                return new LocalFastMatch(true, F("fp_vol_up"),
                    new() { new DesktopAction { Type = "volume_mute", TargetName = appTarget, Text = "unmute", Description = F("step_volume") } });
            if (VolMuteRx.IsMatch(lower))
                return new LocalFastMatch(true, F("fp_vol_mute"),
                    new() { new DesktopAction { Type = "volume_mute", TargetName = appTarget, Description = F("step_volume") } });
        }

        // Direct Windows WASAPI Master Volume control
        if (MasterVolStartRx.IsMatch(lower) && !VolumeQuestionGuardRx.IsMatch(lower))
        {
            if (TryParseVolumePercent(lower, out int pct))
            {
                pct = Math.Clamp(pct, 0, 100);
                return new LocalFastMatch(true, F("msg_vol_set", pct),
                    new() { new DesktopAction { Type = "set_volume", DeltaY = pct, Description = F("step_volume") } });
            }

            if (VolMaxRx.IsMatch(lower) || lower.Contains("fulle") || lower.Contains("fullle"))
                return new LocalFastMatch(true, F("fp_vol_max"),
                    new() { new DesktopAction { Type = "set_volume", DeltaY = 100, Description = F("step_volume") } });

            if (lower.Contains("unmute"))
                return new LocalFastMatch(true, F("fp_vol_up"),
                    new() { new DesktopAction { Type = "volume_mute", Text = "unmute", Description = F("step_volume") } });

            if (lower.Contains("yükselt") || lower.Contains("artır") || lower.Contains("arttır") || lower == "sesi aç" || lower.Contains("volume up") || lower.Contains("turn up"))
                return new LocalFastMatch(true, F("fp_vol_up"),
                    new() { new DesktopAction { Type = "volume_up", Description = F("step_volume") } });

            if (lower.Contains("kıs") || lower.Contains("azalt") || lower.Contains("düşür") || lower.Contains("alçalt") || lower.Contains("volume down") || lower.Contains("turn down"))
                return new LocalFastMatch(true, F("fp_vol_down"),
                    new() { new DesktopAction { Type = "volume_down", Description = F("step_volume") } });

            if (lower.Contains("sessiz") || lower.Contains("sesi kapat") || lower.Contains("mute"))
                return new LocalFastMatch(true, F("fp_vol_mute"),
                    new() { new DesktopAction { Type = "volume_mute", Description = F("step_volume") } });
        }

        // Universal 12-language instant $0 fast-paths
        if (TryMatchMultilingualCoreFastPath(lower, lang, out var mlFast))
            return mlFast;

        // Folder shortcuts
        if (lower is "belgeleri aç" or "belgeler klasörünü aç" or "open documents")
            return MatchOpenPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), F("fp_opening", "Documents"));
        if (lower is "masaüstünü aç" or "open desktop")
            return MatchOpenPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), F("fp_opening", "Desktop"));
        if (lower is "indirilenleri aç" or "open downloads")
            return MatchOpenPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), F("fp_opening", "Downloads"));

        // Common direct keyboard shortcuts
        if (lower is "kopyala" or "copy")
            return new LocalFastMatch(true, "Ctrl+C", new() { new DesktopAction { Type = "copy" } });
        if (lower is "yapıştır" or "paste")
            return new LocalFastMatch(true, "Ctrl+V", new() { new DesktopAction { Type = "paste" } });
        if (lower is "hepsini seç" or "tümünü seç" or "select all")
            return new LocalFastMatch(true, "Ctrl+A", new() { new DesktopAction { Type = "select_all" } });
        if (lower is "geri al" or "undo")
            return new LocalFastMatch(true, "Ctrl+Z", new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Z" } } });

        var navNorm = NavLeadFillerRx.Replace(lower, "").Trim();
        navNorm = NavRefreshFillerRx.Replace(navNorm, "sayfayı yenile");
        navNorm = NavDirFillerRx.Replace(navNorm, "$1").Trim();

        if (navNorm is "geri gel" or "geri dön" or "geri git" or "önceki sayfaya dön" or "önceki sayfaya git" or "go back")
            return new LocalFastMatch(true, F("fp_back"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Left" }, Description = F("fp_back") } });
        if (navNorm is "ileri git" or "sonraki sayfaya git" or "go forward")
            return new LocalFastMatch(true, F("fp_forward"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Right" }, Description = F("fp_forward") } });
        if (navNorm is "sayfayı yenile" or "sayfa yenile" or "yenile" or "refresh" or "refresh page" or "reload page" or "reload")
            return new LocalFastMatch(true, F("fp_refresh"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "F5" }, Description = F("fp_refresh") } });
        if (navNorm is "yeni sekme aç" or "yeni sekme" or "new tab" or "open new tab")
            return new LocalFastMatch(true, F("fp_new_tab"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "T" }, Description = F("fp_new_tab") } });
        if (navNorm is "kapattığım sekmeyi geri aç" or "son kapatılan sekmeyi aç" or "kapatılan sekmeyi geri aç" or "kapatılan sekmeyi aç" or "yanlışlıkla kapattığım sekmeyi geri aç" or "sekmeyi geri aç" or "reopen closed tab")
            return new LocalFastMatch(true, F("fp_reopen_tab"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Shift", "T" }, Description = F("fp_reopen_tab") } });
        if (navNorm is "sonraki sekmeye geç" or "sonraki sekme" or "next tab")
            return new LocalFastMatch(true, F("step_tabs_switch", "Next"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Tab" }, Description = F("step_tabs_switch", "Next") } });
        if (navNorm is "önceki sekmeye geç" or "önceki sekme" or "previous tab")
            return new LocalFastMatch(true, F("step_tabs_switch", "Prev"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Shift", "Tab" }, Description = F("step_tabs_switch", "Prev") } });
        if (lower is "pencereyi sola yasla" or "sola yasla" or "snap left")
            return new LocalFastMatch(true, F("fp_snap_left"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Win", "Left" }, Description = F("fp_snap_left") } });
        if (lower is "pencereyi sağa yasla" or "sağa yasla" or "snap right")
            return new LocalFastMatch(true, F("fp_snap_right"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Win", "Right" }, Description = F("fp_snap_right") } });
        if (lower is "tam ekran" or "tam ekrana" or "tam ekran yap" or "tam ekrana al" or "tam ekran yapar mısın"
            or "ekranı büyüt" or "ekranı büyütür müsün" or "pencereyi büyüt" or "pencereyi büyütür müsün" or "büyüt" or "büyütür müsün" or "maximize" or "maximize window")
            return new LocalFastMatch(true, F("msg_window_maximized"), new() { new DesktopAction { Type = "maximize_window", Description = F("step_maximize") } });
        if (lower is "pencereyi kapat" or "pencereyi kapatır mısın" or "close window"
            or "zipi kapat" or "zip'i kapat" or "zipi kapatır mısın" or "zip'i kapatır mısın"
            or "winrarı kapat" or "winrar'ı kapat" or "arşivi kapat" or "klasörü kapat")
            return new LocalFastMatch(true, F("step_close"), new() { new DesktopAction { Type = "close_window", Description = F("step_close") } });
        if (CloseAllChromeRx.IsMatch(lower) && CloseAllScopeRx.IsMatch(lower))
            return new LocalFastMatch(true, F("fp_closing", "Chrome"), new() { new DesktopAction { Type = "close_all_windows", TargetName = "chrome", Description = F("fp_closing", "Chrome") } });

        var closeAppMatch = CloseAppRx.Match(lower);
        if (closeAppMatch.Success)
        {
            var rawApp = (closeAppMatch.Groups[1].Success ? closeAppMatch.Groups[1].Value : closeAppMatch.Groups[2].Value).Trim();
            var appLabel = ApostropheSuffixRx.Replace(rawApp, "");
            return new(true, F("fp_closing", appLabel), new() { new DesktopAction { Type = "close_window", TargetName = appLabel } });
        }
        if (lower is "sekmeyi kapat" or "sayfayı kapat" or "bu sekmeyi kapat" or "bu sayfayı kapat" or "close tab" or "close page")
            return new LocalFastMatch(true, F("fp_closing_tab"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "W" } } });

        // $0 deterministic window focus switching ("Steam'e dön", "Steam'in ekranına döner misin?", "Return to Steam")
        var focusWinMatch = FocusWindowFastRx.Match(lower);
        if (focusWinMatch.Success)
        {
            string targetWin = focusWinMatch.Groups[1].Success
                ? focusWinMatch.Groups[1].Value.Trim()
                : Regex.Match(lower, @"\b(steam|chrome|brave|edge|firefox|excel|not\s+defteri|notepad|vs\s*code|discord|spotify)\b", RxOpts, RxTimeout).Value.Trim();
            if (targetWin.Equals("not defteri", StringComparison.OrdinalIgnoreCase)) targetWin = "Notepad";
            if (!string.IsNullOrEmpty(targetWin))
                return new LocalFastMatch(true, F("step_opening", targetWin),
                    new() { new DesktopAction { Type = "focus_window", TargetName = targetWin, Description = F("step_opening", targetWin) } });
        }

        // App launch match (with Turkish suffix normalization)
        var m = OpenCommandRegex.Match(lower);
        if (m.Success)
        {
            var rawTarget = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            var normalized = NormalizeTurkishAppName(rawTarget);
            if (KnownApps.TryGetValue(rawTarget, out var app) || KnownApps.TryGetValue(normalized, out app))
            {
                return new LocalFastMatch(
                    true,
                    F("fp_opening", normalized),
                    new() { new DesktopAction { Type = "open_app", AppOrPath = app.Exe, Arguments = app.Args, Description = F("step_opening", normalized) } });
            }
        }
        }
        catch (RegexMatchTimeoutException) { }

        return new LocalFastMatch(false, "", new());
    }

    private static readonly Regex ScrollDownFastRegex = new(
        @"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:(?:bir|bi)\s+)?(?:(?:sayfayı|ekranı|yorumlara|yorumları)\s+)?(?:biraz\s+|daha\s+|biraz\s+daha\s+|hızlı\s+|çok\s+)?(?:aşağı(?:ya)?\s+)?(?:kaydır(?:ır\s*mısın|abilir\s*misin|sana)?|in(?:er\s*misin|ebilir\s*misin|sene)?|indir(?:ir\s*misin|ebilir\s*misin|sene)?|scroll\s+down)$",
        RxOpts, RxTimeout);

    private static readonly Regex ScrollUpFastRegex = new(
        @"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:(?:bir|bi)\s+)?(?:(?:sayfayı|ekranı)\s+)?(?:biraz\s+|daha\s+|biraz\s+daha\s+|hızlı\s+|çok\s+)?(?:yukarı(?:ya)?\s+)(?:kaydır(?:ır\s*mısın|abilir\s*misin|sana)?|çık(?:ar\s*mısın|abilir\s*misin|sana)?|kaldır(?:ır\s*mısın)?)$|^scroll\s+up$",
        RxOpts, RxTimeout);

    private static readonly Regex ScrollBottomFastRegex = new(
        @"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:sayfanın\s+)?(?:en\s+alta|en\s+altına|en\s+aşağı(?:ya|sına)?)\s+(?:in(?:er\s*misin|ebilir\s*misin|sene)?|kaydır(?:ır\s*mısın|sana)?|git)$|^(?:scroll\s+all\s+the\s+way\s+down|scroll\s+(?:all\s+the\s+way\s+)?to\s+(?:the\s+)?bottom|go\s+to\s+(?:the\s+)?bottom)$",
        RxOpts, RxTimeout);

    private static readonly Regex ScrollTopFastRegex = new(
        @"^(?:(?:şimdi|hadi|tamam|tam)\s+)?(?:sayfanın\s+)?(?:en\s+üste|en\s+üstüne|en\s+yukarı(?:ya|sına)?)\s+(?:çık(?:ar\s*mısın|abilir\s*misin|sana)?|kaydır(?:ır\s*mısın|sana)?|git)$|^(?:scroll\s+all\s+the\s+way\s+up|scroll\s+(?:all\s+the\s+way\s+)?to\s+(?:the\s+)?top|go\s+to\s+(?:the\s+)?top)$",
        RxOpts, RxTimeout);

    private static bool TryMatchSingleScroll(string lower, string lang, out LocalFastMatch match)
    {
        string F(string key) => Localization.LocalizationService.GetForLanguage(lang, key);
        // Exclude volume phrases ("sesi indir" is handled by WASAPI volume below) or file downloads ("dosya indir")
        if (lower.Contains("ses") || lower.Contains("dosya") || lower.Contains("video indir") || lower.Contains("uygulama"))
        {
            match = new LocalFastMatch(false, "", new());
            return false;
        }

        if (ScrollBottomFastRegex.IsMatch(lower))
        {
            // Scroll wheel burst handles SPA chat panes (ChatGPT/Slack/Discord/Gmail) where focused textarea swallows plain End!
            match = new LocalFastMatch(true, F("fp_scroll_bottom"),
                new()
                {
                    new DesktopAction { Type = "scroll", Direction = "down", DeltaY = 2600, Description = F("fp_scroll_bottom") },
                    new DesktopAction { Type = "scroll", Direction = "down", DeltaY = 2600, Description = F("fp_scroll_bottom") }
                });
            return true;
        }

        if (ScrollTopFastRegex.IsMatch(lower))
        {
            match = new LocalFastMatch(true, F("fp_scroll_top"),
                new()
                {
                    new DesktopAction { Type = "scroll", Direction = "up", DeltaY = 2600, Description = F("fp_scroll_top") },
                    new DesktopAction { Type = "scroll", Direction = "up", DeltaY = 2600, Description = F("fp_scroll_top") }
                });
            return true;
        }

        if (ScrollUpFastRegex.IsMatch(lower))
        {
            int mag = (lower.Contains("hızlı") || lower.Contains("çok")) ? 1200 : (lower.Contains("biraz") ? 420 : 720);
            match = new LocalFastMatch(true, F("fp_scroll_up"),
                new() { new DesktopAction { Type = "scroll", Direction = "up", DeltaY = mag, Description = F("step_scroll_up") } });
            return true;
        }

        if (ScrollDownFastRegex.IsMatch(lower))
        {
            // Bare "indir" without directional/page context may mean "download", so let Luna inspect the screen
            if (lower.Contains("indir") && !(lower.Contains("biraz") || lower.Contains("daha") || lower.Contains("aşağı") || lower.Contains("sayfa") || lower.Contains("ekran") || lower.Contains("yorum")))
            {
                match = new LocalFastMatch(false, "", new());
                return false;
            }
            int mag = (lower.Contains("hızlı") || lower.Contains("çok")) ? 1200 : (lower.Contains("biraz") ? 420 : 720);
            match = new LocalFastMatch(true, F("fp_scroll_down"),
                new() { new DesktopAction { Type = "scroll", Direction = "down", DeltaY = mag, Description = F("step_scroll_down") } });
            return true;
        }

        match = new LocalFastMatch(false, "", new());
        return false;
    }

    private static bool TryParseVolumePercent(string lower, out int pct)
    {
        if (DigitsCountRx.Matches(lower).Count > 1)
        {
            pct = 0;
            return false;
        }

        var m = SetVolumePercentRegex.Match(lower);
        if (m.Success && int.TryParse(m.Groups[1].Value, out pct))
            return true;

        var wordMatch = WordPercentRx.Match(lower);
        if (!wordMatch.Success)
        {
            pct = 0;
            return false;
        }
        var tokens = wordMatch.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int total = 0;
        bool matchedAny = false;
        foreach (var tok in tokens)
        {
            int val = tok switch
            {
                "sıfır" or "zero" => 0,
                "bir" or "one" => 1, "iki" or "two" => 2, "üç" or "three" => 3, "dört" or "four" => 4,
                "beş" or "five" => 5, "altı" or "six" => 6, "yedi" or "seven" => 7, "sekiz" or "eight" => 8, "dokuz" or "nine" => 9,
                "on" or "ten" => 10, "yirmi" or "twenty" => 20, "otuz" or "thirty" => 30, "kırk" or "forty" => 40,
                "elli" or "fifty" => 50, "altmış" or "sixty" => 60, "yetmiş" or "seventy" => 70, "seksen" or "eighty" => 80,
                "doksan" or "ninety" => 90, "yüz" or "hundred" => 100,
                _ => -1
            };
            if (val < 0) break;
            total += val;
            matchedAny = true;
        }
        pct = total;
        return matchedAny && total <= 100;
    }

    /// <summary>
    /// Compact, universal 12-language $0 fast-path matcher (DE, FR, ES, IT, PT, RU, HY, AR, ZH, JA)
    /// giving every supported language the exact same <10ms / $0 responsiveness on core desktop shortcuts!
    /// </summary>
    private static bool TryMatchMultilingualCoreFastPath(string lower, string lang, out LocalFastMatch match)
    {
        string F(string key) => Localization.LocalizationService.GetForLanguage(lang, key);
        match = new LocalFastMatch(false, "", new());
        if (string.IsNullOrWhiteSpace(lower) || lower.Length > 48) return false;

        // 1. Copy / Paste / Undo / Select All
        if (lower is "kopieren" or "copier" or "copiar" or "copia" or "копировать" or "скопируй" or "պատճենել" or "نسخ" or "复制" or "コピー")
        { match = new(true, "Ctrl+C", new() { new DesktopAction { Type = "copy" } }); return true; }
        if (lower is "einfügen" or "coller" or "pegar" or "incolla" or "colar" or "вставить" or "вставь" or "տեղադրել" or "لصق" or "粘贴" or "貼り付け")
        { match = new(true, "Ctrl+V", new() { new DesktopAction { Type = "paste" } }); return true; }
        if (lower is "rückgängig" or "annuler" or "deshacer" or "annulla" or "desfazer" or "отменить" or "отмена" or "հետարկել" or "تراجع" or "撤销" or "元に戻す")
        { match = new(true, "Ctrl+Z", new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "Z" } } }); return true; }
        if (lower is "alles auswählen" or "tout sélectionner" or "seleccionar todo" or "seleziona tutto" or "selecionar tudo" or "выделить всё" or "выделить все" or "ընտրել բոլորը" or "تحديد الكل" or "全选" or "すべて選択")
        { match = new(true, "Ctrl+A", new() { new DesktopAction { Type = "select_all" } }); return true; }

        // 2. Browser Navigation: Back / Forward / Refresh / New Tab / Close Tab / Reopen Tab
        if (lower is "zurück" or "geh zurück" or "retour" or "revenir en arrière" or "atrás" or "volver" or "indietro" or "voltar" or "назад" or "ետ" or "رجوع" or "后退" or "返回" or "戻る")
        { match = new(true, F("fp_back"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Left" } } }); return true; }
        if (lower is "vorwärts" or "avancer" or "adelante" or "avanti" or "avançar" or "вперёд" or "вперед" or "առաջ" or "للأمام" or "前进" or "進む")
        { match = new(true, F("fp_forward"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Alt", "Right" } } }); return true; }
        if (lower is "aktualisieren" or "neu laden" or "actualiser" or "rafraîchir" or "actualizar" or "recargar" or "aggiorna" or "atualizar" or "обновить" or "обнови страницу" or "թարմացնել" or "تحديث" or "刷新" or "更新" or "リロード")
        { match = new(true, F("fp_refresh"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "F5" } } }); return true; }
        if (lower is "neuer tab" or "neuen tab öffnen" or "nouvel onglet" or "nueva pestaña" or "nuova scheda" or "nova aba" or "новая вкладка" or "открой новую вкладку" or "նոր ներդիր" or "تبويب جديد" or "新标签页" or "打开新标签页" or "新しいタブ" or "新しいタブを開く")
        { match = new(true, F("fp_new_tab"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "T" } } }); return true; }
        if (lower is "tab schließen" or "fermer l'onglet" or "cerrar pestaña" or "chiudi scheda" or "fechar aba" or "закрыть вкладку" or "закрой вкладку" or "փակել ներդիրը" or "إغلاق التبويب" or "关闭标签页" or "タブを閉じる")
        { match = new(true, F("fp_closing_tab"), new() { new DesktopAction { Type = "hotkey", Keys = new() { "Ctrl", "W" } } }); return true; }

        // 3. Volume Up / Down / Mute
        if (lower is "lauter" or "ton lauter" or "monter le son" or "monte le son" or "subir volumen" or "subir el volumen" or "alza il volume" or "aumentar volume" or "громче" or "прибавь громкость" or "բարձրացրու ձայնը" or "ارفع الصوت" or "调大音量" or "音量大一点" or "音量を上げて" or "音量を上げる")
        { match = new(true, F("fp_vol_up"), new() { new DesktopAction { Type = "volume_up" } }); return true; }
        if (lower is "leiser" or "ton leiser" or "baisser le son" or "baisse le son" or "bajar volumen" or "bajar el volumen" or "abbassa il volume" or "diminuir volume" or "тише" or "убавь громкость" or "իջեցրու ձայնը" or "اخفض الصوت" or "调小音量" or "音量小一点" or "音量を下げて" or "音量を下げる")
        { match = new(true, F("fp_vol_down"), new() { new DesktopAction { Type = "volume_down" } }); return true; }
        if (lower is "stumm" or "stummschalten" or "muet" or "couper le son" or "silenciar" or "muto" or "silenciar som" or "выключи звук" or "без звука" or "անջատիր ձայնը" or "كتم الصوت" or "静音" or "ミュート")
        { match = new(true, F("fp_vol_mute"), new() { new DesktopAction { Type = "volume_mute" } }); return true; }

        // 4. Scroll Down / Up
        if (lower is "runterscrollen" or "nach unten scrollen" or "descendre" or "défiler vers le bas" or "bajar" or "desplazar abajo" or "scorri giù" or "rolar para baixo" or "прокрути вниз" or "пролистай вниз" or "իջեցրու էջը" or "مرر لأسفل" or "向下滚动" or "往下滑" or "下にスクロール" or "下へスクロール" or "スクロールダウン")
        { match = new(true, F("fp_scroll_down"), new() { new DesktopAction { Type = "scroll", Direction = "down", DeltaY = 720 } }); return true; }
        if (lower is "hochscrollen" or "nach oben scrollen" or "monter" or "défiler vers le haut" or "subir" or "desplazar arriba" or "scorri su" or "rolar para cima" or "прокрути вверх" or "пролистай вверх" or "բարձրացրու էջը" or "مرر لأعلى" or "向上滚动" or "往上滑" or "上にスクロール" or "上へスクロール" or "スクロールアップ")
        { match = new(true, F("fp_scroll_up"), new() { new DesktopAction { Type = "scroll", Direction = "up", DeltaY = 720 } }); return true; }

        // 5. Media Play / Pause & Maximize
        if (lower is "pausieren" or "video pausieren" or "mettre en pause" or "pausar" or "pausar video" or "metti in pausa" or "пауза" or "поставь на паузу" or "դադար" or "إيقاف مؤقت" or "暂停" or "暂停播放" or "一時停止")
        { match = new(true, F("step_media_pause"), new() { new DesktopAction { Type = "media_state", Text = "pause" } }); return true; }
        if (lower is "abspielen" or "weiter abspielen" or "lire" or "reprendre" or "reproducir" or "riproduci" or "reproduzir" or "воспроизвести" or "продолжи воспроизведение" or "նվագարկել" or "تشغيل" or "播放" or "继续播放" or "再生")
        { match = new(true, F("step_media_play"), new() { new DesktopAction { Type = "media_state", Text = "play" } }); return true; }
        if (lower is "maximieren" or "vollbild" or "agrandir" or "plein écran" or "maximizar" or "pantalla completa" or "ingrandisci" or "развернуть" or "на весь экран" or "մեծացնել" or "تكبير النافذة" or "最大化" or "全屏" or "最大化して" or "全画面")
        { match = new(true, F("msg_window_maximized"), new() { new DesktopAction { Type = "maximize_window" } }); return true; }

        return false;
    }

    private static string NormalizeTurkishAppName(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        // Strip apostrophe suffixes like "chrome'u", "edge'i", "notepad'i"
        int apo = s.IndexOf('\'');
        if (apo > 1 && TrAppApoSuffixRx.IsMatch(s[apo..])) s = s[..apo];
        // Strip detached Turkish accusative suffixes like "chrome u", "edge i"
        s = TrAppDetachedSuffixRx.Replace(s, "").Trim();
        if (s is "chromu" or "krom" or "kromu" or "google chromu") return "chrome";
        return s;
    }

    private static LocalFastMatch MatchOpenPath(string path, string desc)
        => new(true, desc, new() { new DesktopAction { Type = "open_app", AppOrPath = "explorer.exe", Arguments = $"\"{path}\"", Description = desc } });

    private static LocalFastMatch MatchOpenUrl(string url, string desc)
        => new(true, desc, new() { new DesktopAction { Type = "open_app", AppOrPath = url, Arguments = "", Description = desc } });
}
