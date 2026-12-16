using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waypoint.Tests;

public class ModCompatibilityTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-mod-compat-" + Guid.NewGuid().ToString("N"));

    static ModEntry Entry(
        string id,
        bool enabled = true,
        string[]? depends = null,
        IReadOnlyDictionary<string, string>? dependencyReasons = null,
        IReadOnlyList<ModRelation>? recommended = null,
        IReadOnlyList<ModRelation>? incompatibleWith = null,
        IReadOnlyList<ModRelation>? overlapsWith = null,
        string name = "") =>
        new(id, "1.0.0", "feature", depends ?? [], enabled, "Not checked", "", "", "", "hash-" + id, name)
        {
            DependencyReasons = dependencyReasons ?? ModRelationParser.EmptyReasons,
            Recommended = recommended ?? [],
            IncompatibleWith = incompatibleWith ?? [],
            OverlapsWith = overlapsWith ?? [],
        };

    static ModListing Listing(
        string id,
        string[]? depends = null,
        IReadOnlyDictionary<string, string>? dependencyReasons = null,
        IReadOnlyList<ModRelation>? recommended = null,
        IReadOnlyList<ModRelation>? incompatibleWith = null,
        IReadOnlyList<ModRelation>? overlapsWith = null,
        string name = "") =>
        new(id, name.Length > 0 ? name : id, "", "author", "1.0.0", "feature", false, "mods/" + id, depends ?? [], false)
        {
            DependencyReasons = dependencyReasons ?? ModRelationParser.EmptyReasons,
            Recommended = recommended ?? [],
            IncompatibleWith = incompatibleWith ?? [],
            OverlapsWith = overlapsWith ?? [],
        };

    [Fact]
    public void Parser_handles_strings_objects_aliases_dedup_self_and_caps()
    {
        string longReason = new string('a', 299) + "\U0001F525tail";
        using var doc = JsonDocument.Parse($$"""
            {
              "mixed": [
                "alpha",
                { "id": "ALPHA", "reason": "duplicate ignored" },
                { "id": "self-mod", "reason": "self ignored" },
                { "id": "../escape", "reason": "invalid id ignored" },
                { "id": "beta", "reason": "  Primary reason  " },
                { "id": "gamma", "note": "Fallback note" },
                { "id": "delta", "reason": "{{longReason}}" },
                123,
                null
              ],
              "notArray": "bad"
            }
            """);

        var parsed = ModRelationParser.Read(doc.RootElement.GetProperty("mixed"), "SELF-MOD");
        Assert.Equal(4, parsed.Count);
        Assert.Equal(new ModRelation("alpha", ""), parsed[0]);
        Assert.Equal(new ModRelation("beta", "Primary reason"), parsed[1]);
        Assert.Equal(new ModRelation("gamma", "Fallback note"), parsed[2]);
        Assert.Equal("delta", parsed[3].Id);
        Assert.Equal(299, parsed[3].Reason.Length);
        Assert.False(char.IsHighSurrogate(parsed[3].Reason[^1]));

        Assert.Empty(ModRelationParser.Read(doc.RootElement.GetProperty("notArray"), "self-mod"));
        Assert.Empty(ModRelationParser.Read(default, "self-mod"));

        var tooMany = new JsonArray(Enumerable.Range(0, 80).Select(i => (JsonNode)JsonValue.Create($"mod-{i}")!).ToArray());
        using var manyDoc = JsonDocument.Parse(tooMany.ToJsonString());
        Assert.Equal(64, ModRelationParser.Read(manyDoc.RootElement, "other").Count);
    }

    [Fact]
    public void Parser_reads_dependency_reasons_and_optional_depends_alias()
    {
        using var doc = JsonDocument.Parse("""
            {
              "optionalDepends": ["helper", { "id": "extra", "note": "Adds UI panels" }],
              "dependencyReasons": {
                "corelib": "  Shared event bus  ",
                "../bad": "ignored",
                "empty": "   ",
                "num": 42
              }
            }
            """);

        var rec = ModRelationParser.ReadRecommended(doc.RootElement, "target");
        Assert.Equal(2, rec.Count);
        Assert.Equal(new ModRelation("helper", ""), rec[0]);
        Assert.Equal(new ModRelation("extra", "Adds UI panels"), rec[1]);

        var reasons = ModRelationParser.ReadDependencyReasons(doc.RootElement.GetProperty("dependencyReasons"));
        Assert.Single(reasons);
        Assert.Equal("Shared event bus", reasons["CORELIB"]);
        Assert.Empty(ModRelationParser.ReadDependencyReasons(default));
    }

    [Fact]
    public void Catalog_repository_community_and_cache_preserve_backwards_compatibility_and_round_trip()
    {
        string modsDir = Path.Combine(_root, "Mods", "Binaries");
        string sourceDir = Path.Combine(_root, "Mods", "Source", "SrcMod");
        Directory.CreateDirectory(Path.Combine(modsDir, "alpha"));
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Combine(modsDir, "alpha", "alpha.dll"), "dll");
        File.WriteAllText(Path.Combine(modsDir, "alpha", "mod.json"), """
            {
              "id": "alpha",
              "depends": ["Game", "core"],
              "dependencyReasons": { "core": "Required runtime" },
              "recommended": [{ "id": "qol", "reason": "Nice HUD integration" }],
              "incompatibleWith": ["conflict-mod"],
              "overlapsWith": [{ "id": "overlap-mod", "note": "Both adjust loot" }]
            }
            """);
        File.WriteAllText(Path.Combine(sourceDir, "SrcMod.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(sourceDir, "mod.json"), """
            {
              "id": "srcmod",
              "optionalDepends": ["alpha"]
            }
            """);
        Directory.CreateDirectory(Path.Combine(_root, "Modules", "Core", "Game"));
        File.WriteAllText(Path.Combine(_root, "Modules", "Core", "Game", "module.json"), """{"id":"Game"}""");

        var snap = new RuntimeSnapshot(_root, "test", "", "", "", "", [], [], [], ModEnvironment: new(true, modsDir, true));
        var entries = ModCatalog.Read(snap).ToDictionary(e => e.Id, StringComparer.Ordinal);
        Assert.Equal(["Game", "core"], entries["alpha"].Depends);
        Assert.Equal("Required runtime", entries["alpha"].DependencyReasons["core"]);
        Assert.Equal([new ModRelation("qol", "Nice HUD integration")], entries["alpha"].Recommended);
        Assert.Equal([new ModRelation("conflict-mod", "")], entries["alpha"].IncompatibleWith);
        Assert.Equal([new ModRelation("overlap-mod", "Both adjust loot")], entries["alpha"].OverlapsWith);
        Assert.Equal([new ModRelation("alpha", "")], entries["srcmod"].Recommended);

        string indexJson = """
            {
              "version": 1,
              "mods": [
                {
                  "id": "legacy",
                  "path": "mods/legacy",
                  "depends": ["Game"]
                },
                {
                  "id": "modern",
                  "path": "mods/modern",
                  "depends": ["legacy"],
                  "dependencyReasons": { "legacy": "Needs legacy API" },
                  "recommended": [{ "id": "qol", "reason": "Optional HUD" }],
                  "incompatibleWith": [{ "id": "bad", "reason": "Crashes together" }],
                  "overlapsWith": ["twin"]
                }
              ]
            }
            """;
        var parsedIndex = ModRepository.ParseIndex(indexJson);
        Assert.Equal(2, parsedIndex.Count);
        Assert.Empty(parsedIndex[0].Recommended);
        Assert.Empty(parsedIndex[0].IncompatibleWith);
        Assert.Equal(["legacy"], parsedIndex[1].Depends);
        Assert.Equal("Needs legacy API", parsedIndex[1].DependencyReasons["legacy"]);
        Assert.Equal([new ModRelation("qol", "Optional HUD")], parsedIndex[1].Recommended);
        Assert.Equal([new ModRelation("bad", "Crashes together")], parsedIndex[1].IncompatibleWith);
        Assert.Equal([new ModRelation("twin", "")], parsedIndex[1].OverlapsWith);

        var cache = new ModViewCache(Path.Combine(_root, "mod-cache"));
        var publisher = new ModPublisher(ModPublisher.OfficialRepositoryId, ModPublisher.OfficialOwnerId, ModSource.Official);
        var release = new ModRelease("modern", ReleaseVersion.Parse("1.0.0")!, "modern-v1.0.0", "", "modern-1.0.0.zip",
            $"https://github.com/{ModSource.Official.Key}/releases/download/modern-v1.0.0/modern-1.0.0.zip", 10, new string('a', 64), null);
        var view = new ModRepositoryView(ModSource.Official, parsedIndex,
            new Dictionary<string, IReadOnlyList<ModRelease>> { ["modern"] = [release] }, DateTimeOffset.UtcNow)
        {
            Publisher = publisher,
            FromStaticSnapshot = true,
        };
        cache.SaveView(ModSource.Official, view);
        var loaded = cache.TryLoadView(ModSource.Official);
        Assert.NotNull(loaded);
        Assert.Equal([new ModRelation("qol", "Optional HUD")], loaded!.Mods[1].Recommended);
        Assert.Equal("Needs legacy API", loaded.Mods[1].DependencyReasons["legacy"]);

        // Corrupt ModRelation entry in disk cache is rejected safely without throwing.
        string cacheFile = Directory.GetFiles(Path.Combine(_root, "mod-cache"), "repo-*.json").Single();
        var cacheJson = JsonNode.Parse(File.ReadAllText(cacheFile))!.AsObject();
        cacheJson["Mods"]![1]!["IncompatibleWith"] = new JsonArray(new JsonObject { ["Id"] = "../bad", ["Reason"] = "x" });
        File.WriteAllText(cacheFile, cacheJson.ToJsonString());
        Assert.Null(cache.TryLoadView(ModSource.Official));
    }

    [Fact]
    public void Community_catalogue_reads_optional_compatibility_fields_safely()
    {
        string raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", "catalogue.json"));
        var json = JsonNode.Parse(raw)!.AsObject();
        var mod = json["mods"]![0]!.AsObject();
        mod["dependencyReasons"] = new JsonObject { ["Game"] = "Core" };
        mod["recommended"] = new JsonArray(new JsonObject { ["id"] = "winter", ["reason"] = "Great combo" });
        mod["incompatibleWith"] = new JsonArray("conflict-x");
        mod["overlapsWith"] = new JsonArray(new JsonObject { ["id"] = "overlap-y", ["note"] = "Loot rules" });

        var parsed = CommunityCatalogue.Parse(json.ToJsonString());
        var first = parsed.Mods[0].Listing;
        Assert.Equal([new ModRelation("winter", "Great combo")], first.Recommended);
        Assert.Equal([new ModRelation("conflict-x", "")], first.IncompatibleWith);
        Assert.Equal([new ModRelation("overlap-y", "Loot rules")], first.OverlapsWith);
        Assert.Equal("Core", first.DependencyReasons["Game"]);
    }

    [Fact]
    public void Resolver_handles_transitive_cycles_builtin_modules_and_bidirectional_conflicts()
    {
        var installed = new[]
        {
            Entry("installed-dep", enabled: true),
            Entry("disabled-conflict", enabled: false),
            Entry("active-reverse-conflict", enabled: true, incompatibleWith: [new ModRelation("target", "Breaks target save format")]),
            Entry("active-overlap", enabled: true),
        };

        var catalog = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase)
        {
            ["target"] = Listing(
                "target",
                depends: ["Game", "mid-dep", "installed-dep"],
                dependencyReasons: new Dictionary<string, string> { ["mid-dep"] = "Provides hooks" },
                recommended: [new ModRelation("opt-avail", "Bonus HUD"), new ModRelation("opt-unavail", "Missing addon"), new ModRelation("installed-dep", "Already required")],
                incompatibleWith: [new ModRelation("disabled-conflict", "Cannot run together"), new ModRelation("catalog-conflict", "Incompatible")],
                overlapsWith: [new ModRelation("active-overlap", "Both edit drops")]),
            ["mid-dep"] = Listing("mid-dep", depends: ["leaf-dep", "target"], dependencyReasons: new Dictionary<string, string> { ["leaf-dep"] = "Low-level math" }),
            ["leaf-dep"] = Listing("leaf-dep", depends: ["mid-dep", "missing-dep"]),
            ["opt-avail"] = Listing("opt-avail"),
            ["catalog-conflict"] = Listing("catalog-conflict"),
            ["catalog-reverse-overlap"] = Listing("catalog-reverse-overlap", overlapsWith: [new ModRelation("target", "Shared UI slot")]),
        };

        var report = ModCompatibilityResolver.Resolve("target", installed, catalog, new HashSet<string> { "Game" });

        // Dependencies-first order: missing-dep -> leaf-dep -> mid-dep -> installed-dep (Game excluded, cycle broken safely).
        Assert.Equal(["missing-dep", "leaf-dep", "mid-dep", "installed-dep"], report.Required.Select(r => r.Id).ToArray());
        Assert.Equal(ModRelationStatus.Unavailable, report.Required[0].Status);
        Assert.Equal(ModRelationStatus.Available, report.Required[1].Status);
        Assert.Equal("Low-level math", report.Required[1].Reason);
        Assert.Equal(ModRelationStatus.Available, report.Required[2].Status);
        Assert.Equal("Provides hooks", report.Required[2].Reason);
        Assert.Equal(ModRelationStatus.Installed, report.Required[3].Status);
        Assert.True(report.Required[3].IsDirect);
        Assert.False(report.Required[1].IsDirect);

        // Recommended excludes items already in Required.
        Assert.Equal(["opt-avail", "opt-unavail"], report.Recommended.Select(r => r.Id).ToArray());
        Assert.Equal(ModRelationStatus.Available, report.Recommended[0].Status);
        Assert.Equal(ModRelationStatus.Unavailable, report.Recommended[1].Status);

        // Bidirectional incompatibilities: only installed & enabled is IsActive.
        var byConflictId = report.Incompatibilities.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, byConflictId.Count);
        Assert.True(byConflictId["active-reverse-conflict"].IsActive);
        Assert.Equal("Breaks target save format", byConflictId["active-reverse-conflict"].Reason);
        Assert.False(byConflictId["disabled-conflict"].IsActive);
        Assert.Equal(ModRelationStatus.Installed, byConflictId["disabled-conflict"].Status);
        Assert.False(byConflictId["catalog-conflict"].IsActive);
        Assert.Equal(ModRelationStatus.Available, byConflictId["catalog-conflict"].Status);

        // Bidirectional overlaps.
        var byOverlapId = report.Overlaps.ToDictionary(o => o.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, byOverlapId.Count);
        Assert.True(byOverlapId["active-overlap"].IsActive);
        Assert.False(byOverlapId["catalog-reverse-overlap"].IsActive);
        Assert.Equal("Shared UI slot", byOverlapId["catalog-reverse-overlap"].Reason);
    }

    [Fact]
    public void Install_plan_prompts_only_when_needed_and_orders_dependencies_first()
    {
        var installed = new[]
        {
            Entry("already-installed", enabled: true),
            Entry("disabled-mod", enabled: false),
        };

        var catalog = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase)
        {
            ["standalone"] = Listing("standalone", depends: ["Game", "already-installed"]),
            ["needs-req"] = Listing("needs-req", depends: ["req-a"], recommended: [new ModRelation("opt-b")]),
            ["req-a"] = Listing("req-a", depends: ["req-b"]),
            ["req-b"] = Listing("req-b"),
            ["opt-b"] = Listing("opt-b", depends: ["opt-dep"]),
            ["opt-dep"] = Listing("opt-dep"),
            ["has-opt-only"] = Listing("has-opt-only", recommended: [new ModRelation("req-b")]),
            ["has-conflict-only"] = Listing("has-conflict-only", incompatibleWith: [new ModRelation("already-installed")]),
            ["has-disabled-conflict-only"] = Listing("has-disabled-conflict-only", incompatibleWith: [new ModRelation("disabled-mod")]),
        };

        var builtIn = new HashSet<string> { "Game" };

        Assert.False(ModCompatibilityResolver.BuildInstallPlan("standalone", installed, catalog, builtIn).NeedsPrompt);
        Assert.False(ModCompatibilityResolver.BuildInstallPlan("has-disabled-conflict-only", installed, catalog, builtIn).NeedsPrompt);
        Assert.True(ModCompatibilityResolver.BuildInstallPlan("has-opt-only", installed, catalog, builtIn).NeedsPrompt);
        Assert.True(ModCompatibilityResolver.BuildInstallPlan("has-conflict-only", installed, catalog, builtIn).NeedsPrompt);

        var plan = ModCompatibilityResolver.BuildInstallPlan("needs-req", installed, catalog, builtIn);
        Assert.True(plan.NeedsPrompt);
        Assert.Equal(["req-b", "req-a"], plan.AvailableMissingRequired.Select(r => r.Id).ToArray());
        Assert.Equal(["opt-b"], plan.AvailableRecommended.Select(r => r.Id).ToArray());

        var order = ModBrowser.BuildDependencyInstallOrder("needs-req", plan, ["opt-b"], installed, catalog, builtIn);
        Assert.Equal(["req-b", "req-a", "needs-req", "opt-dep", "opt-b"], order);
    }

    [Fact]
    public void Compatibility_summary_and_settings_toggles_work_as_expected()
    {
        var enabled = Entry("mod-a", enabled: true, incompatibleWith: [new ModRelation("mod-b")], overlapsWith: [new ModRelation("mod-c")]);
        var others = new[]
        {
            enabled,
            Entry("mod-b", enabled: true, name: "Mod B"),
            Entry("mod-c", enabled: true, name: "Mod C"),
        };
        var catalog = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
        var report = ModCompatibilityResolver.Resolve("mod-a", others, catalog);

        var activeSummary = ModsText.CompatibilitySummary(report, isActiveTarget: true);
        Assert.Equal(1, activeSummary.ActiveConflicts);
        Assert.Equal(1, activeSummary.ActiveOverlaps);
        Assert.Contains("Mod B", activeSummary.ConflictTip);
        Assert.Contains("Mod C", activeSummary.OverlapTip);
        Assert.Contains("Mod B", activeSummary.CombinedTip);
        Assert.Contains("Mod C", activeSummary.CombinedTip);

        var inactiveSummary = ModsText.CompatibilitySummary(report, isActiveTarget: false);
        Assert.Equal(0, inactiveSummary.ActiveConflicts);
        Assert.Equal(0, inactiveSummary.ActiveOverlaps);
        Assert.Null(inactiveSummary.ConflictTip);
        Assert.Null(inactiveSummary.OverlapTip);
        Assert.Null(inactiveSummary.CombinedTip);

        var defaults = new Settings();
        Assert.False(defaults.AdvancedModdingUi);
        Assert.False(defaults.ShowModCompatibilityInline);

        var roundTripped = Settings.Saved("""{"AdvancedModdingUi":true,"ShowModCompatibilityInline":true}""");
        Assert.True(roundTripped.AdvancedModdingUi);
        Assert.True(roundTripped.ShowModCompatibilityInline);
    }

    [Fact]
    public void AppendInlineStatus_places_package_status_on_first_byline_line()
    {
        Assert.Equal("by marshmellion · Up to date", ModsText.AppendInlineStatus("by marshmellion", "Up to date"));
        Assert.Equal("by marshmellion · Up to date\nmarshmellion/EXile-Mods-Repository", ModsText.AppendInlineStatus("by marshmellion\nmarshmellion/EXile-Mods-Repository", "Up to date"));
        Assert.Equal("by marshmellion", ModsText.AppendInlineStatus("by marshmellion", ""));
        Assert.Equal("Up to date", ModsText.AppendInlineStatus("", "Up to date"));
    }

    [Fact]
    public void Resolver_merges_installed_metadata_normalizes_reason_casing_and_bounds_depth()
    {
        var installed = new[]
        {
            Entry(
                "alpha",
                enabled: true,
                depends: ["CoreLib"],
                dependencyReasons: new Dictionary<string, string>(StringComparer.Ordinal) { ["corelib"] = "Case-insensitive reason" },
                recommended: [new ModRelation("helper", "Helpful companion")],
                incompatibleWith: [new ModRelation("conflict-mod", "Crashes together")],
                overlapsWith: [new ModRelation("overlap-mod", "Shared UI")]),
            Entry("conflict-mod", enabled: true),
        };
        // Legacy mods.json listing omits optional compatibility fields.
        var catalog = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase)
        {
            ["alpha"] = Listing("alpha", depends: ["CoreLib"]),
            ["corelib"] = Listing("corelib"),
            ["helper"] = Listing("helper"),
        };

        var report = ModCompatibilityResolver.Resolve("alpha", installed, catalog);
        Assert.Single(report.Required);
        Assert.Equal("Case-insensitive reason", report.Required[0].Reason);
        Assert.Equal(["helper"], report.Recommended.Select(r => r.Id).ToArray());
        Assert.Equal(["conflict-mod"], report.Incompatibilities.Select(r => r.Id).ToArray());
        Assert.True(report.HasActiveConflicts);
        Assert.Equal(["overlap-mod"], report.Overlaps.Select(r => r.Id).ToArray());

        // Deep dependency chain terminates cleanly without stack overflow.
        var deepCatalog = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 120; i++)
            deepCatalog[$"m{i}"] = Listing($"m{i}", depends: [$"m{i + 1}"]);
        deepCatalog["m120"] = Listing("m120");
        var deepReport = ModCompatibilityResolver.Resolve("m0", [], deepCatalog);
        Assert.NotEmpty(deepReport.Required);
        Assert.True(deepReport.Required.Count <= 256);

        // Cache rejects explicit null compatibility arrays and duplicate case-insensitive reason keys.
        var cache = new ModViewCache(Path.Combine(_root, "compat-cache"));
        var publisher = new ModPublisher(ModPublisher.OfficialRepositoryId, ModPublisher.OfficialOwnerId, ModSource.Official);
        var view = new ModRepositoryView(ModSource.Official, [Listing("alpha")], new Dictionary<string, IReadOnlyList<ModRelease>>(), DateTimeOffset.UtcNow)
        {
            Publisher = publisher,
        };
        cache.SaveView(ModSource.Official, view);
        string cacheFile = Directory.GetFiles(Path.Combine(_root, "compat-cache"), "repo-*.json").Single();
        string original = File.ReadAllText(cacheFile);

        var nullRel = JsonNode.Parse(original)!.AsObject();
        nullRel["Mods"]![0]!["Recommended"] = null;
        File.WriteAllText(cacheFile, nullRel.ToJsonString());
        Assert.Null(cache.TryLoadView(ModSource.Official));

        var dupReason = JsonNode.Parse(original)!.AsObject();
        dupReason["Mods"]![0]!["DependencyReasons"] = new JsonObject { ["dep"] = "a", ["DEP"] = "b" };
        File.WriteAllText(cacheFile, dupReason.ToJsonString());
        Assert.Null(cache.TryLoadView(ModSource.Official));

        // Link safety: trims anchors, rejects non-HTTP(S) schemes and invalid base URLs.
        Assert.Null(ModsText.Link("   #heading", "https://github.com/LocalExile/LocalExile-Mods/blob/main/mods/alpha/"));
        Assert.Null(ModsText.Link("file:///etc/passwd", "https://github.com/LocalExile/LocalExile-Mods/blob/main/mods/alpha/"));
        Assert.Null(ModsText.Link("javascript:alert(1)", "https://github.com/LocalExile/LocalExile-Mods/blob/main/mods/alpha/"));
        Assert.Null(ModsText.Link("relative.md", "not a valid uri"));
        Assert.Equal("https://example.com/docs", ModsText.Link("  https://example.com/docs  ", null));
        Assert.Equal("https://github.com/LocalExile/LocalExile-Mods/blob/main/mods/alpha/guide.md",
            ModsText.Link("guide.md", "https://github.com/LocalExile/LocalExile-Mods/blob/main/mods/alpha/"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
