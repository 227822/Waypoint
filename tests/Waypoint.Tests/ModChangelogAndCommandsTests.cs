using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waypoint.Tests;

public class ModChangelogAndCommandsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-mod-cc-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Command_parser_reads_objects_and_shorthands_ignores_malformed_and_caps_at_256()
    {
        Assert.Empty(ModCommandParser.Read(default));
        Assert.Empty(ModCommandParser.Read(JsonDocument.Parse("null").RootElement));
        Assert.Empty(ModCommandParser.Read(JsonDocument.Parse("{}").RootElement));

        using var doc = JsonDocument.Parse("""
        [
          "  /help  ",
          "",
          "   ",
          123,
          null,
          {},
          {"command": "  "},
          {"command": "/spawn", "description": "  Spawn item  ", "category": " Items ", "scope": " GM "},
          {"Command": "/stats", "Description": "Show stats", "Category": "Info", "Scope": "Player"}
        ]
        """);
        var parsed = ModCommandParser.Read(doc.RootElement);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(new ModCommand("/help"), parsed[0]);
        Assert.Equal(new ModCommand("/spawn", "Spawn item", "Items", "GM"), parsed[1]);
        Assert.Equal(new ModCommand("/stats", "Show stats", "Info", "Player"), parsed[2]);

        var many = new JsonArray(Enumerable.Range(0, 300).Select(i => JsonValue.Create($"/cmd{i}")).ToArray());
        using var cappedDoc = JsonDocument.Parse(many.ToJsonString());
        var capped = ModCommandParser.Read(cappedDoc.RootElement);
        Assert.Equal(ModCommandParser.MaxCommands, capped.Count);
        Assert.Equal("/cmd0", capped[0].Command);
        Assert.Equal("/cmd255", capped[255].Command);
    }

    [Fact]
    public void Command_parser_filters_categories_and_combines_without_duplicates()
    {
        ModCommand[] commands =
        [
            new("/give_item", "Grant an item to player", "Items", "GM"),
            new("/where", "Show current zone", "Navigation", "Player"),
            new("/clear_stash", "Empty stash tabs", "Items", "GM"),
        ];
        Assert.Equal(3, ModCommandParser.Filter(commands, "").Count);
        Assert.Equal(["Items", "Navigation"], ModCommandParser.Categories(commands));
        Assert.Single(ModCommandParser.Filter(commands, "stash"));
        Assert.Single(ModCommandParser.Filter(commands, "ZONE", "navigation"));
        Assert.Equal(2, ModCommandParser.Filter(commands, "gm", "Items").Count);
        Assert.Empty(ModCommandParser.Filter(commands, "stash", "Navigation"));

        var combined = ModCommandParser.Combine(
            [new ModCommand("/give_item"), new ModCommand("/local_only", "Local")],
            [new ModCommand("/give_item", "From repo", "Items", "GM"), new ModCommand("/repo_only", "Repo", "Misc", "Player")]);
        Assert.Equal(3, combined.Count);
        Assert.Equal(new ModCommand("/give_item", "From repo", "Items", "GM"), combined[0]);
        Assert.Equal("/local_only", combined[1].Command);
        Assert.Equal("/repo_only", combined[2].Command);
    }

    [Fact]
    public void Catalog_repository_community_and_cache_preserve_commands_with_backwards_compatibility()
    {
        string binaries = Path.Combine(_root, "Mods", "Binaries");
        string source = Path.Combine(_root, "Mods", "Source");
        Directory.CreateDirectory(Path.Combine(binaries, "alpha"));
        File.WriteAllText(Path.Combine(binaries, "alpha", "mod.json"), """
        {
          "id": "alpha",
          "version": "1.0.0",
          "commands": [
            "/alpha",
            {"command": "/alpha_gm", "description": "Admin toggle", "category": "Admin", "scope": "GM"}
          ]
        }
        """);
        File.WriteAllText(Path.Combine(binaries, "alpha", "alpha.dll"), "dll");
        Directory.CreateDirectory(Path.Combine(source, "beta"));
        File.WriteAllText(Path.Combine(source, "beta", "Beta.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(source, "beta", "mod.json"), """{"id":"beta","commands":["/beta"]}""");

        var snapshot = new RuntimeSnapshot(_root, "main", "", "", "", "", [], [], [], ModEnvironment: new(true, binaries, true));
        var entries = ModCatalog.Read(snapshot).ToDictionary(e => e.Id);
        Assert.Equal(2, entries["alpha"].Commands.Count);
        Assert.Equal("/alpha_gm", entries["alpha"].Commands[1].Command);
        Assert.Equal("GM", entries["alpha"].Commands[1].Scope);
        Assert.Equal("/beta", Assert.Single(entries["beta"].Commands).Command);

        var listings = ModRepository.ParseIndex("""
        {
          "version": 1,
          "mods": [
            {"id":"alpha","path":"mods/alpha","commands":[{"command":"/alpha","description":"Toggle","category":"General","scope":"Player"}]},
            {"id":"plain","path":"mods/plain"}
          ]
        }
        """);
        Assert.Equal(2, listings.Count);
        Assert.Equal("/alpha", Assert.Single(listings[0].Commands).Command);
        Assert.Empty(listings[1].Commands);

        string catalogueJson = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", "catalogue.json"));
        var catalogueNode = JsonNode.Parse(catalogueJson)!;
        catalogueNode["mods"]![0]!["commands"] = new JsonArray("/orchard", new JsonObject { ["command"] = "/orchard_info", ["scope"] = "Player" });
        var parsedCatalogue = CommunityCatalogue.Parse(catalogueNode.ToJsonString());
        Assert.Equal(2, parsedCatalogue.Mods[0].Listing.Commands.Count);
        Assert.Empty(parsedCatalogue.Mods[1].Listing.Commands);

        var cache = new ModViewCache(Path.Combine(_root, "cache"));
        var publisher = new ModPublisher(ModPublisher.OfficialRepositoryId, ModPublisher.OfficialOwnerId, ModSource.Official);
        var view = new ModRepositoryView(ModSource.Official, listings, new Dictionary<string, IReadOnlyList<ModRelease>>(), DateTimeOffset.UtcNow)
        {
            Publisher = publisher,
        };
        cache.SaveView(ModSource.Official, view);
        var loaded = cache.TryLoadView(ModSource.Official);
        Assert.NotNull(loaded);
        Assert.Equal("/alpha", Assert.Single(loaded!.Mods[0].Commands).Command);
        Assert.Empty(loaded.Mods[1].Commands);

        // Older cache entries without a "Commands" property still hydrate cleanly.
        string cacheFile = Directory.GetFiles(Path.Combine(_root, "cache"), "repo-*.json").Single();
        var rawCache = JsonNode.Parse(File.ReadAllText(cacheFile))!;
        foreach (var m in rawCache["Mods"]!.AsArray()) m!.AsObject().Remove("Commands");
        File.WriteAllText(cacheFile, rawCache.ToJsonString());
        var legacyLoaded = cache.TryLoadView(ModSource.Official);
        Assert.NotNull(legacyLoaded);
        Assert.Empty(legacyLoaded!.Mods[0].Commands);
    }

    [Fact]
    public void Changelog_markdown_parser_normalizes_headings_resolves_notes_summarizes_and_counts_updates()
    {
        string markdown = """
        # Changelog

        ## [Unreleased]
        - Future item

        ## [2.0.0] - 2026-12-14
        ### Added
        - **Major** overhaul of rewards
        ### Fixed
        - Crash on exit

        ## v1.5.0
        > Highlight note
        ```markdown
        ## 9.9.9
        Not a real release heading
        ```

        ### 1.4.8
        1. First numbered change
        """;

        var sections = ModChangelog.ParseChangelogMarkdown(markdown);
        Assert.Equal(3, sections.Count);
        Assert.False(sections.ContainsKey("9.9.9"));
        Assert.Contains("### Added", sections["2.0.0"]);
        Assert.Contains("Crash on exit", sections["2.0.0"]);
        Assert.Contains("> Highlight note", sections["1.5.0"]);
        Assert.Equal("1. First numbered change", sections["1.4.8"]);

        var v2 = new ModRelease("alpha", ReleaseVersion.Parse("2.0.0")!, "alpha-v2.0.0", "", "alpha-2.0.0.zip", "https://example.invalid/2.zip", 1024, new string('a', 64), null, Notes: "GitHub release body");
        var v15 = new ModRelease("alpha", ReleaseVersion.Parse("1.5.0")!, "alpha-v1.5.0", "", "alpha-1.5.0.zip", "https://example.invalid/15.zip", 1024, new string('b', 64), null, Notes: "   ");
        var v14 = new ModRelease("alpha", ReleaseVersion.Parse("1.4.8")!, "alpha-v1.4.8", "", "alpha-1.4.8.zip", "https://example.invalid/14.zip", 1024, new string('c', 64), null, Notes: "");
        var v10 = new ModRelease("alpha", ReleaseVersion.Parse("1.0.0")!, "alpha-v1.0.0", "", "alpha-1.0.0.zip", "https://example.invalid/10.zip", 1024, new string('d', 64), null, Notes: "");

        Assert.Equal("GitHub release body", ModChangelog.ResolveNotes(v2, sections));
        Assert.Equal(sections["1.5.0"], ModChangelog.ResolveNotes(v15, sections));
        Assert.Equal(sections["1.4.8"], ModChangelog.ResolveNotes(v14, sections));
        Assert.Equal("", ModChangelog.ResolveNotes(v10, sections));

        Assert.Equal("**Major** overhaul of rewards", ModChangelog.SummaryLine(sections["2.0.0"]));
        Assert.Equal("Highlight note", ModChangelog.SummaryLine(sections["1.5.0"]));
        Assert.Equal("First numbered change", ModChangelog.SummaryLine(sections["1.4.8"]));
        Assert.Equal("", ModChangelog.SummaryLine("### Heading only\n\n---"));

        string emojiLine = "- " + new string('x', 19) + "\U0001F525tail";
        string truncated = ModChangelog.SummaryLine(emojiLine, maxLength: 21);
        Assert.True(truncated.Length <= 21);
        Assert.EndsWith("…", truncated);
        Assert.False(char.IsHighSurrogate(truncated[^2]));

        var updates = ModChangelog.UpdatesSinceInstalled([v10, v2, v15, v14], ReleaseVersion.Parse("1.4.8"));
        Assert.Equal(["2.0.0", "1.5.0"], updates.Select(r => r.Version.ToString()).ToArray());
        Assert.Empty(ModChangelog.UpdatesSinceInstalled([v2, v15], null));
    }

    [Fact]
    public async Task Changelog_readers_handle_local_limits_and_remote_fallbacks()
    {
        string modDir = Path.Combine(_root, "local-mod");
        Directory.CreateDirectory(modDir);
        Assert.Equal("", ModCatalog.Changelog(modDir));
        File.WriteAllText(Path.Combine(modDir, "CHANGELOG.md"), "## 1.0.0\n- Hello");
        Assert.Contains("Hello", ModCatalog.Changelog(modDir));

        string hugeDir = Path.Combine(_root, "huge-mod");
        Directory.CreateDirectory(hugeDir);
        File.WriteAllText(Path.Combine(hugeDir, "CHANGELOG.md"), new string('a', 256 * 1024 + 1));
        Assert.Equal("", ModCatalog.Changelog(hugeDir));

        var listing = new ModListing("alpha", "Alpha", "", "", "2.0.0", "feature", false, "mods/alpha", [], false);
        using var okClient = new HttpClient(new StubHandler(req =>
        {
            Assert.EndsWith("/mods/alpha/CHANGELOG.md", req.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("## 2.0.0\n- Remote notes") };
        }));
        Assert.Contains("Remote notes", await ModRepository.ChangelogAsync(okClient, ModSource.Official, listing));

        using var notFoundClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Equal("", await ModRepository.ChangelogAsync(notFoundClient, ModSource.Official, listing));

        using var errorClient = new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline")));
        Assert.Equal("", await ModRepository.ChangelogAsync(errorClient, ModSource.Official, listing));
    }

    [Fact]
    public void Version_row_and_update_banner_expose_changelog_state_and_counts()
    {
        var installedEntry = new ModEntry("alpha", "1.0.0", "feature", [], true, "Loaded", "", "", "", "hash");
        var listing = new ModListing("alpha", "Alpha", "", "dev", "2.0.0", "feature", false, "mods/alpha", [], false);
        var v2 = new ModRelease("alpha", ReleaseVersion.Parse("2.0.0")!, "alpha-v2.0.0", "", "alpha-2.0.0.zip", "https://example.invalid/2.zip", 2048, new string('a', 64), null) { ReleaseId = 2, AssetId = 20 };
        var v15 = new ModRelease("alpha", ReleaseVersion.Parse("1.5.0")!, "alpha-v1.5.0", "", "alpha-1.5.0.zip", "https://example.invalid/15.zip", 2048, new string('b', 64), null) { ReleaseId = 15, AssetId = 150 };
        var v10 = new ModRelease("alpha", ReleaseVersion.Parse("1.0.0")!, "alpha-v1.0.0", "", "alpha-1.0.0.zip", "https://example.invalid/10.zip", 2048, new string('c', 64), null) { ReleaseId = 10, AssetId = 100 };

        var item = new BrowseItem(ModSource.Official, listing, v2, installedEntry) { Trust = ModTrust.Ready };
        var sections = ModChangelog.ParseChangelogMarkdown("## [2.0.0]\n- Added commands tab\n## [1.5.0]\n- Middle update");

        var latestRow = new VersionRow(item, v2, sections, IsLatest: true);
        Assert.True(latestRow.IsLatest);
        Assert.False(latestRow.IsInstalled);
        Assert.True(latestRow.HasChangelog);
        Assert.True(latestRow.IsExpanded);
        Assert.True(latestRow.ShowChangelog);
        Assert.Equal("Added commands tab", latestRow.Summary);
        Assert.Equal(L.Text("Latest"), latestRow.BadgeText);

        var installedRow = new VersionRow(item, v10, sections, IsLatest: false);
        Assert.False(installedRow.IsLatest);
        Assert.True(installedRow.IsInstalled);
        Assert.False(installedRow.HasChangelog);
        Assert.False(installedRow.IsExpanded);
        Assert.Equal(L.Text("Installed"), installedRow.BadgeText);

        var midRow = new VersionRow(item, v15, sections, IsLatest: false);
        Assert.True(midRow.HasChangelog);
        Assert.False(midRow.IsExpanded);
        midRow.IsExpanded = true;
        Assert.True(midRow.ShowChangelog);

        var compactRow = new VersionRow(item, v2, sections, IsLatest: true, AdvancedView: false);
        Assert.True(compactRow.ShowCompactRow);
        Assert.False(compactRow.ShowAdvancedRow);
        Assert.False(compactRow.ShowChangelog);

        var cmdRow = new CommandRow(new ModCommand("/hello", "Say hello", "General", "Player"));
        Assert.Equal("/hello", cmdRow.Command);
        Assert.Equal("Say hello", cmdRow.Description);

        string banner = ModsText.VersionsUpdateBanner(item, installedEntry, [v2, v15, v10]);
        Assert.Equal(L.Text("Update available: {0} → {1} ({2} newer version(s))", "1.0.0", "2.0.0", 2), banner);

        Assert.False(new Settings().AdvancedModdingUi);
        Assert.False(Settings.Saved("{}").AdvancedModdingUi);
        Assert.True(Settings.Saved("{\"AdvancedModdingUi\":true}").AdvancedModdingUi);
    }

    [Fact]
    public async Task Commands_and_changelog_harden_against_injection_oversized_streams_and_redos()
    {
        string longDesc = new string('d', ModCommandParser.MaxDescriptionLength - 1) + "\U0001F525tail";
        using var cmdDoc = JsonDocument.Parse($$"""
        [
          "/safe\n/injected",
          "/also\rbad",
          "/null\u0000byte",
          "{{new string('x', ModCommandParser.MaxCommandLength + 1)}}",
          {"command": "/ok", "description": "{{longDesc}}", "category": "{{new string('c', 100)}}", "scope": "{{new string('s', 100)}}"}
        ]
        """);
        var parsedCmds = ModCommandParser.Read(cmdDoc.RootElement);
        var okCmd = Assert.Single(parsedCmds);
        Assert.Equal("/ok", okCmd.Command);
        Assert.Equal(ModCommandParser.MaxDescriptionLength - 1, okCmd.Description.Length);
        Assert.False(char.IsHighSurrogate(okCmd.Description[^1]));
        Assert.Equal(ModCommandParser.MaxMetadataLength, okCmd.Category.Length);
        Assert.Equal(ModCommandParser.MaxMetadataLength, okCmd.Scope.Length);

        Assert.Empty(ModCommandParser.Combine([new ModCommand("/bad\ncmd")], null));

        // Cache rejects commands with embedded control characters.
        var cache = new ModViewCache(Path.Combine(_root, "cmd-cache"));
        var publisher = new ModPublisher(ModPublisher.OfficialRepositoryId, ModPublisher.OfficialOwnerId, ModSource.Official);
        var listing = new ModListing("alpha", "Alpha", "", "", "1.0.0", "feature", false, "mods/alpha", [], false)
        {
            Commands = [new ModCommand("/ok", "Valid")],
        };
        cache.SaveView(ModSource.Official, new ModRepositoryView(ModSource.Official, [listing], new Dictionary<string, IReadOnlyList<ModRelease>>(), DateTimeOffset.UtcNow)
        {
            Publisher = publisher,
        });
        string cacheFile = Directory.GetFiles(Path.Combine(_root, "cmd-cache"), "repo-*.json").Single();
        var rawCache = JsonNode.Parse(File.ReadAllText(cacheFile))!.AsObject();
        rawCache["Mods"]![0]!["Commands"]![0]!["Command"] = "/ok\n/evil";
        File.WriteAllText(cacheFile, rawCache.ToJsonString());
        Assert.Null(cache.TryLoadView(ModSource.Official));

        // Pathological heading line parses in linear time (no ReDoS) and BOM-prefixed markdown works.
        string pathological = "\uFEFF## [2.0.0]\n- BOM heading\n# a" + new string(' ', 10000) + "b\n## [1.0.0]\n- Fast";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var sections = ModChangelog.ParseChangelogMarkdown(pathological);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"ParseChangelogMarkdown took {sw.Elapsed}");
        Assert.Equal("- BOM heading", sections["2.0.0"]);
        Assert.Equal("- Fast", sections["1.0.0"]);

        // SummaryLine skips fenced code blocks.
        Assert.Equal("Real summary", ModChangelog.SummaryLine("```csharp\nvar x = 1;\n```\n- Real summary"));

        // Oversized chunked/unknown-Content-Length CHANGELOG.md is rejected safely.
        using var streamClient = new HttpClient(new StubHandler(_ =>
        {
            var payload = System.Text.Encoding.UTF8.GetBytes("## 1.0.0\n" + new string('a', ModChangelog.MaxMarkdownLength + 1024));
            var content = new PushStreamContent(payload);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        Assert.Equal("", await ModRepository.ChangelogAsync(streamClient, ModSource.Official, listing));
    }

    sealed class PushStreamContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data, 0, data.Length);
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
