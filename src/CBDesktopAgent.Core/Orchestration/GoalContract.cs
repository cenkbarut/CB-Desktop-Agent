using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Orchestration;

public sealed class GoalRequirementItem
{
    public string Key { get; init; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record EvidenceVerificationResult(
    bool Passed,
    string? DefectCode,
    string? CorrectionHint,
    string? VerifiedArtifactPath = null);

public sealed record AutonomousContinuationDecision(
    bool ShouldContinue,
    string Reason,
    string? GuidancePrompt);

/// <summary>
/// Dynamic, domain-agnostic GoalContract manager that tracks multi-part user deliverables,
/// updates ONLY modified requirements on follow-up/steering commands while preserving untouched ones,
/// and performs $0 evidence-backed completion verification (file existence + format/header/content integrity,
/// visible error detection, and requirement completeness).
/// </summary>
public sealed class GoalContract
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(150);

    public string OriginalGoal { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; private set; } = DateTimeOffset.UtcNow;
    public string? ExpectedFileExtension { get; private set; } // e.g. ".pdf", ".xlsx", ".csv", ".md", ".html"
    public string? TargetDirectoryKind { get; private set; }   // "Desktop", "Documents", "Downloads", or explicit path
    public string? ExplicitTargetPath { get; private set; }
    public bool RequiresFormulas { get; private set; }
    public bool RequiresChartOrVisual { get; private set; }
    public bool RequiresSources { get; private set; }
    public int? RequestedItemCount { get; private set; }
    public List<GoalRequirementItem> Requirements { get; } = new();

    public bool HasTrackableDeliverables =>
        Requirements.Count > 0 ||
        !string.IsNullOrEmpty(ExpectedFileExtension) ||
        !string.IsNullOrEmpty(TargetDirectoryKind) ||
        RequiresFormulas || RequiresChartOrVisual || RequiresSources || RequestedItemCount.HasValue;

    public static GoalContract ExtractFromGoal(string? goal, DateTimeOffset? createdAtUtc = null)
    {
        var contract = new GoalContract
        {
            OriginalGoal = (goal ?? string.Empty).Trim(),
            CreatedAtUtc = createdAtUtc ?? DateTimeOffset.UtcNow,
            UpdatedAtUtc = createdAtUtc ?? DateTimeOffset.UtcNow
        };
        if (string.IsNullOrWhiteSpace(goal))
            return contract;

        contract.ParseAndMergeSignals(goal, isUpdate: false);
        return contract;
    }

    /// <summary>
    /// Incrementally updates the contract from a live steering directive or follow-up command:
    /// modifies ONLY the specific requirements changed by the user and preserves all other active requirements!
    /// </summary>
    public void ApplyUpdate(string? updateText)
    {
        if (string.IsNullOrWhiteSpace(updateText)) return;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
        ParseAndMergeSignals(updateText, isUpdate: true);
    }

    public void MarkCompleted(string key)
    {
        var item = Requirements.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (item != null)
        {
            item.IsCompleted = true;
            item.UpdatedAtUtc = DateTimeOffset.UtcNow;
        }
    }

    private bool _defaultedDeliveryLocation;

    internal bool RequiresFileEvidence => !string.IsNullOrEmpty(ExplicitTargetPath) ||
        (!string.IsNullOrEmpty(TargetDirectoryKind) && !string.IsNullOrEmpty(ExpectedFileExtension));

    public string FormatPromptChecklist()
    {
        if (!HasTrackableDeliverables) return string.Empty;
        var requirements = string.Join(" | ", Requirements.Select(req =>
            $"{(req.IsCompleted ? "DONE" : "PENDING")} {req.Key} ({req.Description})"));
        var target = !string.IsNullOrEmpty(ExpectedFileExtension) || !string.IsNullOrEmpty(TargetDirectoryKind)
            ? $" | DELIVERY_TARGET Format={ExpectedFileExtension} | Location={ExplicitTargetPath ?? TargetDirectoryKind}{(_defaultedDeliveryLocation ? " (default)" : "")}"
            : string.Empty;
        return $"GOAL_CONTRACT_CHECKLIST: {requirements}{target}";
    }

    private void UpsertRequirement(string key, string description)
    {
        var existing = Requirements.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (!string.Equals(existing.Description, description, StringComparison.Ordinal))
            {
                existing.Description = description;
                existing.IsCompleted = false;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            return;
        }
        Requirements.Add(new GoalRequirementItem
        {
            Key = key,
            Description = description,
            IsCompleted = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    private void ParseAndMergeSignals(string text, bool isUpdate)
    {
        var clean = text.Trim();

        // 1. Target file format (respects explicit replacement like "Excel değil de PDF indirsen" or "save as CSV instead")
        string? detectedExt = DetectRequestedFileFormat(clean);
        if (!string.IsNullOrEmpty(detectedExt))
        {
            ExpectedFileExtension = detectedExt;
            UpsertRequirement("output_format", $"Deliver output in {detectedExt.ToUpperInvariant().TrimStart('.')} format");
        }

        // 2. Target save/export location
        var explicitPath = Regex.Match(clean, @"(?<path>[A-Za-z]:\\[^\r\n""'<>|]+?\.[A-Za-z0-9]{2,5})\b", RegexOptions.CultureInvariant, RxTimeout);
        if (explicitPath.Success)
        {
            _defaultedDeliveryLocation = false;
            ExplicitTargetPath = explicitPath.Groups["path"].Value.Trim();
            TargetDirectoryKind = Path.GetDirectoryName(ExplicitTargetPath);
            var extFromPath = Path.GetExtension(ExplicitTargetPath).ToLowerInvariant();
            if (!string.IsNullOrEmpty(extFromPath)) ExpectedFileExtension = extFromPath;
            UpsertRequirement("output_location", $"Save verified file to '{ExplicitTargetPath}'");
        }
        else if (Regex.IsMatch(clean, @"(?i)\b(masaüstü\w*|masüastü\w*|desktop)\b", RegexOptions.CultureInvariant, RxTimeout) &&
                 Regex.IsMatch(clean, @"(?i)\b(kaydet\w*|indir\w*|aktar\w*|kopyala\w*|taşı\w*|oluştur\w*|save|export|download|put|place|copy)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            _defaultedDeliveryLocation = false;
            TargetDirectoryKind = "Desktop";
            UpsertRequirement("output_location", "Save/export the final file directly to Desktop");
        }
        else if (Regex.IsMatch(clean, @"(?i)\b(belgeler\w*|documents)\b", RegexOptions.CultureInvariant, RxTimeout) &&
                 Regex.IsMatch(clean, @"(?i)\b(kaydet\w*|indir\w*|aktar\w*|save|export|download)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            _defaultedDeliveryLocation = false;
            TargetDirectoryKind = "Documents";
            UpsertRequirement("output_location", "Save/export the final file to Documents");
        }
        else if (Regex.IsMatch(clean, @"(?i)\b(indirilenler\w*|downloads)\b", RegexOptions.CultureInvariant, RxTimeout) &&
                 Regex.IsMatch(clean, @"(?i)\b(kaydet\w*|indir\w*|save|export|download)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            _defaultedDeliveryLocation = false;
            TargetDirectoryKind = "Downloads";
            UpsertRequirement("output_location", "Download/save the final file to Downloads");
        }
        else if (!isUpdate && !string.IsNullOrEmpty(ExpectedFileExtension) &&
                 Regex.IsMatch(clean, @"(?i)\b(indir\w*|kaydet\w*|dışa\s+aktar\w*|download|export|save)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            if (string.IsNullOrEmpty(TargetDirectoryKind))
            {
                _defaultedDeliveryLocation = true;
                TargetDirectoryKind = "Downloads";
            }
            UpsertRequirement("output_location", $"Save/export the final {ExpectedFileExtension} file");
        }

        // 3. Formulas / calculations
        if (Regex.IsMatch(clean, @"(?i)\b(formül\w*|hesapla\w*|stopaj|brüt|net\s+kazanç|formula\w*|calculat\w*|sum\b|average\b)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            RequiresFormulas = true;
            UpsertRequirement("formulas_and_accuracy", "Include accurate formulas/calculations with zero formula errors (#ERROR!/#REF!/#VALUE!/#NAME?)");
        }

        // 4. Chart / visual representation
        if (Regex.IsMatch(clean, @"(?i)\b(grafik\w*|chart\w*|graph\w*|plot\w*|görselleştir\w*)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            RequiresChartOrVisual = true;
            UpsertRequirement("chart_and_layout", "Include a clean, well-positioned chart that does not obscure data rows");
        }

        // 5. Sources / citations / links
        if (Regex.IsMatch(clean, @"(?i)\b(kaynak\w*|link\w*|bağlantı\w*|url\w*|source\w*|citation\w*|reference\w*)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            RequiresSources = true;
            UpsertRequirement("sources_and_links", "Include verifiable, up-to-date source links/citations that support all claims");
        }

        // 6. Explicit requested item count (numeric or Turkish/English number words like "beş farklı banka")
        int? count = ExtractRequestedCount(clean);
        if (count.HasValue)
        {
            RequestedItemCount = count.Value;
            UpsertRequirement("item_count", $"Deliver all {count.Value} requested items completely without missing rows or entries");
        }

        // 7. Data/formatting/aesthetic defect mentioned during steering (e.g. "QNB'de sıkıntı var, gözükmüyor")
        if (isUpdate && Regex.IsMatch(clean, @"(?i)\b(gözükmüyor|görünmüyor|hata\s+veriyor|error|sıkıntı|eksik|bozuk|kayıp|kayboldu|missing|broken|hidden|cut\s+off|overlap)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            UpsertRequirement("fix_reported_defect", $"Resolve reported issue completely and verify visually: {(clean.Length > 120 ? clean[..120] + "…" : clean)}");
        }
    }

    internal static string? DetectRequestedFileFormat(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Handle explicit overrides first ("Excel değil de PDF indirsen", "PDF olarak kaydet", "instead of xlsx use csv")
        var overrideMatch = Regex.Match(text,
            @"(?i)(?:değil(?:\s+de)?|yerine|instead\s+of|rather\s+than)\s+(?:bir\s+)?(?<fmt>pdf|xlsx|xls|csv|docx|html|json|md|txt)\b",
            RegexOptions.CultureInvariant, RxTimeout);
        if (overrideMatch.Success)
            return NormalizeExt(overrideMatch.Groups["fmt"].Value);

        var explicitSaveFormat = Regex.Match(text,
            @"(?i)\b(?<fmt>pdf|xlsx|csv|docx|html|json|md|txt)\b(?:\s+(?:olarak|format\w*|dosya\w*|indir\w*|kaydet\w*|aktar\w*|file|format|download|export|save))?|\.(?<dotfmt>pdf|xlsx|csv|docx|html|json|md|txt)\b",
            RegexOptions.CultureInvariant, RxTimeout);
        if (explicitSaveFormat.Success)
        {
            string raw = explicitSaveFormat.Groups["fmt"].Success
                ? explicitSaveFormat.Groups["fmt"].Value
                : explicitSaveFormat.Groups["dotfmt"].Value;
            // Ignore bare "excel" unless file saving is requested, so "Excel'i aç" doesn't lock format if user later pivots to PDF
            return NormalizeExt(raw);
        }

        if (Regex.IsMatch(text, @"(?i)\b(excel|e-?tablo|spreadsheet)\b", RegexOptions.CultureInvariant, RxTimeout) &&
            Regex.IsMatch(text, @"(?i)\b(kaydet\w*|dosya\w*|save|export|download)\b", RegexOptions.CultureInvariant, RxTimeout) &&
            !Regex.IsMatch(text, @"(?i)\bexcel\s*(?:i|'i|’i)?\s*(?:değil|boş\s*ver|bırak)\b", RegexOptions.CultureInvariant, RxTimeout))
            return ".xlsx";

        return null;
    }

    private static string NormalizeExt(string raw)
    {
        var ext = raw.Trim().TrimStart('.').ToLowerInvariant();
        if (ext == "xls") ext = "xlsx";
        return "." + ext;
    }

    private static int? ExtractRequestedCount(string text)
    {
        var numMatch = Regex.Match(text,
            @"(?i)\b([2-9]|1[0-9]|20)\s+(?:farklı\s+|tane\s+|adet\s+|different\s+)?(banka\w*|laptop\w*|bilgisayar\w*|model\w*|madde\w*|satır\w*|örnek\w*|öneri\w*|haber\w*|site\w*|ürün\w*|bank\w*|item\w*|row\w*|point\w*|option\w*|source\w*)\b",
            RegexOptions.CultureInvariant, RxTimeout);
        if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out int n))
            return n;

        var wordMatch = Regex.Match(text,
            @"(?i)\b(iki|üç|dört|beş|altı|yedi|sekiz|dokuz|on|two|three|four|five|six|seven|eight|nine|ten)\s+(?:farklı\s+|tane\s+|adet\s+|different\s+)?(banka\w*|laptop\w*|bilgisayar\w*|model\w*|madde\w*|satır\w*|örnek\w*|öneri\w*|haber\w*|site\w*|ürün\w*|bank\w*|item\w*|row\w*|point\w*|option\w*|source\w*)\b",
            RegexOptions.CultureInvariant, RxTimeout);
        if (wordMatch.Success)
        {
            return wordMatch.Groups[1].Value.ToLowerInvariant() switch
            {
                "iki" or "two" => 2,
                "üç" or "three" => 3,
                "dört" or "four" => 4,
                "beş" or "five" => 5,
                "altı" or "six" => 6,
                "yedi" or "seven" => 7,
                "sekiz" or "eight" => 8,
                "dokuz" or "nine" => 9,
                "on" or "ten" => 10,
                _ => null
            };
        }
        return null;
    }

    private static readonly Regex VisibleFormulaOrFormatErrorRegex = new(
        @"(?:#ERROR!|#REF!|#VALUE!|#NAME\?|#DIV/0!|#N/A|#NUM!|Formula\s+parse\s+error|Formül\s+ayrıştırma\s+hatası|(?<![#\w])#{4,}(?![#\w]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RxTimeout);

    /// <summary>
    /// Evidence-backed completion gate ($0 / <2ms):
    /// 1. Verifies any promised/required output file actually exists at the target location AND has valid non-empty content/headers (never trusts existence alone!).
    /// 2. Detects unresolved visible formula/formatting defects (#ERROR!, #REF!, ####, parse errors) in screen OCR/UIA or summary.
    /// </summary>
    public EvidenceVerificationResult VerifyCompletionEvidence(
        string? completionSummary,
        string? screenOcrSummary,
        string? uiaTree,
        DateTimeOffset taskStartedAtUtc,
        Func<string, string?>? directoryPathResolverOverride = null,
        IReadOnlyCollection<string>? taskWrittenPaths = null)
    {
        // 1. Check visible unresolved data/formula/truncation errors on screen or admitted in summary
        string combinedVisible = $"{screenOcrSummary}\n{uiaTree}";
        if (!string.IsNullOrWhiteSpace(combinedVisible) && VisibleFormulaOrFormatErrorRegex.IsMatch(combinedVisible))
        {
            var errMatch = VisibleFormulaOrFormatErrorRegex.Match(combinedVisible).Value;
            return new EvidenceVerificationResult(
                Passed: false,
                DefectCode: "visible_formula_or_formatting_error",
                CorrectionHint: $"EVIDENCE_VERIFICATION_GATE: Visible unresolved data/formula/overflow defect ('{errMatch}') is still present on screen. Fix all broken formulas, missing values, and column widths/formatting proactively right now before calling mark_task_complete.");
        }

        if (!string.IsNullOrWhiteSpace(completionSummary) &&
            VisibleFormulaOrFormatErrorRegex.IsMatch(completionSummary) &&
            Regex.IsMatch(completionSummary, @"(?i)\b(hâlâ|hala|henüz\s+düzeltmedim|düzeltilmedi|still|remaining|unresolved|not\s+fixed)\b", RegexOptions.CultureInvariant, RxTimeout))
        {
            return new EvidenceVerificationResult(
                Passed: false,
                DefectCode: "admitted_unfixed_data_error",
                CorrectionHint: "EVIDENCE_VERIFICATION_GATE: Your summary admits unresolved formula/cell errors remain. Fix every remaining error and verify the clean screen state before completing.");
        }

        // 2. File delivery existence + header/content integrity check (NEVER accepts unverified claim or empty/corrupted file!)
        if (!RequiresFileEvidence) return new EvidenceVerificationResult(true, null, null);

        if (_defaultedDeliveryLocation && taskWrittenPaths != null)
        {
            foreach (var path in taskWrittenPaths)
            {
                if (!string.Equals(Path.GetExtension(path), ExpectedFileExtension, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.Exists(path) && ValidateFileContentIntegrity(path).Passed)
                    return new EvidenceVerificationResult(true, null, null, path);
            }
        }

        return VerifyDeliveredFileOnDisk(taskStartedAtUtc, directoryPathResolverOverride, completionSummary);
    }

    private EvidenceVerificationResult VerifyDeliveredFileOnDisk(
        DateTimeOffset taskStartedAtUtc,
        Func<string, string?>? directoryPathResolverOverride,
        string? completionSummary)
    {
        // File timestamps may be quantized by the filesystem or the Windows clock.
        DateTime cutoffUtc = taskStartedAtUtc.UtcDateTime.AddMilliseconds(-250);

        if (!string.IsNullOrEmpty(ExplicitTargetPath))
        {
            if (!File.Exists(ExplicitTargetPath))
            {
                return new EvidenceVerificationResult(
                    false,
                    "missing_target_file",
                    $"EVIDENCE_VERIFICATION_GATE: Required file '{ExplicitTargetPath}' does not exist on disk. Actually export/save the file to '{ExplicitTargetPath}' and verify it before calling mark_task_complete.");
            }
            if (Regex.IsMatch(OriginalGoal, @"(?i)\b(save|create|write|export|download|update|overwrite|kaydet\w*|olu\u015ftur\w*|yaz\w*|indir\w*|g\u00fcncelle\w*)\b",
                    RegexOptions.CultureInvariant, RxTimeout) &&
                !WasProducedDuringTask(new FileInfo(ExplicitTargetPath), cutoffUtc))
                return new(false, "stale_target_file",
                    "EVIDENCE_VERIFICATION_GATE: The requested output file predates this task. Verify that the current changes are saved to it.");
            var contentCheck = ValidateFileContentIntegrity(ExplicitTargetPath);
            return contentCheck.Passed
                ? new EvidenceVerificationResult(true, null, null, ExplicitTargetPath)
                : contentCheck;
        }

        string? targetDir = ResolveTargetDirectory(TargetDirectoryKind!, directoryPathResolverOverride);
        if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir))
            return new EvidenceVerificationResult(false, "delivery_folder_unavailable",
                $"EVIDENCE_VERIFICATION_GATE: Could not inspect the requested output folder ({TargetDirectoryKind}). Confirm the save location.");

        string ext = ExpectedFileExtension ?? string.Empty;
        try
        {
            var candidates = Directory.EnumerateFiles(targetDir, string.IsNullOrEmpty(ext) ? "*" : $"*{ext}", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(fi => fi.Exists && WasProducedDuringTask(fi, cutoffUtc) && !fi.Name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) && !fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ToList();

            if (candidates.Count == 0)
            {
                string expectedDesc = string.IsNullOrEmpty(ext) ? "requested file" : $"'{ext}' file";
                return new EvidenceVerificationResult(
                    false,
                    "missing_delivered_file",
                    $"EVIDENCE_VERIFICATION_GATE: No newly saved/downloaded {expectedDesc} was found in '{targetDir}' (Target={TargetDirectoryKind}). Do NOT claim completion until the {expectedDesc} is actually saved/copied into '{targetDir}' and verified non-empty!");
            }

            var mentioned = candidates.Where(fi => MentionsArtifact(completionSummary, fi.Name)).ToList();
            if (mentioned.Count == 1)
                return ValidateFileContentIntegrity(mentioned[0].FullName);
            bool namesAnotherArtifact = !string.IsNullOrWhiteSpace(ext) && Regex.IsMatch(completionSummary ?? "",
                @"[\w-]" + Regex.Escape(ext) + @"(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RxTimeout);
            if (candidates.Count == 1 && !namesAnotherArtifact)
                return ValidateFileContentIntegrity(candidates[0].FullName);

            return new(false, "ambiguous_delivery_file",
                "EVIDENCE_VERIFICATION_GATE: Identify the exact exported file by name and verify it. Other recently saved files do not prove delivery.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new EvidenceVerificationResult(false, "delivery_folder_unreadable",
                $"EVIDENCE_VERIFICATION_GATE: Unable to read the output folder ({TargetDirectoryKind}). Check that the file is accessible.");
        }
    }

    private static bool WasProducedDuringTask(FileInfo file, DateTime cutoffUtc)
        => file.LastWriteTimeUtc >= cutoffUtc || file.CreationTimeUtc >= cutoffUtc;

    private static bool MentionsArtifact(string? summary, string name)
        => Regex.IsMatch(summary ?? "", @"(?<![\w.-])" + Regex.Escape(name) + @"(?![\w-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RxTimeout);

    internal static EvidenceVerificationResult ValidateFileContentIntegrity(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists)
                return new EvidenceVerificationResult(false, "file_not_found", $"EVIDENCE_VERIFICATION_GATE: File '{filePath}' does not exist.");

            string ext = fi.Extension.ToLowerInvariant();
            if (fi.Length == 0)
                return new EvidenceVerificationResult(false, "empty_delivered_file", $"EVIDENCE_VERIFICATION_GATE: File '{fi.Name}' is 0 bytes (empty). Re-export or write the complete content and verify.");

            if (ext == ".pdf")
            {
                if (fi.Length < 256)
                    return new EvidenceVerificationResult(false, "corrupted_pdf_too_small", $"EVIDENCE_VERIFICATION_GATE: PDF '{fi.Name}' is too small ({fi.Length} bytes) to be a valid document. Re-export the PDF cleanly.");
                Span<byte> hdr = stackalloc byte[5];
                using var fs = File.OpenRead(filePath);
                int read = fs.Read(hdr);
                if (read < 5 || hdr[0] != (byte)'%' || hdr[1] != (byte)'P' || hdr[2] != (byte)'D' || hdr[3] != (byte)'F' || hdr[4] != (byte)'-')
                    return new EvidenceVerificationResult(false, "invalid_pdf_header", $"EVIDENCE_VERIFICATION_GATE: File '{fi.Name}' does not have a valid %PDF- header. Export a real PDF file.");
                if (!HasPdfCrossReference(fs))
                    return new(false, "incomplete_pdf_structure",
                        $"EVIDENCE_VERIFICATION_GATE: PDF '{fi.Name}' has no valid cross-reference and end marker. Export it again.");
                return new EvidenceVerificationResult(true, null, null, filePath);
            }

            if (ext is ".xlsx" or ".docx" or ".pptx")
            {
                if (fi.Length < 512)
                    return new EvidenceVerificationResult(false, "corrupted_ooxml_too_small", $"EVIDENCE_VERIFICATION_GATE: Office document '{fi.Name}' is too small ({fi.Length} bytes). Re-save cleanly.");
                using var package = ZipFile.OpenRead(filePath);
                string mainPart = ext switch
                {
                    ".xlsx" => "xl/workbook.xml",
                    ".docx" => "word/document.xml",
                    _ => "ppt/presentation.xml"
                };
                if (package.GetEntry("[Content_Types].xml") is not { Length: > 0 } ||
                    package.GetEntry(mainPart) is not { Length: > 0 })
                    return new(false, "invalid_ooxml_package",
                        $"EVIDENCE_VERIFICATION_GATE: '{fi.Name}' is missing required {ext} parts.");
                return new EvidenceVerificationResult(true, null, null, filePath);
            }

            if (ext is ".txt" or ".md" or ".csv" or ".tsv" or ".json" or ".html" or ".htm" or ".xml")
            {
                string sample;
                using (var sr = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    char[] buf = new char[8192];
                    int n = sr.Read(buf, 0, buf.Length);
                    sample = new string(buf, 0, n);
                }
                if (string.IsNullOrWhiteSpace(sample))
                    return new EvidenceVerificationResult(false, "blank_text_file", $"EVIDENCE_VERIFICATION_GATE: File '{fi.Name}' contains only whitespace. Write the complete content before completing.");
                if (ext is ".csv" or ".tsv" or ".html" or ".htm" or ".md" && VisibleFormulaOrFormatErrorRegex.IsMatch(sample))
                {
                    var err = VisibleFormulaOrFormatErrorRegex.Match(sample).Value;
                    return new EvidenceVerificationResult(false, "file_contains_formula_error", $"EVIDENCE_VERIFICATION_GATE: File '{fi.Name}' contains unresolved error marker '{err}'. Fix the data and re-save before completing.");
                }
                return new EvidenceVerificationResult(true, null, null, filePath);
            }

            return new EvidenceVerificationResult(true, null, null, filePath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return new EvidenceVerificationResult(false, "delivered_file_unreadable",
                "EVIDENCE_VERIFICATION_GATE: The delivered file could not be opened for verification.");
        }
    }

    private static bool HasPdfCrossReference(Stream stream)
    {
        int tailLength = (int)Math.Min(8192, stream.Length);
        var tail = new byte[tailLength];
        stream.Position = stream.Length - tailLength;
        stream.ReadExactly(tail);
        string text = Encoding.ASCII.GetString(tail);
        var eof = text.LastIndexOf("%%EOF", StringComparison.Ordinal);
        if (eof <= 0 || !string.IsNullOrWhiteSpace(text[(eof + 5)..])) return false;
        var start = text.LastIndexOf("startxref", eof, StringComparison.Ordinal);
        if (start < 0 || start + 9 >= eof ||
            !long.TryParse(text.AsSpan(start + 9, eof - start - 9).Trim(), out long offset) ||
            offset < 0 || offset >= stream.Length - tailLength + start)
            return false;

        stream.Position = offset;
        Span<byte> marker = stackalloc byte[64];
        int count = stream.ReadAtLeast(marker, (int)Math.Min(marker.Length, stream.Length - offset));
        var xref = Encoding.ASCII.GetString(marker[..count]).TrimStart();
        return Regex.IsMatch(xref, @"^(?:xref\s|\d+\s+\d+\s+obj\b)", RegexOptions.CultureInvariant, RxTimeout);
    }

    private static string? ResolveTargetDirectory(string kind, Func<string, string?>? overrideResolver)
    {
        if (overrideResolver != null)
            return overrideResolver(kind);

        return kind switch
        {
            "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            _ => Directory.Exists(kind) ? kind : null
        };
    }

    /// <summary>
    /// Adaptive multi-factor autonomous continuation evaluator (NO fixed 2-nudge limit and NO narrow keyword trap!):
    /// weighs real external blockers, progress velocity since last continuation, remaining GoalContract deliverables,
    /// step/cost headroom, and zero-progress loop prevention to decide whether to continue autonomously or stop honestly.
    /// </summary>
    public static AutonomousContinuationDecision EvaluateAutonomousContinuation(
        GoalContract? contract,
        string? completionSummary,
        bool hasRealExternalBlocker,
        bool budgetNearOrOverLimit,
        int currentStep,
        int maxStepCeiling,
        int successfulStepsInTask,
        int successfulStepsAtLastAutoContinue,
        int consecutiveNoEffect,
        int consecutiveFailures,
        int autoContinueAttempts,
        int zeroProgressAutoContinues)
    {
        if (hasRealExternalBlocker)
            return new(false, "real_external_blocker", null);

        if (budgetNearOrOverLimit)
            return new(false, "budget_guardrail", null);

        int remainingSteps = maxStepCeiling - currentStep;
        if (remainingSteps < 4)
            return new(false, "step_ceiling_reached", null);

        // Anti-loop & cost-runaway guardrail:
        // If the previous autonomous continuation produced ZERO verified progress, stop immediately (never loop endlessly!).
        bool madeProgressSinceLastContinue = autoContinueAttempts == 0 || successfulStepsInTask > successfulStepsAtLastAutoContinue;
        if (zeroProgressAutoContinues >= 1 && !madeProgressSinceLastContinue)
            return new(false, "zero_progress_after_auto_continue", null);

        if (consecutiveNoEffect >= 3 || consecutiveFailures >= 3)
            return new(false, "stagnant_repeated_failures", null);

        // Hard safety cap against runaway tasks even with tiny micro-steps (scales with remaining step headroom)
        if (autoContinueAttempts >= 6)
            return new(false, "adaptive_continuation_ceiling", null);

        var summary = (completionSummary ?? string.Empty).Trim();
        bool summaryIndicatesActionableRemainingWork = !string.IsNullOrWhiteSpace(summary) &&
            Regex.IsMatch(summary,
                @"(?i)(?:henüz\s+(?:tamamlanmad|düzeltmed|eklemed|kaydetmed|indirmed|basmad|yapmad)|düzeltmedim|eklemedim|kaydetmedim|indirmedim|denemem\s+gerekiyor|tamamlanmadı|eksik\s+kaldı|açık\s+duruyor|menüsü\s+açık|düğmesi\s+açık|not\s+yet\s+(?:completed|fixed|added|saved|downloaded)|still\s+need\s+to|haven'?t\s+(?:fixed|added|saved|downloaded)|remaining\s+to\s+be\s+done|needs\s+to\s+be\s+(?:fixed|clicked|completed))",
                RegexOptions.CultureInvariant, RxTimeout);

        bool hasPendingContractDeliverables = contract != null &&
            contract.HasTrackableDeliverables &&
            (contract.Requirements.Any(r => !r.IsCompleted) || !string.IsNullOrEmpty(contract.ExpectedFileExtension));

        if (!summaryIndicatesActionableRemainingWork && !hasPendingContractDeliverables)
            return new(false, "no_actionable_remaining_work", null);

        string pendingHint = contract != null && contract.HasTrackableDeliverables
            ? " Check GOAL_CONTRACT_CHECKLIST and finish every pending item (fix errors/formatting, complete open dialogs/buttons, save & verify the target file)."
            : " Complete the remaining actionable step(s) directly right now.";

        return new(
            ShouldContinue: true,
            Reason: summaryIndicatesActionableRemainingWork ? "actionable_work_remaining_with_headroom" : "pending_goal_contract_deliverables",
            GuidancePrompt: $"AUTONOMOUS_CONTINUATION_GUARD: No real external blocker exists and you have step & budget headroom ({remainingSteps} steps left). Do NOT stop early with 'partial' or ask the user to confirm obvious next steps.{pendingHint} If a specific UI path fails, switch to a clean alternative method.");
    }

    /// <summary>
    /// Universal early detector for read-only / unlicensed / activation-locked desktop or web apps
    /// (works across Office, Adobe, JetBrains, Google Docs view-only, etc. without app-specific hardcoding!).
    /// </summary>
    public static (bool IsLocked, string? LockIndicator) DetectAppEditLock(
        string? windowTitle,
        string? ocrSummary,
        string? uiaTree)
    {
        string combined = $"{windowTitle}\n{ocrSummary}\n{uiaTree}";
        if (string.IsNullOrWhiteSpace(combined)) return (false, null);
        var m = Regex.Match(combined,
            @"(?i)\b(Lisanssız\s+Ürün|Unlicensed\s+Product|Product\s+Activation\s+Failed|Etkinleştirme\s+Sihirbazı|Activation\s+Wizard|Salt\s+Okunur|Read-Only|Read\s+Only|Yalnızca\s+Görüntüle|View\s+Only|Sign\s+in\s+to\s+edit|Düzenlemek\s+için\s+oturum\s+aç|Most\s+features\s+are\s+disabled|Çoğu\s+özellik\s+devre\s+dışı|Subscription\s+expired|Abonelik\s+süresi\s+doldu)\b",
            RegexOptions.CultureInvariant, RxTimeout);
        return m.Success ? (true, m.Value) : (false, null);
    }
}
