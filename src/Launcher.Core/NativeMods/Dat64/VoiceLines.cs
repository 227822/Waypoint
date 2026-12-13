using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// A new voice line for an existing NPC, declared in a <c>.datpatch.json</c> <c>voiceLines</c> list.
/// It becomes one <c>NPCTextAudio</c> row whose content-row-map key is <see cref="Id"/>; the server plays it with
/// <c>InstanceNpcs.TextAudio</c> (0x01c7) using that row index.
/// </summary>
public sealed record VoiceLineSpec
{
    /// <summary>New unique <c>NPCTextAudio.Id</c>; also the append entry key (<c>$ref:NPCTextAudio:&lt;Id&gt;</c>).</summary>
    public string Id { get; init; } = "";

    /// <summary>Stock <c>NPCs.Id</c> of the speaker, e.g. <c>Metadata/NPC/Act1/Nessa</c>.</summary>
    public string Npc { get; init; } = "";

    /// <summary>Virtual path of the mod's <c>.ogg</c>, e.g. <c>Audio/Dialogue/NPC/Nessa/Mods/my-mod/Greeting.ogg</c>.</summary>
    public string File { get; init; } = "";

    /// <summary>Chat text shown with the line (empty for none).</summary>
    public string Text { get; init; } = "";
}

/// <summary>
/// Expands <see cref="DatPatchDocument.VoiceLines"/> into <c>NPCTextAudio</c> appends cloned from a stock line of the same NPC.
/// </summary>
/// <remarks>
/// The client plays dialogue files through the FMOD event chosen from the file's folder (game function at
/// 0x1429C5A20 in 3.29.3d), and mods cannot add events. A file therefore only plays if the NPC already has a stock
/// line whose file maps to the same event; that stock line is also the clone template (portrait, flags, timings).
/// Only stock NPCs and stock lines are considered.
/// </remarks>
public static class VoiceLineExpander
{
    private const string TableName = "NPCTextAudio";

    /// <summary>Returns <paramref name="doc"/> with its voice lines turned into <c>NPCTextAudio</c> append entries.</summary>
    public static DatPatchDocument Expand(DatPatchDocument doc, IDat64Source source, Dat64SchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.VoiceLines.Count == 0)
        {
            return doc;
        }

        Dat64TableSchema ntaSchema = registry.GetRequiredTable(TableName);
        Dat64TableSchema npcSchema = registry.GetRequiredTable("NPCs");
        Dat64Table nta = ReadStock(source, ntaSchema, doc.ModId);
        Dat64Table npcs = ReadStock(source, npcSchema, doc.ModId);
        int idOffset = Offset(ntaSchema, "Id");
        int monoOffset = Offset(ntaSchema, "Mono_AudioFile");
        int stereoOffset = Offset(ntaSchema, "Stereo_AudioFile");
        int npcsOffset = Offset(ntaSchema, "NPCs");
        int npcIdOffset = npcSchema.PrimaryIdColumn?.Offset ?? Offset(npcSchema, "Id");

        var appends = new List<DatAppendEntry>();
        foreach (VoiceLineSpec? line in doc.VoiceLines)
        {
            string context = $"mod '{doc.ModId}'";
            if (line is null)
            {
                throw new InvalidOperationException($"Voice line entry must be an object with 'id', 'npc' and 'file' ({context}).");
            }

            if (ShapeProblem(line) is { } problem)
            {
                throw new InvalidOperationException($"Voice line '{line.Id}' {problem} ({context}).");
            }

            string id = line.Id.Trim();
            string npc = line.Npc.Trim();
            string file = NormalizeFile(line.File);
            string eventKey = DialogueEventKey(file)!;
            context = $"voice line '{id}' in {context}";

            if (nta.FindRowByString(idOffset, id, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidOperationException($"NPCTextAudio already has a stock row with Id '{id}' ({context}).");
            }

            int npcRow = npcs.FindRowByString(npcIdOffset, npc, StringComparison.OrdinalIgnoreCase);
            if (npcRow < 0)
            {
                throw new InvalidOperationException($"Unknown NPC '{npc}': no stock NPCs row has that Id ({context}).");
            }

            int template = -1;
            var npcFolders = new SortedDictionary<string, string>(StringComparer.Ordinal); // event key -> a stock folder, as written
            for (int r = 0; r < nta.RowCount && template < 0; r++)
            {
                if (!nta.ReadForeignRowArray(r, npcsOffset).Contains((ulong)npcRow))
                {
                    continue;
                }

                foreach (string stockFile in new[] { nta.ReadString(r, monoOffset), nta.ReadString(r, stereoOffset) })
                {
                    string? stockKey = DialogueEventKey(stockFile);
                    if (stockKey is null)
                    {
                        continue;
                    }

                    string stockPath = NormalizeFile(stockFile);
                    npcFolders.TryAdd(stockKey, stockPath[..(stockPath.LastIndexOf('/') + 1)]);
                    if (stockKey == eventKey)
                    {
                        template = r;
                    }
                }
            }

            if (template < 0)
            {
                string known = npcFolders.Count == 0 ? "none" : string.Join(", ", npcFolders.Values);
                throw new InvalidOperationException(
                    $"Voice line file '{line.File}' would play through FMOD event 'event:/{eventKey}', which no stock line of '{npc}' uses, " +
                    $"so the client would not play it. Put the file in a folder the NPC already uses ({known}) ({context}).");
            }

            appends.Add(new DatAppendEntry
            {
                Key = id,
                CloneFromRow = template,
                Fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = JsonSerializer.SerializeToElement(id),
                    ["Text"] = JsonSerializer.SerializeToElement(line.Text ?? ""),
                    ["Mono_AudioFile"] = JsonSerializer.SerializeToElement(file),
                    ["Stereo_AudioFile"] = JsonSerializer.SerializeToElement(""),
                    ["HasStereo"] = JsonSerializer.SerializeToElement(false),
                    ["Video"] = JsonSerializer.SerializeToElement(""),
                    ["NPCs"] = JsonSerializer.SerializeToElement(new[] { npcRow }),
                    // not inherited from the template: a class-only or cooldown-sharing stock line would restrict the new one
                    ["Characters"] = JsonSerializer.SerializeToElement(Array.Empty<int>()),
                    ["Cooldown"] = JsonSerializer.SerializeToElement(Array.Empty<int>()),
                },
            });
        }

        var tables = new Dictionary<string, DatTablePatch>(doc.Tables, StringComparer.OrdinalIgnoreCase);
        tables[TableName] = tables.TryGetValue(TableName, out DatTablePatch? existing) && existing is not null
            ? existing with { Append = [.. existing.Append, .. appends] }
            : new DatTablePatch { Append = appends };
        return doc with { Tables = tables, VoiceLines = [] };
    }

    /// <summary>
    /// What is wrong with a voice line without looking at stock data (null entry, missing <c>id</c>/<c>npc</c>/<c>file</c>, not an
    /// <c>.ogg</c>, not a plain relative path under <c>Audio/Dialogue/</c>), or <see langword="null"/>.
    /// Used by the merge, Waypoint package validation, and <c>nativemods validate</c> (<c>DAT032</c>).
    /// </summary>
    public static string? ShapeProblem(VoiceLineSpec? line)
    {
        if (line is null)
        {
            return "must be an object with 'id', 'npc' and 'file'";
        }

        if (string.IsNullOrWhiteSpace(line.Id) || string.IsNullOrWhiteSpace(line.Npc) || string.IsNullOrWhiteSpace(line.File))
        {
            return "needs 'id', 'npc' and 'file'";
        }

        string rawFile = line.File.Trim();
        if (rawFile.StartsWith('/') || rawFile.StartsWith('\\'))
        {
            return $"file '{line.File}' is not a plain relative path";
        }

        string file = NormalizeFile(rawFile);
        if (file.Contains(':', StringComparison.Ordinal) || file.Split('/').Any(s => s is "" or "." or ".."))
        {
            return $"file '{line.File}' is not a plain relative path";
        }

        if (!file.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
        {
            return $"file '{line.File}' must be an .ogg";
        }

        return DialogueEventKey(file) is null ? $"file '{line.File}' must be under 'Audio/Dialogue/'" : null;
    }

    /// <summary>
    /// Folder key of the FMOD event the client uses for a dialogue file, or <see langword="null"/> outside <c>Audio/Dialogue/</c>.
    /// <c>Audio/Dialogue/NPC/&lt;Name&gt;/…</c> and <c>Audio/Dialogue/Character/&lt;Name&gt;/…</c> share one event per name;
    /// any other folder (including <c>NPC/BetrayalLeague</c>, which the client special-cases) is compared whole, which is stricter.
    /// </summary>
    public static string? DialogueEventKey(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string p = NormalizeFile(path).ToLowerInvariant();
        if (!p.StartsWith("audio/dialogue/", StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = p.Split('/');
        if (parts.Length >= 5 && parts[2] is "npc" or "character" && parts[3] != "betrayalleague")
        {
            return $"dialogue/{parts[2]}/{parts[3]}";
        }

        return p["audio/".Length..p.LastIndexOf('/')];
    }

    private static string NormalizeFile(string file) => file.Trim().Replace('\\', '/').TrimStart('/');

    private static int Offset(Dat64TableSchema schema, string column) =>
        schema.TryResolveColumn(column, out Dat64ColumnSchema? col) && col is not null
            ? col.Offset
            : throw new InvalidOperationException($"Schema for '{schema.Name}' has no column '{column}'.");

    private static Dat64Table ReadStock(IDat64Source source, Dat64TableSchema schema, string modId)
    {
        if (!source.TryReadTable(schema.Name, out byte[] bytes))
        {
            throw new FileNotFoundException($"Voice lines in mod '{modId}' need the stock table 'Data/{schema.Name}.datc64'.", $"Data/{schema.Name}.datc64");
        }

        Dat64Table table = Dat64Table.Parse(bytes);
        if (table.RowStride != schema.RowStride)
        {
            throw new InvalidDataException(
                $"Stock table 'Data/{schema.Name}.datc64' has row stride {table.RowStride}, expected {schema.RowStride} for mod '{modId}'.");
        }

        return table;
    }
}
