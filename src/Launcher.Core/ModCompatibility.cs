using System.Collections.ObjectModel;
using System.Text.Json;

namespace Launcher.Core;

/// <summary>A declared relationship between two mods (recommended companion, incompatibility, or feature overlap).</summary>
public sealed record ModRelation(string Id, string Reason = "");

/// <summary>Availability of a referenced mod in the current checkout or configured repositories.</summary>
public enum ModRelationStatus
{
    Installed,
    Available,
    Unavailable,
}

/// <summary>Resolved required or recommended dependency for a mod.</summary>
public sealed record ResolvedModDependency(
    string Id,
    string Title,
    string Reason,
    ModRelationStatus Status,
    bool IsEnabled,
    bool IsDirect);

/// <summary>Resolved bidirectional incompatibility or feature overlap for a mod.</summary>
public sealed record ResolvedModRelation(
    string Id,
    string Title,
    string Reason,
    ModRelationStatus Status,
    bool IsEnabled,
    bool IsActive);

/// <summary>Full compatibility analysis for a mod against installed mods and loaded repositories.</summary>
public sealed record ModCompatibilityReport(
    string ModId,
    IReadOnlyList<ResolvedModDependency> Required,
    IReadOnlyList<ResolvedModDependency> Recommended,
    IReadOnlyList<ResolvedModRelation> Incompatibilities,
    IReadOnlyList<ResolvedModRelation> Overlaps)
{
    public bool HasAnyRelationships => Required.Count > 0 || Recommended.Count > 0 || Incompatibilities.Count > 0 || Overlaps.Count > 0;
    public bool HasActiveConflicts => Incompatibilities.Any(r => r.IsActive);
    public bool HasActiveOverlaps => Overlaps.Any(r => r.IsActive);
    public int MissingRequiredCount => Required.Count(r => r.Status != ModRelationStatus.Installed);
}

/// <summary>Pre-install dependency and compatibility plan used to decide whether an interactive prompt is needed.</summary>
public sealed record ModInstallPlan(string ModId, ModCompatibilityReport Report)
{
    public IReadOnlyList<ResolvedModDependency> MissingRequired { get; } =
        Report.Required.Where(r => r.Status != ModRelationStatus.Installed).ToArray();

    public IReadOnlyList<ResolvedModDependency> AvailableMissingRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.Available).ToArray();

    public IReadOnlyList<ResolvedModDependency> UnavailableMissingRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.Unavailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> AvailableRecommended { get; } =
        Report.Recommended.Where(r => r.Status == ModRelationStatus.Available).ToArray();

    public IReadOnlyList<ResolvedModRelation> ActiveConflicts { get; } =
        Report.Incompatibilities.Where(r => r.IsActive).ToArray();

    public IReadOnlyList<ResolvedModRelation> ActiveOverlaps { get; } =
        Report.Overlaps.Where(r => r.IsActive).ToArray();

    public bool HasMissingRequired => MissingRequired.Count > 0;
    public bool HasAvailableMissingRequired => AvailableMissingRequired.Count > 0;
    public bool HasUnavailableRequired => UnavailableMissingRequired.Count > 0;
    public bool HasAvailableRecommended => AvailableRecommended.Count > 0;
    public bool HasActiveConflicts => ActiveConflicts.Count > 0;
    public bool HasActiveOverlaps => ActiveOverlaps.Count > 0;
    public bool NeedsPrompt => HasMissingRequired || HasAvailableRecommended || HasActiveConflicts || HasActiveOverlaps;
}

/// <summary>Tolerant parser for optional mod relationship metadata (<c>recommended</c>, <c>optionalDepends</c>,
/// <c>incompatibleWith</c>, <c>overlapsWith</c>, and <c>dependencyReasons</c>).</summary>
public static class ModRelationParser
{
    public const int MaxEntries = 64;
    public const int MaxReasonLength = 300;
    public static readonly IReadOnlyDictionary<string, string> EmptyReasons =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Reads an array of mod IDs or <c>{"id":"...","reason":"..."}</c> objects (also accepting <c>"note"</c>).</summary>
    public static IReadOnlyList<ModRelation> Read(JsonElement field, string selfId)
    {
        if (field.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ModRelation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in field.EnumerateArray())
        {
            if (result.Count >= MaxEntries) break;
            if (entry.ValueKind == JsonValueKind.String)
            {
                string id = entry.GetString() ?? "";
                if (!ModCatalog.ValidId(id) || string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;
                result.Add(new ModRelation(id));
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                string id = ReadStringProperty(entry, "id") ?? "";
                if (!ModCatalog.ValidId(id) || string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;
                string? reason = ReadStringProperty(entry, "reason");
                if (string.IsNullOrWhiteSpace(reason))
                    reason = ReadStringProperty(entry, "note");
                result.Add(new ModRelation(id, ClampReason(reason)));
            }
        }
        return result;
    }

    /// <summary>Reads <c>recommended</c>, falling back to <c>optionalDepends</c> when absent or empty.</summary>
    public static IReadOnlyList<ModRelation> ReadRecommended(JsonElement obj, string selfId)
    {
        if (obj.ValueKind != JsonValueKind.Object) return [];
        if (TryGetPropertyIgnoreCase(obj, "recommended", out var rec))
        {
            var list = Read(rec, selfId);
            if (list.Count > 0) return list;
        }
        return TryGetPropertyIgnoreCase(obj, "optionalDepends", out var opt) ? Read(opt, selfId) : [];
    }

    /// <summary>Reads an optional <c>dependencyReasons</c> object (<c>{"id":"reason"}</c>).</summary>
    public static IReadOnlyDictionary<string, string> ReadDependencyReasons(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Object) return EmptyReasons;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in field.EnumerateObject())
        {
            if (map.Count >= MaxEntries) break;
            if (!ModCatalog.ValidId(prop.Name) || prop.Value.ValueKind != JsonValueKind.String) continue;
            string reason = ClampReason(prop.Value.GetString());
            if (reason.Length == 0) continue;
            map.TryAdd(prop.Name, reason);
        }
        return map.Count == 0 ? EmptyReasons : new ReadOnlyDictionary<string, string>(map);
    }

    internal static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    static string? ReadStringProperty(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    internal static string ClampReason(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string trimmed = text.Trim();
        if (trimmed.Length <= MaxReasonLength) return trimmed;
        int cut = MaxReasonLength;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut];
    }

    internal static IReadOnlyDictionary<string, string> SafeReasons(IReadOnlyDictionary<string, string>? reasons) =>
        reasons ?? EmptyReasons;

    internal static IReadOnlyList<ModRelation> SafeRelations(IReadOnlyList<ModRelation>? relations) =>
        relations ?? [];
}

/// <summary>Resolves transitive dependencies, recommendations, incompatibilities, and feature overlaps across installed mods and catalogs.</summary>
public static class ModCompatibilityResolver
{
    readonly record struct ModMeta(
        string[] Depends,
        IReadOnlyDictionary<string, string> DependencyReasons,
        IReadOnlyList<ModRelation> Recommended,
        IReadOnlyList<ModRelation> IncompatibleWith,
        IReadOnlyList<ModRelation> OverlapsWith);

    const int MaxDependencyDepth = 64;
    const int MaxResolvedDependencies = 256;

    static ModMeta FromEntry(ModEntry entry) => new(
        entry.Depends ?? [],
        NormalizeReasons(entry.DependencyReasons),
        ModRelationParser.SafeRelations(entry.Recommended),
        ModRelationParser.SafeRelations(entry.IncompatibleWith),
        ModRelationParser.SafeRelations(entry.OverlapsWith));

    static ModMeta FromListing(ModListing listing) => new(
        listing.Depends ?? [],
        NormalizeReasons(listing.DependencyReasons),
        ModRelationParser.SafeRelations(listing.Recommended),
        ModRelationParser.SafeRelations(listing.IncompatibleWith),
        ModRelationParser.SafeRelations(listing.OverlapsWith));

    static IReadOnlyDictionary<string, string> NormalizeReasons(IReadOnlyDictionary<string, string>? reasons)
    {
        if (reasons is null or { Count: 0 }) return ModRelationParser.EmptyReasons;
        // Cached ModListing instances deserialize dictionaries with Ordinal comparer; normalize to OrdinalIgnoreCase.
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in reasons)
        {
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value))
                map.TryAdd(key, value);
        }
        return map.Count == 0 ? ModRelationParser.EmptyReasons : map;
    }

    static ModMeta MergeMeta(ModMeta primary, ModMeta fallback)
    {
        IReadOnlyDictionary<string, string> reasons;
        if (primary.DependencyReasons.Count == 0) reasons = fallback.DependencyReasons;
        else if (fallback.DependencyReasons.Count == 0) reasons = primary.DependencyReasons;
        else
        {
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in primary.DependencyReasons) merged.TryAdd(k, v);
            foreach (var (k, v) in fallback.DependencyReasons) merged.TryAdd(k, v);
            reasons = merged;
        }
        return new(
            primary.Depends.Length > 0 ? primary.Depends : fallback.Depends,
            reasons,
            primary.Recommended.Count > 0 ? primary.Recommended : fallback.Recommended,
            primary.IncompatibleWith.Count > 0 ? primary.IncompatibleWith : fallback.IncompatibleWith,
            primary.OverlapsWith.Count > 0 ? primary.OverlapsWith : fallback.OverlapsWith);
    }

    public static ModCompatibilityReport Resolve(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModListing> catalog,
        IReadOnlySet<string>? builtInModules = null,
        bool preferInstalled = false)
    {
        var installedById = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in installed)
        {
            if (!string.IsNullOrEmpty(entry.Id))
                installedById.TryAdd(entry.Id, entry);
        }

        var catalogById = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, listing) in catalog)
        {
            string id = !string.IsNullOrEmpty(listing.Id) ? listing.Id : key;
            if (!string.IsNullOrEmpty(id))
                catalogById.TryAdd(id, listing);
        }

        string TitleOf(string id)
        {
            if (installedById.TryGetValue(id, out var entry) && entry.Name.Length > 0)
                return entry.DisplayTitle;
            if (catalogById.TryGetValue(id, out var listing) && listing.Name.Length > 0)
                return L.Text(listing.Name);
            return id;
        }

        ModRelationStatus StatusOf(string id, out bool isEnabled)
        {
            if (installedById.TryGetValue(id, out var entry))
            {
                isEnabled = entry.Enabled;
                return ModRelationStatus.Installed;
            }
            isEnabled = false;
            return catalogById.ContainsKey(id) ? ModRelationStatus.Available : ModRelationStatus.Unavailable;
        }

        ModMeta? MetadataOf(string id)
        {
            bool hasListing = catalogById.TryGetValue(id, out var listing);
            bool hasEntry = installedById.TryGetValue(id, out var entry);
            if (hasListing && hasEntry)
                return preferInstalled ? MergeMeta(FromEntry(entry!), FromListing(listing!)) : MergeMeta(FromListing(listing!), FromEntry(entry!));
            if (hasListing) return FromListing(listing!);
            if (hasEntry) return FromEntry(entry!);
            return null;
        }

        var targetMeta = MetadataOf(modId);
        var targetReasons = targetMeta?.DependencyReasons ?? ModRelationParser.EmptyReasons;
        var directRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (targetMeta is { } tm)
        {
            foreach (string dep in tm.Depends)
            {
                if (ModCatalog.ValidId(dep)
                    && !string.Equals(dep, modId, StringComparison.OrdinalIgnoreCase)
                    && builtInModules?.Contains(dep) != true)
                    directRequired.Add(dep);
            }
        }

        var required = new List<ResolvedModDependency>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };

        void Visit(string id, string parentReason, int depth)
        {
            if (depth > MaxDependencyDepth || required.Count >= MaxResolvedDependencies) return;
            if (builtInModules?.Contains(id) == true) return;
            if (!ModCatalog.ValidId(id) || visiting.Contains(id) || visited.Contains(id)) return;
            visiting.Add(id);
            var meta = MetadataOf(id);
            if (meta is { } m && depth < MaxDependencyDepth)
            {
                foreach (string child in m.Depends)
                {
                    if (required.Count >= MaxResolvedDependencies) break;
                    if (!ModCatalog.ValidId(child) || builtInModules?.Contains(child) == true) continue;
                    string childReason = m.DependencyReasons.TryGetValue(child, out var r) ? r : "";
                    Visit(child, childReason, depth + 1);
                }
            }
            visiting.Remove(id);
            if (required.Count < MaxResolvedDependencies && visited.Add(id))
            {
                var status = StatusOf(id, out bool isEnabled);
                string reason = targetReasons.TryGetValue(id, out var directReason) && directReason.Length > 0
                    ? directReason
                    : parentReason;
                required.Add(new ResolvedModDependency(id, TitleOf(id), reason, status, isEnabled, directRequired.Contains(id)));
            }
        }

        if (targetMeta is { } rootMeta)
        {
            foreach (string dep in rootMeta.Depends)
            {
                if (!ModCatalog.ValidId(dep) || builtInModules?.Contains(dep) == true) continue;
                string reason = targetReasons.TryGetValue(dep, out var r) ? r : "";
                Visit(dep, reason, 0);
            }
        }

        var requiredSet = new HashSet<string>(required.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var recommended = new List<ResolvedModDependency>();
        if (targetMeta is { } recMeta)
        {
            foreach (var rel in recMeta.Recommended)
            {
                if (!ModCatalog.ValidId(rel.Id)
                    || string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase)
                    || builtInModules?.Contains(rel.Id) == true
                    || requiredSet.Contains(rel.Id))
                    continue;
                var status = StatusOf(rel.Id, out bool isEnabled);
                recommended.Add(new ResolvedModDependency(rel.Id, TitleOf(rel.Id), rel.Reason, status, isEnabled, IsDirect: true));
            }
        }

        IReadOnlyList<ResolvedModRelation> CollectBidirectional(Func<ModMeta, IReadOnlyList<ModRelation>> selector)
        {
            var reasonsById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string otherId, string reason)
            {
                if (!ModCatalog.ValidId(otherId)
                    || string.Equals(otherId, modId, StringComparison.OrdinalIgnoreCase)
                    || builtInModules?.Contains(otherId) == true)
                    return;
                if (!reasonsById.TryGetValue(otherId, out var existing))
                    reasonsById[otherId] = reason;
                else if (string.IsNullOrEmpty(existing) && !string.IsNullOrEmpty(reason))
                    reasonsById[otherId] = reason;
            }

            if (targetMeta is { } tmRel)
            {
                foreach (var rel in selector(tmRel))
                    Add(rel.Id, rel.Reason);
            }

            foreach (var entry in installed)
            {
                if (string.Equals(entry.Id, modId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var rel in selector(FromEntry(entry)))
                {
                    if (string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase))
                        Add(entry.Id, rel.Reason);
                }
            }

            foreach (var listing in catalogById.Values)
            {
                if (string.Equals(listing.Id, modId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var rel in selector(FromListing(listing)))
                {
                    if (string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase))
                        Add(listing.Id, rel.Reason);
                }
            }

            return reasonsById
                .Select(kv =>
                {
                    var status = StatusOf(kv.Key, out bool isEnabled);
                    bool isActive = status == ModRelationStatus.Installed && isEnabled;
                    return new ResolvedModRelation(kv.Key, TitleOf(kv.Key), kv.Value, status, isEnabled, isActive);
                })
                .OrderByDescending(r => r.IsActive)
                .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        return new ModCompatibilityReport(
            modId,
            required,
            recommended,
            CollectBidirectional(m => m.IncompatibleWith),
            CollectBidirectional(m => m.OverlapsWith));
    }

    public static ModInstallPlan BuildInstallPlan(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModListing> catalog,
        IReadOnlySet<string>? builtInModules = null) =>
        new(modId, Resolve(modId, installed, catalog, builtInModules));
}
