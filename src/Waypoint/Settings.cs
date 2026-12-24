using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Core.NativeMods;

namespace Waypoint;

sealed record MapLayerSettings(bool Walkability = true, bool Grid = false, bool Markers = true, bool TeleportLinks = false,
    bool MonsterPacks = false, bool Encounters = false, bool InternalMarkers = false, bool AllTiles = false);

/// <summary>Waypoint's own choices, in <see cref="Home"/>'s settings.json: never in the repository, and
/// never game data or credentials. The first start takes over what LocalExile Launcher and earlier Waypoint builds kept.</summary>
sealed class Settings
{
    /// <summary>The LocalExile server checkout Waypoint drives (chosen on the first start, <see cref="Repo"/>).</summary>
    public string? ServerPath { get; set; }
    /// <summary>The release install and the source copy Simple mode's Release | Latest switch moves between (<see cref="Editions"/>):
    /// the last of each Waypoint ran on.</summary>
    public string? ReleaseFolder { get; set; }
    public string? LatestFolder { get; set; }
    /// <summary>Every LocalExile folder Waypoint has run on or its user added, in the order they came: the sidebar's list
    /// (<see cref="FolderList"/>). Paths only; what each folder is now is read from it. Empty in settings saved before the
    /// list, where the three folders above stand in.</summary>
    public List<string> KnownFolders { get; set; } = [];
    /// <summary>A data folder of its own, chosen before there was a data directory (<see cref="DataLocation"/>): operation
    /// logs, the adapter's scripts and the backups stay there until the data directory is changed. Empty: the default
    /// (<see cref="SettingsStore.DefaultDataDirectory"/>).</summary>
    public string? DataFolder { get; set; }
    /// <summary>The save backups' folder; empty: <c>backups</c> in the data folder.</summary>
    public string? BackupsFolder { get; set; }
    /// <summary>The program for each of LocalExile's tools (<see cref="ToolPaths.Names"/>); a missing one is found as before.</summary>
    public Dictionary<string, string> Tools { get; set; } = [];
    /// <summary>Linux: the Wine prefix the client runs in; empty: WINEPREFIX, else Waypoint's own.</summary>
    public string? WinePrefix { get; set; }
    /// <summary>Something under Settings → Folders and tools is chosen: the group then shows without Developer Mode.</summary>
    [JsonIgnore]
    public bool PathsChosen => BackupsFolder is { Length: > 0 } || WinePrefix is { Length: > 0 }
        || Tools.Values.Any(v => v.Length > 0);
    /// <summary>The game settings folders made with Create (Settings → Folders and tools): the only ones Delete offers.</summary>
    public List<string> MadeGameSettings { get; set; } = [];
    /// <summary>Every section, or Simple mode's few. A new player starts in Simple mode; someone who used an earlier launcher,
    /// or this one before the modes, stays with every section (<see cref="Load"/>).</summary>
    public bool? AdvancedMode { get; set; }
    /// <summary>Settings' Developer Mode, which unlocks the Simple | Advanced switch. Someone already in Advanced mode has it on
    /// (<see cref="Load"/>).</summary>
    public bool? DeveloperMode { get; set; }
    [JsonIgnore]
    public bool Developer => DeveloperMode == true;
    [JsonIgnore]
    public bool Advanced => Developer && AdvancedMode == true;
    /// <summary>On a source copy, the choice between the release and Advanced mode is made or was never needed
    /// (<see cref="Editions.MustChoose"/>). Unset in settings saved before that choice existed: whoever was in Simple mode
    /// on a source copy then is asked once.</summary>
    public bool? SourceChoiceMade { get; set; }
    /// <summary>The source copy whose characters wait to come to the release: noted when its user leaves it for the release,
    /// and offered on the release's Play page (<see cref="Editions.BringToReleaseAsync"/>).</summary>
    public string? BringFrom { get; set; }
    /// <summary>Source copies whose characters are not offered on the way to a release: "Don't offer again" on that card.</summary>
    public List<string> NoBringFrom { get; set; } = [];
    /// <summary>On a release install, a newer release shows the update card. On a source copy it was the switch of Play's
    /// daily update (<see cref="CheckoutUpdates"/>), which is no longer reached, as the three settings below.</summary>
    public bool KeepUpToDate { get; set; } = true;
    /// <summary>When Play last looked for an update of LocalExile.</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>Going back to an earlier version pauses Play's updates until then.</summary>
    public DateTimeOffset? UpdatesPausedUntil { get; set; }
    /// <summary>The update Play made last, until the player went back from it.</summary>
    public CheckoutUpdate? LastUpdate { get; set; }
    /// <summary>The guide's "Remove the old one later", until the player has decided on Control (<see cref="Editions.Replaced"/>).</summary>
    public ReleaseToRemove? RemoveRelease { get; set; }
    /// <summary>The guide ended in another folder and an account comes next: the start on that folder opens it.</summary>
    public bool CreateAccountOnStart { get; set; }
    public bool Walkmaps { get; set; }
    public bool NoBuild { get; set; }
    public bool NoExtract { get; set; }
    /// <summary>The Gateway under `dotnet watch` (live.ps1's default); off passes -NoHotReload.</summary>
    public bool HotReload { get; set; } = true;
    /// <summary>Display layers in the map viewer.</summary>
    public MapLayerSettings MapLayers { get; set; } = new();
    /// <summary>Look for a newer release at startup (a release build only).</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Hide in the tray while the game client runs, and come back when it closes.</summary>
    public bool TrayWhileGameRuns { get; set; } = true;
    /// <summary>Theme, scheme, font, text size and the accessibility options; null until changed.</summary>
    public AppearanceSettings? Appearance { get; set; }
    /// <summary>The user has clicked the header's Christmas theme button at least once, hiding its discovery dot.</summary>
    public bool ChristmasThemeSeen { get; set; }
    /// <summary>Waypoint-only flag-frame colours, scoped by checkout and league identity. Never sent to LocalExile.</summary>
    public Dictionary<string, Dictionary<string, string>> LeagueFlagColors { get; set; } = [];
    /// <summary>Waypoint-only module icons, scoped by checkout and module ID; shared by Modules and Leagues.</summary>
    public Dictionary<string, Dictionary<string, string>> ModuleIcons { get; set; } = [];
    /// <summary>The interface's language, a tag of <see cref="L.Languages"/>; empty until the player picks one, which follows
    /// Windows' display language (<see cref="L.SetLanguage"/>).</summary>
    public string Language { get; set; } = "";
    /// <summary>Back the saves up before a server start, a checkout switch or an account change.</summary>
    public bool AutomaticBackups { get; set; } = true;
    /// <summary>Use the checkout's scripts/dev/live.local.ps1 where it has one (its config/runtime.local.ps1 included).</summary>
    public bool UseLocalProfile { get; set; } = true;
    /// <summary>Closing the window hides it in the tray instead of exiting.</summary>
    public bool CloseToTray { get; set; }
    /// <summary>The player has answered what closing the window should do.</summary>
    public bool CloseBehaviorConfirmed { get; set; }
    /// <summary>Exiting stops the servers and the game first.</summary>
    public bool StopServicesOnExit { get; set; }
    /// <summary>Ask each time the window closes.</summary>
    public bool AlwaysAskOnClose { get; set; }
    /// <summary>Play has offered game settings of LocalExile's own, or the guide has dealt with them: they are not offered again.</summary>
    public bool GameSettingsOffered { get; set; }
    /// <summary>The client the setup guide copies from, kept so that a stopped setup goes on from the same one.</summary>
    public string? SetupClient { get; set; }
    /// <summary>The Steam account whose sign-in the download tool remembers (<see cref="SteamDownload"/>): its name only,
    /// which the tool is given to pick that sign-in. Never a password or a token: Waypoint sees neither.</summary>
    public string? SteamAccount { get; set; }
    /// <summary>How a folder that has a game client moves to another version from Steam: "" asks each time, else a
    /// <see cref="SwitchWay"/> by name ("UpdateInPlace", "KeepBoth"), used when the drive has the room for it.</summary>
    public string ClientSwitch { get; set; } = "";
    /// <summary>Pull requests from forks the player agreed to run (asked once each).</summary>
    public List<int> TrustedPullRequests { get; set; } = [];
    /// <summary>Pinned console lines, shown as buttons.</summary>
    public List<string> Favorites { get; set; } = ["/commands", "/pos", "/heal", "/god"];
    /// <summary>The console's last lines, newest last.</summary>
    public List<string> History { get; set; } = [];
    /// <summary>Mod repositories the player added to Browse ("owner/name" or "owner/name/tree/branch"), beside the official one.</summary>
    public List<string> ModRepositories { get; set; } = [];
    /// <summary>Opt-in advanced modding views (pre-install dependency/compatibility resolver, Compatibility tab, conflict notices, mod commands, and expandable version changelogs).</summary>
    public bool AdvancedModdingUi { get; set; } = false;
    /// <summary>Show mod compatibility sections inline at the top of Overview instead of on a separate Compatibility tab.</summary>
    public bool ShowModCompatibilityInline { get; set; } = false;
    /// <summary>Opt-in NativeMods client extender preferences, scoped by LocalExile folder (OFF by default).</summary>
    public Dictionary<string, NativeModsPreference> NativeMods { get; set; } = [];

    /// <summary>Returns the opt-in NativeMods preference for <paramref name="folder"/> (current checkout by default); always OFF until opted in.</summary>
    public NativeModsPreference NativeModsFor(string? folder = null)
    {
        string key = NormalizeFolderKey(folder ?? Environment.CurrentDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (saved, pref) in NativeMods)
            if (string.Equals(NormalizeFolderKey(saved), key, comparison)) return pref;
        return new NativeModsPreference();
    }

    /// <summary>Stores the NativeMods preference for <paramref name="folder"/> (current checkout by default).</summary>
    public void SetNativeMods(NativeModsPreference preference, string? folder = null)
    {
        string key = NormalizeFolderKey(folder ?? Environment.CurrentDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string saved in NativeMods.Keys.ToArray())
            if (string.Equals(NormalizeFolderKey(saved), key, comparison) && saved != key) NativeMods.Remove(saved);
        NativeMods[key] = preference;
    }

    static string NormalizeFolderKey(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return path; }
    }

    public const int HistoryMax = 200;

#if WINDOWS
    static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
#else
    static string LocalData => Platform.LocalData;
#endif
    /// <summary>Where Waypoint keeps its settings and saved items: <c>WAYPOINT_HOME</c> when that is a folder it can use, else
    /// the chosen data directory, else <c>Waypoint</c> in the user's local data (<see cref="DataLocation"/>).</summary>
    public static string Home => EnvironmentHome ?? DataLocation.Current.Home;
    /// <summary><c>WAYPOINT_HOME</c>, which wins over any choice made in Waypoint.</summary>
    public static string? EnvironmentHome { get; } = Environment.GetEnvironmentVariable("WAYPOINT_HOME") is { Length: > 0 } home
        && Folders.Unusable(home) is null ? home : null;
    static string File => Path.Combine(Home, "settings.json");

    /// <summary>What <see cref="ApplyPaths"/> could not use, for the window to say once it is open.</summary>
    public static List<string> PathProblems { get; } = [];

    /// <summary>The chosen folders and tools, for this run. A folder that cannot be used now (a drive not there, no rights) is left
    /// for this run, with the default in its place, and said: the choice stays, for when the folder is back.</summary>
    public void ApplyPaths()
    {
        PathProblems.Clear();
        string defaultData = SettingsStore.DefaultDataDirectory;
        string? environmentData = Environment.GetEnvironmentVariable("WAYPOINT_DATA");
        string requestedData = DataFolder is { Length: > 0 } data ? data
            : environmentData is { Length: > 0 } folder ? folder : defaultData;
        SettingsStore.DataDirectory = ResolveDataFolder(
            [requestedData, environmentData, defaultData, Path.Combine(Home, "data")], PathProblems);
        if (BackupsFolder is { Length: > 0 } backups)
        {
            if (Folders.Unusable(backups) is { } why) PathProblems.Add(L.Text("The backups folder {0} can't be used ({1}), so backups go to {2} for now.", backups, why, Path.Combine(SettingsStore.DataDirectory, "backups")));
            else SettingsStore.BackupsDirectory = backups;
        }
        ToolPaths.Choose(Tools);
        foreach (var (name, program) in Tools)
            if (program.Length > 0 && ToolPaths.Usable(name) is null) PathProblems.Add(L.Text("The program chosen for {0}, {1}, is not there, so Waypoint finds {0} itself.", name, program));
        Platform.ChosenGamePrefix = WinePrefix is { Length: > 0 } prefix ? prefix : null;
    }
    internal static string ResolveDataFolder(IEnumerable<string?> candidates, List<string> problems)
    {
        var failures = new List<(string Path, string Reason)>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (string folder in candidates.OfType<string>().Where(path => path.Length != 0).Distinct(comparer))
        {
            if (Folders.Unusable(folder) is { } reason)
            {
                failures.Add((folder, reason));
                continue;
            }

            // The data root can be writable while the adapter subdirectory is blocked or points to a file.
            string full;
            try
            {
                full = Path.GetFullPath(folder);
                using var adapter = System.IO.File.OpenRead(BridgeScripts.Extract(full));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                string extractionReason = ex is UnauthorizedAccessException ? L.Text("Access to this folder was denied.")
                    : L.Text("Waypoint could not unpack its adapter scripts.");
                failures.Add((folder, extractionReason));
                SessionLog.Current?.Write(ex.ToString(), "WARN");
                continue;
            }

            foreach (var (path, why) in failures)
                problems.Add(L.Text("Waypoint's data folder {0} can't be used ({1}), so {2} is used for now.", path, why, full));
            return full;
        }

        throw new IOException(string.Join("\n", failures.Select(f => $"{f.Path}\n{f.Reason}")));
    }

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    /// <summary>What the adapter needs to know; the checkout is the working directory.</summary>
    public LauncherSettings ForBridge => new(Environment.CurrentDirectory, UseLocalProfile, AutomaticBackups, HotReload, Language,
        Appearance, CloseToTray, CloseBehaviorConfirmed, StopServicesOnExit, AlwaysAskOnClose);

    public static Settings Load()
    {
        try
        {
            if (System.IO.File.Exists(File)) return Saved(System.IO.File.ReadAllText(File));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new() { AdvancedMode = true, DeveloperMode = true }; }
        return Imported();
    }

    /// <summary>Settings as their file holds them, with what an older Waypoint did not save yet filled in so that nothing
    /// changes for their owner: every section.</summary>
    internal static Settings Saved(string json)
    {
        var saved = JsonSerializer.Deserialize<Settings>(json, Options) ?? new();
        saved.AdvancedMode ??= true;
        saved.DeveloperMode ??= saved.AdvancedMode == true;
        return saved;
    }

    /// <summary>The settings of the two launchers this one replaces: LocalExile Launcher's, then Waypoint's on top of them.
    /// Either can be missing or unreadable; neither file is changed.</summary>
    static Settings Imported()
    {
        var settings = new Settings();
        try
        {
            string launcher = Path.Combine(LocalData, "LocalExile", "launcher.json");
            if (System.IO.File.Exists(launcher))
            {
                string text = System.IO.File.ReadAllText(launcher);
                settings = JsonSerializer.Deserialize<Settings>(text, Options) ?? settings;
                settings.AdvancedMode = true;
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.TryGetProperty("Theme", out var theme) && theme.ValueKind == JsonValueKind.String)
                    settings.Appearance = new AppearanceSettings(Mode: theme.GetString() ?? "System");
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        try
        {
            string path = Path.Combine(SettingsStore.DataDirectory, "settings.json");
            if (System.IO.File.Exists(path))
            {
                var waypoint = SettingsStore.Load(path);
                settings.AdvancedMode = true;
                if (string.IsNullOrEmpty(settings.ServerPath) && waypoint.RepositoryPath.Length > 0) settings.ServerPath = waypoint.RepositoryPath;
                settings.UseLocalProfile = waypoint.UseLocalProfile;
                settings.AutomaticBackups = waypoint.AutomaticBackups;
                settings.HotReload = waypoint.HotReload;
                settings.Language = waypoint.Language;
                settings.Appearance = waypoint.Appearance ?? settings.Appearance;
                settings.CloseToTray = waypoint.CloseToTray;
                settings.CloseBehaviorConfirmed = waypoint.CloseBehaviorConfirmed;
                settings.StopServicesOnExit = waypoint.StopServicesOnExit;
                settings.AlwaysAskOnClose = waypoint.AlwaysAskOnClose;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { }
        settings.AdvancedMode ??= false;
        settings.DeveloperMode ??= settings.AdvancedMode == true;
        // Someone new who takes LocalExile's source is in Advanced mode at once: there is nothing to choose between.
        settings.SourceChoiceMade ??= true;
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Remember(string line)
    {
        History.Remove(line);
        History.Add(line);
        if (History.Count > HistoryMax) History.RemoveRange(0, History.Count - HistoryMax);
    }
}
