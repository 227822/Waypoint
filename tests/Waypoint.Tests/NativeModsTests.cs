using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;
using Waypoint;

namespace Waypoint.Tests;

[Collection("ClientUpdateTests")]
public class NativeModsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-nativemods-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Server_only_install_toggle_and_launch_need_no_extender()
    {
        string pkg = Directory.CreateDirectory(Path.Combine(_root, "package")).FullName;
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """{"id":"server","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(pkg, "server.dll"), "fixture");
        var audit = new WaypointModInstaller().Install(pkg, _root);
        Assert.True(audit.Succeeded);
        Assert.False(audit.HasNativeClient);
        Assert.DoesNotContain(audit.Validation.Diagnostics, d => d.Code.StartsWith("LECE", StringComparison.Ordinal));

        string folder = WaypointModInstaller.GetServerBinariesRoot(_root);
        foreach (bool enabled in new[] { false, true })
        {
            ModCatalog.WriteChoice(folder, "server", enabled);
            Assert.Equal(enabled, ModCatalog.ReadChoices(folder)["server"]);
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
            var plan = await NativeModsLaunch.PrepareAsync(_root, new Settings(), isReleaseInstall: false);
            Assert.True(plan.Ok);
            Assert.Null(plan.Warning);
            Assert.Null(plan.Environment["LECE_HOST_DIR"]);
        }
        Assert.False(Directory.Exists(WaypointExtenderManager.GetClientDir(_root)));
    }

    [Theory]
    [InlineData("datPatches", true)]
    [InlineData("animationPatches", true)]
    [InlineData("textPatches", true)]
    [InlineData("spritePatches", true)]
    [InlineData("actionAliases", true)]
    [InlineData("overlays", false)]
    [InlineData("replaces", false)]
    public void Client_requirements_include_merged_data_only(string field, bool needsBridge)
    {
        using var json = System.Text.Json.JsonDocument.Parse($$"""{"{{field}}":["item"],"datPatchesCount":0}""");
        var summary = NativeModsClientStore.TryReadSummary(json.RootElement)!;
        var req = ModSdkRequirement.FromClient("example", "Example", summary);
        Assert.Equal(needsBridge, req.NeedsCacheBridge);
        Assert.Equal(needsBridge, NativeModsSdkCompatibility.EvaluateInstalled(_root, "1.7.2", [req]).NeedsUpdate);
    }

    [Fact]
    public void Local_patch_requirements_match_case_insensitive_package_binding()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Mods", "Binaries", "sample")).FullName;
        File.WriteAllText(Path.Combine(folder, "mod.json"), """
            {"id":"sample","nativeClient":{},"NativeClient":{"required":false,"Required":true,"SdkVersionRange":">=1.7.1",
             "DatPatches":["items.datpatch.json"],"AnimationPatches":["walk.animpatch.json"]} }
            """);
        var summary = NativeModsClientStore.ReadNativeClientSummary(folder)!;
        Assert.True(summary.Required);
        Assert.Equal(">=1.7.1", summary.SdkVersionRange);
        Assert.Equal(1, summary.DatPatchCount);
        Assert.True(summary.HasOtherMergedData);
        var requirement = Assert.Single(NativeModsSdkCompatibility.CollectEnabledRequirements(_root));
        Assert.True(requirement.NeedsCacheBridge);
        Assert.True(ModBrowser.NeedsLeceSetupOrUpdate(_root, false, summary));
    }

    [Fact]
    public async Task Incoming_patch_requires_bridge_before_install_even_with_matching_SDK()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Client"));
        using var http = new HttpClient();
        var incoming = ModSdkRequirement.FromClient("example", "Example", new NativeClientSummary(true, DatPatchCount: 1));
        var bundle = NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.7.2"));
        // Legacy releases also shipped a valid assembly by this name, without InvokeJson.
        File.Copy(typeof(NativeClientSummary).Assembly.Location, Path.Combine(bundle.ManagedHostDir, LeceBridgeInvoker.FileName));
        var result = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
            true, false, http, incoming, listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]),
            downloadAndStage: (_, _, _) => Task.FromResult(bundle));
        Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, result.Outcome);
        Assert.False(NativeModsExtender.IsInstalledOnDisk(_root));
        Assert.Null(WaypointExtenderManager.ReadState(_root));
    }

    [Fact]
    public async Task Optional_patch_respects_opt_out_and_never_overwrites_a_local_build()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Client"));
        var bundle = NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("local"));
        var patcher = new ClientPatcherBridge(allowSynthetic: true);
        var installed = await NativeModsExtender.InstallAsync(_root, bundle, ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
        Assert.True(installed.Succeeded, installed.Message);
        var optional = new NativeClientSummary(false, DatPatchCount: 1);
        Assert.False(ModBrowser.NeedsLeceSetupOrUpdate(_root, false, optional));
        Assert.True(ModBrowser.NeedsLeceSetupOrUpdate(_root, false, optional with { Required = true }));
        Assert.True(ModBrowser.NeedsLeceSetupOrUpdate(_root, true, optional));
        Assert.False(ModBrowser.NeedsLeceSetupOrUpdate(_root, true, new NativeClientSummary(false, HasClientAssembly: true)));
        using var http = new HttpClient();
        var result = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
            true, false, http, ModSdkRequirement.FromClient("example", "Example", optional),
            listReleases: _ => throw new InvalidOperationException("Should not replace a local build."));
        Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, result.Outcome);
        Assert.Equal("local", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
        var report = NativeModsSdkCompatibility.EvaluateInstalled(_root, "local",
            [new("broken", "Broken", "oops", false), ModSdkRequirement.FromClient("example", "Example", optional)]);
        Assert.Equal(SdkCompatibilityStatus.InvalidRange, report.Status);
        Assert.True(report.MissingCacheBridge);
        LeceCacheBridge.Install(_root);
        Assert.False(ModBrowser.NeedsLeceSetupOrUpdate(_root, true, optional));
    }

    static NativeModsReleaseInfo Release(string version) =>
        new(version, version, "https://example.invalid", "lece.zip", "https://example.invalid/lece.zip", null, null, 100);

    [Theory]
    [InlineData("1.3.0", 1)]
    [InlineData("local", 0)]
    public async Task Legacy_runtime_warns_at_preflight_and_drops_stale_data(string version, int expectedChecks)
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist(version)),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            string pkg = LeceBridgeTests.Package(_root);
            Assert.True(new WaypointModInstaller().Install(pkg, _root).Succeeded);
            string cache = Directory.CreateDirectory(WaypointModInstaller.GetMergedCacheDirectory(_root)).FullName;
            File.WriteAllText(Path.Combine(cache, "content-row-map.json"), "stale");
            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);
            int checks = 0;
            var plan = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher,
                _ => { checks++; return Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.3.0")]); },
                (_, _, _) => throw new InvalidOperationException("Should not re-download the installed version."));
            Assert.Equal(expectedChecks, checks);
            Assert.True(plan.Ok);
            Assert.Contains(L.Text("Update LECE in Settings to validate client mods and build their game data."), plan.Warning, StringComparison.Ordinal);
            Assert.False(Directory.Exists(cache));

            if (version == "local")
            {
                Assert.Equal("local", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
                return;
            }

            // A release satisfying the same SDK range now adds the bridge.
            string upgraded = CreateSyntheticLeceDist("1.7.3");
            File.Copy(typeof(LeceCacheBridge).Assembly.Location, Path.Combine(upgraded, LeceBridgeInvoker.FileName));
            var updated = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher,
                _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.3")]),
                (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(upgraded)));
            Assert.True(updated.Ok, updated.Error);
            Assert.Equal("1.7.3", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
            var next = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher,
                _ => { checks++; return Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([]); }, null);
            Assert.True(next.Ok);
            Assert.Equal(1, checks);
        }
        finally
        {
            ClientLocator.BuildOverride = previous;
        }
    }

    [Fact]
    public async Task Newer_legacy_release_is_probed_once_without_replacing_existing_runtime_and_does_not_block_sdk_updates()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.7.0")),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            Assert.True(new WaypointModInstaller().Install(LeceBridgeTests.Package(_root), _root).Succeeded);

            string legacy172 = CreateSyntheticLeceDist("1.7.2");
            File.Copy(typeof(NativeClientSummary).Assembly.Location, Path.Combine(legacy172, LeceBridgeInvoker.FileName));
            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);

            int downloads = 0;
            Task<IReadOnlyList<NativeModsReleaseInfo>> ListLegacy(CancellationToken _) =>
                Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]);
            Task<StagedExtenderBundle> DownloadLegacy(NativeModsReleaseInfo _, Action<long, long>? __, CancellationToken ___)
            {
                downloads++;
                return Task.FromResult(NativeModsReleases.StageLocalDirectory(legacy172));
            }

            // First launch probes newer non-bridge 1.7.2 once and preserves 1.7.0; second launch skips re-downloading 1.7.2.
            var first = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher, ListLegacy, DownloadLegacy);
            Assert.True(first.Ok);
            Assert.Equal(1, downloads);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            var second = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher, ListLegacy, DownloadLegacy);
            Assert.True(second.Ok);
            Assert.Equal(1, downloads);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            // An unrelated non-bridge mod whose SDK range is already satisfied is not blocked or re-downloaded.
            using var http = new HttpClient();
            var alreadyOk = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, new ModSdkRequirement("other", "Other", ">=1.7.0 <2.0.0", true, NeedsCacheBridge: false),
                patcher: patcher, listReleases: _ => throw new InvalidOperationException("Should not query releases when SDK range is already satisfied."));
            Assert.Equal(SdkEnsureOutcome.AlreadySatisfied, alreadyOk.Outcome);

            // An unrelated mod needing >=1.7.2 still upgrades LECE from 1.7.0 to 1.7.2 despite the enabled merged-data mod.
            var sdkUpgrade = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, new ModSdkRequirement("other", "Other", ">=1.7.2 <2.0.0", true, NeedsCacheBridge: false),
                patcher: patcher, listReleases: ListLegacy, downloadAndStage: DownloadLegacy);
            Assert.Equal(SdkEnsureOutcome.Updated, sdkUpgrade.Outcome);
            Assert.Equal("1.7.2", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.Equal(2, downloads);

            // Once a bridge-capable 1.7.3 is published, preflight upgrades cleanly and clears the probe.
            string bridged173 = CreateSyntheticLeceDist("1.7.3");
            File.Copy(typeof(LeceCacheBridge).Assembly.Location, Path.Combine(bridged173, LeceBridgeInvoker.FileName));
            var upgraded = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher,
                _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.3")]),
                (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(bridged173)));
            Assert.True(upgraded.Ok, upgraded.Error);
            Assert.Equal("1.7.3", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        }
        finally
        {
            ClientLocator.BuildOverride = previous;
        }
    }

    [Fact]
    public async Task First_install_for_non_bridge_mod_and_prerelease_bridge_gap_behave_cleanly()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            // Existing optional merged-data mod enabled before LECE is installed.
            string modDir = Directory.CreateDirectory(Path.Combine(_root, "Mods", "Binaries", "optpatch")).FullName;
            File.WriteAllText(Path.Combine(modDir, "mod.json"),
                """{"id":"optpatch","version":"1.0.0","nativeClient":{"required":false,"datPatches":["a.datpatch.json"]}}""");

            string legacy172 = CreateSyntheticLeceDist("1.7.2");
            File.Copy(typeof(NativeClientSummary).Assembly.Location, Path.Combine(legacy172, LeceBridgeInvoker.FileName));
            using var http = new HttpClient();

            // Installing a required non-bridge mod still installs 1.7.2 instead of failing on optpatch's bridge need.
            var installed = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, new ModSdkRequirement("ui", "UI Mod", ">=1.7.0 <2.0.0", true, NeedsCacheBridge: false),
                patcher: patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]),
                downloadAndStage: (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(legacy172)));
            Assert.Equal(SdkEnsureOutcome.Updated, installed.Outcome);
            Assert.Equal("1.7.2", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            // A newer-than-latest installed prerelease lacking the bridge reports the bridge message, not an automatic-downgrade error.
            var preInstall = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.8.0-rc1")),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(preInstall.Succeeded);
            var bridgeGap = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, incomingMod: null, patcher: patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]),
                downloadAndStage: (_, _, _) => throw new InvalidOperationException("Should not download an older release."));
            Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, bridgeGap.Outcome);
            Assert.Equal(L.Text("These mods need an LECE build that can merge client game data. Check for a newer LECE build in Settings."), bridgeGap.Message);
        }
        finally
        {
            ClientLocator.BuildOverride = previous;
        }
    }

    [Fact]
    public async Task Build_all_keeps_running_and_reports_cancelled_or_missing_bridge_client_halves()
    {
        var serverResult = new BridgeResult(true, "ok", null);
        var ran = new List<string>();
        bool restartNoted = false;
        var cancelled = new BridgeResult(false, L.Text("Operation cancelled."), null, Cancelled: true);
        var missingBridge = new BridgeResult(false, L.Text("Update LECE in Settings to validate client mods and build their game data."), null, L.Text("Build LECE client half"));

        var result = await ModBrowser.RunBuildAllClientStepsAsync(serverResult, ["first", "second", "third"], id =>
        {
            ran.Add(id);
            return Task.FromResult(id switch
            {
                "first" => (cancelled, false),
                "second" => (missingBridge, false),
                _ => (serverResult, true),
            });
        }, r => restartNoted |= r);

        Assert.Equal(["first", "second", "third"], ran);
        Assert.True(restartNoted);
        Assert.False(result.Ok);
        Assert.Contains("first: " + L.Text("Operation cancelled."), result.Message, StringComparison.Ordinal);
        Assert.Contains("second: " + L.Text("Update LECE in Settings to validate client mods and build their game data."), result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Community_non_dat_merged_package_triggers_bridge_gate_when_LECE_is_legacy()
    {
        string hostDir = Directory.CreateDirectory(WaypointExtenderManager.GetManagedHostDir(_root)).FullName;
        File.WriteAllText(Path.Combine(hostDir, "LocalExile.Client.Host.dll"), "legacy");

        // Compact leceV1 catalogue summary has datPatchesCount: 0, while the unpacked package declares animationPatches.
        var feedSummary = new NativeClientSummary(false, ">=1.7.1 <2.0.0", DatPatchCount: 0, SupportedBuilds: ["3.29.3d"]);
        Assert.False(feedSummary.NeedsCacheBridge);

        string pkg = Path.Combine(_root, "community-anim");
        Directory.CreateDirectory(Path.Combine(pkg, "client"));
        File.WriteAllText(Path.Combine(pkg, "mod.json"), """
            {
              "id": "animmod",
              "version": "1.0.0",
              "compatibleClientVersions": ["1.0.0"],
              "nativeClient": {
                "required": false,
                "sdkVersionRange": ">=1.7.1 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "animationPatches": ["walk.animpatch.json"]
              }
            }
            """);
        File.WriteAllText(Path.Combine(pkg, "client", "walk.animpatch.json"), "{}");

        Assert.False(ModRepository.HasDisallowedCommunityClientPayload(pkg, feedSummary));
        var stagedSummary = NativeModsClientStore.ReadNativeClientSummary(pkg)!;
        Assert.True(stagedSummary.NeedsCacheBridge);
        Assert.NotNull(ModBrowser.MissingBridgeError(_root, stagedSummary, ready: true));
        Assert.Null(ModBrowser.MissingBridgeError(_root, stagedSummary, ready: false));
        Assert.True(ModBrowser.NeedsLeceSetupOrUpdate(_root, ready: true, stagedSummary));
        var audit = NativeModsClientStore.AuditPackage(pkg, _root);
        Assert.True(audit.Succeeded, audit.ToHumanReadableSummary());
        Assert.NotNull(ModBrowser.CacheBridgeError(stagedSummary, ready: true, audit));
        Assert.Null(ModBrowser.CacheBridgeError(stagedSummary, ready: false, audit));
    }

    [Fact]
    public async Task Existing_bridge_is_not_overwritten_by_non_bridge_sdk_update_and_offline_optional_fallback_tracks_bridge_presence()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            string bridged170 = CreateSyntheticLeceDist("1.7.0");
            File.Copy(typeof(LeceCacheBridge).Assembly.Location, Path.Combine(bridged170, LeceBridgeInvoker.FileName));
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(bridged170),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            Assert.True(new WaypointModInstaller().Install(LeceBridgeTests.Package(_root), _root).Succeeded);

            // Bridge is already installed: an optional merged-data mod needing a newer SDK may still fall back offline.
            var optionalPatch = new ModSdkRequirement("patch", "Patch", ">=1.7.2 <2.0.0", Required: false, NeedsCacheBridge: true);
            var optionalNonBridge = new ModSdkRequirement("ui", "UI", ">=1.7.2 <2.0.0", Required: false, NeedsCacheBridge: false);
            var bridgedReport = NativeModsSdkCompatibility.EvaluateInstalled(_root, "1.7.0", [optionalPatch]);
            Assert.False(bridgedReport.MissingCacheBridge);
            Assert.True(NativeModsLaunch.CanSkipOfflineOptionalUpdate(false, optionalPatch, bridgedReport, SdkEnsureOutcome.OfflineOrDownloadFailed));
            Assert.False(NativeModsLaunch.CanSkipOfflineOptionalUpdate(true, optionalPatch, bridgedReport, SdkEnsureOutcome.OfflineOrDownloadFailed));

            // If the bridge is missing, only a non-bridge optional mod may fall back offline.
            var missingBridgeReport = bridgedReport with { MissingCacheBridge = true };
            Assert.False(NativeModsLaunch.CanSkipOfflineOptionalUpdate(false, optionalPatch, missingBridgeReport, SdkEnsureOutcome.OfflineOrDownloadFailed));
            Assert.True(NativeModsLaunch.CanSkipOfflineOptionalUpdate(false, optionalNonBridge, missingBridgeReport, SdkEnsureOutcome.OfflineOrDownloadFailed));

            // A newer release lacking the bridge must never replace a working bridge-capable runtime.
            string legacy172 = CreateSyntheticLeceDist("1.7.2");
            File.Copy(typeof(NativeClientSummary).Assembly.Location, Path.Combine(legacy172, LeceBridgeInvoker.FileName));
            using var http = new HttpClient();
            int downloads = 0;
            Task<IReadOnlyList<NativeModsReleaseInfo>> ListLegacy(CancellationToken _) =>
                Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]);
            Task<StagedExtenderBundle> DownloadLegacy(NativeModsReleaseInfo _, Action<long, long>? __, CancellationToken ___)
            {
                downloads++;
                return Task.FromResult(NativeModsReleases.StageLocalDirectory(legacy172));
            }

            var blocked = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, optionalNonBridge with { Required = true }, patcher: patcher,
                listReleases: ListLegacy, downloadAndStage: DownloadLegacy);
            Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, blocked.Outcome);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));
            Assert.Equal(1, downloads);

            // Second attempt skips re-downloading the already-probed non-bridge release.
            var blockedAgain = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, optionalNonBridge with { Required = true }, patcher: patcher,
                listReleases: ListLegacy, downloadAndStage: DownloadLegacy);
            Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, blockedAgain.Outcome);
            Assert.Equal(1, downloads);

            // Same-ID update via compact listing (NeedsCacheBridge: false) also preserves the installed bridge.
            var sameIdOverride = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, new ModSdkRequirement("example", "Example", ">=1.7.2 <2.0.0", Required: false, NeedsCacheBridge: false),
                patcher: patcher, listReleases: ListLegacy, downloadAndStage: DownloadLegacy);
            Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, sameIdOverride.Outcome);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));
        }
        finally
        {
            ClientLocator.BuildOverride = previous;
        }
    }

    [Fact]
    public async Task Installed_bridge_is_preserved_without_enabled_patch_mods_and_probe_failure_is_not_cached()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);

            // 1. Bridge-capable 1.7.0 with ZERO merged-data mods installed: a non-bridge SDK update must not overwrite it.
            string bridged170 = CreateSyntheticLeceDist("1.7.0");
            File.Copy(typeof(LeceCacheBridge).Assembly.Location, Path.Combine(bridged170, LeceBridgeInvoker.FileName));
            Assert.True((await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(bridged170),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher)).Succeeded);

            string legacy172 = CreateSyntheticLeceDist("1.7.2");
            File.Copy(typeof(NativeClientSummary).Assembly.Location, Path.Combine(legacy172, LeceBridgeInvoker.FileName));
            using var http = new HttpClient();
            var compactListing = new ModSdkRequirement("animmod", "Anim Mod", ">=1.7.1 <2.0.0", Required: false, NeedsCacheBridge: false);
            var preserved = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, compactListing, patcher: patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.2")]),
                downloadAndStage: (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(legacy172)));
            Assert.Equal(SdkEnsureOutcome.NoCompatibleRelease, preserved.Outcome);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));

            // 2. Legacy 1.7.0 + enabled DAT-patch mod: a transient/corrupt probe failure does not blacklist the release.
            string legacy170 = CreateSyntheticLeceDist("1.7.0-legacy");
            File.WriteAllText(Path.Combine(legacy170, "version.txt"), "1.7.0");
            Assert.True((await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(legacy170),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher)).Succeeded);
            Assert.False(NativeModsSdkCompatibility.HasInstalledBridge(_root));
            Assert.True(new WaypointModInstaller().Install(LeceBridgeTests.Package(_root), _root).Succeeded);

            string unreadable173 = CreateSyntheticLeceDist("1.7.3-bad");
            File.WriteAllText(Path.Combine(unreadable173, "version.txt"), "1.7.3");
            File.WriteAllText(Path.Combine(unreadable173, LeceBridgeInvoker.FileName), "not a PE assembly");
            var failedProbe = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, incomingMod: null, patcher: patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.3")]),
                downloadAndStage: (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(unreadable173)));
            Assert.Equal(SdkEnsureOutcome.InstallFailed, failedProbe.Outcome);
            Assert.Equal("1.7.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            string readable173 = CreateSyntheticLeceDist("1.7.3-good");
            File.WriteAllText(Path.Combine(readable173, "version.txt"), "1.7.3");
            File.Copy(typeof(LeceCacheBridge).Assembly.Location, Path.Combine(readable173, LeceBridgeInvoker.FileName));
            var retried = await NativeModsSdkCompatibility.EnsureCompatibleExtenderAsync(_root, ExtenderInstallMode.ProxyVersionDll,
                true, false, http, incomingMod: null, patcher: patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>([Release("1.7.3")]),
                downloadAndStage: (_, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(readable173)));
            Assert.Equal(SdkEnsureOutcome.Updated, retried.Outcome);
            Assert.Equal("1.7.3", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.True(NativeModsSdkCompatibility.HasInstalledBridge(_root));
        }
        finally
        {
            ClientLocator.BuildOverride = previous;
        }
    }

    [Fact]
    public async Task Preflight_rebuilds_when_stock_files_client_build_or_bridge_change_even_if_LECE_reports_current()
    {
        var previous = ClientLocator.BuildOverride;
        string build = "3.29.3d";
        ClientLocator.BuildOverride = _ => build;
        try
        {
            string client = WaypointExtenderManager.GetClientDir(_root);
            string data = Directory.CreateDirectory(Path.Combine(client, "Data")).FullName;
            string table = Path.Combine(data, "Example.datc64");
            File.WriteAllText(table, "stock");
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.3.0")),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            string bridge = LeceCacheBridge.Install(_root);
            Assert.True(new WaypointModInstaller().Install(LeceBridgeTests.Package(_root), _root).Succeeded);
            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));

            async Task ExpectRebuild()
            {
                Assert.True(new LeceBridgeInvoker(_root, ["example"]).CheckCache().IsCurrent);
                Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));
                File.Delete(Path.Combine(_root, "requests.jsonl"));
                var plan = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher, null, null);
                Assert.True(plan.Ok);
                Assert.Null(plan.Warning);
                Assert.Single(File.ReadLines(Path.Combine(_root, "requests.jsonl")),
                    line => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line).GetProperty("action").GetString() == "rebuild-cache");
                Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
            }

            File.SetLastWriteTimeUtc(table, File.GetLastWriteTimeUtc(table).AddMinutes(-1));
            await ExpectRebuild();
            File.AppendAllText(table, " changed");
            await ExpectRebuild();
            File.SetLastWriteTimeUtc(bridge, File.GetLastWriteTimeUtc(bridge).AddMinutes(-1));
            await ExpectRebuild();
            LeceCacheBridge.Install(_root);
            await ExpectRebuild();
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(bridge)!, "LocalExile.Client.AssetPipeline.dll"), "v2");
            await ExpectRebuild();
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(bridge)!, "LocalExile.Client.Sdk.dll"), "sdk-v2");
            await ExpectRebuild();
            build = "3.29.3c";
            await ExpectRebuild();
            File.WriteAllText(Path.Combine(client, "RootTable.datc64"), "root-stock");
            await ExpectRebuild();
            Directory.CreateDirectory(Path.Combine(client, "Art"));
            File.WriteAllText(Path.Combine(client, "Art", "UIImages1.txt"), "sprites");
            await ExpectRebuild();
            Directory.CreateDirectory(Path.Combine(client, "Bundles2"));
            File.WriteAllText(Path.Combine(client, "Bundles2", "_.index.bin"), "index");
            await ExpectRebuild();
            File.WriteAllText(Path.Combine(client, "Content.ggpk"), "archive");
            await ExpectRebuild();
        }
        finally { ClientLocator.BuildOverride = previous; }
    }

    [Fact]
    public async Task Preflight_rebuilds_when_loose_stock_text_target_changes()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            string client = WaypointExtenderManager.GetClientDir(_root);
            string uiDir = Directory.CreateDirectory(Path.Combine(client, "Metadata", "UI")).FullName;
            string stockTarget = Path.Combine(uiDir, "Panel.ui");
            File.WriteAllText(stockTarget, "stock v1");

            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.3.0")),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            LeceCacheBridge.Install(_root);

            string pkg = LeceBridgeTests.Package(_root, "textmod", "panel.textpatch.json");
            File.WriteAllText(Path.Combine(pkg, "client", "panel.textpatch.json"), """
                {"schemaVersion":1,"modId":"textmod","targetPath":"Metadata/UI/Panel.ui","operations":[]}
                """);
            Assert.True(new WaypointModInstaller().Install(pkg, _root).Succeeded);
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));

            // Changing only the loose stock target must invalidate .merged-cache.env and trigger preflight rebuild.
            File.WriteAllText(stockTarget, "stock v2 with extra bytes");
            Assert.False(NativeModsClientStore.IsMergedCacheCurrent(_root));

            File.Delete(Path.Combine(_root, "requests.jsonl"));
            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);
            var plan = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher, null, null);
            Assert.True(plan.Ok);
            Assert.Null(plan.Warning);
            Assert.Single(File.ReadLines(Path.Combine(_root, "requests.jsonl")),
                line => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line).GetProperty("action").GetString() == "rebuild-cache");
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        }
        finally { ClientLocator.BuildOverride = previous; }
    }

    [Fact]
    public async Task Preflight_rebuilds_when_sync_updates_client_manifest_after_health_check()
    {
        var previous = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Client"));
            var patcher = new ClientPatcherBridge(allowSynthetic: true);
            var install = await NativeModsExtender.InstallAsync(_root,
                NativeModsReleases.StageLocalDirectory(CreateSyntheticLeceDist("1.3.0")),
                ExtenderInstallMode.ProxyVersionDll, true, false, patcher);
            Assert.True(install.Succeeded);
            LeceCacheBridge.Install(_root);
            Assert.True(new WaypointModInstaller().Install(LeceBridgeTests.Package(_root), _root).Succeeded);

            // Drift Client/Mods/example/mod.json to enabled:false without parking files/, then rebuild cache on that drifted manifest
            // so pre-sync GetHealthAsync sees a current cache, while SyncClientHalves rewrites mod.json back to enabled:true.
            string clientManifest = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "example", "mod.json");
            File.WriteAllText(clientManifest, """
                {"id":"example","version":"1.0.0","enabled":false,"compatibleClientVersions":["1.0.0"],
                 "nativeClient":{"datPatches":["data.datpatch.json"]}}
                """);
            Assert.True(NativeModsClientStore.RebuildMergedCacheForEnabledMods(_root).Rebuilt);
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));

            File.Delete(Path.Combine(_root, "requests.jsonl"));
            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);
            var plan = await NativeModsLaunch.PrepareAsync(_root, settings, false, null, patcher, null, null);
            Assert.True(plan.Ok);
            Assert.Null(plan.Warning);
            Assert.Single(File.ReadLines(Path.Combine(_root, "requests.jsonl")),
                line => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line).GetProperty("action").GetString() == "rebuild-cache");
            Assert.True(NativeModsClientStore.IsMergedCacheCurrent(_root));
        }
        finally { ClientLocator.BuildOverride = previous; }
    }

    [Fact]
    public void NativeMods_opt_in_defaults_to_off_and_proxy_mode()
    {
        var settings = new Settings();
        var pref = settings.NativeModsFor(_root);
        Assert.False(pref.Enabled);
        Assert.Equal(nameof(ExtenderInstallMode.ProxyVersionDll), pref.Mode);

        settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ImportTable)), _root);
        string json = System.Text.Json.JsonSerializer.Serialize(settings);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!;
        var roundTrip = loaded.NativeModsFor(_root);
        Assert.True(roundTrip.Enabled);
        Assert.Equal(nameof(ExtenderInstallMode.ImportTable), roundTrip.Mode);
    }

    [Fact]
    public void InstalledRow_and_BrowseItem_surface_Requires_NativeMods_badge_and_warning_when_off()
    {
        var summary = new NativeClientSummary(Required: true, RawAccess: true, RawAccessJustification: "Custom hook", DatPatchCount: 2);
        var entry = new ModEntry("garden", "1.0.0", "feature", [], true, "Gateway stopped", "", "", "", "hash", "Harvest Garden")
        {
            NativeClient = summary,
            ClientPayloadInstalled = true,
        };
        var listing = new ModListing("garden", "Harvest Garden", "Desc", "Author", "1.0.0", "feature", false, "mods/garden", [], false)
        {
            NativeClient = summary,
        };

        var rowOff = new InstalledRow(entry, null) { NativeModsDisabled = true };
        Assert.True(rowOff.HasNativeClient);
        Assert.True(rowOff.RequiresNativeMods);
        Assert.True(rowOff.ShowNativeModsWarning);
        Assert.Equal(L.Text("Requires LECE"), rowOff.NativeModsBadgeText);
        Assert.Contains(L.Text("Requires LECE"), rowOff.Metadata);
        Assert.NotNull(rowOff.NativeModsWarningTip);

        var rowOn = new InstalledRow(entry, null) { NativeModsDisabled = false };
        Assert.False(rowOn.ShowNativeModsWarning);
        Assert.Null(rowOn.NativeModsWarningTip);

        var item = new BrowseItem(ModSource.Official, listing, null, null) { NativeModsDisabled = true };
        Assert.True(item.ShowNativeModsWarning);
        Assert.Contains(L.Text("Requires LECE"), item.Metadata);

        var tags = ModsText.Tags(item, entry);
        Assert.Contains(L.Text("Requires LECE"), tags);
        Assert.Contains(L.Text("Raw access"), tags);
        Assert.Contains(L.Text("Dat patches"), tags);

        Assert.NotEmpty(ModsText.NativeModsNotice([entry], nativeModsEnabled: false));
        Assert.Empty(ModsText.NativeModsNotice([entry], nativeModsEnabled: true));
        Assert.Equal("tables could not be built", ModsText.NativeModsNotice([entry], nativeModsEnabled: true, launchWarning: "tables could not be built"));
    }

    [Fact]
    public void Required_LECE_mods_are_gated_until_LECE_is_installed_and_enabled()
    {
        Assert.NotNull(ModBrowser.RequiredExtenderError("Harvest Garden", requiresLece: true, leceInstalled: false, leceEnabled: false));
        Assert.NotNull(ModBrowser.RequiredExtenderError("Harvest Garden", requiresLece: true, leceInstalled: true, leceEnabled: false));
        Assert.Null(ModBrowser.RequiredExtenderError("Harvest Garden", requiresLece: true, leceInstalled: true, leceEnabled: true));
        Assert.Null(ModBrowser.RequiredExtenderError("Optional Mod", requiresLece: false, leceInstalled: false, leceEnabled: false));
        Assert.NotNull(ModBrowser.DualSideLinkedClientError(ClientLayout.Link));
        Assert.Null(ModBrowser.DualSideLinkedClientError(ClientLayout.Steam));
        Assert.Null(ModBrowser.DualSideLinkedClientError(ClientLayout.Standalone));
        Assert.Null(ModBrowser.DualSideLinkedClientError(ClientLayout.None));
    }

    [Fact]
    public async Task Partial_extender_install_is_not_treated_as_intact_on_disk()
    {
        string client = Path.Combine(_root, "Client");
        string modsDir = Path.Combine(client, "Mods");
        string hostDir = Path.Combine(client, "nativemods-host");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(hostDir);
        File.WriteAllText(Path.Combine(modsDir, WaypointExtenderManager.StateFileName),
            """{"extenderVersion":"1.2.2","mode":"ProxyVersionDll","installedUtc":"2026-11-28T00:00:00Z","nativeShimSha256":"00","managedHostFileCount":4}""");

        // State record + empty host dir without shim or required host runtime files must not read as installed/intact.
        var partial = await NativeModsExtender.GetHealthAsync(_root, optedIn: true, isReleaseInstall: false);
        Assert.True(partial.IsInstalled);
        Assert.False(NativeModsExtender.IsInstalledOnDisk(_root));
        Assert.False(NativeModsLaunch.IsExtenderIntact(partial));

        // Shim + empty host dir (missing required host runtime files) is still incomplete.
        File.WriteAllText(Path.Combine(client, WaypointExtenderManager.NativeShimFileName), "shim");
        var missingRuntime = await NativeModsExtender.GetHealthAsync(_root, optedIn: true, isReleaseInstall: false);
        Assert.False(NativeModsExtender.IsInstalledOnDisk(_root));
        Assert.False(NativeModsLaunch.IsExtenderIntact(missingRuntime));

        // Complete shim + required host files + address library reads as intact on disk.
        foreach (string required in NativeModsReleases.RequiredHostFiles)
            File.WriteAllText(Path.Combine(hostDir, required), "runtime");
        Directory.CreateDirectory(Path.Combine(hostDir, WaypointExtenderManager.AddressLibraryFolderName));
        File.WriteAllText(Path.Combine(hostDir, WaypointExtenderManager.AddressLibraryFolderName, "3.29.3d.json"),
            """{"schemaVersion":1,"gameVersion":"3.29.3d","buildLabel":"fixture","executableSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""");
        var intact = await NativeModsExtender.GetHealthAsync(_root, optedIn: true, isReleaseInstall: false);
        Assert.True(NativeModsExtender.IsInstalledOnDisk(_root));
        Assert.True(NativeModsLaunch.IsExtenderIntact(intact));
    }

    [Fact]
    public void Launch_environment_builder_handles_Windows_and_Proton_opt_in_and_opt_out()
    {
        var linuxOn = NativeModsExtender.BuildLaunchEnvironment("/opt/LocalExile", optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: true, "dxgi=n");
        Assert.Equal(@"Z:\opt\LocalExile\Client\nativemods-host", linuxOn["LECE_HOST_DIR"]);
        Assert.Equal(@"Z:\opt\LocalExile\Client\Mods", linuxOn["LECE_MODS_DIR"]);
        Assert.Equal(@"Z:\opt\LocalExile\Client\nativemods-host", linuxOn["NATIVEMODS_HOST_DIR"]);
        Assert.Equal(@"Z:\opt\LocalExile\Client\nativemods-host\addresses", linuxOn["NATIVEMODS_ADDRESSES_DIR"]);
        Assert.Equal(@"Z:\opt\LocalExile\Client\Mods", linuxOn["NATIVEMODS_MODS_DIR"]);
        Assert.Equal(@"Z:\opt\LocalExile\logs\nativemods-shim.log", linuxOn["NATIVEMODS_LOG_PATH"]);
        Assert.Equal("dxgi=n;version=n,b", linuxOn["WINEDLLOVERRIDES"]);

        var linuxOff = NativeModsExtender.BuildLaunchEnvironment("/opt/LocalExile", optedIn: false, ExtenderInstallMode.ProxyVersionDll, isLinux: true, "dxgi=n;version=n,b");
        Assert.Null(linuxOff["LECE_HOST_DIR"]);
        Assert.Null(linuxOff["LECE_MODS_DIR"]);
        Assert.Null(linuxOff["NATIVEMODS_HOST_DIR"]);
        Assert.Null(linuxOff["NATIVEMODS_MODS_DIR"]);
        Assert.Equal("dxgi=n", linuxOff["WINEDLLOVERRIDES"]);

        var merged = NativeModsLaunch.MergeEnvironment(Scripts.ClientOnlyEnvironment, linuxOn)!;
        Assert.Equal("http://127.0.0.1:1", merged["HTTP_PROXY"]);
        Assert.Equal("dxgi=n;version=n,b", merged["WINEDLLOVERRIDES"]);

        Assert.Equal(@"Z:\opt\LocalExile\Client\Mods", NativeModsExtender.ToWinePath("/opt/other/../LocalExile/./Client/Mods"));
        Assert.Equal(@"Z:\", NativeModsExtender.ToWinePath("/"));
    }

    [Fact]
    public async Task Preflight_fails_when_opted_in_without_installed_extender_and_succeeds_when_opted_out()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Client"));
        var settings = new Settings();

        var offPlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false);
        Assert.True(offPlan.Ok);
        Assert.Null(offPlan.Environment["NATIVEMODS_HOST_DIR"]);

        settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);
        var onPlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false);
        Assert.False(onPlan.Ok);
        Assert.NotNull(onPlan.Error);
    }

    [Fact]
    public async Task Opted_out_launch_leaves_a_version_dll_NativeMods_did_not_install()
    {
        string client = Path.Combine(_root, "Client");
        Directory.CreateDirectory(client);
        string dll = Path.Combine(client, "version.dll");
        File.WriteAllText(dll, "another tool");

        var plan = await NativeModsLaunch.PrepareAsync(_root, new Settings(), isReleaseInstall: false);

        Assert.True(plan.Ok);
        Assert.Equal("another tool", File.ReadAllText(dll));
    }

    [Fact]
    public void SemVerRange_and_release_selection_pick_highest_compatible_non_prerelease()
    {
        Assert.True(SemVerRange.TryParse(">=1.3.0 <2.0.0", out var range));
        Assert.NotNull(range);
        Assert.False(range!.IsSatisfiedBy(SemVer.Parse("1.2.4")));
        Assert.True(range.IsSatisfiedBy(SemVer.Parse("1.3.0")));
        Assert.False(range.IsSatisfiedBy(SemVer.Parse("2.0.0")));

        Assert.True(SemVerRange.TryParse("^1.3.0", out var caret));
        Assert.True(caret!.IsSatisfiedBy(SemVer.Parse("1.9.1")));
        Assert.False(caret.IsSatisfiedBy(SemVer.Parse("1.2.4")));

        Assert.True(SemVerRange.TryParse(">= 1.3.0 < 2.0.0", out var spaced));
        Assert.True(spaced!.IsSatisfiedBy(SemVer.Parse("1.3.0")));

        Assert.True(SemVerRange.TryParse("*", out var any));
        Assert.True(any!.IsSatisfiedBy(SemVer.Parse("1.2.4")));

        var releases = NativeModsReleases.ParseReleases("""
        [
          { "tag_name": "1.4.0-rc.1", "prerelease": true, "draft": false, "assets": [{ "name": "LECE-win-x64-v1.4.0-rc.1.zip", "browser_download_url": "https://example.invalid/rc.zip", "size": 100 }] },
          { "tag_name": "1.4.0", "prerelease": false, "draft": false, "assets": [{ "name": "LECE-win-x64-v1.4.0.zip", "browser_download_url": "https://example.invalid/140.zip", "size": 100 }] },
          { "tag_name": "1.3.0", "prerelease": false, "draft": false, "assets": [{ "name": "LECE-win-x64-v1.3.0.zip", "browser_download_url": "https://example.invalid/130.zip", "size": 100 }] },
          { "tag_name": "1.2.4", "prerelease": false, "draft": false, "assets": [{ "name": "LECE-win-x64-v1.2.4.zip", "browser_download_url": "https://example.invalid/124.zip", "size": 100 }] }
        ]
        """);

        // Intersection of >=1.0.0 <1.4.0 and >=1.3.0 <2.0.0 picks 1.3.0 (skipping 1.4.0 and 1.4.0-rc.1).
        var picked = NativeModsReleases.SelectLatestCompatible(releases, [SemVerRange.Parse(">=1.0.0 <1.4.0"), SemVerRange.Parse(">=1.3.0 <2.0.0")]);
        Assert.NotNull(picked);
        Assert.Equal("1.3.0", picked!.Version);

        // Disjoint ranges yield null.
        Assert.Null(NativeModsReleases.SelectLatestCompatible(releases, [SemVerRange.Parse(">=1.2.0 <1.3.0"), SemVerRange.Parse(">=1.3.0 <2.0.0")]));
    }

    [Fact]
    public async Task Preflight_auto_updates_LECE_for_enabled_mod_requiring_newer_SDK_and_warns_when_offline()
    {
        string dist124 = CreateSyntheticLeceDist("1.2.4");
        string dist130 = CreateSyntheticLeceDist("1.3.0");
        string clientDir = Path.Combine(_root, "Client");
        Directory.CreateDirectory(clientDir);

        var prevOverride = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            var patcher = new LocalExile.Client.Waypoint.ClientPatcherBridge(allowSynthetic: true);
            var init = await NativeModsExtender.InstallAsync(_root, NativeModsReleases.StageLocalDirectory(dist124),
                ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, patcher);
            Assert.True(init.Succeeded);
            Assert.Equal("1.2.4", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            // Install an enabled client mod that requires LECE >=1.3.0 <2.0.0
            string modDir = Path.Combine(clientDir, "Mods", "sdk-130-mod");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
            { "id": "sdk-130-mod", "name": "SDK 1.3 Mod", "version": "1.0.0", "enabled": true,
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.3.0 <2.0.0" } }
            """);

            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);

            // 1. Offline preflight degrades gracefully: launches with Warning and leaves 1.2.4 intact.
            var offlinePlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, log: null, patcher,
                listReleases: _ => throw new System.Net.Http.HttpRequestException("offline"),
                downloadAndStage: null);
            Assert.True(offlinePlan.Ok);
            Assert.NotNull(offlinePlan.Warning);
            Assert.Contains("1.2.4", offlinePlan.Warning!, StringComparison.Ordinal);
            Assert.Equal("1.2.4", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);

            // 2. Online preflight automatically downloads & installs LECE 1.3.0 and persists updated state.
            var releases = new NativeModsReleaseInfo[]
            {
                new("1.3.0", "1.3.0", "https://example.invalid/1.3.0", "LECE-win-x64-v1.3.0.zip", "https://example.invalid/1.3.0.zip", null, null, 100),
                new("1.2.4", "1.2.4", "https://example.invalid/1.2.4", "LECE-win-x64-v1.2.4.zip", "https://example.invalid/1.2.4.zip", null, null, 100),
            };
            var logs = new List<string>();
            var onlinePlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, logs.Add, patcher,
                listReleases: _ => Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>(releases),
                downloadAndStage: (rel, _, _) => Task.FromResult(NativeModsReleases.StageLocalDirectory(dist130, rel.Version)));

            Assert.True(onlinePlan.Ok);
            Assert.Null(onlinePlan.Warning);
            Assert.Equal("1.3.0", WaypointExtenderManager.ReadState(_root)?.ExtenderVersion);
            Assert.Contains(logs, l => l.Contains("1.3.0", StringComparison.Ordinal));
            Assert.True(NativeModsSdkCompatibility.IsInstalledVersionSatisfied(_root, ">=1.3.0 <2.0.0"));

            // 3. Subsequent preflight is a no-op with zero release queries.
            int queryCount = 0;
            var secondPlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, log: null, patcher,
                listReleases: _ => { queryCount++; return Task.FromResult<IReadOnlyList<NativeModsReleaseInfo>>(releases); },
                downloadAndStage: null);
            Assert.True(secondPlan.Ok);
            Assert.Null(secondPlan.Warning);
            Assert.Equal(0, queryCount);
        }
        finally
        {
            ClientLocator.BuildOverride = prevOverride;
        }
    }

    [Fact]
    public void ModBrowser_OutdatedExtenderError_includes_mod_range_and_installed_version()
    {
        string msg = ModBrowser.OutdatedExtenderError("Harvest Garden", ">=1.3.0 <2.0.0", "1.2.4");
        Assert.Contains("Harvest Garden", msg, StringComparison.Ordinal);
        Assert.Contains(">=1.3.0 <2.0.0", msg, StringComparison.Ordinal);
        Assert.Contains("1.2.4", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void InstalledRow_and_Notice_flag_missing_LECE_client_half_when_LECE_is_enabled()
    {
        var summary = new NativeClientSummary(Required: false, HasClientAssembly: true, ClientAssembly: "loottools.Client.dll");
        var sourceEntry = new ModEntry("loottools", "1.0.0", "feature", [], true, "Gateway stopped", "", "", "Mods/Source/loottools/loottools.csproj", "hash", "Loot Tools")
        {
            NativeClient = summary,
            ClientPayloadInstalled = false,
        };

        // When LECE is ON, a built source mod missing its client half shows a warning, Problem, and Build action.
        var rowOn = new InstalledRow(sourceEntry, null) { NativeModsDisabled = false };
        Assert.True(rowOn.MissingClientPayload);
        Assert.True(rowOn.ShowNativeModsWarning);
        Assert.Equal(RowAction.Build, rowOn.Action);
        Assert.True(rowOn.CanAct);
        Assert.Equal(L.Text("LECE client half not built"), rowOn.Problem);
        Assert.Equal(L.Text("LECE client half not built"), rowOn.PackageStatus);
        Assert.NotNull(rowOn.NativeModsWarningTip);
        Assert.NotEmpty(ModsText.NativeModsNotice([sourceEntry], nativeModsEnabled: true));

        // When LECE is OFF, MissingClientPayload is false so it does not force Build or report missing client half.
        var rowOff = new InstalledRow(sourceEntry, null) { NativeModsDisabled = true };
        Assert.False(rowOff.MissingClientPayload);
        Assert.True(rowOff.ShowNativeModsWarning);
        Assert.Equal(RowAction.UpToDate, rowOff.Action);
        Assert.Equal("", rowOff.Problem);

        // Once deployed, the warning and Build button clear.
        var deployedEntry = sourceEntry with { ClientPayloadInstalled = true };
        var rowReady = new InstalledRow(deployedEntry, null) { NativeModsDisabled = false };
        Assert.False(rowReady.MissingClientPayload);
        Assert.False(rowReady.ShowNativeModsWarning);
        Assert.Equal(RowAction.UpToDate, rowReady.Action);
        Assert.Equal("", rowReady.Problem);
        Assert.Empty(ModsText.NativeModsNotice([deployedEntry], nativeModsEnabled: true));
    }

    [Fact]
    public async Task Preflight_warns_when_enabled_dual_side_mod_is_missing_its_LECE_client_half()
    {
        string dist130 = CreateSyntheticLeceDist("1.3.0");
        string clientDir = Path.Combine(_root, "Client");
        Directory.CreateDirectory(clientDir);

        var prevOverride = ClientLocator.BuildOverride;
        ClientLocator.BuildOverride = _ => "3.29.3d";
        try
        {
            var patcher = new LocalExile.Client.Waypoint.ClientPatcherBridge(allowSynthetic: true);
            var init = await NativeModsExtender.InstallAsync(_root, NativeModsReleases.StageLocalDirectory(dist130),
                ExtenderInstallMode.ProxyVersionDll, optedIn: true, isReleaseInstall: false, patcher);
            Assert.True(init.Succeeded);

            // Enabled server binary with nativeClient, but Client/Mods/loottools is absent.
            string binDir = Path.Combine(_root, "Mods", "Binaries", "loottools");
            Directory.CreateDirectory(binDir);
            File.WriteAllText(Path.Combine(binDir, "mod.json"), """
            { "id": "loottools", "name": "Loot Tools", "version": "1.0.0", "enabled": true,
              "nativeClient": { "required": false, "sdkVersionRange": ">=1.2.3 <2.0.0", "assembly": "loottools.Client.dll" } }
            """);

            var settings = new Settings();
            settings.SetNativeMods(new NativeModsPreference(true, nameof(ExtenderInstallMode.ProxyVersionDll)), _root);

            var logs = new List<string>();
            var plan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, logs.Add, patcher,
                listReleases: null, downloadAndStage: null);
            Assert.True(plan.Ok);
            Assert.NotNull(plan.Warning);
            Assert.Contains(L.Text("Some enabled LECE mods have no client half installed ({0}). Build or reinstall them in Mods so LECE can load them.", "Loot Tools"),
                plan.Warning!, StringComparison.Ordinal);
            Assert.Contains(logs, l => l.Contains("Loot Tools", StringComparison.Ordinal));

            // Deploy Client/Mods/loottools with mod.json + loottools.Client.dll -> warning clears.
            string clientModDir = Path.Combine(clientDir, "Mods", "loottools");
            Directory.CreateDirectory(clientModDir);
            File.Copy(Path.Combine(binDir, "mod.json"), Path.Combine(clientModDir, "mod.json"));
            File.WriteAllText(Path.Combine(clientModDir, "loottools.Client.dll"), "dll");

            var cleanPlan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, log: null, patcher,
                listReleases: null, downloadAndStage: null);
            Assert.True(cleanPlan.Ok);
            Assert.Null(cleanPlan.Warning);
        }
        finally
        {
            ClientLocator.BuildOverride = prevOverride;
        }
    }

    string CreateSyntheticLeceDist(string version)
    {
        string dir = Path.Combine(_root, "dist-" + version);
        Directory.CreateDirectory(Path.Combine(dir, "addresses"));
        File.WriteAllText(Path.Combine(dir, "LocalExile.ClientHost.dll"), "shim-" + version);
        File.WriteAllText(Path.Combine(dir, "version.dll"), "proxy-" + version);
        File.WriteAllText(Path.Combine(dir, "hostfxr.dll"), "hostfxr-" + version);
        File.WriteAllText(Path.Combine(dir, "coreclr.dll"), "coreclr-" + version);
        File.WriteAllText(Path.Combine(dir, "LocalExile.Client.Host.dll"), "host-" + version);
        File.WriteAllText(Path.Combine(dir, "LocalExile.Client.Host.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "addresses", "3.29.3d.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "version.txt"), version);
        return dir;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
