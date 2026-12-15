using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Launcher.Core;

public sealed record ModPublisher(long RepositoryId, long OwnerId, ModSource Source)
{
    // The built-in shortcut must not confer first-party trust on a successor at the old URL.
    public bool Official => RepositoryId == 1449354012 && OwnerId == 349515513 && !Source.SourceOnly;
    public string Label => Source.SourceOnly ? $"{Source.Key} @ {Source.Branch}" : L.Text("{0} · stable releases", Source.Key);
    public string Details => L.Text("{0} · repository #{1} · publisher #{2}", Label, RepositoryId, OwnerId);
}

public sealed record ReleaseEvidence(long ReleaseId, long AssetId, string? Sha256, long HashAssetId)
{
    public static ReleaseEvidence From(ModRelease release, string? verified = null) =>
        new(release.ReleaseId, release.AssetId, verified ?? release.Sha256, release.Sha256 is null ? release.HashAssetId : 0);

    public bool Matches(ModRelease release) => ReleaseId == release.ReleaseId && AssetId == release.AssetId &&
        (release.Sha256 is not null ? release.Sha256 == Sha256 : HashAssetId > 0 && release.HashAssetId == HashAssetId);
}

// Selected means the player chose a future update source. Its release evidence is a review baseline,
// never an assertion that an existing local package was downloaded from that publisher.
public sealed record ModOrigin(int Schema, string Server, string Id, string Version, string Target,
    string Kind, ModPublisher? Publisher, ReleaseEvidence? Release, bool Selected = false);

public enum ModTrust { Ready, Choose, PublisherChanged, ReleaseChanged, Conflict, Unavailable }

/// <summary>The marker travels with its package, including moves into .replaced. A receipt in the
/// current Waypoint profile is inert unless the installed directory contains its exact SHA-256.</summary>
public static class ModOrigins
{
    public const string Marker = ".waypoint-origin";
    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, IgnoreReadOnlyProperties = true };
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    static bool Digest(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);
    public static bool ValidSlot(string id) => ModCatalog.ValidId(id) && !id.EndsWith('.') &&
        !id.Equals("mod-state.txt", StringComparison.OrdinalIgnoreCase);

    public static string ServerKey(string root)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Hash(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full));
    }

    static string Receipt(string data, string key) => Path.Combine(data, "mod-origins", key + ".json");

    static bool Valid(ModOrigin origin)
    {
        if (origin.Schema != 1 || !Digest(origin.Server) || string.IsNullOrWhiteSpace(origin.Id) || !ValidSlot(origin.Id) ||
            string.IsNullOrWhiteSpace(origin.Version) || origin.Version.Length > 128 || origin.Target is not ("Binaries" or "Source")) return false;
        if (origin.Kind == "folder") return origin.Publisher is null && origin.Release is null && !origin.Selected;
        if (origin.Publisher is not { RepositoryId: > 0, OwnerId: > 0, Source: { } source } publisher ||
            ModSource.Parse(source.Selection) != source || origin.Kind != (publisher.Official ? "official" : "manual")) return false;
        return origin.Release is not { } r || r.ReleaseId > 0 && r.AssetId > 0 &&
            (Digest(r.Sha256) || r.Sha256 is null && origin.Selected && r.HashAssetId > 0);
    }

    public static string Prepare(string data, ModOrigin origin)
    {
        if (!Valid(origin)) throw new InvalidDataException(L.Text("Cannot verify the repository and publisher. Refresh before installing."));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(origin, Json);
        string key = Hash(bytes), path = Receipt(data, key);
        if (!ModCatalog.Physical(path)) throw new IOException(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        return key;
    }

    public static ModOrigin? Read(string data, string root, ModEntry entry)
    {
        string target = entry.Project.Length == 0 ? "Binaries" : "Source";
        string folder = target == "Binaries" ? entry.Folder : ModCatalog.SourceModRoot(root, entry.Project);
        if (folder.Length == 0 || !ValidSlot(entry.Id)) return null;
        try
        {
            string marker = Path.Combine(folder, Marker);
            if (!File.Exists(marker) || !ModCatalog.Physical(marker) || new FileInfo(marker).Length != 64) return null;
            string key = File.ReadAllText(marker);
            if (!Digest(key)) return null;
            string path = Receipt(data, key);
            if (!File.Exists(path) || !ModCatalog.Physical(path) || new FileInfo(path).Length > 16384) return null;
            byte[] bytes = File.ReadAllBytes(path);
            if (Hash(bytes) != key) return null;
            var origin = JsonSerializer.Deserialize<ModOrigin>(bytes, Json);
            return origin is not null && Valid(origin) && origin.Server == ServerKey(root) && origin.Id == entry.Id &&
                origin.Version == entry.Version && origin.Target == target ? origin : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    public static ModTrust Evaluate(ModRepositoryView view, ModEntry? entry, ModRelease? offered)
    {
        if (view.Publisher is not { } publisher || !view.HistoryComplete || offered is { Identified: false }) return ModTrust.Unavailable;
        if (entry is null) return ModTrust.Ready;
        if (InstalledRelease(view, entry) is { Identified: false }) return ModTrust.Unavailable;
        if (entry.Origin?.Publisher is not { } saved) return ModTrust.Choose;
        if (saved.Source.Channel != publisher.Source.Channel) return ModTrust.Conflict;
        if (saved.RepositoryId != publisher.RepositoryId)
            return saved.Source.Key.Equals(publisher.Source.Key, StringComparison.OrdinalIgnoreCase) ? ModTrust.PublisherChanged : ModTrust.Conflict;
        if (saved.OwnerId != publisher.OwnerId) return ModTrust.PublisherChanged;
        if (entry.Origin.Release is { } previous)
        {
            var release = InstalledRelease(view, entry);
            if (release is null || !previous.Matches(release)) return ModTrust.ReleaseChanged;
        }
        return ModTrust.Ready;
    }

    public static ModRelease? InstalledRelease(ModRepositoryView view, ModEntry entry) =>
        view.History.GetValueOrDefault(entry.Id)?.FirstOrDefault(r => r.Version.ToString() == entry.Version);

    internal static ModEntry Inspect(string root, ModEntry entry)
    {
        if (!ValidSlot(entry.Id)) return entry;
        try
        {
            return entry with
            {
                InstallStamp = Stamp(entry.Folder, cached: true),
                SourceStamp = entry.Project.Length == 0 ? "absent" : Stamp(ModCatalog.SourceModRoot(root, entry.Project), cached: true),
                Origin = Read(SettingsStore.DataDirectory, root, entry),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return entry; }
    }

    static string Stamp(string folder, bool cached = false)
    {
        if (!Directory.Exists(folder)) return "absent";
        string StampFile(string name)
        {
            string path = Path.Combine(folder, name);
            if (!File.Exists(path)) return "-";
            if (!ModCatalog.Physical(path) || new FileInfo(path).Length > 131072) throw new IOException(path);
            return cached && name == "mod.json" ? ModCatalog.Fingerprint(path) : Hash(File.ReadAllBytes(path));
        }
        return StampFile("mod.json") + ":" + StampFile(Marker);
    }

    // A separate file beside the untrusted package carries the expected state of both slots.
    // The adapter checks these again under the mutation mutex before replacing any files.
    public static void Stage(string data, string root, string binaries, string staged, ModOrigin next, ModEntry? installed,
        bool choose = false, NativeMods.NativeModsClientStore.ClientSnapshot? client = null)
    {
        string binary = Path.Combine(binaries, next.Id), source = Path.Combine(root, "Mods", "Source", next.Id);
        if (!ValidSlot(next.Id) || next.Server != ServerKey(root) || !ModCatalog.Physical(binary) || !ModCatalog.Physical(source))
            throw new InvalidDataException(L.Text("The installed mod changed. Refresh and try again."));
        string b = Stamp(binary), s = Stamp(source);
        // A leftover ledger row after an interrupted uninstall is retired by PrepareClientChanges.
        // Only an actual client package occupies the slot.
        if (installed is null && (b != "absent" || s != "absent" || client?.Present == true))
            throw new InvalidDataException(next.Kind == "folder"
                ? L.Text("Uninstall {0} before installing another copy from a folder. Your settings will be kept.", next.Id)
                : L.Text("Another publisher or branch already uses this mod ID."));
        if (installed is { Project.Length: > 0 } && !Path.GetFullPath(ModCatalog.SourceModRoot(root, installed.Project)).Equals(
                Path.GetFullPath(source), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException(L.Text("The installed mod changed. Refresh and try again."));
        if (installed is null ? choose :
            installed.Id != next.Id || installed.InstallStamp != b || installed.SourceStamp != s ||
            Read(data, root, installed) != installed.Origin || (!choose && installed.Origin?.Publisher is null))
            throw new InvalidDataException(L.Text("The installed mod changed. Refresh and try again."));
        if (!choose && installed?.Origin?.Publisher is { } prior && (prior.RepositoryId != next.Publisher?.RepositoryId ||
            prior.OwnerId != next.Publisher.OwnerId || prior.Source.Channel != next.Publisher.Source.Channel))
            throw new InvalidDataException(L.Text("Another publisher or branch already uses this mod ID."));
        if (choose != next.Selected || choose && (next.Version != installed!.Version ||
            next.Target != (installed.Project.Length == 0 ? "Binaries" : "Source")))
            throw new InvalidDataException(L.Text("The installed mod changed. Refresh and try again."));
        var plan = new { next.Id, next.Target, Binary = b, Source = s, Package = choose ? null : Stamp(staged),
            Assembly = installed?.AssemblyFile, Fingerprint = installed?.Fingerprint,
            Key = Prepare(data, next), Client = client };
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(staged)!, "install.json"), JsonSerializer.SerializeToUtf8Bytes(plan));
    }
}
