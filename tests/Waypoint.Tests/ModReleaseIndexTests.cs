using System.Net;
using System.Security.Cryptography;
using Waypoint;

namespace Waypoint.Tests;

public sealed class ModReleaseIndexTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-rel-idx-" + Guid.NewGuid().ToString("N"));
    static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
    static readonly string PngSha = Convert.ToHexStringLower(SHA256.HashData(Png));
    static readonly string SampleSha = new('a', 64);

    sealed class StubGitHub(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(reply(request.RequestUri.AbsoluteUri));
        }
    }

    static string OfficialReleaseIndex(long repoId = ModPublisher.OfficialRepositoryId, long ownerId = ModPublisher.OfficialOwnerId, string repo = "LocalExile/LocalExile-Mods") =>
        $$"""
        {
          "version": 1,
          "generatedUtc": "2026-12-15T20:00:00Z",
          "repository": "{{repo}}",
          "repositoryId": {{repoId}},
          "ownerId": {{ownerId}},
          "icons": { "zoom": "{{PngSha}}" },
          "releases": [
            {
              "id": "zoom",
              "version": "1.2.0",
              "tag": "zoom-v1.2.0",
              "releaseId": 5001,
              "assetId": 6001,
              "zipName": "zoom-1.2.0.zip",
              "zipBytes": 4096,
              "sha256": "{{SampleSha}}",
              "hashAssetId": 0,
              "publishedUtc": "2026-12-10T10:00:00Z",
              "notes": "Zoom 1.2.0",
              "downloadCount": 120
            },
            {
              "id": "zoom",
              "version": "1.1.0",
              "tag": "zoom-v1.1.0",
              "releaseId": 5000,
              "assetId": 6000,
              "zipName": "zoom-1.1.0.zip",
              "zipBytes": 3900,
              "sha256": "{{new string('b', 64)}}",
              "hashAssetId": 0,
              "publishedUtc": "2026-12-01T10:00:00Z",
              "notes": "Zoom 1.1.0",
              "downloadCount": 80
            }
          ]
        }
        """;

    [Fact]
    public void Community_lece_requires_matching_client_payload_and_rejects_raw_access()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "orchard")).FullName;
        var mod = CommunityCatalogue.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", "lece.json")))
            .Mods.Single(m => m.Listing.HasNativeClient);
        var client = mod.Listing.NativeClient!;
        var manifestPath = Path.Combine(folder, "mod.json");
        var assembly = Path.Combine(folder, client.ClientAssembly!);
        const string manifest = """
            {"id":"orchard","version":"1.0.0","nativeClient":{"required":true,"sdkVersionRange":">=1.6.0 <2.0.0",
            "supportedBuilds":["3.29.3d","3.29.3c"],"assembly":"orchard.Client.dll"}}
            """;
        File.WriteAllText(manifestPath, manifest);
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(assembly, "not a managed library");
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.Copy(typeof(ModRepository).Assembly.Location, assembly, true);
        Assert.False(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder));
        var audit = Launcher.Core.NativeMods.NativeModsClientStore.AuditPackage(folder, _root, allowRawAccess: false, allowConflicts: false);
        Assert.True(audit.HasNativeClient);
        Assert.False(audit.RawAccessRequested);
        Assert.Empty(audit.Validation.Errors);
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client with { Required = false }));
        File.WriteAllText(manifestPath, manifest.Replace("\"required\":true", "\"required\":true,\"rawAccess\":true"));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(manifestPath, manifest.Replace("\"required\":true", "\"required\":true,\"RawAccess\":true,\"rawAccess\":false"));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(manifestPath, manifest.Replace("\"required\":true", "\"required\":true,\"ReplacesCount\":0"));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(manifestPath, manifest.Replace("\"required\":true", "\"required\":true,\"bundleFile\":\"mod.json\""));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(manifestPath, manifest.Replace("\"required\":true", "\"required\":true,\"bundleFile\":\"orchard.Client.dll\""));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, client));
        File.WriteAllText(manifestPath, manifest.Replace(",\"assembly\":\"orchard.Client.dll\"", ""));
        var assets = client with { HasClientAssembly = false, ClientAssembly = null };
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, assets));
        File.Delete(assembly);
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder, assets));
        Directory.CreateDirectory(Path.Combine(folder, "client"));
        File.WriteAllText(Path.Combine(folder, "client", "test.txt"), "sample");
        Assert.False(ModRepository.HasDisallowedCommunityClientPayload(folder, assets));
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(folder));
    }

    [Fact]
    public async Task Official_static_release_index_uses_zero_github_api_calls()
    {
        var stub = new StubGitHub(url => url switch
        {
            "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/releases.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent(OfficialReleaseIndex()) },
            "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/mods.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"version":1,"mods":[{"id":"zoom","name":"Zoom","path":"mods/zoom","version":"1.2.0"}]}""") },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, ModSource.Official, tryStaticReleaseIndex: true);

        Assert.True(view.FromStaticSnapshot);
        Assert.True(view.HistoryComplete);
        Assert.True(view.Publisher!.Official);
        Assert.Equal(200L, view.TotalDownloads("zoom"));
        Assert.Equal("https://github.com/LocalExile/LocalExile-Mods/releases/download/zoom-v1.2.0/zoom-1.2.0.zip", view.Releases["zoom"].ZipUrl);
        Assert.Equal(PngSha, view.IconHashes!["zoom"]);
        Assert.DoesNotContain(stub.Urls, u => u.Contains("api.github.com", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Spoofed_official_release_index_is_rejected_and_falls_back_to_api()
    {
        var stub = new StubGitHub(url => url switch
        {
            "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/releases.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent(OfficialReleaseIndex(repoId: 999, ownerId: 888)) },
            "https://api.github.com/repos/LocalExile/LocalExile-Mods" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"id":1449354012,"private":false,"full_name":"LocalExile/LocalExile-Mods","owner":{"id":349515513,"login":"LocalExile"}}""") },
            "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/mods.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""") },
            "https://api.github.com/repos/LocalExile/LocalExile-Mods/releases?per_page=100" =>
                new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        Assert.Throws<InvalidDataException>(() => ModRepository.ParseReleaseIndex(OfficialReleaseIndex(repoId: 999, ownerId: 888), ModSource.Official));
        var view = await ModRepository.ReadAsync(client, ModSource.Official, tryStaticReleaseIndex: true);
        Assert.False(view.FromStaticSnapshot);
        Assert.True(view.Publisher!.Official);
        Assert.Contains(stub.Urls, u => u.Contains("api.github.com/repos/LocalExile/LocalExile-Mods"));
    }

    [Fact]
    public async Task Third_party_static_release_index_must_match_verified_publisher_and_skips_release_pagination()
    {
        var source = new ModSource("alice", "mods");
        var stub = new StubGitHub(url => url switch
        {
            "https://api.github.com/repos/alice/mods" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"id":701,"private":false,"full_name":"alice/mods","owner":{"id":801,"login":"alice"}}""") },
            "https://raw.githubusercontent.com/alice/mods/main/mods.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""") },
            "https://raw.githubusercontent.com/alice/mods/main/releases.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent(OfficialReleaseIndex(repoId: 701, ownerId: 801, repo: "alice/mods")) },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, source, tryStaticReleaseIndex: true);
        Assert.True(view.FromStaticSnapshot);
        Assert.Equal(701L, view.Publisher!.RepositoryId);
        Assert.Single(view.Releases);
        Assert.DoesNotContain(stub.Urls, u => u.Contains("/releases?per_page=", StringComparison.Ordinal));

        // Mismatched repositoryId/ownerId in third-party releases.json must be rejected and fall back to the Releases API.
        var mismatchStub = new StubGitHub(url => url switch
        {
            "https://api.github.com/repos/alice/mods" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"id":701,"private":false,"full_name":"alice/mods","owner":{"id":801,"login":"alice"}}""") },
            "https://raw.githubusercontent.com/alice/mods/main/mods.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""") },
            "https://raw.githubusercontent.com/alice/mods/main/releases.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent(OfficialReleaseIndex(repoId: 999, ownerId: 801, repo: "alice/mods")) },
            "https://api.github.com/repos/alice/mods/releases?per_page=100" =>
                new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            _ => new(HttpStatusCode.NotFound),
        });
        using var mismatchClient = new HttpClient(mismatchStub);
        var fallback = await ModRepository.ReadAsync(mismatchClient, source, tryStaticReleaseIndex: true);
        Assert.False(fallback.FromStaticSnapshot);
        Assert.Contains(mismatchStub.Urls, u => u.Contains("/releases?per_page=100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Icon_hashes_skip_unchanged_downloads_and_remove_deleted_icons_without_http()
    {
        string iconPath = Path.Combine(_root, "zoom.png");
        string absentPath = Path.Combine(_root, "plain.png");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(iconPath, Png);
        File.WriteAllBytes(absentPath, Png);

        var stub = new StubGitHub(_ => throw new Exception("No HTTP request expected"));
        using var client = new HttpClient(stub);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal) { ["zoom"] = PngSha };

        var zoomListing = new ModListing("zoom", "Zoom", "", "a", "1.0.0", "feature", false, "mods/zoom", [], false);
        var plainListing = new ModListing("plain", "Plain", "", "a", "1.0.0", "feature", false, "mods/plain", [], false);

        Assert.False(await ModRepository.RefreshIconAsync(client, ModSource.Official, zoomListing, iconPath, hashes));
        Assert.True(await ModRepository.RefreshIconAsync(client, ModSource.Official, plainListing, absentPath, hashes));
        Assert.False(File.Exists(absentPath));
        Assert.Empty(stub.Urls);
    }

    [Fact]
    public async Task Targeted_tag_lookup_and_single_layout_paths_work_cleanly()
    {
        var single = new ModListing("orchard", "Orchard", "", "a", "1.0.0", "script", false, "", [], false);
        var source = new ModSource("sample-author", "Orchard");
        Assert.Equal("https://github.com/sample-author/Orchard/tree/main", source.ModPage(single));

        var stub = new StubGitHub(url => url switch
        {
            "https://raw.githubusercontent.com/sample-author/Orchard/main/README.md" =>
                new(HttpStatusCode.OK) { Content = new StringContent("# Orchard") },
            "https://api.github.com/repos/sample-author/Orchard/releases/tags/orchard-v1.0.0" =>
                new(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":201,"tag_name":"orchard-v1.0.0","draft":false,"prerelease":false,"assets":[{"id":301,"name":"orchard-1.0.0.zip","browser_download_url":"https://github.com/sample-author/Orchard/releases/download/orchard-v1.0.0/orchard-1.0.0.zip","size":123,"digest":"sha256:{{SampleSha}}"}]}"""),
                },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        Assert.Equal("# Orchard", await ModRepository.ReadmeAsync(client, source, single));
        var release = await ModRepository.ReadReleaseByTagAsync(client, source, "orchard-v1.0.0");
        Assert.NotNull(release);
        Assert.Equal(201L, release!.ReleaseId);
        Assert.Equal(301L, release.AssetId);
        Assert.Equal(SampleSha, release.Sha256);
        Assert.Null(await ModRepository.ReadReleaseByTagAsync(client, source, "missing-v9.9.9"));
    }

    [Fact]
    public void Latest_only_community_origin_evaluation_allows_upgrades_while_catching_tampering()
    {
        var source = new ModSource("sample-author", "Orchard");
        var publisher = new ModPublisher(101, 51, source);
        var mod1 = new CommunityMod(source, 101, 51,
            new("orchard", "Orchard", "", "Author", "1.0.0", "script", false, "", [], false, ["0.8.0-beta"]),
            201, 301, new string('a', 64));
        var mod2 = mod1 with
        {
            Listing = mod1.Listing with { Version = "1.1.0" },
            ReleaseId = 202,
            AssetId = 302,
            Sha256 = new string('b', 64),
        };
        var installedOrigin = new ModOrigin(1, ModOrigins.ServerKey(_root), "orchard", "1.0.0", "Binaries", "manual",
            publisher, ReleaseEvidence.From(mod1.ToRelease()));
        var installed = new ModEntry("orchard", "1.0.0", "script", [], true, "Gateway stopped", "", "", "", "fp")
        {
            Origin = installedOrigin,
        };

        // Same version with matching evidence -> Ready (Installed).
        var same = ModBrowser.ResolveCommunity(mod1, installed);
        Assert.Equal(ModTrust.Ready, same.Trust);
        Assert.Equal(ModOffer.Installed, same.Offer);

        // Same version with mutated asset ID -> caught as ReleaseChanged.
        var tampered = ModBrowser.ResolveCommunity(mod1 with { AssetId = 999 }, installed);
        Assert.Equal(ModTrust.ReleaseChanged, tampered.Trust);

        // Newer version from same publisher -> Ready (Update), even though v1 catalogue is latest-only.
        var upgrade = ModBrowser.ResolveCommunity(mod2, installed);
        Assert.Equal(ModTrust.Ready, upgrade.Trust);
        Assert.Equal(ModOffer.Update, upgrade.Offer);

        // Publisher transfer (different OwnerId) -> PublisherChanged.
        var transferred = ModBrowser.ResolveCommunity(mod2 with { OwnerId = 999 }, installed);
        Assert.Equal(ModTrust.PublisherChanged, transferred.Trust);

        // Installed version newer than a lagging single-release community snapshot -> Unavailable (never ReleaseChanged / NeedsChoice).
        var installedNewer = installed with
        {
            Version = "1.2.0",
            Origin = installedOrigin with { Version = "1.2.0", Release = ReleaseEvidence.From(mod2.ToRelease()) },
        };
        var lagging = ModBrowser.ResolveCommunity(mod1, installedNewer);
        Assert.Equal(ModTrust.Unavailable, lagging.Trust);
        Assert.False(lagging.NeedsChoice);

        // Unparseable version ("0") missing from single-release community snapshot -> ReleaseChanged, and NeedsChoice stays false (cannot wipe Release to null).
        var unversioned = installed with
        {
            Version = "0",
            Origin = installedOrigin with { Version = "0" },
        };
        var unversionedItem = ModBrowser.ResolveCommunity(mod2, unversioned);
        Assert.Equal(ModTrust.ReleaseChanged, unversionedItem.Trust);
        Assert.False(unversionedItem.NeedsChoice);

        // Configured repository's ReleaseChanged/PublisherChanged prevents a Community listing from offering an update or hiding the warning.
        var configuredView = new ModRepositoryView(source, [mod2.Listing],
            new Dictionary<string, IReadOnlyList<ModRelease>>(StringComparer.Ordinal)
            {
                ["orchard"] = [mod2.ToRelease(), mod1.ToRelease() with { AssetId = 999 }],
            }, DateTimeOffset.Now) { Publisher = publisher };
        var configuredTampered = ModBrowser.Resolve(source, configuredView, mod2.Listing, installed);
        Assert.Equal(ModTrust.ReleaseChanged, configuredTampered.Trust);
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        var offers = ModBrowser.ResolveOffers([configuredTampered, upgrade], problems);
        Assert.Empty(offers);
        Assert.True(problems.ContainsKey("orchard"));
        Assert.Equal(ModTrust.ReleaseChanged, ModBrowser.FindConfiguredTrustProblem([configuredView], installed, mod2.RepositoryId, "orchard"));

        // Configured repository replaced at the same URL with a new RepositoryId -> PublisherChanged still blocks lagging community listing carrying the old RepositoryId.
        var replacedConfiguredView = new ModRepositoryView(source, [mod2.Listing],
            new Dictionary<string, IReadOnlyList<ModRelease>>(StringComparer.Ordinal)
            {
                ["orchard"] = [mod2.ToRelease()],
            }, DateTimeOffset.Now) { Publisher = new ModPublisher(9999, 51, source) };
        Assert.Equal(ModTrust.PublisherChanged, ModBrowser.FindConfiguredTrustProblem([replacedConfiguredView], installed, mod2.RepositoryId, "orchard"));

        // Community catalogue cannot be removed as a user repository.
        Assert.Empty(ModBrowser.RemovalKeys(ModSource.Community, [ModSource.Official, ModSource.Community, source], s => s.CacheKey, aliases: true));

        // CheckOffer works with latestOnly: true for a valid community upgrade and rejects mismatched release evidence.
        var communityView = ModBrowser.CommunityViewFor(mod2, DateTimeOffset.Now);
        ModBrowser.CheckOffer(communityView, upgrade, choose: false, latestOnly: true);
        Assert.Throws<InvalidDataException>(() => ModBrowser.CheckOffer(ModBrowser.CommunityViewFor(mod2 with { AssetId = 777 }, DateTimeOffset.Now), upgrade, choose: false, latestOnly: true));
    }

    [Fact]
    public void Disk_view_cache_round_trips_views_and_community_snapshots()
    {
        var cache = new ModViewCache(Path.Combine(_root, "mod-cache"));
        var parsed = ModRepository.ParseReleaseIndex(OfficialReleaseIndex(), ModSource.Official);
        var view = new ModRepositoryView(ModSource.Official, [new("zoom", "Zoom", "", "a", "1.2.0", "feature", false, "mods/zoom", [], false)],
            parsed.History, DateTimeOffset.UtcNow)
        {
            Publisher = parsed.Publisher,
            FromStaticSnapshot = true,
            IconHashes = parsed.IconHashes,
        };
        cache.SaveView(ModSource.Official, view);

        var loaded = cache.TryLoadView(ModSource.Official);
        Assert.NotNull(loaded);
        Assert.True(loaded!.FromStaticSnapshot);
        Assert.True(loaded.LoadedFromDisk);
        Assert.True(loaded.Publisher!.Official);
        Assert.Equal(200L, loaded.TotalDownloads("zoom"));
        Assert.Equal(5001L, loaded.Releases["zoom"].ReleaseId);
        Assert.Equal(6001L, loaded.Releases["zoom"].AssetId);
        Assert.Equal(SampleSha, loaded.Releases["zoom"].Sha256);
        Assert.Equal(PngSha, loaded.IconHashes!["zoom"]);

        string catalogueJson = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", "catalogue.json"));
        var now = DateTimeOffset.UtcNow;
        cache.SaveCommunity(catalogueJson, now);
        var community = cache.TryLoadCommunity();
        Assert.NotNull(community);
        Assert.Equal(3, community!.Value.Catalogue.Mods.Count);
        cache.RemoveCommunity();
        Assert.Null(cache.TryLoadCommunity());

        // Each corrupt nested field in ModViewCache.TryLoadView must independently return null without throwing NRE.
        string corruptViewFile = Directory.GetFiles(Path.Combine(_root, "mod-cache"), "repo-*.json").Single();
        string validPublisher = """{"repositoryId":1449354012,"ownerId":349515513,"source":{"owner":"LocalExile","name":"LocalExile-Mods","branch":"main"}}""";
        string[] corruptPayloads =
        [
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{"repositoryId":1449354012,"ownerId":349515513,"source":null},"mods":[],"history":{}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{"repositoryId":1449354012,"ownerId":349515513,"source":{"owner":"LocalExile","name":"LocalExile-Mods","branch":null}},"mods":[],"history":{}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[null],"history":{}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[],"history":{"zoom":null}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[],"history":{"zoom":[null]}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[],"history":{"zoom":[{"id":"zoom","version":{"major":1,"minor":0,"patch":0,"prerelease":null},"tag":"zoom-v1.0.0","page":"","zipName":"zoom-1.0.0.zip","zipUrl":"https://github.com/LocalExile/LocalExile-Mods/releases/download/zoom-v1.0.0/zoom-1.0.0.zip","zipBytes":10,"sha256":null,"hashUrl":null,"notes":""}]}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[],"history":{"zoom":[{"id":"zoom","version":{"major":1,"minor":0,"patch":0,"prerelease":""},"tag":"zoom-v1.0.0","page":"","zipName":"../../evil.zip","zipUrl":"https://github.com/LocalExile/LocalExile-Mods/releases/download/zoom-v1.0.0/zoom-1.0.0.zip","zipBytes":10,"sha256":null,"hashUrl":null,"notes":""}]}}""",
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{{{validPublisher}}},"mods":[],"history":{"zoom":[{"id":"zoom","version":{"major":1,"minor":0,"patch":0,"prerelease":""},"tag":"zoom-v1.0.0","page":"","zipName":"zoom-1.0.0.zip","zipUrl":"https://evil.example/zoom-1.0.0.zip","zipBytes":10,"sha256":null,"hashUrl":null,"notes":""}]}}""",
        ];
        foreach (string payload in corruptPayloads)
        {
            File.WriteAllText(corruptViewFile, payload);
            Assert.Null(cache.TryLoadView(ModSource.Official));
        }

        cache.RemoveView(ModSource.Official);
        Assert.False(File.Exists(corruptViewFile));
    }

    [Fact]
    public async Task Staging_guards_reject_unsafe_download_filenames_and_undeclared_community_client_payloads()
    {
        var unsafeRelease = new ModRelease("zoom", ReleaseVersion.Parse("1.0.0")!, "zoom-v1.0.0", "", "../../evil.zip",
            "https://github.com/a/b/releases/download/zoom-v1.0.0/zoom-1.0.0.zip", 10, SampleSha, null);
        using var neverCalled = new HttpClient(new StubGitHub(_ => throw new Exception("HTTP must not be called")));
        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.DownloadReleaseAsync(neverCalled, unsafeRelease, null, default));

        // Clean server-only package is allowed.
        string cleanDir = Path.Combine(_root, "pkg-clean");
        Directory.CreateDirectory(cleanDir);
        File.WriteAllText(Path.Combine(cleanDir, "mod.json"), """{"id":"demo","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(cleanDir, "demo.dll"), "stub");
        Assert.False(ModRepository.HasDisallowedCommunityClientPayload(cleanDir));

        // Undeclared Client/ directory is rejected.
        string clientDir = Path.Combine(_root, "pkg-client-dir");
        Directory.CreateDirectory(Path.Combine(clientDir, "Client"));
        File.WriteAllText(Path.Combine(clientDir, "mod.json"), """{"id":"demo","version":"1.0.0"}""");
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(clientDir));

        // Undeclared *.Client.dll is rejected.
        string clientDll = Path.Combine(_root, "pkg-client-dll");
        Directory.CreateDirectory(clientDll);
        File.WriteAllText(Path.Combine(clientDll, "mod.json"), """{"id":"demo","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(clientDll, "Demo.Client.dll"), "stub");
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(clientDll));

        // Malformed nativeClient property in mod.json is rejected.
        string malformedNc = Path.Combine(_root, "pkg-malformed-nc");
        Directory.CreateDirectory(malformedNc);
        File.WriteAllText(Path.Combine(malformedNc, "mod.json"), """{"id":"demo","version":"1.0.0","nativeClient":"yes"}""");
        Assert.True(ModRepository.HasDisallowedCommunityClientPayload(malformedNc));
    }

    [Fact]
    public void Release_index_rejects_prereleases_and_clamps_surrogate_pairs_safely()
    {
        string surrogateBoundary = new string('x', 4095) + "\U0001F525" + "tail";
        string clamped = ModRepository.ClampNotes(surrogateBoundary);
        Assert.Equal(4095, clamped.Length);
        Assert.False(char.IsHighSurrogate(clamped[^1]));

        string withPrerelease = $$"""
        {
          "version": 1,
          "generatedUtc": "2026-12-15T20:00:00Z",
          "repository": "LocalExile/LocalExile-Mods",
          "repositoryId": {{ModPublisher.OfficialRepositoryId}},
          "ownerId": {{ModPublisher.OfficialOwnerId}},
          "releases": [
            {
              "id": "zoom",
              "version": "1.3.0-beta",
              "tag": "zoom-v1.3.0-beta",
              "releaseId": 5002,
              "assetId": 6002,
              "zipName": "zoom-1.3.0-beta.zip",
              "zipBytes": 4096,
              "sha256": "{{SampleSha}}"
            },
            {
              "id": "zoom",
              "version": "1.2.0",
              "tag": "zoom-v1.2.0",
              "releaseId": 5001,
              "assetId": 6001,
              "zipName": "zoom-1.2.0.zip",
              "zipBytes": 4096,
              "sha256": "{{SampleSha}}"
            }
          ]
        }
        """;
        var parsed = ModRepository.ParseReleaseIndex(withPrerelease, ModSource.Official);
        Assert.Equal("1.2.0", Assert.Single(parsed.History["zoom"]).Version.ToString());
    }

    [Fact]
    public async Task ReadAsync_through_github_handler_records_rate_limit_on_page_one_and_partial_on_page_two()
    {
        var now = new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
        var reset = now.AddMinutes(20);
        var stub = new StubGitHub(url => url switch
        {
            "https://api.github.com/repos/alice/mods" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"id":701,"private":false,"full_name":"alice/mods","owner":{"id":801,"login":"alice"}}""") },
            "https://raw.githubusercontent.com/alice/mods/main/mods.json" =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""") },
            "https://api.github.com/repos/alice/mods/releases?per_page=100" =>
                CreatePageOne(),
            "https://api.github.com/repos/alice/mods/releases?per_page=100&page=2" =>
                CreateRateLimit403(),
            _ => new(HttpStatusCode.NotFound),
        });
        HttpResponseMessage CreatePageOne()
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""[{"id":201,"tag_name":"zoom-v1.0.0","draft":false,"prerelease":false,"assets":[{"id":301,"name":"zoom-1.0.0.zip","browser_download_url":"https://github.com/alice/mods/releases/download/zoom-v1.0.0/zoom-1.0.0.zip","size":123,"digest":"sha256:{{SampleSha}}"}]}]"""),
            };
            r.Headers.Add("Link", "<https://api.github.com/repos/alice/mods/releases?per_page=100&page=2>; rel=\"next\"");
            return r;
        }
        HttpResponseMessage CreateRateLimit403()
        {
            var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"API rate limit exceeded"}""") };
            r.Headers.Add("X-RateLimit-Remaining", "0");
            r.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString());
            return r;
        }
        var tracker = new GitHubRateLimit();
        using var client = new HttpClient(new GitHubHttpHandler(stub, () => null, tracker, cache: null, clock: () => now));
        var view = await ModRepository.ReadAsync(client, new ModSource("alice", "mods"), tryStaticReleaseIndex: false);
        Assert.False(view.HistoryComplete);
        Assert.True(view.PartialHistory);
        Assert.Equal(reset, view.RateLimitedUntil);
        Assert.Single(view.Releases);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
