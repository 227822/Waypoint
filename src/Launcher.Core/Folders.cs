namespace Launcher.Core;

/// <summary>
/// The folders the player chose for Waypoint's data (Settings → Folders and tools): whether one can be used, and moving what
/// is in one to another. A move never leaves the player with less than they had: everything is copied and checked before the
/// old files go, and a failure removes the copies and leaves the old folder as it was.
/// </summary>
public static class Folders
{
    /// <summary>Why Waypoint cannot keep files in <paramref name="folder"/> (it cannot be made, or nothing can be written there);
    /// null when it can.</summary>
    public static string? Unusable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".waypoint-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (IOException) when (File.Exists(folder))
        {
            return L.Text("The path points to a file.");
        }
        catch (UnauthorizedAccessException)
        {
            return L.Text("Access to this folder was denied.");
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        {
            return e.Message;
        }
    }

    /// <summary>Whether a folder holds nothing (or is not there yet), but for a file named <paramref name="except"/>.</summary>
    public static bool Empty(string folder, string? except = null) => !Directory.Exists(folder)
        || Directory.EnumerateFileSystemEntries(folder).All(entry => Path.GetFileName(entry) == except);

    /// <summary>Everything in <paramref name="from"/> into <paramref name="to"/>, which must be empty or new, with neither inside
    /// the other. Throws <see cref="IOException"/> with the reason; nothing is lost then. Old files that cannot be removed
    /// after the copy stay behind (the new folder has them all) and are returned.</summary>
    public static IReadOnlyList<string> Move(string from, string to)
    {
        if (!Same(Full(from), Full(to)) && !Inside(Full(from), Full(to)) && !Inside(Full(to), Full(from)) && !Empty(to))
            throw new IOException(L.Text("{0} is not empty. Choose an empty folder or a new one.", Full(to)));
        return Move([(from, to)]);
    }

    /// <summary>Several folders' contents, each into its own, as one move: no file that is there is overwritten, and a failure
    /// takes back all that was copied. A folder of the list that lies inside another one of it goes where its own pair says.
    /// Files named <paramref name="leave"/> at the top of a folder stay where they are.</summary>
    public static IReadOnlyList<string> Move(IReadOnlyList<(string From, string To)> folders, string? leave = null, Action? beforeCleanup = null)
    {
        var pairs = folders.Select(pair => (From: Full(pair.From), To: Full(pair.To))).ToList();
        var moving = pairs.Where(pair => !Same(pair.From, pair.To)).ToList();
        foreach (var (from, to) in moving)
        {
            if (!ModCatalog.Physical(from) || !ModCatalog.Physical(to))
                throw new IOException(L.Text("Waypoint cannot move linked files or folders."));
            if (pairs.Any(p => Same(p.From, to) || Inside(p.From, to) || Inside(to, p.From)))
                throw new IOException(L.Text("One of these folders is inside the other: {0}, {1}.", from, to));
            if (Unusable(to) is { } why) throw new IOException(L.Text("Waypoint cannot write to {0}: {1}", to, why));
        }

        var files = new List<(string Source, string Target)>();
        var directories = new List<string>();
        var created = new List<string>();
        var copied = new List<string>();
        void Make(string folder)
        {
            if (Directory.Exists(folder)) return;
            if (Path.GetDirectoryName(folder) is { } parent) Make(parent);
            Directory.CreateDirectory(folder);
            created.Add(folder);
        }
        try
        {
            foreach (var (from, to) in moving)
            {
                if (!Directory.Exists(from)) continue;
                // Another pair's folder inside this one is that pair's to move.
                bool Own(string path) => !pairs.Any(other => Inside(other.From, from) && (Same(path, other.From) || Inside(path, other.From)));
                void Collect(string folder)
                {
                    directories.Add(folder);
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        if (!Own(entry.FullName)) continue;
                        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new IOException(L.Text("Waypoint cannot move linked files or folders."));
                        string relative = Path.GetRelativePath(from, entry.FullName);
                        if (entry is DirectoryInfo)
                        {
                            Make(Path.Combine(to, relative));
                            Collect(entry.FullName);
                        }
                        else if (!string.Equals(relative, leave, Comparison))
                            files.Add((entry.FullName, Path.Combine(to, relative)));
                    }
                }
                Collect(from);
            }
            foreach (var (source, target) in files)
            {
                Make(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
                copied.Add(target);
                if (new FileInfo(target).Length != new FileInfo(source).Length) throw new IOException(L.Text("{0} was not copied whole.", source));
            }
            // Publish the new location while rollback can still leave every original in place.
            beforeCleanup?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The old folders are untouched; only what this move made goes.
            foreach (string file in copied) try { File.Delete(file); } catch (Exception c) when (c is IOException or UnauthorizedAccessException) { }
            foreach (string folder in Enumerable.Reverse(created)) try { Directory.Delete(folder); } catch (Exception c) when (c is IOException or UnauthorizedAccessException) { }
            throw new IOException(L.Text("The files could not be moved, and nothing was changed: {0}", e.Message), e);
        }

        var left = new List<string>();
        foreach (var (source, _) in files)
            try { File.Delete(source); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add(source); }
        // Deepest first; a folder that still holds something stays.
        foreach (string folder in directories.OrderByDescending(folder => folder.Length))
            try { Directory.Delete(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return left;
    }

    static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static bool Same(string a, string b) => string.Equals(a, b, Comparison);
    static bool Inside(string path, string folder) => path.StartsWith(folder + Path.DirectorySeparatorChar, Comparison);
}
