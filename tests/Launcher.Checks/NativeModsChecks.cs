using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core;
using Launcher.Core.NativeMods;
using LocalExile.Client.Patcher;
using LocalExile.Client.Waypoint;

static class NativeModsChecks
{
    public static async Task RunAsync(string fixture, Action<bool, string> check)
    {
        // 1. CheckoutIgnores includes /Client/Mods/
        check(CheckoutIgnores.Patterns.Contains("/Client/Mods/"),
            "CheckoutIgnores excludes /Client/Mods/ so dual-side client mods never dirty a git checkout");

        // 2. GitHub release parser & local zip staging / zip-slip rejection
        check(NativeModsReleases.Repository == "LocalExile/LocalExile-ClientExtender",
            "LECE GitHub release repository points to LocalExile/LocalExile-ClientExtender");
        const string releaseJson = """
        {
          "tag_name": "1.2.2",
          "html_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.2.2",
          "body": "Release notes",
          "assets": [
            {
              "name": "LECE-win-x64-v1.2.2.zip",
              "browser_download_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/download/1.2.2/LECE-win-x64-v1.2.2.zip",
              "size": 123456,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            },
            {
              "name": "LECE-win-x64-v1.2.2.zip.sha256",
              "browser_download_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/download/1.2.2/LECE-win-x64-v1.2.2.zip.sha256"
            }
          ]
        }
        """;
        var parsedRelease = NativeModsReleases.ParseRelease(releaseJson);
        check(parsedRelease is { Version: "1.2.2", ZipName: "LECE-win-x64-v1.2.2.zip" }
            && parsedRelease.Sha256 == "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            && parsedRelease.HashUrl is not null,
            "LECE GitHub release JSON parses win-x64 zip, digest, and .sha256 sidecar");

        string nmRoot = Path.Combine(fixture, "nativemods-checks");
        Directory.CreateDirectory(nmRoot);

        // Zip-slip rejection
        string badZip = Path.Combine(nmRoot, "evil.zip");
        using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.dll");
            using var w = new StreamWriter(entry.Open());
            w.Write("bad");
        }
        bool zipSlipRejected = false;
        try { NativeModsReleases.StageLocalZip(badZip); }
        catch (InvalidDataException) { zipSlipRejected = true; }
        check(zipSlipRejected, "NativeMods zip staging rejects zip-slip entries");

        // Build a valid local dist bundle + zip
        string distDir = Path.Combine(nmRoot, "dist-win-x64");
        Directory.CreateDirectory(Path.Combine(distDir, "addresses"));
        File.WriteAllText(Path.Combine(distDir, "LocalExile.ClientHost.dll"), "shim-fixture");
        File.WriteAllText(Path.Combine(distDir, "version.dll"), "proxy-fixture");
        File.WriteAllText(Path.Combine(distDir, "hostfxr.dll"), "hostfxr-fixture");
        File.WriteAllText(Path.Combine(distDir, "coreclr.dll"), "coreclr-fixture");
        File.WriteAllText(Path.Combine(distDir, "LocalExile.Client.Host.dll"), "managed-host-fixture");
        File.WriteAllText(Path.Combine(distDir, "LocalExile.Client.Host.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(distDir, "addresses", "3.29.3d.json"), "{}");
        File.WriteAllText(Path.Combine(distDir, "version.txt"), "1.1.0");

        string goodZip = Path.Combine(nmRoot, "NativeMods-win-x64-1.1.0.zip");
        ZipFile.CreateFromDirectory(distDir, goodZip);
        var stagedFromZip = NativeModsReleases.StageLocalZip(goodZip);
        check(stagedFromZip.Version == "1.1.0" && File.Exists(stagedFromZip.NativeShimPath) && stagedFromZip.ProxyVersionDllPath is not null,
            "NativeMods local zip stages and validates required native/runtime files");
        NativeModsReleases.Discard(stagedFromZip);

        // Missing addresses/3.29.3d.json must be rejected
        string missingAddrDir = Path.Combine(nmRoot, "dist-no-addr");
        Directory.CreateDirectory(missingAddrDir);
        File.WriteAllText(Path.Combine(missingAddrDir, "LocalExile.ClientHost.dll"), "shim");
        File.WriteAllText(Path.Combine(missingAddrDir, "hostfxr.dll"), "hostfxr");
        File.WriteAllText(Path.Combine(missingAddrDir, "coreclr.dll"), "coreclr");
        File.WriteAllText(Path.Combine(missingAddrDir, "LocalExile.Client.Host.dll"), "host");
        File.WriteAllText(Path.Combine(missingAddrDir, "LocalExile.Client.Host.runtimeconfig.json"), "{}");
        bool missingAddrRejected = false;
        try { NativeModsReleases.StageLocalDirectory(missingAddrDir); }
        catch (InvalidDataException) { missingAddrRejected = true; }
        check(missingAddrRejected, "NativeMods bundle staging rejects bundles missing addresses/3.29.3d.json");

        // 3. Launch environment builder (Windows & Linux/Proton, opt-in & opt-out)
        var optOutLinux = NativeModsExtender.BuildLaunchEnvironment("/games/LocalExile", optedIn: false, ExtenderInstallMode.ProxyVersionDll, isLinux: true, "d3d11=n;version=n,b");
        check(optOutLinux["LECE_HOST_DIR"] is null && optOutLinux["LECE_MODS_DIR"] is null
            && optOutLinux["NATIVEMODS_HOST_DIR"] is null && optOutLinux["NATIVEMODS_MODS_DIR"] is null
            && optOutLinux["WINEDLLOVERRIDES"] == "d3d11=n",
            "Opted-out Linux launch clears LECE_* and NATIVEMODS_* and strips only version=n,b from WINEDLLOVERRIDES");

        var optInLinuxProxy = NativeModsExtender.BuildLaunchEnvironment("/games/LocalExile", optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: true, "d3d11=n");
        check(optInLinuxProxy["LECE_HOST_DIR"] == @"Z:\games\LocalExile\Client\nativemods-host"
            && optInLinuxProxy["LECE_ADDRESSES_DIR"] == @"Z:\games\LocalExile\Client\nativemods-host\addresses"
            && optInLinuxProxy["LECE_MODS_DIR"] == @"Z:\games\LocalExile\Client\Mods"
            && optInLinuxProxy["LECE_LOG_PATH"] == @"Z:\games\LocalExile\logs\nativemods-shim.log"
            && optInLinuxProxy["NATIVEMODS_HOST_DIR"] == @"Z:\games\LocalExile\Client\nativemods-host"
            && optInLinuxProxy["NATIVEMODS_ADDRESSES_DIR"] == @"Z:\games\LocalExile\Client\nativemods-host\addresses"
            && optInLinuxProxy["NATIVEMODS_MODS_DIR"] == @"Z:\games\LocalExile\Client\Mods"
            && optInLinuxProxy["NATIVEMODS_LOG_PATH"] == @"Z:\games\LocalExile\logs\nativemods-shim.log"
            && optInLinuxProxy["WINEDLLOVERRIDES"] == "d3d11=n;version=n,b",
            "Opted-in Linux proxy launch sets Z:\\ Wine paths (LECE_* and NATIVEMODS_*) and appends version=n,b without clobbering existing WINEDLLOVERRIDES");

        var optInLinuxProxyDup = NativeModsExtender.BuildLaunchEnvironment("/games/LocalExile", optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: true, "version=n,b");
        check(optInLinuxProxyDup["WINEDLLOVERRIDES"] == "version=n,b",
            "WINEDLLOVERRIDES does not duplicate version=n,b when already present");

        var optInWin = NativeModsExtender.BuildLaunchEnvironment(nmRoot, optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: false);
        check(!optInWin.ContainsKey("WINEDLLOVERRIDES") && optInWin["NATIVEMODS_MODS_DIR"] == Path.Combine(nmRoot, "Client", "Mods"),
            "Opted-in Windows launch sets native paths without WINEDLLOVERRIDES");

        // 4. Extender lifecycle: Proxy mode + ImportTable (.nmimp) mode + Release install guard + Stock Game.exe invariant
        string checkout = Path.Combine(nmRoot, "checkout");
        string clientDir = Path.Combine(checkout, "Client");
        Directory.CreateDirectory(clientDir);
        byte[] syntheticPe = BuildSyntheticPe32Plus();
        string stockExe = Path.Combine(clientDir, "Game.exe");
        string patchedExe = Path.Combine(clientDir, "Game.patched.exe");
        File.WriteAllBytes(stockExe, syntheticPe);
        File.WriteAllBytes(patchedExe, syntheticPe);
        string stockShaBefore = Convert.ToHexStringLower(SHA256.HashData(syntheticPe));

        var prevOverride = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            var syntheticPatcher = new ClientPatcherBridge(allowSynthetic: true);
            var stagedDir = NativeModsReleases.StageLocalDirectory(distDir);

            // Release install refuses ImportTable (.nmimp) mode
            var releaseBlocked = await NativeModsExtender.InstallAsync(checkout, stagedDir, ExtenderInstallMode.ImportTable, optedIn: true, isReleaseInstall: true, syntheticPatcher);
            check(!releaseBlocked.Succeeded && releaseBlocked.Message.Contains("Proxy", StringComparison.OrdinalIgnoreCase),
                "Release installs refuse .nmimp import-patch mode and direct users to Proxy (version.dll)");

            // Install Proxy mode while opted-out -> version.dll is parked as version.dll.disabled
            var proxyInstall = await NativeModsExtender.InstallAsync(checkout, stagedDir, ExtenderInstallMode.ProxyVersionDll, optedIn: false, isReleaseInstall: false, syntheticPatcher);
            check(proxyInstall.Succeeded && !File.Exists(Path.Combine(clientDir, "version.dll")) && File.Exists(Path.Combine(clientDir, NativeModsExtender.ProxyDisabledFileName)),
                "Installing NativeMods while opted-out parks Client/version.dll as version.dll.disabled");

            // Opt-in ON -> restores version.dll cleanly
            var proxyOn = await NativeModsExtender.SetEnabledAsync(checkout, enabled: true, ExtenderInstallMode.ProxyVersionDll, isReleaseInstall: false, syntheticPatcher);
            check(proxyOn.Succeeded && proxyOn.Health.IsHealthy && File.Exists(Path.Combine(clientDir, "version.dll")),
                "Enabling Proxy mode restores Client/version.dll and reports healthy");

            // Switch to ImportTable (.nmimp) on source checkout -> parks version.dll and patches Game.patched.exe
            var importOn = await NativeModsExtender.SetEnabledAsync(checkout, enabled: true, ExtenderInstallMode.ImportTable, isReleaseInstall: false, syntheticPatcher);
            check(importOn.Succeeded && importOn.Health.IsHealthy && importOn.Health.PeImportVerified && !File.Exists(Path.Combine(clientDir, "version.dll"))
                && Pe32PlusImage.FileHasImportedDll(patchedExe, WaypointExtenderManager.NativeShimFileName),
                "Enabling ImportTable (.nmimp) on source checkout patches Game.patched.exe and parks version.dll");

            // Disable ImportTable -> exact byte restore of Game.patched.exe
            var importOff = await NativeModsExtender.SetEnabledAsync(checkout, enabled: false, ExtenderInstallMode.ImportTable, isReleaseInstall: false, syntheticPatcher);
            string patchedShaRestored = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(patchedExe)));
            check(importOff.Succeeded && !importOff.Health.PeImportVerified && patchedShaRestored == stockShaBefore
                && !Pe32PlusImage.FileHasImportedDll(patchedExe, WaypointExtenderManager.NativeShimFileName),
                "Disabling ImportTable (.nmimp) restores Game.patched.exe byte-for-byte");

            // Uninstall removes extender files cleanly while preserving stock Game.exe
            var removed = await NativeModsExtender.UninstallAsync(checkout, removeClientMods: false, isReleaseInstall: false, syntheticPatcher);
            string stockShaAfter = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(stockExe)));
            check(removed.Succeeded && !removed.Health.IsInstalled && !File.Exists(Path.Combine(clientDir, "LocalExile.ClientHost.dll"))
                && !Directory.Exists(Path.Combine(clientDir, "nativemods-host")) && stockShaAfter == stockShaBefore,
                "Uninstalling NativeMods removes all extender files and leaves stock Game.exe byte-identical");
        }
        finally
        {
            ClientLocator.BuildOverride = prevOverride;
        }

        // 5. Dual-side mod catalog, launcher validation, split deploy and runtime delegation
        var catalogListings = ModRepository.ParseIndex("""
        {
          "version": 1,
          "mods": [
            {
              "id": "garden",
              "name": "Garden",
              "path": "mods/garden",
              "version": "1.0.0",
              "nativeClient": { "required": true, "rawAccess": false, "datPatchesCount": 1, "hasClientAssembly": true }
            },
            {
              "id": "plain",
              "name": "Plain",
              "path": "mods/plain",
              "version": "1.0.0"
            }
          ]
        }
        """);
        check(catalogListings.Count == 2 && catalogListings[0].HasNativeClient && catalogListings[0].NativeClient!.Required
            && catalogListings[0].NativeClient!.DatPatchCount == 1 && !catalogListings[1].HasNativeClient,
            "mods.json catalog parser reads nativeClient summaries while keeping server-only listings unchanged");

        // Build a valid dual-side mod package with a .datpatch.json targeting ClientStrings (verified appendable)
        string pkgDir = Path.Combine(nmRoot, "pkg-garden");
        Directory.CreateDirectory(Path.Combine(pkgDir, "client", "Metadata", "UI", "Mods", "garden"));
        File.WriteAllText(Path.Combine(pkgDir, "garden.dll"), "server-dll-fixture");
        File.WriteAllText(Path.Combine(pkgDir, "garden.Client.dll"), "client-dll-fixture");
        File.WriteAllText(Path.Combine(pkgDir, "client", "Metadata", "UI", "Mods", "garden", "Panel.ui"),
            "\r\n<DEFINITIONS>\r\nbegin Frame\r\n    id = garden_root;\r\nend\r\n");
        File.WriteAllText(Path.Combine(pkgDir, "client", "garden.datpatch.json"), """
        {
          "schemaVersion": 1,
          "modId": "garden",
          "tables": {
            "ClientStrings": {
              "append": [
                {
                  "key": "GardenTitle",
                  "fields": { "Id": "Mods/Garden/Title", "Text": "Garden" }
                }
              ]
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), """
        {
          "id": "garden",
          "name": "Garden",
          "version": "1.0.0",
          "kind": "feature",
          "compatibleClientVersions": ["0.5.2-beta"],
          "assembly": "garden.dll",
          "nativeClient": {
            "required": true,
            "sdkVersionRange": ">=1.0.0 <2.0.0",
            "supportedBuilds": ["3.29.3d", "3.29.3c"],
            "assembly": "garden.Client.dll",
            "payloadDir": "client",
            "overlays": ["Metadata/UI/Mods/garden/Panel.ui"],
            "datPatches": ["garden.datpatch.json"]
          }
        }
        """);

        LeceCacheBridge.Install(checkout);
        var audit = NativeModsClientStore.AuditPackage(pkgDir, checkout);
        check(NativeModsClientStore.RequiresNativeClient(pkgDir)
            && audit.Succeeded && audit.HasNativeClient && audit.DatPatches is { Count: 1 },
            "Valid dual-side mod passes .ui linting, namespace and required checks and LECE validation"
            + (audit.Succeeded ? "" : $" ({audit.FailureReason}; {string.Join("; ", audit.Validation.Errors.Select(e => $"{e.Code}:{e.Message}"))})"));

        string patch = Path.Combine(pkgDir, "client", "garden.datpatch.json");
        File.Move(patch, patch + ".bak");
        check(NativeModsClientStore.AuditPackage(pkgDir, checkout).Validation.Errors.Any(e => e.Code == "PAY007"),
            "The launcher rejects a missing declared patch before calling LECE");
        File.Move(patch + ".bak", patch);

        // Split staging excludes client payload from server directory
        string serverOnly = NativeModsClientStore.PrepareServerStaging(pkgDir, "garden");
        string serverTarget = Path.Combine(checkout, "Mods", "Binaries", "garden");
        try
        {
            check(File.Exists(Path.Combine(serverOnly, "garden.dll")) && !File.Exists(Path.Combine(serverOnly, "garden.Client.dll"))
                && !Directory.Exists(Path.Combine(serverOnly, "client")),
                "Split staging strips client assembly and payloadDir from server staging folder");

            // Simulate ModBridge.ps1 deploying the server half.
            Directory.CreateDirectory(serverTarget);
            foreach (string file in Directory.EnumerateFiles(serverOnly, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(serverTarget, Path.GetRelativePath(serverOnly, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            File.WriteAllText(Path.Combine(serverTarget, "README.md"), "keep-me");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(serverOnly)!, recursive: true);
        }

        var work = Path.Combine(nmRoot, "split-transaction");
        var captured = NativeModsClientStore.PrepareClientChanges(checkout, work, "garden", pkgDir, false);
        string shadow = Path.Combine(work, NativeModsClientStore.NativeStageFolder);
        check(captured.Ledger == "-" && !File.Exists(WaypointModInstaller.GetLedgerPath(checkout))
            && File.Exists(Path.Combine(shadow, "Client", "Mods", "garden", "garden.Client.dll"))
            && File.Exists(NativeModsClientStore.GetClientModStatePath(shadow))
            && WaypointModInstaller.ReadLedger(shadow).Mods.Single().Id == "garden",
            "Preparing a dual-side transaction stages the client, ledger and choices without touching the active install");

        // Simulate a conflict introduced between preflight and staging in the active checkout.
        LeceCacheBridge.Install(shadow);
        string installed = Directory.CreateDirectory(Path.Combine(WaypointModInstaller.GetServerBinariesRoot(shadow), "garden")).FullName;
        File.Copy(Path.Combine(serverTarget, "mod.json"), Path.Combine(installed, "mod.json"));
        string grove = Path.Combine(nmRoot, "pkg-grove");
        Directory.CreateDirectory(Path.Combine(grove, "client"));
        File.WriteAllText(Path.Combine(grove, "mod.json"), """
            {
              "id": "grove", "name": "Grove", "version": "1.0.0", "kind": "feature",
              "compatibleClientVersions": ["0.5.2-beta"],
              "nativeClient": { "payloadDir": "client", "datPatches": ["grove.datpatch.json"] }
            }
            """);
        File.WriteAllText(Path.Combine(grove, "client", "grove.datpatch.json"),
            File.ReadAllText(Path.Combine(pkgDir, "client", "garden.datpatch.json"))
                .Replace("garden", "grove", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(shadow, "validate-package.response"), """
            {"ok":false,"conflicts":[{"code":"CNF007","kind":"DatPatchEntry","modA":"grove","modB":"garden","resource":"GardenTitle","message":"Duplicate key"}]}
            """);
        check(NativeModsClientStore.AuditPackage(grove, checkout).Succeeded
            && NativeModsClientStore.AuditPackage(grove, shadow).Conflicts.Single().Code == "CNF007",
            "An earlier client install introduces a duplicate ClientStrings key after preflight");
        string requests = Path.Combine(shadow, "requests.jsonl");
        File.Delete(requests);
        bool blocked = false;
        try { NativeModsClientStore.PrepareClientChanges(shadow, Path.Combine(nmRoot, "second"), "grove", grove, false); }
        catch (InvalidDataException e) { blocked = e.Message == L.Text("This mod conflicts with another installed mod."); }
        using var validationRequest = System.Text.Json.JsonDocument.Parse(File.ReadLines(requests).Single());
        check(blocked && validationRequest.RootElement.GetProperty("enabledModIds").EnumerateArray().Single().GetString() == "garden"
            && WaypointModInstaller.ReadLedger(shadow).Mods.Single().Id == "garden"
            && !Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(shadow), "grove")),
            "A queued update rechecks installed patch files before staging a conflicting client half");

        // Custom Game_MODS_FOLDER disabled choice survives dual-side staging even when manifest defaults enabled:true.
        string customMods = Path.Combine(nmRoot, "custom-mods-folder");
        Directory.CreateDirectory(customMods);
        Directory.CreateDirectory(Path.Combine(customMods, "garden"));
        File.Copy(Path.Combine(serverTarget, "mod.json"), Path.Combine(customMods, "garden", "mod.json"));
        File.WriteAllText(Path.Combine(customMods, "mod-state.txt"), "garden off\n");
        string customWork = Path.Combine(nmRoot, "custom-choice-transaction");
        Directory.CreateDirectory(Path.Combine(customWork, "native"));
        _ = NativeModsClientStore.PrepareClientChanges(checkout, customWork, "garden", pkgDir, false, customMods);
        string customShadow = Path.Combine(customWork, NativeModsClientStore.NativeStageFolder);
        check(!NativeModsClientStore.ReadClientModStates(customShadow)["garden"]
            && Directory.GetFileSystemEntries(Path.Combine(customWork, "native")).Length == 0,
            "Custom mod folder disabled choices are preserved and a 'native' server folder stays separate from client staging");

        // Simulate interruption between removal of the client directory and the ledger refresh.
        string orphan = Path.Combine(nmRoot, "interrupted-uninstall");
        string ledger = WaypointModInstaller.GetLedgerPath(orphan);
        Directory.CreateDirectory(Path.GetDirectoryName(ledger)!);
        File.Copy(WaypointModInstaller.GetLedgerPath(shadow), ledger);
        string replacement = Path.Combine(nmRoot, "replacement");
        var stale = NativeModsClientStore.PrepareClientChanges(orphan, replacement, "garden", null, false);
        string stage = Directory.CreateDirectory(Path.Combine(replacement, "garden")).FullName;
        var origin = new ModOrigin(1, ModOrigins.ServerKey(orphan), "garden", "1.0.0", "Binaries", "folder", null, null);
        ModOrigins.Stage(Path.Combine(nmRoot, "profile"), orphan, Path.Combine(orphan, "Mods", "Binaries"), stage, origin, null, client: stale);
        check(!stale.Present && File.Exists(Path.Combine(replacement, ModOrigins.InstallPlan)) &&
            WaypointModInstaller.ReadLedger(Path.Combine(replacement, NativeModsClientStore.NativeStageFolder)).Mods.Count == 0 &&
            WaypointModInstaller.ReadLedger(orphan).Mods.Count == 1,
            "An interrupted uninstall leaves no occupied client directory and retires the stale ledger at reinstall");

        // Deploy client half while mod is disabled -> preserves Mods/Binaries/garden and mod-state.txt choice
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: false);
        var deployedOff = NativeModsClientStore.DeployClientHalf(pkgDir, checkout, enableOverride: null);
        string rowMapPath = Path.Combine(WaypointModInstaller.GetMergedCacheDirectory(checkout), "content-row-map.json");
        var choicesAfterDeploy = ModCatalog.ReadChoices(Path.Combine(checkout, "Mods", "Binaries"));
        check(deployedOff.Succeeded && File.Exists(Path.Combine(serverTarget, "README.md"))
            && choicesAfterDeploy.TryGetValue("garden", out bool stayedOff) && !stayedOff && !File.Exists(rowMapPath),
            "Deploying dual-side client half does not overwrite Mods/Binaries/<id>/ or clobber an existing disabled choice in mod-state.txt");

        // What LECE reads: "enabled" in the client half's own mod.json, and whether its files folder is there to mount.
        string clientHalf = Path.Combine(checkout, "Client", "Mods", "garden");
        bool ClientHalfOn()
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(clientHalf, "mod.json")));
            bool flag = !json.RootElement.TryGetProperty("enabled", out var e) || e.GetBoolean();
            bool mounted = Directory.Exists(Path.Combine(clientHalf, "files")), aside = Directory.Exists(Path.Combine(clientHalf, "files.off"));
            if (mounted == aside || flag != mounted) throw new InvalidDataException($"client half is half on: enabled={flag} files={mounted} files.off={aside}");
            return flag;
        }
        check(!ClientHalfOn(), "The client half of a mod that is off is deployed off");

        // Enable mod -> builds Client/Mods/.merged-cache/content-row-map.json
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: true);
        var deployed = NativeModsClientStore.DeployClientHalf(pkgDir, checkout, enableOverride: true);
        check(deployed.Succeeded && Directory.Exists(Path.Combine(checkout, "Client", "Mods", "garden"))
            && deployed.MergedCache is { Rebuilt: true, Digest.Length: > 0 } && File.Exists(rowMapPath),
            "Deploying dual-side client half writes Client/Mods/<id>/ and builds Client/Mods/.merged-cache/content-row-map.json");

        // Disabling the mod in mod-state.txt clears .merged-cache
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: false);
        var disabledCache = NativeModsClientStore.OnModEnabledChanged(checkout, "garden", enabled: false);
        check(disabledCache is { Removed: true } && !File.Exists(rowMapPath),
            "Disabling a datPatches mod clears Client/Mods/.merged-cache/");
        check(!ClientHalfOn(), "Turning a mod off turns its client half off");

        // Re-enabling rebuilds .merged-cache
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: true);
        var reenabledCache = NativeModsClientStore.OnModEnabledChanged(checkout, "garden", enabled: true);
        check(reenabledCache is { Rebuilt: true } && File.Exists(rowMapPath),
            "Re-enabling a datPatches mod rebuilds Client/Mods/.merged-cache/");
        check(ClientHalfOn(), "Turning it on again turns the client half on");

        // The server writes the same choice (/mod_disable), without Waypoint: the next launch follows it.
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: false);
        check(NativeModsClientStore.SyncClientHalves(checkout).Count == 0 && !ClientHalfOn()
            && !NativeModsClientStore.ReadClientModStates(checkout)["garden"], "A launch turns off the client half of a mod the server turned off");
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: true);
        check(NativeModsClientStore.SyncClientHalves(checkout).Count == 0 && ClientHalfOn()
            && NativeModsClientStore.ReadClientModStates(checkout)["garden"], "A launch turns it on again with the mod");

        // Launch rebuilds only a stale cache, so a cache that no longer matches the enabled mods must read as stale.
        check(NativeModsClientStore.IsMergedCacheCurrent(checkout), "A cache just built for the enabled mods is current");
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: false);
        check(!NativeModsClientStore.IsMergedCacheCurrent(checkout),
            "Turning a datPatches mod off without a rebuild leaves the cache stale, so the next launch rebuilds it");
        ModCatalog.WriteChoice(Path.Combine(checkout, "Mods", "Binaries"), "garden", enabled: true);
        File.WriteAllText(Path.Combine(checkout, "rebuild-cache.response"), "throw");
        var failed = NativeModsClientStore.RebuildMergedCacheForEnabledMods(checkout);
        check(failed is { Rebuilt: false, Removed: true, Diagnostic.Length: > 0 } && !File.Exists(rowMapPath)
            && !NativeModsClientStore.IsMergedCacheCurrent(checkout),
            "A failed LECE rebuild removes the old cache instead of leaving it for the client to load");
        File.Delete(Path.Combine(checkout, "rebuild-cache.response"));
        check(NativeModsClientStore.RebuildMergedCacheForEnabledMods(checkout) is { Rebuilt: true }
            && NativeModsClientStore.IsMergedCacheCurrent(checkout), "The runtime can rebuild after a failure");

        string emptyMods = Directory.CreateDirectory(Path.Combine(nmRoot, "empty-mods")).FullName;
        check(NativeModsClientStore.SyncClientHalves(checkout, emptyMods).Count == 0 && !ClientHalfOn()
            && NativeModsSdkCompatibility.CollectEnabledRequirements(checkout, modFolder: emptyMods).Count == 0
            && !NativeModsClientStore.IsMergedCacheCurrent(checkout, emptyMods),
            "An empty mod folder excludes a different folder's dual-side mod from the client, SDK and cache");

        // Custom Game_MODS_FOLDER disabled choice overrides default Mods/Binaries (garden on) across sync, cache rebuild and SDK checks.
        check(NativeModsClientStore.SyncClientHalves(checkout, customMods).Count == 0 && !ClientHalfOn()
            && NativeModsClientStore.RebuildMergedCacheForEnabledMods(checkout, modFolder: customMods) is { Removed: true }
            && NativeModsClientStore.IsMergedCacheCurrent(checkout, customMods)
            && NativeModsSdkCompatibility.CollectEnabledRequirements(checkout, modFolder: customMods).Count == 0,
            "Custom mod folder disabled choice survives SyncClientHalves, .merged-cache rebuild and SDK requirement collection even when default Mods/Binaries enables the mod");
        check(!NativeModsClientStore.IsMergedCacheCurrent(checkout),
            "Before launch restores parked files, the returning folder's patch cache already reads as stale");
        check(NativeModsClientStore.SyncClientHalves(checkout).Count == 0 && ClientHalfOn()
            && NativeModsClientStore.RebuildMergedCacheForEnabledMods(checkout) is { Rebuilt: true },
            "Default mod folder re-enables the client half and rebuilds .merged-cache when selected again");

        // ModCatalog reads nativeClient metadata and RestartToApply
        var snap = new RuntimeSnapshot(checkout, "test", "", "", "", "", [], [], [],
            ModEnvironment: new(true, Path.Combine(checkout, "Mods", "Binaries"), true));
        var binEntry = ModCatalog.Read(snap).Single(m => m.Id == "garden");
        check(binEntry.HasNativeClient && binEntry.NativeClient!.Required && binEntry.ClientPayloadInstalled && binEntry.RestartToApply,
            "ModCatalog surfaces nativeClient metadata, ClientPayloadInstalled, and RestartToApply");

        // UninstallMod archives the payload before Waypoint updates the ledger and cache.
        Directory.Move(clientHalf, Path.Combine(nmRoot, "archived-garden"));
        var uninstalledCache = NativeModsClientStore.OnModUninstalled(checkout, "garden");
        check(uninstalledCache is { Removed: true } && !File.Exists(rowMapPath) && WaypointModInstaller.ReadLedger(checkout).Mods.Count == 0,
            "Uninstalling dual-side mod clears ledger entry and removes .merged-cache");

        File.WriteAllText(Path.Combine(clientDir, "Content.ggpk"), "ggpk-fixture");
        var ggpkDeploy = NativeModsClientStore.DeployClientHalf(pkgDir, checkout, enableOverride: true);
        check(ggpkDeploy.Succeeded && ggpkDeploy.MergedCache is { Rebuilt: true, Diagnostic: null },
            "A standalone Content.ggpk client is delegated to LECE without a Steam-only warning");

        // An update whose mod.json dropped nativeClient retires the earlier client half instead of leaving it to load.
        check(NativeModsClientStore.HasClientHalf(checkout, "garden") && !NativeModsClientStore.HasClientHalf(checkout, "..")
            && !NativeModsClientStore.HasClientHalf(checkout, "never-installed"),
            "HasClientHalf sees an installed client half and nothing for an unknown or invalid id");
        NativeModsClientStore.RetireClientHalf(checkout, "garden");
        string replacedRoot = Path.Combine(checkout, "Mods", ".replaced");
        check(!Directory.Exists(Path.Combine(checkout, "Client", "Mods", "garden"))
            && WaypointModInstaller.ReadLedger(checkout).Mods.Count == 0
            && !NativeModsClientStore.ReadClientModStates(checkout).ContainsKey("garden")
            && Directory.Exists(replacedRoot)
            && Directory.EnumerateDirectories(replacedRoot).Any(d => Directory.Exists(Path.Combine(d, "Client", "garden"))),
            "Retiring a client half moves Client/Mods/<id> to Mods/.replaced and drops its ledger record and client state");

        // Linked Client/ folder guard: DeployClientHalf must refuse without touching the link target.
        string linkedCheckout = Path.Combine(nmRoot, "linked-checkout");
        string sharedClientTarget = Path.Combine(nmRoot, "shared-client");
        string linkedClient = Path.Combine(linkedCheckout, "Client");
        Directory.CreateDirectory(linkedCheckout);
        Directory.CreateDirectory(sharedClientTarget);
        SetupChecks.Link(linkedClient, sharedClientTarget);
        try
        {
            var linkedDeploy = NativeModsClientStore.DeployClientHalf(pkgDir, linkedCheckout, enableOverride: true);
            check(!linkedDeploy.Succeeded && !Directory.Exists(Path.Combine(sharedClientTarget, "Mods")),
                "Deploying a client half into a linked Client folder is refused without mutating the link target");
        }
        finally
        {
            if (OperatingSystem.IsWindows()) Directory.Delete(linkedClient);
            else File.Delete(linkedClient);
        }

        // 5b. LECE 1.7.0 UiLayoutLinter 3.29.3d scanner properties (draw_mode / normal_image) + spritePatches .merged-cache
        RunLece170UiAndSpriteChecks(nmRoot, check);

        // 6. LECE SDK SemVer range evaluation, release selection, and automatic LECE update pipeline
        await RunSdkAutoUpdateChecksAsync(nmRoot, check);

        // 7. Source-installed dual-side mod client build, offline SDK feed packing, and deployment
        await RunSourceClientBuildChecksAsync(nmRoot, check);
    }

    private static async Task RunSourceClientBuildChecksAsync(string nmRoot, Action<bool, string> check)
    {
        string root = Path.Combine(nmRoot, "source-build-checkout");
        string clientDir = Path.Combine(root, "Client");
        string hostDir = Path.Combine(clientDir, "nativemods-host");
        Directory.CreateDirectory(hostDir);

        // Create a dual-side source mod under Mods/Source/loottools/ with Client/LootTools.Client.csproj and client-assets/.
        string srcMod = Path.Combine(root, "Mods", "Source", "loottools");
        Directory.CreateDirectory(Path.Combine(srcMod, "Client"));
        Directory.CreateDirectory(Path.Combine(srcMod, "client-assets", "Metadata", "UI", "Mods", "LootTools"));
        File.WriteAllText(Path.Combine(srcMod, "Client", "LootTools.Client.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(srcMod, "client-assets", "Metadata", "UI", "Mods", "LootTools", "Panel.ui"),
            "\r\n<DEFINITIONS>\r\nbegin Frame\r\n    id = loottools_root;\r\nend\r\n");
        const string optionalManifest = """
        {
          "id": "loottools",
          "name": "Loot Tools",
          "version": "1.0.0",
          "kind": "feature",
          "compatibleClientVersions": ["0.7.1-beta"],
          "nativeClient": {
            "required": false,
            "sdkVersionRange": ">=1.2.3 <2.0.0",
            "supportedBuilds": ["3.29.3d", "3.29.3c"],
            "assembly": "loottools.Client.dll",
            "payloadDir": "client-assets",
            "overlays": ["Metadata/UI/Mods/LootTools/Panel.ui"]
          }
        }
        """;
        File.WriteAllText(Path.Combine(srcMod, "mod.json"), optionalManifest);

        // Without LECE SDK installed on disk: optional mod skips cleanly, required mod fails clearly.
        using (var skipped = await NativeModsSourceBuilder.StageBuiltSourceClientAsync(root, "loottools"))
            check(skipped.Status == ClientBuildStatus.Skipped, "Optional dual-side source mod skips client build when LECE SDK is not installed");

        File.WriteAllText(Path.Combine(srcMod, "mod.json"), optionalManifest.Replace("\"required\": false", "\"required\": true"));
        using (var requiredFail = await NativeModsSourceBuilder.StageBuiltSourceClientAsync(root, "loottools"))
            check(requiredFail.Status == ClientBuildStatus.Failed, "Required dual-side source mod fails client build when LECE SDK is not installed");
        File.WriteAllText(Path.Combine(srcMod, "mod.json"), optionalManifest);

        // Install synthetic SDK DLL + .extender-state.json (v1.3.0)
        File.WriteAllText(Path.Combine(hostDir, NativeModsSourceBuilder.SdkAssemblyFileName), "synthetic-sdk-dll");
        File.WriteAllText(Path.Combine(hostDir, NativeModsSourceBuilder.SdkXmlDocFileName), "<doc />");
        Directory.CreateDirectory(Path.Combine(clientDir, "Mods"));
        File.WriteAllText(Path.Combine(clientDir, "Mods", WaypointExtenderManager.StateFileName),
            """{"extenderVersion":"1.3.0","mode":"ProxyVersionDll","installedUtc":"2026-11-29T00:00:00Z","nativeShimSha256":"00","managedHostFileCount":4}""");

        // Verify offline SDK feed packing
        string testFeed = Path.Combine(nmRoot, "sdk-feed-check");
        string nupkg = NativeModsSourceBuilder.CreateSdkFeedPackage(
            NativeModsSourceBuilder.GetSdkAssemblyPath(root),
            NativeModsSourceBuilder.ResolveInstalledSdkVersion(root),
            testFeed);
        using (var zip = ZipFile.OpenRead(nupkg))
        {
            check(Path.GetFileName(nupkg) == "LocalExile.Client.Sdk.1.3.0.nupkg"
                && zip.GetEntry("LocalExile.Client.Sdk.nuspec") is not null
                && zip.GetEntry("lib/net10.0/LocalExile.Client.Sdk.dll") is not null
                && zip.GetEntry("lib/net10.0/LocalExile.Client.Sdk.xml") is not null,
                "CreateSdkFeedPackage packs installed LocalExile.Client.Sdk.dll into a valid local .nupkg feed");
        }

        // Stub dotnet runner verifies MSBuild args and emits loottools.Client.dll into ModClientOutput.
        IReadOnlyList<string>? capturedArgs = null;
        using var staged = await NativeModsSourceBuilder.StageBuiltSourceClientAsync(root, "loottools", runDotnet: (_, args, _) =>
        {
            capturedArgs = args;
            string? outArg = args.FirstOrDefault(a => a.StartsWith("-p:ModClientOutput=", StringComparison.Ordinal));
            string outDir = outArg!["-p:ModClientOutput=".Length..];
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "loottools.Client.dll"), "compiled-client-dll");
            return Task.FromResult((0, "Build succeeded."));
        });

        check(staged.Status == ClientBuildStatus.Staged
            && staged.StagedPackageDir is not null
            && capturedArgs is not null
            && capturedArgs.Any(a => a.StartsWith("-p:ClientSdkFeed=", StringComparison.Ordinal))
            && capturedArgs.Any(a => a.StartsWith("-p:RestoreAdditionalProjectSources=", StringComparison.Ordinal))
            && capturedArgs.Contains("-p:NoWarn=NU1603")
            && File.Exists(Path.Combine(staged.StagedPackageDir!, "loottools.Client.dll"))
            && File.Exists(Path.Combine(staged.StagedPackageDir!, "client-assets", "Metadata", "UI", "Mods", "LootTools", "Panel.ui")),
            "StageBuiltSourceClientAsync compiles Client/*.csproj via local SDK feed and stages assembly + payloadDir");

        // Deploy staged client half into Client/Mods/loottools/ and verify ledger + IsClientHalfInstalled + FindMissingClientHalves
        string binDir = Path.Combine(root, "Mods", "Binaries", "loottools");
        Directory.CreateDirectory(binDir);
        File.Copy(Path.Combine(srcMod, "mod.json"), Path.Combine(binDir, "mod.json"));
        File.WriteAllText(Path.Combine(binDir, "loottools.dll"), "server-dll");
        check(NativeModsClientStore.FindMissingClientHalves(root).SequenceEqual(["Loot Tools"]),
            "FindMissingClientHalves detects enabled dual-side mod before client half is deployed");

        var deploy = NativeModsClientStore.DeployClientHalf(staged.StagedPackageDir!, root);
        var summary = NativeModsClientStore.ReadNativeClientSummary(binDir);
        check(deploy.Succeeded
            && NativeModsClientStore.IsClientHalfInstalled(root, "loottools", summary)
            && File.Exists(Path.Combine(clientDir, "Mods", "loottools", "loottools.Client.dll"))
            && File.Exists(Path.Combine(clientDir, "Mods", "loottools", "files", "metadata", "ui", "mods", "loottools", "panel.ui"))
            && WaypointModInstaller.ReadLedger(root).Mods.Any(m => m.Id == "loottools")
            && NativeModsClientStore.FindMissingClientHalves(root).Count == 0,
            "Deploying source-built client half populates Client/Mods/<id>/, overlays, ledger, and clears missing-client detection");

        // Mod without payloadDir where default "client" collides with C# "Client/" project folder must NOT stage .csproj/.cs as payload.
        string asmOnlySrc = Path.Combine(root, "Mods", "Source", "asmonly");
        Directory.CreateDirectory(Path.Combine(asmOnlySrc, "Client"));
        File.WriteAllText(Path.Combine(asmOnlySrc, "Client", "AsmOnly.Client.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(asmOnlySrc, "Client", "Mod.cs"), "// source");
        File.WriteAllText(Path.Combine(asmOnlySrc, "mod.json"), """
        {
          "id": "asmonly",
          "name": "Assembly Only",
          "version": "1.0.0",
          "kind": "feature",
          "compatibleClientVersions": ["0.7.1-beta"],
          "nativeClient": {
            "required": false,
            "sdkVersionRange": ">=1.2.3 <2.0.0",
            "assembly": "asmonly.Client.dll"
          }
        }
        """);
        using var asmOnlyStaged = await NativeModsSourceBuilder.StageBuiltSourceClientAsync(root, "asmonly", runDotnet: (_, args, _) =>
        {
            string outDir = args.First(a => a.StartsWith("-p:ModClientOutput=", StringComparison.Ordinal))["-p:ModClientOutput=".Length..];
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "asmonly.Client.dll"), "compiled-asmonly-dll");
            return Task.FromResult((0, "Build succeeded."));
        });
        var asmAudit = NativeModsClientStore.AuditPackage(asmOnlyStaged.StagedPackageDir!, root);
        check(asmOnlyStaged.Status == ClientBuildStatus.Staged
            && !Directory.Exists(Path.Combine(asmOnlyStaged.StagedPackageDir!, "client"))
            && asmAudit.Succeeded,
            "Default payloadDir 'client' does not copy C# Client/ project files as raw client payload");

        // Compiler failure returns Failed with captured BuildOutput.
        using var failedBuild = await NativeModsSourceBuilder.StageBuiltSourceClientAsync(root, "loottools", runDotnet: (_, _, _) =>
            Task.FromResult((1, "error CS1002: ; expected")));
        check(failedBuild.Status == ClientBuildStatus.Failed
            && failedBuild.BuildOutput is not null
            && failedBuild.BuildOutput.Contains("CS1002", StringComparison.Ordinal),
            "Failed client dotnet build surfaces Failed status and preserves compiler output");
    }

    private static async Task RunSdkAutoUpdateChecksAsync(string nmRoot, Action<bool, string> check)
    {
        // SemVerRange parsing: compound ranges, caret, tilde, wildcard, whitespace after operator, OR clauses
        check(SemVerRange.TryParse(">=1.3.0 <2.0.0", out var r13) && r13 is not null
            && !r13.IsSatisfiedBy(SemVer.Parse("1.2.4"))
            && r13.IsSatisfiedBy(SemVer.Parse("1.3.0"))
            && !r13.IsSatisfiedBy(SemVer.Parse("2.0.0")),
            "SemVerRange evaluates >=1.3.0 <2.0.0 accurately across 1.2.4, 1.3.0, and 2.0.0");
        check(SemVerRange.TryParse(">= 1.3.0 < 2.0.0", out var rSpaced) && rSpaced is not null
            && rSpaced.IsSatisfiedBy(SemVer.Parse("1.3.0")) && !rSpaced.IsSatisfiedBy(SemVer.Parse("1.2.4")),
            "SemVerRange accepts whitespace between comparator operator and version");
        check(SemVerRange.TryParse("^1.3.0", out var rCaret) && rCaret is not null
            && rCaret.IsSatisfiedBy(SemVer.Parse("1.9.0")) && !rCaret.IsSatisfiedBy(SemVer.Parse("1.2.4")) && !rCaret.IsSatisfiedBy(SemVer.Parse("2.0.0")),
            "SemVerRange evaluates caret (^1.3.0) ranges");
        check(SemVerRange.TryParse("*", out var rAny) && rAny is not null && rAny.IsSatisfiedBy(SemVer.Parse("1.2.4")),
            "SemVerRange evaluates wildcard (*) ranges");
        check(SemVerRange.TryParse(">=1.2.0 <1.2.4 || >=1.3.0 <2.0.0", out var rOr) && rOr is not null
            && !rOr.IsSatisfiedBy(SemVer.Parse("1.2.4")) && rOr.IsSatisfiedBy(SemVer.Parse("1.3.0")),
            "SemVerRange evaluates || compound OR ranges");
        check(!SemVerRange.TryParse("not-a-range", out _),
            "SemVerRange rejects malformed range strings");

        // ParseReleases & SelectLatestCompatible: ignores drafts & prereleases, selects highest matching release
        const string releasesJson = """
        [
          {
            "tag_name": "1.4.0-rc.1",
            "prerelease": true,
            "draft": false,
            "html_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.4.0-rc.1",
            "assets": [{ "name": "LECE-win-x64-v1.4.0-rc.1.zip", "browser_download_url": "https://example.invalid/1.4.0-rc.1.zip", "size": 1000 }]
          },
          {
            "tag_name": "1.5.0",
            "prerelease": false,
            "draft": true,
            "html_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.5.0",
            "assets": [{ "name": "LECE-win-x64-v1.5.0.zip", "browser_download_url": "https://example.invalid/1.5.0.zip", "size": 1000 }]
          },
          {
            "tag_name": "1.3.0",
            "prerelease": false,
            "draft": false,
            "html_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.3.0",
            "assets": [{ "name": "LECE-win-x64-v1.3.0.zip", "browser_download_url": "https://example.invalid/1.3.0.zip", "size": 1000 }]
          },
          {
            "tag_name": "1.2.4",
            "prerelease": false,
            "draft": false,
            "html_url": "https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.2.4",
            "assets": [{ "name": "LECE-win-x64-v1.2.4.zip", "browser_download_url": "https://example.invalid/1.2.4.zip", "size": 1000 }]
          }
        ]
        """;
        var parsedReleases = NativeModsReleases.ParseReleases(releasesJson);
        check(parsedReleases.Count == 4 && parsedReleases[0].IsPrerelease && parsedReleases[1].IsDraft && !parsedReleases[2].IsPrerelease,
            "NativeModsReleases.ParseReleases parses GitHub /releases JSON including prerelease and draft flags");
        var picked130 = NativeModsReleases.SelectLatestCompatible(parsedReleases, [SemVerRange.Parse(">=1.3.0 <2.0.0")]);
        check(picked130 is { Version: "1.3.0" },
            "SelectLatestCompatible skips draft 1.5.0 and prerelease 1.4.0-rc.1 and picks 1.3.0");

        // Build synthetic 1.2.4 and 1.3.0 LECE bundles
        string MakeBundleDir(string version, string marker)
        {
            string dir = Path.Combine(nmRoot, "lece-dist-" + version);
            Directory.CreateDirectory(Path.Combine(dir, "addresses"));
            File.WriteAllText(Path.Combine(dir, "LocalExile.ClientHost.dll"), "shim-" + marker);
            File.WriteAllText(Path.Combine(dir, "version.dll"), "proxy-" + marker);
            File.WriteAllText(Path.Combine(dir, "hostfxr.dll"), "hostfxr-" + marker);
            File.WriteAllText(Path.Combine(dir, "coreclr.dll"), "coreclr-" + marker);
            File.WriteAllText(Path.Combine(dir, "LocalExile.Client.Host.dll"), "host-" + marker);
            File.WriteAllText(Path.Combine(dir, "LocalExile.Client.Host.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "addresses", "3.29.3d.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "version.txt"), version);
            return dir;
        }

        string dist124 = MakeBundleDir("1.2.4", "1.2.4");
        string dist130 = MakeBundleDir("1.3.0", "1.3.0");

        string sdkCheckout = Path.Combine(nmRoot, "sdk-checkout");
        string sdkClientDir = Path.Combine(sdkCheckout, "Client");
        Directory.CreateDirectory(sdkClientDir);
        File.WriteAllBytes(Path.Combine(sdkClientDir, "Game.exe"), BuildSyntheticPe32Plus());
        File.WriteAllBytes(Path.Combine(sdkClientDir, "Game.patched.exe"), BuildSyntheticPe32Plus());

        var prevOverride = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        using var dummyHttp = new System.Net.Http.HttpClient();
        var syntheticPatcher = new ClientPatcherBridge(allowSynthetic: true);
        try
        {
            // Install initial LECE 1.2.4 in Proxy mode
            var staged124 = NativeModsReleases.StageLocalDirectory(dist124);
            var initInstall = await NativeModsExtender.InstallAsync(sdkCheckout, staged124, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, syntheticPatcher);
            check(initInstall.Succeeded && WaypointExtenderManager.ReadState(sdkCheckout)?.ExtenderVersion == "1.2.4",
                "Initial LECE 1.2.4 installs and records version 1.2.4 in .extender-state.json");

            // Add an enabled mod satisfied by 1.2.4 (>=1.0.0 <2.0.0) and a DISABLED mod requiring >=2.0.0 (disabled mods must not trigger update)
            string oldModDir = Path.Combine(sdkClientDir, "Mods", "compat-mod");
            Directory.CreateDirectory(oldModDir);
            File.WriteAllText(Path.Combine(oldModDir, "mod.json"), """
            { "id": "compat-mod", "name": "Compat Mod", "version": "1.0.0", "enabled": true,
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <2.0.0" } }
            """);
            string disabledModDir = Path.Combine(sdkClientDir, "Mods", "future-off-mod");
            Directory.CreateDirectory(disabledModDir);
            File.WriteAllText(Path.Combine(disabledModDir, "mod.json"), """
            { "id": "future-off-mod", "name": "Future Off Mod", "version": "1.0.0", "enabled": false,
              "nativeClient": { "required": true, "sdkVersionRange": ">=2.0.0 <3.0.0" } }
            """);

            // No-op when installed 1.2.4 already satisfies all enabled mods (must NOT call listReleases)
            int listCalls = 0;
            var noop = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                patcher: syntheticPatcher,
                listReleases: _ => { listCalls++; return Task.FromResult(parsedReleases); });
            check(noop.Outcome == SdkEnsureOutcome.AlreadySatisfied && listCalls == 0,
                "EnsureCompatibleExtenderAsync is a no-op with zero network calls when installed LECE already satisfies all enabled mods");

            // Offline error handling when incoming mod requires >=1.3.0 <2.0.0
            var incoming130 = new ModSdkRequirement("new-mod", "New Mod", ">=1.3.0 <2.0.0", Required: true);
            var offline = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: incoming130,
                patcher: syntheticPatcher,
                listReleases: _ => throw new System.Net.Http.HttpRequestException("offline"));
            check(offline.Outcome == SdkEnsureOutcome.OfflineOrDownloadFailed
                && offline.Message is { Length: > 0 }
                && WaypointExtenderManager.ReadState(sdkCheckout)?.ExtenderVersion == "1.2.4",
                "Offline failure returns OfflineOrDownloadFailed gracefully and leaves LECE 1.2.4 intact");

            // Multi-mod conflict detection: compat-mod narrowed to >=1.2.0 <1.3.0 vs incoming >=1.3.0 <2.0.0
            File.WriteAllText(Path.Combine(oldModDir, "mod.json"), """
            { "id": "compat-mod", "name": "Compat Mod", "version": "1.0.0", "enabled": true,
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.2.0 <1.3.0" } }
            """);
            var conflict = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: incoming130,
                patcher: syntheticPatcher,
                listReleases: _ => Task.FromResult(parsedReleases));
            check(conflict.Outcome == SdkEnsureOutcome.NoCompatibleRelease
                && conflict.Message!.Contains("Compat Mod", StringComparison.Ordinal)
                && conflict.Message.Contains("New Mod", StringComparison.Ordinal)
                && WaypointExtenderManager.ReadState(sdkCheckout)?.ExtenderVersion == "1.2.4",
                "Incompatible multi-mod SDK ranges report a clear conflict naming both mods without mutating LECE");

            // Multi-mod range intersection: compat-mod (>=1.0.0 <1.4.0) + incoming (>=1.3.0 <2.0.0) with 1.4.0 also published -> picks 1.3.0 (not 1.4.0)
            File.WriteAllText(Path.Combine(oldModDir, "mod.json"), """
            { "id": "compat-mod", "name": "Compat Mod", "version": "1.0.0", "enabled": true,
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <1.4.0" } }
            """);
            var releasesWith140 = parsedReleases.Concat([
                new NativeModsReleaseInfo("1.4.0", "1.4.0", "https://example.invalid/1.4.0", "LECE-win-x64-v1.4.0.zip", "https://example.invalid/1.4.0.zip", null, null, 1000)
            ]).ToArray();
            string? downloadedVersion = null;
            var updated = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: incoming130,
                patcher: syntheticPatcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>(releasesWith140),
                downloadAndStage: (rel, _, _) =>
                {
                    downloadedVersion = rel.Version;
                    return Task.FromResult(NativeModsReleases.StageLocalDirectory(dist130, rel.Version));
                });
            check(updated.Outcome == SdkEnsureOutcome.Updated
                && downloadedVersion == "1.3.0"
                && updated.PreviousVersion == "1.2.4"
                && updated.InstalledVersion == "1.3.0"
                && WaypointExtenderManager.ReadState(sdkCheckout)?.ExtenderVersion == "1.3.0"
                && File.ReadAllText(WaypointExtenderManager.GetNativeShimPath(sdkCheckout)) == "shim-1.3.0"
                && NativeModsSdkCompatibility.IsInstalledVersionSatisfied(sdkCheckout, ">=1.3.0 <2.0.0"),
                "EnsureCompatibleExtenderAsync auto-updates LECE 1.2.4 -> 1.3.0 honoring multi-mod intersection and persists .extender-state.json");

            // Now that 1.3.0 is installed, calling again with incoming >=1.3.0 <2.0.0 is an instant no-op
            int callsAfter = 0;
            var afterUpdate = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: incoming130,
                patcher: syntheticPatcher,
                listReleases: _ => { callsAfter++; return Task.FromResult(parsedReleases); });
            check(afterUpdate.Outcome == SdkEnsureOutcome.AlreadySatisfied && callsAfter == 0,
                "After auto-update to 1.3.0, re-checking >=1.3.0 <2.0.0 succeeds immediately with zero network calls");

            // Never silently downgrade installed 1.3.0 when a mod only supports <1.3.0
            var oldOnly = new ModSdkRequirement("legacy-mod", "Legacy Mod", ">=1.2.0 <1.3.0", Required: true);
            var noDowngrade = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: oldOnly,
                patcher: syntheticPatcher,
                listReleases: _ => Task.FromResult(parsedReleases));
            check(noDowngrade.Outcome == SdkEnsureOutcome.NoCompatibleRelease
                && WaypointExtenderManager.ReadState(sdkCheckout)?.ExtenderVersion == "1.3.0",
                "EnsureCompatibleExtenderAsync refuses to silently downgrade installed LECE 1.3.0 to 1.2.4");

            // Unreleased SDK requirement reports NoCompatibleRelease with latest published version
            var futureMod = new ModSdkRequirement("future-mod", "Future Mod", ">=2.0.0 <3.0.0", Required: true);
            var unreleased = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(
                sdkCheckout, ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, dummyHttp,
                incomingMod: futureMod,
                patcher: syntheticPatcher,
                listReleases: _ => Task.FromResult(parsedReleases));
            check(unreleased.Outcome == SdkEnsureOutcome.NoCompatibleRelease
                && unreleased.Message!.Contains("1.3.0", StringComparison.Ordinal),
                "Unreleased SDK range reports NoCompatibleRelease mentioning latest published version");
        }
        finally
        {
            ClientLocator.BuildOverride = prevOverride;
        }
    }

    private static byte[] BuildSyntheticPe32Plus()
    {
        // Minimal valid PE32+ executable with 1 section (.rdata) and 1 import descriptor (KERNEL32.dll)
        // matching LocalExile.Client.Patcher's synthetic test fixture layout.
        const int fileAlign = 0x200;
        const int sectAlign = 0x1000;
        byte[] buf = new byte[0x400];

        // DOS header
        buf[0] = (byte)'M';
        buf[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x3C, 4), 0x80);

        // PE signature + COFF header at 0x80
        buf[0x80] = (byte)'P';
        buf[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x84, 2), 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x86, 2), 1);      // NumberOfSections
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x94, 2), 0xF0);   // SizeOfOptionalHeader
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x96, 2), 0x0022); // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE

        // Optional header PE32+ at 0x98
        int opt = 0x98;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(opt, 2), 0x20B);          // PE32+
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(opt + 0x18, 8), 0x140000000UL);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 0x20, 4), sectAlign);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 0x24, 4), fileAlign);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 0x38, 4), 0x2000);  // SizeOfImage
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 0x3C, 4), 0x200);   // SizeOfHeaders
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(opt + 0x6C, 4), 16);      // NumberOfRvaAndSizes

        // DataDirectory[1] = Import Table at RVA 0x1000, size 40 (1 descriptor + null terminator)
        int dd = opt + 0x70;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(dd + 8, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(dd + 12, 4), 40);

        // Section header #0 (.rdata) at 0x98 + 0xF0 = 0x188
        int sh = opt + 0xF0;
        Encoding.ASCII.GetBytes(".rdata").CopyTo(buf, sh);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sh + 8, 4), 0x200);       // VirtualSize
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sh + 12, 4), 0x1000);     // VirtualAddress
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sh + 16, 4), 0x200);      // SizeOfRawData
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sh + 20, 4), 0x200);      // PointerToRawData
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(sh + 36, 4), 0x40000040); // INITIALIZED_DATA | MEM_READ

        // Section raw data at 0x200 (RVA 0x1000): 1 Import Descriptor + null terminator + name + thunk
        int raw = 0x200;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(raw + 0, 4), 0x1060);     // OriginalFirstThunk
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(raw + 12, 4), 0x1040);    // Name ("KERNEL32.dll")
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(raw + 16, 4), 0x1070);    // FirstThunk
        Encoding.ASCII.GetBytes("KERNEL32.dll\0").CopyTo(buf, raw + 0x40);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(raw + 0x60, 8), 0x1080);  // Hint/Name RVA
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(raw + 0x70, 8), 0x1080);
        Encoding.ASCII.GetBytes("ExitProcess\0").CopyTo(buf, raw + 0x82);

        return buf;
    }

    static void RunLece170UiAndSpriteChecks(string nmRoot, Action<bool, string> check)
    {
        // Valid PoE 3.29.3d Button properties (draw_mode, normal_image, hover_image, pressed_image) pass UI013
        const string validButtonUi = "// test\r\n<DEFINITIONS>\r\nbegin Frame\r\n  id = root;\r\n  size = 100, 50;\r\n  begin Button\r\n    id = ok;\r\n    location = 0, 0;\r\n    size = 100, 50;\r\n    draw_mode = DrawModeStretched;\r\n    normal_image = \"Art/2DArt/UIImages/Common/ButtonCloseNormal\";\r\n    hover_image = \"Art/2DArt/UIImages/Common/ButtonCloseHover\";\r\n    pressed_image = \"Art/2DArt/UIImages/Common/ButtonCloseDown\";\r\n  end\r\nend\r\n";
        var validDiags = UiLayoutLinter.Lint(validButtonUi, "Metadata/UI/Mods/test/Button.ui");
        check(!validDiags.Any(d => d.Severity == DiagnosticSeverity.Error),
            "LECE 1.7.0 UiLayoutLinter accepts PoE 3.29.3d Button draw_mode and normal_image properties");

        // Unknown 3.29.3d properties (such as border_colour) still fail with UI013
        const string badPropUi = "// test\r\n<DEFINITIONS>\r\nbegin Frame\r\n  id = root;\r\n  border_colour = rgb(255, 0, 0);\r\nend\r\n";
        var badDiags = UiLayoutLinter.Lint(badPropUi, "Metadata/UI/Mods/test/Bad.ui");
        check(badDiags.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI013"),
            "LECE 1.7.0 UiLayoutLinter still rejects unknown stock properties (border_colour) with UI013");

        // A sprite-only mod must also request a runtime rebuild.
        string spriteRoot = Path.Combine(nmRoot, "sprite-checkout");
        LeceCacheBridge.Install(spriteRoot);

        string spritePkg = Path.Combine(nmRoot, "sprite-pkg");
        string spriteAssets = Path.Combine(spritePkg, "client-assets");
        Directory.CreateDirectory(Path.Combine(spriteAssets, "Art", "Textures", "Interface", "2D", "2DArt", "UIImages", "Mods", "SpriteMod"));
        Directory.CreateDirectory(Path.Combine(spriteAssets, "Metadata", "UI", "Mods", "SpriteMod"));
        File.WriteAllBytes(Path.Combine(spritePkg, "spritemod.dll"), [0x4D, 0x5A, 0x90, 0x00]);
        File.WriteAllBytes(Path.Combine(spritePkg, "spritemod.Client.dll"), [0x4D, 0x5A, 0x90, 0x00]);
        File.WriteAllBytes(Path.Combine(spriteAssets, "Art", "Textures", "Interface", "2D", "2DArt", "UIImages", "Mods", "SpriteMod", "Icon.dds"), [0x44, 0x44, 0x53, 0x20]);
        File.WriteAllBytes(Path.Combine(spriteAssets, "Metadata", "UI", "Mods", "SpriteMod", "Panel.ui"),
            Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(validButtonUi)).ToArray());
        File.WriteAllText(Path.Combine(spritePkg, "mod.json"), """
        {
          "id": "spritemod",
          "name": "Sprite Mod",
          "version": "1.0.0",
          "compatibleClientVersions": ["0.8.0-beta"],
          "nativeClient": {
            "required": false,
            "sdkVersionRange": ">=1.7.0 <2.0.0",
            "assembly": "spritemod.Client.dll",
            "payloadDir": "client-assets",
            "overlays": ["Metadata/UI/Mods/SpriteMod/Panel.ui"],
            "spritePatches": [
              {
                "name": "Art/2DArt/UIImages/InGame/SpriteModIcon",
                "texture": "Art/Textures/Interface/2D/2DArt/UIImages/Mods/SpriteMod/Icon.dds",
                "x1": 1, "y1": 1, "x2": 64, "y2": 64
              }
            ]
          }
        }
        """);

        var audit = NativeModsClientStore.AuditPackage(spritePkg, spriteRoot);
        check(audit.Succeeded,
            "SpritePatches dual-side mod with Button draw_mode/normal_image passes Waypoint audit"
            + (audit.Succeeded ? "" : $" ({audit.FailureReason}; {string.Join("; ", audit.Validation.Errors.Select(e => $"{e.Code}:{e.Message}"))})"));

        string spriteServer = Directory.CreateDirectory(Path.Combine(spriteRoot, "Mods", "Binaries", "spritemod")).FullName;
        File.Copy(Path.Combine(spritePkg, "mod.json"), Path.Combine(spriteServer, "mod.json"));
        ModCatalog.WriteChoice(Path.Combine(spriteRoot, "Mods", "Binaries"), "spritemod", enabled: true);
        var deployed = NativeModsClientStore.DeployClientHalf(spritePkg, spriteRoot, enableOverride: true);
        string cache = WaypointModInstaller.GetMergedCacheDirectory(spriteRoot);
        check(deployed.Succeeded && deployed.MergedCache is { Rebuilt: true, Digest.Length: > 0 }
            && NativeModsClientStore.IsMergedCacheCurrent(spriteRoot), "LECE builds the cache for a sprite-only mod");

        ModCatalog.WriteChoice(Path.Combine(spriteRoot, "Mods", "Binaries"), "spritemod", enabled: false);
        var off = NativeModsClientStore.OnModEnabledChanged(spriteRoot, "spritemod", enabled: false);
        check(off is { Removed: true } && !Directory.Exists(cache) && NativeModsClientStore.IsMergedCacheCurrent(spriteRoot),
            "Disabling a spritePatches mod removes .merged-cache");

        ModCatalog.WriteChoice(Path.Combine(spriteRoot, "Mods", "Binaries"), "spritemod", enabled: true);
        var on = NativeModsClientStore.OnModEnabledChanged(spriteRoot, "spritemod", enabled: true);
        check(on is { Rebuilt: true } && Directory.Exists(cache) && NativeModsClientStore.IsMergedCacheCurrent(spriteRoot),
            "Re-enabling a spritePatches mod rebuilds .merged-cache");

        Directory.Move(Path.Combine(spriteRoot, "Client", "Mods", "spritemod"), Path.Combine(nmRoot, "archived-spritemod"));
        var un = NativeModsClientStore.OnModUninstalled(spriteRoot, "spritemod");
        check(un is { Removed: true } && !Directory.Exists(cache),
            "Uninstalling a spritePatches mod cleans Client/Mods/.merged-cache/");
    }
}
