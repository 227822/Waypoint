using System.Text.Json;
using Launcher.Core;

static class ModChecks
{
    public static void Run(string fixture, Action<bool, string> check)
    {
        string root = Path.Combine(fixture, "mod catalog");
        string folder = Path.Combine(root, "Mods", "Binaries");
        var stopped = new RuntimeSnapshot(root, "test", "", "", "", "", [],
            [new("Gateway", "Stopped", 0, "", "", [], 0, 0, "")], [], ModEnvironment: new(true, folder, true));
        check(ModCatalog.Read(stopped with { ModEnvironment = null }).Length == 0, "older snapshots without mod support remain readable");
        void Binary(string id, string manifest)
        {
            string path = Path.Combine(folder, id);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "mod.json"), manifest);
            File.WriteAllText(Path.Combine(path, id + ".dll"), "inert inventory fixture; never loaded");
        }
        Binary("alpha", "{ // JSONC metadata\n\"id\":\"alpha\",\"version\":\"preview build\",\"enabled\":false, }");
        string source = Path.Combine(root, "Mods", "Source", "Alpha");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "Alpha.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(source, "mod.json"), "{\"id\":\"alpha\"}");
        File.WriteAllText(Path.Combine(folder, "mod-state.txt"), "alpha on\n");
        var alpha = ModCatalog.Read(stopped).Single();
        check(alpha.Version == "preview build" && alpha.Enabled && alpha.Project.EndsWith("Alpha.csproj") && alpha.Fingerprint.Length == 64,
            "JSONC metadata, free-text versions, source mapping, saved enable overrides and binary fingerprints are read without assembly loading");
        check(alpha.Status == "Gateway stopped", "a disk DLL is not presented as a loaded runtime mod");
        File.AppendAllText(Path.Combine(folder,"alpha","alpha.dll"), "changed");
        check(ModCatalog.Read(stopped).Single().Fingerprint != alpha.Fingerprint, "changed binaries invalidate cached inventory fingerprints");
        Binary("beta", "{\"depends\":[\"missing\"]}");
        check(ModCatalog.Read(stopped).Single(m => m.Id == "beta").Status == "Dependency blocked", "missing dependencies are visible before launch");
        // A mod may depend on a module (the Game module), which the Gateway resolves beside the mods: by its exact id.
        Directory.CreateDirectory(Path.Combine(root, "Modules", "Core", "Game"));
        File.WriteAllText(Path.Combine(root, "Modules", "Core", "Game", "module.json"), "{\"id\":\"Game\",\"assembly\":\"bin/game.dll\"}");
        Binary("needsgame", "{\"depends\":[\"Game\"]}");
        Binary("wrongcase", "{\"depends\":[\"game\"]}");
        check(ModCatalog.Read(stopped).Single(m => m.Id == "needsgame").Status == "Gateway stopped"
            && ModCatalog.Read(stopped).Single(m => m.Id == "wrongcase").Status == "Dependency blocked",
            "a module dependency is met by a module's manifest, by its exact id");
        foreach (string id in new[] { "needsgame", "wrongcase" }) Directory.Delete(Path.Combine(folder, id), recursive: true);
        Binary("escape", "{\"assembly\":\"../other.dll\"}");
        check(ModCatalog.Read(stopped).Single(m => m.Id == "escape").Status == "Invalid manifest", "manifest DLL paths cannot escape the selected mod folder");
        Binary("wrong", "{\"id\":\"other\"}");
        check(ModCatalog.Read(stopped).Single(m => m.Id == "wrong").Status == "Invalid manifest", "binary manifest IDs must match their actual folder");
        // A league's mod (mod.json "leagues": "listed"), and the leagues and world data any mod may bring.
        Binary("listed", "{\"leagues\":\"listed\"}");
        Directory.CreateDirectory(Path.Combine(folder, "listed", "Leagues", "Grove"));
        File.WriteAllText(Path.Combine(folder, "listed", "Leagues", "Grove", "league.json"), "{}");
        Directory.CreateDirectory(Path.Combine(folder, "listed", "Leagues", "NotALeague"));
        Binary("data", "{}");
        Directory.CreateDirectory(Path.Combine(folder, "data", "sql"));
        Binary("badleagues", "{\"leagues\":\"some\"}");
        var withLeagues = ModCatalog.Read(stopped).ToDictionary(m => m.Id);
        check(withLeagues["listed"] is { Listed: true, RestartToApply: true } && withLeagues["listed"].Leagues.SequenceEqual(["Grove"])
            && withLeagues["data"] is { Listed: false, RestartToApply: true, Leagues.Count: 0 } && withLeagues["alpha"] is { Listed: false, RestartToApply: false }
            && withLeagues["badleagues"].Status == "Invalid manifest",
            "a league's mod, the leagues a mod brings and what needs a server restart are read from its folder; another leagues value is invalid, as in the Gateway");
        foreach (string id in new[] { "listed", "data", "badleagues" }) Directory.Delete(Path.Combine(folder, id), recursive: true);
        check(ModCatalog.ParseRuntimeReport("idols - not loaded, no league lists it (the leagues are read when the servers start)")["idols"].Status == ModCatalog.Unused,
            "a league's mod that no league lists is not a load failure");
        check(!ModCatalog.ValidId("../outside") && !ModCatalog.ValidId("hello\n/mod_disable alpha") && ModCatalog.ValidId("example.mod-1"), "only bounded single mod IDs can reach command arguments");
        var parsed = ModCatalog.ParseRuntimeReport("--- Mods in Mods/Binaries/ ---\nalpha preview build - feature, 3 hook(s)\nbeta - not loaded, needs missing (no such mod)\ngamma - not loaded, disabled\nchat: alpha 1 - feature, 99 hook(s)");
        check(parsed.Count == 3 && parsed["alpha"].Status == "Loaded (last checked)" && parsed["beta"].Status == "Load failed" && parsed["gamma"].Status == "Disabled",
            "runtime lists distinguish loaded, disabled and failed mods and reject unrelated lines");
        var confirmed = stopped with { ModEnvironment = new(true, folder, true, "alpha preview build - feature, 3 hook(s)", "2026-10-30T00:00:00Z") };
        check(ModCatalog.Read(confirmed).Single(m => m.Id == "alpha").Status == "Loaded (last checked)", "explicit runtime reports remain labelled as last checked");
        check(ModCatalog.Read(stopped with { ModEnvironment = new(true, folder, false) }).Single(m => m.Id == "alpha").Status == "Mods disabled globally", "global mods-off is separate from an individual saved enable choice");

        // Mods using the Server/ subfolder layout (project mod in Mods/Source/<id>/Server/ and script mod in Mods/Binaries/<id>/Server/).
        string srvSource = Path.Combine(root, "Mods", "Source", "srvproj");
        Directory.CreateDirectory(Path.Combine(srvSource, "Server"));
        File.WriteAllText(Path.Combine(srvSource, "mod.json"), "{\"id\":\"srvproj\",\"version\":\"1.0.0\"}");
        File.WriteAllBytes(Path.Combine(srvSource, "icon.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllText(Path.Combine(srvSource, "Server", "SrvProj.csproj"), "<Project />");
        string srvScript = Path.Combine(folder, "srvscript");
        Directory.CreateDirectory(Path.Combine(srvScript, "Server"));
        Directory.CreateDirectory(Path.Combine(srvScript, "Client"));
        File.WriteAllText(Path.Combine(srvScript, "mod.json"), "{\"id\":\"srvscript\",\"version\":\"1.0.0\"}");
        File.WriteAllText(Path.Combine(srvScript, "Server", "Mod.cs"), "// server");
        File.WriteAllText(Path.Combine(srvScript, "Client", "Client.cs"), "// client");
        var withServerLayout = ModCatalog.Read(stopped).ToDictionary(m => m.Id);
        check(withServerLayout["srvproj"].Project.Replace('\\', '/').EndsWith("Mods/Source/srvproj/Server/SrvProj.csproj", StringComparison.Ordinal)
            && withServerLayout["srvproj"].IconFile.Replace('\\', '/').EndsWith("Mods/Source/srvproj/icon.png", StringComparison.Ordinal)
            && ModCatalog.SourceModRoot(root, withServerLayout["srvproj"].Project).Replace('\\', '/').EndsWith("Mods/Source/srvproj", StringComparison.Ordinal)
            && withServerLayout["srvscript"].IsScript && withServerLayout["srvscript"].Fingerprint.Length == 64,
            "Server/ subfolder layout is recognized for source project mods (with root icon), and binary script mods");
        Directory.Delete(srvSource, recursive: true);
        Directory.Delete(srvScript, recursive: true);

        string database = Path.Combine(root, "data", "saves.db");
        string backup = Path.Combine(BackupCatalog.DirectoryFor(database), "20261030-000000-1234abcd");
        string store = BackupCatalog.DirectoryFor(database);
        if (Directory.Exists(store) || !ModCatalog.Physical(store)) throw new IOException("Expected a new physical store for the GUID-based temporary database path.");
        Directory.CreateDirectory(backup);
        try
        {
            File.WriteAllText(Path.Combine(backup, "saves.db"), "inert backup inventory fixture");
            File.WriteAllText(Path.Combine(backup, "backup.json"), JsonSerializer.Serialize(new
            {
                SaveDatabase = database, CreatedUtc = "2026-10-30T00:00:00Z", Mods = new { Choices = "alpha off", Inventory = new[] { new { Id = "alpha", Manifest = "{\"version\":\"2\"}", Assemblies = new Dictionary<string,string> { ["alpha.dll"] = new string('a',64) } } } }
            }));
            var save = BackupCatalog.Read(database).Single();
            check(save.HasModChoices && save.ModSummary == "alpha 2", "backup history exposes recorded mod versions and separate mod-choice restore capability");
            check(save.ModHistory.Contains("alpha: disabled") && save.ModHistory.Contains(new string('a',64)), "backup details preserve saved enable choices and complete DLL fingerprints");
            File.WriteAllText(Path.Combine(backup, "backup.json"), JsonSerializer.Serialize(new
            {
                SaveDatabase = database, CreatedUtc = "2026-10-30T00:00:00Z", Mods = new { Choices = "", Inventory = new[] { new { Id = "alpha", Manifest = "[]" } } }
            }));
            check(BackupCatalog.Read(database).Single().ModHistory.Contains("enable choice unknown"), "a broken mod manifest does not hide an otherwise readable save backup");
            // From LocalExile's database split on: characters.db with auth.db, in the backup folder of the saves.db they came from.
            string characters = Path.Combine(root, "data", "characters.db"), pair = Path.Combine(store, "20261031-000000-5678abcd");
            Directory.CreateDirectory(pair);
            File.WriteAllText(Path.Combine(pair, "characters.db"), "characters");
            File.WriteAllText(Path.Combine(pair, "auth.db"), "auth");
            File.WriteAllText(Path.Combine(pair, "backup.json"), JsonSerializer.Serialize(new { SaveDatabase = characters, CreatedUtc = "2026-10-31T00:00:00Z" }));
            var split = stopped with { SaveDatabase = characters, EarlierSaveDatabase = database };
            var both = BackupCatalog.Read(split);
            check(BackupCatalog.DirectoryFor(split) == store && both.Length == 2 && both[0].Id == "20261031-000000-5678abcd" && both[0].Bytes == "characters".Length + "auth".Length,
                "split saves list their own backups, both databases counted, and the older saves.db backups beside them");
            check(BackupCatalog.Read(database).Length == 1, "an older LocalExile lists only the saves.db backups it can restore");
        }
        finally
        {
            File.Delete(Path.Combine(backup, "backup.json"));
            File.Delete(Path.Combine(backup, "saves.db"));
            Directory.Delete(backup);
            string pair = Path.Combine(store, "20261031-000000-5678abcd");
            if (Directory.Exists(pair)) foreach (string name in new[] { "backup.json", "characters.db", "auth.db" }) File.Delete(Path.Combine(pair, name));
            if (Directory.Exists(pair)) Directory.Delete(pair);
            Directory.Delete(store);
        }

        // Static releases.json parsing, official ID pinning, disk cache round-trip, token store & redaction.
        string sampleSha = new('a', 64);
        string validIndex = $$"""
            {
              "version": 1,
              "generatedUtc": "2026-12-15T20:00:00Z",
              "repository": "LocalExile/LocalExile-Mods",
              "repositoryId": {{ModPublisher.OfficialRepositoryId}},
              "ownerId": {{ModPublisher.OfficialOwnerId}},
              "icons": { "zoom": "{{sampleSha}}" },
              "releases": [
                { "id": "zoom", "version": "1.2.0", "tag": "zoom-v1.2.0", "releaseId": 10, "assetId": 20, "zipName": "zoom-1.2.0.zip", "zipBytes": 100, "sha256": "{{sampleSha}}", "hashAssetId": 0, "downloadCount": 42 }
              ]
            }
            """;
        var parsedIndex = ModRepository.ParseReleaseIndex(validIndex, ModSource.Official);
        check(parsedIndex.Publisher.Official && parsedIndex.History["zoom"][0].DownloadCount == 42 && parsedIndex.IconHashes!["zoom"] == sampleSha,
            "static releases.json v1 parses official releases, download counts, and icon hashes");
        bool spoofRejected = false;
        try { ModRepository.ParseReleaseIndex(validIndex.Replace(ModPublisher.OfficialRepositoryId.ToString(), "999"), ModSource.Official); }
        catch (InvalidDataException) { spoofRejected = true; }
        check(spoofRejected, "spoofed official repositoryId in releases.json is rejected");

        var viewCache = new ModViewCache(Path.Combine(fixture, "mod-cache"));
        var cachedView = new ModRepositoryView(ModSource.Official, [new("zoom", "Zoom", "", "a", "1.2.0", "feature", false, "mods/zoom", [], false)],
            parsedIndex.History, DateTimeOffset.UtcNow) { Publisher = parsedIndex.Publisher, FromStaticSnapshot = true, IconHashes = parsedIndex.IconHashes };
        viewCache.SaveView(ModSource.Official, cachedView);
        var loadedView = viewCache.TryLoadView(ModSource.Official);
        check(loadedView is { FromStaticSnapshot: true, LoadedFromDisk: true, Publisher.Official: true } && loadedView.TotalDownloads("zoom") == 42,
            "disk mod view cache round-trips verified repository snapshots");
        string corruptView = Directory.GetFiles(Path.Combine(fixture, "mod-cache"), "repo-*.json").Single();
        File.WriteAllText(corruptView, $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{"repositoryId":1449354012,"ownerId":349515513,"source":{"owner":"LocalExile","name":"LocalExile-Mods","branch":"main"}},"mods":[null],"history":{}}""");
        bool corruptModRejected = viewCache.TryLoadView(ModSource.Official) is null;
        File.WriteAllText(corruptView, $$$"""{"schema":1,"cacheKey":"{{{ModSource.Official.CacheKey}}}","read":"2026-12-15T20:00:00Z","publisher":{"repositoryId":1449354012,"ownerId":349515513,"source":{"owner":"LocalExile","name":"LocalExile-Mods","branch":"main"}},"mods":[],"history":{"zoom":null}}""");
        bool corruptHistoryRejected = viewCache.TryLoadView(ModSource.Official) is null;
        check(corruptModRejected && corruptHistoryRejected, "corrupt disk mod view cache recovers cleanly without throwing");

        var apiCache = new GitHubApiCache(Path.Combine(fixture, "gh-cache"));
        apiCache.Write("https://api.github.com/repos/a/b", "\"v1\"", null, DateTimeOffset.UtcNow, "application/json", null, System.Text.Encoding.UTF8.GetBytes("{}"));
        check(apiCache.TryRead("https://api.github.com/repos/a/b") is not null, "GitHub API disk cache round-trips verified body");
        File.WriteAllText(Directory.GetFiles(Path.Combine(fixture, "gh-cache"), "*.body").Single(), "TAMPERED");
        check(apiCache.TryRead("https://api.github.com/repos/a/b") is null, "GitHub API disk cache rejects corrupted body via SHA-256");

        string clampedNotes = ModRepository.ClampNotes(new string('x', 4095) + "\U0001F525" + "z");
        check(clampedNotes.Length == 4095 && !char.IsHighSurrogate(clampedNotes[^1]), "release notes clamping preserves valid UTF-16 surrogate pairs");
        check(!GitHubHttpHandler.IsApiHost(new Uri("https://api.github.com:8443/repos/a/b")), "non-default ports on api.github.com never receive GitHub PAT");

        string? prevTokenOverride = GitHubTokenStore.PathOverride;
        GitHubTokenStore.PathOverride = Path.Combine(fixture, "github-token.dat");
        try
        {
            string fakePat = "github_pat_11AAABBBCCC0123456789_abcdefghijklmnopqrstuvwxyz";
            GitHubTokenStore.Save(fakePat);
            check(GitHubTokenStore.HasSavedToken && GitHubTokenStore.ReadSaved() == fakePat, "GitHub token store round-trips saved PAT");
            check(!DiagnosticReport.Redact("err " + fakePat).Contains(fakePat), "diagnostic redaction scrubs GitHub PAT tokens");
            GitHubTokenStore.Clear();
            check(!GitHubTokenStore.HasSavedToken && GitHubTokenStore.ReadSaved() is null, "GitHub token store clears saved PAT");
        }
        finally { GitHubTokenStore.PathOverride = prevTokenOverride; }
    }
}
