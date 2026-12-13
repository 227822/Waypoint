using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalExile.Client.AssetPipeline.Text;

/// <summary>
/// Structural text patch operation kind supported by <see cref="TextAssetPatcher"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TextPatchOperationKind
{
    /// <summary>Inserts content immediately before the matched anchor text.</summary>
    InsertBefore = 0,

    /// <summary>Inserts content immediately after the matched anchor text.</summary>
    InsertAfter = 1,

    /// <summary>Replaces the matched anchor (or span from <c>anchor</c> through <c>endAnchor</c>) with new content.</summary>
    Replace = 2,

    /// <summary>Replaces an entire balanced <c>{ ... }</c> (<c>.ot</c>/<c>.ao</c>) or <c>begin ... end</c> (<c>.ui</c>) block matching <c>anchor</c>.</summary>
    ReplaceBlock = 3,

    /// <summary>Merges new lines/properties/children into an existing balanced block immediately before its closing delimiter (or appends the block when <c>createIfMissing</c> is true).</summary>
    MergeBlock = 4,

    /// <summary>Deletes the matched anchor text or balanced block.</summary>
    Delete = 5,

    /// <summary>
    /// Appends items to a quoted comma-separated list value <c>Key = "a, b"</c>, such as an <c>.act</c> animation pool
    /// (<c>Melee = "attack1, attack2"</c>). <c>anchor</c> is the key name, <c>content</c> the items to add
    /// (comma-separated, options such as <c>:weight=2</c> kept as written). Items already in the list are skipped,
    /// so several mods can add to the same pool.
    /// </summary>
    AppendToList = 6,
}

/// <summary>
/// A single anchor-based structural mutation operation targeting a PoE text asset (<c>.ui</c>, <c>.ot</c>, <c>.ao</c>, etc.).
/// </summary>
public sealed record TextPatchOperation
{
    /// <summary>Operation kind (<c>insertBefore</c>, <c>insertAfter</c>, <c>replace</c>, <c>replaceBlock</c>, <c>mergeBlock</c>, <c>delete</c>, <c>appendToList</c>).</summary>
    public required TextPatchOperationKind Kind { get; init; }

    /// <summary>
    /// Literal substring anchor (for <c>insertBefore</c>/<c>insertAfter</c>/<c>replace</c>/<c>delete</c>),
    /// or block header/control id selector (for <c>replaceBlock</c>/<c>mergeBlock</c>, e.g. <c>"Positioned"</c> or <c>"id = my_frame;"</c>),
    /// or the key name of a list assignment (for <c>appendToList</c>, e.g. <c>"Melee"</c>).
    /// </summary>
    public required string Anchor { get; init; }

    /// <summary>Optional end anchor for range <c>replace</c> or <c>delete</c> operations (inclusive of both anchors).</summary>
    public string? EndAnchor { get; init; }

    /// <summary>Text content to insert, replace with, or merge into the target block.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>One-based occurrence index to target when the anchor appears multiple times (default <c>1</c>).</summary>
    public int Occurrence { get; init; } = 1;

    /// <summary>When <see langword="true"/> (default), failing to locate <see cref="Anchor"/> throws an exception instead of skipping.</summary>
    public bool Required { get; init; } = true;

    /// <summary>For <see cref="TextPatchOperationKind.MergeBlock"/>, appends a new block if the target header does not exist.</summary>
    public bool CreateIfMissing { get; init; }
}

/// <summary>
/// Declarative <c>.textpatch.json</c> document describing anchor-based structural patches for a stock PoE text asset.
/// </summary>
public sealed record TextAssetPatchDocument
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string ModId { get; init; }
    public required string TargetPath { get; init; }
    public IReadOnlyList<TextPatchOperation> Operations { get; init; } = [];

    public static TextAssetPatchDocument Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        TextAssetPatchDocument doc = JsonSerializer.Deserialize<TextAssetPatchDocument>(json, ReadOptions)
            ?? throw new InvalidDataException("Failed to deserialize .textpatch.json document.");
        if (doc.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported .textpatch.json schemaVersion {doc.SchemaVersion} (expected {CurrentSchemaVersion}).");
        }

        if (string.IsNullOrWhiteSpace(doc.ModId))
        {
            throw new InvalidDataException(".textpatch.json must declare a non-empty 'modId'.");
        }

        if (string.IsNullOrWhiteSpace(doc.TargetPath))
        {
            throw new InvalidDataException(".textpatch.json must declare a non-empty 'targetPath'.");
        }

        return doc;
    }

    public static TextAssetPatchDocument LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Parse(File.ReadAllText(path));
    }

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);
}

/// <summary>
/// Output of applying one or more <see cref="TextAssetPatchDocument"/> patches to a PoE text asset.
/// </summary>
public sealed record TextAssetPatchResult(
    string VirtualPath,
    byte[] EncodedBytes,
    string DecodedText,
    int AppliedOperations,
    string Sha256,
    bool HasBom);

/// <summary>
/// Structural anchor-based text patcher for Path of Exile 3.29 <c>.ui</c>, <c>.ot</c>, and <c>.ao</c> assets.
/// Enforces exact 12 BOM+CRLF vs 3+1 No-BOM+CRLF output encoding rules and verifies block structural balance.
/// </summary>
public static class TextAssetPatcher
{
    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    private static readonly HashSet<string> BomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".ot", ".otc", ".it", ".itc", ".ao", ".aoc", ".act", ".epk", ".ddt", ".pet", ".trl", ".txt", ".xml",
    };

    private static readonly HashSet<string> NoBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sm", ".mat", ".amd",
    };

    private static readonly HashSet<string> NoBomPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "art/uiimages1.txt",
    };

    /// <summary>
    /// Applies an ordered list of mod <see cref="TextAssetPatchDocument"/> patches to stock asset bytes,
    /// validates block structure, re-encodes using PoE 3.29's exact BOM/No-BOM CRLF contract,
    /// and optionally writes the patched file into <paramref name="outputMergedCacheDir"/>.
    /// </summary>
    public static TextAssetPatchResult Apply(
        string virtualPath,
        ReadOnlySpan<byte> stockBytes,
        IReadOnlyList<TextAssetPatchDocument> modPatches,
        string? outputMergedCacheDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(modPatches);

        string normalizedPath = ValidateAndNormalizeSafeVirtualPath(virtualPath);
        string currentText = NormalizeToLf(SpriteSheetMerger.DecodeAuto(stockBytes).TrimStart('\uFEFF'));
        bool isUiFile = normalizedPath.EndsWith(".ui", StringComparison.OrdinalIgnoreCase);

        int appliedCount = 0;
        var orderedPatches = modPatches.OrderBy(p => p.ModId, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (TextAssetPatchDocument patch in orderedPatches)
        {
            foreach (TextPatchOperation op in patch.Operations)
            {
                (string updated, bool applied) = ApplySingleOperation(currentText, op, isUiFile, patch.ModId, normalizedPath);
                currentText = updated;
                if (applied)
                {
                    appliedCount++;
                }
            }
        }

        // Verify structural delimiter balance for .ui / .ot / .ao assets.
        ValidateStructuralBalance(normalizedPath, currentText);

        string crlfText = currentText.Replace("\n", "\r\n", StringComparison.Ordinal);
        (byte[] encoded, bool hasBom) = EncodeForPoEPath(normalizedPath, crlfText);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(encoded));

        if (!string.IsNullOrWhiteSpace(outputMergedCacheDir))
        {
            string fullRoot = Path.GetFullPath(outputMergedCacheDir);
            string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            string outPath = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(normalizedPath.Split('/'))));
            if (!outPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Text patch target path '{virtualPath}' escapes output directory '{outputMergedCacheDir}'.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, encoded);
        }

        return new TextAssetPatchResult(normalizedPath, encoded, crlfText, appliedCount, sha256, hasBom);
    }

    /// <summary>
    /// Applies operations directly to decoded text (normalized to CRLF on output).
    /// </summary>
    public static string ApplyText(string virtualPath, string stockText, IReadOnlyList<TextPatchOperation> operations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(stockText);
        ArgumentNullException.ThrowIfNull(operations);

        bool isUiFile = virtualPath.EndsWith(".ui", StringComparison.OrdinalIgnoreCase);
        string current = NormalizeToLf(stockText.TrimStart('\uFEFF'));
        foreach (TextPatchOperation op in operations)
        {
            (current, _) = ApplySingleOperation(current, op, isUiFile, "inline", virtualPath);
        }

        ValidateStructuralBalance(virtualPath, current);
        return current.Replace("\n", "\r\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Encodes text strictly according to Path of Exile 3.29's 12 BOM+CRLF vs 3+1 No-BOM+CRLF rules.
    /// </summary>
    public static (byte[] Bytes, bool HasBom) EncodeForPoEPath(string virtualPath, string text)
    {
        string normalized = virtualPath.Replace('\\', '/').Trim().TrimStart('/');
        string crlf = NormalizeToLf(text.TrimStart('\uFEFF')).Replace("\n", "\r\n", StringComparison.Ordinal);
        string ext = Path.GetExtension(normalized);

        if (NoBomPaths.Contains(normalized) || NoBomExtensions.Contains(ext))
        {
            return (Utf16LeNoBom.GetBytes(crlf), false);
        }

        if (BomExtensions.Contains(ext))
        {
            byte[] payload = Utf16LeNoBom.GetBytes(crlf);
            byte[] withBom = new byte[2 + payload.Length];
            withBom[0] = 0xFF;
            withBom[1] = 0xFE;
            Buffer.BlockCopy(payload, 0, withBom, 2, payload.Length);
            return (withBom, true);
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(crlf), false);
    }

    private static (string Text, bool Applied) ApplySingleOperation(
        string text,
        TextPatchOperation op,
        bool isUiFile,
        string modId,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (string.IsNullOrEmpty(op.Anchor))
        {
            throw new InvalidOperationException($"TextPatchOperation in mod '{modId}' for '{virtualPath}' has an empty anchor.");
        }

        if (op.Occurrence <= 0)
        {
            throw new InvalidOperationException($"TextPatchOperation occurrence must be >= 1 (got {op.Occurrence}).");
        }

        string anchorLf = NormalizeToLf(op.Anchor);
        string contentLf = NormalizeToLf(op.Content ?? string.Empty);

        switch (op.Kind)
        {
            case TextPatchOperationKind.InsertBefore:
            {
                int idx = FindNthOccurrence(text, anchorLf, op.Occurrence);
                if (idx < 0)
                {
                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                return (text.Insert(idx, contentLf), true);
            }

            case TextPatchOperationKind.InsertAfter:
            {
                int idx = FindNthOccurrence(text, anchorLf, op.Occurrence);
                if (idx < 0)
                {
                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                return (text.Insert(idx + anchorLf.Length, contentLf), true);
            }

            case TextPatchOperationKind.Replace:
            {
                int start = FindNthOccurrence(text, anchorLf, op.Occurrence);
                if (start < 0)
                {
                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                int end = start + anchorLf.Length;
                if (!string.IsNullOrEmpty(op.EndAnchor))
                {
                    string endLf = NormalizeToLf(op.EndAnchor);
                    int endPos = text.IndexOf(endLf, end, StringComparison.Ordinal);
                    if (endPos < 0)
                    {
                        return HandleMissingAnchor(text, op, modId, virtualPath, op.EndAnchor);
                    }

                    end = endPos + endLf.Length;
                }

                return (string.Concat(text.AsSpan(0, start), contentLf, text.AsSpan(end)), true);
            }

            case TextPatchOperationKind.Delete:
            {
                if (TryFindBlockSpan(text, anchorLf, op.Occurrence, isUiFile, out int blkStart, out int blkEnd) &&
                    string.IsNullOrEmpty(op.EndAnchor) &&
                    !anchorLf.Contains('\n', StringComparison.Ordinal))
                {
                    // If anchor matches a block header and no explicit inline snippet was given, check whether caller intended block or literal.
                    int lit = FindNthOccurrence(text, anchorLf, op.Occurrence);
                    if (lit == blkStart && blkEnd > lit + anchorLf.Length)
                    {
                        return (string.Concat(text.AsSpan(0, blkStart), text.AsSpan(blkEnd)), true);
                    }
                }

                int start = FindNthOccurrence(text, anchorLf, op.Occurrence);
                if (start < 0)
                {
                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                int end = start + anchorLf.Length;
                if (!string.IsNullOrEmpty(op.EndAnchor))
                {
                    string endLf = NormalizeToLf(op.EndAnchor);
                    int endPos = text.IndexOf(endLf, end, StringComparison.Ordinal);
                    if (endPos < 0)
                    {
                        return HandleMissingAnchor(text, op, modId, virtualPath, op.EndAnchor);
                    }

                    end = endPos + endLf.Length;
                }

                return (string.Concat(text.AsSpan(0, start), text.AsSpan(end)), true);
            }

            case TextPatchOperationKind.ReplaceBlock:
            {
                if (!TryFindBlockSpan(text, anchorLf, op.Occurrence, isUiFile, out int start, out int end))
                {
                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                return (string.Concat(text.AsSpan(0, start), contentLf, text.AsSpan(end)), true);
            }

            case TextPatchOperationKind.MergeBlock:
            {
                if (!TryFindBlockInnerEnd(text, anchorLf, op.Occurrence, isUiFile, out int insertPos))
                {
                    if (op.CreateIfMissing)
                    {
                        string sep = text.Length == 0 || text.EndsWith("\n\n", StringComparison.Ordinal)
                            ? string.Empty
                            : (text.EndsWith('\n') ? "\n" : "\n\n");
                        string block = isUiFile
                            ? $"begin {anchorLf}\n{contentLf}\nend\n"
                            : $"{anchorLf}\n{{\n{contentLf}\n}}\n";
                        return (text + sep + block, true);
                    }

                    return HandleMissingAnchor(text, op, modId, virtualPath);
                }

                string prefix = insertPos > 0 && text[insertPos - 1] != '\n' ? "\n" : string.Empty;
                string suffix = contentLf.EndsWith('\n') ? string.Empty : "\n";
                return (text.Insert(insertPos, prefix + contentLf + suffix), true);
            }

            case TextPatchOperationKind.AppendToList:
                return AppendToList(text, op, anchorLf, contentLf, modId, virtualPath);

            default:
                throw new ArgumentOutOfRangeException(nameof(op), op.Kind, "Unsupported TextPatchOperationKind.");
        }
    }

    private static readonly Regex ListKeyPattern = new(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);

    // Consume comments and quoted literals as whole tokens so disabled assignments do not count.
    private static readonly Regex ListAssignmentPattern = new(
        @"//[^\n]*|/\*[\s\S]*?(?:\*/|\z)|^[ \t]*(?<key>[A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*""(?<value>[^""\n]*)""|""[^""\n]*""",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static (string Text, bool Applied) AppendToList(
        string text,
        TextPatchOperation op,
        string key,
        string content,
        string modId,
        string virtualPath)
    {
        string where = $"appendToList in mod '{modId}' for '{virtualPath}'";
        if (!ListKeyPattern.IsMatch(key))
        {
            throw new InvalidOperationException($"{where}: anchor must be a key name such as 'Melee' (got '{op.Anchor}').");
        }

        if (content.Contains('\n'))
        {
            throw new InvalidOperationException($"{where} ('{key}'): content may not contain a line break.");
        }

        List<string> items = SplitListItems(content);
        if (items.Count == 0)
        {
            throw new InvalidOperationException($"{where} ('{key}'): content lists no items to append.");
        }

        foreach (string item in items)
        {
            if (item.IndexOfAny(['"', ';', '{', '}']) >= 0 || item.StartsWith('@') || item == "delete")
            {
                throw new InvalidOperationException($"{where} ('{key}'): item '{item}' may not contain '\"', ';', or braces, start with '@', or be 'delete'.");
            }
        }

        int occurrence = 0;
        Group? value = null;
        foreach (Match m in ListAssignmentPattern.Matches(text))
        {
            if (m.Groups["key"].Value == key && ++occurrence == op.Occurrence)
            {
                value = m.Groups["value"];
                break;
            }
        }

        if (value is null)
        {
            return HandleMissingAnchor(text, op, modId, virtualPath, $"{key} = \"...\"");
        }

        List<string> existing = SplitListItems(value.Value);
        if (existing.Any(e => e.StartsWith('@')) || value.Value.Trim() == "delete")
        {
            throw new InvalidOperationException(
                $"{where}: '{key} = \"{value.Value}\"' is an alias or a delete, not a list; append to the key it refers to instead.");
        }

        List<string> added = items.Distinct(StringComparer.Ordinal).Where(i => !existing.Contains(i, StringComparer.Ordinal)).ToList();
        if (added.Count == 0)
        {
            return (text, false);
        }

        // Keep the list's own spelling: trailing spaces dropped, a trailing comma (some stock pools end with one) reused.
        string kept = value.Value.TrimEnd();
        string joined = string.Join(", ", added);
        string updated = kept.Trim().Length == 0 ? joined : kept.EndsWith(',') ? kept + " " + joined : kept + ", " + joined;
        return (string.Concat(text.AsSpan(0, value.Index), updated, text.AsSpan(value.Index + value.Length)), true);
    }

    private static List<string> SplitListItems(string value) =>
        value.Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).ToList();

    private static (string Text, bool Applied) HandleMissingAnchor(
        string text,
        TextPatchOperation op,
        string modId,
        string virtualPath,
        string? customMissing = null)
    {
        if (op.Required)
        {
            throw new InvalidOperationException(
                $"TextPatchOperation ({op.Kind}) in mod '{modId}' for '{virtualPath}' could not locate required anchor '{customMissing ?? op.Anchor}' (occurrence {op.Occurrence}).");
        }

        return (text, false);
    }

    private static int FindNthOccurrence(string text, string needle, int occurrence)
    {
        int pos = 0;
        for (int n = 0; n < occurrence; n++)
        {
            int found = text.IndexOf(needle, pos, StringComparison.Ordinal);
            if (found < 0)
            {
                return -1;
            }

            if (n == occurrence - 1)
            {
                return found;
            }

            pos = found + Math.Max(1, needle.Length);
        }

        return -1;
    }

    private static bool TryFindBlockSpan(string text, string selector, int occurrence, bool isUiFile, out int blockStart, out int blockEnd)
    {
        if (isUiFile)
        {
            return TryFindUiBlock(text, selector, occurrence, out blockStart, out _, out blockEnd);
        }

        return TryFindBraceBlock(text, selector, occurrence, out blockStart, out _, out blockEnd);
    }

    private static bool TryFindBlockInnerEnd(string text, string selector, int occurrence, bool isUiFile, out int innerEnd)
    {
        if (isUiFile)
        {
            return TryFindUiBlock(text, selector, occurrence, out _, out innerEnd, out _);
        }

        return TryFindBraceBlock(text, selector, occurrence, out _, out innerEnd, out _);
    }

    /// <summary>
    /// Finds a brace-delimited PoE <c>.ot</c>/<c>.ao</c> block whose header line equals <paramref name="header"/>.
    /// </summary>
    private static bool TryFindBraceBlock(string text, string header, int occurrence, out int blockStart, out int innerEnd, out int blockEnd)
    {
        blockStart = -1;
        innerEnd = -1;
        blockEnd = -1;

        string trimmedHeader = header.Trim();
        int matched = 0;
        int lineStart = 0;

        while (lineStart < text.Length)
        {
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = text.Length;

            string rawLine = text[lineStart..lineEnd];
            int commentIdx = rawLine.IndexOf("//", StringComparison.Ordinal);
            string line = (commentIdx >= 0 ? rawLine[..commentIdx] : rawLine).Trim();
            if (line.Equals(trimmedHeader, StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(trimmedHeader + " ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(trimmedHeader + "{", StringComparison.OrdinalIgnoreCase))
            {
                // Locate opening '{' on this line (outside trailing comments) or immediately following whitespace/comments.
                int openBrace = -1;
                int scanEnd = commentIdx >= 0 ? lineStart + commentIdx : lineEnd;
                int sameLineBrace = text.IndexOf('{', lineStart, scanEnd - lineStart);
                if (sameLineBrace >= 0)
                {
                    openBrace = sameLineBrace;
                }
                else
                {
                    int p = lineEnd;
                    while (p < text.Length)
                    {
                        if (char.IsWhiteSpace(text[p])) { p++; continue; }
                        if (text[p] == '/' && p + 1 < text.Length && text[p + 1] == '/')
                        {
                            int nl = text.IndexOf('\n', p + 2);
                            p = nl < 0 ? text.Length : nl + 1;
                            continue;
                        }
                        if (text[p] == '/' && p + 1 < text.Length && text[p + 1] == '*')
                        {
                            int ec = text.IndexOf("*/", p + 2, StringComparison.Ordinal);
                            p = ec < 0 ? text.Length : ec + 2;
                            continue;
                        }
                        if (text[p] == '{')
                        {
                            openBrace = p;
                        }
                        break;
                    }
                }

                if (openBrace >= 0)
                {
                    {
                        int depth = 0;
                        bool inQuotes = false;
                        for (int i = openBrace; i < text.Length; i++)
                        {
                            char ch = text[i];
                            if (!inQuotes && ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
                            {
                                int nl = text.IndexOf('\n', i + 2);
                                i = nl < 0 ? text.Length - 1 : nl;
                                continue;
                            }

                            if (!inQuotes && ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
                            {
                                int endComment = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                                i = endComment < 0 ? text.Length - 1 : endComment + 1;
                                continue;
                            }

                            if (ch == '"' && (i == 0 || text[i - 1] != '\\'))
                            {
                                inQuotes = !inQuotes;
                                continue;
                            }

                            if (inQuotes) continue;
                            if (ch == '{') depth++;
                            else if (ch == '}')
                            {
                                depth--;
                                if (depth == 0)
                                {
                                    matched++;
                                    if (matched == occurrence)
                                    {
                                        blockStart = lineStart;
                                        // Place innerEnd at the start of the line holding '}' (preserving closing brace indentation).
                                        int closeLineStart = text.LastIndexOf('\n', i);
                                        innerEnd = closeLineStart >= openBrace ? closeLineStart + 1 : i;
                                        blockEnd = i + 1;
                                        return true;
                                    }

                                    break;
                                }
                            }
                        }
                    }
                }
            }

            lineStart = lineEnd < text.Length ? lineEnd + 1 : text.Length;
        }

        return false;
    }

    /// <summary>
    /// Finds a <c>begin &lt;Type&gt; ... end</c> block in a PoE <c>.ui</c> layout matched either by
    /// control id (e.g. <c>my_panel</c> or <c>id = my_panel;</c>) or by header (<c>begin Frame</c>).
    /// </summary>
    private static bool TryFindUiBlock(string text, string selector, int occurrence, out int blockStart, out int innerEnd, out int blockEnd)
    {
        blockStart = -1;
        innerEnd = -1;
        blockEnd = -1;

        string trimmed = selector.Trim();
        var lines = SplitLineOffsets(text);
        var openStack = new Stack<(int LineIdx, int StartOffset, string Header, string? DirectId)>();
        var blocks = new List<(int StartOffset, int CloseLineStart, int EndOffset, string Header, string? DirectId)>();

        for (int i = 0; i < lines.Count; i++)
        {
            var (start, end, content) = lines[i];
            string clean = StripUiLineComment(content).Trim();
            if (clean.StartsWith("begin ", StringComparison.Ordinal))
            {
                openStack.Push((i, start, clean, null));
            }
            else if (clean.Equals("end", StringComparison.Ordinal))
            {
                if (openStack.Count > 0)
                {
                    var top = openStack.Pop();
                    blocks.Add((top.StartOffset, start, end, top.Header, top.DirectId));
                }
            }
            else if (openStack.Count > 0 && clean.StartsWith("id", StringComparison.OrdinalIgnoreCase))
            {
                int eq = clean.IndexOf('=');
                if (eq > 0 && clean[..eq].Trim().Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    string idVal = clean[(eq + 1)..].Trim().TrimEnd(';').Trim();
                    var top = openStack.Pop();
                    if (top.DirectId is null)
                    {
                        top = top with { DirectId = idVal };
                    }

                    openStack.Push(top);
                }
            }
        }

        // Order blocks by opening offset so occurrence=1 selects the earliest block in file order.
        blocks.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));

        int matched = 0;
        foreach (var b in blocks)
        {
            bool isMatch =
                b.Header.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (b.DirectId is not null &&
                 (b.DirectId.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                  $"id = {b.DirectId};".Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                  $"id = {b.DirectId}".Equals(trimmed, StringComparison.OrdinalIgnoreCase)));

            if (isMatch)
            {
                matched++;
                if (matched == occurrence)
                {
                    blockStart = b.StartOffset;
                    innerEnd = b.CloseLineStart;
                    blockEnd = b.EndOffset;
                    return true;
                }
            }
        }

        return false;
    }

    private static void ValidateStructuralBalance(string virtualPath, string lfText)
    {
        string ext = Path.GetExtension(virtualPath);
        if (ext.Equals(".ui", StringComparison.OrdinalIgnoreCase))
        {
            int depth = 0;
            foreach (string rawLine in lfText.Split('\n'))
            {
                string clean = StripUiLineComment(rawLine).Trim();
                if (clean.StartsWith("begin ", StringComparison.Ordinal))
                {
                    depth++;
                }
                else if (clean.Equals("end", StringComparison.Ordinal))
                {
                    depth--;
                    if (depth < 0)
                    {
                        throw new InvalidDataException($"Patched UI file '{virtualPath}' has unmatched 'end' block.");
                    }
                }
            }

            if (depth != 0)
            {
                throw new InvalidDataException($"Patched UI file '{virtualPath}' has {depth} unclosed 'begin' block(s).");
            }
        }
        else if (ext.Equals(".ot", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".ao", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".act", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".it", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".otc", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".aoc", StringComparison.OrdinalIgnoreCase))
        {
            int depth = 0;
            bool inQuotes = false;
            for (int i = 0; i < lfText.Length; i++)
            {
                char ch = lfText[i];
                if (!inQuotes && ch == '/' && i + 1 < lfText.Length && lfText[i + 1] == '/')
                {
                    int nl = lfText.IndexOf('\n', i + 2);
                    i = nl < 0 ? lfText.Length - 1 : nl;
                    continue;
                }

                if (!inQuotes && ch == '/' && i + 1 < lfText.Length && lfText[i + 1] == '*')
                {
                    int endComment = lfText.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = endComment < 0 ? lfText.Length - 1 : endComment + 1;
                    continue;
                }

                if (ch == '"' && (i == 0 || lfText[i - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (inQuotes) continue;
                if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth < 0)
                    {
                        throw new InvalidDataException($"Patched PoE asset '{virtualPath}' has unmatched '}}' brace.");
                    }
                }
            }

            if (depth != 0)
            {
                throw new InvalidDataException($"Patched PoE asset '{virtualPath}' has {depth} unclosed '{{' brace(s).");
            }
        }
    }

    /// <summary>
    /// Validates and normalizes a relative PoE virtual path, rejecting rooted paths, drive specifiers,
    /// control characters, and <c>..</c>/<c>.</c> traversal segments.
    /// </summary>
    public static string ValidateAndNormalizeSafeVirtualPath(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new InvalidDataException("Text patch target virtual path cannot be empty.");
        }

        string trimmed = virtualPath.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || trimmed.Contains(':') || trimmed.Any(c => c < 0x20))
        {
            throw new InvalidDataException($"Unsafe rooted or malformed virtual path '{virtualPath}'.");
        }

        string normalized = trimmed.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        if (segments.Length == 0 || segments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".."))
        {
            throw new InvalidDataException($"Unsafe virtual path '{virtualPath}' contains empty or traversal segments.");
        }

        return string.Join('/', segments);
    }

    private static List<(int Start, int End, string Content)> SplitLineOffsets(string text)
    {
        var result = new List<(int, int, string)>();
        int pos = 0;
        while (pos <= text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            if (nl < 0)
            {
                result.Add((pos, text.Length, text[pos..]));
                break;
            }

            result.Add((pos, nl, text[pos..nl]));
            pos = nl + 1;
            if (pos == text.Length)
            {
                break;
            }
        }

        return result;
    }

    private static string StripUiLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && line[i] == '/' && line[i + 1] == '/')
            {
                return line[..i];
            }
        }

        return line;
    }

    private static string NormalizeToLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
}
