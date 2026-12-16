using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Launcher.Core;
using Launcher.Core.NativeMods;

namespace LocalExile.Client.Waypoint;

/// <summary>
/// Options controlling how <see cref="WaypointModInstaller"/> deploys a dual-side mod.
/// </summary>
public sealed record InstallOptions
{
    /// <summary>Current NativeMods Client SDK version used to check <c>nativeClient.sdkVersionRange</c>.</summary>
    public SemVer? CurrentSdkVersion { get; init; }

    /// <summary>Whether to also pack <c>client/</c> into a deterministic <c>.bundle.bin</c> + <c>manifest.json</c> under <c>Client/Mods/&lt;id&gt;/</c>.</summary>
    public bool PackClientBundle { get; init; } = true;

    /// <summary>Whether to also deploy loose UTF-16LE BOM CRLF text overlays under <c>Client/Mods/&lt;id&gt;/files/</c>.</summary>
    public bool DeployLooseOverlays { get; init; } = true;

    // Staged installs copy the ledger, but the other mods' patch files stay in the active checkout.
    internal string? InstalledPatchRoot { get; init; }

    /// <summary>When false, cross-mod conflicts abort installation rather than warning.</summary>
    public bool AllowConflicts { get; init; }

    /// <summary>When false (the safe default), mods requesting <c>rawAccess: true</c> are blocked until explicitly approved by the player.</summary>
    public bool AllowRawAccess { get; init; }

    /// <summary>Whether to enable the mod in <c>Mods/Binaries/mod-state.txt</c> upon install (null uses manifest default).</summary>
    public bool? EnableOnInstall { get; init; }

    /// <summary>Override the stock directory passed to LECE. Defaults to the checkout's Client folder.</summary>
    public string? StockClientDirectory { get; init; }

    /// <summary>Active server mod folder containing mod-state.txt.</summary>
    public string? ModFolder { get; init; }

    /// <summary>Ask the installed LECE to refresh the cache after deploying client changes.</summary>
    public bool RebuildMergedCache { get; init; } = true;

    /// <summary>When false, audit runs only local launcher checks without invoking the installed LECE bridge.</summary>
    public bool IncludeLeceBridge { get; init; } = true;

    /// <summary>Optional package validation limit/strictness overrides (defaults to Waypoint's 64 MB / 512-file safe defaults).</summary>
    public PackageValidationOptions? ValidationOptions { get; init; }

    /// <summary>Block compression mode for packed <c>NMB1</c> client bundles (default <see cref="BundleCompressionMode.Stored"/>).</summary>
    public BundleCompressionMode BundleCompression { get; init; } = BundleCompressionMode.Stored;

    /// <summary>
    /// Whether to deploy server files into <c>Mods/Binaries/&lt;id&gt;/</c> (default <c>true</c>).
    /// Set to <c>false</c> when the caller already deployed the server half via <c>ModBridge.ps1</c>.
    /// </summary>
    public bool DeployServerFiles { get; init; } = true;

    /// <summary>
    /// Whether to write <c>Mods/Binaries/mod-state.txt</c> (default <c>true</c>).
    /// Set to <c>false</c> to preserve existing user enable/disable choices managed by Waypoint.
    /// </summary>
    public bool UpdateModState { get; init; } = true;
}

/// <summary>A single file recorded in the deployment ledger.</summary>
public sealed record DeployedFileRecord(
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("area")] string Area,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

/// <summary>Deployment record for one installed dual-side mod in <c>Client/Mods/.nativemods-ledger.json</c>.</summary>
public sealed record InstalledDualModRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("installedUtc")] DateTimeOffset InstalledUtc,
    [property: JsonPropertyName("serverDir")] string ServerDir,
    [property: JsonPropertyName("clientDir")] string? ClientDir,
    [property: JsonPropertyName("bundleFile")] string? BundleFile,
    [property: JsonPropertyName("rawAccess")] bool RawAccess,
    [property: JsonPropertyName("rawAccessJustification")] string? RawAccessJustification,
    [property: JsonPropertyName("replaces")] IReadOnlyList<string> Replaces,
    [property: JsonPropertyName("overlays")] IReadOnlyList<string> Overlays,
    [property: JsonPropertyName("customOpcodes")] IReadOnlyList<CustomOpcodeDeclaration> CustomOpcodes,
    [property: JsonPropertyName("gealBuiltins")] IReadOnlyList<string> GealBuiltins,
    [property: JsonPropertyName("customControls")] IReadOnlyList<string> CustomControls,
    [property: JsonPropertyName("contentRegistries")] IReadOnlyList<ContentRegistryDeclaration> ContentRegistries,
    [property: JsonPropertyName("manifest")] DualModManifest Manifest,
    [property: JsonPropertyName("files")] IReadOnlyList<DeployedFileRecord> Files,
    [property: JsonPropertyName("datPatches")] IReadOnlyList<string>? DatPatches = null);

/// <summary>Persistent deployment ledger stored at <c>&lt;localExileRoot&gt;/Client/Mods/.nativemods-ledger.json</c>.</summary>
public sealed record DeploymentLedger(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("updatedUtc")] DateTimeOffset UpdatedUtc,
    [property: JsonPropertyName("mods")] IReadOnlyList<InstalledDualModRecord> Mods,
    [property: JsonPropertyName("mergedCacheDigest")] string? MergedCacheDigest = null,
    [property: JsonPropertyName("mergedCacheUpdatedUtc")] DateTimeOffset? MergedCacheUpdatedUtc = null);

/// <summary>
/// Human-readable and machine-readable audit report returned by <see cref="WaypointModInstaller"/>
/// before or after installing a dual-side mod.
/// </summary>
public sealed record InstallAuditReport(
    bool Succeeded,
    bool IsUpgrade,
    string? PreviousVersion,
    string ModId,
    string ModName,
    string Version,
    bool HasNativeClient,
    bool RawAccessRequested,
    string? RawAccessJustification,
    IReadOnlyList<string> ReplacedStockPaths,
    IReadOnlyList<string> AddedOverlayPaths,
    IReadOnlyList<CustomOpcodeDeclaration> CustomOpcodes,
    IReadOnlyList<string> GealBuiltins,
    IReadOnlyList<string> CustomControls,
    IReadOnlyList<ContentRegistryDeclaration> ContentRegistries,
    ValidationReport Validation,
    IReadOnlyList<CrossModConflict> Conflicts,
    IReadOnlyList<DeployedFileRecord> DeployedFiles,
    string? ServerTargetDir,
    string? ClientTargetDir,
    string? BundleFile,
    string? FailureReason = null,
    IReadOnlyList<string>? DatPatches = null,
    string? MergedCacheDigest = null)
{
    public string ToHumanReadableSummary()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"=== NativeMods Install Audit: {ModName} ({ModId} v{Version}) ===");
        string installed = IsUpgrade ? (PreviousVersion is null ? "UPGRADED" : $"UPGRADED (from v{PreviousVersion})") : "INSTALLED";
        sb.AppendLine(inv, $"Outcome: {(Succeeded ? installed : $"BLOCKED - {FailureReason}")}");
        sb.AppendLine(inv, $"Native Client Half: {(HasNativeClient ? "Yes" : "No (server-only)")}");
        sb.AppendLine(inv, $"Raw Memory/Hook Access: {(RawAccessRequested ? $"YES — {RawAccessJustification}" : "No")}");

        if (ReplacedStockPaths.Count > 0)
        {
            sb.AppendLine(inv, $"Replaced Stock Client Paths ({ReplacedStockPaths.Count}):");
            foreach (string path in ReplacedStockPaths)
                sb.AppendLine(inv, $"  [OVERRIDE] {path}");
        }
        else
        {
            sb.AppendLine("Replaced Stock Client Paths: None");
        }

        if (AddedOverlayPaths.Count > 0)
            sb.AppendLine(inv, $"Added Namespaced Overlays: {AddedOverlayPaths.Count}");
        if (CustomOpcodes.Count > 0)
            sb.AppendLine(inv, $"Custom Opcodes: {string.Join(", ", CustomOpcodes.Select(o => $"{o.Name} (0x{o.Id:X4}, {o.Direction})"))}");
        if (GealBuiltins.Count > 0)
            sb.AppendLine(inv, $"GEAL Built-ins: {string.Join(", ", GealBuiltins)}");
        if (CustomControls.Count > 0)
            sb.AppendLine(inv, $"Custom UI Controls: {string.Join(", ", CustomControls)}");
        if (ContentRegistries.Count > 0)
            sb.AppendLine(inv, $"Content Registries: {string.Join(", ", ContentRegistries.Select(r => $"{r.Table}:{r.EntryId} ({r.Mode})"))}");
        if (DatPatches is { Count: > 0 })
            sb.AppendLine(inv, $"Declarative Dat Patches: {string.Join(", ", DatPatches)}");
        if (!string.IsNullOrWhiteSpace(MergedCacheDigest))
            sb.AppendLine(inv, $"Merged Cache Digest: {MergedCacheDigest}");

        if (Conflicts.Count > 0)
        {
            sb.AppendLine(inv, $"Cross-Mod Conflicts ({Conflicts.Count}):");
            foreach (var c in Conflicts)
                sb.AppendLine(inv, $"  [{c.Code}] {c.Message}");
        }
        else
        {
            sb.AppendLine("Cross-Mod Conflicts: None");
        }

        int errors = Validation.Errors.Count();
        int warnings = Validation.Warnings.Count();
        sb.AppendLine(inv, $"Validation: {errors} error(s), {warnings} warning(s)");
        foreach (var diag in Validation.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Info))
        {
            string loc = diag.FilePath is not null ? $" ({diag.FilePath}{(diag.Line is not null ? $":{diag.Line}" : "")})" : "";
            sb.AppendLine(inv, $"  [{diag.Severity}] {diag.Code}{loc}: {diag.Message}");
        }

        if (Succeeded)
        {
            sb.AppendLine(inv, $"Deployed Files: {DeployedFiles.Count}");
            if (ServerTargetDir is not null) sb.AppendLine(inv, $"  Server Dir: {ServerTargetDir}");
            if (ClientTargetDir is not null) sb.AppendLine(inv, $"  Client Dir: {ClientTargetDir}");
            if (BundleFile is not null) sb.AppendLine(inv, $"  Packed Bundle: {BundleFile}");
        }

        return sb.ToString();
    }
}

/// <summary>Result of uninstalling a dual-side mod.</summary>
public sealed record UninstallResult(
    bool Succeeded,
    string ModId,
    bool RemovedServerDir,
    bool RemovedClientDir,
    string Message);

/// <summary>
/// Installs, upgrades, audits, and cleanly uninstalls dual-side mods into a LocalExile checkout's
/// <c>Mods/Binaries/&lt;id&gt;/</c> and <c>Client/Mods/&lt;id&gt;/</c> directories.
/// Never touches stock client files (<c>Client/Game.exe</c>, <c>Client/Content.ggpk</c>, <c>Client/Bundles2/</c>).
/// </summary>
public sealed class WaypointModInstaller
{
    public const string LedgerFileName = ".nativemods-ledger.json";
    public const string ModStateFileName = "mod-state.txt";
    public const string MergedCacheDirectoryName = ".merged-cache";

    public static string GetServerBinariesRoot(string localExileRoot) =>
        Path.Combine(localExileRoot, "Mods", "Binaries");

    public static string GetClientModsRoot(string localExileRoot) =>
        Path.Combine(localExileRoot, "Client", "Mods");

    public static string GetMergedCacheDirectory(string localExileRoot) =>
        Path.Combine(GetClientModsRoot(localExileRoot), MergedCacheDirectoryName);

    public static string GetLedgerPath(string localExileRoot) =>
        Path.Combine(GetClientModsRoot(localExileRoot), LedgerFileName);

    /// <summary>Reads the deployment ledger, returning an empty ledger when none exists yet.</summary>
    public static DeploymentLedger ReadLedger(string localExileRoot)
    {
        string path = GetLedgerPath(localExileRoot);
        if (!File.Exists(path))
            return new DeploymentLedger(1, DateTimeOffset.UtcNow, []);

        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<DeploymentLedger>(json, DualModManifest.SerializerOptions)
            ?? new DeploymentLedger(1, DateTimeOffset.UtcNow, []);
    }

    /// <summary>
    /// Audits a candidate dual-side mod package directory against the target LocalExile checkout without modifying disk.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public InstallAuditReport AuditPackage(
        string packageDir,
        string localExileRoot,
        InstallOptions? options = null) =>
        AuditPackageCore(packageDir, localExileRoot, options, allowAutoNormalizedEncErrors: false);

    private static InstallAuditReport AuditPackageCore(
        string packageDir,
        string localExileRoot,
        InstallOptions? options,
        bool allowAutoNormalizedEncErrors)
    {
        options ??= new InstallOptions();
        var validation = DualModPackageValidator.ValidatePackageDirectory(packageDir, options.CurrentSdkVersion, options.ValidationOptions);

        string manifestPath = Path.Combine(packageDir, "mod.json");
        if (!File.Exists(manifestPath) || !DualModPackageValidator.IsPhysicalPath(manifestPath))
        {
            return new InstallAuditReport(
                false, false, null, Path.GetFileName(packageDir), Path.GetFileName(packageDir), "0.0.0",
                false, false, null, [], [], [], [], [], [],
                validation, [], [], null, null, null, L.Text("Client mod installation was blocked by validation."));
        }

        DualModManifest manifest;
        try
        {
            manifest = DualModManifest.LoadFromFile(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            return new InstallAuditReport(
                false, false, null, Path.GetFileName(packageDir), Path.GetFileName(packageDir), "0.0.0",
                false, false, null, [], [], [], [], [], [],
                validation, [], [], null, null, null, L.Text("Could not read mod.json for {0}: {1}", Path.GetFileName(packageDir), ex.Message));
        }

        var nc = manifest.NativeClient;
        InstalledDualModRecord? existingRecord = null;
        List<CrossModConflict> conflicts = [];
        string root = options.InstalledPatchRoot ?? localExileRoot;
        if (nc is not null && LeceBridgeInvoker.IsLinkedClient(root))
            validation = MergeValidation(validation, conflicts, LeceBridgeInvoker.LinkedClient());
        else if (nc is not null)
        {
            var ledger = ReadLedger(localExileRoot);
            existingRecord = ledger.Mods.FirstOrDefault(m => m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
            var manifests = ledger.Mods.Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Manifest).Append(manifest);
            conflicts.AddRange(DualModPackageValidator.DetectConflicts(manifests));

            // Check package safety before LECE reads the files. Install normalizes ENC001 during deployment.
            if (options.IncludeLeceBridge && !validation.Errors.Any(d => d.Code != "ENC001"))
            {
                var active = NativeModsClientStore.ActiveClientMods(root, ledger, options.ModFolder);
                // Exclude the candidate ID so an upgrade or reinstall can repair a damaged installed copy.
                string[] otherEnabledIds = active.EnabledModIds
                    .Where(id => !id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var bridge = new LeceBridgeInvoker(root, otherEnabledIds, options.StockClientDirectory);
                validation = MergeValidation(validation, conflicts, bridge.ValidatePackage(packageDir));
            }
        }

        bool hasBlockingValidationErrors = allowAutoNormalizedEncErrors
            ? validation.Errors.Any(d => !string.Equals(d.Code, "ENC001", StringComparison.Ordinal))
            : !validation.IsValid;

        string? failureReason = null;
        if (hasBlockingValidationErrors)
            failureReason = validation.Errors.FirstOrDefault(e => e.Code == "LECE004")?.Message
                ?? L.Text("Client mod installation was blocked by validation.");
        else if (nc is { RawAccess: true } && !options.AllowRawAccess)
            failureReason = L.Text("This mod requests RawAccess and requires explicit confirmation.");
        else if (conflicts.Count > 0 && !options.AllowConflicts)
            failureReason = L.Text("This mod conflicts with another installed mod.");

        return new InstallAuditReport(
            Succeeded: failureReason is null,
            IsUpgrade: existingRecord is not null || (DualModManifest.IsValidId(manifest.Id)
                && File.Exists(Path.Combine(GetServerBinariesRoot(localExileRoot), manifest.Id, "mod.json"))),
            PreviousVersion: existingRecord?.Version,
            ModId: manifest.Id,
            ModName: manifest.DisplayName,
            Version: manifest.Version,
            HasNativeClient: nc is not null,
            RawAccessRequested: nc?.RawAccess ?? false,
            RawAccessJustification: nc?.RawAccessJustification,
            ReplacedStockPaths: nc?.Replaces ?? [],
            AddedOverlayPaths: nc?.Overlays ?? [],
            CustomOpcodes: nc?.CustomOpcodes ?? [],
            GealBuiltins: nc?.GealBuiltins ?? [],
            CustomControls: nc?.CustomControls ?? [],
            ContentRegistries: nc?.ContentRegistries ?? [],
            Validation: validation,
            Conflicts: conflicts,
            DeployedFiles: [],
            ServerTargetDir: Path.Combine(GetServerBinariesRoot(localExileRoot), manifest.Id),
            ClientTargetDir: nc is not null ? Path.Combine(GetClientModsRoot(localExileRoot), manifest.Id) : null,
            BundleFile: null,
            FailureReason: failureReason,
            DatPatches: nc?.DatPatches ?? []);
    }

    private static ValidationReport MergeValidation(
        ValidationReport local, List<CrossModConflict> conflicts, BridgeResponse response)
    {
        var diagnostics = local.Diagnostics.ToList();
        foreach (var item in response.Diagnostics)
        {
            if (!Enum.TryParse<DiagnosticSeverity>(item.Severity, ignoreCase: true, out var severity))
                severity = DiagnosticSeverity.Error;
            // LECE omits line numbers. Keep the launcher's more precise location when both report a finding.
            if (!diagnostics.Any(d => d.Code == item.Code && d.Severity == severity
                && d.FilePath == item.Path && d.Message == item.Message))
                diagnostics.Add(new(severity, item.Code, item.Message, item.Path));
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        foreach (var item in response.Conflicts)
        {
            // Candidate and installed mods can be enumerated in opposite orders by the two validators.
            if (!conflicts.Any(c => c.Code == item.Code && c.Kind == item.Kind && comparer.Equals(c.Resource, item.Resource)
                && ((comparer.Equals(c.ModA, item.ModA) && comparer.Equals(c.ModB, item.ModB))
                    || (comparer.Equals(c.ModA, item.ModB) && comparer.Equals(c.ModB, item.ModA)))))
                conflicts.Add(new(item.Code, item.Kind, item.Resource, item.ModA, item.ModB, item.Message));
        }

        if (response.Availability is LeceBridgeAvailability.NotInstalled or LeceBridgeAvailability.LegacyExtender)
        {
            // The Mods screen can install LECE between the initial audit and the staged install.
            diagnostics.Add(new(DiagnosticSeverity.Warning, "LECE001", response.Error!));
        }
        else if (response.Availability == LeceBridgeAvailability.LinkedClient)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "LECE004", response.Error!));
        }
        else if (!response.Ok && response.Conflicts.Count == 0
            && !response.Diagnostics.Any(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase)))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "LECE002",
                response.Error ?? L.Text("Client mod installation was blocked by validation.")));
        }

        return new(diagnostics);
    }

    /// <summary>
    /// Installs or upgrades a dual-side mod from a `.zip` release archive into the LocalExile checkout.
    /// </summary>
    public InstallAuditReport InstallFromZip(
        string zipPath,
        string localExileRoot,
        InstallOptions? options = null)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Mod archive not found.", zipPath);

        PackageValidationOptions valOpts = options?.ValidationOptions ?? PackageValidationOptions.Default;

        long zipLen = new FileInfo(zipPath).Length;
        if (valOpts.MaxPackageBytes > 0 && zipLen > valOpts.MaxPackageBytes)
            throw new InvalidDataException($"Mod zip ({zipLen} bytes) exceeds configured limit of {valOpts.MaxPackageBytes} bytes.");

        string tempStage = Path.Combine(Path.GetTempPath(), "waypoint-nativemods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempStage);
        try
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entries = zip.Entries
                    .Select(e => (Entry: e, Name: e.FullName.Replace('\\', '/')))
                    .Where(x => !x.Name.EndsWith('/'))
                    .ToList();

                if (entries.Count == 0)
                    throw new InvalidDataException("Zip archive contains no files.");
                if (valOpts.MaxPackageFiles > 0 && entries.Count > valOpts.MaxPackageFiles)
                    throw new InvalidDataException($"Zip archive exceeds configured limit of {valOpts.MaxPackageFiles} files.");

                // Strip single top-level wrapper directory if present (matching Waypoint ModRepository.Extract)
                string? singlePrefix = null;
                if (entries.All(x => x.Name.Contains('/')))
                {
                    string candidate = entries[0].Name.Split('/')[0] + "/";
                    if (entries.All(x => x.Name.StartsWith(candidate, StringComparison.Ordinal)))
                        singlePrefix = candidate;
                }

                long totalUncompressed = 0;
                foreach (var (entry, rawName) in entries)
                {
                    string rel = singlePrefix is not null ? rawName[singlePrefix.Length..] : rawName;
                    if (!DualModPackageValidator.IsSafeRelativeVirtualPath(rel))
                        throw new InvalidDataException($"Zip contains unsafe entry path '{rawName}'.");

                    totalUncompressed += entry.Length;
                    if (valOpts.MaxPackageBytes > 0 && totalUncompressed > valOpts.MaxPackageBytes)
                        throw new InvalidDataException($"Extracted mod size exceeds configured limit of {valOpts.MaxPackageBytes} bytes.");

                    string dest = Path.Combine(tempStage, Path.Combine(rel.Split('/')));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            return Install(tempStage, localExileRoot, options);
        }
        finally
        {
            try { Directory.Delete(tempStage, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Installs or cleanly upgrades a dual-side mod from <paramref name="packageDir"/> into <paramref name="localExileRoot"/>.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public InstallAuditReport Install(
        string packageDir,
        string localExileRoot,
        InstallOptions? options = null)
    {
        options ??= new InstallOptions();
        if (!DualModPackageValidator.IsPhysicalPath(localExileRoot))
            throw new IOException("Redirected LocalExile root paths are not supported.");

        var audit = AuditPackageCore(packageDir, localExileRoot, options, allowAutoNormalizedEncErrors: true);
        if (!audit.Succeeded)
            return audit;
        if ((audit.HasNativeClient || audit.IsUpgrade) && LeceBridgeInvoker.IsLinkedClient(localExileRoot))
            return audit with { Succeeded = false, FailureReason = L.Text("Cannot modify LECE in a linked Client folder.") };

        var manifest = DualModManifest.LoadFromFile(Path.Combine(packageDir, "mod.json"));
        string serverRoot = GetServerBinariesRoot(localExileRoot);
        string clientRoot = GetClientModsRoot(localExileRoot);
        string serverTarget = Path.Combine(serverRoot, manifest.Id);
        string? clientTarget = manifest.NativeClient is not null ? Path.Combine(clientRoot, manifest.Id) : null;

        EnsureWithinDirectory(serverTarget, serverRoot);
        if (clientTarget is not null)
            EnsureWithinDirectory(clientTarget, clientRoot);

        var deployedFiles = new List<DeployedFileRecord>();

        // 1. Deploy server half cleanly into Mods/Binaries/<id>/ (skipped when ModBridge.ps1 already deployed it)
        if (options.DeployServerFiles)
        {
            // Preserve existing user settings.json (and any settings.user.json override file) during an upgrade.
            // Never allow an upgraded package's default settings.json to overwrite customized user values!
            string? preservedSettings = null;
            string? preservedUserOverrides = null;
            string existingSettingsPath = Path.Combine(serverTarget, "settings.json");
            string existingUserOverridesPath = Path.Combine(serverTarget, "settings.user.json");
            if (audit.IsUpgrade)
            {
                if (File.Exists(existingSettingsPath))
                    preservedSettings = File.ReadAllText(existingSettingsPath);
                if (File.Exists(existingUserOverridesPath))
                    preservedUserOverrides = File.ReadAllText(existingUserOverridesPath);
            }

            Directory.CreateDirectory(serverRoot);
            string serverStaging = Path.Combine(serverRoot, $".staging-{manifest.Id}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(serverStaging);
            try
            {
                DeployServerFiles(packageDir, manifest, serverStaging);

                string stagedSettingsPath = Path.Combine(serverStaging, "settings.json");
                var utf8NoBom = new UTF8Encoding(false);
                if (File.Exists(stagedSettingsPath))
                {
                    string incomingDefaults = File.ReadAllText(stagedSettingsPath);
                    // Persist pristine package defaults separately so tools can inspect/reset defaults without clobbering user settings.
                    File.WriteAllText(Path.Combine(serverStaging, "settings.defaults.json"), incomingDefaults, utf8NoBom);

                    if (preservedSettings is not null)
                    {
                        string mergedSettings = MergeUserSettingsOnUpgrade(preservedSettings, incomingDefaults);
                        File.WriteAllText(stagedSettingsPath, mergedSettings, utf8NoBom);
                    }
                }
                else if (preservedSettings is not null)
                {
                    File.WriteAllText(stagedSettingsPath, preservedSettings, utf8NoBom);
                }

                if (preservedUserOverrides is not null)
                {
                    File.WriteAllText(Path.Combine(serverStaging, "settings.user.json"), preservedUserOverrides, utf8NoBom);
                }

                SwapDirectoryAtomically(serverStaging, serverTarget);
            }
            finally
            {
                if (Directory.Exists(serverStaging))
                    try { Directory.Delete(serverStaging, recursive: true); } catch { }
            }
        }

        if (Directory.Exists(serverTarget))
        {
            foreach (string file in Directory.EnumerateFiles(serverTarget, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(serverTarget, file));
                deployedFiles.Add(new(rel, "server", DualModPackageValidator.ComputeFileSha256(file), new FileInfo(file).Length));
            }
        }

        // 2. Deploy client half cleanly into Client/Mods/<id>/ (never touching stock Client/ game files)
        string? deployedBundleFile = null;
        if (manifest.NativeClient is { } nc && clientTarget is not null)
        {
            Directory.CreateDirectory(clientRoot);
            string clientStaging = Path.Combine(clientRoot, $".staging-{manifest.Id}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(clientStaging);
            try
            {
                deployedBundleFile = DeployClientFiles(packageDir, manifest, nc, clientStaging, options);
                SwapDirectoryAtomically(clientStaging, clientTarget);

                foreach (string file in Directory.EnumerateFiles(clientTarget, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(clientTarget, file));
                    deployedFiles.Add(new(rel, "client", DualModPackageValidator.ComputeFileSha256(file), new FileInfo(file).Length));
                }
            }
            finally
            {
                if (Directory.Exists(clientStaging))
                    try { Directory.Delete(clientStaging, recursive: true); } catch { }
            }
        }

        // 3. Update Waypoint-compatible Mods/Binaries/mod-state.txt (skipped when Waypoint manages choices)
        if (options.UpdateModState)
        {
            bool enableState = options.EnableOnInstall ?? manifest.Enabled;
            WriteModStateChoice(serverRoot, manifest.Id, enableState);
        }

        // A server-only install needs no Client directory or runtime. Retire an earlier client
        // half on a dual-to-server upgrade, just as the adapter does for staged installations.
        if (!audit.HasNativeClient)
        {
            var retired = audit.IsUpgrade
                ? NativeModsClientStore.RetireClientHalf(localExileRoot, manifest.Id, options.ModFolder, options.StockClientDirectory)
                : null;
            return WithCacheOutcome(audit with { DeployedFiles = deployedFiles }, retired);
        }

        // 4. Persist deployment ledger
        var ledger = ReadLedger(localExileRoot);
        bool hadMergedContent = ledger.Mods.FirstOrDefault(m => m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase)) is { } priorRecord
            && NativeModsClientStore.HasMergedCacheContent(priorRecord);
        var updatedMods = ledger.Mods
            .Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var deployedRecord = new InstalledDualModRecord(
            manifest.Id,
            manifest.DisplayName,
            manifest.Version,
            DateTimeOffset.UtcNow,
            DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(localExileRoot, serverTarget)),
            clientTarget is not null ? DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(localExileRoot, clientTarget)) : null,
            deployedBundleFile,
            manifest.NativeClient?.RawAccess ?? false,
            manifest.NativeClient?.RawAccessJustification,
            manifest.NativeClient?.Replaces ?? [],
            manifest.NativeClient?.Overlays ?? [],
            manifest.NativeClient?.CustomOpcodes ?? [],
            manifest.NativeClient?.GealBuiltins ?? [],
            manifest.NativeClient?.CustomControls ?? [],
            manifest.NativeClient?.ContentRegistries ?? [],
            manifest,
            deployedFiles,
            manifest.NativeClient?.DatPatches ?? []);
        updatedMods.Add(deployedRecord);

        updatedMods = updatedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();

        WriteLedger(localExileRoot, ledger with { UpdatedUtc = DateTimeOffset.UtcNow, Mods = updatedMods });
        bool needsCacheRefresh = options.RebuildMergedCache
            && (hadMergedContent || NativeModsClientStore.HasMergedCacheContent(deployedRecord));
        var cache = needsCacheRefresh
            ? NativeModsClientStore.RebuildMergedCacheForEnabledMods(localExileRoot, options.ModFolder, options.StockClientDirectory)
            : null;
        return WithCacheOutcome(audit with
        {
            DeployedFiles = deployedFiles,
            BundleFile = deployedBundleFile,
            MergedCacheDigest = ledger.MergedCacheDigest,
        }, cache);
    }

    private static InstallAuditReport WithCacheOutcome(InstallAuditReport audit, MergedCacheOutcome? cache)
    {
        if (cache is null) return audit;
        if (cache.Diagnostic is { } message && !audit.Validation.Warnings.Any(w => w.Message == message))
            audit = audit with { Validation = new([.. audit.Validation.Diagnostics, new(DiagnosticSeverity.Warning, "LECE003", message)]) };
        return audit with { MergedCacheDigest = cache.Digest };
    }

    /// <summary>
    /// Cleanly uninstalls a dual-side mod from both <c>Mods/Binaries/&lt;id&gt;/</c> and <c>Client/Mods/&lt;id&gt;/</c>,
    /// removes it from <c>mod-state.txt</c> and the deployment ledger, updates or cleans <c>.merged-cache/</c>,
    /// and never touches stock client files.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public UninstallResult Uninstall(string modId, string localExileRoot) =>
        Uninstall(modId, localExileRoot, options: null);

    /// <summary>
    /// Cleanly uninstalls a dual-side mod and rebuilds (or removes) <c>Client/Mods/.merged-cache/</c> using
    /// optional stock source settings from <paramref name="options"/>.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public UninstallResult Uninstall(string modId, string localExileRoot, InstallOptions? options)
    {
        if (LeceBridgeInvoker.IsLinkedClient(localExileRoot))
            return new(false, modId, false, false, L.Text("Cannot modify LECE in a linked Client folder."));
        if (!DualModManifest.IsValidId(modId))
            return new(false, modId, false, false, $"Invalid mod id '{modId}'.");

        string serverRoot = GetServerBinariesRoot(localExileRoot);
        string clientRoot = GetClientModsRoot(localExileRoot);
        string serverDir = Path.Combine(serverRoot, modId);
        string clientDir = Path.Combine(clientRoot, modId);

        EnsureWithinDirectory(serverDir, serverRoot);
        EnsureWithinDirectory(clientDir, clientRoot);

        bool removedServer = false;
        bool removedClient = false;

        if (Directory.Exists(serverDir))
        {
            Directory.Delete(serverDir, recursive: true);
            removedServer = true;
        }

        if (Directory.Exists(clientDir))
        {
            Directory.Delete(clientDir, recursive: true);
            removedClient = true;
        }

        RemoveModStateChoice(serverRoot, modId);
        NativeModsClientStore.RemoveClientModState(localExileRoot, modId);

        var ledger = ReadLedger(localExileRoot);
        var installed = ledger.Mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (installed is not null)
        {
            var remaining = ledger.Mods
                .Where(m => !m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            WriteLedger(localExileRoot, ledger with { UpdatedUtc = DateTimeOffset.UtcNow, Mods = remaining });
            if ((options?.RebuildMergedCache ?? true) && (removedClient || installed.Manifest.NativeClient is not null))
                NativeModsClientStore.RebuildMergedCacheForEnabledMods(
                    localExileRoot, options?.ModFolder, options?.StockClientDirectory);
        }

        if (!removedServer && !removedClient && installed is null)
            return new(false, modId, false, false, $"Mod '{modId}' is not installed.");

        return new(true, modId, removedServer, removedClient, $"Uninstalled '{modId}' cleanly.");
    }

    /// <summary>Reads <c>Mods/Binaries/mod-state.txt</c> using Waypoint's exact format.</summary>
    public static Dictionary<string, bool> ReadModStateChoices(string serverBinariesRoot)
    {
        var choices = new Dictionary<string, bool>(StringComparer.Ordinal);
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        if (!File.Exists(path))
            return choices;

        foreach (string line in File.ReadAllLines(path))
        {
            string[] words = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is [var id, "on" or "off"] && DualModManifest.IsValidId(id))
                choices[id] = words[1] == "on";
        }
        return choices;
    }

    private static void WriteModStateChoice(string serverBinariesRoot, string id, bool enabled)
    {
        Directory.CreateDirectory(serverBinariesRoot);
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        var lines = new List<string>();
        if (File.Exists(path))
        {
            foreach (string raw in File.ReadAllLines(path))
            {
                string trimmed = raw.TrimEnd('\r');
                if (trimmed.Length == 0) continue;
                string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words is [var other, "on" or "off"] && other == id) continue;
                lines.Add(trimmed);
            }
        }
        lines.Add(id + (enabled ? " on" : " off"));
        string tmp = Path.Combine(serverBinariesRoot, $".waypoint-choices-{Guid.NewGuid():N}.tmp");
        File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void RemoveModStateChoice(string serverBinariesRoot, string id)
    {
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        if (!File.Exists(path)) return;

        var lines = File.ReadAllLines(path)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 0 && (l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [var other, "on" or "off"] || other != id))
            .ToList();

        string tmp = Path.Combine(serverBinariesRoot, $".waypoint-choices-{Guid.NewGuid():N}.tmp");
        File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Non-destructively merges a user's existing <c>settings.json</c> with an upgraded package's incoming defaults:
    /// every customized user value is preserved while brand-new keys introduced in the upgrade are added cleanly.
    /// </summary>
    public static string MergeUserSettingsOnUpgrade(string existingUserJson, string incomingDefaultJson)
    {
        ArgumentNullException.ThrowIfNull(existingUserJson);
        ArgumentNullException.ThrowIfNull(incomingDefaultJson);

        try
        {
            JsonNode? existingNode = JsonNode.Parse(existingUserJson);
            JsonNode? incomingNode = JsonNode.Parse(incomingDefaultJson);
            if (existingNode is JsonObject existingObj && incomingNode is JsonObject incomingObj)
            {
                JsonObject merged = DeepMergePreservingExisting(existingObj, incomingObj);
                return merged.ToJsonString(DualModManifest.SerializerOptions);
            }
        }
        catch (JsonException)
        {
            // Never lose user settings if either file is non-standard JSON.
        }

        return existingUserJson;
    }

    private static JsonObject DeepMergePreservingExisting(JsonObject existing, JsonObject incoming)
    {
        var result = new JsonObject();

        // Start with incoming keys so newly added v2 settings are present.
        foreach (var kv in incoming)
        {
            result[kv.Key] = kv.Value?.DeepClone();
        }

        // Overlay all existing user keys recursively so customized user values always win.
        foreach (var kv in existing)
        {
            if (kv.Value is JsonObject existingChild && result[kv.Key] is JsonObject incomingChild)
            {
                result[kv.Key] = DeepMergePreservingExisting(existingChild, incomingChild);
            }
            else
            {
                result[kv.Key] = kv.Value?.DeepClone();
            }
        }

        return result;
    }

    private static void DeployServerFiles(string packageDir, DualModManifest manifest, string serverStaging)
    {
        string payloadDirName = string.IsNullOrWhiteSpace(manifest.NativeClient?.PayloadDir)
            ? "client"
            : manifest.NativeClient.PayloadDir.Replace('\\', '/').Split('/')[0];

        string? clientAsm = manifest.NativeClient?.Assembly;
        string? bundleFile = manifest.NativeClient?.BundleFile;

        foreach (string file in Directory.EnumerateFiles(packageDir, "*", SearchOption.AllDirectories))
        {
            string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(packageDir, file));
            string[] parts = rel.Split('/');

            // Exclude build artifacts, client-only payload/assembly/bundle, and README.md (per LocalExile-Mods build-release.ps1)
            if (parts.Any(p => p is "bin" or "obj" or ".git" or ".vs"))
                continue;
            if (parts[0].Equals(payloadDirName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (parts[0].Equals("Client", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
                continue;
            if (rel.Equals("README.md", StringComparison.OrdinalIgnoreCase))
                continue;
            if (clientAsm is not null && rel.Equals(clientAsm, StringComparison.OrdinalIgnoreCase))
                continue;
            if (bundleFile is not null && rel.Equals(bundleFile, StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(serverStaging, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static string? DeployClientFiles(
        string packageDir,
        DualModManifest manifest,
        NativeClientManifest nc,
        string clientStaging,
        InstallOptions options)
    {
        // Copy mod.json into Client/Mods/<id>/ so the managed client host can inspect manifest + RawAccess flags
        File.Copy(Path.Combine(packageDir, "mod.json"), Path.Combine(clientStaging, "mod.json"), overwrite: true);

        // Copy client assembly if shipped in package root (or Client/)
        if (!string.IsNullOrWhiteSpace(nc.Assembly))
        {
            string rootAsm = Path.Combine(packageDir, nc.Assembly);
            string nestedAsm = Path.Combine(packageDir, "Client", nc.Assembly);
            string? foundAsm = File.Exists(rootAsm) ? rootAsm : File.Exists(nestedAsm) ? nestedAsm : null;
            if (foundAsm is not null)
                File.Copy(foundAsm, Path.Combine(clientStaging, nc.Assembly), overwrite: true);
        }

        string payloadDirRel = string.IsNullOrWhiteSpace(nc.PayloadDir) ? "client" : nc.PayloadDir;
        string sourcePayloadDir = Path.Combine(packageDir, Path.Combine(payloadDirRel.Replace('\\', '/').Split('/')));

        string? bundleFileName = null;
        if (Directory.Exists(sourcePayloadDir))
        {
            if (options.DeployLooseOverlays || nc.DatPatches.Count > 0 || nc.TextPatches.Count > 0 || nc.AnimationPatches.Count > 0)
            {
                string filesDest = Path.Combine(clientStaging, "files");
                Directory.CreateDirectory(filesDest);
                var declaredPatchFiles = new HashSet<string>(
                    nc.DatPatches.Concat(nc.TextPatches).Select(DualModPackageValidator.NormalizeVirtualPath),
                    StringComparer.OrdinalIgnoreCase);
                if (nc.AnimationPatches.Count > 0)
                    declaredPatchFiles.UnionWith(DualModPackageValidator.CollectDeclaredAnimationFiles(sourcePayloadDir, nc));

                foreach (string srcFile in Directory.EnumerateFiles(sourcePayloadDir, "*", SearchOption.AllDirectories))
                {
                    string rawRel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(sourcePayloadDir, srcFile));
                    if (!options.DeployLooseOverlays && !declaredPatchFiles.Contains(rawRel))
                    {
                        continue;
                    }

                    string rel = rawRel.ToLowerInvariant();
                    string dest = Path.Combine(filesDest, Path.Combine(rel.Split('/')));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                    // Encode text overlays (.ui, .ot, .it, etc. with BOM; .sm, .mat, .amd without BOM) to UTF-16LE CRLF as 3.29 expects!
                    if (ModBundlePacker.IsClientTextExtension(rel))
                    {
                        string text = DualModPackageValidator.ReadTextAutoEncoding(srcFile);
                        byte[] encoded = ModBundlePacker.IsClientTextNoBomExtension(rel)
                            ? ModBundlePacker.EncodeClientTextNoBom(text)
                            : ModBundlePacker.EncodeClientText(text);
                        File.WriteAllBytes(dest, encoded);
                    }
                    else
                    {
                        File.Copy(srcFile, dest, overwrite: true);
                    }
                }
            }

            if (options.PackClientBundle)
            {
                var packed = ModBundlePacker.Pack(
                    manifest.Id,
                    manifest.Version,
                    sourcePayloadDir,
                    clientStaging,
                    encodeTextAsUtf16Le: true,
                    compression: options.BundleCompression);
                bundleFileName = packed.Manifest.BundleFile;
            }
        }
        else if (!string.IsNullOrWhiteSpace(nc.BundleFile))
        {
            string prebuiltBundle = Path.Combine(packageDir, nc.BundleFile);
            if (File.Exists(prebuiltBundle))
            {
                File.Copy(prebuiltBundle, Path.Combine(clientStaging, Path.GetFileName(nc.BundleFile)), overwrite: true);
                bundleFileName = Path.GetFileName(nc.BundleFile);
                string prebuiltManifest = Path.Combine(packageDir, "manifest.json");
                if (File.Exists(prebuiltManifest))
                    File.Copy(prebuiltManifest, Path.Combine(clientStaging, "manifest.json"), overwrite: true);
            }
        }

        return bundleFileName;
    }

    internal static void WriteLedger(string localExileRoot, DeploymentLedger ledger)
    {
        string clientRoot = GetClientModsRoot(localExileRoot);
        Directory.CreateDirectory(clientRoot);
        string path = GetLedgerPath(localExileRoot);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ledger, DualModManifest.SerializerOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void SwapDirectoryAtomically(string stagingDir, string targetDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = targetDir + ".old-" + Guid.NewGuid().ToString("N");
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                Directory.Move(backupDir, targetDir);
            throw;
        }

        if (backupDir is not null && Directory.Exists(backupDir))
            Directory.Delete(backupDir, recursive: true);
    }

    private static void EnsureWithinDirectory(string candidatePath, string rootDir)
    {
        string fullRoot = Path.GetFullPath(rootDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        string fullCandidate = Path.GetFullPath(candidatePath);
        if (!fullCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Target path '{candidatePath}' escapes '{rootDir}'.");
    }
}
