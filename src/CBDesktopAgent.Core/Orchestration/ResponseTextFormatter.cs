using System.Text;
using System.Text.RegularExpressions;

namespace CBDesktopAgent.Core.Orchestration;

/// <summary>
/// Converts raw LLM Markdown (tables, headings, links, bold/italic markers) into clean,
/// scannable plain text for the compact 316px floating overlay card while callers retain
/// the original Markdown verbatim for clipboard copy and history persistence.
/// </summary>
public static class ResponseTextFormatter
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\((https?://[^\s\)]+)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex BoldRegex = new(@"\*\*(.+?)\*\*", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex ItalicRegex = new(@"(?<!\*)\*([^\*\n]+?)\*(?!\*)", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex InlineCodeRegex = new(@"`([^`\n]+?)`", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex HeadingRegex = new(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex TableSeparatorRegex = new(@"^\s*\|?\s*:?-{2,}:?\s*(?:\|\s*:?-{2,}:?\s*)+\|?\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex MultiBlankRegex = new(@"\n{3,}", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex BrowserTitleSuffixRegex = new(@"\s[-—–]\s(?:Brave|Google Chrome|Microsoft Edge|Mozilla Firefox|Opera|Vivaldi)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    public static (string DisplayLabel, string FullTooltip) FormatActiveContextLabel(string? windowTitle, string? processName)
    {
        var proc = (processName ?? string.Empty).Trim();
        var title = (windowTitle ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(proc))
            return (string.Empty, string.Empty);

        string cleanedTitle = string.IsNullOrEmpty(title)
            ? string.Empty
            : SafeReplace(BrowserTitleSuffixRegex, title, string.Empty).Trim();

        string display = !string.IsNullOrEmpty(cleanedTitle) ? cleanedTitle : proc;
        string tooltip = !string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(proc) &&
                         !title.Equals(proc, StringComparison.OrdinalIgnoreCase)
            ? $"{title} [{proc}]"
            : (!string.IsNullOrEmpty(title) ? title : proc);
        return (display, tooltip);
    }

    private static string SafeReplace(Regex rx, string input, string replacement)
    {
        try { return rx.Replace(input, replacement); }
        catch (RegexMatchTimeoutException) { return input; }
    }

    private static bool SafeIsMatch(Regex rx, string input)
    {
        try { return rx.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    public static string FormatForCompactDisplay(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return string.Empty;

        var normalized = rawMarkdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length);

        int i = 0;
        while (i < lines.Length)
        {
            // Detect Markdown table block: header row + separator row (+ data rows)
            if (i + 1 < lines.Length && IsTableRow(lines[i]) && SafeIsMatch(TableSeparatorRegex, lines[i + 1]))
            {
                var headers = ParseTableCells(lines[i]);
                i += 2;
                int rowNum = 0;
                while (i < lines.Length && IsTableRow(lines[i]) && !SafeIsMatch(TableSeparatorRegex, lines[i]))
                {
                    var cells = ParseTableCells(lines[i]);
                    if (cells.Count > 0)
                    {
                        rowNum++;
                        string lead = CleanInline(cells[0]);
                        if (cells.Count == 1)
                        {
                            sb.AppendLine($"• {lead}");
                        }
                        else if (headers.Count >= cells.Count && headers.Count >= 2)
                        {
                            sb.Append($"• {lead}:");
                            for (int c = 1; c < cells.Count; c++)
                            {
                                var h = CleanInline(headers[c]);
                                var v = CleanInline(cells[c]);
                                if (string.IsNullOrEmpty(v)) continue;
                                sb.Append($"\n  - {h}: {v}");
                            }
                            sb.AppendLine();
                        }
                        else
                        {
                            sb.AppendLine("• " + string.Join(" — ", cells.Select(CleanInline)));
                        }
                    }
                    i++;
                }
                if (rowNum > 0) sb.AppendLine();
                continue;
            }

            var line = lines[i];
            Match hMatch = Match.Empty;
            try { hMatch = HeadingRegex.Match(line); } catch (RegexMatchTimeoutException) { }
            if (hMatch.Success)
            {
                string headingText = CleanInline(hMatch.Groups[1].Value);
                if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
                sb.AppendLine($"▪ {headingText}");
                i++;
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                sb.AppendLine("• " + CleanInline(trimmed[2..]));
                i++;
                continue;
            }

            sb.AppendLine(CleanInline(line));
            i++;
        }

        var output = SafeReplace(MultiBlankRegex, sb.ToString(), "\n\n").Trim();
        return output;
    }

    private static bool IsTableRow(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        int pipes = 0;
        foreach (char ch in line)
            if (ch == '|') pipes++;
        return pipes >= 2;
    }

    private static List<string> ParseTableCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static string CleanInline(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        s = SafeReplace(MarkdownLinkRegex, s, "$1 ($2)");
        s = SafeReplace(BoldRegex, s, "$1");
        s = SafeReplace(ItalicRegex, s, "$1");
        s = SafeReplace(InlineCodeRegex, s, "$1");
        return s.Trim();
    }
}
