using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Vfx;

/// <summary>
/// Validation report for a Path of Exile 3.29 VFX asset (<c>.pet</c>, <c>.epk</c>, or <c>.trl</c>).
/// </summary>
public sealed record VfxValidationResult(
    bool IsValid,
    string Format,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ReferencedMaterials)
{
    /// <summary>Quoted file paths referenced by <c>.epk</c> statements (<c>.ao</c>, <c>.pet</c>, <c>.trl</c>, ...);
    /// empty for <c>.pet</c> and <c>.trl</c>.</summary>
    public IReadOnlyList<string> ReferencedFiles { get; init; } = [];
}

/// <summary>
/// Represents one emitter block inside a Path of Exile 3.29 <c>.pet</c> particle system file.
/// </summary>
public sealed record PetEmitterBlock(
    string EmitterType,
    string MaterialPath,
    IReadOnlyList<KeyValuePair<string, string>> Properties);

/// <summary>
/// Represents a parsed Path of Exile 3.29 <c>.pet</c> particle system definition: an optional <c>version N</c> line
/// (<see cref="Version"/>, 0 when the file has none), the emitter count line, the emitter blocks, and an optional
/// trailing JSON block (<c>{"gpu_emitters": [...]}</c>) kept in <see cref="GpuJson"/>.
/// </summary>
public sealed record PetDocument(
    int Version,
    IReadOnlyList<PetEmitterBlock> Emitters)
{
    /// <summary>The trailing JSON object (<c>{"gpu_emitters": [...]}</c>), or <see langword="null"/> when the file has
    /// none. The writer checks that it is a JSON object with at least one member.</summary>
    public string? GpuJson { get; init; }
}

/// <summary>
/// Represents a single render pass inside a Path of Exile 3.29 <c>.epk</c> effect pack JSON payload.
/// </summary>
public sealed record EpkRenderPass(
    bool IsMain,
    string Type,
    string Filename,
    IReadOnlyDictionary<string, object?>? ExtraFields = null);

/// <summary>
/// Represents one statement line of a Path of Exile 3.29 <c>.epk</c> effect pack, such as
/// <c>AttachedObject "&lt;root&gt;" "Metadata/.../x.ao"</c> or <c>ParticleEffect "grp_*" "Metadata/.../x.pet"</c>.
/// <see cref="Arguments"/> is the rest of the line as written (quotes kept). A statement continued on following lines
/// (lines that start with a quote) is read as one statement and written back on one line.
/// </summary>
public sealed record EpkStatement(
    string Keyword,
    string Arguments);

/// <summary>
/// Represents a parsed Path of Exile 3.29 <c>.epk</c> effect pack definition: statement lines and an optional
/// <c>RenderPasses</c> JSON block.
/// </summary>
public sealed record EpkDocument(
    string HeaderKeyword,
    IReadOnlyList<EpkRenderPass> Passes)
{
    /// <summary>The statement lines, in file order. <see cref="HeaderKeyword"/> is <c>RenderPasses</c> when the file has
    /// a render pass block and empty otherwise.</summary>
    public IReadOnlyList<EpkStatement> Statements { get; init; } = [];
}

/// <summary>
/// Represents one trail block inside a Path of Exile 3.29 <c>.trl</c> ribbon/trail definition.
/// </summary>
public sealed record TrlTrailBlock(
    string MaterialPath,
    IReadOnlyList<KeyValuePair<string, string>> Properties);

/// <summary>
/// Represents a parsed Path of Exile 3.29 <c>.trl</c> trail effect definition: the trail count line, an optional
/// <c>version N</c> line (<see cref="Version"/>, 0 when the file has none), the trail blocks, and an optional trailing
/// JSON block (<c>{"gpu_emitters": [...]}</c>) kept in <see cref="GpuJson"/>.
/// </summary>
public sealed record TrlDocument(
    int Version,
    IReadOnlyList<TrlTrailBlock> Trails)
{
    /// <summary>The trailing JSON object, or <see langword="null"/> when the file has none.</summary>
    public string? GpuJson { get; init; }
}

/// <summary>
/// Pure-C# parser, validator, and UTF-16LE BOM+CRLF writer for Path of Exile 3.29.3d VFX assets:
/// <c>.pet</c> (particle emitters), <c>.epk</c> (effect packs), and <c>.trl</c> (ribbon trails).
/// The game's files are UTF-16LE with a BOM (<c>FF FE</c>). The writer uses CRLF; the reader also accepts bare LF,
/// which the game's own files use in their JSON blocks and sometimes throughout.
/// </summary>
public static class VfxAssetParser
{
    private static readonly Encoding Utf16LeWithBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
    // Relaxed escaping keeps non-ASCII text and '<' as written instead of \uXXXX escapes.
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Some of the game's own JSON blocks end an array with a trailing comma.
    private static readonly JsonDocumentOptions GameJsonOptions = new() { AllowTrailingCommas = true };

    // Every emitter type and .epk statement keyword found in the 3.29.3d client's .pet and .epk files.
    private static readonly HashSet<string> KnownEmitterTypes = new(StringComparer.Ordinal)
    {
        "PointEmitter", "LineEmitter", "CylinderEmitter", "CircleEmitter", "SphereEmitter", "AxisAlignedBoxEmitter",
        "SphereSurfaceEmitter", "CircleAxisEmitter", "CylinderAxisEmitter", "CameraFrustumPlaneEmitter",
    };

    private static readonly HashSet<string> KnownEpkKeywords = new(StringComparer.Ordinal)
    {
        "ParticleEffect", "TrailEffect", "AttachedObject", "AttachedObjectEx", "AttachedObjectBoneIndex",
        "ChildAttachedObject", "ParentOnlyEffects", "ApplyToAllPasses", "FadeDurations", "HideFirstPassAfterDelay",
        "HideFirstPassAfterDelayForDuration", "HideFirstPassUsingEPKParameter", "HideFirstPassUsingTimelineParameter",
        "HideFirstPassUsingDynamicParameter", "PlayMiscEffectPackOnBegin", "PlayMiscEffectPackOnEnd",
        "PlayMiscEffectPackAfterDelay",
    };

    #region .pet (Particle System)

    /// <summary>Parses a <c>.pet</c> particle system file from raw bytes.</summary>
    public static PetDocument ParsePet(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        string text = DecodeVfxText(bytes, ".pet", requireStrictEncoding, out List<string> encErrors);
        if (requireStrictEncoding && encErrors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", encErrors));
        }

        return ParsePetText(text);
    }

    /// <summary>Parses a <c>.pet</c> particle system document from decoded text.</summary>
    /// <exception cref="InvalidDataException">The text is not a .pet the client loads; among others when the emitter
    /// count line differs from the number of emitter blocks (the client stalls for minutes loading such a file).</exception>
    public static PetDocument ParsePetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = SplitLines(text);
        int idx = SkipBlankAndCommentLines(lines, 0);
        if (idx >= lines.Length)
        {
            throw new InvalidDataException("Empty .pet document (missing emitter count line).");
        }

        int version = 0;
        if (lines[idx].Trim().StartsWith("version", StringComparison.OrdinalIgnoreCase))
        {
            version = ParseVersionLine(lines[idx], ".pet");
            idx = SkipBlankAndCommentLines(lines, idx + 1);
        }

        string countLine = idx < lines.Length ? lines[idx].Trim() : string.Empty;
        if (!int.TryParse(countLine, NumberStyles.None, CultureInfo.InvariantCulture, out int declaredCount))
        {
            throw new InvalidDataException(
                $"Invalid .pet emitter count line '{countLine}' (expected the number of emitter blocks, such as '1').");
        }

        idx++;
        var emitters = new List<PetEmitterBlock>();
        string? gpuJson = null;

        while (idx < lines.Length)
        {
            idx = SkipBlankAndCommentLines(lines, idx);
            if (idx >= lines.Length)
            {
                break;
            }

            if (lines[idx].Trim() != "{")
            {
                throw new InvalidDataException($"Expected '{{' to start .pet emitter block at line {idx + 1}, found '{lines[idx].Trim()}'.");
            }

            if (gpuJson is not null)
            {
                throw new InvalidDataException($"Block at line {idx + 1} follows the JSON block; the JSON block must come last in a .pet document.");
            }

            if (IsJsonBlock(lines, idx))
            {
                (gpuJson, idx) = ExtractJsonBlock(lines, idx, ".pet");
                continue;
            }

            (List<string> blockLines, int nextIdx) = ExtractBraceBlock(lines, idx, ".pet");
            idx = nextIdx;

            string emitterType = string.Empty;
            string materialPath = string.Empty;
            var props = new List<KeyValuePair<string, string>>();

            foreach (string rawLine in blockLines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                if (emitterType.Length == 0 && !trimmed.StartsWith('"') && !trimmed.Contains(' ') && !trimmed.Contains('\t'))
                {
                    emitterType = trimmed;
                    continue;
                }

                if (materialPath.Length == 0 && trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length >= 2)
                {
                    materialPath = trimmed[1..^1];
                    continue;
                }

                (string key, string val) = SplitKeyValue(trimmed);
                props.Add(new KeyValuePair<string, string>(key, val));
            }

            emitters.Add(new PetEmitterBlock(emitterType, materialPath, props));
        }

        if (declaredCount != emitters.Count)
        {
            throw new InvalidDataException(
                $".pet emitter count line says {declaredCount} but the file has {emitters.Count} emitter block(s); " +
                "the client stalls for minutes loading such a file.");
        }

        return new PetDocument(version, emitters) { GpuJson = gpuJson };
    }

    /// <summary>Validates raw <c>.pet</c> bytes (UTF-16LE BOM, version line, emitter count, blocks, emitter types,
    /// material paths).</summary>
    public static VfxValidationResult ValidatePet(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var materials = new List<string>();

        string text = DecodeVfxText(bytes, ".pet", requireStrictEncoding, out List<string> encErrors);
        errors.AddRange(encErrors);

        try
        {
            PetDocument doc = ParsePetText(text);
            if (doc.Version != 0 && doc.Version is < 2 or > 5)
            {
                warnings.Add($".pet 'version {doc.Version}' is not one the game's own .pet files use (2 to 5).");
            }

            if (doc.Emitters.Count == 0 && doc.GpuJson is null)
            {
                warnings.Add(".pet file contains no emitter blocks (it draws nothing).");
            }

            for (int i = 0; i < doc.Emitters.Count; i++)
            {
                PetEmitterBlock e = doc.Emitters[i];
                if (string.IsNullOrWhiteSpace(e.EmitterType))
                {
                    errors.Add($".pet emitter[{i}] is missing an emitter type identifier.");
                }
                else if (!KnownEmitterTypes.Contains(e.EmitterType))
                {
                    errors.Add($".pet emitter[{i}] type '{e.EmitterType}' is not one the game's own .pet files use " +
                               "(the client fails with 'Emitter type incorrect' and stalls).");
                }

                if (string.IsNullOrWhiteSpace(e.MaterialPath))
                {
                    warnings.Add($".pet emitter[{i}] ('{e.EmitterType}') does not declare a quoted .mat material path.");
                }
                else
                {
                    materials.Add(e.MaterialPath);
                    if (!e.MaterialPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add($".pet emitter[{i}] material path '{e.MaterialPath}' does not end with '.mat'.");
                    }
                }
            }
        }
        catch (InvalidDataException ex)
        {
            errors.Add(ex.Message);
        }

        return new VfxValidationResult(errors.Count == 0, "pet", errors, warnings, materials);
    }

    /// <summary>Serializes a <see cref="PetDocument"/> as strict PoE 3.29 UTF-16LE BOM + CRLF bytes.</summary>
    /// <exception cref="ArgumentException">An emitter type the game's files never use, or a field that would not read
    /// back the same way (a key with whitespace or <c>=</c>, a quoted or <c>//</c> key, unbalanced <c>{</c>/<c>}</c>
    /// lines, a line break, a value starting with <c>=</c>, a quote in a material path, a bad <c>GpuJson</c>).</exception>
    public static byte[] WritePet(PetDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(doc), "PetDocument.Version must be 0 (no 'version' line) or positive.");
        }

        var sb = new StringBuilder();
        if (doc.Version > 0)
        {
            sb.Append("version ").Append(doc.Version.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        sb.Append(doc.Emitters.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (PetEmitterBlock emitter in doc.Emitters)
        {
            if (!KnownEmitterTypes.Contains(emitter.EmitterType))
            {
                throw new ArgumentException(
                    $"PetEmitterBlock.EmitterType '{emitter.EmitterType}' is not one the game's own .pet files use (the client fails with 'Emitter type incorrect').",
                    nameof(doc));
            }

            RequireNoQuoteOrNewline(emitter.MaterialPath, "PetEmitterBlock.MaterialPath");
            RequireProperties(emitter.Properties, "PetEmitterBlock.Properties", rejectMaterialKey: false);
            sb.Append("{\r\n");
            sb.Append('\t').Append(emitter.EmitterType).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(emitter.MaterialPath))
            {
                sb.Append("\t\"").Append(emitter.MaterialPath).Append("\"\r\n");
            }

            foreach (var (key, value) in emitter.Properties)
            {
                if (string.IsNullOrEmpty(value))
                {
                    sb.Append('\t').Append(key).Append("\r\n");
                }
                else
                {
                    sb.Append('\t').Append(key).Append(' ').Append(value).Append("\r\n");
                }
            }

            sb.Append("}\r\n");
        }

        AppendGpuJson(sb, doc.GpuJson);
        return WriteUtf16LeWithBom(sb.ToString());
    }

    #endregion

    #region .epk (Effect Pack)

    /// <summary>Parses a <c>.epk</c> effect pack file from raw bytes.</summary>
    public static EpkDocument ParseEpk(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        string text = DecodeVfxText(bytes, ".epk", requireStrictEncoding, out List<string> encErrors);
        if (requireStrictEncoding && encErrors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", encErrors));
        }

        return ParseEpkText(text);
    }

    /// <summary>Parses a <c>.epk</c> effect pack document from decoded text: statement lines (keyword, then its
    /// arguments; a line starting with a quote continues the previous statement) and an optional <c>RenderPasses</c>
    /// line followed by a JSON object.</summary>
    public static EpkDocument ParseEpkText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = SplitLines(text);
        var statements = new List<EpkStatement>();
        var passes = new List<EpkRenderPass>();
        string header = string.Empty;
        bool canContinueStatement = false;

        int idx = SkipBlankAndCommentLines(lines, 0);
        while (idx < lines.Length)
        {
            string line = lines[idx].Trim();
            if (line.Count(c => c == '"') % 2 != 0)
            {
                throw new InvalidDataException($"Line {idx + 1} of the .epk document has an unclosed quote.");
            }

            if (line.StartsWith('"'))
            {
                if (!canContinueStatement)
                {
                    throw new InvalidDataException($"Line {idx + 1} of the .epk document starts with a quote but follows no statement.");
                }

                EpkStatement previous = statements[^1];
                statements[^1] = previous with { Arguments = $"{previous.Arguments} {line}".Trim() };
                idx = SkipBlankAndCommentLines(lines, idx + 1);
                continue;
            }

            int sep = line.IndexOfAny([' ', '\t']);
            string keyword = sep < 0 ? line : line[..sep];
            string arguments = sep < 0 ? string.Empty : line[(sep + 1)..].Trim();
            if (keyword == "{")
            {
                throw new InvalidDataException($"Line {idx + 1} of the .epk document opens a block that follows no RenderPasses line.");
            }

            if (keyword != "RenderPasses" && !KnownEpkKeywords.Contains(keyword))
            {
                throw new InvalidDataException(
                    $"Line {idx + 1} of the .epk document starts with '{keyword}', which is not a statement the game's own .epk files use.");
            }

            if (keyword != "RenderPasses")
            {
                statements.Add(new EpkStatement(keyword, arguments));
                canContinueStatement = true;
                idx = SkipBlankAndCommentLines(lines, idx + 1);
                continue;
            }

            if (header.Length > 0)
            {
                throw new InvalidDataException($"Second RenderPasses block at line {idx + 1} in .epk document.");
            }

            header = keyword;
            canContinueStatement = false;
            idx = SkipBlankAndCommentLines(lines, idx + 1);
            if (arguments.Length > 0 || idx >= lines.Length || lines[idx].Trim() != "{")
            {
                throw new InvalidDataException("Invalid .epk document: RenderPasses must be followed by a JSON object on the next line.");
            }

            (string json, int nextIdx) = ExtractJsonBlock(lines, idx, ".epk");
            try
            {
                passes.AddRange(ParseRenderPasses(json));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // JsonDocument can defer decoding malformed Unicode escapes until a field is read.
                throw new InvalidDataException($"Invalid .epk RenderPasses JSON at line {idx + 1}: {ex.Message}", ex);
            }

            idx = SkipBlankAndCommentLines(lines, nextIdx);
        }

        return new EpkDocument(header, passes) { Statements = statements };
    }

    private static List<EpkRenderPass> ParseRenderPasses(string json)
    {
        var passes = new List<EpkRenderPass>();
        using JsonDocument doc = JsonDocument.Parse(json, GameJsonOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Invalid .epk JSON root: expected an object.");
        }

        foreach (JsonProperty rootMember in doc.RootElement.EnumerateObject())
        {
            if (rootMember.Name != "passes")
            {
                // The game's .epk files have no other root member; the writer would drop it.
                throw new InvalidDataException($"Unsupported .epk RenderPasses member '{rootMember.Name}' (only 'passes').");
            }
        }

        if (doc.RootElement.TryGetProperty("passes", out JsonElement passesEl) &&
            passesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement passEl in passesEl.EnumerateArray())
            {
                if (passEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                bool isMain = passEl.TryGetProperty("is_main", out JsonElement im) && im.ValueKind == JsonValueKind.True;
                string type = PassString(passEl, "type", passes.Count);
                string filename = PassString(passEl, "filename", passes.Count);

                Dictionary<string, object?>? extras = null;
                foreach (JsonProperty prop in passEl.EnumerateObject())
                {
                    if (prop.Name is "is_main" or "type" or "filename")
                    {
                        continue;
                    }

                    extras ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                    extras[prop.Name] = ConvertJsonElement(prop.Value);
                }

                passes.Add(new EpkRenderPass(isMain, type, filename, extras));
            }
        }

        return passes;
    }

    private static string PassString(JsonElement pass, string name, int index)
    {
        if (!pass.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new InvalidDataException($".epk pass[{index}] '{name}' must be a string.");
    }

    /// <summary>Validates raw <c>.epk</c> bytes (UTF-16LE BOM, statements, RenderPasses JSON, referenced paths).</summary>
    public static VfxValidationResult ValidateEpk(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var materials = new List<string>();
        var files = new List<string>();

        string text = DecodeVfxText(bytes, ".epk", requireStrictEncoding, out List<string> encErrors);
        errors.AddRange(encErrors);

        try
        {
            EpkDocument doc = ParseEpkText(text);
            if (doc.Passes.Count == 0 && doc.Statements.Count == 0)
            {
                warnings.Add(".epk document declares no statements or render passes (it shows nothing).");
            }

            for (int i = 0; i < doc.Passes.Count; i++)
            {
                EpkRenderPass pass = doc.Passes[i];
                if (string.IsNullOrWhiteSpace(pass.Type))
                {
                    errors.Add($".epk pass[{i}] is missing required 'type'.");
                }

                if (string.IsNullOrWhiteSpace(pass.Filename))
                {
                    // The game ships a main "Append" pass with an empty filename (varashta/epk/ethereal_look.epk).
                    warnings.Add($".epk pass[{i}] has no 'filename' material.");
                }
                else
                {
                    materials.Add(pass.Filename);
                }
            }

            foreach (EpkStatement statement in doc.Statements)
            {
                // Quoted arguments holding a directory separator are file paths (.ao, .pet, .trl, .fmt); the others are bone names.
                foreach (string quoted in QuotedTokens(statement.Arguments))
                {
                    if (quoted.Contains('/') || quoted.Contains('\\'))
                    {
                        files.Add(quoted);
                    }
                }
            }
        }
        catch (InvalidDataException ex)
        {
            errors.Add(ex.Message);
        }

        return new VfxValidationResult(errors.Count == 0, "epk", errors, warnings, materials) { ReferencedFiles = files };
    }

    /// <summary>Serializes an <see cref="EpkDocument"/> as strict PoE 3.29 UTF-16LE BOM + CRLF bytes: the
    /// <c>RenderPasses</c> block (when <see cref="EpkDocument.HeaderKeyword"/> is set or there are passes; the game's
    /// files always have it first), then the statement lines. An empty document is written as an empty file.</summary>
    /// <exception cref="ArgumentException">An unknown statement keyword, a line break or unclosed quote in a statement,
    /// a <see cref="EpkDocument.HeaderKeyword"/> other than <c>RenderPasses</c>, a pass without a type or with a null
    /// filename, or <c>ExtraFields</c> named <c>is_main</c>, <c>type</c> or <c>filename</c>.</exception>
    public static byte[] WriteEpk(EpkDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var sb = new StringBuilder();
        IReadOnlyList<EpkStatement> statements = doc.Statements ?? [];
        foreach (EpkStatement statement in statements)
        {
            if (!KnownEpkKeywords.Contains(statement.Keyword))
            {
                throw new ArgumentException($"EpkStatement keyword '{statement.Keyword}' is not one the game's .epk files use.", nameof(doc));
            }

            string arguments = statement.Arguments ?? string.Empty;
            RequireNoNewline(arguments, "EpkStatement.Arguments");
            if (arguments.Count(c => c == '"') % 2 != 0)
            {
                throw new ArgumentException($"EpkStatement.Arguments has an unclosed quote: {arguments}", nameof(doc));
            }
        }

        if (doc.Passes.Count > 0 || !string.IsNullOrWhiteSpace(doc.HeaderKeyword))
        {
            if (!string.IsNullOrWhiteSpace(doc.HeaderKeyword) && !string.Equals(doc.HeaderKeyword, "RenderPasses", StringComparison.Ordinal))
            {
                throw new ArgumentException($"EpkDocument.HeaderKeyword must be empty or 'RenderPasses': '{doc.HeaderKeyword}'.", nameof(doc));
            }

            var passObjs = new List<Dictionary<string, object?>>(doc.Passes.Count);
            foreach (EpkRenderPass p in doc.Passes)
            {
                if (string.IsNullOrWhiteSpace(p.Type) || p.Filename is null)
                {
                    throw new ArgumentException("EpkRenderPass needs a Type and a non-null Filename (empty is allowed).", nameof(doc));
                }

                var dict = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["is_main"] = p.IsMain,
                    ["type"] = p.Type,
                    ["filename"] = p.Filename,
                };
                if (p.ExtraFields is not null)
                {
                    foreach (var (k, v) in p.ExtraFields)
                    {
                        if (k is "is_main" or "type" or "filename")
                        {
                            throw new ArgumentException($"EpkRenderPass.ExtraFields must not contain '{k}'; use the {k} property.", nameof(doc));
                        }

                        dict[k] = v;
                    }
                }

                passObjs.Add(dict);
            }

            var rootObj = new Dictionary<string, object?> { ["passes"] = passObjs };
            string json = NormalizeCrlf(JsonSerializer.Serialize(rootObj, IndentedJsonOptions));
            sb.Append("RenderPasses\r\n").Append(json).Append("\r\n");
        }

        foreach (EpkStatement statement in statements)
        {
            sb.Append(statement.Keyword);
            if (!string.IsNullOrWhiteSpace(statement.Arguments))
            {
                sb.Append(' ').Append(statement.Arguments.Trim());
            }

            sb.Append("\r\n");
        }

        return WriteUtf16LeWithBom(sb.ToString());
    }

    #endregion

    #region .trl (Trail Effect)

    /// <summary>Parses a <c>.trl</c> trail effect file from raw bytes.</summary>
    public static TrlDocument ParseTrl(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        string text = DecodeVfxText(bytes, ".trl", requireStrictEncoding, out List<string> encErrors);
        if (requireStrictEncoding && encErrors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", encErrors));
        }

        return ParseTrlText(text);
    }

    /// <summary>Parses a <c>.trl</c> trail effect document from decoded text.</summary>
    public static TrlDocument ParseTrlText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = SplitLines(text);
        int idx = SkipBlankAndCommentLines(lines, 0);
        if (idx >= lines.Length)
        {
            throw new InvalidDataException("Empty .trl document.");
        }

        // Every game .trl starts with the trail count line, then an optional "version N" line (2 or 4).
        string first = lines[idx].Trim();
        if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out int declaredCount))
        {
            throw new InvalidDataException(
                $"Invalid .trl trail count line '{first}' (expected the number of trail blocks, such as '1').");
        }

        int version = 0;
        idx = SkipBlankAndCommentLines(lines, idx + 1);
        if (idx < lines.Length && lines[idx].Trim().StartsWith("version", StringComparison.OrdinalIgnoreCase))
        {
            version = ParseVersionLine(lines[idx], ".trl");
            idx++;
        }

        var trails = new List<TrlTrailBlock>();
        string? gpuJson = null;
        while (idx < lines.Length)
        {
            idx = SkipBlankAndCommentLines(lines, idx);
            if (idx >= lines.Length)
            {
                break;
            }

            if (lines[idx].Trim() != "{")
            {
                throw new InvalidDataException($"Expected '{{' to start .trl block at line {idx + 1}, found '{lines[idx].Trim()}'.");
            }

            if (gpuJson is not null)
            {
                throw new InvalidDataException($"Block at line {idx + 1} follows the JSON block; the JSON block must come last in a .trl document.");
            }

            if (IsJsonBlock(lines, idx))
            {
                (gpuJson, idx) = ExtractJsonBlock(lines, idx, ".trl");
                continue;
            }

            (List<string> blockLines, int nextIdx) = ExtractBraceBlock(lines, idx, ".trl");
            idx = nextIdx;

            string materialPath = string.Empty;
            var props = new List<KeyValuePair<string, string>>();
            foreach (string rawLine in blockLines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                (string key, string val) = SplitKeyValue(trimmed);
                if (string.Equals(key, "material", StringComparison.OrdinalIgnoreCase))
                {
                    materialPath = Unquote(val);
                }
                else
                {
                    props.Add(new KeyValuePair<string, string>(key, val));
                }
            }

            trails.Add(new TrlTrailBlock(materialPath, props));
        }

        if (declaredCount != trails.Count)
        {
            throw new InvalidDataException(
                $".trl declared trail count ({declaredCount}) does not match parsed block count ({trails.Count}).");
        }

        return new TrlDocument(version, trails) { GpuJson = gpuJson };
    }

    /// <summary>Validates raw <c>.trl</c> bytes (UTF-16LE BOM, count/version header, blocks, material paths).</summary>
    public static VfxValidationResult ValidateTrl(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var materials = new List<string>();

        string text = DecodeVfxText(bytes, ".trl", requireStrictEncoding, out List<string> encErrors);
        errors.AddRange(encErrors);

        try
        {
            TrlDocument doc = ParseTrlText(text);
            if (doc.Version != 0 && doc.Version is not (2 or 4))
            {
                warnings.Add($".trl version {doc.Version} is not one the game's own .trl files use (2 or 4).");
            }

            if (doc.Trails.Count == 0 && doc.GpuJson is null)
            {
                warnings.Add(".trl file contains zero trail blocks (it draws nothing).");
            }

            for (int i = 0; i < doc.Trails.Count; i++)
            {
                TrlTrailBlock trail = doc.Trails[i];
                if (string.IsNullOrWhiteSpace(trail.MaterialPath))
                {
                    warnings.Add($".trl block[{i}] does not specify a 'material' path.");
                }
                else
                {
                    materials.Add(trail.MaterialPath);
                }
            }
        }
        catch (InvalidDataException ex)
        {
            errors.Add(ex.Message);
        }

        return new VfxValidationResult(errors.Count == 0, "trl", errors, warnings, materials);
    }

    /// <summary>Serializes a <see cref="TrlDocument"/> as strict PoE 3.29 UTF-16LE BOM + CRLF bytes.</summary>
    /// <exception cref="ArgumentException">A field that would not read back the same way (as for
    /// <see cref="WritePet"/>, plus a <c>material</c> property key: set the material path instead).</exception>
    public static byte[] WriteTrl(TrlDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(doc), "TrlDocument.Version must be 0 (no 'version' line) or positive.");
        }

        var sb = new StringBuilder();
        sb.Append(doc.Trails.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (doc.Version > 0)
        {
            sb.Append("version ").Append(doc.Version.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        foreach (TrlTrailBlock trail in doc.Trails)
        {
            RequireNoQuoteOrNewline(trail.MaterialPath, "TrlTrailBlock.MaterialPath");
            RequireProperties(trail.Properties, "TrlTrailBlock.Properties", rejectMaterialKey: true);
            sb.Append("{\r\n");
            if (!string.IsNullOrWhiteSpace(trail.MaterialPath))
            {
                sb.Append("\tmaterial \"").Append(trail.MaterialPath).Append("\"\r\n");
            }

            foreach (var (key, value) in trail.Properties)
            {
                if (string.IsNullOrEmpty(value))
                {
                    sb.Append('\t').Append(key).Append("\r\n");
                }
                else
                {
                    sb.Append('\t').Append(key).Append(' ').Append(value).Append("\r\n");
                }
            }

            sb.Append("}\r\n");
        }

        AppendGpuJson(sb, doc.GpuJson);
        return WriteUtf16LeWithBom(sb.ToString());
    }

    #endregion

    #region Shared Helpers

    /// <summary>Validates a <c>.pet</c>, <c>.epk</c>, or <c>.trl</c> file by extension.</summary>
    public static VfxValidationResult ValidateFile(string path, bool requireStrictEncoding = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        byte[] bytes = File.ReadAllBytes(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pet" => ValidatePet(bytes, requireStrictEncoding),
            ".epk" => ValidateEpk(bytes, requireStrictEncoding),
            ".trl" => ValidateTrl(bytes, requireStrictEncoding),
            string ext => throw new ArgumentException($"Unsupported VFX extension '{ext}' (expected .pet, .epk, or .trl).", nameof(path)),
        };
    }

    private static string DecodeVfxText(ReadOnlySpan<byte> bytes, string ext, bool requireStrictEncoding, out List<string> encodingErrors)
    {
        encodingErrors = [];
        if (bytes.Length == 0)
        {
            encodingErrors.Add($"{ext} file is empty.");
            return string.Empty;
        }

        bool hasUtf16Bom = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
        string decoded;
        if (hasUtf16Bom)
        {
            if ((bytes.Length & 1) != 0)
            {
                encodingErrors.Add($"{ext} UTF-16LE file has odd byte length ({bytes.Length}).");
                return string.Empty;
            }

            decoded = Encoding.Unicode.GetString(bytes[2..]);
        }
        else
        {
            if (requireStrictEncoding)
            {
                encodingErrors.Add($"{ext} must be UTF-16LE with BOM (0xFF 0xFE) per PoE 3.29 strict text encoding rules.");
            }

            decoded = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        }

        return decoded;
    }

    private static int ParseVersionLine(string line, string ext)
    {
        string[] parts = line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[0].Equals("version", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int version) || version <= 0)
        {
            throw new InvalidDataException($"Invalid {ext} version header '{line.Trim()}'.");
        }

        return version;
    }

    // The game appends a JSON object ({"gpu_emitters": [...]}) to many .pet and .trl files: "{" alone on a line, then
    // a line starting with a key. No game file has comment lines inside it, so they are not skipped here.
    private static bool IsJsonBlock(string[] lines, int openLineIndex)
    {
        int next = openLineIndex + 1;
        while (next < lines.Length && lines[next].Trim().Length == 0)
        {
            next++;
        }

        return next < lines.Length && lines[next].TrimStart().StartsWith('"');
    }

    // Reads the JSON object that starts on lines[openLineIndex] ("{") by counting braces outside strings, and checks
    // that it parses. Returns the object's text (lines joined with LF) and the index of the line after it.
    private static (string Json, int NextIndex) ExtractJsonBlock(string[] lines, int openLineIndex, string ext)
    {
        var sb = new StringBuilder();
        int depth = 0;
        bool inString = false;
        for (int i = openLineIndex; i < lines.Length; i++)
        {
            string line = lines[i];
            for (int c = 0; c < line.Length; c++)
            {
                char ch = line[c];
                if (inString)
                {
                    if (ch == '\\')
                    {
                        c++;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                }
                else if (ch == '"')
                {
                    inString = true;
                }
                else if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}' && --depth == 0)
                {
                    if (line[(c + 1)..].Trim().Length > 0)
                    {
                        throw new InvalidDataException($"Text after the JSON block on line {i + 1} in {ext} document.");
                    }

                    string json = sb.Append(line, 0, c + 1).ToString();
                    try
                    {
                        using JsonDocument _ = JsonDocument.Parse(json, GameJsonOptions);
                    }
                    catch (JsonException ex)
                    {
                        throw new InvalidDataException($"Malformed JSON block at line {openLineIndex + 1} in {ext} document: {ex.Message}", ex);
                    }

                    return (json, i + 1);
                }
            }

            sb.Append(line).Append('\n');
        }

        throw new InvalidDataException($"Unclosed JSON block starting at line {openLineIndex + 1} in {ext} document.");
    }

    // Writes the JSON block in the shape the parser (and the game's files) use: "{" alone on the first line, the first
    // member on the next one, LF line endings inside the block like the game's own.
    private static void AppendGpuJson(StringBuilder sb, string? gpuJson, string paramName = "doc")
    {
        if (gpuJson is null)
        {
            return;
        }

        string json;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(gpuJson, GameJsonOptions);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object || !parsed.RootElement.EnumerateObject().Any())
            {
                throw new ArgumentException("GpuJson must be a JSON object with at least one member.", paramName);
            }

            string[] jsonLines = SplitLines(gpuJson.Trim());
            json = jsonLines[0].Trim() == "{" && jsonLines.Skip(1).FirstOrDefault(l => l.Trim().Length > 0)?.TrimStart().StartsWith('"') == true
                ? string.Join('\n', jsonLines)
                : JsonSerializer.Serialize(parsed.RootElement, IndentedJsonOptions).ReplaceLineEndings("\n");
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"GpuJson is not valid JSON: {ex.Message}", paramName, ex);
        }

        sb.Append(json).Append("\r\n");
    }

    // The writers' text grammar is line based: a field must not break it.
    private static void RequireNoNewline(string? value, string field, string paramName = "doc")
    {
        if (value is not null && value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException($"{field} must not contain a line break.", paramName);
        }
    }

    private static void RequireNoQuoteOrNewline(string? value, string field, string paramName = "doc")
    {
        RequireNoNewline(value, field);
        if (value is not null && value.Contains('"'))
        {
            throw new ArgumentException($"{field} must not contain a quote: '{value}'.", paramName);
        }
    }

    private static void RequireProperties(IReadOnlyList<KeyValuePair<string, string>> properties, string field, bool rejectMaterialKey, string paramName = "doc")
    {
        // A "{" or "}" line (key with no value) is a nested block line (curves) to the parser, so those must balance.
        int depth = 0;
        foreach (var (key, value) in properties)
        {
            if (string.IsNullOrEmpty(key) || key.Any(c => char.IsWhiteSpace(c) || c == '='))
            {
                throw new ArgumentException($"{field} key must be one word without spaces or '=': '{key}'.", paramName);
            }

            // A quoted key reads back as the material path, a '//' key as a comment.
            if (key.StartsWith('"') || key.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ArgumentException($"{field} key must not start with a quote or '//': '{key}'.", paramName);
            }

            if (rejectMaterialKey && string.Equals(key, "material", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"{field} key 'material' is read back as MaterialPath; set MaterialPath instead.", paramName);
            }

            bool braceLine = string.IsNullOrWhiteSpace(value);
            depth += !braceLine ? 0 : key == "{" ? 1 : key == "}" ? -1 : 0;
            if (depth < 0)
            {
                throw new ArgumentException($"{field} has a '}}' key without a matching '{{' key.", paramName);
            }

            RequireNoNewline(value, field + " value");
            if (value is not null && value.TrimStart().StartsWith('='))
            {
                throw new ArgumentException($"{field} value must not start with '=' (the reader drops it): '{value}'.", paramName);
            }
        }

        if (depth != 0)
        {
            throw new ArgumentException($"{field} has a '{{' key without a matching '}}' key.", paramName);
        }
    }

    private static IEnumerable<string> QuotedTokens(string arguments)
    {
        int start = -1;
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] != '"')
            {
                continue;
            }

            if (start < 0)
            {
                start = i + 1;
            }
            else
            {
                yield return arguments[start..i];
                start = -1;
            }
        }
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static int SkipBlankAndCommentLines(string[] lines, int start)
    {
        int i = start;
        while (i < lines.Length)
        {
            string t = lines[i].Trim();
            if (t.Length > 0 && !t.StartsWith("//", StringComparison.Ordinal))
            {
                break;
            }

            i++;
        }

        return i;
    }

    private static (List<string> Body, int NextIndex) ExtractBraceBlock(string[] lines, int openLineIndex, string ext)
    {
        var body = new List<string>();
        int depth = 0;
        for (int i = openLineIndex; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (t == "{")
            {
                depth++;
                if (depth > 1)
                {
                    body.Add(lines[i]);
                }
            }
            else if (t == "}")
            {
                depth--;
                if (depth == 0)
                {
                    return (body, i + 1);
                }

                body.Add(lines[i]);
            }
            else
            {
                body.Add(lines[i]);
            }
        }

        throw new InvalidDataException($"Unclosed '{{' block starting at line {openLineIndex + 1} in {ext} document.");
    }

    private static (string Key, string Value) SplitKeyValue(string line)
    {
        int sep = line.IndexOfAny([' ', '\t', '=']);
        if (sep < 0)
        {
            return (line, string.Empty);
        }

        string key = line[..sep].Trim();
        string rest = line[(sep + 1)..].Trim();
        if (rest.StartsWith('='))
        {
            rest = rest[1..].Trim();
        }

        return (key, rest);
    }

    private static string Unquote(string value)
    {
        string trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1]
            : trimmed;
    }

    private static object? ConvertJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => JsonSerializer.Deserialize<object>(el.GetRawText()),
    };

    private static string NormalizeCrlf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    private static byte[] WriteUtf16LeWithBom(string text)
    {
        byte[] preamble = Utf16LeWithBom.GetPreamble();
        byte[] body = Utf16LeWithBom.GetBytes(text);
        byte[] output = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, output, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, output, preamble.Length, body.Length);
        return output;
    }

    #endregion
}
