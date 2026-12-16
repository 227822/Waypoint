using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Launcher.Core;

/// <summary>
/// Disk-backed cache for <see cref="ModRepositoryView"/> and <see cref="CommunityCatalogue"/> snapshots under
/// <c>&lt;DataDirectory&gt;/mod-cache/</c>. Avoids cold-start GitHub API hits across restarts and folder switches,
/// and preserves a known-good catalogue when GitHub is unreachable or rate-limited.
/// </summary>
public sealed class ModViewCache
{
    const int SchemaVersion = 1;
    const long MaxCacheFileBytes = 12L * 1024 * 1024;
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        IgnoreReadOnlyProperties = true,
    };

    readonly Func<string> _directory;

    public static ModViewCache Shared { get; } = new(() => Path.Combine(SettingsStore.DataDirectory, "mod-cache"));

    public ModViewCache(string directory) : this(() => directory) { }
    public ModViewCache(Func<string> directory) => _directory = directory;

    sealed record StoredView(
        int Schema,
        string CacheKey,
        DateTimeOffset Read,
        ModPublisher Publisher,
        bool FromStaticSnapshot,
        ModListing[] Mods,
        Dictionary<string, ModRelease[]> History,
        Dictionary<string, string>? IconHashes);

    sealed record StoredCommunity(int Schema, DateTimeOffset FetchedUtc, string RawJson);

    public ModRepositoryView? TryLoadView(ModSource source)
    {
        string path = ViewPath(source);
        try
        {
            if (!File.Exists(path) || !ModCatalog.Physical(path) || new FileInfo(path).Length > MaxCacheFileBytes) return null;
            var stored = JsonSerializer.Deserialize<StoredView>(File.ReadAllText(path, Encoding.UTF8), Json);
            if (stored is null || stored.Schema != SchemaVersion
                || !string.Equals(stored.CacheKey, source.CacheKey, StringComparison.Ordinal)
                || stored.Publisher is not { RepositoryId: > 0, OwnerId: > 0, Source: { Owner.Length: > 0, Name.Length: > 0, Branch.Length: > 0 } pubSource }
                || pubSource.Channel != source.Channel
                || stored.Mods is null || stored.History is null)
                return null;
            if (source.IsOfficial && !stored.Publisher.Official) return null;
            if (ModSource.Parse(pubSource.Selection) != pubSource) return null;
            foreach (var mod in stored.Mods)
            {
                if (mod is null || !ModOrigins.ValidSlot(mod.Id) || mod.Id != mod.Id.ToLowerInvariant()
                    || mod.Name is null || mod.Description is null
                    || mod.Author is null || mod.Version is null || mod.Kind is null
                    || (mod.Path is null || (mod.Path.Length > 0 && mod.Path != "mods/" + mod.Id))
                    || mod.Depends is null
                    || mod.Commands is null
                    || mod.Commands.Count > ModCommandParser.MaxCommands
                    || mod.Commands.Any(c => c is null
                        || !ModCommandParser.IsValidCommandText(c.Command)
                        || c.Description is null || c.Description.Length > ModCommandParser.MaxDescriptionLength
                        || c.Category is null || c.Category.Length > ModCommandParser.MaxMetadataLength
                        || c.Scope is null || c.Scope.Length > ModCommandParser.MaxMetadataLength))
                    return null;
                if (!ValidRelations(mod.Recommended, mod.Id)
                    || !ValidRelations(mod.IncompatibleWith, mod.Id)
                    || !ValidRelations(mod.OverlapsWith, mod.Id)
                    || !ValidReasons(mod.DependencyReasons))
                    return null;
            }
            string expectedDownloadPrefix = $"https://github.com/{pubSource.Key}/releases/download/";
            var history = new Dictionary<string, IReadOnlyList<ModRelease>>(StringComparer.Ordinal);
            foreach (var (id, list) in stored.History)
            {
                if (!ModOrigins.ValidSlot(id) || id != id.ToLowerInvariant() || list is null) return null;
                foreach (var release in list)
                {
                    if (release is null || release.Id != id || release.Version is null || release.Version.Prerelease is not { Length: 0 }
                        || release.Tag != $"{id}-v{release.Version}"
                        || release.ZipName != $"{id}-{release.Version}.zip"
                        || string.IsNullOrEmpty(release.ZipUrl)
                        || !release.ZipUrl.StartsWith(expectedDownloadPrefix, StringComparison.OrdinalIgnoreCase)
                        || !release.ZipUrl.EndsWith("/" + release.ZipName, StringComparison.Ordinal)
                        || (release.HashUrl is not null && !release.HashUrl.StartsWith(expectedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
                        || release.Page is null || release.Notes is null)
                        return null;
                }
                history[id] = list;
            }
            Dictionary<string, string>? iconHashes = null;
            if (stored.IconHashes is not null)
            {
                iconHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (id, hash) in stored.IconHashes)
                    if (!string.IsNullOrEmpty(id) && hash is { Length: 64 } && hash.All(Uri.IsHexDigit))
                        iconHashes[id] = hash.ToLowerInvariant();
            }
            return new ModRepositoryView(pubSource, stored.Mods, history, stored.Read)
            {
                Publisher = stored.Publisher,
                FromStaticSnapshot = stored.FromStaticSnapshot,
                LoadedFromDisk = true,
                IconHashes = iconHashes,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public void SaveView(ModSource source, ModRepositoryView view)
    {
        if (!view.HistoryComplete || view.Publisher is null) return;
        if (source.IsOfficial && !view.Publisher.Official) return;
        string path = ViewPath(source);
        try
        {
            var stored = new StoredView(
                SchemaVersion,
                source.CacheKey,
                view.Read,
                view.Publisher,
                view.FromStaticSnapshot,
                [.. view.Mods],
                view.History.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
                view.IconHashes is null ? null : new Dictionary<string, string>(view.IconHashes, StringComparer.Ordinal));
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Json);
            if (bytes.Length > MaxCacheFileBytes) return;
            WriteAtomic(path, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void RemoveView(ModSource source)
    {
        string path = ViewPath(source);
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public (CommunityCatalogue Catalogue, DateTimeOffset FetchedUtc)? TryLoadCommunity()
    {
        string path = CommunityPath();
        try
        {
            if (!File.Exists(path) || !ModCatalog.Physical(path) || new FileInfo(path).Length > MaxCacheFileBytes) return null;
            var stored = JsonSerializer.Deserialize<StoredCommunity>(File.ReadAllText(path, Encoding.UTF8), Json);
            if (stored is null || stored.Schema != SchemaVersion || string.IsNullOrWhiteSpace(stored.RawJson)) return null;
            return (CommunityCatalogue.Parse(stored.RawJson), stored.FetchedUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    public void SaveCommunity(string rawJson, DateTimeOffset fetchedUtc)
    {
        string path = CommunityPath();
        try
        {
            var stored = new StoredCommunity(SchemaVersion, fetchedUtc, rawJson);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Json);
            if (bytes.Length > MaxCacheFileBytes) return;
            WriteAtomic(path, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void RemoveCommunity()
    {
        string path = CommunityPath();
        try { if (File.Exists(path) && ModCatalog.Physical(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static bool ValidRelations(IReadOnlyList<ModRelation>? relations, string selfId)
    {
        if (relations is null) return false;
        if (relations.Count == 0) return true;
        if (relations.Count > ModRelationParser.MaxEntries) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in relations)
        {
            if (rel is null || !ModCatalog.ValidId(rel.Id)
                || string.Equals(rel.Id, selfId, StringComparison.OrdinalIgnoreCase)
                || rel.Reason is null || rel.Reason.Length > ModRelationParser.MaxReasonLength
                || !seen.Add(rel.Id))
                return false;
        }
        return true;
    }

    static bool ValidReasons(IReadOnlyDictionary<string, string>? reasons)
    {
        if (reasons is null) return false;
        if (reasons.Count == 0) return true;
        if (reasons.Count > ModRelationParser.MaxEntries) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, reason) in reasons)
        {
            if (!ModCatalog.ValidId(id) || reason is null || reason.Length > ModRelationParser.MaxReasonLength || !seen.Add(id))
                return false;
        }
        return true;
    }

    string ViewPath(ModSource source)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.CacheKey)));
        return Path.Combine(_directory(), "repo-" + hash + ".json");
    }

    string CommunityPath() => Path.Combine(_directory(), "community-catalogue.json");

    static void WriteAtomic(string path, byte[] bytes)
    {
        if (!ModCatalog.Physical(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
