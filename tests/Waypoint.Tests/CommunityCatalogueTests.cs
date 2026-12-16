using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waypoint.Tests;

public class CommunityCatalogueTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", name + ".json"));

    [Fact]
    public void Lece_rows_share_identity_guards_and_bind_the_offer_to_client_metadata()
    {
        var snapshot = CommunityCatalogue.Parse(Fixture("lece"));
        Assert.Equal(3, snapshot.Mods.Count);
        var mod = Assert.Single(snapshot.Mods, m => m.Listing.HasNativeClient);
        var row = ModBrowser.ResolveCommunity(mod, null);
        Assert.True(row.RequiresNativeMods);
        Assert.Equal("orchard.Client.dll", row.NativeClient!.ClientAssembly);
        Assert.Contains("LECE", row.SearchText);
        Assert.Equal(L.Text("Community"), row.SourceBadge);
        ModBrowser.CheckOffer(ModBrowser.CommunityViewFor(mod, DateTimeOffset.Now), row, false, true);
        var changed = mod with { Listing = mod.Listing with { NativeClient = row.NativeClient with { Required = false } } };
        Assert.Throws<InvalidDataException>(() =>
            ModBrowser.CheckOffer(ModBrowser.CommunityViewFor(changed, DateTimeOffset.Now), row, false, true));

        var json = JsonNode.Parse(Fixture("lece"))!;
        json["leceV1"]![0]!["assetId"] = json["mods"]![0]!["assetId"]!.DeepClone();
        Assert.Throws<JsonException>(() => CommunityCatalogue.Parse(json.ToJsonString()));
        json["leceV1"] = json["mods"]!.DeepClone();
        Assert.Throws<JsonException>(() => CommunityCatalogue.Parse(json.ToJsonString()));
    }

    [Theory]
    [InlineData("rawAccess", "true")]
    [InlineData("assembly", "\"../foo.Client.dll\"")]
    [InlineData("required", "null")]
    [InlineData("supportedBuilds", "[]")]
    [InlineData("datPatchesCount", "1.5")]
    [InlineData("sdkVersionRange", "\"\"")]
    public void Rejects_invalid_lece_metadata(string key, string value)
    {
        var json = JsonNode.Parse(Fixture("lece"))!;
        json["leceV1"]![0]!["nativeClient"]![key] = JsonNode.Parse(value);
        Assert.Throws<JsonException>(() => CommunityCatalogue.Parse(json.ToJsonString()));
    }

    [Fact]
    public void Reads_root_and_collection_releases_without_merging_publishers()
    {
        var snapshot = CommunityCatalogue.Parse(Fixture("catalogue"));
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T12:00:00Z"), snapshot.GeneratedUtc);
        Assert.Equal(3, snapshot.Mods.Count);
        var root = snapshot.Mods[0];
        Assert.Equal(("sample-author/Orchard", 101L, 51L, 201L, 301L, new string('a', 64)),
            (root.Source.Key, root.RepositoryId, root.OwnerId, root.ReleaseId, root.AssetId, root.Sha256));
        Assert.Equal("", root.Listing.Path);
        Assert.False(root.Listing.IsProject);
        Assert.Equal("orchard-v1.0.0", root.Tag);
        Assert.Equal("orchard-1.0.0.zip", root.ZipName);
        Assert.Equal("Game", Assert.Single(root.Listing.Depends));
        Assert.Null(root.PublishedUtc);
        Assert.Equal(0L, root.ZipBytes);
        Assert.Null(root.DownloadCount);
        Assert.Equal("", root.Notes);
        Assert.Equal(root.Listing.Id, snapshot.Mods[2].Listing.Id);
        Assert.NotEqual(root.RepositoryId, snapshot.Mods[2].RepositoryId);
        var winterMod = snapshot.Mods[1];
        var winter = winterMod.Listing;
        Assert.True(winter.Listed && winter.IsProject && winter.HasSettings);
        Assert.Equal("mods/winter", winter.Path);
        Assert.False(ClientCompatibility.Fits(winter.ClientVersions, ReleaseVersion.Parse("0.8.0-beta")));
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T12:00:00Z"), winterMod.PublishedUtc);
        Assert.Equal(4096L, winterMod.ZipBytes);
        Assert.Equal(42L, winterMod.DownloadCount);
        Assert.Equal("Initial winter league release.", winterMod.Notes);
        var release = winterMod.ToRelease();
        Assert.Equal((winterMod.PublishedUtc, 4096L, 42L, "Initial winter league release."),
            (release.Published, release.ZipBytes, release.DownloadCount, release.Notes));
    }

    [Fact]
    public void Requires_every_v1_field_and_tolerates_new_display_metadata()
    {
        var snapshot = JsonNode.Parse(Fixture("catalogue"))!.AsObject();
        var first = snapshot["mods"]![0]!.AsObject();
        foreach (var target in new[] { snapshot, first })
        {
            foreach (var field in target.ToArray())
            {
                target.Remove(field.Key);
                Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
                target.Add(field.Key, field.Value);
            }
        }
        first["categories"] = new JsonArray("Gameplay");
        Assert.Equal(3, CommunityCatalogue.Parse(snapshot.ToJsonString()).Mods.Count);
        snapshot["mods"]![2]!["ownerId"] = 88;
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
    }

    [Fact]
    public void Allows_multiple_repositories_per_publisher_and_counts_unicode_scalars()
    {
        var snapshot = JsonNode.Parse(Fixture("catalogue"))!;
        var first = snapshot["mods"]![0]!;
        first["repository"] = "Sample-Team/Orchard";
        first["ownerId"] = 52;
        first["description"] = string.Concat(Enumerable.Repeat("\U0001F34E", 4096));
        Assert.Equal(3, CommunityCatalogue.Parse(snapshot.ToJsonString()).Mods.Count);
        first["description"] = first["description"]!.GetValue<string>() + "x";
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
    }

    [Fact]
    public void Checks_property_encoding_and_depth_even_for_unknown_fields()
    {
        string Extra(string field) => "{" + field + "," + Fixture("catalogue")[1..];
        string Nested(int n) => Extra("\"extra\":" + new string('[', n) + new string(']', n));
        Assert.Equal(3, CommunityCatalogue.Parse(Nested(63)).Mods.Count);
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Nested(64)));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Extra("\"\\ud800\":1")));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Extra("\"\\u0076ersion\":1")));
    }

    [Theory]
    [InlineData("\"\\ud800\"")]
    [InlineData("{\"nested\":1,\"nested\":2}")]
    [InlineData("NaN")]
    public void Rejects_malformed_extension_data(string value)
    {
        var data = "{\"extra\":" + value + "," + Fixture("catalogue")[1..];
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data));
    }

    [Fact]
    public void Rejects_invalid_snapshots_including_shared_contract_cases()
    {
        var data = Fixture("catalogue");
        foreach (var test in JsonNode.Parse(Fixture("rejections"))!.AsArray())
        {
            var snapshot = JsonNode.Parse(data)!;
            var target = test!["root"]!.GetValue<bool>() ? snapshot : snapshot["mods"]![0]!;
            target[test["field"]!.GetValue<string>()] = test["value"]?.DeepClone();
            Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
        }
        var duplicate = JsonNode.Parse(data)!;
        var mods = duplicate["mods"]!.AsArray();
        mods.Add(mods[1]!.DeepClone());
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(duplicate.ToJsonString()));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data.Replace("\"version\": 1,", "\"version\": 1, \"version\": 1,")));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data[..^5]));
    }

    [Fact]
    public async Task Validates_optional_release_metadata_and_fetch()
    {
        foreach (var optional in new[] { "publishedUtc", "zipBytes", "downloadCount", "notes" })
        {
            var snapshot = JsonNode.Parse(Fixture("catalogue"))!.AsObject();
            var second = snapshot["mods"]![1]!.AsObject();
            Assert.True(second.Remove(optional));
            Assert.Equal(3, CommunityCatalogue.Parse(snapshot.ToJsonString()).Mods.Count);
        }

        var boundary = JsonNode.Parse(Fixture("catalogue"))!;
        var first = boundary["mods"]![0]!;
        string maxNotes = string.Concat(Enumerable.Repeat("\U0001F34E", 4096));
        first["publishedUtc"] = "2026-12-15T00:00:00Z";
        first["zipBytes"] = 64L * 1024 * 1024;
        first["downloadCount"] = 0L;
        first["notes"] = maxNotes;
        var parsedBoundary = CommunityCatalogue.Parse(boundary.ToJsonString()).Mods[0];
        Assert.Equal(64L * 1024 * 1024, parsedBoundary.ZipBytes);
        Assert.Equal(0L, parsedBoundary.DownloadCount);
        Assert.Equal(maxNotes, parsedBoundary.Notes);

        first["downloadCount"] = long.MaxValue;
        Assert.Equal(long.MaxValue, CommunityCatalogue.Parse(boundary.ToJsonString()).Mods[0].DownloadCount);

        first["notes"] = maxNotes + "x";
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(boundary.ToJsonString()));

        using var notFoundClient = new HttpClient(new StubHandler(_ => new(HttpStatusCode.NotFound)));
        Assert.Null(await CommunityCatalogue.FetchAsync(notFoundClient));

        string raw = Fixture("catalogue");
        string? seenUrl = null;
        using var okClient = new HttpClient(new StubHandler(req =>
        {
            seenUrl = req.RequestUri?.AbsoluteUri;
            return new(HttpStatusCode.OK) { Content = new StringContent(raw) };
        }));
        var fetched = await CommunityCatalogue.FetchAsync(okClient);
        Assert.NotNull(fetched);
        Assert.Equal(CommunityCatalogue.DefaultUrl, seenUrl);
        Assert.Equal(raw, fetched!.Value.RawJson);
        Assert.Equal(42L, fetched.Value.Catalogue.Mods[1].DownloadCount);

        using var badClient = new HttpClient(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent("{bad") }));
        await Assert.ThrowsAnyAsync<JsonException>(() => CommunityCatalogue.FetchAsync(badClient));

        using var errClient = new HttpClient(new StubHandler(_ => new(HttpStatusCode.ServiceUnavailable)));
        await Assert.ThrowsAsync<HttpRequestException>(() => CommunityCatalogue.FetchAsync(errClient));

        using var hugeClient = new HttpClient(new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            r.Content.Headers.ContentLength = CommunityCatalogue.MaxSnapshotBytes + 1;
            return r;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => CommunityCatalogue.FetchAsync(hugeClient));

        // VersionRow preview truncation must not split a UTF-16 surrogate pair at index 300.
        var emojiMod = parsedBoundary with { Notes = new string('a', 299) + "\U0001F525tail" };
        var preview = new global::Waypoint.VersionRow(global::Waypoint.ModBrowser.ResolveCommunity(emojiMod, null), emojiMod.ToRelease()).Notes;
        Assert.Equal(new string('a', 299) + "…", preview);
        Assert.False(char.IsHighSurrogate(preview[^2]));
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
