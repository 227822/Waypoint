using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Waypoint;

/// <summary>Tools for the game itself, each in its own window: the map viewer, the item crafter, the lab layout (as on Windows).</summary>
partial class ToolsTab : UserControl
{
    /// <summary>Simple mode's way to the Console and Logs sections, which its list leaves out.</summary>
    public event Action? ConsoleRequested, LogsRequested;

    public ToolsTab()
    {
        InitializeComponent();
        ShowLanguage();
        L.Current.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(ShowLanguage);
    }

    /// <summary>The texts Windows gives through {l:Loc}.</summary>
    void ShowLanguage()
    {
        CrafterButton.Content = L.Text("Open item crafter");
        CrafterTitle.Text = L.Text("Item crafter");
        CrafterText.Text = L.Text("Make any item: a base, its rarity, modifiers with their values, sockets and influences. Save it to come back to it, and give it to the character in game.");
        UniqueCrafterButton.Content = L.Text("Open unique crafter");
        UniqueCrafterTitle.Text = L.Text("Unique crafter");
        UniqueCrafterText.Text = L.Text("Spawn any unique with a chosen corruption implicit or a Volatile Vaal Orb result. Save it or give it to the character in game.");
        PobButton.Content = L.Text("Open PoB importer");
        PobTitle.Text = L.Text("Path of Building importer");
        PobText.Text = L.Text("Import a Path of Building 3.29 share code or XML file offline into a character: gear, gems, flasks, passive tree, ascendancy, and tattoos.");
        LootFilterButton.Content = L.Text("Open loot filter editor");
        LootFilterTitle.Text = L.Text("Loot filter");
        LootFilterText.Text = L.Text("Make your own loot filter from NeverSink's, at the strictness you like, and save it where the game finds it.");
        ConsoleButton.Content = L.Text("Open console");
        ConsoleTitle.Text = L.Text("Console");
        ConsoleText.Text = L.Text("Look up the server's commands and use one in the game.");
        LogsButton.Content = L.Text("Open logs");
        LogsTitle.Text = L.Text("Logs");
        LogsText.Text = L.Text("What Waypoint, the servers and the game wrote down: where to look when something went wrong.");
        if (_availability is { } current) ApplyAvailability(current);
    }

    Shared _shared = null!;
    ItemCrafterWindow? _crafter;
    UniqueCrafterWindow? _uniqueCrafter;
    PobImportWindow? _pobImporter;

    MapViewerWindow? _mapViewer;
    ToolsAvailability? _availability;
    int _refreshVersion;
    int _dataServerMask;

    public void Attach(Shared shared)
    {
        _shared = shared;
        MapButton.IsEnabled = false;
        PobButton.IsEnabled = false;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible) RefreshAvailability();
        };
        shared.Workspace.Changed += () => Dispatcher.UIThread.Post(RefreshAvailability);
        shared.LiveRunning += _ => Dispatcher.UIThread.Post(RefreshAvailability);
        shared.Monitor.Sampled += samples =>
        {
            // Gateway and Auth build/update data/client.db before listening; re-check once their listening state changes.
            int mask = DataServerMask(samples);
            if (Interlocked.Exchange(ref _dataServerMask, mask) != mask)
                Dispatcher.UIThread.Post(RefreshAvailability);
        };
        RefreshAvailability();
    }

    static int DataServerMask(IReadOnlyList<ServiceSample> samples)
    {
        int mask = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (!sample.Running || !sample.Listening) continue;
            if (sample.Service == Service.Gateway) mask |= 1;
            else if (sample.Service == Service.Auth) mask |= 2;
        }
        return mask;
    }

    /// <summary>Re-checks map viewer and PoB importer game-data availability off the UI thread.</summary>
    public void RefreshAvailability()
    {
        int version = Interlocked.Increment(ref _refreshVersion);
        string root = Environment.CurrentDirectory;
        bool isInstall = Repo.IsInstall;
        _ = Task.Run(() => ToolsAvailability.Evaluate(root, isInstall)).ContinueWith(t =>
        {
            if (t.IsFaulted || Volatile.Read(ref _refreshVersion) != version) return;
            var state = t.Result;
            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _refreshVersion) != version) return;
                ApplyAvailability(state);
            });
        }, TaskScheduler.Default);
    }

    void ApplyAvailability(ToolsAvailability state)
    {
        _availability = state;
        MapButton.IsEnabled = state.MapReady;
        ToolTip.SetTip(MapButton, state.MapReady ? null : L.Text("The map viewer needs a source checkout with the terrain generator and extracted game data."));
        PobButton.IsEnabled = state.PobReady;
        ToolTip.SetTip(PobButton, state.PobReady ? null : (state.PobMissingReason ?? L.Text("Start LocalExile once to extract client.db before importing Path of Building builds.")));
    }

    void OpenMapViewer(object? sender, RoutedEventArgs e)
    {
        if (_mapViewer is { IsVisible: true }) { _mapViewer.Activate(); return; }
        _mapViewer = new MapViewerWindow(_shared) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _mapViewer.Closed += (_, _) => _mapViewer = null;
        _mapViewer.Show();
    }

    /// <summary>The crafter's window, or the one already open brought forward. It is offered on a release too: its window
    /// reads the Gateway's assembly before asking it for the `crafter` mode (CrafterCatalog.HasCrafter), and gives items
    /// through the Waypoint Tools mod there.</summary>
    void OpenItemCrafter(object? sender, RoutedEventArgs e)
    {
        if (_crafter is { IsVisible: true })
        {
            if (_crafter.WindowState == WindowState.Minimized) _crafter.WindowState = WindowState.Normal;
            _crafter.Activate();
            return;
        }
        _crafter = new ItemCrafterWindow(_shared) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _crafter.Closed += (_, _) => _crafter = null;
        _crafter.Show();
    }

    /// <summary>The unique crafter's window, or the one already open brought forward.</summary>
    void OpenUniqueCrafter(object? sender, RoutedEventArgs e)
    {
        if (_uniqueCrafter is { IsVisible: true })
        {
            if (_uniqueCrafter.WindowState == WindowState.Minimized) _uniqueCrafter.WindowState = WindowState.Normal;
            _uniqueCrafter.Activate();
            return;
        }
        _uniqueCrafter = new UniqueCrafterWindow(_shared) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _uniqueCrafter.Closed += (_, _) => _uniqueCrafter = null;
        _uniqueCrafter.Show();
    }

    /// <summary>The offline Path of Building 3.29 importer window, or the one already open brought forward.</summary>
    void OpenPobImporter(object? sender, RoutedEventArgs e)
    {
        if (_pobImporter is { IsVisible: true })
        {
            if (_pobImporter.WindowState == WindowState.Minimized) _pobImporter.WindowState = WindowState.Normal;
            _pobImporter.ResetForm();
            _pobImporter.Activate();
            return;
        }
        _pobImporter = new PobImportWindow(_shared) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _pobImporter.Closed += (_, _) => _pobImporter = null;
        _pobImporter.Show();
    }

    /// <summary>The two cards that lead to Console and Logs, for the mode whose list has neither.</summary>
    public void ShowMode(bool simple) => ConsoleCard.IsVisible = LogsCard.IsVisible = simple;

    LabLayoutWindow? _labLayout;

    /// <summary>The lab layout's window, or the one already open brought forward. A window of its own, not owned by
    /// Waypoint's: either can be in front.</summary>
    void OpenLabLayout(object? sender, RoutedEventArgs e)
    {
        if (_labLayout is { IsVisible: true })
        {
            if (_labLayout.WindowState == WindowState.Minimized) _labLayout.WindowState = WindowState.Normal;
            _labLayout.Activate();
            return;
        }
        _labLayout = new LabLayoutWindow { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _labLayout.Closed += (_, _) => _labLayout = null;
        _labLayout.Show();
    }

    void OpenConsole(object? sender, RoutedEventArgs e) => ConsoleRequested?.Invoke();

    /// <summary>The loot filter editor's window, or the one already open brought forward.</summary>
    LootFilterWindow? _lootFilter;

    /// <summary>The loot filter editor's window, or the one already open brought forward.</summary>
    void OpenLootFilter(object? sender, RoutedEventArgs e)
    {
        if (_lootFilter is { IsVisible: true })
        {
            if (_lootFilter.WindowState == WindowState.Minimized) _lootFilter.WindowState = WindowState.Normal;
            _lootFilter.Activate();
            return;
        }
        _lootFilter = new LootFilterWindow { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _lootFilter.Closed += (_, _) => _lootFilter = null;
        _lootFilter.Show();
    }

    void OpenLogs(object? sender, RoutedEventArgs e) => LogsRequested?.Invoke();
}
