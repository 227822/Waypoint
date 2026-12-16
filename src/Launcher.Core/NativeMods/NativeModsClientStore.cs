using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.NativeMods;

/// <summary>Compact NativeMods metadata surfaced in Waypoint's <see cref="ModEntry"/> and <see cref="ModListing"/>.</summary>
public sealed record NativeClientSummary(
    bool Required,
    string SdkVersionRange = ">=0.1.0-poc <2.0.0",
    bool RawAccess = false,
    string? RawAccessJustification = null,
    int ReplacesCount = 0,
    bool HasClientAssembly = false,
    int DatPatchCount = 0,
    IReadOnlyList<string>? SupportedBuilds = null,
    string? ClientAssembly = null,
    bool HasOtherMergedData = false)
{
    public bool NeedsCacheBridge => DatPatchCount > 0 || HasOtherMergedData;
}

/// <summary>Result of rebuilding or cleaning <c>Client/Mods/.merged-cache/</c>.</summary>
public sealed record MergedCacheOutcome(
    bool Rebuilt,
    bool Removed,
    string? Digest,
    string? Diagnostic,
    IReadOnlyList<string> IncludedMods,
    IReadOnlyList<string> MergedTables);

/// <summary>Result of deploying the client half of a dual-side mod into <c>Client/Mods/&lt;id&gt;/</c>.</summary>
public sealed record ClientModDeployResult(
    bool Succeeded,
    string Message,
    InstallAuditReport? Audit,
    MergedCacheOutcome? MergedCache);

/// <summary>
/// Coordinates dual-side mod inspection, validation, split server/client deployment, ledger tracking,
/// and deterministic <c>Client/Mods/.merged-cache/</c> rebuilds for Waypoint.
/// </summary>
public static class NativeModsClientStore
{
    public const string ClientModStateFileName = ".client-mod-state.json";

    public static string GetClientModStatePath(string root) =>
        Path.Combine(WaypointModInstaller.GetClientModsRoot(root), ClientModStateFileName);

    /// <summary>Parses a compact <see cref="NativeClientSummary"/> from a <c>mod.json</c> or <c>mods.json</c> <c>nativeClient</c> object.</summary>
    public static NativeClientSummary? TryReadSummary(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Object) return null;

        // Match DualModManifest's case-insensitive, last-value-wins binding for local
        // packages. CommunityCatalogue separately enforces exact keys on the feed.
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in field.EnumerateObject()) fields[property.Name] = property.Value;

        bool Bool(string name) => fields.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.True;
        string Text(string name, string fallback = "") =>
            fields.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
        int ArrayCount(string name) =>
            fields.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;
        int Int(string name) =>
            fields.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;

        string? justification = fields.TryGetValue("rawAccessJustification", out var j) && j.ValueKind == JsonValueKind.String
            ? j.GetString()
            : null;
        int replacesCount = fields.TryGetValue("replacesCount", out _) ? Int("replacesCount") : ArrayCount("replaces");
        int datPatchCount = Math.Max(Int("datPatchesCount"), ArrayCount("datPatches"));
        string rawAsm = Text("assembly");
        string? clientAsm = string.IsNullOrWhiteSpace(rawAsm) ? null : rawAsm;
        bool hasAsm = fields.TryGetValue("hasClientAssembly", out _)
            ? Bool("hasClientAssembly")
            : clientAsm is not null;
        string[] builds = fields.TryGetValue("supportedBuilds", out var b) && b.ValueKind == JsonValueKind.Array
            ? b.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0).ToArray()
            : ["3.29.3d", "3.29.3c"];

        return new NativeClientSummary(
            Required: Bool("required"),
            SdkVersionRange: Text("sdkVersionRange", ">=0.1.0-poc <2.0.0"),
            RawAccess: Bool("rawAccess"),
            RawAccessJustification: justification,
            ReplacesCount: replacesCount,
            HasClientAssembly: hasAsm,
            DatPatchCount: datPatchCount,
            SupportedBuilds: builds,
            ClientAssembly: clientAsm,
            HasOtherMergedData: ArrayCount("actionAliases") > 0 || ArrayCount("spritePatches") > 0
                || ArrayCount("textPatches") > 0 || ArrayCount("animationPatches") > 0);
    }

    internal static NativeClientSummary? ReadManifestClient(JsonElement manifest)
    {
        JsonElement client = default;
        foreach (var p in manifest.EnumerateObject())
            if (p.Name.Equals("nativeClient", StringComparison.OrdinalIgnoreCase))
                client = p.Value;
        return TryReadSummary(client);
    }

    /// <summary>Returns true if <paramref name="folder"/> contains a <c>mod.json</c> declaring a <c>nativeClient</c> block.</summary>
    public static bool HasNativeClientManifest(string folder) => ReadNativeClientSummary(folder) is not null;

    /// <summary>Returns true if <paramref name="folder"/> contains a <c>mod.json</c> with <c>nativeClient.required == true</c>.</summary>
    public static bool RequiresNativeClient(string folder) => ReadNativeClientSummary(folder)?.Required == true;

    /// <summary>Reads the compact <see cref="NativeClientSummary"/> from <paramref name="folder"/>/mod.json, or null when absent.</summary>
    public static NativeClientSummary? ReadNativeClientSummary(string folder)
    {
        string path = Path.Combine(folder, "mod.json");
        if (!File.Exists(path) || !ModCatalog.Physical(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return ReadManifestClient(doc.RootElement);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Checks package safety locally and asks the installed LECE to validate client data.</summary>
    public static InstallAuditReport AuditPackage(
        string packageDir,
        string root,
        bool allowRawAccess = false,
        bool allowConflicts = false,
        string? modFolder = null,
        bool includeLeceBridge = true)
    {
        var installer = new WaypointModInstaller();
        return installer.AuditPackage(packageDir, root, new InstallOptions
        {
            ModFolder = modFolder,
            AllowRawAccess = allowRawAccess,
            AllowConflicts = allowConflicts,
            RebuildMergedCache = false,
            IncludeLeceBridge = includeLeceBridge,
        });
    }

    /// <summary>
    /// Creates a clean server-only staging folder under <see cref="ModRepository.DownloadsFolder"/> (excluding client-only
    /// <c>payloadDir/</c>, <c>Client/</c>, <c>nativeClient.assembly</c>, and <c>bundleFile</c>) so Waypoint's adapter
    /// <c>ModBridge.ps1 InstallMod</c> deploys only server files into <c>Mods/Binaries/&lt;id&gt;/</c>.
    /// </summary>
    public static string PrepareServerStaging(string fullStagedDir, string id)
    {
        var manifest = DualModManifest.LoadFromFile(Path.Combine(fullStagedDir, "mod.json"));
        string payloadRoot = string.IsNullOrWhiteSpace(manifest.NativeClient?.PayloadDir)
            ? "client"
            : manifest.NativeClient.PayloadDir.Replace('\\', '/').Split('/')[0];
        string? clientAsm = manifest.NativeClient?.Assembly;
        string? bundleFile = manifest.NativeClient?.BundleFile;

        string work = Path.Combine(ModRepository.DownloadsFolder, Guid.NewGuid().ToString("N"));
        string serverFolder = Path.Combine(work, id);
        Directory.CreateDirectory(serverFolder);

        foreach (string file in Directory.EnumerateFiles(fullStagedDir, "*", SearchOption.AllDirectories))
        {
            string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(fullStagedDir, file));
            string[] parts = rel.Split('/');
            if (parts.Any(p => p is "bin" or "obj" or ".git" or ".vs")) continue;
            if (parts[0].Equals(payloadRoot, StringComparison.OrdinalIgnoreCase)) continue;
            if (parts[0].Equals("Client", StringComparison.OrdinalIgnoreCase) && parts.Length > 1) continue;
            if (clientAsm is not null && rel.Equals(clientAsm, StringComparison.OrdinalIgnoreCase)) continue;
            if (bundleFile is not null && rel.Equals(bundleFile, StringComparison.OrdinalIgnoreCase)) continue;

            string dest = Path.Combine(serverFolder, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }

        return serverFolder;
    }

    public sealed record ClientSnapshot(string Ledger, string Enabled, bool Present);

    public const string NativeStageFolder = ".waypoint-native";

    // Build the client payload and both metadata files off-line. ModBridge installs these
    // together with the server directory, provided the shared ledger still matches.
    public static ClientSnapshot PrepareClientChanges(string root, string work, string id, string? package, bool rawAccess, string? modFolder = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root))
            throw new IOException(L.Text("Cannot modify LECE in a linked Client folder."));
        string shadow = Path.Combine(work, NativeStageFolder);
        string client = WaypointModInstaller.GetClientModsRoot(shadow);
        Directory.CreateDirectory(client);
        string Copy(string path)
        {
            if (!File.Exists(path)) return "-";
            if (!ModCatalog.Physical(path)) throw new IOException(path);
            string dest = Path.Combine(client, Path.GetFileName(path));
            File.Copy(path, dest);
            using var stream = File.OpenRead(dest);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        var snapshot = new ClientSnapshot(Copy(WaypointModInstaller.GetLedgerPath(root)), Copy(GetClientModStatePath(root)),
            Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(root), id)));
        if (package is null)
        {
            // The adapter swaps these files with the server mod. Only the live checkout has a host and payloads.
            RemoveDeployment(shadow, id);
            return snapshot;
        }
        var audit = new WaypointModInstaller().Install(package, shadow, new InstallOptions
        {
            InstalledPatchRoot = root, ModFolder = modFolder,
            AllowRawAccess = rawAccess, DeployServerFiles = false, UpdateModState = false, RebuildMergedCache = false,
        });
        if (!audit.Succeeded || audit.ModId != id)
            throw new InvalidDataException(audit.FailureReason ?? L.Text("Client mod installation was blocked by validation."));
        bool enabled = ModCatalog.ReadChoices(modFolder ?? Path.Combine(root, "Mods", "Binaries"))
            .GetValueOrDefault(id, DualModManifest.LoadFromFile(Path.Combine(package, "mod.json")).Enabled);
        WriteClientModState(shadow, id, enabled);
        return snapshot;
    }

    /// <summary>
    /// Deploys the client payload of a validated dual-side mod into <c>Client/Mods/&lt;id&gt;/</c>, updates
    /// <c>Client/Mods/.nativemods-ledger.json</c> and <c>.client-mod-state.json</c>, and deterministically rebuilds
    /// <c>Client/Mods/.merged-cache/</c> through LECE for the active mod folder.
    /// </summary>
    public static ClientModDeployResult DeployClientHalf(
        string packageDir,
        string root,
        bool? enableOverride = null,
        bool allowRawAccess = false,
        bool allowConflicts = false,
        string? modFolder = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root))
            return new(false, L.Text("Cannot modify LECE in a linked Client folder."), null, null);

        CheckoutIgnores.Ensure(root);
        var priorLedger = WaypointModInstaller.ReadLedger(root);
        var installer = new WaypointModInstaller();

        // Install client files + ledger only; ModBridge.ps1 owns Mods/Binaries/<id>/ and mod-state.txt.
        var audit = installer.Install(packageDir, root, new InstallOptions
        {
            ModFolder = modFolder,
            AllowRawAccess = allowRawAccess,
            AllowConflicts = allowConflicts,
            EnableOnInstall = enableOverride,
            RebuildMergedCache = false,
            DeployServerFiles = false,
            UpdateModState = false,
        });

        if (!audit.Succeeded)
            return new(false, audit.FailureReason ?? L.Text("Client mod installation was blocked by validation."), audit, null);

        bool hadMergedContent = priorLedger.Mods.FirstOrDefault(m => m.Id.Equals(audit.ModId, StringComparison.OrdinalIgnoreCase)) is { } priorRecord
            && HasMergedCacheContent(priorRecord);
        var choices = ModCatalog.ReadChoices(modFolder ?? WaypointModInstaller.GetServerBinariesRoot(root));
        var deployedRecord = WaypointModInstaller.ReadLedger(root).Mods
            .FirstOrDefault(m => m.Id.Equals(audit.ModId, StringComparison.OrdinalIgnoreCase));
        bool defaultEnabled = deployedRecord?.Manifest.Enabled ?? true;
        bool isEnabled = enableOverride ?? choices.GetValueOrDefault(audit.ModId, defaultEnabled);
        WriteClientModState(root, audit.ModId, isEnabled);

        MergedCacheOutcome? cache = null;
        if (hadMergedContent
            || audit.DatPatches is { Count: > 0 }
            || (deployedRecord is not null && HasMergedCacheContent(deployedRecord)))
            cache = RebuildMergedCacheForEnabledMods(root, modFolder);

        return new(true, L.Text("Deployed LECE client payload for {0}.", audit.ModName), audit, cache);
    }

    /// <summary>Syncs enable state into <c>Client/Mods/.client-mod-state.json</c> and rebuilds <c>.merged-cache/</c> when a mod with merged-cache patches toggles.</summary>
    public static MergedCacheOutcome? OnModEnabledChanged(string root, string modId, bool enabled, string? modFolder = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root)) return null;

        var ledger = WaypointModInstaller.ReadLedger(root);
        var record = ledger.Mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (record is null) return null;

        WriteClientModState(root, record.Id, enabled);

        if (!HasMergedCacheContent(record)) return null;

        return RebuildMergedCacheForEnabledMods(root, modFolder);
    }

    /// <summary>Updates the ledger, removes client enable state, and rebuilds or cleans <c>Client/Mods/.merged-cache/</c> after uninstall.</summary>
    public static MergedCacheOutcome? OnModUninstalled(
        string root, string modId, string? modFolder = null, string? stockClientDirectory = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root)) return null;
        var removed = RemoveDeployment(root, modId);
        if (removed is null || (!HasMergedCacheContent(removed) && !Directory.Exists(WaypointModInstaller.GetMergedCacheDirectory(root))))
            return null;

        return RebuildMergedCacheForEnabledMods(root, modFolder, stockClientDirectory);
    }

    private static InstalledDualModRecord? RemoveDeployment(string root, string modId)
    {
        RemoveClientModState(root, modId);
        var ledger = WaypointModInstaller.ReadLedger(root);
        var removed = ledger.Mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (removed is null) return null;
        var remaining = ledger.Mods.Where(m => !m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase)).ToList();
        WaypointModInstaller.WriteLedger(root, ledger with { UpdatedUtc = DateTimeOffset.UtcNow, Mods = remaining });
        return removed;
    }

    /// <summary>Whether a mod has a client half installed: a <c>Client/Mods/&lt;id&gt;/</c> folder or a ledger record.</summary>
    public static bool HasClientHalf(string root, string modId) =>
        modId is not ("" or "." or "..") && modId.IndexOfAny(['/', '\\', ':']) < 0
        && !LeceBridgeInvoker.IsLinkedClient(root)
        && (Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId))
            || WaypointModInstaller.ReadLedger(root).Mods.Any(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Whether a dual-side mod's client half is deployed in <c>Client/Mods/&lt;id&gt;/</c> with its
    /// <c>mod.json</c> and declared client assembly (if any).</summary>
    public static bool IsClientHalfInstalled(string root, string modId, NativeClientSummary? summary)
    {
        if (summary is null || !ModCatalog.ValidId(modId)) return false;
        string dir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        if (!File.Exists(Path.Combine(dir, "mod.json"))) return false;
        if (!string.IsNullOrWhiteSpace(summary.ClientAssembly))
            return DualModManifest.IsSafeAssemblyFileName(summary.ClientAssembly)
                && File.Exists(Path.Combine(dir, summary.ClientAssembly));
        return true;
    }

    /// <summary>Returns the display names of enabled dual-side mods in the active mod folder whose LECE client half is
    /// not deployed in <c>Client/Mods/&lt;id&gt;/</c>.</summary>
    public static IReadOnlyList<string> FindMissingClientHalves(string root, string? modFolder = null)
    {
        var missing = new List<string>();
        string serverModsRoot = modFolder ?? Path.Combine(root, "Mods", "Binaries");
        if (!Directory.Exists(serverModsRoot) || !ModCatalog.Physical(serverModsRoot)) return missing;

        var choices = ModCatalog.ReadChoices(serverModsRoot);
        foreach (string dir in Directory.EnumerateDirectories(serverModsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string id = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(id) || id.StartsWith('.') || !ModCatalog.ValidId(id)) continue;
            string manifestPath = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifestPath) || !ModCatalog.Physical(manifestPath)) continue;

            try
            {
                var manifest = DualModManifest.LoadFromFile(manifestPath);
                if (manifest.NativeClient is null) continue;
                if (!choices.GetValueOrDefault(id, manifest.Enabled)) continue;
                var summary = ReadNativeClientSummary(dir);
                if (!IsClientHalfInstalled(root, id, summary))
                    missing.Add(manifest.DisplayName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        return missing;
    }

    /// <summary>After an install whose <c>mod.json</c> declares no <c>nativeClient</c>: moves an earlier version's
    /// <c>Client/Mods/&lt;id&gt;/</c> into <c>Mods/.replaced/</c> (as ModBridge does on uninstall) and drops its ledger record,
    /// client state and merged-cache rows, so its client half stops loading. Null when the mod had no client half.</summary>
    public static MergedCacheOutcome? RetireClientHalf(
        string root, string modId, string? modFolder = null, string? stockClientDirectory = null)
    {
        if (!HasClientHalf(root, modId)) return null;
        string clientDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        if (Directory.Exists(clientDir))
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
            string aside = Path.Combine(root, "Mods", ".replaced", stamp, "Client", modId);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            Directory.Move(clientDir, aside);
        }
        return OnModUninstalled(root, modId, modFolder, stockClientDirectory);
    }

    /// <summary>
    /// Rebuilds <c>Client/Mods/.merged-cache/</c> deterministically from all currently <b>enabled</b> installed mods
    /// that declare <c>nativeClient.datPatches</c>, <c>nativeClient.actionAliases</c>, <c>nativeClient.spritePatches</c>,
    /// <c>nativeClient.textPatches</c>, or <c>nativeClient.animationPatches</c>.
    /// </summary>
    public static MergedCacheOutcome RebuildMergedCacheForEnabledMods(
        string root, string? modFolder = null, string? stockClientDirectory = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root))
            return new(false, false, null, L.Text("Cannot modify LECE in a linked Client folder."), [], []);

        var ledger = WaypointModInstaller.ReadLedger(root);
        var active = ActiveClientMods(root, ledger, modFolder);
        string mergedDir = WaypointModInstaller.GetMergedCacheDirectory(root);
        bool existed = Directory.Exists(mergedDir);
        var bridge = new LeceBridgeInvoker(root, active.EnabledModIds, stockClientDirectory);

        void SaveDigest(string? digest)
        {
            var now = DateTimeOffset.UtcNow;
            WaypointModInstaller.WriteLedger(root, ledger with
            {
                UpdatedUtc = now,
                MergedCacheDigest = digest,
                MergedCacheUpdatedUtc = digest is null ? null : now,
            });
        }

        // Never leave a mismatched cache mounted, even if LECE was removed or failed mid-rebuild.
        MergedCacheOutcome Clear(string? diagnostic)
        {
            CleanMergedCache(root, bridge);
            if (ledger.MergedCacheDigest is not null || ledger.MergedCacheUpdatedUtc is not null)
                SaveDigest(null);
            return new(false, existed, null, diagnostic, [], []);
        }

        if (active.MergedModIds.Count == 0)
            return Clear(null);

        // Sample before invoking LECE so a file replaced during the rebuild makes the next check stale.
        string environment = EnvironmentStamp(root, active.MergedModIds, stockClientDirectory);
        var response = bridge.RebuildCache();
        if (!response.Ok || !response.Rebuilt)
        {
            if (string.Equals(response.StockDatSourceKind, "none", StringComparison.OrdinalIgnoreCase))
                return Clear(L.Text("LECE could not find the stock game files. Check Client/Content.ggpk, Client/Bundles2/_.index.bin or Client/Data/*.datc64."));
            return Clear(response.Error ?? L.Text("LECE could not build the enabled mods' game data."));
        }

        string stamp = EnvironmentStampPath(root);
        string temp = stamp + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, environment);
            File.Move(temp, stamp, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }

        string? digest = response.ContentRowMapDigest ?? response.GameplayDigest ?? response.CosmeticDigest;
        SaveDigest(digest);
        string? warning = response.Warnings.Count == 0 ? null : string.Join("\n", response.Warnings);
        return new(true, false, digest, warning, response.IncludedMods, response.MergedTables);
    }

    internal static void CleanMergedCache(string root, LeceBridgeInvoker bridge)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root)) return;
        if (!Directory.Exists(WaypointModInstaller.GetClientModsRoot(root))) return;
        string path = WaypointModInstaller.GetMergedCacheDirectory(root);
        if (Directory.Exists(path))
        {
            // Local deletion is the fallback when the installed runtime cannot clean its own cache.
            if (bridge.CleanCache().Availability == LeceBridgeAvailability.LinkedClient) return;
            if (Directory.Exists(path))
            {
                if (new DirectoryInfo(path).LinkTarget is not null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(path);
                else
                    ClientLocator.DeleteTree(path);
            }
        }
        File.Delete(EnvironmentStampPath(root));
        File.Delete(path + ".inputs");
    }

    private static string EnvironmentStampPath(string root) => WaypointModInstaller.GetMergedCacheDirectory(root) + ".env";

    // LECE fingerprints mod content. Supplement that with cheap metadata for the runtime and stock client.
    private static string EnvironmentStamp(string root, IReadOnlyList<string> mergedModIds, string? stockClientDirectory)
    {
        string client = WaypointExtenderManager.GetClientDir(root);
        string host = WaypointExtenderManager.GetManagedHostDir(root);
        string stock = Path.GetFullPath(stockClientDirectory ?? client);
        var entries = new List<(string Key, FileInfo File)>();

        void AddFile(string key, string path)
        {
            var info = new FileInfo(path);
            if (info.Exists) entries.Add((key, info));
        }

        void AddDatFiles(string prefix, string directory)
        {
            if (!Directory.Exists(directory)) return;
            foreach (string path in Directory.EnumerateFiles(directory, "*.datc64").Order(StringComparer.Ordinal))
                AddFile(prefix + Path.GetFileName(path), path);
        }

        AddFile("host/" + LeceBridgeInvoker.FileName, Path.Combine(host, LeceBridgeInvoker.FileName));
        AddFile("host/LocalExile.Client.AssetPipeline.dll", Path.Combine(host, "LocalExile.Client.AssetPipeline.dll"));
        AddFile("host/LocalExile.Client.Sdk.dll", Path.Combine(host, "LocalExile.Client.Sdk.dll"));
        AddFile("stock/Bundles2/_.index.bin", Path.Combine(stock, "Bundles2", "_.index.bin"));
        AddFile("stock/Content.ggpk", Path.Combine(stock, "Content.ggpk"));
        AddDatFiles("stock/", stock);
        AddDatFiles("stock/Data/", Path.Combine(stock, "Data"));

        // Loose stock UIImages1.txt and textPatch targets can feed merged overlays without any .datc64 changes.
        if (DualModPackageValidator.ResolveCaseInsensitiveFile(stock, "Art/UIImages1.txt") is { } uiImages)
            AddFile("stock/Art/UIImages1.txt", uiImages);

        var textTargets = new SortedSet<string>(StringComparer.Ordinal);
        string modsDir = WaypointModInstaller.GetClientModsRoot(root);
        foreach (string modId in mergedModIds)
        {
            string modDir = Path.Combine(modsDir, modId);
            string manifestPath = Path.Combine(modDir, "mod.json");
            if (!File.Exists(manifestPath) || !DualModPackageValidator.IsPhysicalPath(manifestPath)) continue;
            try
            {
                var manifest = DualModManifest.LoadFromFile(manifestPath);
                if (manifest.NativeClient is not { TextPatches.Count: > 0 } nc) continue;
                string payloadDir = string.IsNullOrWhiteSpace(nc.PayloadDir) ? "client" : nc.PayloadDir;
                string[] bases = [Path.Combine(modDir, "files"), modDir, Path.Combine(modDir, payloadDir), Path.Combine(modDir, "client")];
                foreach (string rel in nc.TextPatches)
                {
                    if (!DualModPackageValidator.IsSafeRelativeVirtualPath(rel)) continue;
                    string? patchFile = bases
                        .Select(b => DualModPackageValidator.ResolveCaseInsensitiveFile(b, rel))
                        .FirstOrDefault(p => p is not null && DualModPackageValidator.IsPhysicalPath(p));
                    if (patchFile is null) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(patchFile),
                        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!prop.Name.Equals("targetPath", StringComparison.OrdinalIgnoreCase) || prop.Value.ValueKind != JsonValueKind.String)
                            continue;
                        string target = DualModPackageValidator.NormalizeVirtualPath(prop.Value.GetString() ?? "");
                        if (DualModPackageValidator.IsSafeRelativeVirtualPath(target))
                            textTargets.Add(target.ToLowerInvariant());
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        foreach (string target in textTargets)
        {
            if (DualModPackageValidator.ResolveCaseInsensitiveFile(stock, target) is { } looseTarget)
                AddFile("stock/text/" + target, looseTarget);
        }

        var inputs = new
        {
            Build = ClientLocator.BuildOf(client),
            Stock = stock,
            Mods = mergedModIds,
            Files = entries.Select(e => new { e.Key, e.File.Length, e.File.LastWriteTimeUtc.Ticks }),
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs)));
    }

    internal static bool HasMergedCacheContent(InstalledDualModRecord record) =>
        record.DatPatches is { Count: > 0 } || HasMergedCacheContent(record.Manifest.NativeClient);

    internal static bool HasMergedCacheContent(NativeClientManifest? client) =>
        client is { DatPatches.Count: > 0 } or { ActionAliases.Count: > 0 } or { SpritePatches.Count: > 0 } or { TextPatches.Count: > 0 } or { AnimationPatches.Count: > 0 };

    // The client ledger is shared across server mod folders. A missing server half must not
    // turn on a parked client mod just because its manifest defaults to enabled.
    internal static Dictionary<string, bool> ActiveChoices(string folder, DeploymentLedger ledger)
    {
        var choices = ModCatalog.ReadChoices(folder);
        foreach (var mod in ledger.Mods)
            if (!ModCatalog.ValidId(mod.Id) || !HasNativeClientManifest(Path.Combine(folder, mod.Id)))
                choices[mod.Id] = false;
        return choices;
    }

    internal static List<InstalledDualModRecord> EnabledRecords(string root, DeploymentLedger ledger, string? modFolder = null)
    {
        var choices = ActiveChoices(modFolder ?? Path.Combine(root, "Mods", "Binaries"), ledger);
        return ledger.Mods
            .Where(m => choices.GetValueOrDefault(m.Id, m.Manifest.Enabled))
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal sealed record ActiveMods(IReadOnlyList<string> EnabledModIds, IReadOnlyList<string> MergedModIds, bool PendingRestore);

    // Explicit IDs override LECE's own discovery, including its files.off guard. Keep the ledger's
    // desired choices separate so SyncClientHalves can still restore a newly enabled payload.
    internal static ActiveMods ActiveClientMods(string root, DeploymentLedger ledger, string? modFolder)
    {
        string mods = WaypointModInstaller.GetClientModsRoot(root);
        var enabled = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        bool pendingRestore = false;
        foreach (var record in EnabledRecords(root, ledger, modFolder))
        {
            if (IsParked(Path.Combine(mods, record.Id)))
            {
                pendingRestore |= HasMergedCacheContent(record);
                continue;
            }
            enabled.Add(record.Id);
            if (HasMergedCacheContent(record)) merged.Add(record.Id);
        }
        foreach (var manifest in StandaloneClientMods(root, ledger))
        {
            enabled.Add(manifest.Id);
            if (HasMergedCacheContent(manifest.NativeClient)) merged.Add(manifest.Id);
        }
        return new([.. enabled], [.. merged], pendingRestore);
    }

    private static bool IsParked(string directory) =>
        Directory.Exists(Path.Combine(directory, "files.off")) && !Directory.Exists(Path.Combine(directory, "files"));

    internal static IEnumerable<DualModManifest> StandaloneClientMods(string root, DeploymentLedger ledger)
    {
        string mods = WaypointModInstaller.GetClientModsRoot(root);
        if (!Directory.Exists(mods)) yield break;
        var managed = ledger.Mods.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var states = ReadClientModStates(root);
        foreach (string dir in Directory.EnumerateDirectories(mods))
        {
            string folder = Path.GetFileName(dir);
            if (folder.StartsWith('.') || managed.Contains(folder) || IsParked(dir)) continue;
            string path = Path.Combine(dir, "mod.json");
            if (!File.Exists(path) || !DualModPackageValidator.IsPhysicalPath(path)) continue;
            DualModManifest manifest;
            try { manifest = DualModManifest.LoadFromFile(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { continue; }
            if (manifest.NativeClient is not null && manifest.Enabled && !managed.Contains(manifest.Id)
                && states.GetValueOrDefault(manifest.Id, true))
                yield return manifest;
        }
    }

    public static bool IsMergedCacheCurrent(string root, string? modFolder = null, string? stockClientDirectory = null)
    {
        if (LeceBridgeInvoker.IsLinkedClient(root)) return false;
        var active = ActiveClientMods(root, WaypointModInstaller.ReadLedger(root), modFolder);
        if (active.PendingRestore) return false;
        string cache = WaypointModInstaller.GetMergedCacheDirectory(root);
        if (active.MergedModIds.Count == 0)
            return !Directory.Exists(cache) && !File.Exists(EnvironmentStampPath(root)) && !File.Exists(cache + ".inputs");

        string stamp = EnvironmentStampPath(root);
        try
        {
            if (!Directory.Exists(cache) || !File.Exists(stamp)
                || File.ReadAllText(stamp) != EnvironmentStamp(root, active.MergedModIds, stockClientDirectory))
                return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }

        var bridge = new LeceBridgeInvoker(root, active.EnabledModIds, stockClientDirectory);
        return bridge.CheckCache() is { Ok: true, IsCurrent: true, HasMergedContent: true };
    }

    public static Dictionary<string, bool> ReadClientModStates(string root)
    {
        string path = GetClientModStatePath(root);
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(path)) ?? [])
                states[pair.Key] = pair.Value;
            return states;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void WriteClientModState(string root, string modId, bool enabled)
    {
        var map = ReadClientModStates(root);
        map[modId] = enabled;
        SaveClientModStates(root, map);
        ApplyClientEnabled(root, modId, enabled);
    }

    /// <summary>Makes every client half follow its mod's choice in <c>mod-state.txt</c>, which the server also changes
    /// (<c>/mod_disable</c>): run before the client starts. Returns what could not be changed.</summary>
    public static IReadOnlyList<string> SyncClientHalves(string root, string? modFolder = null) =>
        SyncClientHalves(root, modFolder, out _);

    /// <summary>Makes every client half follow its mod's choice in <c>mod-state.txt</c> and reports whether any client mod files changed on disk.</summary>
    public static IReadOnlyList<string> SyncClientHalves(string root, string? modFolder, out bool changed)
    {
        var failed = new List<string>();
        changed = false;
        if (LeceBridgeInvoker.IsLinkedClient(root)) return failed;
        var ledger = WaypointModInstaller.ReadLedger(root);
        var on = EnabledRecords(root, ledger, modFolder).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // LECE reads this file on startup without explicit IDs. Mirror every ledger choice.
        var states = ReadClientModStates(root);
        bool stateChanged = false;
        foreach (var mod in ledger.Mods)
        {
            bool enabled = on.Contains(mod.Id);
            try
            {
                if (ApplyClientEnabled(root, mod.Id, enabled))
                    changed = true;
                if (!states.TryGetValue(mod.Id, out bool previous) || previous != enabled)
                {
                    states[mod.Id] = enabled;
                    stateChanged = true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { failed.Add($"{mod.Id}: {e.Message}"); }
        }
        if (stateChanged)
        {
            try { SaveClientModStates(root, states); changed = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed.Add(e.Message); }
        }
        return failed;
    }

    // LECE loads a client half by "enabled" in its own mod.json, and mounts its files folder whatever that says: a mod that
    // is off has it set aside.
    private static bool ApplyClientEnabled(string root, string modId, bool enabled)
    {
        string dir = Path.Combine(WaypointModInstaller.GetClientModsRoot(root), modId);
        string manifest = Path.Combine(dir, "mod.json");
        if (!File.Exists(manifest)) return false;

        bool mutated = false;
        var json = JsonNode.Parse(File.ReadAllText(manifest),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        string key = json?.Select(pair => pair.Key).FirstOrDefault(k => k.Equals("enabled", StringComparison.OrdinalIgnoreCase)) ?? "enabled";
        if (json is not null && (json[key] is JsonValue value && value.TryGetValue(out bool now) ? now : true) != enabled)
        {
            json[key] = enabled;
            string tmp = manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, manifest, overwrite: true);
            mutated = true;
        }

        string files = Path.Combine(dir, "files"), off = Path.Combine(dir, "files.off");
        var (from, to) = enabled ? (off, files) : (files, off);
        if (Directory.Exists(from) && !Directory.Exists(to))
        {
            Directory.Move(from, to);
            mutated = true;
        }
        return mutated;
    }

    internal static void RemoveClientModState(string root, string modId)
    {
        string path = GetClientModStatePath(root);
        if (!File.Exists(path)) return;
        var map = ReadClientModStates(root);
        if (map.Remove(modId)) SaveClientModStates(root, map);
    }

    private static void SaveClientModStates(string root, Dictionary<string, bool> map)
    {
        string path = GetClientModStatePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
