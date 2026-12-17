using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using MaterialDesignThemes.Wpf;

namespace Waypoint;

/// <summary>A unique on the left.</summary>
sealed record UniqueRow(CraftUnique Unique, PackIconKind Icon, string Name, string Detail);

/// <summary>A corruption implicit that can be added to the selected unique.</summary>
sealed record CorruptionRow(CraftMod Mod, string Text, string Detail, double Opacity);

/// <summary>A saved unique on the left.</summary>
sealed record UniqueSavedRow(CraftedItem Item, PackIconKind Icon, string Name, string Detail, Brush Brush);

/// <summary>
/// The unique crafter (Tools section): any unique LocalExile knows, either with a chosen Vaal Orb corruption implicit or
/// with the surviving result of a Volatile Vaal Orb (its explicit scalable stats in the 0.78-1.22x range). Save keeps it
/// in Waypoint's saved-uniques file; Give item hands it to the Waypoint Tools mod in the running Gateway.
/// </summary>
public partial class UniqueCrafterWindow : FormWindow
{
    readonly Shared _shared;
    CrafterCatalog? _catalog;
    CrafterLanguage? _display;
    CraftUnique? _unique;
    CraftedItem _item = new();
    List<CraftedItem> _saved = CraftedItems.Load(CraftedItems.UniqueFile);
    string _mode = "none";
    string? _corruptionId;
    bool _updating;
    readonly Dictionary<string, ToggleButton> _modeButtons = [];

    static readonly (string Mode, string Label)[] Modes = [("none", "None"), ("vaal", "Vaal corruption"), ("volatile", "Volatile Vaal Orb")];

    internal UniqueCrafterWindow(Shared shared)
    {
        _shared = shared;
        Standalone = true;
        _updating = true;
        InitializeComponent();
        _updating = false;
        foreach (var (mode, _) in Modes)
        {
            var chip = new ToggleButton { Style = (Style)FindResource("Crafter.Chip"), Tag = mode };
            chip.Click += ModeClicked;
            _modeButtons[mode] = chip;
            ModeButtons.Children.Add(chip);
        }
        ShowLanguage();
        ShowSaved();
        MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);
        KeyDown += WindowKeyDown;
        Loaded += (_, _) => KeepOnScreen();
        Loaded += async (_, _) => await LoadCatalog();
        L.Current.PropertyChanged += LanguageChanged;
        Theme.Changed += ThemeChanged;
        Closed += (_, _) =>
        {
            L.Current.PropertyChanged -= LanguageChanged;
            Theme.Changed -= ThemeChanged;
        };
    }

    void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        ShowLanguage();
        if (_catalog is not null) LoadDisplayLanguage();
        ShowUniques();
        ShowCorruption();
        ShowItem();
        ShowSaved();
    });

    void ThemeChanged() => Dispatcher.BeginInvoke(() => { ShowItem(); ShowSaved(); });

    void ShowLanguage()
    {
        foreach (var (mode, label) in Modes) _modeButtons[mode].Content = L.Text(label);
    }

    CraftBase? UniqueBase => _catalog?.Bases.FirstOrDefault(b => b.Id == _unique?.Base);

    // --- Loading ---

    async Task LoadCatalog()
    {
        Loading.Visibility = Visibility.Visible;
        Loading.Text = L.Text("Reading the item data from the Gateway …");
        Status(L.Text("Reading the item data from the Gateway …"));
        try
        {
            _catalog = await CrafterCatalog.LoadAsync();
            LoadDisplayLanguage();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException
            or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or KeyNotFoundException)
        {
            Loading.Text = L.Text("The item data could not be read: {0}", e.Message);
            Status(Loading.Text, error: true);
            return;
        }
        Loading.Visibility = Visibility.Collapsed;
        ShowUniques();
        ShowCorruption();
        ShowItem();
        ShowSaved();
        if (_catalog.Uniques.Count == 0)
            Status(L.Text("This Gateway does not list unique items yet: update LocalExile and build the Gateway again."), error: true);
        else
            Status(L.Text("{0} uniques. Choose one, pick a corruption implicit or a Volatile Vaal Orb result, then save it or give it to the character in game.", _catalog.Uniques.Count));
        if (_saved.Count > 0) SavedPage.IsChecked = true;
    }

    void LoadDisplayLanguage() => _display = CrafterLanguage.Load(_catalog!);

    // --- Pages ---

    void PageChanged(object sender, RoutedEventArgs e)
    {
        if (UniquesView is null) return;
        UniquesView.Visibility = UniquesPage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CorruptionView.Visibility = CorruptionPage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SavedView.Visibility = SavedPage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (CorruptionPage.IsChecked == true) ShowCorruption();
    }

    static bool Matches(string source, string query) => source.Contains(query, StringComparison.OrdinalIgnoreCase);

    // --- Uniques ---

    void UniqueSearchChanged(object sender, TextChangedEventArgs e) => ShowUniques();

    void ShowUniques()
    {
        if (_catalog is null) return;
        string search = UniqueSearch.Text.Trim();
        var rows = _catalog.Uniques
            .Where(u => search.Length == 0 || Matches(u.Name, search) || Matches(u.Base, search) || Matches(u.Class, search))
            .OrderBy(u => u.Name, StringComparer.Create(L.Current.Culture, true))
            .ThenBy(u => u.Base, StringComparer.Ordinal)
            .Select(u => new UniqueRow(u, IconOf(u.Class), u.Name, $"{ClassName(u.Class)} · {BaseNameOf(u.Base)}"))
            .ToList();
        _updating = true;
        UniqueList.ItemsSource = rows;
        UniqueList.SelectedItem = _unique is null ? null : rows.FirstOrDefault(r => r.Unique.Name == _unique.Name && r.Unique.Base == _unique.Base);
        _updating = false;
    }

    string ClassName(string itemClass) => _display?.ClassName(itemClass) ?? itemClass;
    string BaseNameOf(string baseId) => _catalog?.Bases.FirstOrDefault(b => b.Id == baseId) is { } b ? _display?.BaseName(b) ?? b.Name : baseId;

    void UniqueChosen(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || UniqueList.SelectedItem is not UniqueRow row) return;
        if (_unique is { } current && current.Name == row.Unique.Name && current.Base == row.Unique.Base) return;
        OpenUnique(row.Unique, null);
    }

    void OpenUnique(CraftUnique unique, CraftedItem? saved)
    {
        _unique = unique;
        if (saved is null)
        {
            _mode = "none";
            _corruptionId = null;
            _item = new CraftedItem
            {
                Unique = unique.Name,
                UniqueMode = _mode,
                Base = unique.Base,
                Rarity = "unique",
                ItemLevel = unique.ItemLevel,
                Quality = 0,
                States = [.. unique.States],
                Mods = _catalog is not null
                    ? UniqueCrafting.RollModifiers(unique, _catalog.Mods, Random.Shared)
                    : [.. unique.Mods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] })],
            };
        }
        else
        {
            _item = saved.Copy();
            _mode = _item.UniqueMode is "vaal" or "volatile" ? _item.UniqueMode : "none";
            if (_mode == "volatile" && !unique.Volatile) _mode = "none";
            _item.UniqueMode = _mode;
            _corruptionId = _mode == "vaal" ? FindChosenCorruption(unique, _item) : null;
        }
        ShowUniques();
        ShowCorruption();
        ShowItem();
    }

    static string? FindChosenCorruption(CraftUnique unique, CraftedItem item) =>
        item.Mods.Count > unique.Mods.Count && item.Mods[unique.Mods.Count] is { Section: "implicit" } mod && mod.Id.Length > 0
            ? mod.Id : null;

    // --- Corruption implicits ---

    void CorruptionSearchChanged(object sender, TextChangedEventArgs e) => ShowCorruption();

    IReadOnlyList<(CraftMod Mod, string Text, string Detail)> CorruptionMods()
    {
        if (_catalog is null || _unique is null || UniqueBase is not { } b) return [];
        var rows = new List<(CraftMod, string, string)>();
        foreach (var mod in _catalog.Pool(b, "corrupted"))
        {
            var lines = _display!.Lines(mod);
            string text = lines.Count > 0 ? string.Join("\n", lines) : $"{mod.Id} ({string.Join(", ", mod.Stats.Select(s => s.Id))})";
            string detail = string.Join(" · ", new[] { _display.ModName(mod), L.Text("item level {0}", mod.Level), mod.Id }.Where(s => s.Length > 0));
            rows.Add((mod, text, detail));
        }
        return rows;
    }

    void ShowCorruption()
    {
        if (CorruptionList is null || _catalog is null) return;
        if (_unique is null)
        {
            CorruptionList.ItemsSource = null;
            CorruptionHint.Text = L.Text("Choose a unique first: its base decides which corruption implicits are possible.");
            return;
        }
        string search = CorruptionSearch.Text.Trim();
        var rows = CorruptionMods()
            .Where(r => search.Length == 0 || Matches(r.Text, search) || Matches(r.Mod.Id, search) || Matches(r.Detail, search)
                || r.Mod.Tags.Any(t => Matches(t, search)))
            .Select(r => new CorruptionRow(r.Mod, r.Text, r.Detail, r.Mod.Level <= _item.ItemLevel ? 1 : .5))
            .ToList();
        CorruptionList.ItemsSource = rows;
        CorruptionHint.Text = _mode != "vaal"
            ? L.Text("Choose Vaal corruption above before picking a corruption implicit. Volatile Vaal Orb does not use a chosen corruption implicit.")
            : rows.Count == 0 ? L.Text("Nothing matches.") : L.Text("{0} corruption implicits shown. Choose one with +, double-click or Enter; choosing another replaces it.", rows.Count);
    }

    void AddCorruptionClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is CorruptionRow row) AddCorruption(row);
    }

    void CorruptionListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CorruptionList.SelectedItem is CorruptionRow row && e.OriginalSource is not Button) AddCorruption(row);
    }

    void CorruptionListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CorruptionList.SelectedItem is CorruptionRow row) { AddCorruption(row); e.Handled = true; }
    }

    void AddCorruption(CorruptionRow row)
    {
        if (_unique is null) return;
        if (_mode != "vaal") SetMode("vaal");
        if (_mode != "vaal") return;
        RemoveChosenCorruption();
        var mod = row.Mod;
        var values = mod.Stats.Select(s => Math.Max(s.Min, s.Max)).ToList();
        _item.Mods.Add(new CraftedMod { Id = mod.Id, Section = "implicit", Values = values });
        _corruptionId = mod.Id;
        ShowItem();
        Status(L.Text("Added corruption implicit {0}", row.Text.Replace('\n', ' ')));
    }

    void RemoveChosenCorruption()
    {
        if (_unique is not null && _item.Mods.Count > _unique.Mods.Count
            && _item.Mods[_unique.Mods.Count].Section == "implicit")
            _item.Mods.RemoveAt(_unique.Mods.Count);
        _corruptionId = null;
    }

    // --- Mode ---

    void ModeClicked(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        SetMode((string)((ToggleButton)sender).Tag);
    }

    void SetMode(string mode)
    {
        if (_unique is null || _catalog is null) { RefreshModeButtons(); return; }
        if (mode == "volatile" && !_unique.Volatile)
        {
            Status(L.Text("A Volatile Vaal Orb cannot be used on this unique."), error: true);
            RefreshModeButtons();
            return;
        }
        string previous = _mode;
        if (mode != "vaal") RemoveChosenCorruption();
        if (mode == "volatile")
        {
            EnsureCorrupted();
            _item.Mods = UniqueCrafting.RollVolatile(_unique, _catalog.Mods, Random.Shared, _item.Mods);
            _mode = "volatile";
        }
        else
        {
            if (previous == "volatile") ClampExplicitToNative();
            if (mode == "vaal")
            {
                EnsureCorrupted();
                _mode = "vaal";
            }
            else
            {
                _mode = "none";
                if (!IsInherent("corrupted")) _item.States.Remove("corrupted");
            }
        }
        _item.UniqueMode = _mode;
        ShowItem();
        ShowCorruption();
    }

    void RefreshModeButtons()
    {
        _updating = true;
        foreach (var (mode, chip) in _modeButtons)
        {
            chip.IsChecked = mode == _mode;
            chip.IsEnabled = mode != "volatile" || _unique?.Volatile == true;
        }
        _updating = false;
    }

    bool IsInherent(string state) => _unique?.States.Contains(state) == true;

    void EnsureCorrupted()
    {
        if (!_item.States.Contains("corrupted")) _item.States.Add("corrupted");
    }

    void ClampExplicitToNative()
    {
        if (_catalog is null) return;
        for (int index = 0; index < _item.Mods.Count; index++)
        {
            var m = _item.Mods[index];
            if (m.Section != "explicit" || _catalog.Mods.GetValueOrDefault(m.Id) is not { } mod) continue;
            var uniqueMod = UniqueModOf(m, index);
            for (int i = 0; i < mod.Stats.Count && i < m.Values.Count; i++)
            {
                var (min, max) = NativeRange(uniqueMod, mod, i);
                m.Values[i] = Math.Clamp(m.Values[i], min, max);
            }
        }
    }

    UniqueMod? UniqueModOf(CraftedMod m, int slot) => _unique is null ? null : UniqueCrafting.ActiveMod(_unique, m, slot);

    static (int Min, int Max) NativeRange(UniqueMod? uniqueMod, CraftMod mod, int index)
    {
        if (uniqueMod is not null && index < uniqueMod.Ranges.Count)
        {
            var (a, b) = uniqueMod.Ranges[index];
            return (Math.Min(a, b), Math.Max(a, b));
        }
        var stat = mod.Stats[index];
        return (Math.Min(stat.Min, stat.Max), Math.Max(stat.Min, stat.Max));
    }

    // --- Editing ---

    void LevelChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating) return;
        _item.ItemLevel = (int)LevelSlider.Value;
        LevelBox.Text = _item.ItemLevel.ToString();
        ShowPreview();
        ShowCorruption();
    }

    void QualityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating) return;
        _item.Quality = (int)QualitySlider.Value;
        QualityBox.Text = _item.Quality.ToString();
        ShowPreview();
    }

    void QualityTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        _item.QualityType = QualityTypeBox.SelectedItem is QualityTypeRow row ? row.Id : null;
        if (_item.QualityType is not null && _item.Quality == 0) _item.Quality = 20;
        else if (_item.QualityType is null && UniqueBase is { Quality: false }) _item.Quality = 0;
        ShowItem();
    }

    void LevelTyped(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(LevelBox.Text, out int level)) LevelSlider.Value = Math.Clamp(level, 1, 100);
        LevelBox.Text = ((int)LevelSlider.Value).ToString();
    }

    void QualityTyped(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(QualityBox.Text, out int quality)) QualitySlider.Value = Math.Clamp(quality, 0, (int)QualitySlider.Maximum);
        QualityBox.Text = ((int)QualitySlider.Value).ToString();
    }

    void NumberKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == LevelBox) LevelTyped(sender, e); else QualityTyped(sender, e);
        e.Handled = true;
    }

    void LabelChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updating) _item.Label = LabelBox.Text;
    }

    // --- The item ---

    void ShowItem()
    {
        _updating = true;
        try
        {
            bool has = _unique is not null && _catalog is not null;
            Editor.IsEnabled = has;
            SaveButton.IsEnabled = GiveButton.IsEnabled = CopyButton.IsEnabled = has;
            if (!has || _unique is null)
            {
                UniqueTitle.Text = L.Text("Choose a unique on the left");
                UniqueSummary.Text = "";
                UniqueIcon.Kind = PackIconKind.DiamondStone;
            }
            else
            {
                UniqueTitle.Text = _item.Foulborn ? L.Text("Foulborn {0}", _unique.Name) : _unique.Name;
                UniqueSummary.Text = $"{ClassName(_unique.Class)} · {BaseNameOf(_unique.Base)}";
                UniqueIcon.Kind = IconOf(_unique.Class);
            }
            foreach (var (mode, chip) in _modeButtons)
            {
                chip.IsChecked = mode == _mode;
                chip.IsEnabled = has && (mode != "volatile" || _unique?.Volatile == true);
            }
            VolatilePanel.Visibility = _mode == "volatile" ? Visibility.Visible : Visibility.Collapsed;
            RerollButton.Visibility = has && _unique is not null && UniqueCrafting.HasRolls(_unique) ? Visibility.Visible : Visibility.Collapsed;
            bool foulbornAvailable = has && _unique is not null && UniqueCrafting.HasFoulborn(_unique);
            FoulbornCheck.IsEnabled = foulbornAvailable;
            FoulbornCheck.IsChecked = has && _item.Foulborn;
            FoulbornHint.Text = !has ? ""
                : !foulbornAvailable ? L.Text("This unique has no Foulborn version.")
                : _item.Foulborn ? L.Text("Choose up to two explicit modifiers to replace with Foulborn versions. Give requires at least one replacement.")
                : L.Text("Mark the unique Foulborn, then choose up to two explicit modifiers to replace.");
            LevelSlider.Value = _item.ItemLevel;
            LevelBox.Text = _item.ItemLevel.ToString();
            IReadOnlyList<CraftQuality> qualityTypes = _catalog?.QualitiesOf(UniqueBase) ?? [];
            QualityPanel.Visibility = UniqueBase is null || UniqueBase.Quality || qualityTypes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var typeRows = CrafterCatalog.QualityTypeRows(UniqueBase, qualityTypes);
            // Kept when it is the same list: this also runs while a type is being picked from it.
            if (!QualityTypeBox.Items.OfType<QualityTypeRow>().SequenceEqual(typeRows)) QualityTypeBox.ItemsSource = typeRows;
            QualityTypeBox.SelectedItem = QualityTypeBox.Items.OfType<QualityTypeRow>().FirstOrDefault(r => r.Id == _item.QualityType);
            QualityTypeBox.Visibility = qualityTypes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            QualitySlider.Maximum = Math.Max(30, _unique?.MaxQuality ?? 0);
            QualitySlider.Value = _item.Quality;
            QualityBox.Text = _item.Quality.ToString();
            QualitySlider.IsEnabled = QualityBox.IsEnabled = !(UniqueBase is { Quality: false } && qualityTypes.Count > 0 && _item.QualityType is null);
            LabelBox.Text = _item.Label;
            ShowModRows();
        }
        finally { _updating = false; }
        ShowPreview();
    }

    void ShowModRows()
    {
        ModRows.Children.Clear();
        if (_catalog is null || _display is null || _unique is null)
        {
            NoMods.Visibility = Visibility.Visible;
            NoMods.Text = L.Text("Choose a unique on the left.");
            ModHint.Text = "";
            return;
        }
        int shown = 0;
        for (int index = 0; index < _item.Mods.Count; index++)
        {
            var m = _item.Mods[index];
            if (m.Section == "hidden" || _catalog.Mods.GetValueOrDefault(m.Id) is not { } mod) continue;
            ModRows.Children.Add(ModCard(m, mod, index));
            shown++;
        }
        NoMods.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoMods.Text = L.Text("No visible modifiers. Choose a unique on the left.");
        ModHint.Text = _mode switch
        {
            "volatile" => L.Text("Volatile Vaal Orb: explicit scalable stats use the 0.78-1.22x range; hidden modifiers are kept."),
            "vaal" => L.Text("Vaal corruption: pick one corruption implicit from the Corruption implicits page; hidden modifiers are kept."),
            _ => L.Text("Hidden modifiers are kept when the unique is given."),
        };
    }

    string KindOf(CraftMod mod, CraftedMod m, int slot) => IsFoulborn(m, slot) ? L.Text("Foulborn")
        : m.Section == "enchant" ? L.Text("Enchantment") : mod.Generation == 5
        ? L.Text("Corruption") : m.Section == "implicit" ? L.Text("Implicit") : L.Text("Modifier");

    bool IsFoulborn(CraftedMod m, int slot) =>
        _unique is not null && _item.Foulborn && slot < _unique.Mods.Count
        && _unique.Mods[slot].Section == m.Section && _unique.Mods[slot].Foulborn?.Any(o => o.Id == m.Id) == true;

    void RerollModifiers(object sender, RoutedEventArgs e)
    {
        if (_unique is null || _catalog is null || !UniqueCrafting.HasRolls(_unique)) return;
        _item.Mods = UniqueCrafting.RollModifiers(_unique, _catalog.Mods, Random.Shared, _item.Mods);
        if (_mode == "volatile")
        {
            EnsureCorrupted();
            _item.Mods = UniqueCrafting.RollVolatile(_unique, _catalog.Mods, Random.Shared, _item.Mods);
        }
        ShowItem();
        Status(L.Text("Rerolled the random modifiers."));
    }

    void FoulbornChanged(object sender, RoutedEventArgs e)
    {
        if (_updating || _unique is null) return;
        if (FoulbornCheck.IsChecked == true) _item.Foulborn = true;
        else
        {
            RestoreFoulbornOriginals();
            _item.Foulborn = false;
        }
        ShowItem();
    }

    void RestoreFoulbornOriginals()
    {
        if (_unique is null) return;
        for (int i = 0; i < _unique.Mods.Count && i < _item.Mods.Count; i++)
        {
            var original = _unique.Mods[i];
            if (original.Section == "explicit" && original.Foulborn?.Any(o => o.Id == _item.Mods[i].Id) == true)
                _item.Mods[i] = new CraftedMod { Id = original.Id, Section = original.Section, Values = [.. original.Values] };
        }
    }

    FrameworkElement ModCard(CraftedMod m, CraftMod mod, int slotIndex)
    {
        var card = new Border
        {
            Background = Theme.Brush("Shell.RowAlt"),
            BorderBrush = Theme.Brush("Shell.Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 6, 8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        var body = new DockPanel();
        card.Child = body;
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(head, Dock.Top);
        body.Children.Add(head);
        if (_unique is not null && slotIndex >= _unique.Mods.Count && m.Section == "implicit" && m.Id == _corruptionId)
        {
            var remove = IconButton(PackIconKind.Close, L.Text("Remove"), () => { RemoveChosenCorruption(); ShowItem(); });
            DockPanel.SetDock(remove, Dock.Right);
            head.Children.Add(remove);
        }
        var kind = new Border { Style = (Style)FindResource("Crafter.Tag"), Child = new TextBlock { Text = KindOf(mod, m, slotIndex), FontSize = 11, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap } };
        DockPanel.SetDock(kind, Dock.Left);
        head.Children.Add(kind);
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        void ShowText() => text.Text = ModLine(m, mod);
        ShowText();
        head.Children.Add(text);

        var sliders = new StackPanel();
        body.Children.Add(sliders);
        var uniqueMod = UniqueModOf(m, slotIndex);
        if (_unique is not null && slotIndex < _unique.Mods.Count
            && _unique.Mods[slotIndex].Roll is int rollIndex
            && _unique.Rolls is { } rolls && rollIndex >= 0 && rollIndex < rolls.Count
            && !IsFoulborn(m, slotIndex))
        {
            var pool = rolls[rollIndex];
            string OptionText(UniqueRollOption option)
            {
                if (!string.IsNullOrWhiteSpace(option.Label)) return option.Label!;
                if (_catalog?.Mods.GetValueOrDefault(option.Id) is { } optionMod)
                {
                    var lines = _display!.Lines(optionMod, option.Values);
                    if (lines.Count > 0) return string.Join(" ", lines);
                }
                return option.Id;
            }
            void Choose(UniqueRollOption option)
            {
                if (_unique is null || _catalog is null || slotIndex >= _item.Mods.Count) return;
                var replacement = new CraftedMod { Id = option.Id, Section = _item.Mods[slotIndex].Section, Values = [.. option.Values] };
                if (_mode == "volatile")
                    replacement = UniqueCrafting.RollVolatileMod(_unique, _catalog.Mods, Random.Shared, replacement, slotIndex);
                _item.Mods[slotIndex] = replacement;
                ShowItem();
            }
            var current = UniqueCrafting.OptionForSlot(_unique, _item.Mods, slotIndex);
            var all = UniqueCrafting.OptionsForSlot(_unique, _item.Mods, slotIndex, _catalog!.Mods)
                .Select(o => (Option: o, Text: OptionText(o))).ToList();
            var shown = all;
            bool filling = false;
            var picker = new ComboBox
            {
                Margin = new Thickness(0, 0, 6, 4),
                ToolTip = L.Text("Choose this modifier"),
            };
            void Fill(string query)
            {
                filling = true;
                try
                {
                    shown = all.Where(c => UniqueCrafting.MatchesChoice(c.Text, c.Option.Id, query)).ToList();
                    picker.ItemsSource = shown.Select(c => c.Text).ToList();
                    picker.SelectedIndex = current is null ? -1 : shown.FindIndex(c => ReferenceEquals(c.Option, current));
                }
                finally { filling = false; }
            }
            Fill("");
            picker.SelectionChanged += (_, _) =>
            {
                if (_updating || filling || picker.SelectedIndex < 0) return;
                Choose(shown[picker.SelectedIndex].Option);
            };
            if (pool.Options.Count > 20)
            {
                var search = new TextBox { Margin = new Thickness(0, 0, 6, 4) };
                HintAssist.SetHint(search, L.Text("Search modifiers"));
                search.TextChanged += (_, _) => Fill(search.Text);
                search.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key != Key.Enter) return;
                    picker.IsDropDownOpen = true;
                    e.Handled = true;
                };
                sliders.Children.Add(search);
            }
            sliders.Children.Add(picker);
        }
        if (_unique is not null && _item.Foulborn && slotIndex < _unique.Mods.Count
            && _unique.Mods[slotIndex] is { Section: "explicit" } original && original.Foulborn is { Count: > 0 } foulbornOptions)
        {
            var labels = new List<string> { L.Text("Original") };
            foreach (var option in foulbornOptions)
            {
                if (_catalog?.Mods.GetValueOrDefault(option.Id) is { } optionMod)
                {
                    var lines = _display!.Lines(optionMod, option.Values);
                    labels.Add(lines.Count > 0 ? string.Join(" ", lines) : option.Id);
                }
                else labels.Add(option.Id);
            }
            int selected = 0;
            for (int i = 0; i < foulbornOptions.Count; i++)
                if (foulbornOptions[i].Id == m.Id) { selected = i + 1; break; }
            var picker = new ComboBox
            {
                ItemsSource = labels,
                SelectedIndex = selected,
                Margin = new Thickness(0, 0, 6, 4),
                ToolTip = L.Text("Replace this modifier with a Foulborn version"),
                IsEnabled = selected > 0 || UniqueCrafting.FoulbornCount(_unique, _item.Mods) < UniqueCrafting.MaxFoulborn,
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (_updating || picker.SelectedIndex < 0) return;
                int chosen = picker.SelectedIndex;
                if (chosen == 0)
                {
                    if (_item.Mods[slotIndex].Id == original.Id) return;
                    _item.Mods[slotIndex] = new CraftedMod { Id = original.Id, Section = original.Section, Values = [.. original.Values] };
                }
                else
                {
                    var option = foulbornOptions[chosen - 1];
                    if (_item.Mods[slotIndex].Id == option.Id) return;
                    _item.Mods[slotIndex] = new CraftedMod { Id = option.Id, Section = original.Section, Values = [.. option.Values] };
                }
                ShowItem();
            };
            sliders.Children.Add(picker);
        }
        for (int i = 0; i < mod.Stats.Count; i++)
        {
            var stat = mod.Stats[i];
            int index = i;
            while (m.Values.Count <= index) m.Values.Add(Math.Max(stat.Min, stat.Max));
            var native = NativeRange(uniqueMod, mod, index);
            var (min, max) = _mode == "volatile" && m.Section == "explicit"
                ? UniqueCrafting.VolatileRange(mod, stat, native)
                : native;
            var row = new DockPanel { Margin = new Thickness(0, 2, 6, 0) };
            var label = new TextBlock { Text = _display!.StatLabel(stat), Width = 190, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = stat.Id };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Shell.TextSecondary");
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            var box = new TextBox { Width = 64, Margin = new Thickness(10, 0, 0, 0), TextAlignment = TextAlignment.Center, Text = m.Values[index].ToString(), ToolTip = L.Text("{0} to {1}; any whole number is accepted", min, max) };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            if (min == max)
            {
                row.Children.Add(new TextBlock { Text = L.Text("fixed"), FontSize = 11, Margin = new Thickness(8, 0, 0, 0), Foreground = Theme.Brush("Shell.TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            }
            else
            {
                var slider = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(m.Values[index], min, max), IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
                slider.ValueChanged += (_, _) =>
                {
                    if (_updating) return;
                    m.Values[index] = (int)slider.Value;
                    box.Text = m.Values[index].ToString();
                    ShowText();
                    ShowPreview();
                };
                box.Tag = slider;
                row.Children.Add(slider);
            }
            void Typed()
            {
                if (!int.TryParse(box.Text, out int value)) { box.Text = m.Values[index].ToString(); return; }
                m.Values[index] = value;
                if (box.Tag is Slider s) { _updating = true; s.Value = Math.Clamp(value, min, max); _updating = false; }
                ShowText();
                ShowPreview();
            }
            box.LostFocus += (_, _) => Typed();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Typed(); e.Handled = true; } };
            sliders.Children.Add(row);
        }
        return card;
    }

    Button IconButton(PackIconKind icon, string tip, Action click)
    {
        var button = new Button { Style = (Style)FindResource("Shell.IconButton"), Width = 26, Height = 26, ToolTip = tip, Content = new PackIcon { Kind = icon, Width = 16, Height = 16 } };
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    string ModLine(CraftedMod m, CraftMod mod)
    {
        var lines = _display!.Lines(UniqueBase, m, mod);
        return lines.Count > 0 ? string.Join("\n", lines) : $"{mod.Id}: {string.Join(", ", m.Values)}";
    }

    // --- The preview ---

    static Brush GameColour(string what)
    {
        var background = Theme.Brush("Shell.Background") is SolidColorBrush b ? b.Color : Colors.White;
        Color color = what switch
        {
            "magic" or "mod" => Color.FromRgb(0x88, 0x88, 0xFF),
            "rare" => Color.FromRgb(0xFF, 0xFF, 0x77),
            "unique" => Color.FromRgb(0xAF, 0x60, 0x25),
            "crafted" => Color.FromRgb(0xB4, 0xB4, 0xFF),
            "corrupted" => Color.FromRgb(0xD2, 0x00, 0x00),
            _ => ((SolidColorBrush)Theme.Brush("Shell.Text")).Color,
        };
        var brush = new SolidColorBrush(ThemePalette.Ensure(color, [background], 4.5));
        brush.Freeze();
        return brush;
    }

    static Brush Tint(Brush brush, byte alpha)
    {
        var tint = new SolidColorBrush(((SolidColorBrush)brush).Color) { Opacity = alpha / 255d };
        tint.Freeze();
        return tint;
    }

    void ShowPreview()
    {
        PreviewTitle.Children.Clear();
        PreviewBody.Children.Clear();
        if (_unique is null || _catalog is null || _display is null)
        {
            PreviewHeader.Background = Brushes.Transparent;
            PreviewCard.BorderBrush = Theme.Brush("Shell.Border");
            PreviewBody.Children.Add(new TextBlock { Text = L.Text("The unique shows here as you make it."), Foreground = Theme.Brush("Shell.TextSecondary"), TextWrapping = TextWrapping.Wrap });
            return;
        }
        var rarity = GameColour("unique");
        PreviewCard.BorderBrush = Tint(rarity, 160);
        PreviewHeader.Background = Tint(rarity, 40);
        TextBlock Title(string text) => new() { Text = text, Foreground = rarity, FontSize = 16, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        PreviewTitle.Children.Add(Title(_item.Foulborn ? L.Text("Foulborn {0}", _unique.Name) : _unique.Name));
        PreviewTitle.Children.Add(Title(BaseNameOf(_unique.Base)));

        void Line(string text, Brush? brush = null, bool center = true, double size = 13) => PreviewBody.Children.Add(new TextBlock
        {
            Text = text, Foreground = brush ?? Theme.Brush("Shell.TextSecondary"), FontSize = size, TextWrapping = TextWrapping.Wrap,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left, Margin = new Thickness(0, 1, 0, 1),
        });
        void Separator()
        {
            if (PreviewBody.Children.Count == 0 || PreviewBody.Children[^1] is Rectangle) return;
            PreviewBody.Children.Add(new Rectangle { Height = 1, Margin = new Thickness(24, 6, 24, 6), Fill = Tint(rarity, 120) });
        }

        // The quality type the item has, which raises its mods in the preview (the editor rows keep the item's own values).
        var raisedBy = _catalog.QualitiesOf(UniqueBase).FirstOrDefault(q => q.Id == _item.QualityType);
        Line(ClassName(_unique.Class));
        if (_item.Quality > 0) Line(raisedBy is null ? L.Text("Quality: +{0}%", _item.Quality) : L.Text("{0}: +{1}%", raisedBy.Name, _item.Quality), Theme.Brush("Shell.Text"));
        Separator();
        Line(L.Text("Item Level: {0}", _item.ItemLevel), Theme.Brush("Shell.Text"));
        if (UniqueBase is { } b)
        {
            string[] names = [L.Text("Str"), L.Text("Dex"), L.Text("Int")];
            var requirements = b.Requirements.Select((r, i) => r > 0 ? $"{names[i]} {r}" : null).OfType<string>().ToList();
            if (requirements.Count > 0) Line(L.Text("Requires {0}", string.Join(", ", requirements)));
        }

        var enchants = _item.Mods.Where(m => m.Section == "enchant").ToList();
        var implicits = _item.Mods.Where(m => m.Section is not ("explicit" or "enchant" or "hidden")).ToList();
        var explicits = _item.Mods.Where(m => m.Section == "explicit").ToList();
        void Mods(IEnumerable<CraftedMod> list)
        {
            foreach (var m in list)
                if (_catalog.Mods.GetValueOrDefault(m.Id) is { } mod)
                    foreach (string line in ModLine(CrafterCatalog.Raised(m, mod, raisedBy, _item.Quality), mod).Split('\n'))
                        Line(line, GameColour(mod.Generation == 5 ? "corrupted" : "mod"));
        }
        if (enchants.Count > 0) { Separator(); Mods(enchants); }
        if (implicits.Count > 0) { Separator(); Mods(implicits); }
        if (explicits.Count > 0) { Separator(); Mods(explicits); }

        var marks = new List<(string, Brush)>();
        foreach (string state in _item.States)
        {
            if (state == "corrupted") continue;
            marks.Add((state switch
            {
                "mirrored" => L.Text("Mirrored"),
                "split" => L.Text("Split"),
                "synthesised" => L.Text("Synthesised Item"),
                "shaper" => L.Text("Shaper Item"),
                "elder" => L.Text("Elder Item"),
                "crusader" => L.Text("Crusader Item"),
                "redeemer" => L.Text("Redeemer Item"),
                "hunter" => L.Text("Hunter Item"),
                "warlord" => L.Text("Warlord Item"),
                _ => StateName(state),
            }, Theme.Brush("Shell.Text")));
        }
        if (_item.States.Contains("corrupted")) marks.Add((L.Text("Corrupted"), GameColour("corrupted")));
        if (marks.Count > 0)
        {
            Separator();
            foreach (var (text, brush) in marks) Line(text, brush);
        }
    }

    static string StateName(string state) => state switch
    {
        "corrupted" => L.Text("Corrupted"),
        "mirrored" => L.Text("Mirrored"),
        "split" => L.Text("Split"),
        "synthesised" => L.Text("Synthesised"),
        "shaper" => L.Text("Shaper"),
        "elder" => L.Text("Elder"),
        "crusader" => L.Text("Crusader"),
        "redeemer" => L.Text("Redeemer"),
        "hunter" => L.Text("Hunter"),
        "warlord" => L.Text("Warlord"),
        _ => state,
    };

    static PackIconKind IconOf(string itemClass) => itemClass switch
    {
        "Ring" => PackIconKind.Ring,
        "Amulet" => PackIconKind.Necklace,
        "Belt" => PackIconKind.Seatbelt,
        "Helmet" => PackIconKind.Helmet,
        "Body Armour" => PackIconKind.TshirtCrew,
        "Gloves" => PackIconKind.Glove,
        "Boots" => PackIconKind.ShoeFormal,
        "Shield" => PackIconKind.Shield,
        "Quiver" => PackIconKind.ArrowProjectileMultiple,
        "Bow" => PackIconKind.BowArrow,
        "Wand" => PackIconKind.MagicWand,
        "Staff" or "Warstaff" => PackIconKind.MagicStaff,
        "Sceptre" => PackIconKind.Crown,
        "One Hand Mace" or "Two Hand Mace" => PackIconKind.Mace,
        "One Hand Axe" => PackIconKind.Axe,
        "Two Hand Axe" => PackIconKind.AxeBattle,
        "One Hand Sword" => PackIconKind.Sword,
        "Two Hand Sword" => PackIconKind.SwordCross,
        "Thrusting One Hand Sword" => PackIconKind.Spear,
        "Dagger" or "Rune Dagger" => PackIconKind.KnifeMilitary,
        "Claw" => PackIconKind.Paw,
        "LifeFlask" => PackIconKind.BottleTonicPlus,
        "ManaFlask" => PackIconKind.BottleTonic,
        "HybridFlask" => PackIconKind.FlaskRoundBottom,
        "UtilityFlask" => PackIconKind.FlaskOutline,
        "Jewel" or "AbyssJewel" => PackIconKind.Diamond,
        "Map" => PackIconKind.MapOutline,
        "MapKey" => PackIconKind.Key,
        "FishingRod" => PackIconKind.Hook,
        _ => PackIconKind.DiamondStone,
    };

    // --- Saving and giving ---

    void ShowSaved()
    {
        string search = SavedSearch?.Text.Trim() ?? "";
        var rows = _saved.OrderByDescending(i => i.Saved)
            .Select(i =>
            {
                string baseName = BaseNameOf(i.Base);
                string uniqueName = i.Unique ?? baseName;
                string name = i.Label.Length > 0 ? i.Label : i.Foulborn ? L.Text("Foulborn {0}", uniqueName) : uniqueName;
                string detail = string.Join(" · ", new[]
                {
                    i.Foulborn ? L.Text("Foulborn") : "", uniqueName, baseName, L.Text("{0} modifiers", i.Mods.Count), i.Saved.ToLocalTime().ToString("g", L.Current.Culture),
                }.Where(s => s.Length > 0));
                return new UniqueSavedRow(i, IconOf(_catalog?.Bases.FirstOrDefault(b => b.Id == i.Base)?.Class ?? ""), name, detail, GameColour("unique"));
            })
            .Where(r => search.Length == 0 || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || r.Detail.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _updating = true;
        SavedList.ItemsSource = rows;
        SavedList.SelectedItem = rows.FirstOrDefault(r => r.Item.Key == _item.Key);
        _updating = false;
        SavedEmpty.Visibility = _saved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSavedButtons();
    }

    void ShowSavedButtons()
    {
        DuplicateButton.IsEnabled = SavedList.SelectedItems.Count == 1;
        DeleteButton.IsEnabled = SavedList.SelectedItems.Count > 0;
    }

    void SavedSearchChanged(object sender, TextChangedEventArgs e) => ShowSaved();

    void SavedChosen(object sender, SelectionChangedEventArgs e)
    {
        ShowSavedButtons();
        if (_updating || SavedList.SelectedItems.Count != 1 || SavedList.SelectedItem is not UniqueSavedRow row || _catalog is null) return;
        var unique = _catalog.Uniques.FirstOrDefault(u => u.Name == row.Item.Unique && u.Base == row.Item.Base);
        if (unique is null && string.IsNullOrEmpty(row.Item.Base))
            unique = _catalog.Uniques.FirstOrDefault(u => u.Name == row.Item.Unique);
        if (unique is null) { Status(L.Text("This Gateway has no unique {0}", row.Item.Unique ?? row.Item.Base), error: true); return; }
        OpenUnique(unique, row.Item);
    }

    void ResetCrafter(object sender, RoutedEventArgs e)
    {
        var saved = _saved.FirstOrDefault(i => i.Key == _item.Key);
        bool unsaved = _unique is not null && (saved is null || saved.Spec() != _item.Spec() || saved.Label != _item.Label);
        if (unsaved && !Dialog.Ask(this, DialogKind.Warning, L.Text("Reset the crafter"),
            L.Text("Start over with an empty item? The changes to this one are not saved."), L.Text("Reset"), cancelByDefault: true)) return;
        UniqueSearch.Text = CorruptionSearch.Text = SavedSearch.Text = "";
        SavedList.UnselectAll();
        _updating = true;
        UniqueList.SelectedItem = null;
        _updating = false;
        _unique = null;
        _mode = "none";
        _corruptionId = null;
        _item = new CraftedItem();
        ShowItem();
        ShowCorruption();
        UniquesPage.IsChecked = true;
        Status(L.Text("The unique crafter is reset: choose a unique."));
    }

    void DuplicateItem(object sender, RoutedEventArgs e)
    {
        if (SavedList.SelectedItem is not UniqueSavedRow row) return;
        var copy = row.Item.Copy();
        copy.Key = Guid.NewGuid().ToString("N");
        copy.Label = copy.Label.Length > 0 ? L.Text("{0} (copy)", copy.Label) : "";
        copy.Saved = DateTime.UtcNow;
        _saved.Add(copy);
        Persist();
        ShowSaved();
    }

    void DeleteItem(object sender, RoutedEventArgs e) => Delete([.. SavedList.SelectedItems.OfType<UniqueSavedRow>()]);

    void DeleteRowClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is UniqueSavedRow row) Delete([row]);
    }

    void SavedListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || SavedList.SelectedItems.Count == 0) return;
        DeleteItem(sender, e);
        e.Handled = true;
    }

    void Delete(IReadOnlyList<UniqueSavedRow> rows)
    {
        if (rows.Count == 0) return;
        string question = rows.Count == 1 ? L.Text("Delete {0} from the saved items?", rows[0].Name) : L.Text("Delete {0} saved items?", rows.Count);
        if (!Dialog.Ask(this, DialogKind.Warning, L.Text("Delete saved item"), question, L.Text("Delete"), cancelByDefault: true)) return;
        var keys = rows.Select(r => r.Item.Key).ToHashSet(StringComparer.Ordinal);
        _saved.RemoveAll(i => keys.Contains(i.Key));
        if (!Persist())
        {
            _saved = CraftedItems.Load(CraftedItems.UniqueFile);
            ShowSaved();
            return;
        }
        if (keys.Contains(_item.Key)) _item.Key = Guid.NewGuid().ToString("N");
        ShowSaved();
        Status(rows.Count == 1 ? L.Text("Deleted {0}", rows[0].Name) : L.Text("Deleted {0} saved items", rows.Count));
    }

    void SaveItem(object sender, RoutedEventArgs e)
    {
        if (_unique is null) return;
        _item.Label = LabelBox.Text.Trim();
        _item.UniqueMode = _mode;
        _item.Saved = DateTime.UtcNow;
        int at = _saved.FindIndex(i => i.Key == _item.Key);
        if (at >= 0) _saved[at] = _item.Copy(); else _saved.Add(_item.Copy());
        if (!Persist()) return;
        ShowSaved();
        Status(L.Text("Saved {0}", _item.Label.Length > 0 ? _item.Label : _unique.Name));
    }

    bool Persist()
    {
        try
        {
            CraftedItems.Save(_saved, CraftedItems.UniqueFile);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status(L.Text("The saved items could not be written: {0}", e.Message), error: true);
            return false;
        }
    }

    string Command() => "/item_give " + _item.Spec();

    void CopyCommand(object sender, RoutedEventArgs e)
    {
        if (_unique is null) return;
        if (_item.Foulborn && UniqueCrafting.FoulbornCount(_unique, _item.Mods) == 0)
        {
            Status(L.Text("Choose at least one Foulborn replacement first."), error: true);
            return;
        }
        try
        {
            string command = Command();
            Clipboard.SetText(command);
            if (command.Length > SwitchToSource.ChatBoxLimit)
                Status(L.Text("The command is on the clipboard, but it is {0} characters and the game's chat box takes {1}. Use Give item instead.", command.Length, SwitchToSource.ChatBoxLimit), error: true);
            else Status(L.Text("The command is on the clipboard."));
        }
        catch (System.Runtime.InteropServices.ExternalException ex) { Status(ex.Message, error: true); }
    }

    void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) e.Handled = false;
    }

    async void GiveItem(object sender, RoutedEventArgs e)
    {
        if (_unique is null) return;
        if (_mode == "vaal" && _corruptionId is null)
        {
            Status(L.Text("Choose a corruption implicit from the Corruption implicits page, or switch to None or Volatile Vaal Orb."), error: true);
            return;
        }
        if (_item.Foulborn && UniqueCrafting.FoulbornCount(_unique, _item.Mods) == 0)
        {
            Status(L.Text("Choose at least one Foulborn replacement first."), error: true);
            return;
        }
        string name = _unique.Name;
        GiveButton.IsEnabled = false;
        Status(L.Text("Giving {0} …", name));
        try
        {
            string root = Environment.CurrentDirectory;
            if (!WaypointToolsMod.Loaded(root, "item_give"))
            {
                await OfferWaypointTools(root);
                return;
            }
            var answer = await WaypointToolsMod.GiveItemAsync(root, _item.Spec(), character: null, TimeSpan.FromSeconds(35));
            Status(answer.Message, error: !answer.Ok);
            _shared.Logs.Write($"unique crafter: {WaypointToolsMod.Id} item_give {name}: {answer.Message}", answer.Ok ? Severity.Info : Severity.Error);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or System.Text.Json.JsonException
            or UnauthorizedAccessException or System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            Status(ex.Message, error: true);
        }
        finally { GiveButton.IsEnabled = _unique is not null; }
    }

    async Task OfferWaypointTools(string root)
    {
        if (WaypointToolsMod.Installed(root))
        {
            Status(L.Text("Give item uses the Waypoint Tools mod, and no running game has it loaded. Play, turn it on in Mods if it is off, enter an area with a character, then give the item again."), error: true);
            return;
        }
        if (!Dialog.Ask(this, DialogKind.Question, L.Text("Install Waypoint Tools?"),
                L.Text("Give item needs the Waypoint Tools mod: it gives the item to the character in game. Install it from the official mods?"),
                L.Text("Install"), L.Text("Not now")))
        {
            Status(L.Text("Give item needs the Waypoint Tools mod."), error: true);
            return;
        }
        Status(L.Text("Installing Waypoint Tools …"));
        var browser = _shared.ModBrowser;
        await browser.ReadAsync(ModSource.Official, again: false);
        var installed = _shared.Workspace.Latest is { } state ? ModCatalog.Read(state) : [];
        var item = browser.Items(ModSource.Official, installed).FirstOrDefault(i => i.Listing.Id == WaypointToolsMod.Id);
        if (item is null && browser.Error(ModSource.Official) is null)
        {
            await browser.ReadAsync(ModSource.Official, again: true);
            item = browser.Items(ModSource.Official, installed).FirstOrDefault(i => i.Listing.Id == WaypointToolsMod.Id);
        }
        if (item is null)
        {
            Status(browser.Error(ModSource.Official) is { } error
                ? L.Text("The official mods could not be read: {0}", error)
                : L.Text("The official mods do not list Waypoint Tools yet."), error: true);
            return;
        }
        if (item.Trust != ModTrust.Ready || item.Publisher?.Official != true)
        {
            Status(item.SourceStatus, error: true);
            return;
        }
        if (item.NeedsBuild && ModBrowser.CannotInstallSource(_shared.Workspace.Latest) is { } reason) { Status(reason, error: true); return; }
        if (item.Incompatible && !Dialog.Ask(this, DialogKind.Warning, item.Title, ModBrowser.IncompatibleQuestion(), L.Text("Install"), L.Text("Cancel")))
        {
            Status(L.Text("Give item needs the Waypoint Tools mod."), error: true);
            return;
        }
        var result = await browser.InstallAsync(item);
        Status(result is null ? L.Text("A workspace operation is in progress.")
            : !result.Ok ? L.Text("Waypoint Tools was not installed: Logs has why.")
            : item.NeedsBuild ? L.Text("Waypoint Tools is installed from source: it is built when the servers start next, or with Build mod in Mods. Then enter an area with a character and give the item again.")
            : L.Text("Waypoint Tools is installed. A running game loads it within a second: enter an area with a character, then give the item again."), error: result is not { Ok: true });
    }

    void Status(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = Theme.Brush(error ? "Shell.Error" : "Shell.TextSecondary");
        StatusIcon.Kind = error ? PackIconKind.AlertCircleOutline : PackIconKind.InformationOutline;
        StatusIcon.Foreground = StatusText.Foreground;
    }
}
