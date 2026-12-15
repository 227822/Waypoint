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
        Assert.True(loaded.Publisher!.Official);
        Assert.Equal(200L, loaded.TotalDownloads("zoom"));
        Assert.Equal(PngSha, loaded.IconHashes!["zoom"]);

        string catalogueJson = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", "catalogue.json"));
        var now = DateTimeOffset.UtcNow;
        cache.SaveCommunity(catalogueJson, now);
        var community = cache.TryLoadCommunity();
        Assert.NotNull(community);
        Assert.Equal(3, community!.Value.Catalogue.Mods.Count);

        // Corrupt cached view JSON with null nested fields must return null cleanly instead of throwing NRE.
        string corruptViewFile = Directory.GetFiles(Path.Combine(_root, "mod-cache"), "repo-*.json").Single();
        File.WriteAllText(corruptViewFile,
            $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{"repositoryId":1449354012,"ownerId":349515513,"source":null},"mods":[null],"history":{"zoom":null}}""");
        Assert.Null(cache.TryLoadView(ModSource.Official));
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
            }
          ]
        }
        """;
        var parsed = ModRepository.ParseReleaseIndex(withPrerelease, ModSource.Official);
        Assert.Empty(parsed.History);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
