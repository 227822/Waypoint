using System.Windows;
using System.Windows.Controls;

namespace Waypoint;

/// <summary>Tools for the game itself, each in its own window: the map viewer, the item crafter, the lab layout, the loot
/// filter editor.</summary>
public partial class ToolsTab : UserControl
{
    Shared _shared = null!;
    ItemCrafterWindow? _crafter;
    UniqueCrafterWindow? _uniqueCrafter;
    PobImportWindow? _pobImporter;
    MapViewerWindow? _mapViewer;
    LabLayoutWindow? _labLayout;
    LootFilterWindow? _lootFilter;
    ToolsAvailability? _availability;
    int _refreshVersion;
    int _dataServerMask;

    /// <summary>Simple mode's way to the Console and Logs sections, which its list leaves out.</summary>
    internal event Action? ConsoleRequested, LogsRequested;

    public ToolsTab() => InitializeComponent();

    internal void Attach(Shared shared)
    {
        _shared = shared;
        ToolTipService.SetShowOnDisabled(MapButton, true);
        ToolTipService.SetShowOnDisabled(PobButton, true);
        MapButton.IsEnabled = false;
        PobButton.IsEnabled = false;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) RefreshAvailability();
        };
        shared.Workspace.Changed += () => Dispatcher.BeginInvoke(RefreshAvailability);
        shared.LiveRunning += _ => Dispatcher.BeginInvoke(RefreshAvailability);
        shared.Monitor.Sampled += samples =>
        {
            // Gateway and Auth build/update data/client.db before listening; re-check once their listening state changes.
            int mask = DataServerMask(samples);
            if (Interlocked.Exchange(ref _dataServerMask, mask) != mask)
                Dispatcher.BeginInvoke(RefreshAvailability);
        };
        L.Current.PropertyChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (_availability is { } current) ApplyAvailability(current);
        });
        RefreshAvailability();
        // The crafter is offered on a release too: its window reads the Gateway's assembly before asking it for the
        // `crafter` mode (CrafterCatalog.HasCrafter), and gives items through the Waypoint Tools mod there.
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
    internal void RefreshAvailability()
    {
        int version = Interlocked.Increment(ref _refreshVersion);
        string root = Environment.CurrentDirectory;
        bool isInstall = Repo.IsInstall;
        _ = Task.Run(() => ToolsAvailability.Evaluate(root, isInstall)).ContinueWith(t =>
        {
            if (t.IsFaulted || Volatile.Read(ref _refreshVersion) != version) return;
            var state = t.Result;
            Dispatcher.BeginInvoke(() =>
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
        MapButton.ToolTip = state.MapReady ? null : L.Text("The map viewer needs a source checkout with the terrain generator and extracted game data.");
        PobButton.IsEnabled = state.PobReady;
        PobButton.ToolTip = state.PobReady ? null : (state.PobMissingReason ?? L.Text("Start LocalExile once to extract client.db before importing Path of Building builds."));
    }

    /// <summary>The two cards that lead to Console and Logs, for the mode whose list has neither.</summary>
    internal void ShowMode(bool simple) =>
        ConsoleCard.Visibility = LogsCard.Visibility = simple ? Visibility.Visible : Visibility.Collapsed;

    void OpenConsole(object sender, RoutedEventArgs e) => ConsoleRequested?.Invoke();

    /// <summary>The loot filter editor's window, or the one already open brought forward.</summary>
    void OpenLootFilter(object sender, RoutedEventArgs e)
    {
        if (_lootFilter is { IsLoaded: true })
        {
            if (_lootFilter.WindowState == WindowState.Minimized) _lootFilter.WindowState = WindowState.Normal;
            _lootFilter.Activate();
            return;
        }
        _lootFilter = new LootFilterWindow { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _lootFilter.Closed += (_, _) => _lootFilter = null;
        _lootFilter.Show();
    }

    void OpenLogs(object sender, RoutedEventArgs e) => LogsRequested?.Invoke();

    void OpenMapViewer(object sender, RoutedEventArgs e)
    {
        if (_mapViewer is { IsLoaded: true }) { _mapViewer.Activate(); return; }
        _mapViewer = new MapViewerWindow(_shared);
        _mapViewer.Closed += (_, _) => _mapViewer = null;
        _mapViewer.Show();
    }

    /// <summary>The crafter's window, or the one already open brought forward.</summary>
    void OpenItemCrafter(object sender, RoutedEventArgs e)
    {
        if (_crafter is { IsLoaded: true })
        {
            if (_crafter.WindowState == WindowState.Minimized) _crafter.WindowState = WindowState.Normal;
            _crafter.Activate();
            return;
        }
        // A window of its own, not owned by Waypoint's: either can be in front. It opens centred on Waypoint's.
        _crafter = new ItemCrafterWindow(_shared);
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _crafter.WindowStartupLocation = WindowStartupLocation.Manual;
            _crafter.Left = main.Left + (main.ActualWidth - _crafter.Width) / 2;
            _crafter.Top = main.Top + (main.ActualHeight - _crafter.Height) / 2;
        }
        else _crafter.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _crafter.Closed += (_, _) => _crafter = null;
        _crafter.Show();
    }

    /// <summary>The unique crafter's window, or the one already open brought forward.</summary>
    void OpenUniqueCrafter(object sender, RoutedEventArgs e)
    {
        if (_uniqueCrafter is { IsLoaded: true })
        {
            if (_uniqueCrafter.WindowState == WindowState.Minimized) _uniqueCrafter.WindowState = WindowState.Normal;
            _uniqueCrafter.Activate();
            return;
        }
        _uniqueCrafter = new UniqueCrafterWindow(_shared);
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _uniqueCrafter.WindowStartupLocation = WindowStartupLocation.Manual;
            _uniqueCrafter.Left = main.Left + (main.ActualWidth - _uniqueCrafter.Width) / 2;
            _uniqueCrafter.Top = main.Top + (main.ActualHeight - _uniqueCrafter.Height) / 2;
        }
        else _uniqueCrafter.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _uniqueCrafter.Closed += (_, _) => _uniqueCrafter = null;
        _uniqueCrafter.Show();
    }

    /// <summary>The offline Path of Building 3.29 importer window, or the one already open brought forward.</summary>
    void OpenPobImporter(object sender, RoutedEventArgs e)
    {
        if (_pobImporter is { IsLoaded: true })
        {
            if (_pobImporter.WindowState == WindowState.Minimized) _pobImporter.WindowState = WindowState.Normal;
            _pobImporter.ResetForm();
            _pobImporter.Activate();
            return;
        }
        _pobImporter = new PobImportWindow(_shared);
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _pobImporter.WindowStartupLocation = WindowStartupLocation.Manual;
            _pobImporter.Left = main.Left + (main.ActualWidth - _pobImporter.Width) / 2;
            _pobImporter.Top = main.Top + (main.ActualHeight - _pobImporter.Height) / 2;
        }
        else _pobImporter.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _pobImporter.Closed += (_, _) => _pobImporter = null;
        _pobImporter.Show();
    }

    /// <summary>The lab layout's window, or the one already open brought forward.</summary>
    void OpenLabLayout(object sender, RoutedEventArgs e)
    {
        if (_labLayout is { IsLoaded: true })
        {
            if (_labLayout.WindowState == WindowState.Minimized) _labLayout.WindowState = WindowState.Normal;
            _labLayout.Activate();
            return;
        }
        _labLayout = new LabLayoutWindow();
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _labLayout.WindowStartupLocation = WindowStartupLocation.Manual;
            _labLayout.Left = main.Left + (main.ActualWidth - _labLayout.Width) / 2;
            _labLayout.Top = main.Top + (main.ActualHeight - _labLayout.Height) / 2;
        }
        else _labLayout.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _labLayout.Closed += (_, _) => _labLayout = null;
        _labLayout.Show();
    }
}
