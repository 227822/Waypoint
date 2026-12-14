using Launcher.Core;

namespace Waypoint.Tests;

public sealed class DataLocationTests : IDisposable
{
    readonly string _top = Path.Combine(Path.GetTempPath(), "waypoint-location-" + Guid.NewGuid().ToString("N"));
    string Program => Path.Combine(_top, "program");
    string Local => Path.Combine(_top, "local");
    DataLocation Read() => new(Program, Local);

    public DataLocationTests() => Directory.CreateDirectory(Program);
    public void Dispose() { if (Directory.Exists(_top)) Directory.Delete(_top, true); }

    [Fact]
    public void With_nothing_chosen_the_two_standard_folders_are_used_and_an_empty_user_is_a_first_start()
    {
        var location = Read();
        Assert.Null(location.Root);
        Assert.Equal(Path.Combine(Local, "Waypoint"), location.Home);
        Assert.Equal(Path.Combine(Local, "EmulatorWorkspaceLauncher"), location.Data);
        Assert.True(location.FirstStart);
        Assert.True(location.CanBePortable);
    }

    [Theory]
    [InlineData("Waypoint", "settings.json")]
    [InlineData("LocalExile", "launcher.json")]
    [InlineData("EmulatorWorkspaceLauncher", "settings.json")]
    public void Anything_kept_before_means_no_first_start(string folder, string file)
    {
        Directory.CreateDirectory(Path.Combine(Local, folder));
        File.WriteAllText(Path.Combine(Local, folder, file), "{}");
        Assert.False(Read().FirstStart);
    }

    [Fact]
    public void A_portable_choice_is_written_beside_the_program_and_moves_with_it()
    {
        var location = Read();
        location.Choose(location.PortableFolder);
        Assert.Equal(DataLocation.PortableName, File.ReadAllText(Path.Combine(Program, DataLocation.Pointer)));
        Assert.Null(location.Root);

        string moved = Path.Combine(_top, "moved");
        Directory.Move(Program, moved);
        var there = new DataLocation(moved, Local);
        Assert.True(there.IsPortable);
        Assert.Equal(Path.Combine(moved, DataLocation.PortableName), there.Home);
        Assert.Equal(Path.Combine(there.Home, "data"), there.Data);
        Assert.False(there.FirstStart);
    }

    [Fact]
    public void There_is_one_pointer_at_a_time_and_none_for_the_standard_folders()
    {
        string own = Path.Combine(Local, "Waypoint", DataLocation.Pointer), beside = Path.Combine(Program, DataLocation.Pointer);
        string elsewhere = Path.Combine(_top, "elsewhere");
        var location = Read();
        location.Choose(elsewhere);
        Assert.True(File.Exists(own));
        Assert.Equal(elsewhere, Read().Root);
        location.Choose(location.PortableFolder);
        Assert.False(File.Exists(own));
        Assert.True(Read().IsPortable);
        location.Choose(null);
        Assert.False(File.Exists(beside));
        Assert.False(File.Exists(own));
        Assert.Null(Read().Root);
    }

    [Fact]
    public void A_folder_that_cannot_be_used_is_said_and_kept()
    {
        string file = Path.Combine(_top, "a-file");
        File.WriteAllText(file, "");
        File.WriteAllText(Path.Combine(Program, DataLocation.Pointer), file);
        var location = Read();
        Assert.Null(location.Root);
        Assert.Equal(file, location.Unusable?.Folder);
        Assert.False(location.FirstStart);
        Assert.True(File.Exists(Path.Combine(Program, DataLocation.Pointer)));
    }

    [Fact]
    public void Settings_and_data_move_into_one_directory_and_back()
    {
        string home = Path.Combine(Local, "Waypoint"), data = Path.Combine(Local, "EmulatorWorkspaceLauncher");
        string root = Path.Combine(Program, DataLocation.PortableName), rootData = Path.Combine(root, "data");
        Write(Path.Combine(home, "settings.json"), "own");
        Write(Path.Combine(home, DataLocation.Pointer), "pointer");
        Write(Path.Combine(home, "logs", "waypoint.log"), "log");
        Write(Path.Combine(data, "settings.json"), "old");
        Write(Path.Combine(data, "backups", "a", "saves.db"), "saves");

        Assert.Empty(Folders.Move([(home, root), (data, rootData)], DataLocation.Pointer));
        Assert.Equal("own", File.ReadAllText(Path.Combine(root, "settings.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(rootData, "settings.json")));
        Assert.Equal("saves", File.ReadAllText(Path.Combine(rootData, "backups", "a", "saves.db")));
        Assert.Equal([Path.Combine(home, DataLocation.Pointer)], Directory.GetFileSystemEntries(home));
        Assert.False(Directory.Exists(data));

        Assert.Empty(Folders.Move([(root, home), (rootData, data)], DataLocation.Pointer));
        Assert.Equal("own", File.ReadAllText(Path.Combine(home, "settings.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(home, "data")));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_move_of_two_folders_that_would_overwrite_changes_nothing()
    {
        string one = Path.Combine(_top, "one"), two = Path.Combine(_top, "two"), to = Path.Combine(_top, "to"), other = Path.Combine(_top, "other");
        Write(Path.Combine(one, "a"), "1");
        Write(Path.Combine(two, "b"), "2");
        Write(Path.Combine(other, "b"), "kept");

        Assert.Throws<IOException>(() => Folders.Move([(one, to), (two, other)]));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(other, "b")));
        Assert.True(File.Exists(Path.Combine(one, "a")));
        Assert.True(File.Exists(Path.Combine(two, "b")));
        Assert.Empty(Directory.GetFileSystemEntries(to));
    }

    [Fact]
    public void Failed_location_switch_keeps_the_old_files_and_removes_copies()
    {
        string from = Path.Combine(Local, "Waypoint"), to = Read().PortableFolder;
        Write(Path.Combine(from, "settings.json"), "original");
        Directory.CreateDirectory(Path.Combine(Program, DataLocation.Pointer));
        Assert.Throws<IOException>(() => Folders.Move([(from, to)], DataLocation.Pointer, () => Read().Choose(to)));
        Assert.Equal("original", File.ReadAllText(Path.Combine(from, "settings.json")));
        Assert.True(Folders.Empty(to));
    }

    [Fact]
    public void A_destination_inside_the_other_source_is_refused()
    {
        string home = Read().StandardHome, data = Read().StandardData;
        Write(Path.Combine(data, "backup"), "kept");
        string to = Path.Combine(data, "nested");
        Assert.Throws<IOException>(() => Folders.Move([(home, to), (data, Path.Combine(_top, "out"))]));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(data, "backup")));
    }

    [Fact]
    public void First_start_does_not_adopt_another_applications_settings()
    {
        string folder = Read().PortableFolder;
        Write(Path.Combine(folder, "settings.json"), "{}");
        Assert.False(Read().CanBePortable);
        Write(Path.Combine(folder, "settings.json"), """{"ServerPath":null,"AutomaticBackups":true}""");
        Assert.True(Read().CanBePortable);
    }

    static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
}
