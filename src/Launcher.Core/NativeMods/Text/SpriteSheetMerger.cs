using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Text;

/// <summary>
/// A single sprite definition row in Path of Exile 3.29's <c>art/uiimages1.txt</c>:
/// <c>"&lt;Name&gt;" "&lt;TexturePath&gt;" &lt;X1&gt; &lt;Y1&gt; &lt;X2&gt; &lt;Y2&gt;</c>.
/// </summary>
public sealed record SpriteSheetEntry(
    string Name,
    string TexturePath,
    int X1,
    int Y1,
    int X2,
    int Y2);

/// <summary>
/// Declarative sprite sheet additions contributed by a single mod.
/// </summary>
public sealed record ModSpriteSheetPatch(
    string ModId,
    IReadOnlyList<SpriteSheetEntry> Sprites);

/// <summary>
/// A duplicate sprite name collision detected across mods or against stock <c>art/uiimages1.txt</c>.
/// </summary>
public sealed record SpriteSheetConflict(
    string SpriteName,
    string ModA,
    string ModB,
    string Message);

/// <summary>
/// Deterministic result of merging multiple mods' sprite definitions into <c>art/uiimages1.txt</c>.
/// </summary>
public sealed record SpriteSheetMergeResult(
    byte[] EncodedBytes,
    IReadOnlyList<SpriteSheetEntry> Entries,
    int StockEntryCount,
    int AddedEntryCount,
    string Sha256);

/// <summary>
/// Multi-mod declarative sprite sheet merger for Path of Exile 3.29's <c>art/uiimages1.txt</c>.
/// Always emits strictly <b>BOM-less UTF-16LE with CRLF line endings</b> (matching stock 3.29.3d)
/// and detects duplicate sprite name collisions across mods.
/// </summary>
public static class SpriteSheetMerger
{
    /// <summary>Canonical virtual path of PoE 3.29's UI sprite sheet atlas index.</summary>
    public const string UiImagesVirtualPath = "art/uiimages1.txt";

    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    /// <summary>
    /// Parses a binary <c>art/uiimages1.txt</c> payload (UTF-16LE without BOM, UTF-16LE/BE with BOM, or UTF-8).
    /// </summary>
    public static IReadOnlyList<SpriteSheetEntry> Parse(ReadOnlySpan<byte> rawBytes)
    {
        if (rawBytes.IsEmpty)
        {
            return [];
        }

        string text = DecodeAuto(rawBytes);
        return ParseText(text);
    }

    /// <summary>
    /// Parses decoded <c>art/uiimages1.txt</c> text into strongly-typed <see cref="SpriteSheetEntry"/> rows.
    /// </summary>
    public static IReadOnlyList<SpriteSheetEntry> ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = text.TrimStart('\uFEFF');
        var entries = new List<SpriteSheetEntry>();

        string[] lines = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            entries.Add(ParseLine(line, i + 1));
        }

        return entries;
    }

    /// <summary>
    /// Validates that <paramref name="bytes"/> strictly conforms to PoE 3.29's <c>art/uiimages1.txt</c>
    /// wire encoding: UTF-16LE with <b>NO BOM</b> and <b>CRLF</b> (<c>\r\n</c>) line endings.
    /// </summary>
    public static void ValidateEncodingNoBomCrlf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            throw new InvalidDataException("art/uiimages1.txt must NOT contain a UTF-16 BOM.");
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            throw new InvalidDataException("art/uiimages1.txt must NOT contain a UTF-8 BOM.");
        }

        if ((bytes.Length & 1) != 0)
        {
            throw new InvalidDataException($"art/uiimages1.txt byte length ({bytes.Length}) must be even for UTF-16LE.");
        }

        string decoded = Utf16LeNoBom.GetString(bytes);
        for (int i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] == '\n' && (i == 0 || decoded[i - 1] != '\r'))
            {
                throw new InvalidDataException("art/uiimages1.txt contains bare LF line endings; CRLF (\\r\\n) is required.");
            }
        }
    }

    /// <summary>
    /// Detects duplicate sprite names across mods (and optionally against stock entries when
    /// <paramref name="allowOverrideStock"/> is <see langword="false"/>).
    /// </summary>
    public static IReadOnlyList<SpriteSheetConflict> DetectConflicts(
        IEnumerable<ModSpriteSheetPatch> modPatches,
        IReadOnlyList<SpriteSheetEntry>? stockEntries = null,
        bool allowOverrideStock = false)
    {
        ArgumentNullException.ThrowIfNull(modPatches);

        var conflicts = new List<SpriteSheetConflict>();
        var stockNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stockEntries is not null)
        {
            foreach (SpriteSheetEntry entry in stockEntries)
            {
                stockNames.Add(entry.Name);
            }
        }

        var modOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModSpriteSheetPatch mod in modPatches.OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase))
        {
            foreach (SpriteSheetEntry sprite in mod.Sprites)
            {
                if (string.IsNullOrWhiteSpace(sprite.Name))
                {
                    continue;
                }

                string key = sprite.Name.Trim();
                if (!allowOverrideStock && stockNames.Contains(key))
                {
                    conflicts.Add(new SpriteSheetConflict(
                        key,
                        "stock",
                        mod.ModId,
                        $"Sprite '{key}' declared by mod '{mod.ModId}' collides with an existing stock art/uiimages1.txt entry."));
                }

                if (modOwners.TryGetValue(key, out string? priorMod))
                {
                    conflicts.Add(new SpriteSheetConflict(
                        key,
                        priorMod,
                        mod.ModId,
                        $"Duplicate sprite name '{key}' declared by both '{priorMod}' and '{mod.ModId}'."));
                }
                else
                {
                    modOwners[key] = mod.ModId;
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// Deterministically merges multiple mods' sprite definitions on top of optional stock <c>art/uiimages1.txt</c> bytes,
    /// encoding the result as strictly BOM-less UTF-16LE CRLF and optionally writing
    /// <c>&lt;outputMergedCacheDir&gt;/art/uiimages1.txt</c>.
    /// </summary>
    public static SpriteSheetMergeResult Merge(
        ReadOnlySpan<byte> stockUiImagesBytes,
        IReadOnlyList<ModSpriteSheetPatch> modPatches,
        bool allowOverrideStock = false,
        string? outputMergedCacheDir = null)
    {
        ArgumentNullException.ThrowIfNull(modPatches);

        IReadOnlyList<SpriteSheetEntry> stockEntries = Parse(stockUiImagesBytes);

        // Validate every candidate mod entry before merging.
        List<ModSpriteSheetPatch> orderedMods = modPatches
            .OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (ModSpriteSheetPatch mod in orderedMods)
        {
            if (string.IsNullOrWhiteSpace(mod.ModId))
            {
                throw new InvalidOperationException("ModSpriteSheetPatch must specify a non-empty ModId.");
            }

            foreach (SpriteSheetEntry sprite in mod.Sprites)
            {
                ValidateEntry(sprite, mod.ModId);
            }
        }

        IReadOnlyList<SpriteSheetConflict> conflicts = DetectConflicts(orderedMods, stockEntries, allowOverrideStock);
        if (conflicts.Count > 0)
        {
            throw new InvalidOperationException(
                $"Sprite sheet merge failed with {conflicts.Count} duplicate sprite conflict(s): " +
                string.Join("; ", conflicts.Select(c => c.Message)));
        }

        var merged = new List<SpriteSheetEntry>(stockEntries.Count + orderedMods.Sum(m => m.Sprites.Count));
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (SpriteSheetEntry stock in stockEntries)
        {
            indexByName.TryAdd(stock.Name, merged.Count);
            merged.Add(stock);
        }

        int addedCount = 0;
        foreach (ModSpriteSheetPatch mod in orderedMods)
        {
            foreach (SpriteSheetEntry sprite in mod.Sprites)
            {
                SpriteSheetEntry normalized = new(
                    sprite.Name.Trim(),
                    sprite.TexturePath.Trim().Replace('\\', '/'),
                    sprite.X1,
                    sprite.Y1,
                    sprite.X2,
                    sprite.Y2);

                if (indexByName.TryGetValue(normalized.Name, out int existingIdx))
                {
                    merged[existingIdx] = normalized;
                }
                else
                {
                    indexByName[normalized.Name] = merged.Count;
                    merged.Add(normalized);
                    addedCount++;
                }
            }
        }

        byte[] encoded = EncodeNoBomUtf16LeCrlf(merged);
        ValidateEncodingNoBomCrlf(encoded);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(encoded));

        if (!string.IsNullOrWhiteSpace(outputMergedCacheDir))
        {
            string outPath = Path.Combine(outputMergedCacheDir, "art", "uiimages1.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, encoded);
        }

        return new SpriteSheetMergeResult(encoded, merged, stockEntries.Count, addedCount, sha256);
    }

    /// <summary>
    /// Encodes a list of <see cref="SpriteSheetEntry"/> records into PoE 3.29's exact
    /// BOM-less UTF-16LE CRLF <c>art/uiimages1.txt</c> wire format.
    /// </summary>
    public static byte[] EncodeNoBomUtf16LeCrlf(IReadOnlyList<SpriteSheetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sb = new StringBuilder(entries.Count * 96);
        var inv = CultureInfo.InvariantCulture;

        foreach (SpriteSheetEntry e in entries)
        {
            sb.Append('"').Append(e.Name).Append("\" \"")
                .Append(e.TexturePath).Append("\" ")
                .Append(e.X1.ToString(inv)).Append(' ')
                .Append(e.Y1.ToString(inv)).Append(' ')
                .Append(e.X2.ToString(inv)).Append(' ')
                .Append(e.Y2.ToString(inv)).Append("\r\n");
        }

        return Utf16LeNoBom.GetBytes(sb.ToString());
    }

    private static void ValidateEntry(SpriteSheetEntry sprite, string modId)
    {
        if (string.IsNullOrWhiteSpace(sprite.Name))
        {
            throw new InvalidOperationException($"Mod '{modId}' declared a sprite patch with an empty name.");
        }

        if (sprite.Name.IndexOfAny(['"', '\r', '\n']) >= 0)
        {
            throw new InvalidOperationException($"Mod '{modId}' sprite name '{sprite.Name}' contains forbidden quote or newline characters.");
        }

        if (string.IsNullOrWhiteSpace(sprite.TexturePath))
        {
            throw new InvalidOperationException($"Mod '{modId}' sprite '{sprite.Name}' has an empty texture path.");
        }

        if (sprite.TexturePath.IndexOfAny(['"', '\r', '\n']) >= 0)
        {
            throw new InvalidOperationException($"Mod '{modId}' sprite '{sprite.Name}' texture path contains forbidden characters.");
        }

        if (sprite.X1 < 0 || sprite.Y1 < 0 || sprite.X2 < sprite.X1 || sprite.Y2 < sprite.Y1)
        {
            throw new InvalidOperationException(
                $"Mod '{modId}' sprite '{sprite.Name}' has invalid coordinates ({sprite.X1}, {sprite.Y1}, {sprite.X2}, {sprite.Y2}).");
        }
    }

    private static SpriteSheetEntry ParseLine(string line, int lineNo)
    {
        int pos = 0;
        string name = ReadQuotedToken(line, ref pos, lineNo, "sprite name");
        SkipWhitespace(line, ref pos);
        string texturePath = ReadQuotedToken(line, ref pos, lineNo, "texture path");
        SkipWhitespace(line, ref pos);

        string[] coords = line[pos..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (coords.Length != 4 ||
            !int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x1) ||
            !int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y1) ||
            !int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x2) ||
            !int.TryParse(coords[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y2))
        {
            throw new InvalidDataException($"Invalid art/uiimages1.txt coordinate tuple on line {lineNo}: '{line}'.");
        }

        return new SpriteSheetEntry(name, texturePath, x1, y1, x2, y2);
    }

    private static string ReadQuotedToken(string line, ref int pos, int lineNo, string label)
    {
        if (pos >= line.Length || line[pos] != '"')
        {
            throw new InvalidDataException($"Expected opening quote for {label} on line {lineNo}: '{line}'.");
        }

        pos++;
        int start = pos;
        int end = line.IndexOf('"', start);
        if (end < 0)
        {
            throw new InvalidDataException($"Unterminated {label} quote on line {lineNo}: '{line}'.");
        }

        pos = end + 1;
        return line[start..end];
    }

    private static void SkipWhitespace(string line, ref int pos)
    {
        while (pos < line.Length && char.IsWhiteSpace(line[pos]))
        {
            pos++;
        }
    }

    internal static string DecodeAuto(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        if (bytes.Length >= 2 && (bytes.Length & 1) == 0 && bytes.IndexOf((byte)0) >= 0)
        {
            return Utf16LeNoBom.GetString(bytes);
        }

        return Encoding.UTF8.GetString(bytes);
    }
}
