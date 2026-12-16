using System.Text;
using System.Text.Json;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Waypoint.Tests;

[Collection("ClientUpdateTests")]
public sealed class LeceBridgeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("waypoint-bridge-").FullName;
    private string Cache => WaypointModInstaller.GetMergedCacheDirectory(_root);
    private string Requests => Path.Combine(_root, "requests.jsonl");
    private string Binaries => WaypointModInstaller.GetServerBinariesRoot(_root);
    private DeploymentLedger Ledger => WaypointModInstaller.ReadLedger(_root);

    private string[] Unloads()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return File.ReadAllLines(Path.Combine(_root, "unloads"));
    }

    internal static string Package(string root, string id = "example", string patch = "data.datpatch.json")
    {
        string folder = Path.Combine(root, "package-" + id);
        Directory.CreateDirectory(Path.Combine(folder, "client"));
        string field = patch.EndsWith(".textpatch.json", StringComparison.Ordinal) ? "textPatches" : "datPatches";
        File.WriteAllText(Path.Combine(folder, "mod.json"), $$"""
            {"id":"{{id}}","version":"1.0.0","compatibleClientVersions":["1.0.0"],
             "nativeClient":{"{{field}}":["{{patch}}"] } }
            """);
        File.WriteAllText(Path.Combine(folder, "client", patch), "opaque LECE payload");
        return folder;
    }

    [Fact]
    public void Collectible_bridge_receives_camel_case_paths_and_unloads_on_success_and_failure()
    {
        string dll = LeceCacheBridge.Install(_root);
        var bridge = new LeceBridgeInvoker(_root, ["one", "two"]);
        string package = Package(_root);
        Assert.True(bridge.ValidatePackage(package).Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Requests));
        var request = doc.RootElement;
        Assert.Equal("validate-package", request.GetProperty("action").GetString());
        Assert.Equal(package, request.GetProperty("packageDirectory").GetString());
        Assert.Equal(_root, request.GetProperty("rootDirectory").GetString());
        Assert.Equal(Path.Combine(_root, "Client"), request.GetProperty("clientDirectory").GetString());
        Assert.Equal(Path.Combine(_root, "Client"), request.GetProperty("stockClientDirectory").GetString());
        Assert.Equal(Path.Combine(_root, "Client", "Mods"), request.GetProperty("modsDirectory").GetString());
        Assert.True(request.GetProperty("includeStandaloneMods").GetBoolean());
        Assert.Equal(["one", "two"], request.GetProperty("enabledModIds").Deserialize<string[]>()!);

        File.WriteAllText(Path.Combine(_root, "check-cache.response"), "throw");
        var error = bridge.CheckCache();
        Assert.False(error.Ok);
        Assert.Equal(LeceBridgeAvailability.LoadFailed, error.Availability);
        Assert.Equal(["validate-package", "check-cache"], Unloads());
        File.Delete(dll);
        Assert.Equal(LeceBridgeAvailability.NotInstalled, bridge.CheckCache().Availability);
        LeceCacheBridge.Install(_root);
        Assert.True(bridge.CleanCache().Ok);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_legacy_bridge_warns_and_removes_stale_data(bool legacy)
    {
        string dll = LeceCacheBridge.Install(_root);
        string package = Package(_root);
        Assert.True(new WaypointModInstaller().Install(package, _root).Succeeded);
        Assert.Equal("digest", Ledger.MergedCacheDigest);
        File.Delete(dll);
        if (legacy)
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(dll)!, "LocalExile.Client.Host.dll"), "old");
        var bridge = new LeceBridgeInvoker(_root, ["example"]);
        var expected = legacy ? LeceBridgeAvailability.LegacyExtender : LeceBridgeAvailability.NotInstalled;
        Assert.Equal(expected, bridge.CheckCache().Availability);
        var audit = NativeModsClientStore.AuditPackage(package, _root);
        Assert.True(audit.Succeeded);
        Assert.Contains(audit.Validation.Warnings, w => w.Code == "LECE001");
        var patch = NativeModsClientStore.ReadNativeClientSummary(package)!;
        Assert.NotNull(Waypoint.ModBrowser.CacheBridgeError(patch, true, audit));
        Assert.Null(Waypoint.ModBrowser.CacheBridgeError(patch, false, audit));
        Assert.Null(Waypoint.ModBrowser.CacheBridgeError(new NativeClientSummary(false, HasClientAssembly: true), true, audit));
        Assert.True((await NativeModsExtender.GetHealthAsync(_root, true, false)).MergedCacheStale);
        var outcome = NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root);
        Assert.False(outcome.Rebuilt);
        Assert.True(outcome.Removed);
        Assert.Equal(legacy
            ? L.Text("Update LECE in Settings to validate client mods and build their game data.")
            : L.Text("Install LECE in Settings to validate client mods and build their game data."), outcome.Diagnostic);
        Assert.False(Directory.Exists(Cache));
        Assert.Null(Ledger.MergedCacheDigest);
        Assert.Null(Ledger.MergedCacheUpdatedUtc);
        File.Copy(typeof(LeceBridgeInvoker).Assembly.Location, dll);
        Assert.Equal(LeceBridgeAvailability.LegacyExtender, bridge.CheckCache().Availability);
    }

    [Theory]
    [InlineData("data.datpatch.json")]
    [InlineData("panel.textpatch.json")]
    public void Install_toggle_and_uninstall_delegate_with_the_active_choices(string patch)
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        var report = installer.Install(Package(_root, patch: patch), _root);
        Assert.True(report.Succeeded, report.ToHumanReadableSummary());
        Assert.Equal("digest", report.MergedCacheDigest);
        Assert.NotNull(Ledger.MergedCacheUpdatedUtc);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));

        ModCatalog.WriteChoice(Binaries, "example", false);
        Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.True(NativeModsClientStore.OnModEnabledChanged(_root, "example", false)!.Removed);
        Assert.Null(Ledger.MergedCacheDigest);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        ModCatalog.WriteChoice(Binaries, "example", true);
        int before = File.ReadAllLines(Requests).Length;
        Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root)); // files.off is still parked.
        Assert.Equal(before, File.ReadAllLines(Requests).Length);
        var result = NativeModsClientStore.OnModEnabledChanged(_root, "example", true)!;
        Assert.True(result.Rebuilt);
        Assert.Equal(["example"], result.IncludedMods);
        Assert.Equal(["Example"], result.MergedTables);
        File.WriteAllText(Cache + ".inputs", "legacy");
        Assert.True(File.Exists(Cache + ".env"));
        Assert.True(installer.Uninstall("example", _root).Succeeded);
        Assert.Empty(NativeModsClientStore.ReadClientModStates(_root));
        Assert.False(File.Exists(Cache + ".env"));
        Assert.False(File.Exists(Cache + ".inputs"));
        Assert.False(Directory.Exists(Cache));
        Assert.Empty(Ledger.Mods);
        Assert.Equal(["validate-package", "rebuild-cache", "check-cache", "clean-cache", "rebuild-cache", "clean-cache"],
            Unloads());
    }

    [Fact]
    public void Matching_environment_still_requires_LECE_to_accept_the_cached_content()
    {
        LeceCacheBridge.Install(_root);
        Assert.True(new WaypointModInstaller().Install(Package(_root), _root).Succeeded);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        File.WriteAllText(Path.Combine(Cache, "content-row-map.json"), "outdated");
        Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));
    }

    [Fact]
    public void Staged_validation_uses_the_live_bridge_and_custom_mod_folder()
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(Package(_root), _root).Succeeded);
        string custom = Directory.CreateDirectory(Path.Combine(_root, "custom")).FullName;
        Directory.CreateDirectory(Path.Combine(custom, "example"));
        File.Copy(Path.Combine(Binaries, "example", "mod.json"), Path.Combine(custom, "example", "mod.json"));
        ModCatalog.WriteChoice(custom, "example", false);
        var work = Path.Combine(_root, "work");
        NativeModsClientStore.PrepareClientChanges(_root, work, "second", Package(_root, "second"), false, custom);
        using var doc = JsonDocument.Parse(File.ReadLines(Requests).Last());
        Assert.Equal("validate-package", doc.RootElement.GetProperty("action").GetString());
        Assert.Empty(doc.RootElement.GetProperty("enabledModIds").EnumerateArray());
        Assert.Single(Ledger.Mods);
    }

    [Fact]
    public void Client_overlays_are_validated_and_duplicate_findings_are_reported_once()
    {
        LeceCacheBridge.Install(_root);
        string pkg = Package(_root);
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {"id":"example","version":"1.0.0","nativeClient":{"replaces":["data.datpatch.json"]}}
            """);
        File.WriteAllText(Path.Combine(_root, "validate-package.response"), """
            {"ok":false,"diagnostics":[
              {"severity":"Error","code":"VFX001","path":"file.pet","message":"Invalid"},
              {"severity":"Error","code":"VFX001","path":"file.pet","message":"Invalid"}],
             "conflicts":[
              {"code":"CNF007","kind":"DatPatchEntry","modA":"example","modB":"other","resource":"key","message":"Conflict"},
              {"code":"CNF007","kind":"DatPatchEntry","modA":"other","modB":"example","resource":"key","message":"Reverse"}]}
            """);
        var audit = new WaypointModInstaller().Install(pkg, _root);
        Assert.False(audit.Succeeded);
        Assert.Equal("file.pet", Assert.Single(audit.Validation.Errors).FilePath);
        Assert.Equal("key", Assert.Single(audit.Conflicts).Resource);
        Assert.False(Directory.Exists(Binaries));
    }

    [Fact]
    public void Unsafe_package_is_rejected_before_the_bridge_reads_it()
    {
        LeceCacheBridge.Install(_root);
        string pkg = Package(_root);
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {"id":"example","nativeClient":{"datPatches":["../data.datpatch.json"],"textPatches":["missing.textpatch.json"]}}
            """);
        var audit = NativeModsClientStore.AuditPackage(pkg, _root);
        Assert.Contains(audit.Validation.Errors, e => e.Code == "NC022");
        Assert.Contains(audit.Validation.Errors, e => e.Code == "PAY008");
        Assert.False(File.Exists(Requests));
    }

    [Fact]
    public void Runtime_failure_without_diagnostics_blocks_install_and_cannot_leave_stale_output()
    {
        LeceCacheBridge.Install(_root);
        string package = Package(_root);
        string response = Path.Combine(_root, "validate-package.response");
        foreach (string failure in new[] { "throw", "invalid json", """{"ok":false,"error":"Invalid content"}""" })
        {
            File.WriteAllText(response, failure);
            var blocked = new WaypointModInstaller().Install(package, _root);
            Assert.False(blocked.Succeeded);
            Assert.Equal("LECE002", Assert.Single(blocked.Validation.Errors).Code);
            Assert.Empty(Ledger.Mods);
        }

        File.Delete(response);
        Assert.True(new WaypointModInstaller().Install(package, _root).Succeeded);
        File.WriteAllText(Path.Combine(_root, "rebuild-cache.response"), """{"ok":false,"stockDatSourceKind":"none","error":"Stock data unavailable"}""");
        File.WriteAllText(Path.Combine(_root, "clean-cache.response"), "throw");
        var outcome = NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root);
        Assert.Equal(L.Text("LECE could not find the stock game files. Check Client/Content.ggpk, Client/Bundles2/_.index.bin or Client/Data/*.datc64."), outcome.Diagnostic);
        Assert.True(outcome.Removed);
        Assert.False(Directory.Exists(Cache));
        Assert.Null(Ledger.MergedCacheDigest);
    }

    [Fact]
    public void Explicit_ids_override_old_client_state_when_the_server_disables_one_mod()
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(Package(_root, "one"), _root).Succeeded);
        Assert.True(installer.Install(Package(_root, "two"), _root).Succeeded);
        File.WriteAllText(NativeModsClientStore.GetClientModStatePath(_root), """{"ONE":true,"other":true}""");
        ModCatalog.WriteChoice(Binaries, "one", false);
        Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.Empty(NativeModsClientStore.SyncClientHalves(_root));
        var states = NativeModsClientStore.ReadClientModStates(_root);
        Assert.False(states["one"]);
        Assert.True(states["TWO"]);
        Assert.Equal(3, states.Count);
        Assert.True(states["other"]);
        var rebuilt = NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root);
        Assert.Equal(["two"], rebuilt.IncludedMods);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
    }

    [Fact]
    public void Standalone_patches_survive_the_last_managed_uninstall_and_are_checked_by_LECE()
    {
        LeceCacheBridge.Install(_root);
        string mods = WaypointModInstaller.GetClientModsRoot(_root);
        void Standalone(string id, bool enabled = true)
        {
            string dir = Directory.CreateDirectory(Path.Combine(mods, id)).FullName;
            File.WriteAllText(Path.Combine(dir, "mod.json"), $$"""
                {"id":"{{id}}","enabled":{{JsonSerializer.Serialize(enabled)}},"nativeClient":{"textPatches":["ui.textpatch.json"]} }
                """);
        }

        Standalone("standalone");
        Standalone("disabled", false);
        Standalone("parked");
        Directory.CreateDirectory(Path.Combine(mods, "parked", "files.off"));
        Standalone("off");
        File.WriteAllText(NativeModsClientStore.GetClientModStatePath(_root), """{"OFF":false}""");
        var requirement = Assert.Single(NativeModsSdkCompatibility.CollectEnabledRequirements(_root));
        Assert.Equal("standalone", requirement.ModId);
        Assert.True(requirement.NeedsCacheBridge);
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(Package(_root), _root).Succeeded);
        Assert.Equal(["example", "standalone"], NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root).IncludedMods);
        File.Delete(Requests);
        Assert.True(installer.Uninstall("example", _root).Succeeded);
        Assert.Empty(Ledger.Mods);
        Assert.True(Directory.Exists(Cache));
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        var calls = File.ReadLines(Requests).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();
        Assert.Equal(["rebuild-cache", "check-cache"], calls.Select(r => r.GetProperty("action").GetString()));
        Assert.All(calls, r => Assert.Equal(["standalone"], r.GetProperty("enabledModIds").Deserialize<string[]>()!));
    }

    [Fact]
    public void Rebuild_excludes_a_parked_sprite_mod_until_its_payload_is_restored()
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(Package(_root), _root).Succeeded);
        string pkg = Package(_root, "sprites");
        File.Delete(Path.Combine(pkg, "client", "data.datpatch.json"));
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {"id":"sprites","version":"1.0.0","nativeClient":{"spritePatches":[
              {"name":"Custom","texture":"Art/Custom.dds","x1":1,"y1":1,"x2":8,"y2":8}]}}
            """);
        Assert.True(installer.Install(pkg, _root).Succeeded);
        string files = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "sprites", "files");
        Directory.Move(files, files + ".off");
        Assert.Equal(["example"], NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root).IncludedMods);
        Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.Empty(NativeModsClientStore.SyncClientHalves(_root));
        Assert.Equal(["example", "sprites"], NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root).IncludedMods);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (string arg in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Linked_client_blocks_bridge_audit_and_install_before_any_writes(bool installed)
    {
        string other = Path.Combine(_root, "other");
        string target = Directory.CreateDirectory(WaypointExtenderManager.GetClientDir(other)).FullName;
        if (installed) LeceCacheBridge.Install(other);
        string link = WaypointExtenderManager.GetClientDir(_root);
        CreateDirectoryLink(link, target);

        string package = Package(_root);
        Assert.Equal(LeceBridgeAvailability.LinkedClient, new LeceBridgeInvoker(_root, []).CheckCache().Availability);
        var audit = NativeModsClientStore.AuditPackage(package, _root);
        Assert.Equal("LECE004", Assert.Single(audit.Validation.Errors).Code);
        var installer = new WaypointModInstaller();
        var result = installer.Install(package, _root);
        Assert.False(result.Succeeded);
        Assert.Equal(L.Text("Cannot modify LECE in a linked Client folder."), result.FailureReason);
        Assert.False(installer.Uninstall("example", _root).Succeeded);
        Assert.False(File.Exists(Requests));
        Assert.False(Directory.Exists(Binaries));
        Assert.False(Directory.Exists(Path.Combine(target, "Mods")));
    }

    [Fact]
    public void Server_only_upgrade_forwards_stock_override_and_rebuild_warnings()
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        string pkg = Package(_root);
        Assert.True(installer.Install(pkg, _root).Succeeded);
        Assert.True(installer.Install(Package(_root, "remaining"), _root).Succeeded);
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """{"id":"example","version":"2.0.0"}""");
        string stock = Directory.CreateDirectory(Path.Combine(_root, "stock")).FullName;
        File.WriteAllText(Path.Combine(_root, "rebuild-cache.response"), """{"ok":true,"rebuilt":true,"warnings":["fixture"]}""");
        var result = installer.Install(pkg, _root, new InstallOptions { StockClientDirectory = stock });
        Assert.True(result.Succeeded);
        Assert.Contains(result.Validation.Warnings, w => w.Code == "LECE003" && w.Message == "fixture");
        using var request = JsonDocument.Parse(File.ReadLines(Requests).Last());
        Assert.Equal(stock, request.RootElement.GetProperty("stockClientDirectory").GetString());
        Assert.Equal(["remaining"], request.RootElement.GetProperty("enabledModIds").Deserialize<string[]>()!);
    }

    [Fact]
    public void Staged_removal_only_changes_shadow_metadata()
    {
        LeceCacheBridge.Install(_root);
        Assert.True(new WaypointModInstaller().Install(Package(_root), _root).Succeeded);
        Assert.Empty(NativeModsClientStore.SyncClientHalves(_root));
        string work = Path.Combine(_root, "work");
        NativeModsClientStore.PrepareClientChanges(_root, work, "example", null, false);
        string shadow = Path.Combine(work, NativeModsClientStore.NativeStageFolder);
        Assert.Empty(WaypointModInstaller.ReadLedger(shadow).Mods);
        Assert.Empty(NativeModsClientStore.ReadClientModStates(shadow));
        Assert.Equal("digest", WaypointModInstaller.ReadLedger(shadow).MergedCacheDigest);
        Assert.Single(Ledger.Mods);
        Assert.True(NativeModsClientStore.ReadClientModStates(_root)["example"]);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
    }

    [Fact]
    public void Loose_tables_take_precedence_only_when_present()
    {
        string data = Directory.CreateDirectory(Path.Combine(_root, "Data")).FullName;
        Assert.Equal("None", NativeModsExtender.DetectStockDatSourceKind(_root));
        Directory.CreateDirectory(Path.Combine(_root, "Bundles2"));
        File.WriteAllText(Path.Combine(_root, "Bundles2", "_.index.bin"), "");
        Assert.Equal("Bundles2", NativeModsExtender.DetectStockDatSourceKind(_root));
        File.WriteAllText(Path.Combine(_root, "Content.ggpk"), "");
        Assert.Equal("StandaloneGgpk", NativeModsExtender.DetectStockDatSourceKind(_root));
        File.WriteAllText(Path.Combine(data, "Example.datc64"), "");
        Assert.Equal("Data", NativeModsExtender.DetectStockDatSourceKind(_root));
    }

    private static string RealBridge => Environment.GetEnvironmentVariable("LECE_BRIDGE_DLL")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Git", "LocalExile-Repos",
            "LocalExile-ClientExtender", "src", "LocalExile.Client.Waypoint", "bin", "Release", "net10.0", LeceBridgeInvoker.FileName);

    private sealed class RealBridgeFactAttribute : FactAttribute
    {
        public RealBridgeFactAttribute()
        {
            if (!File.Exists(RealBridge)) Skip = "Set LECE_BRIDGE_DLL or build LECE in Release to run this integration test.";
        }
    }

    [RealBridgeFact]
    public void Real_bridge_validates_invalid_data_and_builds_checks_and_cleans_a_loose_sprite_overlay()
    {
        var runtime = new LeceBridgeInvoker(_root, ["example"], bridgePath: RealBridge);
        Assert.True(LeceBridgeInvoker.HasCacheBridge(Path.GetDirectoryName(RealBridge)!));
        var invalid = runtime.ValidatePackage(Package(_root));
        Assert.False(invalid.Ok);
        Assert.Contains(invalid.Diagnostics, d => d.Code.StartsWith("DAT", StringComparison.Ordinal));
        string client = WaypointExtenderManager.GetClientDir(_root);
        string mod = Directory.CreateDirectory(Path.Combine(client, "Mods", "example")).FullName;
        File.WriteAllText(Path.Combine(mod, "mod.json"), """
            {"id":"example","nativeClient":{"spritePatches":[
              {"name":"Custom","texture":"Art/Custom.dds","x1":1,"y1":1,"x2":8,"y2":8}]}}
            """);
        Directory.CreateDirectory(Path.Combine(client, "Data"));
        File.WriteAllBytes(Path.Combine(client, "Data", "fixture.datc64"), []);
        Directory.CreateDirectory(Path.Combine(client, "Art"));
        File.WriteAllBytes(Path.Combine(client, "Art", "UIImages1.txt"),
            Encoding.Unicode.GetBytes("\"Stock\" \"Art/Stock.dds\" 1 1 8 8\r\n"));
        Assert.False(runtime.CheckCache().IsCurrent);
        var built = runtime.RebuildCache();
        Assert.True(built.Rebuilt, built.Error);
        Assert.NotEmpty(built.ContentRowMapDigest!);
        Assert.True(runtime.CheckCache().IsCurrent);
        Assert.True(runtime.CleanCache().Cleaned);
        Assert.False(Directory.Exists(Cache));
    }

    [RealBridgeFact]
    public void Real_bridge_upgrade_audit_repairs_broken_same_id_mod_while_catching_other_conflicts()
    {
        string sourceDir = Path.GetDirectoryName(RealBridge)!;
        string hostDir = Directory.CreateDirectory(WaypointExtenderManager.GetManagedHostDir(_root)).FullName;
        foreach (string dll in Directory.EnumerateFiles(sourceDir, "*.dll"))
            if (Path.GetFileName(dll).StartsWith("LocalExile.Client.", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(dll).Equals("OozSharp.dll", StringComparison.OrdinalIgnoreCase))
                File.Copy(dll, Path.Combine(hostDir, Path.GetFileName(dll)), overwrite: true);

        string ValidPatch(string modId, string key) => $$"""
            {"schemaVersion":1,"modId":"{{modId}}","tables":{"ClientStrings":{"append":[{"key":"{{key}}","fields":{"Id":"{{key}}","Text":"Hi"} }] } } }
            """;

        string pkgExample = Package(_root, "example");
        File.WriteAllText(Path.Combine(pkgExample, "client", "data.datpatch.json"), ValidPatch("example", "ExampleKey"));
        string pkgOther = Package(_root, "other");
        File.WriteAllText(Path.Combine(pkgOther, "client", "data.datpatch.json"), ValidPatch("other", "OtherKey"));

        var installer = new WaypointModInstaller();
        var opts = new InstallOptions { RebuildMergedCache = false };
        Assert.True(installer.Install(pkgExample, _root, opts).Succeeded);
        Assert.True(installer.Install(pkgOther, _root, opts).Succeeded);

        // Corrupt the installed copy of "example" so LECE would fail if it loaded the old mod during upgrade audit.
        File.Delete(Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "example", "files", "data.datpatch.json"));

        var repairAudit = NativeModsClientStore.AuditPackage(pkgExample, _root);
        Assert.True(repairAudit.Succeeded, repairAudit.ToHumanReadableSummary());

        // Conflicts against other active mods must still be detected.
        File.WriteAllText(Path.Combine(pkgExample, "client", "data.datpatch.json"), ValidPatch("example", "OtherKey"));
        var conflictAudit = NativeModsClientStore.AuditPackage(pkgExample, _root);
        Assert.False(conflictAudit.Succeeded);
        Assert.Contains(conflictAudit.Conflicts, c => c.Code == "CNF007");
    }

    [Fact]
    public void Upgrade_audit_excludes_candidate_id_while_keeping_other_enabled_mods()
    {
        LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        string pkgOne = Package(_root, "example");
        string pkgTwo = Package(_root, "other");
        Assert.True(installer.Install(pkgOne, _root).Succeeded);
        Assert.True(installer.Install(pkgTwo, _root).Succeeded);

        File.Delete(Requests);
        var audit = NativeModsClientStore.AuditPackage(pkgOne, _root);
        Assert.True(audit.Succeeded);
        using var doc = JsonDocument.Parse(File.ReadLines(Requests).Single());
        Assert.Equal("validate-package", doc.RootElement.GetProperty("action").GetString());
        Assert.Equal(["other"], doc.RootElement.GetProperty("enabledModIds").Deserialize<string[]>()!);
    }

    [Fact]
    public void Bridge_shares_framework_assemblies_and_rejects_null_response_elements()
    {
        string dll = LeceCacheBridge.Install(_root);
        string host = Path.GetDirectoryName(dll)!;
        foreach (string frameworkDll in new[] { "netstandard.dll", "mscorlib.dll", "Microsoft.Win32.Primitives.dll", "Microsoft.CSharp.dll", "WindowsBase.dll" })
            File.WriteAllText(Path.Combine(host, frameworkDll), "not a valid PE");

        var bridge = new LeceBridgeInvoker(_root, ["example"]);
        Assert.True(bridge.ValidatePackage(Package(_root)).Ok);

        foreach (string malformed in new[] { """{"ok":true,"warnings":[null]}""", """{"ok":false,"diagnostics":[{}]}""", """{"ok":false,"conflicts":[{}]}""" })
        {
            File.WriteAllText(Path.Combine(_root, "check-cache.response"), malformed);
            var bad = bridge.CheckCache();
            Assert.False(bad.Ok);
            Assert.Equal(LeceBridgeAvailability.LoadFailed, bad.Availability);
        }
    }

    [Fact]
    public void Dangling_client_mods_link_is_blocked_as_linked_client()
    {
        Directory.CreateDirectory(WaypointExtenderManager.GetClientDir(_root));
        string target = Directory.CreateDirectory(Path.Combine(_root, "removed-target")).FullName;
        string modsLink = WaypointModInstaller.GetClientModsRoot(_root);
        CreateDirectoryLink(modsLink, target);
        Directory.Delete(target);

        Assert.True(LeceBridgeInvoker.IsLinkedClient(_root));
        Assert.Equal(LeceBridgeAvailability.LinkedClient, new LeceBridgeInvoker(_root, []).CheckCache().Availability);
        var audit = NativeModsClientStore.AuditPackage(Package(_root), _root);
        Assert.Equal("LECE004", Assert.Single(audit.Validation.Errors).Code);
    }

    [Fact]
    public async Task Live_client_mods_link_blocks_uninstall_and_cache_cleanup_without_touching_target()
    {
        Directory.CreateDirectory(WaypointExtenderManager.GetClientDir(_root));
        string targetMods = Directory.CreateDirectory(Path.Combine(_root, "shared-mods")).FullName;
        string sentinelMod = Directory.CreateDirectory(Path.Combine(targetMods, "keep-me")).FullName;
        File.WriteAllText(Path.Combine(sentinelMod, "mod.json"), """{"id":"keep-me","version":"1.0.0"}""");
        string sentinelCache = Directory.CreateDirectory(Path.Combine(targetMods, ".merged-cache")).FullName;
        File.WriteAllText(Path.Combine(sentinelCache, "content-row-map.json"), "keep");
        File.WriteAllText(Path.Combine(targetMods, ".merged-cache.env"), "env");
        File.WriteAllText(Path.Combine(targetMods, ".merged-cache.inputs"), "inputs");
        File.WriteAllText(Path.Combine(targetMods, WaypointModInstaller.LedgerFileName), """{"schemaVersion":1,"mods":[]}""");
        File.WriteAllText(Path.Combine(targetMods, NativeModsClientStore.ClientModStateFileName), "{}");

        CreateDirectoryLink(WaypointModInstaller.GetClientModsRoot(_root), targetMods);

        NativeModsClientStore.CleanMergedCache(_root, new LeceBridgeInvoker(_root, []));
        var removed = await NativeModsExtender.UninstallAsync(_root, removeClientMods: true, isReleaseInstall: false,
            patcher: new ClientPatcherBridge(allowSynthetic: true));

        Assert.False(removed.Succeeded);
        Assert.Equal(L.Text("Cannot modify LECE in a linked Client folder."), removed.Message);
        Assert.True(File.Exists(Path.Combine(sentinelMod, "mod.json")));
        Assert.True(File.Exists(Path.Combine(sentinelCache, "content-row-map.json")));
        Assert.True(File.Exists(Path.Combine(targetMods, ".merged-cache.env")));
        Assert.True(File.Exists(Path.Combine(targetMods, ".merged-cache.inputs")));
        Assert.True(File.Exists(Path.Combine(targetMods, WaypointModInstaller.LedgerFileName)));
        Assert.True(File.Exists(Path.Combine(targetMods, NativeModsClientStore.ClientModStateFileName)));
    }

    [Fact]
    public void ActionAliases_only_mod_rebuilds_and_cleans_merged_cache()
    {
        LeceCacheBridge.Install(_root);
        string pkg = Path.Combine(_root, "pkg-actions");
        Directory.CreateDirectory(pkg);
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {"id":"actions","version":"1.0.0","compatibleClientVersions":["1.0.0"],
             "nativeClient":{"actionAliases":[{"newActionId":"custom_dash","baseActionId":"dash","mode":"Both"}]}}
            """);

        var installer = new WaypointModInstaller();
        var installed = installer.Install(pkg, _root);
        Assert.True(installed.Succeeded, installed.ToHumanReadableSummary());
        Assert.Equal("digest", installed.MergedCacheDigest);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.Single(Ledger.Mods.Single().Manifest.NativeClient!.ActionAliases);

        ModCatalog.WriteChoice(Binaries, "actions", false);
        Assert.True(NativeModsClientStore.OnModEnabledChanged(_root, "actions", false)!.Removed);
        Assert.False(Directory.Exists(Cache));

        ModCatalog.WriteChoice(Binaries, "actions", true);
        var rebuilt = NativeModsClientStore.OnModEnabledChanged(_root, "actions", true)!;
        Assert.True(rebuilt.Rebuilt);
        Assert.Equal(["actions"], rebuilt.IncludedMods);
        Assert.True(installer.Uninstall("actions", _root).Succeeded);
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public void AnimationPatches_only_mod_passes_validation_deploys_glbs_and_preserves_merged_cache()
    {
        LeceCacheBridge.Install(_root);
        string pkg = Path.Combine(_root, "pkg-anims");
        string animDir = Directory.CreateDirectory(Path.Combine(pkg, "client", "animations")).FullName;
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {"id":"anims","version":"1.0.0","compatibleClientVersions":["1.0.0"],
             "nativeClient":{"animationPatches":["animations/player.animpatch.json"]}}
            """);
        File.WriteAllText(Path.Combine(animDir, "player.animpatch.json"), """
            {"schemaVersion":1,"modId":"anims","rigs":{"marauder":{"clips":[{"name":"slash","glbFile":"Slash.glb","contactsMs":[100]}]}}}
            """);
        File.WriteAllBytes(Path.Combine(animDir, "Slash.glb"), [1, 2, 3, 4]);

        // Unreferenced files outside Mods/<id>/ must still be blocked by PAY003.
        string stray = Path.Combine(animDir, "Stray.txt");
        File.WriteAllText(stray, "stray");
        var strayAudit = NativeModsClientStore.AuditPackage(pkg, _root);
        Assert.False(strayAudit.Succeeded);
        Assert.Contains(strayAudit.Validation.Errors, e => e.Code == "PAY003" && e.FilePath == "animations/Stray.txt");
        File.Delete(stray);

        var installer = new WaypointModInstaller();
        var installed = installer.Install(pkg, _root, new InstallOptions { DeployLooseOverlays = false });
        Assert.True(installed.Succeeded, installed.ToHumanReadableSummary());
        Assert.Equal("digest", installed.MergedCacheDigest);
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.Single(Ledger.Mods.Single().Manifest.NativeClient!.AnimationPatches);
        Assert.True(File.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "anims", "files", "animations", "slash.glb")));

        // Standalone animation-only mod must also preserve .merged-cache after managed uninstall.
        string standaloneDir = Directory.CreateDirectory(Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "standalone-anim")).FullName;
        File.WriteAllText(Path.Combine(standaloneDir, "mod.json"), """
            {"id":"standalone-anim","enabled":true,"nativeClient":{"animationPatches":["animations/extra.animpatch.json"]}}
            """);
        Assert.True(installer.Uninstall("anims", _root).Succeeded);
        Assert.True(Directory.Exists(Cache));
        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
    }

    [Fact]
    public void Standalone_non_merged_client_mod_is_validated_for_conflicts_without_requiring_cache()
    {
        LeceCacheBridge.Install(_root);
        string mods = WaypointModInstaller.GetClientModsRoot(_root);
        string standaloneDir = Directory.CreateDirectory(Path.Combine(mods, "standalone-ui")).FullName;
        File.WriteAllText(Path.Combine(standaloneDir, "mod.json"), """
            {"id":"standalone-ui","enabled":true,"nativeClient":{"overlays":["Metadata/UI/Mods/standalone-ui/Panel.ui"]}}
            """);

        Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        Assert.False(File.Exists(Requests));

        var audit = NativeModsClientStore.AuditPackage(Package(_root), _root);
        Assert.True(audit.Succeeded);
        using var doc = JsonDocument.Parse(File.ReadLines(Requests).Single());
        Assert.Equal("validate-package", doc.RootElement.GetProperty("action").GetString());
        Assert.Equal(["standalone-ui"], doc.RootElement.GetProperty("enabledModIds").Deserialize<string[]>()!);
    }

    [Fact]
    public void AuditPackage_can_defer_bridge_validation_while_still_enforcing_local_checks()
    {
        LeceCacheBridge.Install(_root);
        File.WriteAllText(Path.Combine(_root, "validate-package.response"), """{"ok":false,"error":"Requires newer LECE"}""");

        string valid = Package(_root);
        var localOnly = NativeModsClientStore.AuditPackage(valid, _root, includeLeceBridge: false);
        Assert.True(localOnly.Succeeded);
        Assert.False(File.Exists(Requests));

        var withBridge = NativeModsClientStore.AuditPackage(valid, _root, includeLeceBridge: true);
        Assert.False(withBridge.Succeeded);
        Assert.Equal("LECE002", Assert.Single(withBridge.Validation.Errors).Code);

        string invalid = Package(_root, "bad");
        File.WriteAllText(Path.Combine(invalid, "mod.json"), """{"id":"bad","nativeClient":{"datPatches":["../escape.datpatch.json"]}}""");
        var localRejected = NativeModsClientStore.AuditPackage(invalid, _root, includeLeceBridge: false);
        Assert.False(localRejected.Succeeded);
        Assert.Contains(localRejected.Validation.Errors, e => e.Code == "NC022");
    }

    [Fact]
    public void Unrelated_assembly_only_install_preserves_existing_merged_cache()
    {
        string dll = LeceCacheBridge.Install(_root);
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(Package(_root), _root).Succeeded);
        Assert.True(Directory.Exists(Cache));
        Assert.Equal("digest", Ledger.MergedCacheDigest);

        // Installing an unrelated assembly-only dual-side mod when LECE is unavailable must not wipe another mod's cache.
        File.Delete(dll);
        string asmPkg = Path.Combine(_root, "pkg-asm");
        Directory.CreateDirectory(asmPkg);
        File.WriteAllText(Path.Combine(asmPkg, "mod.json"), """
            {"id":"asm-only","version":"1.0.0","compatibleClientVersions":["1.0.0"],
             "nativeClient":{"assembly":"asm-only.Client.dll"}}
            """);
        File.WriteAllText(Path.Combine(asmPkg, "asm-only.Client.dll"), "fixture");
        var installed = installer.Install(asmPkg, _root);
        Assert.True(installed.Succeeded, installed.ToHumanReadableSummary());
        Assert.True(Directory.Exists(Cache));
        Assert.Equal("digest", Ledger.MergedCacheDigest);
    }

    [Fact]
    public void AuditPrompt_surfaces_legacy_extender_warning_when_LECE_is_enabled()
    {
        var warningText = L.Text("Update LECE in Settings to validate client mods and build their game data.");
        var report = new InstallAuditReport(
            true, false, null, "example", "Example", "1.0.0", true, false, null,
            [], [], [], [], [], [],
            new ValidationReport([new(DiagnosticSeverity.Warning, "LECE001", warningText)]),
            [], [], null, null, null);

        var promptOn = Waypoint.ModsText.AuditPrompt(report, nativeModsEnabled: true);
        Assert.Contains(warningText, promptOn.Message, StringComparison.Ordinal);

        var promptOff = Waypoint.ModsText.AuditPrompt(report, nativeModsEnabled: false);
        Assert.DoesNotContain(warningText, promptOff.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) ClientLocator.DeleteTree(_root);
    }
}
