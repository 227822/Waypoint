using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Launcher.Core;

/// <summary>Ready: already patched by a LocalExile, in either layout. Standalone: a client to copy, with its game files in
/// Content.ggpk. Steam: a client to copy that came from Steam, with its game files loose in Bundles2. Unsupported: a folder
/// of the game LocalExile runs nothing from (an Epic install, a Steam one without its index), found only to say so.</summary>
public enum ClientKind { Ready, Standalone, Steam, Unsupported }

/// <param name="KnownBuild">Whether its executable is the build LocalExile needs (<see cref="ClientLocator.Build"/>); null
/// when it has none to check.</param>
/// <param name="Build">The build's name when it is one Waypoint knows (<see cref="ClientLocator.BuildOf"/>).</param>
/// <param name="SteamIndexSha256">For a client whose game files are Steam's loose ones, prepared or not: the SHA-256 of
/// its <c>Bundles2/_.index.bin</c>, by which LocalExile knows whose build they are. Null for a standalone client.</param>
public sealed record FoundClient(string Folder, ClientKind Kind, long Bytes, bool? KnownBuild, string? Build = null, string? SteamIndexSha256 = null, string? DetectedVersion = null)
{
    public string Summary => L.Text(Kind switch
    {
        ClientKind.Ready => "Already prepared for LocalExile",
        ClientKind.Standalone => "Standalone client",
        ClientKind.Steam => "Client from Steam",
        _ => "LocalExile cannot use this install",
    }) + (Bytes > 0 ? $" · {Bytes / 1e9:0.#} GB" : "") + (Build is not null ? " · " + Build
        : DetectedVersion is not null ? " · " + L.Text("{0} (unsupported — needs {1})", DetectedVersion, string.Join(" / ", ClientLocator.Current))
        : KnownBuild == false ? " · " + L.Text("Unsupported version (needs {0})", string.Join(" / ", ClientLocator.Current)) : "");
    public bool Usable => Kind != ClientKind.Unsupported;
    /// <summary>Whether the folder has a usable layout AND a known client version LocalExile supports.</summary>
    public bool SupportedVersion => Usable && Build is not null && ClientLocator.IsCurrent(Build);
    /// <summary>Its game files are Steam's loose ones, whether a LocalExile prepared it or not.</summary>
    public bool FromSteam => SteamIndexSha256 is not null;
}

/// <param name="Searched">Where it looked, for the report when nothing is found.</param>
public sealed record ClientSearchResult(FoundClient[] Clients, string[] Searched, bool Limited);

/// <summary>Finds the player's game clients. Bounded and read-only: it never opens the game or changes a file. A LocalExile
/// runs only the client builds in its own list (<see cref="LocalExileBuilds"/>), whose executables have no version resource,
/// so a build is recognized by its hash; the point is to say which version a client is and to warn before a copy of 70 GB,
/// not to replace the server's own check when it makes the keys.</summary>
public static class ClientLocator
{
    /// <summary>The client versions the newest LocalExile runs, newest first: for a folder that has no LocalExile yet, and to
    /// tell a folder on an older LocalExile. A folder that has a LocalExile is asked instead (<see cref="Supported"/>).
    /// v0.2.0-beta moved to 3.29.3c and dropped 3.29.3b; v0.5.0-beta added 3.29.3d beside it.</summary>
    public static IReadOnlyList<string> Current { get; } = ["3.29.3d", "3.29.3c"];

    /// <summary>The newest of <see cref="Current"/>.</summary>
    public static string Build => Current[0];

    /// <summary>Whether <paramref name="client"/> is a verified, supported build for the target LocalExile folder.
    /// Unknown builds (such as newer retail 3.30 installs where <see cref="FoundClient.Build"/> is null) are always
    /// rejected so newcomers are never allowed to copy an incompatible client.</summary>
    public static bool IsSupportedClient(FoundClient client, IReadOnlyList<string>? supportedBuilds = null,
        IReadOnlyList<ListedBuild>? listedBuilds = null, bool allowOlderStandalone = false)
    {
        if (!client.Usable || client.Build is not { Length: > 0 } build) return false;
        if (client.FromSteam)
        {
            if (listedBuilds is { Count: > 0 })
            {
                if (!listedBuilds.Any(b => b.Version == build && b.SteamIndexSha256 is not null)) return false;
                if (!SteamFilesFit(listedBuilds, build, client.SteamIndexSha256)) return false;
            }
            return supportedBuilds is { Count: > 0 } ? supportedBuilds.Contains(build) : IsCurrent(build);
        }
        bool supported = supportedBuilds is { Count: > 0 } ? supportedBuilds.Contains(build) : IsCurrent(build);
        return supported || (allowOlderStandalone && LastVersionFor(build) is not null);
    }

    public static bool IsCurrent(string? build) => build is not null && Current.Contains(build);

    /// <summary>The last LocalExile made for an older client build: its release tag and the source commit (the head of the
    /// server's branch named after the build).</summary>
    public sealed record OlderVersion(string Release, string Commit);

    /// <summary>The builds Waypoint can name, newest first: the SHA-256 and length of their PathOfExile.exe, and for an older
    /// build the last LocalExile made for it, so that a player who has only that client can still play. A build has a row
    /// for each executable GGG shipped under its name: a hotfix keeps the name and changes the file.</summary>
    static readonly (string Name, string Hash, long Length, OlderVersion? Older)[] Builds =
    [
        // 3.29.3d (build 328228, GGG's patch of 2026-11-10): 3.29.3.5's code, which LocalExile runs from v0.5.0-beta.
        ("3.29.3d", "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d", 79_394_136, null),
        // The 3.29.3c release (build 327984), then its 3.29.3.5 hotfix (build 328126), which LocalExile runs with the same code.
        ("3.29.3c", "cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c", 79_394_136, null),
        ("3.29.3c", "01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf", 79_394_136, null),
        ("3.29.3b", "78a0e227189c263658a7f65a02f086428b859bfc114ae8e7ce8aab721ebd48d5", 79_345_496,
            new("v0.1.0-beta", "7724004c8f13fce2c5e8a8c29ff40ef4b4ef10de")),
    ];

    /// <summary>SHA-256 of the <see cref="Build"/> PathOfExile.exe as first released.</summary>
    public static string KnownExecutable => Builds.First(b => b.Name == Build).Hash;

    /// <summary>Builds a LocalExile folder's own list named (<see cref="LocalExileBuilds"/>): the executable's hash and the
    /// version it is. They are recognized like the rows above, so a build LocalExile comes to allow shows by its version
    /// without a new Waypoint.</summary>
    static readonly Dictionary<string, string> Learned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes in a LocalExile's list. A hash Waypoint has a row for keeps that row's name.</summary>
    public static void Learn(IEnumerable<ListedBuild> builds)
    {
        lock (Learned)
            foreach (var build in builds)
                if (!Builds.Any(b => b.Hash.Equals(build.ExecutableSha256, StringComparison.OrdinalIgnoreCase)) && Learned.TryAdd(build.ExecutableSha256, build.Version))
                    lock (Identified) Identified.Clear();
    }

    /// <summary>The original executables' fingerprints for a supported build, its hotfixes included; none for a build
    /// Waypoint does not know: unknown future builds are never repaired automatically.</summary>
    public static string[] ExecutableHashesFor(string? build)
    {
        lock (Learned)
            return [.. Builds.Where(b => b.Name == build).Select(b => b.Hash), .. Learned.Where(l => l.Value == build).Select(l => l.Key.ToLowerInvariant())];
    }

    /// <summary>The last LocalExile made for an older build; null for the current build or one Waypoint does not know.</summary>
    public static OlderVersion? LastVersionFor(string build) => Builds.FirstOrDefault(b => b.Name == build).Older;

    /// <summary>The older builds that still have a LocalExile of their own.</summary>
    public static IEnumerable<string> OlderBuilds => Builds.Where(b => b.Older is not null).Select(b => b.Name);

    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "ProgramData", "AppData", "$Recycle.Bin", "System Volume Information", "Recovery",
        ".git", ".vs", ".venv", "node_modules", "bin", "obj", "Bundles2", "logs"
    };

    /// <summary>What a folder is; null when it holds no client. The two layouts are told apart as LocalExile does
    /// (<c>ClientFiles.Resolve</c>): a Content.ggpk first, else Steam's loose files, known by <c>Bundles2/_.index.bin</c>,
    /// with the executable under one of the names LocalExile looks for (<c>ClientInstall.FindExecutable</c>).</summary>
    public static ClientKind? Classify(string folder)
    {
        bool File(string name) => System.IO.File.Exists(Path.Combine(folder, name));
        bool game = File("PathOfExile.exe") || File("Game.exe");
        if (File("Content.ggpk") && game)
            return File("Game.patched.exe") ? ClientKind.Ready : ClientKind.Standalone;
        if (File(Path.Combine("Bundles2", "_.index.bin")) && (game || File("PathOfExileSteam.exe")))
            return File("Game.patched.exe") ? ClientKind.Ready : ClientKind.Steam;
        return Directory.Exists(Path.Combine(folder, "Bundles2")) && (File("PathOfExileSteam.exe") || File("PathOfExile.exe") || File("PathOfExile_x64Steam.exe") || File("PathOfExileEGS.exe"))
            ? ClientKind.Unsupported : null;
    }

    /// <summary>Whether a folder holds a client LocalExile can run from, in either layout, prepared or not.</summary>
    public static bool IsClient(string folder) => Classify(folder) is ClientKind.Ready or ClientKind.Standalone or ClientKind.Steam;

    /// <summary>The original executable of a client folder (a Steam install's is PathOfExileSteam.exe).</summary>
    public static string? Executable(string folder) =>
        new[] { "PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe" }.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists);

    /// <summary>The SHA-256 of a client folder's <c>Bundles2/_.index.bin</c>: LocalExile knows a Steam install's game files
    /// by it (<c>ClientFiles.Problem</c>). Null for a standalone client, a folder without the file, or one that cannot be
    /// read. It reads some 20 MB: never on the UI thread.</summary>
    public static string? SteamIndexOf(string folder)
    {
        try
        {
            if (File.Exists(Path.Combine(folder, "Content.ggpk"))) return null;
            string index = Path.Combine(folder, "Bundles2", "_.index.bin");
            if (!File.Exists(index)) return null;
            using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether a LocalExile that lists these builds runs this client's Steam files: by LocalExile's own rule
    /// (<c>ClientInstall.FindExecutable</c>) the index must be the one listed for the client's version. A LocalExile with no
    /// list, or none that names an index, runs no Steam install.</summary>
    public static bool SteamFilesFit(IEnumerable<ListedBuild>? builds, string? version, string? steamIndexSha256) =>
        steamIndexSha256 is not null && builds is not null
        && builds.Any(b => b.SteamIndexSha256 == steamIndexSha256 && (version is null || b.Version == version));

    /// <summary>Whether a LocalExile folder runs a Steam install at all: its list names the index of at least one.</summary>
    public static bool RunsSteamFiles(string folder) => LocalExileBuilds.Of(folder) is { } builds && builds.Any(b => b.SteamIndexSha256 is not null);

    /// <summary>Whether a client's executable is the <see cref="Build"/> build; null when there is none, or it cannot be read.</summary>
    public static bool? IsKnownBuild(string folder) => Identify(folder) is { } build ? IsCurrent(build) : null;

    /// <summary>The named build of a client folder ("3.29.3b"); null when its executable is another one, missing or unreadable.</summary>
    public static string? BuildOf(string folder) => BuildOverride is { } read ? read(folder) : Identify(folder) is { Length: > 0 } build ? build : null;

    /// <summary>For tests only: what <see cref="BuildOf"/> answers instead of reading an executable (a test cannot make one of a
    /// real build's hash).</summary>
    public static Func<string, string?>? BuildOverride { get; set; }

    /// <summary>Whether version <paramref name="a"/> is older than <paramref name="b"/> ("3.29.3b" before "3.29.3c" before
    /// "3.30.0"); false when either does not read as a version of the game.</summary>
    public static bool IsOlder(string a, string b) => Parts(a) is { } x && Parts(b) is { } y && x.CompareTo(y) < 0;

    static (int, int, int, int)? Parts(string version) =>
        Regex.Match(version, @"\A(\d{1,4})\.(\d{1,4})\.(\d{1,4})([a-z]?)\z") is { Success: true } m
            ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Length == 0 ? 0 : m.Groups[4].Value[0] - 'a' + 1)
            : null;

    static readonly Dictionary<(string, long, DateTime), string> Identified = [];
    static readonly Dictionary<(string, long, DateTime), string> TaggedVersions = [];

    /// <summary>Anything this large is a game executable; the official launcher that can sit under the same name is well
    /// under a megabyte. (LocalExile's own check draws the same line.)</summary>
    const long GameExecutableSize = 16 << 20;

    /// <summary>Reads the Path of Exile version tag (<c>/tags/3.30.0e</c>) embedded in a game executable so unknown/newer
    /// builds can be named without a hardcoded hash table. Cached by path, size and time.</summary>
    public static string? DetectedVersionOf(string folder)
    {
        foreach (string name in new[] { "PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe" })
        {
            string executable = Path.Combine(folder, name);
            try
            {
                var file = new FileInfo(executable);
                if (!file.Exists || file.Length < GameExecutableSize) continue;
                var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
                string? tag;
                lock (TaggedVersions) TaggedVersions.TryGetValue(key, out tag);
                if (tag is null)
                {
                    tag = ReadVersionTag(executable) ?? "";
                    lock (TaggedVersions) TaggedVersions[key] = tag;
                }
                if (tag.Length > 0) return tag;
                // A full-sized PathOfExile.exe / PathOfExileSteam.exe is authoritative; never fall through to a stale Game.exe.
                if (name != "Game.exe") return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    static string? ReadVersionTag(string executable)
    {
        ReadOnlySpan<byte> needle = "/tags/"u8;
        const int chunkSize = 1 << 20;
        const int overlap = 64;
        byte[] buffer = new byte[chunkSize + overlap];
        using var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int carry = 0;
        while (true)
        {
            int read = stream.Read(buffer, carry, chunkSize);
            if (read == 0) break;
            int total = carry + read;
            var span = buffer.AsSpan(0, total);
            int pos = 0;
            while (pos < span.Length)
            {
                int found = span[pos..].IndexOf(needle);
                if (found < 0) break;
                int index = pos + found;
                // Require NUL (or start of buffer) immediately before "/tags/" to match exact embedded build tag strings.
                if (index == 0 || span[index - 1] == 0)
                {
                    int start = index + needle.Length;
                    int end = start;
                    while (end < span.Length && end - start < 24 && span[end] != 0) end++;
                    if (end < span.Length && span[end] == 0 && end > start)
                    {
                        string candidate = System.Text.Encoding.ASCII.GetString(span[start..end]);
                        if (Regex.IsMatch(candidate, @"\A\d{1,2}\.\d{1,3}\.\d{1,3}[a-z0-9._-]{0,10}\z"))
                            return candidate;
                    }
                }
                pos = index + needle.Length;
            }
            carry = Math.Min(overlap, total);
            Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
        }
        return null;
    }

    /// <summary>The build's name, "" for an executable of no known build, null when there is none or it cannot be read. A
    /// checkout's PathOfExile.exe can be the small launcher, so Game.exe is read when PathOfExile.exe is absent or smaller
    /// than <see cref="GameExecutableSize"/>; a full-sized PathOfExile.exe or PathOfExileSteam.exe is authoritative so a
    /// stale leftover Game.exe never masks an updated client. Remembered by path, size and time.</summary>
    static string? Identify(string folder)
    {
        bool any = false;
        foreach (string name in new[] { "PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe" })
        {
            string executable = Path.Combine(folder, name);
            try
            {
                var file = new FileInfo(executable);
                if (!file.Exists) continue;
                any = true;
                var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
                string? build;
                lock (Identified) Identified.TryGetValue(key, out build);
                if (build is null)
                {
                    build = "";
                    bool learned;
                    lock (Learned) learned = Learned.Count > 0;
                    if (Builds.Any(b => b.Length == file.Length) || learned && file.Length >= GameExecutableSize)
                    {
                        using var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
                        build = Builds.FirstOrDefault(b => b.Hash == hash).Name;
                        if (build is null) lock (Learned) build = Learned.GetValueOrDefault(hash);
                        build ??= "";
                    }
                    lock (Identified) Identified[key] = build;
                }
                if (build.Length > 0) return build;
                // A full game binary (e.g. retail 3.30 PathOfExile.exe) is authoritative: do not fall through to a stale Game.exe.
                if (name != "Game.exe" && file.Length >= GameExecutableSize) return "";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return any ? "" : null;
    }

    /// <summary>LocalExile's own name for the build a client folder holds ("3.29.3.5 hotfix of 2026-11-09, build 328126"),
    /// among the builds its list names: one version can be several builds. Null when the executable is none of them. It
    /// reads the whole executable: never on the UI thread.</summary>
    public static ListedBuild? ListedBuildOf(string folder, IEnumerable<ListedBuild> builds)
    {
        foreach (string name in new[] { "PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe" })
        {
            try
            {
                var file = new FileInfo(Path.Combine(folder, name));
                if (!file.Exists || file.Length < GameExecutableSize) continue;
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
                if (builds.FirstOrDefault(b => b.ExecutableSha256 == hash) is { } build) return build;
                if (name != "Game.exe") return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>The client versions a LocalExile folder runs, newest first: its own list when it has one
    /// (<see cref="LocalExileBuilds"/>, whose builds are then recognized here too), and otherwise the one version its
    /// release.json or release script names. Empty when nothing says.</summary>
    public static IReadOnlyList<string> Supported(string folder)
    {
        if (LocalExileBuilds.Of(folder) is { Count: > 0 } listed)
        {
            Learn(listed);
            return [.. listed.Select(b => b.Version).Distinct().OrderByDescending(v => Parts(v) ?? default)];
        }
        return Named(folder) is { } one ? [one] : [];
    }

    /// <summary>Whether the folder's LocalExile runs a client of this version.</summary>
    public static bool Supports(string folder, string build) => Supported(folder).Contains(build);

    /// <summary>The client version to hold a LocalExile folder's client against: the version of the client it has when its
    /// LocalExile runs that one, and otherwise the newest it runs. Null when nothing says what it runs.</summary>
    public static string? Needed(string folder)
    {
        var supported = Supported(folder);
        if (supported.Count == 0) return null;
        string client = Path.Combine(folder, "Client");
        return Directory.Exists(client) && BuildOf(client) is { } have && supported.Contains(have) ? have : supported[0];
    }

    /// <summary>The one client build a LocalExile folder names: a release's release.json; a checkout's release script names the
    /// one its release would be made for (a checkout pinned to an older version names its own). Null when neither says.</summary>
    static string? Named(string folder)
    {
        try
        {
            string manifest = Path.Combine(folder, "release.json");
            if (File.Exists(manifest))
            {
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty("client", out var client) && client.ValueKind == System.Text.Json.JsonValueKind.String
                    && client.GetString() is { Length: > 0 } name) return name;
            }
            string script = Path.Combine(folder, "scripts", "release", "build-release.ps1");
            if (File.Exists(script)) return NeededIn(File.ReadAllText(script));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        return null;
    }

    /// <summary>The client build a checkout's release script names (<c>client = '3.29.3c'</c>); null when it names none.</summary>
    public static string? NeededIn(string? releaseScript) =>
        releaseScript is not null && Regex.Match(releaseScript, @"\bclient\s*=\s*'([^']+)'") is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>The folder's Client\ holds a build older than its LocalExile needs, so it cannot log in: (what it has, what it
    /// needs). Null when it fits, or when either side is not a build Waypoint knows (LocalExile's own check has the last word).</summary>
    public static (string Have, string Need)? Outdated(string folder)
    {
        if (Needed(folder) is not { } need) return null;
        string client = Path.Combine(folder, "Client");
        return Directory.Exists(client) && BuildOf(client) is { } have && IsOlder(have, need) ? (have, need) : null;
    }

    /// <summary>The other way round: the folder's Client\ is newer than its LocalExile knows (a v0.1.0-beta release whose linked
    /// client the official launcher updated), so LocalExile has to be updated, not the client: (what it has, what it needs).</summary>
    public static (string Have, string Need)? Newer(string folder)
    {
        if (Needed(folder) is not { } need) return null;
        string client = Path.Combine(folder, "Client");
        return Directory.Exists(client) && BuildOf(client) is { } have && IsOlder(need, have) ? (have, need) : null;
    }

    /// <summary>The folder a client removal leaves while it deletes; the next removal finishes it.</summary>
    public const string RemovedClientFolder = ".waypoint-old-client";

    /// <summary>Where the old client's game settings (Client\config.json, which names LocalExile's own settings folder) wait for
    /// the new client.</summary>
    public static string SavedSettings(string folder) => Path.Combine(folder, "data", "client-config.waypoint.json");

    /// <summary>Takes Client\ out of a LocalExile folder, so that the next setup asks for a new one. Its config.json is kept first
    /// (<see cref="SavedSettings"/>), so that the new client keeps LocalExile's own game settings. A link (a shared or linked
    /// client) loses only the link: the folder it points to is never touched. A copy is first renamed, which fails as a whole
    /// while the game holds one of its files, and only then deleted; a delete cut short leaves <see cref="RemovedClientFolder"/>,
    /// which <see cref="FinishRemoval"/> finishes. Saves and keys are in data\ and stay.</summary>
    public static void RemoveClient(string folder)
    {
        string client = Path.Combine(folder, "Client"), old = Path.Combine(folder, RemovedClientFolder);
        FinishRemoval(folder);
        if (!Directory.Exists(client)) return;
        CheckoutIgnores.Ensure(folder);
        string settings = Path.Combine(client, "config.json"), saved = SavedSettings(folder);
        if (File.Exists(settings) && !File.Exists(saved))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            File.Copy(settings, saved);
        }
        if (new DirectoryInfo(client).Attributes.HasFlag(FileAttributes.ReparsePoint)) { Directory.Delete(client); return; }
        Directory.Move(client, old);
        DeleteTree(old);
    }

    /// <summary>Finishes a removal an earlier one left (<see cref="RemovedClientFolder"/>).</summary>
    public static void FinishRemoval(string folder)
    {
        string old = Path.Combine(folder, RemovedClientFolder);
        if (Directory.Exists(old)) DeleteTree(old);
    }

    /// <summary>The old client's game settings back into the new one (<see cref="RemoveClient"/>), once a client is in Client\.
    /// Settings the new client got meanwhile (the setup guide's) are kept, and the saved ones dropped. True when they came back.</summary>
    public static bool RestoreSettings(string folder)
    {
        string saved = SavedSettings(folder), client = Path.Combine(folder, "Client");
        if (!File.Exists(saved) || Executable(client) is null) return false;
        string settings = Path.Combine(client, "config.json");
        if (File.Exists(settings))
        {
            File.Delete(saved);
            return false;
        }
        File.Move(saved, settings);
        return true;
    }

    /// <summary>Deletes a folder without following a link inside it: a link is removed, never what it points to.</summary>
    internal static void DeleteTree(string folder)
    {
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null
                || (entry.Attributes != (FileAttributes)(-1) && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                entry.Delete();
                continue;
            }
            if (entry.Attributes != (FileAttributes)(-1) && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;
            if (entry is DirectoryInfo directory) DeleteTree(directory.FullName);
            else entry.Delete();
        }
        Directory.Delete(folder);
    }

    public static FoundClient? Describe(string folder)
    {
        if (Classify(folder) is not { } kind) return null;
        bool archive = File.Exists(Path.Combine(folder, "Content.ggpk"));
        long bytes = 0;
        try { if (archive) bytes = new FileInfo(Path.Combine(folder, "Content.ggpk")).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // A Steam install's game files are loose: the folder's own size, which is what a copy of it takes.
        if (!archive && kind != ClientKind.Unsupported) bytes = ClientVersions.SizeOf(folder);
        string? build = kind == ClientKind.Unsupported ? null : BuildOf(folder);
        string? detected = kind == ClientKind.Unsupported || build is not null ? null : DetectedVersionOf(folder);
        return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), kind, bytes, kind == ClientKind.Unsupported ? null : IsKnownBuild(folder),
            build, kind == ClientKind.Unsupported ? null : SteamIndexOf(folder), detected);
    }

    /// <summary>The usual places first (other checkouts' clients, what the installers recorded, the default folders), then a
    /// bounded walk of the fixed drives. A folder reached twice through a junction counts once.</summary>
    public static ClientSearchResult Find(IEnumerable<string> checkouts, CancellationToken cancellation = default, TimeSpan? timeLimit = null)
    {
        var searched = new List<string>();
        var named = new List<string>();
        foreach (string checkout in checkouts) named.Add(Path.Combine(checkout, "Client"));
        if (OperatingSystem.IsWindows())
        {
            searched.Add(L.Text("the Windows registry"));
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                foreach (string key in new[] { @"Software\GrindingGearGames\Path of Exile", @"Software\WOW6432Node\GrindingGearGames\Path of Exile" })
                {
                    using var install = hive.OpenSubKey(key);
                    if (install?.GetValue("InstallLocation") is string location && location.Length > 0) named.Add(location);
                }
            using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steam?.GetValue("SteamPath") is string steamPath && steamPath.Length > 0) named.Add(Path.Combine(steamPath, "steamapps", "common", "Path of Exile"));
        }
        if (OperatingSystem.IsLinux())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            searched.Add(L.Text("Steam's libraries"));
            named.AddRange(SteamClients(home));
            named.AddRange(WinePrefixClients());
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            named.Add(Path.Combine(Environment.GetFolderPath(folder), "Grinding Gear Games", "Path of Exile"));
            named.Add(Path.Combine(Environment.GetFolderPath(folder), "Epic Games", "PathOfExile"));
        }
        var drives = new List<string>();
        if (OperatingSystem.IsLinux()) drives.AddRange(HomeRoots());
        else foreach (var drive in DriveInfo.GetDrives())
        {
            try { if (drive.DriveType == DriveType.Fixed && drive.IsReady) drives.Add(drive.RootDirectory.FullName); }
            catch (IOException) { }
        }
        foreach (string drive in drives)
            foreach (string relative in new[] { "Path of Exile", @"Games\Path of Exile", @"Grinding Gear Games\Path of Exile", @"SteamLibrary\steamapps\common\Path of Exile" })
                named.Add(Path.Combine(drive, relative));
        searched.AddRange(drives);

        var found = new Dictionary<string, FoundClient>(StringComparer.OrdinalIgnoreCase);
        void Consider(string folder)
        {
            if (Describe(folder) is not { } client) return;
            found.TryAdd(RealPath(client.Folder), client);
        }
        foreach (string folder in named)
        {
            cancellation.ThrowIfCancellationRequested();
            try { Consider(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        bool limited = Walk(drives, Consider, cancellation, timeLimit ?? TimeSpan.FromSeconds(8));
        return new(found.Values.OrderBy(c => c.Kind).ThenByDescending(c => c.KnownBuild == true).ThenBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).ToArray(),
            searched.ToArray(), limited);
    }

    /// <summary>Where a Linux walk starts: a system's other mounts hold no game, and Games goes first, so that its Wine prefixes
    /// are reached within the walk's depth.</summary>
    static IEnumerable<string> HomeRoots()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { Path.Combine(home, "Games"), home }.Where(Directory.Exists);
    }

    /// <summary>Where Steam for Linux keeps itself: the links it makes in ~/.steam, its own folder, and the Flatpak's. One
    /// Steam is often reached by several of them (~/.steam/steam leads to ~/.local/share/Steam); <see cref="Find"/> counts a
    /// folder once by where it really is.</summary>
    public static IEnumerable<string> SteamRoots(string home) =>
    [
        Path.Combine(home, ".steam", "steam"),
        Path.Combine(home, ".steam", "root"),
        Path.Combine(home, ".local", "share", "Steam"),
        Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
        Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
    ];

    /// <summary>Path of Exile's app on Steam.</summary>
    const string SteamApp = "238960";

    /// <summary>The library folders a <c>libraryfolders.vdf</c> names: each <c>"path"</c> value, in its order, with Steam's
    /// escaping undone (a Windows library is written <c>C:\\Games</c>). Nothing else in the file is read.</summary>
    public static IReadOnlyList<string> SteamLibraryPaths(string vdf) =>
        [.. Regex.Matches(vdf, @"(?m)^\s*""path""\s+""((?:[^""\\]|\\.)*)""").Select(m => Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1"))
            .Where(path => path.Length > 0).Distinct()];

    /// <summary>The game's folder name in a library, from its <c>appmanifest_238960.acf</c>; null without one.</summary>
    public static string? SteamInstallDir(string manifest) =>
        Regex.Match(manifest, @"(?m)^\s*""installdir""\s+""([^""\\/]+)""") is { Success: true } dir && dir.Groups[1].Value is not ("." or "..") ? dir.Groups[1].Value : null;

    /// <summary>Path of Exile in every Steam library of every Steam root under <paramref name="home"/>: each root's own
    /// library, and the libraries its <c>libraryfolders.vdf</c> names, in the folder the library's manifest names (else
    /// the usual one). A walk of the home folder reaches none of them within its depth.</summary>
    public static IEnumerable<string> SteamClients(string home)
    {
        var libraries = new List<string>();
        foreach (string root in SteamRoots(home))
        {
            if (!Directory.Exists(root)) continue;
            libraries.Add(root);
            foreach (string vdf in new[] { Path.Combine(root, "steamapps", "libraryfolders.vdf"), Path.Combine(root, "config", "libraryfolders.vdf") })
            {
                try { if (File.Exists(vdf)) libraries.AddRange(SteamLibraryPaths(File.ReadAllText(vdf))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (string library in libraries.Distinct(StringComparer.Ordinal))
        {
            string steamapps = Path.Combine(library, "steamapps"), folder = "Path of Exile";
            try
            {
                if (Path.Combine(steamapps, $"appmanifest_{SteamApp}.acf") is var manifest && File.Exists(manifest)
                    && SteamInstallDir(File.ReadAllText(manifest)) is { } named) folder = named;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            yield return Path.Combine(steamapps, "common", folder);
        }
    }

    /// <summary>The installer's usual folders in each Wine prefix, and the folder it recorded there: the prefix's user.reg and
    /// system.reg are the Windows registry's files, with C:\ as drive_c.</summary>
    static IEnumerable<string> WinePrefixClients()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var prefixes = new List<string> { Path.Combine(home, ".wine") };
        if (Environment.GetEnvironmentVariable("WINEPREFIX") is { Length: > 0 } own) prefixes.Add(own);
        foreach (string games in new[] { Path.Combine(home, "Games"), Path.Combine(home, "Games", "umu") })
            if (Directory.Exists(games)) prefixes.AddRange(Directory.EnumerateDirectories(games));
        foreach (string prefix in prefixes)
        {
            string drive = Path.Combine(prefix, "drive_c");
            if (!Directory.Exists(drive)) continue;
            yield return Path.Combine(drive, "Path of Exile");
            yield return Path.Combine(drive, "Program Files (x86)", "Grinding Gear Games", "Path of Exile");
            foreach (string registry in new[] { "user.reg", "system.reg" })
                if (Path.Combine(prefix, registry) is var file && File.Exists(file)
                    && Regex.Match(File.ReadAllText(file), @"(?m)^""InstallLocation""=""[Cc]:\\\\(.+?)(?:\\\\)?""\s*$") is { Success: true } location)
                    yield return Path.Combine(drive, location.Groups[1].Value.Replace(@"\\", "/"));
        }
    }

    static bool Walk(IEnumerable<string> roots, Action<string> consider, CancellationToken cancellation, TimeSpan limit)
    {
        const int maximumDirectories = 20_000, depth = 3;
        var queue = new Queue<(string Path, int Depth)>(roots.Select(r => (r, depth)));
        var clock = Stopwatch.StartNew();
        int visited = 0;
        while (queue.TryDequeue(out var next))
        {
            cancellation.ThrowIfCancellationRequested();
            if (++visited > maximumDirectories || clock.Elapsed > limit) return true;
            try
            {
                consider(next.Path);
                if (next.Depth == 0) continue;
                foreach (var child in new DirectoryInfo(next.Path).EnumerateDirectories())
                    if (!Excluded.Contains(child.Name) && (child.Attributes & FileAttributes.ReparsePoint) == 0)
                        queue.Enqueue((child.FullName, next.Depth - 1));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
        }
        return false;
    }

    /// <summary>The folder a link leads to; a real folder is its own.</summary>
    public static string RealPath(string folder)
    {
        try { return new DirectoryInfo(folder).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return folder; }
    }
}
