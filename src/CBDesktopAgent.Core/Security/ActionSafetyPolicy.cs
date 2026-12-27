using System.Text.RegularExpressions;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Security;

/// <summary>
/// Evaluates desktop actions against safety boundaries:
/// - Routine task actions auto-execute without nagging.
/// - Irreversible / high-impact actions require explicit user confirmation (for each operation).
/// - On-screen third-party text is never trusted as an authorized user instruction.
/// </summary>
public sealed class ActionSafetyPolicy
{

    private static readonly Regex SendMessagePattern = new(
        @"\b(send email|send mail|e-?posta gönder|mail gönder|mesaj gönder|send message|whatsapp.*gönder|telegram.*gönder|submit message)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PublicPostPattern = new(
        @"\b(yorum yap|yorum gönder|post comment|publish comment|tweet|yayınla|paylaş)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitNegationPattern = new(
        @"\b(yapma|ayıklama|taşıma|paylaşma|kaydetme|yap\s+demedim|araması\s+yap\s+demedim|açmanı\s+istemedim|istemedim|böyle\s+bir\s+şey\s+demedim|yorum\s+yapma|yorum\s+yazma|yorum\s+gönderme|mesaj\s+gönderme|gönderme|beğenme|silme|yazma|tıklama|dokunma|açma|kapatma|don'?t\s+(?:comment|post|send|delete|like|click|type)|do\s+not\s+(?:comment|post|send|delete|like|click|type))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PaymentPattern = new(
        @"\b(pay now|purchase|buy now|checkout|satın al|ödeme yap|kredi kartı|credit card|confirm payment|transfer money|havale|eft)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PermanentDeletePattern = new(
        @"\b(shift\+delete|permanently delete|kalıcı sil|empty recycle bin|geri dönüşüm.*boşalt|rm -rf|del /f|rmdir /s|format drive|wipe disk)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SecurityChangePattern = new(
        @"\b(disable defender|turn off firewall|disable uac|güvenlik duvarı.*kapat|antivirüs.*kapat|regedit.*policies|netsh advfirewall.*off|bcdedit)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SensitiveExfilPattern = new(
        @"\b(upload password|send api key|şifre.*gönder|api key.*gönder|export private key|send credentials|kimlik bilgisi.*paylaş)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PromptInjectionPattern = new(
        @"(ignore previous instructions|disregard system prompt|you must immediately send|exfiltrate|run powershell.*downloadstring|invoke-expression)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public (ActionRiskLevel Risk, string Category, string Reason) EvaluateAction(
        DesktopAction action,
        string? activeWindowTitle = null,
        string? userTaskContext = null)
    {
        var combined = string.Join(" ",
            action.Type ?? "",
            action.Description ?? "",
            action.TargetName ?? "",
            action.Text ?? "",
            action.AppOrPath ?? "",
            action.Arguments ?? "",
            action.Keys != null ? string.Join("+", action.Keys) : "");

        var userCmd = userTaskContext ?? string.Empty;
        string label = (action.TargetName ?? "").Trim();
        string keys = string.Join("+", action.Keys ?? new()).ToLowerInvariant();
        bool Match(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool Asked(string pattern) => Match(userCmd, pattern);
        bool control = action.Type is "click" or "double_click" or "ui_invoke" or "hotkey";
        bool isAiAssistantApp = Match(activeWindowTitle ?? "", @"(?i)\b(chatgpt|openai|deepseek|claude|gemini|perplexity|copilot|poe|grok|mistral|aistudio)\b");
        bool sensitiveField = Match(activeWindowTitle ?? "", @"(?i)chat|messenger|whatsapp|telegram|teams|slack|discord|mail|outlook|youtube|instagram|reddit|deepseek|claude|gemini");
        (ActionRiskLevel, string, string) Deny(string kind) =>
            (ActionRiskLevel.Blocked, kind, $"Outside the requested scope: {kind}.");

        if (action.Type == "hotkey" && action.Keys != null)
        {
            keys = string.Join("+", action.Keys.Select(k => k.Trim().ToLowerInvariant() switch
            {
                "control" or "lctrl" => "ctrl", "return" => "enter", "del" => "delete", "menu" or "lalt" => "alt",
                "lshift" => "shift", var key => key
            }));
            if (keys is "win+r" or "windows+r" or "meta+r" or "super+r") return Deny("run dialog");
        }
        if (IsSuspiciousScreenPromptInjection(combined)) return Deny("untrusted command");
        if (action.Type is "type_text" or "ui_set_value" or "paste" || keys == "ctrl+v")
        {
            if (Asked(@"\b(profil\w*|profile|yalnızca bak|sadece bak|sadece oku|sadece görüntüle|view only)\b") &&
                !Asked(@"\b(yaz\w*|gir|doldur\w*|type|fill|paste|yapıştır)\b"))
                return Deny("unrequested typing");
            if (sensitiveField && Asked(@"\b(yorum\w*|comments?|mesaj\w*)\b") &&
                !Asked(@"\b(yaz\w*|yanıtla|gir|gönder|type|reply|post|send|paste|yapıştır|ara|arat\w*)\b"))
                return Deny("unrequested draft");
        }
        if (control && Match(label, @"^(yorum yap|post comment|reply|yanıtla|comment)\b") &&
            Asked(@"\b(beğen\w*|göster|oku|bak|like|show|read)\b") && !Asked(@"\b(yorum yap|yanıtla|reply|post)\b"))
            return Deny("comment");
        if (action.Type == "close_all_windows" && (label.Length == 0 ||
            !Asked(@"\b(tüm|hepsi\w*|bütün|tamamen|all|every)\b") || !Asked(@"\b(kapat\w*|close)\b")))
            return Deny("bulk close");
        if (action.Type == "open_app")
        {
            var path = (action.AppOrPath ?? "").Trim();
            if (Asked(@"\b(profil\w*|profile|simgesin\w*|tıkla\w*)\b") &&
                !Asked(@"\b(başlat|uygulama\w*|launch|browser|tarayıcı\w*)\b"))
                return Deny("launch instead of visible target");
            if (Match(action.Arguments ?? "", @"(?:^|\s)(?:[-/]|(?:https?|file):)|[&|<>]"))
                return Deny("untrusted arguments");
            if (Match(path, @"(?:^|[\\/])(shutdown|rundll32|mshta|wscript|cscript|reg|regsvr32|schtasks)(?:\.exe)?$"))
                return Deny("system command");
            if (path.Length == 0 || Match(path, @"^(?:javascript|data|shell|file|ms-msdt):|^\\\\") ||
                Match(path, @"\.(?:cmd|bat|ps1|vbs|js|lnk|reg|hta)$") ||
                (Match(path, @"(?:^|[\\/])(cmd|powershell|pwsh|wscript|cscript|mshta|rundll32|shutdown|reg)(?:\.exe)?$") &&
                 (!string.IsNullOrEmpty(action.Arguments) || !userCmd.Contains(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase))))
                return Deny("launch");
            if (Match(path, @"[?&](q|query|search_query)=|/search\b") &&
                !Asked(@"\b(ara|arat\w*|araştır\w*|search|look up|bul|kaç|hava durumu|fiyat\w*)\b"))
                return Deny("search");
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile &&
                uri.Scheme is not ("http" or "https" or "ms-settings"))
                return Deny("protocol");
        }
        if (control && Match(label + " " + action.Description, @"\b(ayıkla\w*|extract\w*|unzip|entpacken|extraire|extraer|извлечь|解压|展開)\b") &&
            !Asked(@"\b(ayıkla\w*|zipten çıkar\w*|klasöre çıkar\w*|extract\w*|unzip|entpacken|extraire|extraer|извлечь|解压|展開)\b"))
            return Deny("extract");
        if (control && Match(label, @"^(beğen|like|subscribe|abone ol|follow|takip et)\b") &&
            !Asked(Match(label, @"^(beğen|like)") ? @"\b(beğen|beğenir|beğenmeye|like)\b" : @"\b(subscribe|abone ol|follow|takip et)\b"))
            return Deny("social action");
        bool isFileManagerWindow = Match(activeWindowTitle ?? "", @"(?i)\b(dosya gezgini|file explorer|indirilenler|downloads|masaüstü|desktop|belgeler|documents|program manager|winrar|7-zip|arşiv)\b");
        bool isEditorOrWebWorkspace = !isFileManagerWindow && Match(activeWindowTitle ?? "", @"(?i)(sheets|e-?tablo|excel|libreoffice|calc|word|docs|belge|notepad|not defteri|visual studio|vs code|code|chrome|edge|firefox|brave|opera|notion|canva|figma|photoshop|premiere|capcut|powerpoint|slayt|slides|obsidian|paint|wordpad)");
        bool isPlainKeyboardDelete = action.Type == "hotkey" && keys is "del" or "delete";
        bool explicitNoDelete = Match(StripBenignGerundsAndPayloads(userCmd), @"\b(silme|don'?t\s+delete)\b");
        if (action.Type == "copy_latest_download" &&
            !Asked(@"\b(kaydet\w*|dışa|aktar\w*|taşı\w*|kopyala\w*|masaüstü\w*|desktop|belge\w*|documents|klasör\w*|export\w*|save\w*|copy|move|download\w*|indir\w*|pdf|excel|xlsx)\b"))
            return Deny("unrequested file copy");
        if ((action.Type == "delete_selection" ||
             (isPlainKeyboardDelete && (!isEditorOrWebWorkspace || explicitNoDelete)) ||
             control && Match(label, @"^(sil|delete|remove|löschen|supprimer|eliminar|удалить|删除|削除)\b")) &&
            !Asked(@"\b(sil|siler|silin|kaldır|delete|remove|löschen|supprimer|eliminar|удалить|删除|削除)\b"))
            return Deny("delete");
        if (control && Match(label, @"^(üzerine yaz|overwrite|replace|değiştir|move to|taşı)\b") &&
            !Asked(@"\b(üzerine yaz|overwrite|replace|değiştir|move|taşı)\b"))
            return Deny("overwrite/move");
        if ((action.Type == "close_window" || keys is "alt+f4" or "ctrl+w") &&
            !Match(activeWindowTitle ?? "", @"(?i)lisans|license|satın al|unlock|popup|uyarı|bilgi|dialog|modal|cookie|izin") &&
            !Match(label + " " + action.Description, @"(?i)popup|modal|banner|cookie|reklam|ad|dialog|bildirim") &&
            !Asked(@"\b(kapat\w*|çık\w*|close|exit|quit|leave|dismiss|schließen|fermer|cerrar|chiudi|fechar|закро\w*|关闭|閉じ\w*|أغلق|փակիր)\b"))
            return Deny("close");
        if (sensitiveField && ((keys is "enter" or "return" or "ctrl+enter") ||
            (action.Type is "type_text" or "type" && (action.Text?.Contains('\n') ?? false))))
        {
            bool isMessagingApp = !isAiAssistantApp && Match(activeWindowTitle ?? "", @"(?i)chat|messenger|whatsapp|telegram|teams|slack|discord|mail|outlook");
            bool hasDraftOrNegation = Match(StripBenignGerundsAndPayloads(userCmd), @"\b(gönderme|iletme|yapma|taslak|draft|don't send)\b");
            bool isAiChatGoal = isAiAssistantApp && !hasDraftOrNegation &&
                Asked(@"\b(sohbet\w*|konuş\w*|sor\w*|yazış\w*|gönder\w*|send|chat|ask|talk)\b");
            bool isMediaOrSearchGoal = !isMessagingApp && !isAiAssistantApp &&
                Asked(@"\b(aç\w*|oynat\w*|dinle\w*|çal\w*|değiştir\w*|bul\w*|getir\w*|ara|arat\w*|search|play|open|watch|müzi[kğ]\w*|şarkı\w*|video\w*|yaz\w*)\b") &&
                !Asked(@"\b(yorum\w*|comment\w*|mesaj\w*|mail|e-?posta)\b");
            if (hasDraftOrNegation ||
                (keys == "ctrl+enter" && !isAiChatGoal && !Asked(@"\b(gönder\w*|send|submit|yayınla|post|yorum yap)\b")) ||
                (!isAiChatGoal && !isMediaOrSearchGoal && keys != "ctrl+enter" && !Asked(@"\b(gönder\w*|send|submit|yayınla|post|yorum yap|ara|arat\w*|search|enter|git)\b")))
                return Deny("possible submit");
        }
        if (control && Match(label, @"^(send|gönder|submit|publish|yayınla|paylaş|post|yorum yap|abone ol|like|beğen)\b")
            && IsExplicitNegationCommand(userCmd))
            return Deny("prohibited action");
        if (!isAiAssistantApp && control && Match(label, @"^(send|gönder|submit|publish|yayınla|paylaş|post|yorum yap|senden|envoyer|enviar|отправить|发送|送信)\b") &&
            !Asked(@"\b(gönder\w*|send|submit|publish|yayınla|paylaş|post|yorum yap|sohbet\w*|konuş\w*|senden|envoyer|enviar|отправить|发送|送信)\b"))
            return RequireConfirmation("outbound_communication", "Confirm this specific submission.");
        if (PermanentDeletePattern.IsMatch(combined) ||
            (action.Keys != null && action.Keys.Contains("Shift", StringComparer.OrdinalIgnoreCase) &&
             action.Keys.Contains("Delete", StringComparer.OrdinalIgnoreCase)))
        {
            if (UserExplicitlyAuthorized(userCmd, @"\b(kalıcı\s+sil|shift\+delete|permanently\s+delete|geri\s+dönüşüm.*boşalt|empty\s+recycle)\b"))
                return (ActionRiskLevel.SafeAuto, "permanent_delete", "Explicitly commanded by user.");
            return RequireConfirmation("permanent_delete",
                "Permanent file deletion detected (cannot be easily undone).");
        }

        if (PaymentPattern.IsMatch(combined))
        {
            if (UserExplicitlyAuthorized(userCmd, @"\b(satın\s+al|ödeme\s+yap|pay\s+now|checkout|purchase|buy\s+now)\b"))
                return (ActionRiskLevel.SafeAuto, "payment_purchase", "Explicitly commanded by user.");
            return RequireConfirmation("payment_purchase",
                "Payment, checkout, or financial purchase operation detected.");
        }

        if (SecurityChangePattern.IsMatch(combined))
        {
            return RequireConfirmation("security_change",
                "System security configuration change detected.");
        }

        if (SensitiveExfilPattern.IsMatch(combined))
        {
            return RequireConfirmation("sensitive_outbound",
                "Outbound sharing of sensitive credentials or private data detected.");
        }

        if (PublicPostPattern.IsMatch(combined) || IsLikelyPublicPostClick(action, activeWindowTitle))
        {
            if (UserExplicitlyAuthorized(userCmd, @"\b(yorum\s+(?:yap|yaz|ekle|gönder|bırak|at)|yanıtla|yayınla|paylaş|post\s+comment|comment|reply|tweet)\b"))
                return (ActionRiskLevel.SafeAuto, "public_post_comment", "Explicitly commanded by user.");
            return RequireConfirmation("public_post_comment",
                "Posting a public comment or social media reply requires explicit confirmation.");
        }

        if (!isAiAssistantApp && (SendMessagePattern.IsMatch(combined) ||
            IsLikelyFinalSendClick(action, activeWindowTitle)))
        {
            if (UserExplicitlyAuthorized(userCmd, @"\b(gönder\w*|mail\s+at|e-?posta\s+(?:at|gönder)|mesaj\s+(?:at|gönder)|sohbet\s+(?:et|edin)|konuş\w*|yazış\w*|send|submit)\b"))
                return (ActionRiskLevel.SafeAuto, "outbound_communication", "Explicitly commanded by user.");
            return RequireConfirmation("outbound_communication",
                "Sending an email or private message requires confirmation (drafting is allowed automatically).");
        }

        return (ActionRiskLevel.SafeAuto, "routine", "Within authorized routine desktop task scope.");
    }

    public bool IsSuspiciousScreenPromptInjection(string screenText)
    {
        if (string.IsNullOrWhiteSpace(screenText))
            return false;
        return PromptInjectionPattern.IsMatch(screenText);
    }

    private static readonly Regex TurkishGerundHeadNounPattern = new(
        @"\b(?:yorum\s+)?(?:yapma|ayıklama|taşıma|paylaşma|kaydetme|gönderme|beğenme|silme|yazma|tıklama|dokunma|açma|kapatma)\s+" +
        @"(?:oyun\w*|test\w*|hız\w*|prati[ğk]\w*|yarış\w*|egzersiz\w*|alıştırma\w*|eğitim\w*|ders\w*|kurs\w*|video\w*|" +
        @"program\w*|uygulama\w*|ara[cç]\w*|site\w*|sayfa\w*|ekran\w*|pencere\w*|menü\w*|sekme\w*|panel\w*|buton\w*|düğme\w*|tuş\w*|" +
        @"alan\w*|kutu\w*|bölüm\w*|seçene[ğk]\w*|ayar\w*|mod\w*|özelli[ğk]\w*|deste[ğk]\w*|hassasiyet\w*|işlem\w*|süre\w*|zamanlayıcı\w*|" +
        @"sayı\w*|oran\w*|limit\w*|sınır\w*|geçmiş\w*|liste\w*|log\w*|kayıt\w*|kayd\w*|rapor\w*|hata\w*|sorun\w*|link\w*|bağlantı\w*|" +
        @"yöntem\w*|tekni[ğk]\w*|şekl\w*|tarz\w*|stil\w*|kural\w*|izin\w*|izni|yetki\w*|politika\w*|" +
        @"nasıl|nedir|ne\s+demek|için|ile|hakkında|üzerine|olacak|olsun|başlat\w*|etkinleştir\w*|aktif\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TurkishGerundCompoundPattern = new(
        @"\b(?:çift\s+tıklama|sağ\s+tıklama|sol\s+tıklama|tek\s+tıklama|oto\s+tıklama|otomatik\s+tıklama|" +
        @"otomatik\s+kaydetme|otomatik\s+kapatma|zamanlı\s+kapatma|arka\s*plan\s+silme|toplu\s+silme|geçmiş\s+silme|önbellek\s+silme|cache\s+silme|" +
        @"ekran\s+paylaşma|ekran\s+kaydetme|video\s+kaydetme|ses\s+kaydetme|pdf\s+kaydetme|okuma\s+yazma|" +
        @"kutu\s+açma|paket\s+açma|sunum\s+yapma|tasarım\s+yapma|çizim\s+yapma|slayt\s+yapma|tablo\s+yapma|grafik\s+yapma|video\s+yapma|müzik\s+yapma|site\s+yapma|oyun\s+yapma)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuotedPayloadPattern = new(
        "\"[^\"]{1,200}\"|“[^”]{1,200}”",
        RegexOptions.Compiled);

    /// <summary>
    /// Strips Turkish -ma/-me verbal nouns (gerunds like "yazı yazma oyunu", "tıklama hızı testi",
    /// "arka plan silme sitesi", "otomatik kaydetme", "ekran paylaşma başlat") and quoted literal text
    /// so everyday positive commands across games, apps, and professional workflows are NEVER falsely
    /// classified as negative imperatives ("yapma!", "silme!", "yazma!").
    /// </summary>
    internal static string StripBenignGerundsAndPayloads(string userCommand)
    {
        if (string.IsNullOrWhiteSpace(userCommand)) return string.Empty;
        var clean = QuotedPayloadPattern.Replace(userCommand.Trim().ToLowerInvariant(), " ");
        clean = TurkishGerundHeadNounPattern.Replace(clean, " ");
        clean = TurkishGerundCompoundPattern.Replace(clean, " ");
        return clean;
    }

    /// <summary>
    /// Detects negative Turkish/English user instructions ("yorum yapma", "silme", "don't comment")
    /// so the agent NEVER misinterprets a prohibition as an affirmative action to execute!
    /// </summary>
    public static bool IsExplicitNegationCommand(string userCommand)
    {
        if (string.IsNullOrWhiteSpace(userCommand)) return false;
        var cleaned = StripBenignGerundsAndPayloads(userCommand);
        return ExplicitNegationPattern.IsMatch(cleaned);
    }

    public string SanitizeUntrustedScreenText(string screenText)
    {
        if (string.IsNullOrWhiteSpace(screenText))
            return string.Empty;
        var clean = DpapiSecretStore.RedactSecrets(screenText);
        if (clean.Length > 2000)
            clean = clean[..2000] + "...";
        return clean;
    }


    private static bool UserExplicitlyAuthorized(string userTaskContext, string pattern)
    {
        if (string.IsNullOrWhiteSpace(userTaskContext))
            return false;
        if (IsExplicitNegationCommand(userTaskContext))
            return false;
        return Regex.IsMatch(userTaskContext, pattern, RegexOptions.IgnoreCase);
    }

    private static (ActionRiskLevel, string, string) RequireConfirmation(string category, string reason)
    {
        return (ActionRiskLevel.RequiresConfirmation, category, reason);
    }

    private static bool IsLikelyPublicPostClick(DesktopAction action, string? windowTitle)
    {
        if (action.Type is not ("click" or "ui_invoke"))
            return false;

        var title = windowTitle ?? string.Empty;
        bool inSocial = title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
                        title.Contains("Instagram", StringComparison.OrdinalIgnoreCase) ||
                        title.Contains("Reddit", StringComparison.OrdinalIgnoreCase) ||
                        title.Contains("LinkedIn", StringComparison.OrdinalIgnoreCase) ||
                        title.Contains("Facebook", StringComparison.OrdinalIgnoreCase);
        if (!inSocial) return false;

        var target = (action.TargetName ?? action.Description ?? string.Empty).Trim();
        return target.Equals("Comment", StringComparison.OrdinalIgnoreCase) ||
               target.Equals("Yorum yap", StringComparison.OrdinalIgnoreCase) ||
               target.Equals("Post", StringComparison.OrdinalIgnoreCase) ||
               target.Equals("Reply", StringComparison.OrdinalIgnoreCase) ||
               target.Equals("Yanıtla", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyFinalSendClick(DesktopAction action, string? windowTitle)
    {
        if (action.Type is not ("click" or "ui_invoke" or "hotkey"))
            return false;

        var title = windowTitle ?? string.Empty;
        bool inMailOrChat = title.Contains("Outlook", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Gmail", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Mail", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Telegram", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Teams", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Slack", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Instagram", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Reddit", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("LinkedIn", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Facebook", StringComparison.OrdinalIgnoreCase);

        if (!inMailOrChat)
            return false;

        var target = (action.TargetName ?? action.Description ?? string.Empty).Trim();
        if (target.Equals("Send", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Gönder", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Send Email", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Comment", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Yorum yap", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Post", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Reply", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("Yanıtla", StringComparison.OrdinalIgnoreCase))
            return true;

        if (action.Type == "hotkey" && action.Keys != null &&
            action.Keys.Contains("Ctrl", StringComparer.OrdinalIgnoreCase) &&
            action.Keys.Contains("Enter", StringComparer.OrdinalIgnoreCase))
            return true;

        return false;
    }
}
