using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace Waypoint;

/// <summary>Waypoint on Linux. As on Windows it works from the chosen checkout or release install, whose path is in the
/// settings (Settings.ServerPath), and everything it does goes through the shared engine.</summary>
sealed class App : Avalonia.Application
{
    public static App Instance { get; private set; } = null!;
    public Settings Settings { get; private set; } = new();
    /// <summary>The folder the settings named when they were read: the guide and <see cref="Open"/> save their own.</summary>
    string? _saved;

    public override void Initialize()
    {
        Instance = this;
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        AvaloniaXamlLoader.Load(this);
    }

    public void Prepare()
    {
        GitHubTokenStore.CaptureEnvironmentToken();
        Settings = Settings.Load();
        _saved = Settings.ServerPath;
        DepotTool.Bundled ??= () => typeof(App).Assembly.GetManifestResourceStream("Bundled/DepotDownloader.zip");
        AppTheme.Apply(Settings.Appearance);
        // Waypoint's own log, from the first moment: the setup guide runs before there is a checkout.
        SessionLog.Open(SupportReport.LogFolder, $"Waypoint {Updates.Current} · {Environment.OSVersion} · .NET {Environment.Version}");
        // Path validation prepares warnings for the window in the selected language.
        L.Current.SetLanguage(Settings.Language);
        // The player's folders and tools, before anything reads a folder or starts a tool.
        Settings.ApplyPaths();
        Repo.UseLocalProfile = Settings.UseLocalProfile;
        string? root = Repo.Find(Program.Checkout ?? Settings.ServerPath, Environment.CurrentDirectory);
        if (root is not null) Open(root);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Where Waypoint keeps its files is settled before any of them is read or written. A question needs the main loop.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime asking
            && (PathChoices.NeedsFirstStartQuestion || DataLocation.Current.Unusable is not null))
        {
            asking.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            L.Current.SetLanguage("");
            AppTheme.Apply(null);
            Dispatcher.UIThread.Post(() =>
            {
                if (!PathChoices.AskWhereToKeepFiles((kind, title, message, buttons) => Dialog.Show(null, kind, title, message, null, buttons)))
                {
                    asking.Shutdown(0);
                    return;
                }
                Start(late: true);
                // Kept at once, so that the question is not asked again.
                if (!File.Exists(Path.Combine(Settings.Home, "settings.json"))) Settings.Save();
            });
        }
        else Start(late: false);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The settings and the window. <paramref name="late"/>: the lifetime has started, so the window is shown here.</summary>
    void Start(bool late)
    {
        try { Prepare(); }
        catch (IOException ex) when (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopStartup)
        {
            SessionLog.Current?.Write("Could not open Waypoint: " + ex, "ERROR");
            desktopStartup.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            Dispatcher.UIThread.Post(() =>
            {
                Dialog.Tell(null, DialogKind.Error, L.Text("Could not open Waypoint"), ex.Message);
                desktopStartup.Shutdown(1);
            });
            return;
        }
        // As on Windows: a failed click is reported and Waypoint keeps running.
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            SessionLog.Current?.Write("Unexpected error: " + e.Exception, "ERROR");
            try
            {
                Directory.CreateDirectory(Repo.Logs);
                File.AppendAllText(Path.Combine(Repo.Logs, "launcher-crash.log"), $"{DateTime.Now:O}\n{e.Exception}\n\n");
            }
            catch (Exception io) when (io is IOException or UnauthorizedAccessException) { }
            Dialog.Tell(null, DialogKind.Error, L.Text("Unexpected error"), L.Text("Something failed; Waypoint keeps running. The details help a bug report."), e.Exception.ToString());
        };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (string.IsNullOrEmpty(Repo.Find(Environment.CurrentDirectory, Environment.CurrentDirectory)))
            {
                // The first start's questions are windows too; closing one must not end the application. It runs once the
                // main loop does, which ending Waypoint needs.
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                Dispatcher.UIThread.Post(() => FirstStart.Run(desktop));
            }
            else
            {
                desktop.MainWindow = new MainWindow();
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
                if (late) desktop.MainWindow.Show();
            }
        }
    }

    /// <summary>The folder picker until it gives a server checkout; null when the player cancels.</summary>
    internal static string? ChooseServer(Window owner)
    {
        string start = Repo.Suggested(Path.TrimEndingDirectorySeparator(LaunchFolder));
        while (true)
        {
            if (Ui.PickFolder(owner, L.Text("LocalExile server checkout (the folder with GameServer.slnx)"), start) is not { } folder) return null;
            if (Repo.IsRoot(folder) || LocalExileReleases.IsInstall(folder)) return Path.GetFullPath(folder);
            Dialog.Tell(owner, DialogKind.Warning, L.Text("Not a server checkout"),
                L.Text("{0} has no GameServer.slnx and scripts\\dev\\live.ps1.", folder), ok: L.Text("Choose again"));
            start = folder;
        }
    }

    /// <summary>Another LocalExile folder: Waypoint starts again on it (every section reads from the old one), and no file of
    /// either folder is moved. Every way of changing folder comes through here. What still runs is stopped first on the
    /// user's word (<see cref="Editions.ReadyToLeaveAsync"/>; <paramref name="asked"/>: the caller has seen to it), and the
    /// folder is saved only once nothing can refuse the close: an operation in progress is the one thing that does, and a
    /// folder saved before a refused close would open at the next start instead. <paramref name="createAccount"/>: the
    /// next start opens the Create account dialog, noted only with the folder. <paramref name="before"/>: a last question
    /// of the caller's, asked once what ran has been seen to; false gives the change up. True when Waypoint is starting
    /// again; false when everything is as it was.</summary>
    internal static async Task<bool> SwitchServerAsync(Window owner, Shared shared, string? chosen = null, bool asked = false, bool createAccount = false,
        Func<Task<bool>>? before = null)
    {
        // One change of folder at a time: the first is stopping what runs.
        if (shared.Leaving) return false;
        // The folder in use, not the saved one: started with a folder as its argument, they differ.
        if ((chosen ?? ChooseServer(owner)) is not { } root || Editions.SameFolder(root, Environment.CurrentDirectory)) return false;
        try
        {
            if (!asked && !await Editions.ReadyToLeaveAsync(shared, root, (kind, title, message, buttons) => Dialog.Show(owner, kind, title, message, null, buttons))) return false;
            if (shared.IsLiveRunning)
            {
                Dialog.Tell(owner, DialogKind.Info, L.Text("{0} is still running", shared.BusyWith), L.Text("Wait for the current operation before changing checkout."));
                return false;
            }
            if (before is not null && !await before()) return false;
            var settings = shared.Settings;
            shared.Logs.Write($"change of folder: from {Environment.CurrentDirectory} to {root}", Severity.Info);
            Editions.LeftFor(settings, root, Repo.IsInstall ? null : Environment.CurrentDirectory);
            FolderList.Add(settings, root);
            settings.ServerPath = root;
            if (createAccount) settings.CreateAccountOnStart = true;
            settings.Save();
        }
        // Up to here the window did not close once Waypoint had begun to stop what ran: now it may, or is usable again.
        finally { shared.Leaving = false; }
        Restart(owner);
        return true;
    }

    /// <summary>Waypoint again, once this one has exited: after a change every section reads anew (its folders, say). The
    /// window is not asked what to do with what runs and leaves it as it is (<see cref="MainWindow.ExitNow"/>): a close
    /// that could be cancelled would leave this Waypoint open with the next one still to start.</summary>
    internal static void Restart(Window owner)
    {
        if (Instance.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Exit += (_, _) => StartAgain();
        if (owner is MainWindow window) window.ExitNow();
        else owner.Close();
    }

    static void StartAgain()
    {
        // From an AppImage the process runs inside the image, which is gone once it exits: the AppImage itself starts again.
        if ((Updates.RunningExe ?? Environment.ProcessPath) is not { } exe) return;
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        // Started as `dotnet Waypoint.dll`, the process is dotnet.
        if (Path.GetFileNameWithoutExtension(exe) == "dotnet") start.ArgumentList.Add(typeof(App).Assembly.Location);
        Process.Start(start)?.Dispose();
    }

    /// <summary>The folder Waypoint was started from: the AppImage's, not the image it runs in, which is only mounted while it
    /// runs; else the program's own.</summary>
    internal static string LaunchFolder => Updates.RunningExe is { } image ? Path.GetDirectoryName(image)! : AppContext.BaseDirectory;

    /// <summary>A colour of the theme by its name, as on Windows.</summary>
    public static IBrush Brush(string name) => Instance.TryGetResource(name, null, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    /// <summary>Every path of the server's tools is relative to its root (its AGENTS.md).</summary>
    public void Open(string root)
    {
        // A source copy its user went to on purpose (the guide, the chooser, a folder as the argument, the folder Waypoint
        // was started in) is Advanced mode's, with nothing to choose there. A picture changes nothing.
        bool arrived = !Program.Rendering && Editions.Arrived(Settings, root, _saved);
        if (Settings.ServerPath != root || arrived) { Settings.ServerPath = root; Settings.Save(); }
        Environment.CurrentDirectory = root;
        Repo.IsInstall = LocalExileReleases.IsInstall(root);
        if (Repo.IsInstall) Repo.ClientVersion = LocalExileReleases.Installed(root);
        SessionLog.Current?.Write("Folder: " + root);
        foreach (string detail in SupportReport.Details(Editions.Advanced(Settings))) SessionLog.Current?.Write(detail);
        Editions.Remember(Settings, root);
        if (!Program.Rendering) GameSettings.Prepare(root);
    }
}

static class Program
{
    public static string? Checkout { get; private set; }
    /// <summary>Only a picture is being made: nothing may change, so nothing reaches out to git's remotes.</summary>
    public static bool Rendering { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (SqliteHelperCli.TryRun(args) is { } helperExit) return helperExit;
        RuntimeClient.RegisterCurrentProcessHelper();
        // Until the folder exists its path reads as empty, and the settings would land in the working directory: a machine
        // with no ~/.local/share would never remember its checkout.
        _ = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        UserDotnet();
        if (args.Length > 0 && Directory.Exists(args[0])) Checkout = Path.GetFullPath(args[0]);
        if (args.Length >= 3 && args[1] == "--render") return Render(args[2], args.Length > 3 ? args[3] : null, args.Length > 4 ? int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 3);
        Tray.Ask();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// Started from a desktop entry (the AppImage's menu entry, a file manager), Waypoint has no shell profile behind it: the
    /// .NET SDK in ~/.dotnet and the tools `dotnet tool install --global` puts in ~/.dotnet/tools (PowerShell 7) are not on
    /// PATH, and that pwsh cannot find its runtime without DOTNET_ROOT. Both are added for what Waypoint starts, after
    /// everything PATH already has, and only when they are there; a DOTNET_ROOT that is set stays.
    /// </summary>
    static void UserDotnet()
    {
        string dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        // The runtime the tools were installed with: the user's own SDK only when no other dotnet is on PATH, so that a
        // system-wide .NET stays the one they use.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")) && File.Exists(Path.Combine(dotnet, "dotnet"))
            && Platform.OnPath("dotnet") is null)
            Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnet);
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (string folder in new[] { dotnet, Path.Combine(dotnet, "tools") })
            if (Directory.Exists(folder) && !path.Contains(folder)) path.Add(folder);
        Environment.SetEnvironmentVariable("PATH", string.Join(':', path));
    }

    /// <summary>The window, or one section by its type (`Waypoint &lt;checkout&gt; --render out.png PlayTab`), as a picture with no
    /// display: how the interface is checked without opening anything on the desktop. A window of its own renders the same way,
    /// and the guide opens on a page by name (`SetupWizard:Client`). A few seconds pass first, for what a section reads; a last
    /// argument sets how many.</summary>
    static int Render(string file, string? section, int seconds)
    {
        Rendering = true;
        var app = AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        ((App)app.Instance!).Prepare();
        Avalonia.Controls.Window window = string.IsNullOrEmpty(section) ? new MainWindow() : Hosting(section);
        window.Show();
        for (int i = 0; i < seconds * 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(50);
        }
#pragma warning disable CS0618
        window.CaptureRenderedFrame()?.Save(file);
#pragma warning restore CS0618
        return 0;
    }

    static Avalonia.Controls.Window Hosting(string section)
    {
        string[] parts = section.Split(':');
        var type = typeof(Program).Assembly.GetType("Waypoint." + parts[0], throwOnError: true)!;
        if (!typeof(Avalonia.Controls.Window).IsAssignableFrom(type))
            return new Avalonia.Controls.Window { Width = 970, Height = 700, Content = Attached(type, new Shared()) };
        // A window that takes its owner and the shared state (the Game client window, the item crafter) gets none and a new one.
        var window = type.GetConstructor(Type.EmptyTypes) is not null ? (Avalonia.Controls.Window)Activator.CreateInstance(type)!
            : (Avalonia.Controls.Window)type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).First()
                .Invoke([.. type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).First().GetParameters()
                    .Select(p => p.ParameterType == typeof(Shared) ? new Shared() : p.HasDefaultValue ? p.DefaultValue : null)]);
        if (window is SetupWizard guide && parts.Length > 1) guide.ShowPage(parts[1]);
        return window;
    }

    /// <summary>A section attached as the window attaches it: what its Attach takes besides Shared is another section (Play's Control).</summary>
    static Avalonia.Controls.Control Attached(Type section, Shared shared)
    {
        var view = (Avalonia.Controls.Control)Activator.CreateInstance(section)!;
        var attach = section.GetMethod("Attach", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        attach?.Invoke(view, [.. attach.GetParameters().Select(p => p.ParameterType == typeof(Shared) ? shared : (object)Attached(p.ParameterType, shared))]);
        return view;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().UseWaylandWithFallback().WithInterFont().LogToTrace();
}
