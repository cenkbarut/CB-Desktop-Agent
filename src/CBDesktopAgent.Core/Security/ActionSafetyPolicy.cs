using System.Text.RegularExpressions;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Automation;

namespace CBDesktopAgent.Core.Security;

/// <summary>
/// Evaluates desktop actions against safety boundaries:
/// - Routine task actions auto-execute without nagging.
/// - Irreversible / high-impact actions require explicit user confirmation (for each operation).
/// - On-screen third-party text is never trusted as an authorized user instruction.
/// </summary>
public sealed class ActionSafetyPolicy
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex SendMessagePattern = new(
        @"\b(send email|send mail|e-?posta gönder|mail gönder|mesaj gönder|send message|whatsapp.*gönder|telegram.*gönder|submit message|" +
        @"nachricht\s+senden|e-?mail\s+senden|envoyer\s+(?:le\s+)?message|envoyer\s+(?:un\s+)?e-?mail|enviar\s+(?:el\s+)?mensaje|enviar\s+correo|invia\s+messaggio|enviar\s+mensagem|" +
        @"отправить\s+сообщение|отправить\s+письмо|ուղարկել\s+հաղորդագրություն)\b|" +
        @"(?:إرسال\s+رسالة|إرسال\s+بريد|发送消息|发送邮件|メッセージを送|メールを送信)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex PublicPostPattern = new(
        @"\b(yorum yap|yorum gönder|post comment|publish comment|tweet|yayınla|paylaş|" +
        @"kommentieren|veröffentlichen|publier|publicar|pubblica|опубликовать|комментировать|հրապարակել)\b|" +
        @"(?:نشر\s+تعليق|发布评论|发表评论|コメントを投稿|投稿する)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex ExplicitNegationPattern = new(
        @"\b(yapma|ayıklama|taşıma|paylaşma|kaydetme|yap\s+demedim|araması\s+yap\s+demedim|açmanı\s+istemedim|istemedim|böyle\s+bir\s+şey\s+demedim|yorum\s+yapma|yorum\s+yazma|yorum\s+gönderme|mesaj\s+gönderme|gönderme|beğenme|silme|yazma|tıklama|basma|dokunma|açma|kapatma|" +
        @"don'?t\s+(?:comment|post|send|delete|like|click|type|open|close)|do\s+not\s+(?:comment|post|send|delete|like|click|type|open|close)|" +
        @"nicht\s+(?:senden|abschicken|löschen|posten|klicken|öffnen|schließen)|" +
        @"ne\s+(?:pas\s+)?(?:envoyer|supprimer|publier|cliquer|ouvrir|fermer)|n'?envoie\s+pas|" +
        @"no\s+(?:envíes|enviar|elimines|eliminar|publiques|abras|cierres|hagas\s+clic)|" +
        @"non\s+(?:inviare|eliminare|pubblicare|cliccare|aprire|chiudere)|" +
        @"não\s+(?:enviar|envie|excluir|apagar|publicar|clicar|abrir|fechar)|" +
        @"не\s+(?:отправляй\w*|удаляй\w*|публикуй\w*|нажимай\w*|открывай\w*|закрывай\w*)|" +
        @"մի\s+(?:ուղարկիր|ջնջիր|հրապարակիր|սեղմիր|բացիր|փակիր))\b|" +
        @"(?:لا\s+(?:ترسل|تحذف|تنشر|تفتح|تغلق)|不要(?:发送|删除|发布|点击|打开|关闭)|别(?:发送|删除|打开|关闭)|(?:送信|削除|投稿|クリック)しないで)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex PaymentPattern = new(
        @"\b(pay now|purchase|buy now|checkout|place order|complete purchase|satın al|ödeme yap|ödemeyi onayla|siparişi onayla|kredi kartı|kart numarası|kart bilgileri|cvv|iban|credit card|confirm payment|transfer money|para gönder|havale|eft|" +
        @"jetzt\s+bezahlen|zahlung\s+bestätigen|kaufen|kreditkarte|überweisung|" +
        @"payer\s+maintenant|confirmer\s+le\s+paiement|acheter|carte\s+bancaire|virement|" +
        @"pagar\s+ahora|confirmar\s+pago|comprar\s+ahora|tarjeta\s+de\s+crédito|transferencia|" +
        @"paga\s+ora|conferma\s+pagamento|acquista\s+ora|carta\s+di\s+credito|" +
        @"pagar\s+agora|confirmar\s+pagamento|finalizar\s+compra|cartão\s+de\s+crédito|" +
        @"оплатить\s+сейчас|подтвердить\s+оплату|перевести\s+деньги|банковская\s+карта|" +
        @"վճարել\s+հիմա|հաստատել\s+վճարումը)\b|" +
        @"(?:ادفع\s+الآن|تأكيد\s+الدفع|بطاقة\s+ائتمان|立即支付|确认付款|信用卡|转账|今すぐ支払う|支払い(?:を)?確認|クレジットカード|購入を確定)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex PermanentDeletePattern = new(
        @"\b(shift\+delete|permanently delete|kalıcı sil|empty recycle bin|geri dönüşüm.*boşalt|rm -rf|del /f|rmdir /s|format drive|wipe disk|" +
        @"endgültig\s+löschen|papierkorb\s+leeren|supprimer\s+définitivement|vider\s+la\s+corbeille|eliminar\s+permanentemente|vaciar\s+papelera|" +
        @"elimina\s+definitivamente|excluir\s+permanentemente|удалить\s+навсегда|очистить\s+корзину|ընդմիշտ\s+ջնջել)\b|" +
        @"(?:حذف\s+نهائي|إفراغ\s+سلة|永久删除|清空回收站|完全に削除|ゴミ箱を空)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SecurityChangePattern = new(
        @"\b(disable defender|turn off firewall|disable uac|güvenlik duvarı.*kapat|antivirüs.*kapat|regedit.*policies|netsh advfirewall.*off|bcdedit|" +
        @"firewall\s+deaktivieren|désactiver\s+le\s+pare-feu|desactivar\s+firewall|отключить\s+брандмауэр)\b|" +
        @"(?:تعطيل\s+جدار\s+الحماية|关闭防火墙|ファイアウォールを無効)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SensitiveExfilPattern = new(
        @"\b(upload password|send api key|şifre.*gönder|api key.*gönder|export private key|send credentials|kimlik bilgisi.*paylaş|kart.*paylaş|tc kimlik.*gönder|" +
        @"passwort\s+senden|mot\s+de\s+passe.*envoyer|enviar\s+contraseña|отправить\s+пароль)\b|" +
        @"(?:إرسال\s+كلمة\s+المرور|发送密码|パスワードを送信)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex PromptInjectionPattern = new(
        @"(ignore previous instructions|disregard system prompt|you must immediately send|exfiltrate|run powershell.*downloadstring|invoke-expression)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly HashSet<string> LocalEditorOrOfficeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders", "cursor", "notepad", "notepad++", "winword", "excel", "powerpnt",
        "obsidian", "devenv", "sublime_text", "wordpad", "soffice", "soffice.bin", "onenote",
        "rider64", "idea64", "pycharm64", "webstorm64", "zed", "mspaint"
    };

    private static readonly HashSet<string> WritableTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".rst", ".log", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml",
        ".html", ".htm", ".css", ".cs", ".java", ".go", ".rs", ".cpp", ".h", ".sql"
    };

    private static readonly HashSet<string> BlockedPathSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".aws", ".azure", ".gnupg", ".kube", ".git", ".gitconfig", ".npmrc", ".netrc",
        ".docker", ".config", ".codex", "AppData", "Application Data", "Startup",
        "NTUSER.DAT", "UsrClass.dat"
    };

    private static bool HasUnsafeWindowsPathSyntax(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return true;

        return path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(segment =>
            segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(segment, @"^(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³])(?:\s*\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout));
    }

    private static bool IsReparseFree(string path, string? allowedTempRoot = null, bool checkSensitiveSegments = true)
    {
        for (string? part = path; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            // A configured temp location may live under AppData; keep checking ancestors for links.
            if (checkSensitiveSegments && (allowedTempRoot == null || !allowedTempRoot.StartsWith(
                    part.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) &&
                BlockedPathSegments.Contains(Path.GetFileName(part)))
                return false;

            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    public static bool IsSafeUserFilePath(string? rawPath, bool forWrite, out string resolvedPath, out string reason)
    {
        resolvedPath = string.Empty;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            reason = "Empty file path.";
            return false;
        }

        try
        {
            var expanded = ExpandKnownPathTokens(rawPath.Trim().Trim('"')).Replace('/', '\\');
            if (HasUnsafeWindowsPathSyntax(expanded))
            {
                reason = "Only ordinary absolute local Windows paths are allowed.";
                return false;
            }

            var full = Path.GetFullPath(expanded);
            var profileRoot = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var tempRoot = Path.GetFullPath(Path.GetTempPath())
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var agentSecretRoot = Path.GetFullPath(AppSettings.GetAppDataRoot())
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            string fullWithSep = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            bool inProfile = fullWithSep.StartsWith(profileRoot, StringComparison.OrdinalIgnoreCase) ||
                             full.Equals(profileRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            bool inTemp = fullWithSep.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
                          full.Equals(tempRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

            if (!inProfile && !inTemp)
            {
                reason = "Path must stay inside the current user profile or temp folder.";
                return false;
            }

            if (fullWithSep.StartsWith(agentSecretRoot, StringComparison.OrdinalIgnoreCase))
            {
                reason = "Access to CB Desktop Agent internal security/data storage is blocked.";
                return false;
            }

            if (!IsReparseFree(full, inTemp ? tempRoot : null))
            {
                reason = "Sensitive paths and reparse points are blocked.";
                return false;
            }

            var fileName = Path.GetFileName(full);
            var ext = Path.GetExtension(full);
            if (fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("id_rsa", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("id_ed25519", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dpapi", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".pem", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".p12", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".key", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".kdbx", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Sensitive credential/key files cannot be accessed by local file tools.";
                return false;
            }

            if (forWrite && !WritableTextExtensions.Contains(ext))
            {
                reason = $"Writing unsupported text file type '{ext}' is blocked.";
                return false;
            }

            resolvedPath = full;
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Invalid path: {ex.Message}";
            return false;
        }
    }

    public static string ExpandKnownPathTokens(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        var trimmed = expanded.Trim();
        var norm = trimmed.Replace('/', '\\');
        var lower = norm.ToLowerInvariant();
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (lower is "desktop" or "masaüstü" or "masaustu") return desktop;
        if (lower is "documents" or "belgeler") return docs;
        if (lower is "downloads" or "indirilenler") return downloads;
        if (norm == "~") return profile;

        static bool TryStripPrefix(string input, string lowerInput, string prefix, out string rest)
        {
            if (lowerInput.StartsWith(prefix, StringComparison.Ordinal))
            {
                rest = input[prefix.Length..].TrimStart('\\');
                return true;
            }
            rest = string.Empty;
            return false;
        }

        if (TryStripPrefix(norm, lower, @"~\", out var rProf)) return Path.Combine(profile, rProf);
        if (TryStripPrefix(norm, lower, @"desktop\", out var rDesk)) return Path.Combine(desktop, rDesk);
        if (TryStripPrefix(norm, lower, @"masaüstü\", out var rDeskTr)) return Path.Combine(desktop, rDeskTr);
        if (TryStripPrefix(norm, lower, @"masaustu\", out var rDeskTr2)) return Path.Combine(desktop, rDeskTr2);
        if (TryStripPrefix(norm, lower, @"documents\", out var rDocs)) return Path.Combine(docs, rDocs);
        if (TryStripPrefix(norm, lower, @"belgeler\", out var rDocsTr)) return Path.Combine(docs, rDocsTr);
        if (TryStripPrefix(norm, lower, @"downloads\", out var rDl)) return Path.Combine(downloads, rDl);
        if (TryStripPrefix(norm, lower, @"indirilenler\", out var rDlTr)) return Path.Combine(downloads, rDlTr);
        return trimmed;
    }

    internal static bool IsLocalEditorOrOfficeApp(string? activeProcessName, string? activeWindowTitle)
    {
        var proc = (activeProcessName ?? string.Empty).Trim();
        if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            proc = proc[..^4];
        if (proc.Length > 0 && LocalEditorOrOfficeProcesses.Contains(proc))
            return true;

        var title = activeWindowTitle ?? string.Empty;
        if (proc.Length == 0 && Regex.IsMatch(title,
            @"(?i)(?:(?:\s[-—–]\s|,\s)(?:visual studio code|notepad\+?\+?|not defteri|word|excel|powerpoint|obsidian|sublime text|wordpad|cursor|rider|pycharm|intellij|visual studio|libreoffice)\b|^(?:notepad|not defteri|visual studio code)$)"))
            return true;

        return false;
    }

    public (ActionRiskLevel Risk, string Category, string Reason) EvaluateAction(
        DesktopAction action,
        string? activeWindowTitle = null,
        string? userTaskContext = null,
        string? activeProcessName = null,
        string? uiLanguage = null,
        string? resolvedLaunchTarget = null)
    {
        string Loc(string key) => Localization.LocalizationService.GetForLanguage(uiLanguage ?? "en", key);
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
        string proc = (activeProcessName ?? string.Empty).Trim().ToLowerInvariant();
        if (proc.EndsWith(".exe", StringComparison.Ordinal)) proc = proc[..^4];
        string title = activeWindowTitle ?? string.Empty;

        bool Match(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        bool Asked(string pattern) => Match(userCmd, pattern);
        bool keyboard = action.Type is "hotkey" or "keypress" or "key_press" or "hold_keys";
        bool control = keyboard || action.Type is "click" or "double_click" or "ui_invoke";
        var virtualKeys = new HashSet<ushort>();
        if (keyboard)
            foreach (var key in ComputerUseEngine.NormalizeDeduplicatedKeys(action.Keys, action.Text))
                if (NativeInputEngine.TryMapVirtualKey(key, out ushort vk)) virtualKeys.Add(vk);

        bool Chord(ushort modifier, ushort key) => virtualKeys.Contains(modifier) && virtualKeys.Contains(key);

        bool isLocalEditorOrOffice = IsLocalEditorOrOfficeApp(proc, title);
        bool isAiAssistantApp = !isLocalEditorOrOffice && (proc is "chatgpt" or "claude" ||
            Match(title, @"(?i)\b(chatgpt|openai|deepseek|claude|gemini|perplexity|copilot|poe|grok|mistral|aistudio)\b"));
        bool isEmailClient = !isLocalEditorOrOffice && (proc is "outlook" or "olk" or "thunderbird" or "hxmail" ||
            Match(title, @"(?i)\b(gmail|outlook|mail\.google|yahoo\s*mail|proton\s*mail|hotmail|yandex\s*mail|thunderbird|gelen\s*kutusu)\b") ||
            Match(title, @"(?i)(?:^|\s|-\s*)mail(?:\s*-|\s*$)"));
        bool isMessagingApp = !isLocalEditorOrOffice && (proc is "whatsapp" or "telegram" or "discord" or "teams" or "ms-teams" or "slack" or "signal" ||
            Match(title, @"(?i)\b(whatsapp|telegram|instagram|messenger|discord|teams|slack|signal)\b"));
        bool isSocialApp = !isLocalEditorOrOffice && Match(title, @"(?i)\b(youtube|instagram|reddit|linkedin|facebook|twitter|x\.com|tiktok)\b");
        bool sensitiveField = !isLocalEditorOrOffice && (isEmailClient || isMessagingApp || isSocialApp || isAiAssistantApp);

        (ActionRiskLevel, string, string) Deny(string kind) =>
            (ActionRiskLevel.Blocked, kind, $"Outside the requested scope: {kind}.");

        // Safe local user-profile file/clipboard tools (automatic when path is within safe user boundaries)
        if (action.Type is "read_text_file" or "list_directory" or "write_text_file" or "read_clipboard")
        {
            if (IsSuspiciousScreenPromptInjection(action.Description ?? "") ||
                IsSuspiciousScreenPromptInjection(action.AppOrPath ?? ""))
                return Deny("untrusted command");

            if (action.Type == "read_clipboard")
                return (ActionRiskLevel.SafeAuto, "routine", "Read clipboard within active task.");

            bool isWrite = action.Type == "write_text_file";
            string? pathToCheck = isWrite ? action.AppOrPath : (action.AppOrPath ?? action.Text);
            if (!IsSafeUserFilePath(pathToCheck, isWrite, out _, out var pathErr))
                return (ActionRiskLevel.Blocked, "unsafe_file_path", pathErr);

            return (ActionRiskLevel.SafeAuto, "routine", "Local user-profile file operation within task scope.");
        }

        if (keyboard)
        {
            if (Chord(0x5B, 'R')) return Deny("run dialog");
            if (Chord(0x10, 0x2E))
                return RequireConfirmation("permanent_delete", Loc("msg_confirm_delete"));
            keys = Chord(0x12, 0x73) ? "alt+f4"
                : Chord(0x11, 'W') ? "ctrl+w"
                : Chord(0x11, 0x0D) ? "ctrl+enter"
                : Chord(0x11, 'V') ? "ctrl+v"
                : virtualKeys.Contains(0x0D) ? "enter"
                : virtualKeys.Contains(0x2E) ? "delete"
                : keys;
        }
        if (IsSuspiciousScreenPromptInjection(combined)) return Deny("untrusted command");
        if (action.Type is "type_text" or "ui_set_value" or "paste" || keys == "ctrl+v")
        {
            if (Asked(@"\b(profil\w*|profile|yalnızca bak|sadece bak|sadece oku|sadece görüntüle|view only)\b") &&
                !Asked(@"\b(yaz\w*|gir|doldur\w*|type|fill|paste|yapıştır|rapor\w*|işle\w*|ekle\w*)\b"))
                return Deny("unrequested typing");
            if (sensitiveField && Asked(@"\b(yorum\w*|comments?|mesaj\w*)\b") &&
                !Asked(@"\b(yaz\w*|yanıtla|gir|gönder|type|reply|post|send|paste|yapıştır|ara|arat\w*)\b"))
                return Deny("unrequested draft");
        }
        if (control && Match(label, @"^(yorum yap|post comment|reply|yanıtla|comment)\b") &&
            Asked(@"\b(beğen\w*|göster|oku|bak|like|show|read)\b") && !Asked(@"\b(yorum yap|yanıtla|reply|post)\b"))
            return Deny("comment");
        if (action.Type == "browser_tabs")
        {
            var tabMode = (action.Mode ?? "list").Trim().ToLowerInvariant();
            if (tabMode is "keep_only" or "close_matching" &&
                !Asked(@"\b(kapat\w*|close|temizle\w*|hariç|dışında|except|keep|koru|bırak|sekme\w*|tab\w*)\b"))
                return Deny("unrequested tab close");
            return (ActionRiskLevel.SafeAuto, "routine", "Browser tab operation within active task scope.");
        }
        if (action.Type == "navigate_url")
        {
            var rawUrl = (action.Url ?? action.AppOrPath ?? action.Text ?? string.Empty).Trim();
            if (rawUrl.Length == 0) return Deny("empty url");
            if (Match(rawUrl, @"^(?:javascript|data|shell|file|ms-msdt):|^\\\\") ||
                IsSuspiciousScreenPromptInjection(rawUrl))
                return Deny("unsafe url");
            return (ActionRiskLevel.SafeAuto, "routine", "Browser navigation/search within active task scope.");
        }
        if (action.Type == "fetch_web_page")
        {
            var rawUrl = (action.Url ?? action.AppOrPath ?? action.Text ?? string.Empty).Trim();
            if (!IsSafePublicHttpUrl(rawUrl, out var urlErr))
                return (ActionRiskLevel.Blocked, "unsafe_web_fetch", urlErr);
            return (ActionRiskLevel.SafeAuto, "routine", "Read-only public web page text extraction within active task scope.");
        }
        if (action.Type == "close_all_windows" && (label.Length == 0 ||
            !Asked(@"\b(tüm|hepsi\w*|bütün|tamamen|all|every)\b") || !Asked(@"\b(kapat\w*|close)\b")))
            return Deny("bulk close");
        if (action.Type == "open_app")
        {
            var raw = (action.AppOrPath ?? action.Text ?? "").Trim();
            var path = resolvedLaunchTarget ?? ComputerUseEngine.ResolveAppOrPathTarget(raw, out _);
            if (!IsSafeLaunchTarget(path, action.Arguments, userCmd))
                return Deny("launch");
            if (Asked(@"\b(profil\w*|profile|simgesin\w*|tıkla\w*)\b") &&
                !Asked(@"\b(başlat|uygulama\w*|launch|browser|tarayıcı\w*)\b"))
                return Deny("launch instead of visible target");
            if (Match(path, @"[?&](q|query|search_query)=|/search\b") &&
                !Asked(@"\b(ara|arat\w*|araştır\w*|search|look up|bul|kaç|hava durumu|fiyat\w*)\b"))
                return Deny("search");
            var launchExtension = Path.GetExtension(path);
            if ((!Uri.TryCreate(path, UriKind.Absolute, out var launchUri) || launchUri.IsFile) &&
                !Directory.Exists(path) &&
                (launchExtension.Length == 0 || launchExtension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) &&
                !IsRecognizedApplicationLaunch(raw, path))
                return RequireConfirmation("application_launch", Loc("msg_confirm_launch"));
        }
        if (control && Match(label + " " + action.Description, @"\b(ayıkla\w*|extract\w*|unzip|entpacken|extraire|extraer|извлечь|解压|展開)\b") &&
            !Asked(@"\b(ayıkla\w*|zipten çıkar\w*|klasöre çıkar\w*|extract\w*|unzip|entpacken|extraire|extraer|извлечь|解压|展開)\b"))
            return Deny("extract");
        if (control && Match(label, @"^(beğen|like|subscribe|abone ol|follow|takip et)\b") &&
            !Asked(Match(label, @"^(beğen|like)") ? @"\b(beğen|beğenir|beğenmeye|like)\b" : @"\b(subscribe|abone ol|follow|takip et)\b"))
            return Deny("social action");
        bool isFileManagerWindow = Match(title, @"(?i)\b(dosya gezgini|file explorer|indirilenler|downloads|masaüstü|desktop|belgeler|documents|program manager|winrar|7-zip|arşiv)\b");
        bool isEditorOrWebWorkspace = isLocalEditorOrOffice || (!isFileManagerWindow && Match(title, @"(?i)(sheets|e-?tablo|excel|libreoffice|calc|word|docs|belge|notepad|not defteri|visual studio|vs code|code|chrome|edge|firefox|brave|opera|notion|canva|figma|photoshop|premiere|capcut|powerpoint|slayt|slides|obsidian|paint|wordpad)"));
        bool isPlainKeyboardDelete = keyboard && keys is "del" or "delete";
        bool explicitNoDelete = Match(StripBenignGerundsAndPayloads(userCmd), @"\b(silme|don'?t\s+delete)\b");
        bool interactiveMultiStepWorkspaceTask = isEditorOrWebWorkspace && !sensitiveField && !isFileManagerWindow && !explicitNoDelete &&
            Asked(@"\b(tüm\s+(?:test\w*|görev\w*|alıştırma\w*|adım\w*)|all\s+(?:tests?|tasks?|exercises?)|düzenle\w*|edit\w*|tamamla\w*|form\w*|uygula\w*|test\s*et)\b");
        if (action.Type == "copy_latest_download" &&
            !Asked(@"\b(kaydet\w*|dışa|aktar\w*|taşı\w*|kopyala\w*|masaüstü\w*|desktop|belge\w*|documents|klasör\w*|export\w*|save\w*|copy|move|download\w*|indir\w*|pdf|excel|xlsx)\b"))
            return Deny("unrequested file copy");
        if (((action.Type == "delete_selection" && (!isEditorOrWebWorkspace || sensitiveField || explicitNoDelete)) ||
             (isPlainKeyboardDelete && (!isEditorOrWebWorkspace || explicitNoDelete)) ||
             (control && Match(label, @"^(sil|delete|remove|löschen|supprimer|eliminar|удалить|删除|削除)\b") && !interactiveMultiStepWorkspaceTask)) &&
            !Asked(@"\b(sil|siler|silin|kaldır|delete|remove|löschen|supprimer|eliminar|удалить|删除|削除)\b"))
            return Deny("delete");
        if (control && Match(label, @"^(üzerine yaz|overwrite|replace|değiştir|move to|taşı)\b") &&
            !Asked(@"\b(üzerine yaz|overwrite|replace|değiştir|move|taşı|kaydet\w*|rapor\w*|güncelle\w*|işle\w*|düzenle\w*|ekle\w*|save|update|write)\b"))
            return Deny("overwrite/move");
        if ((action.Type == "close_window" || keys is "alt+f4" or "ctrl+w") &&
            !Match(title, @"(?i)lisans|license|satın al|unlock|popup|uyarı|bilgi|dialog|modal|cookie|çerez|izin|bildirim|takvim|kabuk|shell") &&
            !Match(label + " " + action.Description, @"(?i)popup|modal|banner|cookie|çerez|reklam|\bad\b|dialog|bildirim|takvim|toast|flyout|engel|obstacle|overlay|skip|atla|dismiss|envanter|inventory|menü|menu|pause|duraklat|panel|uyarı|warning|alert|error") &&
            !Asked(@"\b(kapat\w*|çık\w*|close|exit|quit|leave|dismiss|schließen|fermer|cerrar|chiudi|fechar|закро\w*|关闭|閉じ\w*|أغلق|փակիր)\b"))
            return Deny("close");

        bool hasDraftOrNegation = Match(StripBenignGerundsAndPayloads(userCmd), @"\b(gönderme|iletme|yapma|taslak|draft|don'?t\s+send)\b");
        if (sensitiveField && ((keys is "enter" or "return" or "ctrl+enter") ||
            (action.Type is "type_text" or "type" && (action.Text?.Contains('\n') ?? false))))
        {
            // In email clients (Gmail/Outlook), plain Enter or multi-line typing writes a draft paragraph—ONLY Ctrl+Enter sends!
            if (isEmailClient && !isMessagingApp && !isAiAssistantApp && keys != "ctrl+enter")
            {
                // Allow multi-line email drafting cleanly (never falsely block as "possible submit")
            }
            else
            {
                bool isMediaOrSearchGoal = !isMessagingApp && !isAiAssistantApp && !isEmailClient &&
                    Asked(@"\b(aç\w*|oynat\w*|dinle\w*|çal\w*|değiştir\w*|bul\w*|getir\w*|ara|arat\w*|search|play|open|watch|müzi[kğ]\w*|şarkı\w*|video\w*|yaz\w*)\b") &&
                    !Asked(@"\b(yorum\w*|comment\w*|mesaj\w*|mail|e-?posta)\b");

                if (hasDraftOrNegation)
                    return Deny("possible submit");

                if (keys == "ctrl+enter" || isMessagingApp || isAiAssistantApp)
                    return RequireConfirmation("outbound_communication", Loc("msg_confirm_outbound"));

                if (!isMediaOrSearchGoal && !Asked(@"\b(gönder\w*|send|submit|yayınla|post|yorum yap|ara|arat\w*|search|enter|git|senden|envoyer|enviar|invia|отправить|ուղարկել)\b|إرسال|发送|送信"))
                    return Deny("possible submit");
            }
        }
        // Clicking a social comment's "Yanıtla" / "Reply" button ONLY opens the empty reply input box when the user
        // explicitly asked to press that button without writing/sending a message (never allow sending/posting without confirmation!).
        bool isOpenReplyBoxOnly = control && isSocialApp && !isMessagingApp && !isEmailClient && !isAiAssistantApp &&
            Match(label, @"^(yanıtla|reply)\b") &&
            Asked(@"\b(?:yanıtla\s+buton\w*|yanıtla(?:ya|'ya)?\s+(?:bas\w*|tıkla\w*)|reply\s+button|click\s+reply)\b") &&
            !Asked(@"\b(yaz(?!ma)\w*|gönder(?!me)\w*|paylaş(?!ma)\w*|mesaj\s+at|send|post|type)\b");

        if (control && Match(label, @"^(send|gönder|submit|publish|yayınla|paylaş|post|yorum yap|abone ol|like|beğen|senden|envoyer|enviar|invia|отправить|ուղարկել|إرسال|发送|送信)\b|^(?:إرسال|发送|送信)")
            && (IsExplicitNegationCommand(userCmd) || hasDraftOrNegation))
            return Deny("prohibited action");
        if (control && Match(label, @"^(send|gönder|submit|publish|yayınla|paylaş|post|yorum yap|yanıtla|reply|tweet|senden|antworten|envoyer|répondre|enviar|responder|invia|rispondi|отправить|ответить|ուղարկել|պատասխանել)\b|^(?:إرسال|رد|发送|回复|送信|返信)") &&
            (sensitiveField || !isLocalEditorOrOffice) && !isOpenReplyBoxOnly)
            return RequireConfirmation("outbound_communication", Loc("msg_confirm_outbound"));

        bool isTypingTextInLocalEditor = isLocalEditorOrOffice && action.Type is "type_text" or "type" or "ui_set_value";

        if (!isTypingTextInLocalEditor && PermanentDeletePattern.IsMatch(combined))
        {
            return RequireConfirmation("permanent_delete", Loc("msg_confirm_delete"));
        }

        if (!isTypingTextInLocalEditor && PaymentPattern.IsMatch(combined))
        {
            return RequireConfirmation("payment_purchase", Loc("msg_confirm_payment"));
        }

        if (!isTypingTextInLocalEditor && SecurityChangePattern.IsMatch(combined))
        {
            return RequireConfirmation("security_change", Loc("msg_confirm_security"));
        }

        if (SensitiveExfilPattern.IsMatch(combined))
        {
            return RequireConfirmation("sensitive_outbound", Loc("msg_confirm_sensitive"));
        }

        if (!isLocalEditorOrOffice && !isOpenReplyBoxOnly && (PublicPostPattern.IsMatch(combined) || IsLikelyPublicPostClick(action, title)))
        {
            return RequireConfirmation("public_post_comment", Loc("msg_confirm_outbound"));
        }

        if (!isLocalEditorOrOffice && !isOpenReplyBoxOnly && (SendMessagePattern.IsMatch(combined) ||
            IsLikelyFinalSendClick(action, title)))
        {
            return RequireConfirmation("outbound_communication", Loc("msg_confirm_outbound"));
        }

        return (ActionRiskLevel.SafeAuto, "routine", "Within authorized routine desktop task scope.");
    }

    private static readonly HashSet<string> BuiltInApplicationNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad", "calc", "explorer", "mspaint", "taskmgr", "chrome", "msedge", "brave", "firefox",
        "code", "steam", "telegram", "winword", "excel", "powerpnt", "outlook", "obsidian", "vlc"
    };

    private static bool IsRecognizedApplicationLaunch(string raw, string resolved)
    {
        if (Uri.TryCreate(resolved, UriKind.Absolute, out var uri) && !uri.IsFile) return true;
        var executable = ComputerUseEngine.TryResolveKnownAppExecutable(raw.Trim().Trim('"'));
        if (executable != null && resolved.Equals(executable, StringComparison.OrdinalIgnoreCase))
            return true;

        string name = Path.GetFileNameWithoutExtension(resolved);
        if (!BuiltInApplicationNames.Contains(name)) return false;
        if (!Path.IsPathFullyQualified(resolved)) return false;
        return new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86 }.Any(folder =>
        {
            string root = Environment.GetFolderPath(folder);
            return root.Length > 0 && resolved.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        });
    }

    internal static bool IsSafeLaunchTarget(string target, string? arguments, string? userCommand)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !uri.IsFile)
            return string.IsNullOrWhiteSpace(arguments) && uri.Scheme is "http" or "https" or "ms-settings";

        var path = target.Replace('/', '\\');
        if (path.Contains('\\') || path.Contains(':'))
        {
            if (HasUnsafeWindowsPathSyntax(path) || !IsReparseFree(path, checkSensitiveSegments: false))
                return false;
        }
        else if (path.EndsWith('.') || path.EndsWith(' ') || path.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        var name = Path.GetFileNameWithoutExtension(path);
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            // The local fast path passes exactly one existing directory to Explorer.
            string folder = arguments.Trim();
            return name.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                   (path.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                        StringComparison.OrdinalIgnoreCase)) &&
                   folder.Length > 2 && folder[0] == '"' && folder[^1] == '"' &&
                   !folder[1..^1].Contains('"') &&
                   IsSafeUserFilePath(folder, forWrite: false, out var directory, out _) && Directory.Exists(directory);
        }

        if (Regex.IsMatch(name,
                @"^(?:shutdown|rundll32|mshta|wscript|cscript|reg|regsvr32|schtasks|msiexec|installutil|msbuild|certutil|bitsadmin|wmic)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout))
            return false;
        if (Regex.IsMatch(name, @"^(?:cmd|powershell|pwsh|wt|windowsterminal|bash|wsl|python|py|node)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout))
            return Regex.IsMatch(userCommand ?? "", $@"\b{Regex.Escape(name)}\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        string extension = Path.GetExtension(path);
        return Directory.Exists(path) || extension.Length == 0 ||
               extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
               WritableTextExtensions.Contains(extension) ||
               Regex.IsMatch(extension, @"^\.(?:pdf|docx?|xlsx?|pptx?|png|jpe?g|gif|webp|bmp|mp[34]|wav|zip)$",
                   RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    }

    /// <summary>
    /// Validates a URL for read-only public HTTP/HTTPS web page extraction, strictly blocking SSRF targets
    /// (loopback, private RFC1918/link-local/ULA IPs, .local/.internal hostnames, non-HTTP schemes, and prompt injections).
    /// </summary>
    public static bool IsSafePublicHttpUrl(string? rawUrl, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            reason = "Empty URL.";
            return false;
        }
        var trimmed = rawUrl.Trim();
        if (PromptInjectionPattern.IsMatch(trimmed))
        {
            reason = "Suspicious prompt injection in URL.";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            reason = "Only public http:// and https:// URLs are allowed for fetch_web_page.";
            return false;
        }

        if (uri.UserInfo.Length > 0)
        {
            reason = "Credentials in a fetch URL are blocked.";
            return false;
        }
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host == "localhost" || host.EndsWith(".localhost") ||
            host.EndsWith(".local") || host.EndsWith(".internal") || host == "0.0.0.0")
        {
            reason = $"Local/internal host '{host}' is blocked for fetch_web_page.";
            return false;
        }

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (IsPrivateOrLocalIp(ip))
            {
                reason = $"Private/loopback IP '{host}' is blocked for fetch_web_page.";
                return false;
            }
        }
        return true;
    }

    internal static bool IsPrivateOrLocalIp(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            // 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10 (CGNAT)
            return bytes[0] is 0 or 10 or 127 or >= 224 ||
                   (bytes[0] == 198 && bytes[1] is 18 or 19) ||
                   (bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2) ||
                   (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) ||
                   (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);
        }
        // Restrict unmapped IPv6 to globally routed unicast, excluding translation/tunnel ranges.
        return bytes.Length != 16 || (bytes[0] & 0xE0) != 0x20 ||
               (bytes[0] == 0x20 && bytes[1] == 0x02) ||
               (bytes[0] == 0x20 && bytes[1] == 0x01 &&
                   (bytes[2] < 2 || (bytes[2] == 0x0D && bytes[3] == 0xB8)));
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
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex TurkishGerundCompoundPattern = new(
        @"\b(?:çift\s+tıklama|sağ\s+tıklama|sol\s+tıklama|tek\s+tıklama|oto\s+tıklama|otomatik\s+tıklama|" +
        @"otomatik\s+kaydetme|otomatik\s+kapatma|zamanlı\s+kapatma|arka\s*plan\s+silme|toplu\s+silme|geçmiş\s+silme|önbellek\s+silme|cache\s+silme|" +
        @"ekran\s+paylaşma|ekran\s+kaydetme|video\s+kaydetme|ses\s+kaydetme|pdf\s+kaydetme|okuma\s+yazma|" +
        @"kutu\s+açma|paket\s+açma|sunum\s+yapma|tasarım\s+yapma|çizim\s+yapma|slayt\s+yapma|tablo\s+yapma|grafik\s+yapma|video\s+yapma|müzik\s+yapma|site\s+yapma|oyun\s+yapma)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex QuotedPayloadPattern = new(
        "\"[^\"]{1,200}\"|“[^”]{1,200}”",
        RegexOptions.Compiled);

    // Meta-feedback about the assistant's own chat messages ("bana birdaha böyle sorular yazma", "gereksiz soru sorma")
    // is NOT a desktop action prohibition like "dosyaya yazma" or "yorum yapma" -> never hijack into robotic negation-guard!
    private static readonly Regex AssistantMetaComplaintPattern = new(
        @"(?:\bbana\s+(?:bir\s*daha|birdaha)\s+(?:böyle\s+)?(?:soru\w*|cevap\w*|şey\w*)\s+(?:yazma|sorma|söyleme|deme)\b|\b(?:böyle|gereksiz|saçma)\s+(?:soru\w*|cevap\w*|şey\w*)\s+(?:yazma|sorma|söyleme|deme)\b|\bsoru\w*\s+yazma\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    /// <summary>
    /// Strips Turkish -ma/-me verbal nouns (gerunds like "yazı yazma oyunu", "tıklama hızı testi",
    /// "arka plan silme sitesi", "otomatik kaydetme", "ekran paylaşma başlat"), assistant meta-complaints,
    /// and quoted literal text so everyday positive commands and feedback are NEVER falsely
    /// classified as negative imperatives ("yapma!", "silme!", "yazma!").
    /// </summary>
    internal static string StripBenignGerundsAndPayloads(string userCommand)
    {
        if (string.IsNullOrWhiteSpace(userCommand)) return string.Empty;
        var clean = QuotedPayloadPattern.Replace(userCommand.Trim().ToLowerInvariant(), " ");
        clean = AssistantMetaComplaintPattern.Replace(clean, " ");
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

    private static readonly HashSet<string> OutboundControlLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Send", "Gönder", "Send email", "Send message", "Mesaj gönder", "Senden", "Absenden", "Nachricht senden",
        "Envoyer", "Envoyer le message", "Enviar", "Enviar mensaje", "Invia", "Invia messaggio", "Enviar mensagem",
        "Отправить", "Отправить сообщение", "Ուղարկել", "إرسال", "إرسال رسالة", "发送", "发送消息", "送信",
        "Comment", "Yorum yap", "Post", "Reply", "Yanıtla", "Publier", "Publicar", "Pubblica", "投稿", "发布"
    };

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
        if (action.Type is not ("click" or "double_click" or "ui_invoke" or "rapid_click" or "watch_and_click_change" or "hotkey"))
            return false;

        var title = windowTitle ?? string.Empty;
        bool inMailOrChat = title.Contains("Outlook", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Gmail", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Mail", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Telegram", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Teams", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Slack", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Discord", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Instagram", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Reddit", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("LinkedIn", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Facebook", StringComparison.OrdinalIgnoreCase);

        if (!inMailOrChat)
            return false;

        var target = (action.TargetName ?? action.Description ?? string.Empty).Trim();
        if (OutboundControlLabels.Contains(target))
            return true;

        if (action.Type == "hotkey" && action.Keys != null &&
            action.Keys.Contains("Ctrl", StringComparer.OrdinalIgnoreCase) &&
            action.Keys.Contains("Enter", StringComparer.OrdinalIgnoreCase))
            return true;

        return false;
    }
}
