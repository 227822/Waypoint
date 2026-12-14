namespace Launcher.Core;

/// <summary>
/// Where Waypoint keeps its own files. By default two folders in the user's local data: <see cref="StandardHome"/> (settings,
/// saved items, logs) and <see cref="StandardData"/> (operation logs, the adapter, backups). A player can put both in one data
/// directory instead: the settings at its root and the rest in <c>data</c> under it. A data directory beside the program is a
/// portable install. The choice cannot be in the settings it locates, so it is a one-line file (<see cref="Pointer"/>): beside
/// the program for a folder there, written relative so that it moves with the program, else in <see cref="StandardHome"/>.
/// </summary>
public sealed class DataLocation
{
    public const string Pointer = "waypoint.location";
    /// <summary>A portable install's data directory, under the program's folder.</summary>
    public const string PortableName = "WaypointData";

    readonly string _program, _local;

    public DataLocation(string programFolder, string localData)
    {
        _program = Full(programFolder);
        _local = Full(localData);
        Read();
    }

    /// <summary>The running Waypoint's, read once from beside the program and from the user's local data.</summary>
    public static DataLocation Current => _current ??= new(ProgramFolder, Platform.LocalData);
    static DataLocation? _current;

    /// <summary>The folder of the program's own file: the AppImage's (not the image it runs in), else the exe's. Started as
    /// <c>dotnet Waypoint.dll</c>, the dll's.</summary>
    public static string ProgramFolder
    {
        get
        {
            string? file = OperatingSystem.IsWindows() ? Environment.ProcessPath : LauncherFile.Running() ?? Environment.ProcessPath;
            return file is null || Path.GetFileNameWithoutExtension(file).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? AppContext.BaseDirectory : Path.GetDirectoryName(file)!;
        }
    }

    public string StandardHome => Path.Combine(_local, "Waypoint");
    public string StandardData => Path.Combine(_local, "EmulatorWorkspaceLauncher");
    public string PortableFolder => Path.Combine(_program, PortableName);

    /// <summary>The chosen data directory; null: the standard two folders.</summary>
    public string? Root { get; private set; }
    /// <summary>A data directory that is chosen but cannot be used now, and why: the standard folders stand in for this run,
    /// and the choice stays.</summary>
    public (string Folder, string Reason)? Unusable { get; private set; }
    public bool IsPortable => Root is not null && Same(Root, PortableFolder);
    public string Home => HomeOf(Root);
    public string Data => DataOf(Root);
    public string HomeOf(string? root) => root ?? StandardHome;
    public string DataOf(string? root) => root is null ? StandardData : Path.Combine(root, "data");

    /// <summary>Nothing is chosen and no Waypoint, nor the launcher before it, has kept anything for this user: the first
    /// start, when a portable install can be offered.</summary>
    public bool FirstStart => Root is null && Unusable is null
        && !File.Exists(Path.Combine(StandardHome, "settings.json"))
        && !File.Exists(Path.Combine(_local, "LocalExile", "launcher.json"))
        && (!Directory.Exists(StandardData) || !Directory.EnumerateFileSystemEntries(StandardData).Any());

    /// <summary>A portable install can be made: the program's own folder takes files.</summary>
    public bool CanBePortable
    {
        get
        {
            try { return Folders.Unusable(_program) is null && !File.Exists(PortableFolder) && CanAdopt(PortableFolder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    // A generic settings.json is common in unrelated folders. Never adopt one and move its siblings later.
    public static bool CanAdopt(string folder)
    {
        try
        {
            string file = Path.Combine(folder, "settings.json");
            if (!ModCatalog.Physical(file)) return false;
            if (Folders.Empty(folder)) return true;
            if (!File.Exists(file) || new FileInfo(file).Length > 16 * 1024 * 1024) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("ServerPath", out _)
                && doc.RootElement.TryGetProperty("AutomaticBackups", out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
    }

    void Read()
    {
        foreach (string pointer in new[] { Path.Combine(_program, Pointer), Path.Combine(StandardHome, Pointer) })
        {
            string folder;
            try
            {
                if (!File.Exists(pointer) || File.ReadAllText(pointer).Trim() is not { Length: > 0 } line) continue;
                folder = Full(Path.Combine(Path.GetDirectoryName(pointer)!, line));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { continue; }
            if (Folders.Unusable(folder) is { } why) Unusable = (folder, why);
            else Root = folder;
            return;
        }
    }

    /// <summary>The next start's data directory (null or the standard home: the standard folders), noted in the one pointer
    /// there then is. This run goes on where it was until <see cref="Use"/>. No file is moved.</summary>
    public void Choose(string? root)
    {
        if (root is not null) root = Full(root);
        if (root is not null && Same(root, StandardHome)) root = null;
        string beside = Path.Combine(_program, Pointer), own = Path.Combine(StandardHome, Pointer);
        bool inside = root is not null && (Same(root, _program) || root.StartsWith(_program + Path.DirectorySeparatorChar, Comparison));
        string pointer = inside ? beside : own, other = inside ? own : beside;
        if (root is null)
        {
            // The program pointer takes precedence. Keep it active until the last step.
            Delete(own);
            Delete(beside);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
        string staged = pointer + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staged, inside ? Path.GetRelativePath(_program, root) : root);
            File.Move(staged, pointer, overwrite: true);
            if (!Same(pointer, other))
            {
                try { Delete(other); }
                catch
                {
                    Delete(pointer);
                    throw;
                }
            }
        }
        finally { Delete(staged); }
    }

    /// <summary>This run keeps its files in <paramref name="root"/> from now on: they have been moved there.</summary>
    public void Use(string? root)
    {
        Root = root is null || Same(Full(root), StandardHome) ? null : Full(root);
        Unusable = null;
    }

    static void Delete(string file) { if (File.Exists(file)) File.Delete(file); }
    static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static bool Same(string a, string b) => string.Equals(a, b, Comparison);
}
