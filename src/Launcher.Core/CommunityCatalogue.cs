using Launcher.Core.NativeMods;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>One published server mod. RepositoryId and Listing.Id together identify the listing.
/// A feed entry never confers official status or authorizes an install.</summary>
public sealed record CommunityMod(ModSource Source, long RepositoryId, long OwnerId, ModListing Listing,
    long ReleaseId, long AssetId, string Sha256)
{
    public string Tag => $"{Listing.Id}-v{Listing.Version}";
    public string ZipName => $"{Listing.Id}-{Listing.Version}.zip";
    public string ZipUrl => $"https://github.com/{Source.Key}/releases/download/{Tag}/{ZipName}";
    public string ReleasePage => $"https://github.com/{Source.Key}/releases/tag/{Tag}";
    /// <summary>Optional informational metadata carried by newer v1 snapshots; ignored when absent.</summary>
    public DateTimeOffset? PublishedUtc { get; init; }
    public long ZipBytes { get; init; }
    public long? DownloadCount { get; init; }
    public string Notes { get; init; } = "";

    public ModPublisher ToPublisher() => new(RepositoryId, OwnerId, Source);

    public ModRelease ToRelease() => new(
        Listing.Id,
        ReleaseVersion.Parse(Listing.Version)!,
        Tag,
        ReleasePage,
        ZipName,
        ZipUrl,
        ZipBytes,
        Sha256,
        HashUrl: null,
        Published: PublishedUtc,
        Notes: Notes,
        DownloadCount: DownloadCount)
    {
        ReleaseId = ReleaseId,
        AssetId = AssetId,
    };
}

/// <summary>Reader for the v1 community snapshot (LocalExile/Archives). Reject the entire snapshot on any error
/// so a caller can keep its previous copy. The existing official repository index is separate.</summary>
public sealed record CommunityCatalogue(DateTimeOffset GeneratedUtc, IReadOnlyList<CommunityMod> Mods)
{
    public const string DefaultUrl = "https://raw.githubusercontent.com/LocalExile/Archives/catalogue/catalogue.json";
    public const long MaxSnapshotBytes = 10L * 1024 * 1024;

    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };

    /// <summary>Fetches and validates the published v1 community snapshot from CDN (0 GitHub API calls).
    /// Returns null on 404 (not published yet). Throws on network errors or malformed snapshots so callers keep their previous copy.</summary>
    public static async Task<(CommunityCatalogue Catalogue, string RawJson)?> FetchAsync(
        HttpClient client, string url = DefaultUrl, CancellationToken stop = default)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxSnapshotBytes)
            throw new InvalidDataException("Community catalogue exceeds maximum allowed size.");
        await response.Content.LoadIntoBufferAsync(MaxSnapshotBytes, stop).ConfigureAwait(false);
        string json = await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxSnapshotBytes)
            throw new InvalidDataException("Community catalogue exceeds maximum allowed size.");
        return (Parse(json), json);
    }

    public static CommunityCatalogue Parse(string json)
    {
        // Duplicate-key checks decode property names during Parse. String values
        // (including extension metadata) may defer decoding until GetString.
        try
        {
            using var document = JsonDocument.Parse(json, Options);
            var root = document.RootElement;
            if (json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase)) CheckUnicode(root);
            return Read(root);
        }
        catch (InvalidOperationException error)
        {
            throw new JsonException("Invalid catalogue JSON.", error);
        }
    }

    static CommunityCatalogue Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int format) || format != 1
            || Text(root, "generatedUtc").Length != 20
            || !DateTimeOffset.TryParseExact(Text(root, "generatedUtc"), "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var generated)
            || !root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array || mods.GetArrayLength() > 10000)
            throw new JsonException("Invalid community catalogue header.");

        var entries = new List<CommunityMod>();
        var sources = new Dictionary<long, (string Name, long Owner, string Layout)>();
        var names = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<long, string>();
        var logins = new Dictionary<string, long>();
        var releases = new HashSet<long>();
        var assets = new HashSet<long>();
        var seen = new HashSet<(long, string)>();
        // Older readers see only mods. Both lists share every identity and size constraint.
        var rows = mods.EnumerateArray().Select(row => (row, client: false));
        if (root.TryGetProperty("leceV1", out var clientsV1))
        {
            if (clientsV1.ValueKind != JsonValueKind.Array || clientsV1.GetArrayLength() > 10000 - mods.GetArrayLength())
                throw new JsonException("Invalid LECE catalogue.");
            rows = rows.Concat(clientsV1.EnumerateArray().Select(row => (row, client: true)));
        }
        foreach (var (row, client) in rows)
        {
            if (row.ValueKind != JsonValueKind.Object || row.TryGetProperty("nativeClient", out var nc) != client
                || row.TryGetProperty("official", out _) || row.TryGetProperty("path", out _) || row.TryGetProperty("url", out _))
                throw new JsonException("Invalid community listing.");
            string repository = Text(row, "repository"), id = Text(row, "id"), layout = Text(row, "layout");
            var source = ModSource.Parse(repository);
            long repo = Number(row, "repositoryId"), owner = Number(row, "ownerId");
            if (source is null || source.Key != repository || source.IsOfficial || repo == ModPublisher.OfficialRepositoryId
                || repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                || id.EndsWith('.') || Regex.IsMatch(id, @"\A(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|\z)")
                || id == "mod-state.txt" || id.Contains("..", StringComparison.Ordinal)
                || !ModCatalog.ValidId(id) || id != id.ToLowerInvariant() || layout is not ("single" or "collection"))
                throw new JsonException("Invalid community source or mod ID.");

            long releaseId = Number(row, "releaseId"), assetId = Number(row, "assetId");
            string login = source.Owner.ToLowerInvariant();
            if (!releases.Add(releaseId) || !assets.Add(assetId)
                || owners.TryGetValue(owner, out var oldLogin) && oldLogin != login
                || logins.TryGetValue(login, out var oldOwner) && oldOwner != owner)
                throw new JsonException("Conflicting publisher, release or asset identity.");
            owners[owner] = login;
            logins[login] = owner;

            var identity = (repository.ToLowerInvariant(), owner, layout);
            if (!seen.Add((repo, id)) || sources.TryGetValue(repo, out var previous) && (layout == "single" || previous != identity)
                || names.TryGetValue(repository, out long previousId) && previousId != repo)
                throw new JsonException($"Conflicting community listing for {repository}/{id}.");
            sources[repo] = identity;
            names[repository] = repo;

            string release = Text(row, "version"), digest = Text(row, "sha256");
            string type = Text(row, "type"), leagues = Text(row, "leagues");
            string kind = Text(row, "kind");
            if (kind is not ("feature" or "script")
                || !Regex.IsMatch(release, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")
                || !Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z") || type is not ("script" or "project")
                || leagues is not ("all" or "listed") || !row.TryGetProperty("settings", out var settings)
                || settings.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException($"Invalid release metadata for {repository}/{id}.");

            string[] clients = Strings(row, ClientCompatibility.Field, 64);
            string[] depends = Strings(row, "depends", 128);
            if (clients.Length == 0 || depends.Contains(id) || clients.Any(v => v.Length > 128 ||
                !Regex.IsMatch(v, @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}(-[A-Za-z0-9.-]+)?\z")) || !depends.All(ModCatalog.ValidId))
                throw new JsonException($"Invalid compatibility or dependencies for {repository}/{id}.");

            var listing = new ModListing(id, Text(row, "name"), Text(row, "description"), Text(row, "author"),
                release, kind, type == "project", layout == "single" ? "" : "mods/" + id,
                depends, settings.GetBoolean(), clients)
            {
                NativeClient = client ? ReadClient(nc) : null,
                Listed = leagues == "listed",
                DependencyReasons = row.TryGetProperty("dependencyReasons", out var dr) ? ModRelationParser.ReadDependencyReasons(dr) : ModRelationParser.EmptyReasons,
                Recommended = ModRelationParser.ReadRecommended(row, id),
                IncompatibleWith = row.TryGetProperty("incompatibleWith", out var inc) ? ModRelationParser.Read(inc, id) : [],
                OverlapsWith = row.TryGetProperty("overlapsWith", out var ovl) ? ModRelationParser.Read(ovl, id) : [],
                Commands = row.TryGetProperty("commands", out var cmds) ? ModCommandParser.Read(cmds) : [],
            };
            entries.Add(new(source, repo, owner, listing, releaseId, assetId, digest)
            {
                PublishedUtc = OptionalTimestamp(row, "publishedUtc"),
                ZipBytes = OptionalInteger(row, "zipBytes", 1, 64L * 1024 * 1024) ?? 0,
                DownloadCount = OptionalInteger(row, "downloadCount", 0, long.MaxValue),
                Notes = OptionalNotes(row, "notes"),
            });
        }
        return new(generated, entries);
    }

    static NativeClientSummary ReadClient(JsonElement nc)
    {
        if (nc.ValueKind != JsonValueKind.Object || nc.EnumerateObject().Any(p =>
            p.Name is not ("required" or "sdkVersionRange" or "supportedBuilds" or "assembly" or "replacesCount" or "datPatchesCount"))
            || !nc.TryGetProperty("required", out var required) || required.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || OptionalInteger(nc, "replacesCount", 0, 2000) is null || OptionalInteger(nc, "datPatchesCount", 0, 2000) is null
            || !Regex.IsMatch(Text(nc, "sdkVersionRange"), @"\A[ -~]{1,128}\z")
            || nc.TryGetProperty("assembly", out _) && !Regex.IsMatch(Text(nc, "assembly"), @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\.Client\.dll\z"))
            throw new JsonException("Invalid community LECE summary.");
        var builds = Strings(nc, "supportedBuilds", 64);
        if (builds.Length == 0 || builds.Any(b => !Regex.IsMatch(b, @"\A[A-Za-z0-9._-]{1,64}\z")))
            throw new JsonException("Invalid LECE supported builds.");
        return NativeModsClientStore.TryReadSummary(nc)!;
    }

    public static bool SameClient(NativeClientSummary? left, NativeClientSummary? right) =>
        left is null || right is null ? left == right :
        left.Required == right.Required && left.SdkVersionRange == right.SdkVersionRange
        && left.RawAccess == right.RawAccess && left.ClientAssembly == right.ClientAssembly
        && left.HasClientAssembly == right.HasClientAssembly && left.ReplacesCount == right.ReplacesCount
        && left.DatPatchCount == right.DatPatchCount && (left.SupportedBuilds ?? []).SequenceEqual(right.SupportedBuilds ?? []);

    static void CheckUnicode(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) _ = value.GetString();
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckUnicode(item);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
            {
                _ = property.Name;
                CheckUnicode(property.Value);
            }
    }

    static long Number(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n > 0
            ? n : throw new JsonException($"Expected a positive integer for {field}.");

    static DateTimeOffset? OptionalTimestamp(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new JsonException($"Invalid {field}.");
        string text = value.GetString()!;
        if (text.Length != 20 || !DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            throw new JsonException($"Invalid {field}.");
        return parsed;
    }

    static long? OptionalInteger(JsonElement row, string field, long min, long max)
    {
        if (!row.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long n) || n < min || n > max)
            throw new JsonException($"Invalid {field}.");
        return n;
    }

    static string OptionalNotes(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var value)) return "";
        if (value.ValueKind != JsonValueKind.String) throw new JsonException($"Invalid {field}.");
        string text = value.GetString()!;
        if (text.EnumerateRunes().Count() > 4096) throw new JsonException($"Invalid {field}.");
        return text;
    }

    static string Text(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
            throw new JsonException($"Missing or invalid {field}.");
        string text = value.GetString()!;
        if (text.EnumerateRunes().Count() > (field == "description" ? 4096 : 256)
            || field != "description" && (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)))
            throw new JsonException($"Invalid {field}.");
        return text;
    }

    static string[] Strings(JsonElement row, string field, int limit)
    {
        if (!row.TryGetProperty(field, out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > limit)
            throw new JsonException($"Invalid {field}.");
        var values = items.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : throw new JsonException($"Invalid {field} entry.")).ToArray();
        if (values.Distinct().Count() != values.Length) throw new JsonException($"Duplicate {field} entry.");
        return values;
    }
}
