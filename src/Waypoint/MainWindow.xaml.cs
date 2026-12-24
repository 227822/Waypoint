using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using MaterialDesignThemes.Wpf;

namespace Waypoint;

/// <summary>A section of the sidebar and the view it shows.</summary>
sealed record Section(string Name, PackIconKind Icon, FrameworkElement View)
{
    public string DisplayName => L.Text(Name);
}

/// <summary>A service's lamp in the status strip, updated in place. A running service glows; a stopped one stays quiet, and
/// red is kept for a real problem. The mark inside says the same without the colour. An optional service, one the game does
/// not need, shows only while it runs: stopped is its normal state, and a lamp for that would say nothing.</summary>
sealed class StatusLight(Service service, string name, bool optional = false) : INotifyPropertyChanged
{
    static readonly Geometry Running = Parse("M 1,4 L 3,6 L 7,2"), Stopped = Parse("M 1,4 L 7,4"),
        Starting = Parse("M 4,1 L 4,4 L 6,5"), Problem = Parse("M 4,1 L 4,5 M 4,7 L 4,7.2");

    public Service Service { get; } = service;
    public string Name => L.Text(name);
    public Brush Lamp { get; private set; } = Brushes.Gray;
    public Geometry Mark { get; private set; } = Stopped;
    public DropShadowEffect? Glow { get; private set; }
    public string Tip { get; private set; } = "";
    public Visibility Shown { get; private set; } = optional ? Visibility.Collapsed : Visibility.Visible;

    public void Update(ServiceSample? sample)
    {
        (string lamp, string state, Mark) = sample switch
        {
            { Running: true, Listening: true } => ("Shell.Good", "Running", Running),
            { Running: true } when Service.Ports.Length == 0 => ("Shell.Good", "Running", Running),
            { Running: true } => ("Shell.Warning", "Starting", Starting),
            { Listening: true } => ("Shell.Error", "Port held by another", Problem),
            _ => ("Shell.Idle", "Stopped", Stopped),
        };
        Lamp = Theme.Brush(lamp);
        bool glows = lamp != "Shell.Idle" && !Theme.Current.IncreaseContrast && !SystemParameters.HighContrast;
        Color color = Lamp is SolidColorBrush solid ? solid.Color : Colors.Gray;
        // Kept while it is right: this runs every second, and a new effect makes WPF render the lamp again.
        if (!glows) Glow = null;
        else if (Glow?.Color != color)
        {
            Glow = new DropShadowEffect { Color = color, BlurRadius = 10, ShadowDepth = 0, Opacity = .55, RenderingBias = RenderingBias.Performance };
            Glow.Freeze();
        }
        Tip = $"{Name}: {L.Text(state)}";
        Shown = !optional || sample is { Running: true } ? Visibility.Visible : Visibility.Collapsed;
        PropertyChanged?.Invoke(this, new(null));
    }

    static Geometry Parse(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    readonly Shared _shared = new();
    readonly Tray _tray = new();
    readonly Section[] _sections;
    readonly StatusLight[] _lights =
    [
        new(Service.Patch, "Patch"), new(Service.Gateway, "Gateway"), new(Service.Auth, "Auth"), new(Service.Client, "Game"),
        new(Service.DevHost, "Dev host", optional: true), new(Service.Recorder, "Walk maps", optional: true),
    ];
    bool _closing, _explicitExit, _deciding;
    bool? _stopOverride;
    /// <summary>Whether the client ran at the last sample; null before the first.</summary>
    bool? _clientRunning;
    /// <summary>The window went to the tray for a game session, and comes back when it ends.</summary>
    bool _hiddenForGame;
    string _operation = "";

    public MainWindow()
    {
        InitializeComponent();
        InitializeWindowFrame();
        Control.Attach(_shared);
        PlayView.Attach(_shared, Control);
        InstallView.Attach(_shared);
        ReleasesView.Attach(_shared);
        Setup.Attach(_shared);
        Versions.Attach(_shared);
        Mods.Attach(_shared);
        ModulesView.Attach(_shared);
        ModulesView.OpenLeaguesRequested += () => ShowSection(LeaguesView);
        LeaguesView.Attach(_shared);
        LeaguesView.OpenModsRequested += () => ShowSection(Mods);
        Backups.Attach(_shared);
        Accounts.Attach(_shared);
        Performance.Attach(_shared);
        Timings.Attach(_shared);
        LogsView.Attach(_shared);
        ConsoleView.Attach(_shared);
        ToolsView.Attach(_shared);
        SettingsView.Attach(_shared);
        Folders.Attach(_shared);
        Lights.ItemsSource = _lights;

        _tray.ShowRequested += ShowFromTray;
        _tray.StopAllRequested += async () => await _shared.StopAllAsync(_ => { });
        _tray.ExitRequested += () => { ShowFromTray(); _explicitExit = true; Close(); };
        // Waypoint stops what runs before it leaves this folder (Shared.Leaving): until that has ended the window is not
        // usable, as when it stops what runs before it closes. A change of folder that does not go on gives it back.
        string? title = null;
        _shared.LeavingChanged += () =>
        {
            IsEnabled = !_shared.Leaving;
            if (_shared.Leaving) { title = Title; Title = L.Text("Waypoint: stopping …"); }
            else if (title is not null) Title = title;
        };
        _shared.Monitor.Sampled += samples => Dispatcher.BeginInvoke(() =>
        {
            ClientSeen(samples.Any(s => s.Service == Service.Client && s.Running));
            ShowStatus(samples);
        });
        _shared.LiveRunning += running => Dispatcher.BeginInvoke(() =>
        {
            _live = running;
            BusyBar.Visibility = running && !Theme.Current.ReduceMotion ? Visibility.Visible : Visibility.Collapsed;
            ShowStatus(_shared.Monitor.Latest);
        });
        _shared.Workspace.Stage += (stage, _) => Dispatcher.BeginInvoke(() => { _operation = stage; ShowStatus(_shared.Monitor.Latest); });
        _shared.Workspace.Failed += (stage, message, log) => Dispatcher.BeginInvoke(() => ShowFailure(stage, message, log));

        _sections =
        [
            new("Play", PackIconKind.Play, PlayView),
            new("Play", PackIconKind.Play, InstallView),
            new("Control", PackIconKind.ViewDashboardOutline, Control),
            new("Setup", PackIconKind.ClipboardCheckOutline, Setup),
            new("Versions", PackIconKind.SourceBranch, Versions),
            new("Versions", PackIconKind.SourceBranch, ReleasesView),
            new("Mods", PackIconKind.PuzzleOutline, Mods),
            new("Modules", PackIconKind.ViewGridOutline, ModulesView),
            new("Leagues", PackIconKind.FlagOutline, LeaguesView),
            new("Backups", PackIconKind.BackupRestore, Backups),
            new("Accounts", PackIconKind.AccountMultipleOutline, Accounts),
            new("Performance", PackIconKind.ChartLine, Performance),
            new("Server timings", PackIconKind.TimerOutline, Timings),
            new("Logs", PackIconKind.TextBoxOutline, LogsView),
            new("Console", PackIconKind.Console, ConsoleView),
            new("Tools", PackIconKind.Toolbox, ToolsView),
            new("Settings", PackIconKind.CogOutline, SettingsView),
        ];
        ShowMode();
        Versions.Switched += CheckoutMoved;
        PlayView.CheckoutChanged += CheckoutMoved;
        PlayView.SetupRequested += Setup.OpenSetupGuide;
        PlayView.DetailsRequested += () => ShowSection(LogsView);
        InstallView.SetupRequested += Setup.OpenSetupGuide;
        // Another version of the game came into the folder: the sidebar's box says which.
        InstallView.ClientChanged += Folders.ShowCurrent;
        Control.ClientGuideRequested += Setup.OpenSetupGuide;
        // The Game client window opens from the sidebar's folder list, the same place in every mode. A release's Play page
        // owns it, with the copy and the move that go on from it; Advanced mode's list leaves that page out, so it is shown.
        Folders.GameClientRequested += OpenGameClient;
        InstallView.ShowRequested += () => ShowSection(InstallView);
        InstallView.OlderReleaseRequested += Setup.SetUpRelease;
        InstallView.Updated += () =>
        {
            _exileRelease = null;
            ExileUpdateBar.Visibility = Visibility.Collapsed;
            // The release in this folder is another version now.
            Folders.ShowCurrent();
            ToolsView.RefreshAvailability();
        };
        InstallView.DetailsRequested += () => ShowSection(LogsView);
        ReleasesView.CheckRequested += () => _ = CheckForUpdates(manual: true);
        ReleasesView.ChangeFolderRequested += Setup.ChangeFolder;
        Folders.NewCopyRequested += Setup.SetUpNewCopy;
        Folders.SetupGuideRequested += Setup.SetUpRelease;
        // The choice page's "Use Advanced mode": this copy is shown in Advanced mode from now on. The choice made on a
        // release (Developer Mode, Simple or Advanced) is not touched.
        PlayView.AdvancedRequested += () =>
        {
            _shared.Settings.SourceChoiceMade = true;
            _shared.Settings.Save();
            _shared.Logs.Write("choice on a source copy: Advanced mode", Severity.Info);
            ShowMode();
        };
        // Simple mode's Tools page leads to the two sections its list leaves out.
        ToolsView.ConsoleRequested += () => ShowSection(ConsoleView);
        ToolsView.LogsRequested += () => ShowSection(LogsView);
        // The choice page's "Switch to the release…".
        PlayView.ReleaseRequested += () => GoTo(release: true);
        ReleasesView.NewCopyRequested += Setup.SetUpNewCopy;
        Control.NewCopyRequested += Setup.SetUpNewCopy;
        Control.InstallPlayRequested += () =>
        {
            ShowSection(InstallView);
            _ = InstallView.PlayAsync();
        };
        Control.InstallServersRequested += () =>
        {
            ShowSection(InstallView);
            _ = InstallView.StartServersAsync();
        };
        Versions.PlayRequested += () =>
        {
            ShowSection(Control);
            _ = Control.PlayAsync();
        };
        Control.ShowLogRequested += source =>
        {
            LogsView.Show(source);
            OpenLogsSection(this, null!);
        };
        Control.ShowSetupRequested += () =>
        {
            if (Repo.IsInstall) Setup.OpenSetupGuide();
            else ShowSection(Setup);
        };
        Mods.ShowGatewayLog += () =>
        {
            LogsView.Show("Gateway");
            OpenLogsSection(this, null!);
        };
        Setup.CreateAccountRequested += CreateFirstAccount;
        Setup.SetupFinished += () =>
        {
            _ = Control.RefreshSetup();
            InstallView.InstallChanged();
            // The guide may have brought another game client: the sidebar's box says which.
            Folders.ShowCurrent();
            ToolsView.RefreshAvailability();
        };
        SettingsView.CheckUpdatesRequested += () => _ = CheckForUpdates(manual: true);
        SettingsView.DeveloperModeChanged += ShowMode;
        SettingsView.AdvancedModdingUiChanged += Mods.RefreshAdvancedModdingUi;
        L.Current.PropertyChanged += (_, _) => ShowLanguage();
        Theme.Changed += () =>
        {
            ShowTheme();
            ShowStatus(_shared.Monitor.Latest);
        };
        ShowLanguage();
        ShowTheme();
        Theme.Dress(this);
        ChristmasTheme.Attach(this, ChristmasOverlayHost, LogoHost);
        ChristmasTheme.EnabledChanged += ChristmasEnabledChanged;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) StopChristmasBadgeAnimation(); };
        UpdateChristmasButton();
        Width = Math.Min(Width * Theme.Zoom, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height * Theme.Zoom, SystemParameters.WorkArea.Height);

        Updates.CleanUp();
        if (_shared.Settings.CheckForUpdates && Updates.IsReleaseBuild) Loaded += (_, _) => _ = CheckForUpdates(manual: false);
        if (Repo.IsInstall && _shared.Settings.KeepUpToDate) Loaded += (_, _) => _ = CheckLocalExile();
        Loaded += (_, _) => _ = _shared.Workspace.RefreshAsync();
        // A chosen folder or tool that is not there now: said once, and Waypoint goes on with the default.
        if (Settings.PathProblems.Count > 0)
            Loaded += (_, _) => Dialog.Tell(this, DialogKind.Warning, L.Text("Some of your folders or tools can't be used"),
                string.Join("\n\n", Settings.PathProblems) + "\n\n" + L.Text("Waypoint works with the defaults until then. Change or clear them in Settings → Folders and tools."));
    }

    bool _live;

    /// <summary>Simple mode's sections and nothing about the servers, or all of them. The section on show stays when the new
    /// list has it.</summary>
    void ShowMode()
    {
        // The mode follows the folder: a release shows its user's choice, a source copy Advanced mode.
        bool advanced = Editions.Advanced(_shared.Settings);
        // Play and Versions each have a checkout's view and a release install's.
        FrameworkElement[] others = Repo.IsInstall ? [PlayView, Versions] : [InstallView, ReleasesView];
        var sections = _sections.Where(s => !others.Contains(s.View) && (advanced
            ? s.View is GameSystemsTab || s.View is ControlTab or VersionsTab or ReleasesTab or ModsTab or BackupsTab or AccountsTab or PerformanceTab or TimingsTab or LogsTab or ConsoleTab or ToolsTab or SettingsTab
            // Simple mode's one list, Modules and Leagues among it: a release takes their changes too (the adapter's
            // Get-ContentEnvironment says which). Console and Logs open from Tools: ShowSection shows a section that is
            // not listed.
            : s.View is GameSystemsTab || s.View is PlayTab or InstallTab or ModsTab or BackupsTab or AccountsTab or ToolsTab or SettingsTab)).ToArray();
        // Developer Mode (Settings) unlocks the switch, on a release: a source copy has no Simple mode to switch to.
        ModeSwitch.Visibility = Repo.IsInstall && _shared.Settings.Developer ? Visibility.Visible : Visibility.Collapsed;
        var shown = Sections.SelectedItem as Section;
        Sections.ItemsSource = sections;
        Sections.SelectedItem = sections.Contains(shown) ? shown : sections[0];
        StatusStrip.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        BranchChip.Visibility = advanced && !Repo.IsInstall ? Visibility.Visible : Visibility.Collapsed;
        SimpleMode.IsChecked = !advanced;
        AdvancedMode.IsChecked = advanced;
        ToolsView.ShowMode(simple: !advanced);
        SettingsView.ShowMode();
    }

    /// <summary>To the release Waypoint remembers, or to its source copy ("Latest"), with the one question of that switch
    /// (<see cref="Editions.PrepareAsync"/>); the setup guide when there is none yet. The sidebar's list is the everyday
    /// way between folders: this is for the two places that name a side, not a folder.</summary>
    async void GoTo(bool release)
    {
        var (step, folder) = await Editions.PrepareAsync(_shared, release, (kind, title, message, buttons) => Dialog.Show(this, kind, title, message, null, buttons));
        if (step == EditionStep.SetUpRelease) Setup.SetUpRelease();
        else if (step == EditionStep.SetUpLatest) Setup.SetUpLatest();
        // PrepareAsync has made sure nothing runs.
        else if (step == EditionStep.Switch) await App.SwitchServerAsync(this, _shared, folder, asked: true);
    }

    /// <summary>The sidebar's switch, which only a release shows. ShowMode also sets these buttons, on a source copy to
    /// the mode worked out from the folder: that must never be saved as the choice made on a release.</summary>
    void ModeChosen(object sender, RoutedEventArgs e)
    {
        bool advanced = AdvancedMode.IsChecked == true;
        if (!Repo.IsInstall || advanced == _shared.Settings.Advanced) return;
        _shared.Settings.AdvancedMode = advanced;
        _shared.Settings.Save();
        ShowMode();
    }

    void CheckoutMoved()
    {
        BranchName.Text = Repo.Branch() ?? L.Text("no git checkout");
        Folders.ShowCurrent();
        _ = Control.RefreshSetup();
        _ = _shared.Workspace.RefreshAsync();
        ToolsView.RefreshAvailability();
    }

    void SectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sections.SelectedItem is Section shown) Show(shown);
    }

    void Show(Section shown)
    {
        foreach (var s in _sections) s.View.Visibility = s == shown ? Visibility.Visible : Visibility.Collapsed;
        SectionTitle.Text = shown.DisplayName;
    }

    /// <summary>A link can lead to a section Simple mode's list does not have: it then shows without being selected.</summary>
    void ShowSection(FrameworkElement view)
    {
        var section = _sections.First(s => s.View == view);
        if (Sections.Items.Contains(section)) Sections.SelectedItem = section;
        else
        {
            Sections.SelectedItem = null;
            Show(section);
        }
    }

    /// <summary>The sidebar's "Game client…": the clients of the folder in use. A source copy's move to another client is
    /// Control's, the one that comes before its Play; a release's is its Play page's.</summary>
    void OpenGameClient()
    {
        if (Repo.IsInstall)
        {
            InstallView.OpenClientVersions();
            return;
        }
        var window = new ClientVersionsWindow(this, _shared);
        window.ShowDialog();
        if (window.Changed) Folders.ShowCurrent();
        if (!window.MoveRequested) return;
        ShowSection(Control);
        _ = Control.MoveClientAsync();
    }

    void OpenLogsSection(object sender, RoutedEventArgs e) => ShowSection(LogsView);

    void OpenVersionsSection(object sender, RoutedEventArgs e) => ShowSection(Versions);

    void OpenControlSection(object sender, RoutedEventArgs e) => ShowSection(Control);

    void OpenSettingsSection(object sender, RoutedEventArgs e) => ShowSection(SettingsView);

    /// <summary>The header's button, in both modes: the report for whoever asked for the logs.</summary>
    void ReportProblem(object sender, RoutedEventArgs e) => DiagnosticPreviewDialog.Show(this, _shared);

    /// <summary>Ctrl+1 to Ctrl+9 and Ctrl+(Shift+)Tab choose a section, F5 inspects the checkout again, Ctrl+Shift+R restores
    /// the default appearance: the way back from a palette that left the window unreadable.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var modifiers = Keyboard.Modifiers;
        int count = Sections.Items.Count;
        if (modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D9 && e.Key - Key.D1 < count) Sections.SelectedIndex = e.Key - Key.D1;
        else if (modifiers == ModifierKeys.Control && e.Key == Key.Tab) Sections.SelectedIndex = (Sections.SelectedIndex + 1) % count;
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Tab) Sections.SelectedIndex = (Sections.SelectedIndex + count - 1) % count;
        else if (modifiers == ModifierKeys.None && e.Key == Key.F5) _ = _shared.Workspace.RefreshAsync();
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.R)
        {
            _shared.Settings.Appearance = new AppearanceSettings();
            _shared.Settings.Save();
            ChristmasTheme.SetEnabled(false);
            Theme.Apply(_shared.Settings.Appearance);
            UpdateChristmasButton();
        }
        else return;
        e.Handled = true;
    }

    /// <summary>What a language change reaches beyond the bound text: names written from code.</summary>
    void ShowLanguage()
    {
        Sections.Items.Refresh();
        if (Sections.SelectedItem is Section shown) SectionTitle.Text = shown.DisplayName;
        BranchName.Text = Repo.Branch() ?? L.Text("no git checkout");
        BranchChip.ToolTip = L.Text("The server checkout's branch ({0}): click to switch it", Environment.CurrentDirectory);
        Title = Updates.IsReleaseBuild ? $"Waypoint {Updates.Current}" : L.Text("Waypoint (built from source)");
        Version.Text = Updates.IsReleaseBuild ? L.Text("Version {0}", Updates.Current) : L.Text("Built from source");
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(L.Current.Culture.Name);
        _tray.ShowLanguage();
        ShowRelease();
        ShowExileRelease();
        if (Repo.IsInstall)
        {
            SimpleMode.ToolTip = L.Text("Play, mods, backups, accounts, logs, the console and tools.");
            AdvancedMode.ToolTip = L.Text("Replaces Play with Control, and adds Versions, performance and server timings.");
        }
        UpdateWindowFrame();
        ShowTheme();
        ShowStatus(_shared.Monitor.Latest);
    }

    /// <summary>The status strip: each service's lamp, then the game and whatever holds the checkout.</summary>
    void ShowStatus(IReadOnlyList<ServiceSample> samples)
    {
        foreach (var light in _lights) light.Update(samples.FirstOrDefault(s => s.Service == light.Service));
        int up = samples.Count(s => s.Service.Kind == ServiceKind.Server && s.Running && s.Listening);
        int servers = Service.All.Count(s => s.Kind == ServiceKind.Server);
        bool game = samples.Any(s => s.Service == Service.Client && s.Running);
        StatusText.Text = up == servers ? L.Text("Servers running") : up == 0 ? L.Text("Servers stopped") : L.Text("{0} of {1} servers up", up, servers);
        string busy = _operation.Length > 0 ? L.Text(_operation) : _shared.BusyWith;
        StatusDetail.Text = "  ·  " + L.Text(game ? "game running" : "game not running") + (_live ? "  ·  " + L.Text("{0} is running …", busy) : "");
    }

    /// <summary>An adapter operation failed: what, why, and its log.</summary>
    void ShowFailure(string stage, string message, string? log)
    {
        bool hasLog = log is not null && File.Exists(log);
        // Enter stays what it was: the log when there is one, else Close.
        int chosen = Dialog.Show(this, DialogKind.Error, L.Text(stage) + L.Text(" failed: "), L.Describe(message), null,
            hasLog ? [L.Text("Open log"), L.Text("Diagnostic report"), L.Text("Close")] : [L.Text("Diagnostic report"), L.Text("Close")],
            hasLog ? 0 : 1);
        if (hasLog && chosen == 0)
            Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { log! }, UseShellExecute = false })?.Dispose();
        else if (chosen == (hasLog ? 1 : 0)) DiagnosticPreviewDialog.Show(this, _shared);
    }

    /// <summary>The header's button goes Light, Dark, System and keeps the rest of the appearance.</summary>
    void CycleTheme(object sender, RoutedEventArgs e)
    {
        string next = Theme.Current.Mode switch { "Light" => "Dark", "Dark" => "System", _ => "Light" };
        _shared.Settings.Appearance = Theme.Current with { Mode = next };
        _shared.Settings.Save();
        Theme.Apply(_shared.Settings.Appearance);
        UpdateChristmasButton();
    }

    static readonly SolidColorBrush ChristmasDarkForeground = FrozenBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
    static readonly SolidColorBrush ChristmasDarkBackground = FrozenBrush(Color.FromArgb(0x26, 0x38, 0xBD, 0xF8));
    static readonly SolidColorBrush ChristmasLightForeground = FrozenBrush(Color.FromRgb(0x02, 0x84, 0xC7));
    static readonly SolidColorBrush ChristmasLightBackground = FrozenBrush(Color.FromArgb(0x22, 0x0E, 0xA5, 0xE9));

    static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    bool _christmasBadgeAnimating, _christmasBadgePlayed;

    void ToggleChristmas(object sender, RoutedEventArgs e)
    {
        if (_shared is not null && !_shared.Settings.ChristmasThemeSeen)
        {
            _shared.Settings.ChristmasThemeSeen = true;
            _shared.Settings.Save();
            ChristmasBadge.Visibility = Visibility.Collapsed;
            UpdateChristmasBadgeAnimation(false);
        }
        ChristmasTheme.Toggle();
        UpdateChristmasButton();
    }

    void UpdateChristmasBadgeAnimation(bool show)
    {
        if (!show || Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation || WindowState == WindowState.Minimized)
        {
            StopChristmasBadgeAnimation();
            return;
        }
        if (_christmasBadgePlayed || _christmasBadgeAnimating) return;
        _christmasBadgePlayed = true;
        _christmasBadgeAnimating = true;
        var bob = new DoubleAnimation(0, -5.5, TimeSpan.FromMilliseconds(650))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(3),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        var pulseScale = new DoubleAnimation(1.0, 1.9, TimeSpan.FromMilliseconds(1300))
        {
            RepeatBehavior = new RepeatBehavior(3),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        var pulseFade = new DoubleAnimation(0.55, 0.0, TimeSpan.FromMilliseconds(1300))
        {
            RepeatBehavior = new RepeatBehavior(3),
            FillBehavior = FillBehavior.Stop,
        };
        pulseFade.Completed += (_, _) => StopChristmasBadgeAnimation();
        ChristmasBadgeBounce.BeginAnimation(TranslateTransform.YProperty, bob);
        ChristmasBadgePulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseScale);
        ChristmasBadgePulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulseScale);
        ChristmasBadgePulse.BeginAnimation(OpacityProperty, pulseFade);
    }

    void StopChristmasBadgeAnimation()
    {
        if (!_christmasBadgeAnimating) return;
        _christmasBadgeAnimating = false;
        ChristmasBadgeBounce.BeginAnimation(TranslateTransform.YProperty, null);
        ChristmasBadgePulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ChristmasBadgePulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ChristmasBadgePulse.BeginAnimation(OpacityProperty, null);
        ChristmasBadgeBounce.Y = 0;
        ChristmasBadgePulseScale.ScaleX = 1;
        ChristmasBadgePulseScale.ScaleY = 1;
        ChristmasBadgePulse.Opacity = 0;
    }

    void ChristmasEnabledChanged(object? sender, bool _)
    {
        if (Dispatcher.CheckAccess()) UpdateChristmasButton();
        else Dispatcher.BeginInvoke(UpdateChristmasButton);
    }

    void UpdateChristmasButton()
    {
        AutomationProperties.SetName(ChristmasButton, L.Text("Christmas theme"));
        bool showBadge = _shared?.Settings.ChristmasThemeSeen != true;
        ChristmasBadge.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
        UpdateChristmasBadgeAnimation(showBadge);
        if (ChristmasTheme.IsEnabled)
        {
            if (SystemParameters.HighContrast)
            {
                ChristmasButton.Foreground = Theme.Brush("Shell.Accent");
                ChristmasButton.ClearValue(BackgroundProperty);
            }
            else
            {
                ChristmasButton.Foreground = Theme.IsDark ? ChristmasDarkForeground : ChristmasLightForeground;
                ChristmasButton.Background = Theme.IsDark ? ChristmasDarkBackground : ChristmasLightBackground;
            }
            ChristmasButton.ToolTip = L.Text("Christmas theme: on (click to turn off)");
        }
        else
        {
            ChristmasButton.ClearValue(ForegroundProperty);
            ChristmasButton.ClearValue(BackgroundProperty);
            ChristmasButton.ToolTip = L.Text("Christmas theme: off (click to turn on)");
        }
    }

    void ShowTheme()
    {
        string mode = Theme.Current.Mode;
        ThemeIcon.Kind = mode switch { "Light" => PackIconKind.WhiteBalanceSunny, "Dark" => PackIconKind.WeatherNight, _ => PackIconKind.ThemeLightDark };
        string next = mode switch { "Light" => "Dark", "Dark" => "System", _ => "Light" };
        ThemeButton.ToolTip = L.Text("Theme: {0} (click for {1}); System follows Windows", L.Text(mode), L.Text(next));
        UpdateChristmasButton();
    }

    Release? _release;

    /// <summary>Looks for a newer release and shows the bar when there is one. At startup quietly (no network, no
    /// release: nothing to say); asked for, it says what it found.</summary>
    async Task CheckForUpdates(bool manual)
    {
        try
        {
            bool exile = Repo.IsInstall && manual && await CheckLocalExile(manual: true);
            _release = await Updates.CheckAsync();
            if (_release is not null)
            {
                ShowRelease();
                UpdateNow.IsEnabled = Updates.RunningExe is not null;
                UpdateBar.Visibility = Visibility.Visible;
            }
            else if (manual && !exile)
                Dialog.Tell(this, DialogKind.Info, L.Text("No update"),
                    L.Text("No newer release than {0}.", Updates.IsReleaseBuild ? Updates.Current.ToString() : L.Text("this build from source"))
                    + (Repo.IsInstall ? "\n" + L.Text("LocalExile {0} is the newest release.", LocalExileReleases.Installed(Environment.CurrentDirectory)?.ToString() ?? "") : ""));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _shared.Logs.Write($"update check failed: {ex.Message}", Severity.Warning);
            if (manual) Dialog.Tell(this, DialogKind.Warning, L.Text("Update check failed"), ex.Message);
        }
    }

    /// <summary>What the update bar says about the release found.</summary>
    void ShowRelease()
    {
        if (_release is null) return;
        UpdateText.Text = L.Text("Version {0} is out; this is {1}. The servers and the game keep running while it updates.", _release.Version,
            Updates.IsReleaseBuild ? Updates.Current.ToString() : L.Text("a build from source"));
        UpdateNow.ToolTip = Updates.RunningExe is null ? L.Text("Only the published Waypoint.exe updates itself") : null;
    }

    async void UpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_release is null) return;
        if (!Dialog.Ask(this, DialogKind.Question, L.Text("Update to {0}?", _release.Version),
                L.Text("Waypoint downloads the new version and restarts; the servers and the game keep running."), L.Text("Update and restart"))) return;
        UpdateNow.IsEnabled = false;
        try
        {
            await Updates.ApplyAsync(_release, new Progress<string>(text => UpdateText.Text = text), ((App)Application.Current).ReleaseInstance);
            // The new Waypoint runs: this one closes without asking about the servers.
            _closing = true;
            Close();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            UpdateNow.IsEnabled = true;
            UpdateText.Text = L.Text("The update failed: {0}", ex.Message);
            _shared.Logs.Write($"update failed: {ex.Message}", Severity.Error);
        }
    }

    void ReleasePageClicked(object sender, RoutedEventArgs e)
    {
        if (_release?.Page is { Length: > 0 } page)
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
    }

    void LaterClicked(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    LocalExileRelease? _exileRelease;

    /// <summary>Asks GitHub for LocalExile's latest release, and shows its card when it is newer than this install. True when
    /// it is. Quiet at startup: no network is nothing to say.</summary>
    async Task<bool> CheckLocalExile(bool manual = false)
    {
        try
        {
            using var client = Updates.Client();
            var latest = await LocalExileReleases.LatestAsync(client);
            var installed = LocalExileReleases.Installed(Environment.CurrentDirectory);
            if (latest is null || (installed is not null && !latest.Version.IsNewerThan(installed))) return false;
            _exileRelease = latest;
            ShowExileRelease();
            ExileUpdateBar.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _shared.Logs.Write($"LocalExile update check failed: {ex.Message}", Severity.Warning);
            if (manual) Dialog.Tell(this, DialogKind.Warning, L.Text("Update check failed"), ex.Message);
            return true;
        }
    }

    void ShowExileRelease()
    {
        if (_exileRelease is null) return;
        ExileUpdateText.Text = L.Text("LocalExile {0} is out; you have {1}. Your characters, keys and game client are kept.", _exileRelease.Version,
            LocalExileReleases.Installed(Environment.CurrentDirectory)?.ToString() ?? L.Text("an unknown version"));
    }

    /// <summary>Puts the new release over this install, as its README says, once the game is closed. Nothing is force-stopped
    /// for it: a Gateway needs the chance to save.</summary>
    async void ExileUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_exileRelease is not { } release) return;
        if (_shared.IsLiveRunning || _shared.Monitor.Latest.Any(s => s.Running))
        {
            Dialog.Tell(this, DialogKind.Info, L.Text("Close the game first"), L.Text("LocalExile can only be updated while the game and its servers are closed. Close the game, wait for the servers to stop, then press Update now again."));
            return;
        }
        // A release for a newer client than the only one on this PC would leave the player unable to play (ClientUpdate).
        string clientFolder = Path.Combine(Environment.CurrentDirectory, "Client");
        if (ClientUpdate.ClientOf(release) is { } needs && Directory.Exists(clientFolder) && ClientLocator.BuildOf(clientFolder) is { } have
            && ClientLocator.IsOlder(have, needs) && await Task.Run(() => ClientUpdate.FindClient(needs, default)) is null
            && Dialog.Ask(this, DialogKind.Warning, L.Text("Keep this version?"),
                L.Text("LocalExile {0} needs the Path of Exile {1} client, and this PC has only {2}. After this update you could not play until you have a {1} client.", release.Version, needs, have),
                L.Text("Keep this version"), L.Text("Update anyway"))) return;
        if (!Dialog.Ask(this, DialogKind.Question, L.Text("Update LocalExile to {0}?", release.Version),
                L.Text("Waypoint downloads {0:0} MB, checks it, and puts it over this install. Your characters, keys and game client are kept, and your saves are copied first when Automatic backups is on. The next Play may extract game data again.", release.ZipBytes / 1e6),
                L.Text("Update"))) return;
        ExileUpdateNow.IsEnabled = ExileLater.IsEnabled = false;
        string folder = Environment.CurrentDirectory;
        void Say(string text) => Dispatcher.BeginInvoke(() => ExileUpdateText.Text = text);
        try
        {
            bool ran = await _shared.RunExclusiveAsync(L.Text("LocalExile update"), async () =>
            {
                if (_shared.Settings.AutomaticBackups)
                {
                    Say(L.Text("Copying your saves …"));
                    if (LocalExileReleases.BackUpSaves(folder, LocalExileReleases.Installed(folder), DateTime.Now) is { } backup) _shared.Logs.Write($"saves copied to {backup}");
                }
                using var client = Updates.Client();
                bool extracting = false;
                await LocalExileReleases.InstallAsync(client, release, folder,
                    (done, total) => Say(extracting ? L.Text("Installing: {0:0} of {1:0} MB", done / 1e6, total / 1e6) : L.Text("Downloading: {0:0} of {1:0} MB", done / 1e6, total / 1e6)),
                    () => extracting = true, CancellationToken.None);
            });
            if (!ran)
            {
                Say(L.Text("Something else is using LocalExile. Try again when it is done."));
                return;
            }
            _shared.Logs.Write($"LocalExile updated to {release.Version}", Severity.Info);
            _exileRelease = null;
            ExileUpdateBar.Visibility = Visibility.Collapsed;
            InstallView.InstallChanged(() => L.Text("LocalExile was updated."));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException
            or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            Say(L.Text("The update failed: {0}", ex.Message));
            _shared.Logs.Write($"LocalExile update failed: {ex.Message}", Severity.Error);
        }
        finally { ExileUpdateNow.IsEnabled = ExileLater.IsEnabled = true; }
    }

    void ExilePageClicked(object sender, RoutedEventArgs e)
    {
        if (_exileRelease?.Page is { Length: > 0 } page)
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
    }

    void ExileLaterClicked(object sender, RoutedEventArgs e) => ExileUpdateBar.Visibility = Visibility.Collapsed;

    /// <summary>A client that starts sends the window to the tray; when no client is left it comes back. A client that
    /// Play closes and starts again (one live.ps1 run) keeps it in the tray, and a window opened while the game already
    /// runs stays open.</summary>
    void ClientSeen(bool running)
    {
        bool started = running && _clientRunning == false;
        _clientRunning = running;
        if (started && _shared.Settings.TrayWhileGameRuns && IsVisible && !_closing)
        {
            _hiddenForGame = true;
            Hide();
            _tray.Visible = true;
            _tray.Notify(L.Text("The game is running: Waypoint waits here and comes back when the game closes."));
        }
        else if (!running && _hiddenForGame && !_shared.IsLiveRunning)
        {
            ShowFromTray();
        }
    }

    void ShowFromTray()
    {
        _hiddenForGame = false;
        _tray.Visible = false;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>A second start of Waypoint: this window comes forward; nothing in it changes.</summary>
    public AppActivationReply ActivateFromLaunch(AppInstanceIdentity identity, AppLaunchRequest request)
    {
        var reply = AppActivationPolicy.Evaluate(identity, request, Environment.CurrentDirectory, _shared.IsLiveRunning, _closing);
        if (!_closing)
        {
            ShowFromTray();
            WindowActivation.Focus(this);
        }
        return reply;
    }

    /// <summary>The servers and the client run on without Waypoint. Closing asks what to do until the player remembers an
    /// answer, but only when something runs: with nothing running there is nothing to decide.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        if (_deciding) { e.Cancel = true; return; }
        var settings = _shared.Settings;
        bool sessionEnding = Application.Current is App { IsSessionEnding: true };
        // Waypoint is stopping what runs before it leaves this folder, and closes by itself when that has ended. Nothing
        // is asked or said meanwhile: a question open when the wait ends would keep the window from closing.
        if (_shared.Leaving && !sessionEnding) { e.Cancel = true; _explicitExit = false; return; }
        bool anything = _shared.Monitor.Latest.Any(s => s.Running && s.Service.Kind is not ServiceKind.Recorder);
        var action = WindowClosePolicy.Decide(settings.ForBridge, _shared.IsLiveRunning, _explicitExit, sessionEnding);
        _explicitExit = false;
        // Taken for this close alone: a close that is refused must not leave it for the next one.
        bool? stopOverride = _stopOverride;
        _stopOverride = null;
        if (action == WindowCloseAction.Ask && !anything && !settings.CloseToTray && !settings.AlwaysAskOnClose) action = WindowCloseAction.Exit;
        switch (action)
        {
            case WindowCloseAction.Ask:
                e.Cancel = true;
                _deciding = true;
                Dispatcher.BeginInvoke(AskClose);
                return;
            case WindowCloseAction.Hide:
                e.Cancel = true;
                Dispatcher.BeginInvoke(HideToTray);
                return;
            case WindowCloseAction.Wait:
                e.Cancel = true;
                Dialog.Tell(this, DialogKind.Info, L.Text("{0} is still running", _shared.BusyWith), L.Text("Close Waypoint when it is done."));
                return;
        }
        bool stop = stopOverride ?? settings.StopServicesOnExit;
        if (stop && anything && !sessionEnding)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(StopAndClose);
            return;
        }
        _closing = true;
    }

    /// <summary>The end of the setup guide: the Accounts section's Create dialog.</summary>
    internal async void CreateFirstAccount()
    {
        ShowSection(Accounts);
        await Accounts.CreateAccountAsync();
    }

    /// <summary>A real exit, whatever closing the window is set to do: Waypoint starts again, on another folder say. What
    /// runs is left as it is, whatever is set for an exit: whoever asked for the change has answered that already
    /// ("Switch without stopping"), and stopping is not what starting again is for.</summary>
    internal void ExitNow()
    {
        _explicitExit = true;
        _stopOverride = false;
        Close();
    }

    void AskClose()
    {
        try
        {
            var settings = _shared.Settings;
            var dialog = new CloseBehaviorDialog(this, settings.StopServicesOnExit, settings.CloseToTray, settings.AlwaysAskOnClose);
            if (dialog.ShowDialog() != true || dialog.Choice is not { } choice) return;
            bool stop = dialog.StopServices.IsChecked == true;
            if (dialog.RememberChoice.IsChecked == true)
            {
                settings.CloseToTray = choice == WindowCloseAction.Hide;
                settings.StopServicesOnExit = stop;
                settings.CloseBehaviorConfirmed = true;
                settings.AlwaysAskOnClose = false;
                settings.Save();
            }
            if (choice == WindowCloseAction.Hide) { HideToTray(); return; }
            _stopOverride = stop;
            _explicitExit = true;
            Dispatcher.BeginInvoke(Close);
        }
        finally { _deciding = false; }
    }

    void HideToTray()
    {
        _tray.Visible = true;
        Hide();
    }

    async void StopAndClose()
    {
        IsEnabled = false;
        Title = L.Text("Waypoint: stopping …");
        await _shared.StopAllAsync(_ => { });
        _closing = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        UpdateChristmasBadgeAnimation(false);
        ChristmasTheme.EnabledChanged -= ChristmasEnabledChanged;
        ChristmasTheme.Detach(this);
        _tray.Dispose();
        _shared.Dispose();
        base.OnClosed(e);
    }
}
