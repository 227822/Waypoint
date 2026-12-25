using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.Core.LootFilter;

namespace Waypoint;

/// <summary>
/// The loot filter editor (Tools section): sections on the left, their rules in the middle, the chosen rule on the right. What
/// it does is <see cref="FilterEditor"/>'s; this fills the controls and hands back what the player does with them. Lists make
/// only the rows in view, and the right side is one set of controls for every rule.
/// The Linux copy of src/Waypoint/LootFilterWindow.xaml.cs, in Avalonia.
/// </summary>
partial class LootFilterWindow : FormWindow
{
    readonly FilterEditor _editor;
    Process? _player;
    readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(500) }, _search = new() { Interval = TimeSpan.FromMilliseconds(150) },
        _refresh = new() { Interval = TimeSpan.FromMilliseconds(200) }, _pasted = new() { Interval = TimeSpan.FromMilliseconds(250) };
    EditorRule? _rule;
    IReadOnlyList<string> _suggested = [];
    // While controls are being filled their events change nothing.
    bool _filling;
    int _busy, _searches, _previews, _checks, _soundRun;
    CancellationTokenSource? _openCts;
    string _page = "";
    string? _preset;
    int _seed;

    /// <param name="editor">Another engine than Waypoint's own, for tests.</param>
    internal LootFilterWindow(FilterEditor? editor = null)
    {
        _editor = editor ?? LootFilterEditor.Create();
        _filling = true;
        InitializeComponent();
        _filling = false;
        // A window of its own in the taskbar, not kept in front of Waypoint's.
        ShowInTaskbar = true;
        if (Screens.Primary is { } screen)
        {
            MinWidth = Math.Min(MinWidth, screen.WorkingArea.Width / screen.Scaling);
            MinHeight = Math.Min(MinHeight, screen.WorkingArea.Height / screen.Scaling);
        }
        foreach (var s in FilterSources.Strictness)
        {
            var choice = new RadioButton { Classes = { "choice" }, GroupName = "Strictness", Tag = s.Id };
            choice.Click += StrictnessClicked;
            Strictness.Children.Add(choice);
        }
        foreach (string preset in FilterEditorTexts.Presets.Select(p => p.Id))
        {
            var button = new Button { Tag = preset, Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => { _preset = preset; _seed = Environment.TickCount; _ = PreviewAsync(); };
            Presets.Children.Add(button);
        }
        ShowTexts();
        _editor.Changed += EditorChanged;
        _save.Tick += async (_, _) => { _save.Stop(); await RunAsync(async () => { await _editor.SaveAsync(); ShowSaved(); }); };
        _search.Tick += (_, _) => { _search.Stop(); ShowRules(); };
        _refresh.Tick += (_, _) => { _refresh.Stop(); if (_page == "preview" && _preset is not null) _ = PreviewAsync(); if (_page == "check") _ = CheckItemAsync(); };
        _pasted.Tick += (_, _) => { _pasted.Stop(); _ = CheckItemAsync(); };
        L.Current.PropertyChanged += LanguageChanged;
        Closing += WindowClosing;
        KeyDown += WindowKey;
        Details.AddHandler(PointerWheelChangedEvent, DetailsWheel, RoutingStrategies.Tunnel);
        AddBox.AddHandler(KeyDownEvent, AddKey, RoutingStrategies.Tunnel);
        Opened += async (_, _) => await OpenAsync(stop => _editor.OpenAsync(stop: stop), L.Text("Loading loot filter…"));
        Closed += (_, _) =>
        {
            _openCts?.Cancel();
            L.Current.PropertyChanged -= LanguageChanged;
            foreach (var timer in new[] { _save, _search, _refresh, _pasted }) timer.Stop();
            // The toolkit keeps bound rows that do not notify, and through them the whole window.
            _editor.Changed -= EditorChanged;
            _filling = true;
            Choose(null);
            SectionList.ItemsSource = RuleList.ItemsSource = GroundDrops.ItemsSource = null;
            ItemResult.Children.Clear();
            StopSound();
        };
    }

    // ---- The open filter -------------------------------------------------------------------------------------------

    /// <summary>A step that may fail with something to tell; the window stays as it was.</summary>
    async Task<bool> RunAsync(Func<Task> step, CancellationToken stop = default)
    {
        try { await step(); return true; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Say(L.Text("Cancelled."), false);
            return false;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or HttpRequestException
            or TaskCanceledException or JsonException or Win32Exception or ArgumentException)
        {
            Say(e.Message, true);
            return false;
        }
    }

    /// <summary>Opens, switches or imports a filter: nothing can be edited meanwhile, since an edit belongs to what is shown.</summary>
    async Task OpenAsync(Func<CancellationToken, Task> open, string working)
    {
        _save.Stop();
        string? section = (SectionList.SelectedItem as EditorSection)?.Title, rule = _rule?.Id;
        var focused = FocusManager?.GetFocusedElement();
        CommitTyped();
        using var cts = new CancellationTokenSource();
        var prior = _openCts;
        _openCts = cts;
        if (_busy++ == 0)
        {
            TopBar.IsEnabled = Body.IsEnabled = false;
            RetryButton.IsVisible = false;
            CancelButton.IsEnabled = true;
            CancelButton.IsVisible = true;
        }
        Say(working, false);
        Cursor = new Cursor(StandardCursorType.AppStarting);
        try
        {
            if (await RunAsync(() => open(cts.Token), cts.Token)) ShowFilter(section, rule);
            else if (_editor.Rules.Count > 0) ShowTop();
        }
        finally
        {
            if (ReferenceEquals(_openCts, cts)) _openCts = prior;
            Cursor = Cursor.Default;
            if (--_busy == 0)
            {
                CancelButton.IsVisible = false;
                // Without a filter there is nothing to edit, only to try again.
                TopBar.IsEnabled = Body.IsEnabled = _editor.Id.Length > 0;
                RetryButton.IsVisible = _editor.Id.Length == 0;
                if (focused is Control { IsVisible: true } element) element.Focus();
            }
        }
    }

    void CancelClicked(object? sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        _openCts?.Cancel();
    }

    async void RetryClicked(object? sender, RoutedEventArgs e) => await OpenAsync(stop => _editor.OpenAsync(stop: stop), L.Text("Loading loot filter…"));

    void ShowFilter(string? section, string? rule)
    {
        ShowTop();
        // The sections under their chapters' headings.
        var view = _editor.Sections.GroupBy(s => s.Chapter).SelectMany(g => new object[] { new EditorHeading(g.Key) }.Concat(g)).ToList();
        _filling = true;
        SectionList.ItemsSource = view;
        if (_page.Length == 0) SectionList.SelectedItem = _editor.Sections.FirstOrDefault(s => s.Title == section) ?? _editor.Sections.FirstOrDefault();
        _filling = false;
        Choose(_editor.Rule(rule));
        if (_page.Length == 0) ShowRules();
        ItemResult.Children.Clear();
        if (_page == "own") ShowOwn(0);
        if (_page == "preview" && _preset is not null) _ = PreviewAsync();
        if (_page == "check") _ = CheckItemAsync();
        Say(_editor.ModProblems.Count > 0 ? L.Text("A mod's loot filter part was left out: {0}", string.Join(" ", _editor.ModProblems)) : "", false);
    }

    void ShowTop()
    {
        _filling = true;
        FilterBox.ItemsSource = _editor.Filters;
        FilterBox.SelectedValue = _editor.Id;
        // Without the undo of the filter shown before.
        NameBox.IsUndoEnabled = false;
        NameBox.Text = _editor.Custom.Name;
        NameBox.IsUndoEnabled = true;
        DeleteButton.IsEnabled = _editor.Filters.Count > 1;
        TempBeams.IsChecked = _editor.Custom.TemporaryBeams;
        foreach (var choice in Strictness.Children.OfType<RadioButton>()) choice.IsChecked = (string)choice.Tag! == _editor.Custom.Strictness;
        About.Text = FilterSources.Strictness.FirstOrDefault(s => s.Id == _editor.Custom.Strictness).About is { } about ? L.Text(about) : "";
        _filling = false;
    }

    void EditorChanged()
    {
        _save.Stop();
        _save.Start();
        _refresh.Stop();
        _refresh.Start();
        if (_rule is not null) ResetButton.IsEnabled = _rule.IsChanged;
    }

    void ShowSaved()
    {
        if (NameBox.Text != _editor.Custom.Name && !NameBox.IsFocused) NameBox.Text = _editor.Custom.Name;
        Say(L.Text("Changes saved"), false);
    }

    void Say(string text, bool error)
    {
        Status.Text = text;
        Bind(Status, error ? "Shell.Error" : "Shell.TextSecondary");
    }

    static void Bind(TextBlock text, string brush) => text[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(brush);

    async void FilterChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (!_filling && FilterBox.SelectedValue is string id && id != _editor.Id) await OpenAsync(stop => _editor.OpenAsync(id, stop), L.Text("Loading loot filter…"));
    }

    async void StrictnessClicked(object? sender, RoutedEventArgs e)
    {
        string strictness = (string)((RadioButton)sender!).Tag!;
        if (strictness != _editor.Custom.Strictness) await OpenAsync(stop => _editor.SetStrictnessAsync(strictness, stop), L.Text("Switching strictness…"));
    }

    async void NameLeft(object? sender, RoutedEventArgs e)
    {
        if (_filling || _editor.Rules.Count == 0) return;
        await RunAsync(() => _editor.RenameAsync(NameBox.Text ?? ""));
        ShowTop();
    }

    void NameKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) NameLeft(sender, e);
    }

    async void NewClicked(object? sender, RoutedEventArgs e) => await OpenAsync(stop => _editor.NewAsync(copy: false, stop), L.Text("Loading loot filter…"));
    async void CopyClicked(object? sender, RoutedEventArgs e) => await OpenAsync(stop => _editor.NewAsync(copy: true, stop), L.Text("Loading loot filter…"));

    async void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (Dialog.Ask(this, DialogKind.Warning, L.Text("Delete"), L.Text("Delete \"{0}\" from Waypoint? A copy already saved to the game stays there.", _editor.Custom.Name), L.Text("Delete")))
            await OpenAsync(_editor.DeleteAsync, L.Text("Loading loot filter…"));
    }

    void TempBeamsClicked(object? sender, RoutedEventArgs e)
    {
        _editor.Custom.TemporaryBeams = TempBeams.IsChecked == true;
        _editor.Edited();
    }

    async void WriteClicked(object? sender, RoutedEventArgs e)
    {
        WriteButton.IsEnabled = false;
        await RunAsync(async () => Say(FilterEditorTexts.Written(await _editor.WriteAsync()), false));
        WriteButton.IsEnabled = true;
    }

    void WindowClosing(object? sender, WindowClosingEventArgs e)
    {
        CommitTyped();
        if ((NameBox.Text ?? "").Trim() is { Length: > 0 } name && name != _editor.Custom.Name)
        {
            _editor.Custom.Name = name;
            _editor.Edited();
        }
        try { _editor.SaveNow(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            e.Cancel = !Dialog.Ask(this, DialogKind.Warning, L.Text("Loot filter"), x.Message, L.Text("Close without saving"));
        }
    }

    void WindowKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control) return;
        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    // ---- Sections, rules and pages ---------------------------------------------------------------------------------

    /// <summary>A heading in a list cannot be chosen; the rows are used again, so each is told which it is.</summary>
    void RowPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        bool row = ((ListBox)sender!).Items[e.Index] is not EditorHeading;
        e.Container.IsHitTestVisible = e.Container.Focusable = row;
    }

    void SectionChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling || SectionList.SelectedItem is not EditorSection) return;
        ShowPage("");
        ClearSearch();
        ShowRules();
    }

    void PageChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling || (Pages.SelectedItem as ListBoxItem)?.Tag is not string page) return;
        ClearSearch();
        ShowPage(page);
        if (page == "own") ShowOwn(0);
        if (page == "check") _ = CheckItemAsync();
        if (page == "preview") { _preset ??= "mixed"; _ = PreviewAsync(); }
    }

    void ClearSearch()
    {
        _filling = true;
        SearchBox.Text = "";
        _filling = false;
        _search.Stop();
    }

    void ShowPage(string page)
    {
        _page = page;
        _filling = true;
        if (page.Length > 0) SectionList.SelectedItem = null;
        Pages.SelectedItem = Pages.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Tag! == page);
        _filling = false;
        foreach (var (name, view) in new (string, Control)[] { ("", RuleList), ("preview", PreviewPage), ("check", CheckPage), ("own", OwnPage), ("import", ImportPage) })
            view.IsVisible = name == page;
        Nothing.IsVisible = false;
    }

    void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_filling) return;
        _search.Stop();
        _search.Start();
    }

    void ShowRules()
    {
        string text = (SearchBox.Text ?? "").Trim();
        if (text.Length > 0)
        {
            ShowPage("");
            _filling = true;
            SectionList.SelectedItem = null;
            _filling = false;
            SetRows(_editor.Search(text));
            _ = LookupAsync(text);
        }
        else if (_page.Length == 0)
        {
            if (SectionList.SelectedItem is null && _editor.Sections.Count > 0)
            {
                _filling = true;
                SectionList.SelectedItem = (_rule is not null ? _editor.SectionOf(_rule) : null) ?? _editor.Sections[0];
                _filling = false;
            }
            SetRows((SectionList.SelectedItem as EditorSection)?.Rows ?? []);
        }
    }

    /// <summary>The list's rows, with the open rule marked when it is one of them.</summary>
    void SetRows(IReadOnlyList<object> rows)
    {
        _filling = true;
        RuleList.ItemsSource = rows;
        RuleList.SelectedItem = _rule is not null && rows.Contains(_rule) ? _rule : null;
        if (RuleList.SelectedItem is { } chosen) RuleList.ScrollIntoView(chosen);
        else if (rows.Count > 0) RuleList.ScrollIntoView(rows[0]);
        _filling = false;
        Nothing.IsVisible = rows.Count == 0 && _editor.Rules.Count > 0;
    }

    /// <summary>The items whose names hold the search, above the rules, with the rule that decides each.</summary>
    async Task LookupAsync(string text)
    {
        int run = ++_searches;
        IReadOnlyList<EditorDrop> drops = [];
        if (text.Length < 2 || !await RunAsync(async () => drops = await _editor.LookupAsync(text, Area))) return;
        if (run != _searches || (SearchBox.Text ?? "").Trim() != text || drops.Count == 0) return;
        SetRows([new EditorHeading(L.Text("Where these items go, as a plain drop at area level {0}", Area)), .. drops, .. _editor.Search(text)]);
    }

    void RuleChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        if (RuleList.SelectedItem is EditorRule rule) Choose(rule);
        else if (RuleList.SelectedItem is EditorDrop { Rule: { } decides }) Choose(decides);
    }

    /// <summary>Opens a rule on the right, and in its section when the list does not have it.</summary>
    void GoTo(EditorRule rule)
    {
        Choose(rule);
        ClearSearch();
        ShowPage("");
        _filling = true;
        SectionList.SelectedItem = _editor.SectionOf(rule);
        _filling = false;
        ShowRules();
    }

    // ---- The chosen rule -------------------------------------------------------------------------------------------

    void Choose(EditorRule? rule)
    {
        // What is being typed belongs to the rule that was open.
        if (!ReferenceEquals(rule, _rule)) CommitTyped();
        if (_rule is not null) _rule.PropertyChanged -= RuleChanged;
        _rule = rule;
        if (rule is not null) rule.PropertyChanged += RuleChanged;
        Details.DataContext = rule;
        Details.IsVisible = rule is not null;
        NoRule.IsVisible = rule is null;
        if (rule is null) return;
        Details.Offset = default;
        AddBox.Text = "";
        AddProblem.IsVisible = false;
        RuleTitle.Text = rule.Title;
        RulePath.Text = rule.Path;
        RuleNote.Text = rule.Description ?? "";
        ItemPanel.IsVisible = rule.HasItems;
        _filling = true;
        MoveBox.ItemsSource = rule.HasItems ? rule.Siblings : null;
        _filling = false;
        ShowRule();
        ShowItems();
    }

    void RuleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_filling) ShowRule();
        if (_rule is not null && !ReferenceEquals(ItemList.Tag, _rule.Items)) ShowItems();
    }

    void ShowRule()
    {
        if (_rule is not { } rule) return;
        _filling = true;
        var look = rule.Look;
        ResetButton.IsEnabled = rule.IsChanged;
        foreach (var choice in new[] { DoShow, DoHide, DoOff })
        {
            string action = (string)choice.Tag!;
            choice.IsChecked = rule.Action == action || action == "Show" && rule.Action == "Minimal";
            choice.IsEnabled = rule.Can(action) || choice.IsChecked == true;
        }
        FontSlider.Value = look.FontSize;
        FontValue.Text = look.FontSize.ToString(CultureInfo.CurrentCulture);
        foreach (var (color, swatch, alpha, none) in new[] { (look.Text, TextSwatch, TextAlpha, TextNone), (look.Border, BorderSwatch, BorderAlpha, BorderNone), (look.Back, BackSwatch, BackAlpha, BackNone) })
        {
            ((Border)swatch.Content!).Background = color is { } c ? FilterBrush.Of(c with { A = 255 }) : Brushes.Transparent;
            alpha.Value = color?.A ?? 255;
            alpha.IsEnabled = color is not null;
            none.Opacity = color is null ? 0 : 1;
            none.IsHitTestVisible = color is not null;
        }
        ShowSounds();
        VolumeSlider.Value = look.Volume;
        IconColorBox.SelectedValue = look.IconColor ?? "";
        IconShapeBox.SelectedValue = look.IconShape ?? "Circle";
        IconSizeBox.SelectedValue = look.IconSize;
        IconShapeBox.IsEnabled = IconSizeBox.IsEnabled = look.IconColor is not null;
        BeamBox.SelectedValue = look.Beam ?? "";
        BeamTemp.IsChecked = look.BeamTemporary;
        BeamTemp.IsEnabled = look.Beam is not null;
        ShowNumbers(rule);
        _filling = false;
    }

    /// <summary>The wheel scrolls the panel, also over a closed list that has the focus: it would change the rule.</summary>
    void DetailsWheel(object? sender, PointerWheelEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ComboBox>(includeSelf: true) is not { IsDropDownOpen: false }) return;
        Details.Offset = Details.Offset.WithY(Math.Clamp(Details.Offset.Y - e.Delta.Y * 50, 0, Math.Max(0, Details.Extent.Height - Details.Viewport.Height)));
        e.Handled = true;
    }

    void ActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_rule is { } rule) rule.Action = (string)((RadioButton)sender!).Tag!;
    }

    void ResetClicked(object? sender, RoutedEventArgs e) => _rule?.Reset();

    void FontChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_filling) _rule?.Set("SetFontSize", ((int)e.NewValue).ToString(CultureInfo.InvariantCulture));
    }

    void SwatchClicked(object? sender, RoutedEventArgs e)
    {
        if (_rule is not { } rule) return;
        string keyword = (string)((Button)sender!).Tag!;
        string? before = rule.Line(keyword);
        var now = FilterColor.Parse(before) ?? new FilterColor(255, 255, 255);
        void Set(Color c)
        {
            // The picker tells the colour it opens with, too.
            if ((c.R, c.G, c.B) != (now.R, now.G, now.B) || rule.Line(keyword) != before) rule.SetColor(keyword, new FilterColor(c.R, c.G, c.B, now.A));
        }
        string name = keyword switch { "SetTextColor" => L.Text("Text"), "SetBorderColor" => L.Text("Border"), _ => L.Text("Background") };
        bool opened = false;
        var picker = new ColorPickerDialog(this, name, Color.FromRgb(now.R, now.G, now.B), c => { if (opened) Set(c); });
        opened = true;
        if (picker.ShowDialog() != true) rule.Set(keyword, before);
    }

    void AlphaChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_filling || _rule is not { } rule) return;
        string keyword = (string)((Slider)sender!).Tag!;
        if (FilterColor.Parse(rule.Line(keyword)) is { } color) rule.SetColor(keyword, color with { A = (byte)e.NewValue });
    }

    void ColorCleared(object? sender, RoutedEventArgs e) => _rule?.Set((string)((Button)sender!).Tag!, null);

    // ---- Sound, icon, beam -----------------------------------------------------------------------------------------

    void ShowSounds()
    {
        var look = _rule!.Look;
        var sounds = FilterEditorTexts.Sounds(_editor.SoundFiles, look.OwnSound);
        if (SoundBox.ItemsSource is not List<KeyValuePair<string, string>> shown || !shown.SequenceEqual(sounds)) SoundBox.ItemsSource = sounds;
        SoundBox.SelectedValue = look.OwnSound is { } own ? FilterEditorTexts.File + own : look.Sound ?? "";
        ToolTip.SetTip(SoundBox, L.Text("Your own sounds (.mp3 or .wav) go in {0}.", _editor.GameFolder));
    }

    async void SoundsOpened(object? sender, EventArgs e)
    {
        await RunAsync(_editor.ReadSoundsAsync);
        if (_rule is null) return;
        _filling = true;
        ShowSounds();
        _filling = false;
    }

    void SoundChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling || SoundBox.SelectedValue is not string) return;
        SetSound();
        _ = PlayAsync();
    }

    void VolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_filling && SoundBox.SelectedValue is string { Length: > 0 }) SetSound();
    }

    void SetSound()
    {
        string sound = (string)SoundBox.SelectedValue!;
        bool file = sound.StartsWith(FilterEditorTexts.File, StringComparison.Ordinal);
        _rule?.SetSound(file ? null : sound, file ? sound[FilterEditorTexts.File.Length..] : null, (int)VolumeSlider.Value);
    }

    async void PlayClicked(object? sender, RoutedEventArgs e) => await PlayAsync();

    async Task PlayAsync()
    {
        if (_rule?.Look is not { } look) return;
        int run = ++_soundRun;
        SoundNote.Text = "";
        try
        {
            string? file = look.OwnSound is { } own ? _editor.OwnSound(own) : look.Sound is { } id ? await _editor.SoundAsync(id) : null;
            if (file is null || run != _soundRun) return;
            StopSound();
            _player = PlayFile(file, Math.Clamp(look.Volume / (double)FilterLook.MaxVolume, 0, 1));
            if (_player is null) SoundNote.Text = L.Text("No program to play sounds was found: install ffplay, pw-play or paplay.");
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException or Win32Exception)
        {
            SoundNote.Text = L.Text("Alert sounds are not available: {0}", e.Message);
        }
    }

    void StopSound()
    {
        try { if (_player is { HasExited: false }) _player.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        _player?.Dispose();
        _player = null;
    }

    /// <summary>Plays a file with the first program there is for it: ffplay knows every kind, the others WAV and, newer, MP3.</summary>
    static Process? PlayFile(string file, double volume)
    {
        string Number(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        foreach (var (program, args) in new (string, string[])[]
        {
            ("ffplay", ["-nodisp", "-autoexit", "-loglevel", "quiet", "-volume", Number(Math.Round(volume * 100)), file]),
            ("pw-play", ["--volume", Number(volume), file]), ("paplay", ["--volume", Number(Math.Round(volume * 65536)), file]),
        })
            if (Platform.OnPath(program) is { } path) return Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = false });
        return null;
    }

    void IconChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (!_filling) _rule?.SetIcon(IconSizeBox.SelectedValue as int? ?? 1, IconColorBox.SelectedValue as string, IconShapeBox.SelectedValue as string);
    }

    void BeamChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (!_filling) _rule?.SetBeam(BeamBox.SelectedValue as string, BeamTemp.IsChecked == true);
    }

    void BeamTempClicked(object? sender, RoutedEventArgs e) => _rule?.SetBeam(BeamBox.SelectedValue as string, BeamTemp.IsChecked == true);

    // ---- Conditions ------------------------------------------------------------------------------------------------

    sealed record NumberRow(DockPanel Panel, TextBlock Name, ComboBox Operator, TextBox Value);

    /// <summary>A number still being typed goes to its rule, also when another program has the focus.</summary>
    void CommitTyped()
    {
        foreach (var row in _numberRows.Where(r => r.Panel.IsVisible)) SetNumber(row);
    }

    void SetNumber(NumberRow row)
    {
        if (!_filling) _rule?.SetNumber((string)row.Panel.Tag!, (string)row.Operator.SelectedItem!, (row.Value.Text ?? "").Trim());
    }

    readonly List<NumberRow> _numberRows = [];

    void ShowNumbers(EditorRule rule)
    {
        var numbers = rule.Numbers;
        NumberPanel.IsVisible = numbers.Count > 0;
        // The rows are made once and filled for each rule.
        bool same = ReferenceEquals(NumberRows.Tag, rule);
        NumberRows.Tag = rule;
        while (_numberRows.Count < numbers.Count) _numberRows.Add(AddNumberRow());
        for (int i = 0; i < _numberRows.Count; i++)
        {
            var row = _numberRows[i];
            row.Panel.IsVisible = i < numbers.Count;
            if (i >= numbers.Count) continue;
            row.Name.Text = numbers[i].Keyword;
            row.Panel.Tag = numbers[i].Keyword;
            AutomationProperties.SetName(row.Value, numbers[i].Keyword);
            row.Operator.SelectedItem = numbers[i].Operator;
            // The player may be typing in it.
            if (!same || !row.Value.IsFocused) row.Value.Text = numbers[i].Number;
        }
    }

    NumberRow AddNumberRow()
    {
        var panel = new DockPanel { Height = 38 };
        var row = new NumberRow(panel, new TextBlock { Classes = { "filterField" } },
            new ComboBox { Width = 72, ItemsSource = new[] { ">=", "<=", "=", "==", ">", "<" }, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center },
            new TextBox { Width = 70, VerticalAlignment = VerticalAlignment.Center });
        // Leaving it sets it, and shows again what was not a number.
        row.Value.LostFocus += (_, _) => { SetNumber(row); if (!_filling) ShowRule(); };
        row.Value.KeyDown += (_, e) => { if (e.Key == Key.Enter) SetNumber(row); };
        row.Operator.SelectionChanged += (_, _) => SetNumber(row);
        DockPanel.SetDock(row.Value, Dock.Right);
        DockPanel.SetDock(row.Operator, Dock.Right);
        panel.Children.Add(row.Value);
        panel.Children.Add(row.Operator);
        panel.Children.Add(row.Name);
        NumberRows.Children.Add(panel);
        return row;
    }

    // ---- The rule's items ------------------------------------------------------------------------------------------

    void ShowItems()
    {
        if (_rule is not { HasItems: true } rule) return;
        ItemList.Tag = rule.Items;
        ItemList.ItemsSource = rule.Items.Select(i => new ItemChoice(i, L.Text(i))).ToList();
        ItemsHeading.Text = L.Text("{0} items", rule.Items.Count);
        ItemsChosen(this, null);
    }

    List<string> Chosen => [.. ItemList.SelectedItems?.Cast<ItemChoice>().Select(c => c.Original) ?? []];

    void ItemsChosen(object? sender, SelectionChangedEventArgs? e) =>
        RemoveButton.IsEnabled = MoveBox.IsEnabled = ItemList.SelectedItems?.Count > 0;

    void ItemKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && ItemList.SelectedItems?.Count > 0) RemoveClicked(sender, e);
    }

    void RemoveClicked(object? sender, RoutedEventArgs e)
    {
        int at = ItemList.SelectedIndex;
        _rule?.RemoveItems(Chosen);
        // The next item, so that Delete can go on.
        if (ItemList.ItemCount == 0) return;
        ItemList.SelectedIndex = Math.Clamp(at, 0, ItemList.ItemCount - 1);
        ItemList.ScrollIntoView(ItemList.SelectedItem!);
        ItemList.UpdateLayout();
        ItemList.ContainerFromIndex(ItemList.SelectedIndex)?.Focus();
    }

    void MoveChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling || _rule is not { } rule || MoveBox.SelectedItem is not EditorRule to) return;
        rule.MoveItems(Chosen, to);
        _filling = true;
        MoveBox.SelectedItem = null;
        _filling = false;
    }

    void AddTyped(object? sender, TextChangedEventArgs e)
    {
        AddProblem.IsVisible = false;
        _suggested = _rule is { HasItems: true } rule && AddBox.Text?.Trim().Length > 1 ? _editor.Suggest(rule, AddBox.Text) : [];
        Suggestions.ItemsSource = _suggested.Select(n => new ItemChoice(n, L.Text(n))).ToList();
        Suggestions.IsVisible = _suggested.Count > 0;
    }

    /// <summary>Resolve typed text (English or shown) to a canonical name without borrowing a highlighted suggestion.</summary>
    string ResolveTyped(string typed)
    {
        string text = typed.Trim();
        return _suggested.FirstOrDefault(n => L.Text(n).Equals(text, StringComparison.OrdinalIgnoreCase)) ?? L.Source(text);
    }

    void AddKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Add(Suggestions.SelectedItem is ItemChoice chosen ? chosen.Original : ResolveTyped(AddBox.Text ?? ""));
        else if (e.Key is Key.Down or Key.Up && Suggestions.ItemCount > 0)
            Suggestions.SelectedIndex = Math.Clamp(Suggestions.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Suggestions.ItemCount - 1);
        else if (e.Key == Key.Escape && AddBox.Text?.Length > 0) AddBox.Text = "";
        else return;
        e.Handled = true;
    }

    void SuggestionClicked(object? sender, PointerReleasedEventArgs e)
    {
        if (Suggestions.SelectedItem is ItemChoice name) Add(name.Original);
    }

    void AddClicked(object? sender, RoutedEventArgs e) => Add(ResolveTyped(AddBox.Text ?? ""));

    void Add(string text)
    {
        if (_rule is not { } rule || text.Trim().Length == 0) return;
        var (item, problem) = _editor.Check(rule, text);
        if (item is null)
        {
            AddProblem.Text = problem;
            AddProblem.IsVisible = true;
            return;
        }
        rule.AddItem(item);
        AddBox.Text = "";
        AddBox.Focus();
        ItemList.ScrollIntoView(new ItemChoice(item, L.Text(item)));
    }

    // ---- Drop preview ----------------------------------------------------------------------------------------------

    int Area => int.TryParse(AreaBox.Text, out int area) ? Math.Clamp(area, 1, 100) : 83;

    void PreviewOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (_filling) return;
        _refresh.Stop();
        _refresh.Start();
    }

    async Task PreviewAsync()
    {
        int run = ++_previews;
        int count = int.TryParse(CountBox.Text, out int c) ? Math.Clamp(c, 1, 100) : 30;
        IReadOnlyList<EditorDrop> drops = [];
        if (!await RunAsync(async () => drops = await _editor.PreviewAsync(_preset!, count, Area, _seed)) || run != _previews) return;
        int hidden = drops.Count(d => d.Hidden);
        GroundDrops.ItemsSource = ShowHidden.IsChecked == true ? drops : drops.Where(d => !d.Hidden).ToList();
        PreviewNote.Text = (hidden > 0 ? L.Text("{0} hidden", hidden) + ". " : "") + L.Text("Each item is a plain drop: no mods, influence or sockets. Click a label to open the rule that decides it.");
    }

    void DropClicked(object? sender, PointerReleasedEventArgs e)
    {
        if ((sender as Control)?.DataContext is EditorDrop { Rule: { } rule }) Choose(rule);
    }

    // ---- Check an item ---------------------------------------------------------------------------------------------

    void ItemPasted(object? sender, TextChangedEventArgs e)
    {
        _pasted.Stop();
        _pasted.Start();
    }

    async Task CheckItemAsync()
    {
        int run = ++_checks;
        ItemResult.Children.Clear();
        if (string.IsNullOrWhiteSpace(ItemBox.Text)) return;
        EditorItem? item = null;
        if (!await RunAsync(async () => item = await _editor.IdentifyAsync(ItemBox.Text!, Area)) || item is null || run != _checks || _page != "check") return;
        Say("", false);
        ItemResult.Children.Add(new ContentControl { Content = item.Drop, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        ItemResult.Children.Add(new TextBlock { Text = item.Facts, Classes = { "secondary" }, Margin = new Thickness(0, 8, 0, 0) });
        foreach (string note in item.Notes) ItemResult.Children.Add(Warning(note));
        if (item.Unsure.Count > 0)
        {
            ItemResult.Children.Add(Warning(L.Text("Not certain: the copied text does not say enough to tell whether these rules take it in game:")));
            var rules = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var rule in item.Unsure.Take(8)) rules.Children.Add(Link(rule.Title, rule));
            ItemResult.Children.Add(rules);
        }
        ItemResult.Children.Add(new TextBlock { Text = L.Text("Rules it passes, in order:"), Classes = { "filterHeading" } });
        foreach (var (text, rule) in item.Chain)
            ItemResult.Children.Add(rule is null ? new TextBlock { Text = text, Margin = new Thickness(0, 0, 0, 6) } : Link(text, rule));
        if (item.Unsure.Count == 0 && item.Drop.Rule is { } decides) Choose(decides);

        TextBlock Warning(string text)
        {
            var block = new TextBlock { Text = text, Margin = new Thickness(0, 6, 0, 0) };
            Bind(block, "Shell.Warning");
            return block;
        }
        Button Link(string text, EditorRule rule)
        {
            var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) => { if (_editor.Rule(rule.Id) is { } now) GoTo(now); };
            return button;
        }
    }

    // ---- The player's own rules ------------------------------------------------------------------------------------

    void ShowOwn(int choose)
    {
        _filling = true;
        OwnList.ItemsSource = _editor.Custom.OwnRules.Select((r, i) => new TextBlock { Text = FilterEditorTexts.OwnName(r, i), Height = 28, Padding = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.NoWrap }).ToList();
        OwnList.SelectedIndex = Math.Min(choose, _editor.Custom.OwnRules.Count - 1);
        _filling = false;
        OwnChosen(this, null);
    }

    OwnRule? Own => OwnList.SelectedIndex >= 0 && OwnList.SelectedIndex < _editor.Custom.OwnRules.Count ? _editor.Custom.OwnRules[OwnList.SelectedIndex] : null;

    void OwnChosen(object? sender, SelectionChangedEventArgs? e)
    {
        if (_filling) return;
        _filling = true;
        OwnEditor.IsVisible = Own is not null;
        OwnText.IsUndoEnabled = false;
        OwnText.Text = Own?.Text ?? "";
        OwnText.IsUndoEnabled = true;
        OwnPlace.Text = Own?.Before is { Length: > 0 } before ? L.Text("Imported; it runs before {0}", before.Replace(';', ' ')) : "";
        _filling = false;
    }

    void OwnTyped(object? sender, TextChangedEventArgs e)
    {
        if (_filling || Own is not { } own) return;
        string text = (OwnText.Text ?? "").Replace("\r\n", "\n");
        if (text == own.Text) return;
        own.Text = text;
        ((TextBlock)OwnList.SelectedItem!).Text = FilterEditorTexts.OwnName(own, OwnList.SelectedIndex);
        _editor.Edited();
    }

    void OwnAdded(object? sender, RoutedEventArgs e)
    {
        _editor.Custom.OwnRules.Insert(0, new OwnRule { Text = "Show\n\tBaseType == \"Divine Orb\"\n\tSetFontSize 45" });
        _editor.Edited();
        ShowOwn(0);
        OwnText.Focus();
    }

    void OwnRemoved(object? sender, RoutedEventArgs e)
    {
        if (Own is not { } own) return;
        int at = OwnList.SelectedIndex;
        _editor.Custom.OwnRules.Remove(own);
        _editor.Edited();
        ShowOwn(Math.Max(0, at - 1));
    }

    // ---- Import ----------------------------------------------------------------------------------------------------

    async void ImportOpened(object? sender, RoutedEventArgs e)
    {
        ClearSearch();
        ShowPage("import");
        ImportResult.Text = "";
        List<KeyValuePair<string, string>> files = [];
        await RunAsync(async () => files = await _editor.FilesAsync());
        ImportList.ItemsSource = files;
        ImportList.SelectedIndex = files.Count > 0 ? 0 : -1;
        ImportEdit.IsEnabled = ImportConvert.IsEnabled = files.Count > 0;
    }

    async void ImportEditClicked(object? sender, RoutedEventArgs e)
    {
        if (ImportList.SelectedValue is string path) await ImportAsync(path, convert: false);
    }

    async void ImportConvertClicked(object? sender, RoutedEventArgs e)
    {
        if (ImportList.SelectedValue is string path) await ImportAsync(path, convert: true);
    }

    async void ImportFileClicked(object? sender, RoutedEventArgs e)
    {
        string? path = null;
        await RunAsync(async () => path = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.Text("Choose a loot filter"),
            FileTypeFilter = [new FilePickerFileType(L.Text("Loot filters")) { Patterns = ["*.filter"] }, new FilePickerFileType(L.Text("All files")) { Patterns = ["*"] }],
        })).FirstOrDefault()?.TryGetLocalPath());
        if (path is not null) await ImportAsync(path, convert: false);
    }

    async Task ImportAsync(string path, bool convert)
    {
        EditorResult? result = null;
        await OpenAsync(async stop => result = await _editor.ImportAsync(path, convert, stop), L.Text("Importing loot filter…"));
        if (result is null) { ImportResult.Text = Status.Text; return; }
        if (result.File is not null) { ImportResult.Text = FilterEditorTexts.Written(result); Say("", false); return; }
        ShowPage("");
        ShowRules();
        Say(L.Text("Opened with {0} changed rules.", result.Changes), false);
    }

    // ---- Language --------------------------------------------------------------------------------------------------

    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(L.Language)) return;
        Dispatcher.UIThread.Post(() =>
        {
            string typed = AddBox.Text ?? "";
            int suggested = Suggestions.SelectedIndex;
            var chosen = Chosen.ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? section = (SectionList.SelectedItem as EditorSection)?.Title;
            ShowTexts();
            ShowFilter(section, _rule?.Id);
            if (ItemList.ItemsSource is IEnumerable<ItemChoice> items)
                foreach (var c in items) if (chosen.Contains(c.Original)) ItemList.SelectedItems?.Add(c);
            AddBox.Text = typed;
            Suggestions.ItemsSource = _suggested.Select(n => new ItemChoice(n, L.Text(n))).ToList();
            Suggestions.SelectedIndex = Math.Clamp(suggested, -1, Suggestions.ItemCount - 1);
        });
    }

    void ShowTexts()
    {
        _filling = true;
        foreach (var choice in Strictness.Children.OfType<RadioButton>())
        {
            var s = FilterSources.Strictness.First(x => x.Id == (string)choice.Tag!);
            choice.Content = L.Text(s.Name);
            ToolTip.SetTip(choice, L.Text(s.About));
        }
        foreach (var preset in Presets.Children.OfType<Button>()) preset.Content = L.Text(FilterEditorTexts.Presets.First(p => p.Id == (string)preset.Tag!).Name);
        IconColorBox.ItemsSource = BeamBox.ItemsSource = FilterEditorTexts.Colors();
        IconShapeBox.ItemsSource = FilterEditorTexts.Shapes();
        IconSizeBox.ItemsSource = FilterEditorTexts.Sizes();
        _filling = false;
    }
}

/// <summary>A filter's colour as a brush; each is made once. Null is nothing, a name is a beam's or icon's colour.</summary>
sealed class FilterBrush : IValueConverter
{
    static readonly Dictionary<FilterColor, IBrush> Made = [];

    public static IBrush Of(FilterColor c)
    {
        if (Made.TryGetValue(c, out var brush)) return brush;
        if (Made.Count > 4000) Made.Clear();
        return Made[c] = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(c.A, c.R, c.G, c.B));
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch { FilterColor c => Of(c), string name => Of(FilterLook.Named(name)), _ => Brushes.Transparent };
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A minimap icon's shape.</summary>
sealed class ShapeGeometry : IValueConverter
{
    static readonly Dictionary<string, Geometry> Made = FilterLook.Shapes.ToDictionary(s => s.Key, s => (Geometry)StreamGeometry.Parse(s.Value));
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string shape ? Made.GetValueOrDefault(shape, Made["Circle"]) : null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A beam: its colour rising into nothing, fainter when it does not stay.</summary>
sealed class BeamBrush : IValueConverter
{
    static readonly Dictionary<(string, bool), IBrush> Made = [];

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FilterLook { Beam: { } beam } look) return Brushes.Transparent;
        if (Made.TryGetValue((beam, look.BeamTemporary), out var brush)) return brush;
        var c = FilterLook.Named(beam);
        return Made[(beam, look.BeamTemporary)] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 0), new GradientStop(Color.FromArgb((byte)(look.BeamTemporary ? 110 : 255), c.R, c.G, c.B), 1) },
        }.ToImmutable();
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
