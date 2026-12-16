using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>Parses <c>CHANGELOG.md</c> release sections, resolves fallback release notes, summarizes markdown for collapsed rows,
/// and counts updates newer than an installed version.</summary>
public static partial class ModChangelog
{
    public const int MaxMarkdownLength = 256 * 1024;
    public const int MaxSections = 512;

    [GeneratedRegex(@"^\[?[vV]?(\d{1,9}\.\d{1,9}\.\d{1,9}(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)\]?(?:\s|\(|$|:|-|–|—)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex VersionHeadingPattern();

    [GeneratedRegex(@"^\[[^\]]+\]:\s+\S+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex LinkRefPattern();

    [GeneratedRegex(@"^(?:[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex ListPrefixPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex WhitespacePattern();

    /// <summary>Parses standard Markdown <c>CHANGELOG.md</c> version headings (such as <c>## [2.0.0] - 2026-12-14</c>,
    /// <c>## v2.0.0</c>, <c>## 2.0.0</c>, or <c>### 1.4.8</c>) into a map from normalized version string to Markdown body.</summary>
    public static IReadOnlyDictionary<string, string> ParseChangelogMarkdown(string markdown)
    {
        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(markdown) || markdown.Length > MaxMarkdownLength) return sections;
        if (markdown[0] == '\uFEFF') markdown = markdown[1..];

        string? currentKey = null;
        int currentLevel = 0;
        var currentLines = new List<string>();
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLength = 0;

        void Flush()
        {
            if (currentKey is null) return;
            if (sections.Count < MaxSections)
            {
                string body = string.Join('\n', currentLines).Trim();
                sections.TryAdd(currentKey, body);
            }
            currentKey = null;
            currentLines.Clear();
        }

        foreach (string rawLine in markdown.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string trimmed = rawLine.TrimStart();
            if (TryMatchFence(trimmed, out char ch, out int len))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = ch;
                    fenceLength = len;
                }
                else if (ch == fenceChar && len >= fenceLength && trimmed[len..].Trim().Length == 0)
                {
                    inFence = false;
                }
                if (currentKey is not null) currentLines.Add(rawLine);
                continue;
            }

            if (!inFence && TryParseHeading(rawLine, out int level, out string title))
            {
                if (VersionHeadingPattern().Match(title) is { Success: true } verMatch
                    && ReleaseVersion.Parse(verMatch.Groups[1].Value) is { } version)
                {
                    Flush();
                    if (sections.Count >= MaxSections) break;
                    currentKey = version.ToString();
                    currentLevel = level;
                    continue;
                }

                if (currentKey is not null && level <= currentLevel)
                {
                    Flush();
                    continue;
                }
            }

            if (currentKey is not null) currentLines.Add(rawLine);
        }

        Flush();
        return sections;
    }

    /// <summary>Returns non-empty <see cref="ModRelease.Notes"/> when present, otherwise falls back to the matching
    /// section from <paramref name="changelogSections"/>.</summary>
    public static string ResolveNotes(ModRelease release, IReadOnlyDictionary<string, string>? changelogSections)
    {
        if (!string.IsNullOrWhiteSpace(release.Notes)) return release.Notes.Trim();
        if (changelogSections is not null
            && changelogSections.TryGetValue(release.Version.ToString(), out string? section)
            && !string.IsNullOrWhiteSpace(section))
            return section.Trim();
        return "";
    }

    /// <summary>Extracts a clean single-line summary from Markdown (skipping headings, code fences, empty lines, and bullet prefixes).</summary>
    public static string SummaryLine(string markdown, int maxLength = 160)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxLength <= 0) return "";
        if (markdown.Length > MaxMarkdownLength) markdown = markdown[..MaxMarkdownLength];
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLength = 0;
        foreach (string rawLine in markdown.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (TryMatchFence(line, out char ch, out int len))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = ch;
                    fenceLength = len;
                }
                else if (ch == fenceChar && len >= fenceLength && line[len..].Trim().Length == 0)
                {
                    inFence = false;
                }
                continue;
            }
            if (inFence) continue;
            if (line.Length == 0) continue;
            if (line.StartsWith('#')) continue;
            if (IsThematicBreak(line)) continue;
            if (LinkRefPattern().IsMatch(line)) continue;

            while (line.StartsWith('>')) line = line[1..].TrimStart();
            line = ListPrefixPattern().Replace(line, "", 1).Trim();
            if (line.Length == 0) continue;

            string clean = WhitespacePattern().Replace(line, " ").Trim();
            if (clean.Length <= maxLength) return clean;
            if (maxLength == 1) return "…";
            int cut = maxLength - 1;
            if (cut > 0 && char.IsHighSurrogate(clean[cut - 1])) cut--;
            return clean[..cut] + "…";
        }
        return "";
    }

    /// <summary>Returns all releases in <paramref name="history"/> newer than <paramref name="installed"/>, newest first.</summary>
    public static IReadOnlyList<ModRelease> UpdatesSinceInstalled(IReadOnlyList<ModRelease> history, ReleaseVersion? installed)
    {
        if (history.Count == 0 || installed is null) return [];
        return history
            .Where(r => r.Version.IsNewerThan(installed))
            .DistinctBy(r => r.Version)
            .OrderByDescending(r => r.Version)
            .ToArray();
    }

    static bool TryParseHeading(string rawLine, out int level, out string title)
    {
        level = 0;
        title = "";
        int i = 0;
        while (i < rawLine.Length && i < 3 && rawLine[i] == ' ') i++;
        int hashStart = i;
        while (i < rawLine.Length && rawLine[i] == '#') i++;
        int hashes = i - hashStart;
        if (hashes is < 1 or > 6 || i >= rawLine.Length || !char.IsWhiteSpace(rawLine[i])) return false;

        int start = i;
        while (start < rawLine.Length && char.IsWhiteSpace(rawLine[start])) start++;
        int end = rawLine.Length;
        while (end > start && char.IsWhiteSpace(rawLine[end - 1])) end--;
        int trailingHashEnd = end;
        while (trailingHashEnd > start && rawLine[trailingHashEnd - 1] == '#') trailingHashEnd--;
        if (trailingHashEnd < end && (trailingHashEnd == start || char.IsWhiteSpace(rawLine[trailingHashEnd - 1])))
        {
            end = trailingHashEnd;
            while (end > start && char.IsWhiteSpace(rawLine[end - 1])) end--;
        }
        if (end <= start) return false;
        level = hashes;
        title = rawLine[start..end];
        return true;
    }

    static bool TryMatchFence(string trimmed, out char fenceChar, out int length)
    {
        fenceChar = '\0';
        length = 0;
        if (trimmed.Length < 3 || trimmed[0] is not ('`' or '~')) return false;
        char ch = trimmed[0];
        int i = 0;
        while (i < trimmed.Length && trimmed[i] == ch) i++;
        if (i < 3) return false;
        fenceChar = ch;
        length = i;
        return true;
    }

    static bool IsThematicBreak(string line)
    {
        if (line.Length < 3 || line[0] is not ('-' or '*' or '_')) return false;
        char marker = line[0];
        int count = 0;
        foreach (char c in line)
        {
            if (c == marker) count++;
            else if (c != ' ') return false;
        }
        return count >= 3;
    }
}
