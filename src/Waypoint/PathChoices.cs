using Launcher.Core;

namespace Waypoint;

/// <summary>Which of the chosen paths a row of Settings → Folders and tools is.</summary>
enum PathKind { Backups, WinePrefix, Tool }

/// <summary>
/// Settings → Data directory, and Settings → Folders and tools: the backups folder, the Linux Wine prefix and the program for
/// each of LocalExile's tools. An empty choice is the default, and every choice can be taken back. Moving data never leaves the player
/// stuck: a move that cannot be done changes nothing and says how to do it by hand, and a folder can always be used as it is.
/// </summary>
static class PathChoices
{
    /// <summary>A dialog: its buttons' index, -1 when closed (Dialog.Show on either front end).</summary>
    public delegate int Ask(DialogKind kind, string title, string message, string[] buttons);

    /// <summary>The folder or program in use now for a row.</summary>
    public static string Now(PathKind kind, string? tool = null) => kind switch
    {
        PathKind.Backups => SettingsStore.BackupsDirectory,
        PathKind.WinePrefix => Platform.GamePrefix,
        _ => ToolPaths.Usable(tool!) ?? "",
    };

    /// <summary>A new backups folder (null: the default). True when it was saved and Waypoint must start again.</summary>
    public static async Task<bool> ChangeBackupsAsync(Shared shared, string? chosen, Ask ask, Action<string> open)
    {
        var settings = shared.Settings;
        string from = SettingsStore.BackupsDirectory;
        string to = chosen is { Length: > 0 } ? Path.GetFullPath(chosen.Trim()) : Path.Combine(SettingsStore.DataDirectory, "backups");
        if (Same(from, to))
        {
            SaveBackups(settings, chosen);
            return false;
        }
        if (Running(shared, ask) || !Writable(to, ask)) return false;
        bool move;
        if (Folders.Empty(to))
        {
            int answer = ask(DialogKind.Question, L.Text("Move {0} to {1}?", L.Text("the save backups"), to),
                L.Text("Waypoint copies the files there, checks them, removes the old ones and starts again. If anything goes wrong, nothing changes."),
                [L.Text("Move and start again"), L.Text("Use the folder as it is"), L.Text("Cancel")]);
            if (answer is < 0 or 2) return false;
            move = answer == 0;
        }
        else
        {
            // Only into an empty folder; one with files in it (moved there by hand, say) is used as it is.
            if (!UseAsItIs(from, to, ask)) return false;
            move = false;
        }
        if (move && !await MoveAsync(() => Folders.Move(from, to), from, to, ask, open)) return false;
        SaveBackups(settings, chosen);
        return true;
    }

    /// <summary>A new data directory for all of Waypoint's own files (null: the standard folders of the user's local data).
    /// True when it was chosen and Waypoint must start again.</summary>
    public static async Task<bool> ChangeDataDirectoryAsync(Shared shared, string? chosen, Ask ask, Action<string> open)
    {
        var location = DataLocation.Current;
        var settings = shared.Settings;
        string? to = chosen is { Length: > 0 } ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen.Trim().Trim('"'))) : null;
        if (to is not null && Same(to, location.StandardHome)) to = null;
        string home = location.Home, data = SettingsStore.DataDirectory, newHome = location.HomeOf(to), newData = location.DataOf(to);
        if (Same(home, newHome) && Same(data, newData))
        {
            // Nothing to move. A choice that could not be used at start is replaced by this one.
            if (location.Unusable is not null) location.Choose(to);
            return false;
        }
        if (FixedDataDirectory || Running(shared, ask)) return false;
        // A backups folder of its own inside one of these would move along and be lost to its setting.
        if (settings.BackupsFolder is { Length: > 0 } backups && (Within(backups, home) || Within(backups, data)))
        {
            ask(DialogKind.Warning, L.Text("Your backups folder is inside it"),
                L.Text("Choose another backups folder first, or the default one, then move Waypoint's data."), [L.Text("OK")]);
            return false;
        }
        if (!Writable(newHome, ask) || !Writable(location.StandardHome, ask)) return false;

        // Waypoint's own folders may be used with what they hold. Another folder must be empty, or one Waypoint has kept its
        // files in: moving it later takes everything in it, which must not be the player's other files.
        bool empty = (Same(home, newHome) || Folders.Empty(newHome, DataLocation.Pointer)) && (Same(data, newData) || Folders.Empty(newData));
        if (empty)
        {
            if (ask(DialogKind.Question, L.Text("Move {0} to {1}?", L.Text("Waypoint's data"), to ?? newHome),
                    L.Text("Waypoint copies the files there, checks them, removes the old ones and starts again. If anything goes wrong, nothing changes."),
                    [L.Text("Move and start again"), L.Text("Cancel")]) != 0) return false;
            bool moved = false;
            await shared.RunExclusiveAsync(L.Text("Data directory"), async () =>
            {
                SessionLog.Current?.Release();
                moved = await MoveAsync(() => Folders.Move([(home, newHome), (data, newData)], DataLocation.Pointer,
                    () => location.Choose(to)), home, newHome, ask, open);
            });
            SessionLog.Current?.Release(moved && Settings.EnvironmentHome is null ? Path.Combine(newHome, "logs") : null);
            if (!moved) return false;
            location.Use(to);
            settings.DataFolder = null;
            SettingsStore.DataDirectory = newData;
            settings.Save();
            return true;
        }
        if (to is not null && !DataLocation.CanAdopt(to))
        {
            ask(DialogKind.Warning, L.Text("Choose an empty folder"),
                L.Text("{0} holds other files. Choose an empty folder, a new one, or one that already is a Waypoint data directory.", to), [L.Text("OK")]);
            return false;
        }
        if (!UseAsItIs(home, newHome, ask)) return false;
        // This run keeps writing where it was, so that nothing of it lands on what the chosen folder holds.
        if (!Point(location, to, ask)) return false;
        settings.DataFolder = null;
        settings.Save();
        // A folder without settings gets this run's, so that the next start is not a first one.
        string kept = Path.Combine(newHome, "settings.json");
        if (!File.Exists(kept) && File.Exists(Path.Combine(home, "settings.json")))
            try
            {
                Directory.CreateDirectory(newHome);
                File.Copy(Path.Combine(home, "settings.json"), kept);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SessionLog.Current?.Write(e.ToString(), "WARN"); }
        return true;
    }

    public static bool FixedDataDirectory => Settings.EnvironmentHome is not null
        || Environment.GetEnvironmentVariable("WAYPOINT_DATA") is { Length: > 0 };

    public static string DataDirectoryDetail()
    {
        var location = DataLocation.Current;
        if (Settings.EnvironmentHome is { } home) return L.Text("WAYPOINT_HOME keeps the settings in {0}, so the data directory can't be changed here.", home);
        if (Environment.GetEnvironmentVariable("WAYPOINT_DATA") is { Length: > 0 })
            return L.Text("Unset WAYPOINT_DATA before changing the data directory. Current data folder: {0}", SettingsStore.DataDirectory);
        string text = location.Root is not { } root ? L.Text("In use: the standard folders, {0} and {1}", location.StandardHome, SettingsStore.DataDirectory)
            : location.IsPortable ? L.Text("Portable: everything is in {0}, beside Waypoint.", root) : L.Text("In use: {0}", root);
        if (location.Root is not null && !Same(SettingsStore.DataDirectory, location.Data))
            text += " " + L.Text("Operation logs and backups are in {0}.", SettingsStore.DataDirectory);
        return text;
    }

    /// <summary>The first start's question, asked before anything is kept: a portable install, or the standard folders; and,
    /// at any start, what to do when the chosen data directory is not there. False: the player closed it, and Waypoint ends
    /// without having chosen.</summary>
    public static bool AskWhereToKeepFiles(Ask ask)
    {
        var location = DataLocation.Current;
        if (Settings.EnvironmentHome is not null) return true;
        if (location.Unusable is { } unusable)
            return ask(DialogKind.Warning, L.Text("Waypoint's data directory can't be used"),
                L.Text("Waypoint cannot use {0}: {1}", unusable.Folder, unusable.Reason) + "\n\n"
                    + L.Text("You can go on with the standard folders for now, and the choice is kept. Or quit, and start again once the folder is back."),
                [L.Text("Go on for now"), L.Text("Quit")]) == 0;
        if (!NeedsFirstStartQuestion) return true;
        int answer = ask(DialogKind.Question, L.Text("Where should Waypoint keep its files?"),
            L.Text("Standard keeps settings, logs and save backups in your user folder. Portable keeps them in {0}, beside Waypoint, so they go where Waypoint goes. You can change this later in Settings.", location.PortableFolder),
            [L.Text("Standard"), L.Text("Portable"), L.Text("Quit")]);
        if (answer == 0) return true;
        if (answer != 1 || !Point(location, location.PortableFolder, ask)) return false;
        Directory.CreateDirectory(location.PortableFolder);
        location.Use(location.PortableFolder);
        return true;
    }

    /// <summary>Nothing is kept for this user yet, and both answers are possible.</summary>
    public static bool NeedsFirstStartQuestion => Settings.EnvironmentHome is null
        && Environment.GetEnvironmentVariable("WAYPOINT_DATA") is not { Length: > 0 }
        && DataLocation.Current.FirstStart && DataLocation.Current.CanBePortable;

    static bool Point(DataLocation location, string? root, Ask ask)
    {
        try { location.Choose(root); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ask(DialogKind.Error, L.Text("The data directory wasn't changed"), e.Message, [L.Text("OK")]);
            return false;
        }
    }

    static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static bool Within(string path, string folder) => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static bool Running(Shared shared, Ask ask)
    {
        if (!shared.IsLiveRunning && !shared.Monitor.Latest.Any(s => s.Running)) return false;
        ask(DialogKind.Info, L.Text("Stop LocalExile first"), L.Text("Waypoint moves its files only while nothing runs. Press Stop playing, then try again."), [L.Text("OK")]);
        return true;
    }

    static bool Writable(string folder, Ask ask)
    {
        if (Folders.Unusable(folder) is not { } why) return true;
        ask(DialogKind.Warning, L.Text("That folder can't be used"), L.Text("Waypoint cannot write to {0}: {1}", folder, why), [L.Text("OK")]);
        return false;
    }

    static bool UseAsItIs(string from, string to, Ask ask) => ask(DialogKind.Question, L.Text("{0} is not empty", to),
        L.Text("Waypoint moves files only into an empty folder. You can use this one as it is, with what is in it; the files in {0} stay there.", from),
        [L.Text("Use it as it is"), L.Text("Cancel")]) == 0;

    static async Task<bool> MoveAsync(Func<IReadOnlyList<string>> move, string from, string to, Ask ask, Action<string> open)
    {
        IReadOnlyList<string> left;
        try { left = await Task.Run(move); }
        catch (IOException e)
        {
            if (ask(DialogKind.Error, L.Text("The files weren't moved"),
                    e.Message + "\n\n" + L.Text("Waypoint still uses {0}. You can move the files yourself, then choose the new folder again and pick Use it as it is.", from),
                    [L.Text("Open both folders"), L.Text("OK")]) == 0)
            {
                open(from);
                if (Directory.Exists(to)) open(to);
            }
            return false;
        }
        if (left.Count > 0)
            ask(DialogKind.Info, L.Text("Some old files stayed behind"),
                L.Text("Everything is in {0}, but these could not be removed from {1}; you can delete them:", to, from) + "\n" + string.Join("\n", left.Take(10)),
                [L.Text("OK")]);
        return true;
    }

    static void SaveBackups(Settings settings, string? chosen)
    {
        settings.BackupsFolder = chosen is { Length: > 0 } ? Path.GetFullPath(chosen.Trim()) : null;
        settings.Save();
    }

    /// <summary>The Linux Wine prefix (null: WINEPREFIX, else Waypoint's own). Nothing is moved: the game sets a new prefix up
    /// when it starts in it, and the old one stays where it is.</summary>
    public static void ChangeWinePrefix(Settings settings, string? chosen, Ask ask)
    {
        settings.WinePrefix = chosen is { Length: > 0 } ? Path.GetFullPath(chosen.Trim()) : null;
        settings.Save();
        Platform.ChosenGamePrefix = settings.WinePrefix;
        ask(DialogKind.Info, L.Text("The game uses it from its next start"), L.Text("The old prefix stays where it is: {0}", Platform.GamePrefix), [L.Text("OK")]);
    }

    /// <summary>The program for a tool (null: found as before). One that does not answer when asked its version is used only
    /// when the player says so. True when it was saved.</summary>
    public static async Task<bool> ChangeToolAsync(Settings settings, string tool, string? chosen, Ask ask)
    {
        string? program = chosen is { Length: > 0 } ? chosen.Trim().Trim('"') : null;
        if (program is not null && !File.Exists(program))
        {
            ask(DialogKind.Warning, L.Text("That program isn't there"), program, [L.Text("OK")]);
            return false;
        }
        var before = new Dictionary<string, string>(settings.Tools, StringComparer.OrdinalIgnoreCase);
        if (program is null) settings.Tools.Remove(tool); else settings.Tools[tool] = program;
        ToolPaths.Choose(settings.Tools);
        if (program is not null && await ToolPaths.VersionAsync(tool) is null
            && ask(DialogKind.Warning, L.Text("{0} didn't answer", program), L.Text("Asked its version, it did not answer. Use it anyway?"),
                [L.Text("Use it anyway"), L.Text("Cancel")]) != 0)
        {
            settings.Tools = before;
            ToolPaths.Choose(before);
            return false;
        }
        settings.Save();
        return true;
    }

    // ---- LocalExile's game settings profiles (Windows), as Mod Organizer's profiles: a folder each under
    // Documents\My Games\Path of Exile, the active one named in Client\config.json. Every folder there is listed; only those
    // made here can be renamed or removed, never the active one, and there is always one left. ----

    const string Client = "Client";

    /// <summary>A profile as the Profiles window and the Play picker list it.</summary>
    public sealed record GameProfile(string Name, bool Active, bool Made);

    /// <summary>The active profile, by name (null when the client uses the normal settings, or has none yet).</summary>
    public static string? GameSettingsFolder() => Directory.Exists(Client) ? ClientSettings.Profile(Client) : null;

    /// <summary>Every profile there is, the active one and those made here marked.</summary>
    public static IReadOnlyList<GameProfile> GameProfiles(Settings settings)
    {
        string? active = GameSettingsFolder();
        var names = ClientSettings.Profiles().ToList();
        // The client names a folder that is not there (deleted by hand): it is still the one in use, and the game makes it anew.
        if (active is not null && !names.Contains(active, StringComparer.OrdinalIgnoreCase)) names.Add(active);
        return [.. names.Order(StringComparer.OrdinalIgnoreCase).Select(name => new GameProfile(name, string.Equals(name, active, StringComparison.OrdinalIgnoreCase),
            settings.MadeGameSettings.Contains(name, StringComparer.OrdinalIgnoreCase)))];
    }

    /// <summary>The player's own profiles: the default Waypoint gives a client, those made here, and the active one. The other
    /// folders there are listed after them, and not on Play.</summary>
    public static bool IsYours(GameProfile profile) =>
        profile.Made || profile.Active || string.Equals(profile.Name, ClientSettings.DefaultProfile, StringComparison.OrdinalIgnoreCase);

    /// <summary>Rename is offered for a profile made here that is not the active one.</summary>
    public static bool CanRename(Settings settings, string name) =>
        settings.MadeGameSettings.Contains(name, StringComparer.OrdinalIgnoreCase) && !string.Equals(name, GameSettingsFolder(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Remove too, and never the last profile.</summary>
    public static bool CanRemove(Settings settings, string name) => CanRename(settings, name) && ClientSettings.Profiles().Count > 1;

    /// <summary>What the Settings row and the Profiles window say: the profile in use, and what a switch reaches.</summary>
    public static string GameSettingsDetail()
    {
        if (!Directory.Exists(Client)) return L.Text("No game client yet: the setup guide adds one.");
        var state = ClientSettings.Read(Client);
        string text = state.Kind == ClientSettingsKind.Separate
            ? L.Text("In use: {0}", Path.GetDirectoryName(state.ConfigFile) ?? state.ConfigFile)
            : L.Text("In use: your normal Path of Exile settings ({0}). Select or create a profile to give LocalExile its own.", ClientSettings.Documents);
        if (ClientSettings.IsLink(Client)) text += " " + L.Text("This game client is shared with other LocalExile copies: a switch changes theirs too.");
        return text;
    }

    static bool Closed(Shared shared, Ask ask)
    {
        if (!shared.Monitor.Latest.Any(s => s.Service == Service.Client && s.Running)) return true;
        ask(DialogKind.Info, L.Text("Close the game first"), L.Text("The game reads its settings when it starts."), [L.Text("OK")]);
        return false;
    }

    static bool Named(string name, Ask ask)
    {
        if (ClientSettings.ValidProfile(name)) return true;
        ask(DialogKind.Warning, L.Text("Choose another name"), L.Text("A plain folder name, without \\ / : * ? \" < > |."), [L.Text("OK")]);
        return false;
    }

    static void Made(Settings settings, string name)
    {
        if (settings.MadeGameSettings.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        settings.MadeGameSettings.Add(name);
        settings.Save();
    }

    /// <summary>Select: the client uses this profile from its next start; only config.json changes. True when it did.</summary>
    public static bool UseGameSettings(Shared shared, string name, Ask ask)
    {
        if (!Directory.Exists(Client) || !Closed(shared, ask)) return false;
        if (ClientSettings.IsLink(Client) && ask(DialogKind.Warning, L.Text("Switch for every copy?"),
                L.Text("This game client is shared with other LocalExile copies, so they will use {0} too.", name),
                [L.Text("Switch"), L.Text("Cancel")]) != 0) return false;
        try { ClientSettings.UseProfile(Client, name); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ask(DialogKind.Error, L.Text("The game settings weren't switched"),
                e.Message + "\n\n" + L.Text("Nothing was changed. The file that names them is {0}.", Path.GetFullPath(Path.Combine(Client, "config.json"))), [L.Text("OK")]);
            return false;
        }
    }

    /// <summary>Create (<paramref name="from"/> null: from the normal settings, no login, preferred network mode) or Copy (from that profile,
    /// as it is, without its saved login). The new profile is listed, not selected. True when it was made.</summary>
    public static bool CreateGameSettings(Shared shared, string name, string? from, Ask ask)
    {
        name = name.Trim();
        if (!Named(name, ask)) return false;
        try { ClientSettings.CreateProfile(name, from, preferLockstep: Repo.PrefersLockstep()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ask(DialogKind.Error, L.Text("The profile wasn't made"), e.Message, [L.Text("OK")]);
            return false;
        }
        Made(shared.Settings, name);
        return true;
    }

    /// <summary>Rename: a profile made here, not the active one. True when it was renamed.</summary>
    public static bool RenameGameSettings(Shared shared, string name, string newName, Ask ask)
    {
        newName = newName.Trim();
        if (!CanRename(shared.Settings, name) || !Named(newName, ask)) return false;
        try { ClientSettings.RenameProfile(name, newName, Client); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ask(DialogKind.Error, L.Text("The profile wasn't renamed"), e.Message, [L.Text("OK")]);
            return false;
        }
        shared.Settings.MadeGameSettings.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        Made(shared.Settings, newName);
        return true;
    }

    /// <summary>Remove: a profile made here, not the active one, never the last, to the Recycle Bin after the player says so; its
    /// saved login goes with it. True when it went.</summary>
    public static bool RemoveGameSettings(Shared shared, string name, Ask ask)
    {
        if (!CanRemove(shared.Settings, name)) return false;
        string folder = Path.Combine(ClientSettings.Documents, name);
        if (ask(DialogKind.Warning, L.Text("Remove {0}?", name),
                L.Text("Its game settings and saved login go to the Recycle Bin, where you can restore them. Another LocalExile copy that uses it would start without them.") + "\n\n" + folder,
                [L.Text("Remove"), L.Text("Cancel")]) != 0) return false;
        try
        {
            if (Directory.Exists(folder))
#if WINDOWS
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(folder, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
#else
                Directory.Delete(folder, recursive: true);
#endif
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            ask(DialogKind.Error, L.Text("{0} wasn't removed", name), e.Message + "\n\n" + L.Text("You can delete the folder yourself: {0}", folder), [L.Text("OK")]);
            return false;
        }
        shared.Settings.MadeGameSettings.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        shared.Settings.Save();
        return true;
    }

    /// <summary>What a row says under its field: the version and program in use, or why there is none.</summary>
    public static async Task<string> DescribeToolAsync(Settings settings, string tool)
    {
        string? chosen = settings.Tools.GetValueOrDefault(tool);
        var found = await ToolPaths.VersionAsync(tool);
        string now = found is { } f ? L.Text("In use: {0} ({1})", f.Version, f.Program) : L.Text("Not found");
        return chosen is { Length: > 0 } && ToolPaths.Usable(tool) is null ? L.Text("{0} is not there, so Waypoint finds it itself.", chosen) + " " + now : now;
    }
}
