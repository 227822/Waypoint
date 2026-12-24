using System.Globalization;
using System.Text.Json.Nodes;
#if WINDOWS
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using A11y = System.Windows.Automation.AutomationProperties;
using LiveSetting = System.Windows.Automation.AutomationLiveSetting;
using Element = System.Windows.UIElement;
#else
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using A11y = Avalonia.Automation.AutomationProperties;
using LiveSetting = Avalonia.Automation.AutomationLiveSetting;
using Element = Avalonia.Controls.Control;
#endif

namespace Waypoint;

/// <summary>The same declaration-driven editor for mods, modules and leagues on both front ends. Each setting is a card:
/// its name and description on the left, its control on the right, in one column so they line up down the form.</summary>
sealed class SettingsEditor : StackPanel
{
    sealed class SettingNode(ModSetting setting, StackPanel holder, Func<bool> whenSatisfied)
    {
        public ModSetting Setting { get; } = setting;
        public StackPanel Holder { get; } = holder;
        public Expander? Expander { get; set; }
        public Func<bool> WhenSatisfied { get; } = whenSatisfied;
        public List<SettingNode> Children { get; } = [];
        public bool? PreSearchExpanded { get; set; }
        /// <summary>The search (<see cref="_searchCount"/>) that last opened or closed the expander: each does so only once.</summary>
        public int SetIn { get; set; }
    }

    const double ControlWidth = 280;
    /// <summary>A card narrower than this (a side panel, a small window) puts its control under its text.</summary>
    const double StackBelow = 520;
    readonly ModSettingsForm _form;
    readonly Dictionary<string, Func<JsonNode?>> _read = new(StringComparer.Ordinal);
    readonly List<SettingNode> _roots = [];
    readonly CheckBox _advanced = new() { Content = L.Text("Show advanced settings"), Margin = new Thickness(0, 4, 16, 4), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBox _search = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Button _clear, _expandAll, _collapseAll;
    string _query = "";
    int _searchCount;
    /// <summary>What Expand all or Collapse all last chose in this search: what it shows later and entries added since
    /// follow it.</summary>
    bool? _choice;
    readonly bool _hasAdvanced;
    // With the margins of what is in it: 8 between wrapped rows, 16 below the last.
    readonly WrapPanel _tools = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
    readonly TextBlock _matchCount = Note("");
    readonly TextBlock _empty = Note("");
    bool _building = true;
    public bool Dirty { get; private set; }
    public event Action? Edited;

    public SettingsEditor(ModSettingsForm form)
    {
        _form = form;
        _clear = Button(L.Text("Clear"), () => { _search.Text = ""; _search.Focus(); });
        _clear.Margin = new Thickness(8, 0, 0, 0);
        _clear.VerticalAlignment = VerticalAlignment.Center;
        Show(_clear, false);

        A11y.SetName(_search, L.Text("Search settings"));
#if WINDOWS
        MaterialDesignThemes.Wpf.HintAssist.SetHint(_search, L.Text("Search settings"));
        MaterialDesignThemes.Wpf.TextFieldAssist.SetHasLeadingIcon(_search, true);
        MaterialDesignThemes.Wpf.TextFieldAssist.SetLeadingIcon(_search, MaterialDesignThemes.Wpf.PackIconKind.Magnify);
#else
        _search.PlaceholderText = L.Text("Search settings");
#endif
        OnTextChanged(_search, UpdateConditions);
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(_search.Text))
            {
                _search.Text = "";
                e.Handled = true;
            }
        };

        Themed(_matchCount, TextBlock.ForegroundProperty, "Shell.TextSecondary");
        _matchCount.Margin = new Thickness(10, 0, 0, 0);
        _matchCount.VerticalAlignment = VerticalAlignment.Center;
        A11y.SetLiveSetting(_matchCount, LiveSetting.Polite);
        Show(_matchCount, false);

        if (ModSettingsForm.CountSettings(form.Settings) >= 2)
        {
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 12), LastChildFill = true };
            DockPanel.SetDock(_clear, Dock.Right);
            DockPanel.SetDock(_matchCount, Dock.Right);
            // Leave room to type beside the translated Clear button in narrow module and league panels.
            bar.SizeChanged += (_, e) =>
            {
                bool narrow = e.NewSize.Width < 360;
                DockPanel.SetDock(_matchCount, narrow ? Dock.Bottom : Dock.Right);
                _matchCount.Margin = narrow ? new Thickness(0, 4, 0, 0) : new Thickness(10, 0, 0, 0);
            };
            bar.Children.Add(_clear);
            bar.Children.Add(_matchCount);
            bar.Children.Add(_search);
            Children.Add(bar);
        }

        bool HasAdvanced(IEnumerable<ModSetting> settings) => settings.Any(s => s.Advanced || HasAdvanced(s.Children ?? [])
            || s.Item is { } item && HasAdvanced([item]) || s.Value is { } value && HasAdvanced([value]));
        // Show advanced settings and the expand/collapse buttons share one row, which wraps in narrow panels.
        _hasAdvanced = HasAdvanced(form.Settings);
        if (_hasAdvanced) _tools.Children.Add(_advanced);
        CheckChanged(_advanced, UpdateConditions);
        _tools.Children.Add(_expandAll = Button(L.Text("Expand all"), () => ExpandAll(true)));
        _tools.Children.Add(_collapseAll = Button(L.Text("Collapse all"), () => ExpandAll(false)));
        Children.Add(_tools);
        BuildGroup(this, form.Settings, s => form.Current(s), _read, _roots);

        Themed(_empty, TextBlock.ForegroundProperty, "Shell.TextSecondary");
        A11y.SetLiveSetting(_empty, LiveSetting.Polite);
        _empty.Margin = new Thickness(0, 8, 0, 8);
        Show(_empty, false);
        Children.Add(_empty);

        _building = false;
        UpdateConditions();
    }
    /// <summary>Opens or closes every group, list, map and source-based choices setting, hidden ones included. During a search
    /// the choice also replaces the state the search would restore, so clearing it keeps what the player asked for.</summary>
    void ExpandAll(bool expanded)
    {
        _choice = _query.Length > 0 ? expanded : null;
        Visit(_roots);
        void Visit(List<SettingNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Expander is { } expander)
                {
                    expander.IsExpanded = expanded;
                    if (_query.Length > 0) node.PreSearchExpanded = expanded;
                }
                Visit(node.Children);
            }
        }
    }
    void Change()
    {
        if (_building) return;
        Dirty = true;
        UpdateConditions();
        Edited?.Invoke();
    }
    void UpdateConditions()
    {
        string query = (_search.Text ?? "").Trim();
        bool searching = query.Length > 0;
        if (!ModSettingsForm.SameSearch(query, _query)) (_searchCount, _choice) = (_searchCount + 1, null);
        _query = query;
        bool showAdvanced = _advanced.IsChecked == true;
        bool hiddenMatch = false;
        int expanders = 0;

        // Visit even hidden groups so clearing the filter restores every expander, including groups
        // that changed visibility during the search. A failed condition also rules out the advanced hint.
        int Evaluate(SettingNode node, bool ancestorMatched, bool allowed, bool advanced)
        {
            allowed &= node.WhenSatisfied();
            advanced |= !showAdvanced && node.Setting.Advanced;
            bool match = !searching || ancestorMatched || ModSettingsForm.MatchesSearch(node.Setting, query, s => L.Text(s));
            int children = 0;
            foreach (var child in node.Children)
                children += Evaluate(child, match, allowed, advanced);

            bool group = node.Setting.Type == "group";
            bool hit = children > 0 || !group && match;
            bool visible = allowed && !advanced && (!searching || hit);
            if (allowed && advanced && match && !group) hiddenMatch = true;
            Show(node.Holder, visible);
            if (node.Expander is { } expander)
            {
                // What the search leaves out still counts: the buttons do not come and go while typing.
                if (allowed && !advanced) expanders++;
                if (searching && (visible || _choice is not null))
                {
                    // Once per search: an edit during it leaves what the player closed since closed.
                    if (node.SetIn != _searchCount)
                    {
                        node.PreSearchExpanded ??= _choice ?? expander.IsExpanded;
                        node.SetIn = _searchCount;
                        expander.IsExpanded = _choice ?? true;
                    }
                }
                else if (!searching && node.PreSearchExpanded is bool previous)
                {
                    expander.IsExpanded = previous;
                    node.PreSearchExpanded = null;
                }
            }
            // A list or map is one setting regardless of how many rows the player has added.
            return !visible ? 0 : group ? children : 1;
        }

        int totalMatched = 0;
        foreach (var root in _roots)
            totalMatched += Evaluate(root, ancestorMatched: false, allowed: true, advanced: false);

        // Entries, conditions and the advanced ones change how many there are to open.
        Show(_expandAll, expanders >= 2);
        Show(_collapseAll, expanders >= 2);
        Show(_tools, expanders >= 2 || _hasAdvanced);

        Show(_clear, searching);
        _matchCount.Text = searching ? L.Text("{0} matching", totalMatched) : "";
        Show(_matchCount, searching);
        if (searching && totalMatched == 0)
        {
            _empty.Text = hiddenMatch
                ? L.Text("No matching settings. Check \"Show advanced settings\" to include advanced options.")
                : L.Text("No settings match your search.");
            Show(_empty, true);
        }
        else
        {
            Show(_empty, false);
        }
    }
    public JsonObject Values(bool defaults = false)
    {
        var edited = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var setting in _form.Settings)
        {
            var value = defaults ? setting.Default?.DeepClone() : _read[setting.Name]();
            if (ModSettingsForm.Validate(setting, value) is { } error) throw new InvalidDataException(error);
            edited[setting.Name] = value;
        }
        return _form.Values(edited);
    }
    void BuildGroup(StackPanel panel, IReadOnlyList<ModSetting> settings, Func<ModSetting, JsonNode?> current,
        Dictionary<string, Func<JsonNode?>> readers, List<SettingNode> nodes)
    {
        foreach (var setting in settings)
        {
            var holder = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var node = new SettingNode(setting, holder, WhenSatisfied);
            nodes.Add(node);
            readers[setting.Name] = Field(node, current(setting));
            panel.Children.Add(holder);
            bool WhenSatisfied()
            {
                if (setting.When is { } when)
                    foreach (var (name, expected) in when)
                    {
                        try
                        {
                            if (!readers.TryGetValue(name, out var read) || !ModSettingsForm.Equal(read(), expected))
                                return false;
                        }
                        catch (InvalidDataException) { return false; }
                    }
                return true;
            }
        }
    }
    Func<JsonNode?> Field(SettingNode node, JsonNode? value)
    {
        var setting = node.Setting;
        var panel = node.Holder;
        if (setting.Type is "group" or "list" or "map" or "choices" && (setting.Type != "choices" || setting.Options.Count == 0))
        {
            var inner = new StackPanel { Margin = new Thickness(14, 0, 14, 6) };
            // The card is its frame: the expander's own bar and padding would be a second one inside it.
            var expander = new Expander { Header = L.Text(setting.Title), Content = inner, IsExpanded = setting.Type == "group" && !setting.Advanced, Background = null,
                HorizontalAlignment = HorizontalAlignment.Stretch }; // Avalonia's is only as wide as its content.
#if WINDOWS
            MaterialDesignThemes.Wpf.ExpanderAssist.SetHorizontalHeaderPadding(expander, new Thickness(14, 10, 14, 10));
#endif
            var frame = Card(expander); frame.Padding = new Thickness(0);
            node.Expander = expander;
            panel.Children.Add(frame);
            Description(inner, setting);
            if (inner.Children.Count > 0) ((TextBlock)inner.Children[inner.Children.Count - 1]).Margin = new Thickness(0, 0, 0, 10);
            if (setting.Type == "group")
            {
                var readers = new Dictionary<string, Func<JsonNode?>>(StringComparer.Ordinal);
                var values = value as JsonObject;
                BuildGroup(inner, setting.Children ?? [], s => ModSettingsForm.Merge(s, values?.FirstOrDefault(p => p.Key.Equals(s.Name, StringComparison.OrdinalIgnoreCase)).Value), readers, node.Children);
                var declared = readers.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return () =>
                {
                    var result = new JsonObject();
                    if (values is not null)
                        foreach (var (key, previous) in values)
                            if (!declared.Contains(key)) result[key] = previous?.DeepClone();
                    foreach (var (name, read) in readers) result[name] = read()?.DeepClone();
                    return result;
                };
            }
            return Collection(inner, node, value);
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Title(Heading(setting)));
        Description(text, setting);
        var control = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Func<JsonNode?> read;
        switch (setting.Type)
        {
            case "bool":
                // With no text of its own: the shared style's margin and padding would keep it off the column's edge.
                var toggle = new CheckBox { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0), Padding = new Thickness(0), MinWidth = 0, IsChecked = value is JsonValue flag && flag.TryGetValue(out bool b) && b };
                A11y.SetName(toggle, L.Text(setting.Title));
                control.Children.Add(toggle); CheckChanged(toggle, Change);
                read = () => JsonValue.Create(toggle.IsChecked == true); break;
            case "integer" or "number": read = Number(control, setting, value); break;
            case "range":
                var range = value as JsonArray;
                var component = setting with { Type = setting.Integers ? "integer" : "number", Default = null };
                control.Children.Add(Label(L.Text("Minimum")));
                var low = Number(control, component, range?.ElementAtOrDefault(0));
                control.Children.Add(Label(L.Text("Maximum")));
                var high = Number(control, component, range?.ElementAtOrDefault(1));
                read = () => new JsonArray(low(), high()); break;
            case "choice" when setting.Options.Count > 0:
                var choice = new ComboBox { MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var option in setting.Options) choice.Items.Add(new ComboBoxItem { Content = L.Text(option.Label), Tag = option.Value });
                choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().FirstOrDefault(i => ModSettingsForm.Equal((JsonNode?)i.Tag, value));
                A11y.SetName(choice, L.Text(setting.Title));
                choice.SelectionChanged += (_, _) => Change(); control.Children.Add(choice);
                read = () => (choice.SelectedItem as ComboBoxItem)?.Tag is JsonNode chosen ? chosen.DeepClone() : null; break;
            case "choices":
                var selected = value as JsonArray ?? [];
                var boxes = setting.Options.Select(o => (o.Value, Box: new CheckBox { Content = L.Text(o.Label), IsChecked = selected.Any(v => ModSettingsForm.Equal(v, o.Value)), Margin = new Thickness(0, 3, 0, 3) })).ToArray();
                // A list of labels needs the width: it stays under the description, with no control column.
                foreach (var (_, box) in boxes) { text.Children.Add(box); CheckChanged(box, Change); }
                read = () => new JsonArray(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Value.DeepClone()).ToArray()); break;
            default:
                var entry = new TextBox { Text = ModSettingsForm.Show(value) };
                A11y.SetName(entry, L.Text(setting.Title));
                OnTextChanged(entry, Change); control.Children.Add(entry);
                read = () => JsonValue.Create(entry.Text ?? ""); break;
        }
        panel.Children.Add(Card(Row(text, control)));
        return read;
    }
    static Grid Row(StackPanel text, StackPanel control)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Children.Add(text);
        if (control.Children.Count == 0) return row;
        row.Children.Add(control);
        void Place(bool stacked)
        {
            Grid.SetColumn(control, stacked ? 0 : 1); Grid.SetRow(control, stacked ? 1 : 0);
            control.Width = stacked ? double.NaN : ControlWidth;
            control.Margin = stacked ? new Thickness(0, 10, 0, 0) : new Thickness(20, 0, 0, 0);
        }
        Place(false);
        row.SizeChanged += (_, e) => Place(e.NewSize.Width < StackBelow);
        return row;
    }
    static Border Card(Element content)
    {
        var card = new Border { Child = content, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12) };
        Themed(card, Border.BackgroundProperty, "Shell.Background");
        Themed(card, Border.BorderBrushProperty, "Shell.Border");
        return card;
    }
#if WINDOWS
    static void Themed(FrameworkElement element, DependencyProperty property, string key) => element.SetResourceReference(property, key);
#else
    static void Themed(Control element, AvaloniaProperty property, string key) => element.Bind(property, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(key));
#endif
    Func<JsonNode?> Number(StackPanel panel, ModSetting setting, JsonNode? value)
    {
        var text = new TextBox { Text = ModSettingsForm.Show(value, setting), Width = 84, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        A11y.SetName(text, L.Text(setting.Title));
        string initialText = text.Text ?? "";
        var line = new DockPanel();
        DockPanel.SetDock(text, Dock.Right);
        line.Children.Add(text);
        panel.Children.Add(line);
        Slider? slider = null;
        bool updating = false;
        double scale = setting.DisplayScale;
        if (setting.Min is { } min && setting.Max is { } max && min < max && double.IsFinite(min) && double.IsFinite(max))
        {
            slider = new Slider { Minimum = min * scale, Maximum = max * scale, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            A11y.SetName(slider, L.Text(setting.Title));
#if WINDOWS
            slider.IsSnapToTickEnabled = setting.Step is not null || setting.Type == "integer";
            slider.TickFrequency = (setting.Step ?? 1) * scale;
#endif
            slider.Value = double.TryParse(text.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var initial) ? Math.Clamp(initial, min * scale, max * scale) : min * scale;
            var local = slider;
            slider.ValueChanged += (_, _) =>
            {
                if (updating) return;
                double step = setting.Step ?? (setting.Type == "integer" ? 1 : 0);
                double n = local.Value / scale;
                if (step > 0) n = min + Math.Round((n - min) / step) * step;
                updating = true; text.Text = (Math.Clamp(n, min, max) * scale).ToString("G", CultureInfo.InvariantCulture); updating = false;
                Change();
            };
            line.Children.Add(slider);
        }
        // Without a slider the box keeps its place at the right, not filling the column.
        line.LastChildFill = slider is not null;
        OnTextChanged(text, () =>
        {
            if (updating) return;
            if (slider is not null && double.TryParse(text.Text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n))
            { updating = true; slider.Value = Math.Clamp(n, slider.Minimum, slider.Maximum); updating = false; }
            Change();
        });
        return () =>
        {
            if (text.Text == initialText) return value?.DeepClone();
            var parsed = ModSettingsForm.Read(setting, text.Text, out string? error);
            if (error is not null) throw new InvalidDataException(error);
            return parsed;
        };
    }
    Func<JsonNode?> Collection(StackPanel panel, SettingNode node, JsonNode? value)
    {
        var setting = node.Setting;
        var rows = new StackPanel(); panel.Children.Add(rows);
        var entries = new List<(StackPanel Row, Func<JsonNode?> Read, Func<string>? Key)>();
        var item = setting.Type == "choices" ? setting with { Type = "choice" } : setting.Type == "map" ? setting.Value! : setting.Item!;
        if (setting.Type != "choices") item = item with { Name = setting.Type == "map" ? L.Text("Value") : L.Text("Entry") };
        void Add(JsonNode? current, string key = "")
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            Func<string>? readKey = null;
            if (setting.Type == "map")
            {
                row.Children.Add(Label(L.Text("Key")));
                if (setting.Options.Count > 0)
                {
                    var keys = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                    foreach (var option in setting.Options) keys.Items.Add(new ComboBoxItem { Content = L.Text(option.Label), Tag = ModSettingsForm.Show(option.Value) });
                    keys.SelectedItem = keys.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == key);
                    row.Children.Add(keys); keys.SelectionChanged += (_, _) => Change(); readKey = () => (keys.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                }
                else
                {
                    // A map key is the mod's own data (an item name, a monster id): keep the canonical English key in
                    // the saved file while showing the localized label in the editor.
                    var keyBox = new TextBox { Text = key.Length > 0 ? L.Text(key) : key, Tag = key };
                    row.Children.Add(keyBox); OnTextChanged(keyBox, Change);
                    readKey = () => L.Source(keyBox.Text ?? "", keyBox.Tag as string ?? "");
                }
            }
            var entry = new SettingNode(item, row, () => true);
            node.Children.Add(entry);
            var read = Field(entry, current);
            var remove = Button(L.Text("Remove"), () =>
            {
                rows.Children.Remove(row);
                entries.RemoveAll(e => e.Row == row);
                node.Children.Remove(entry);
                Change();
            });
            row.Children.Add(remove); entries.Add((row, read, readKey)); rows.Children.Add(row);
        }
        if (value is JsonArray list) foreach (var n in list) Add(n);
        if (value is JsonObject map) foreach (var (k, n) in map) Add(n, k);
        panel.Children.Add(Button(L.Text("Add entry"), () =>
        {
            if (entries.Count >= (setting.MaxItems ?? 1000)) return;
            Add(Initial(item)); Change();
        }));
        return () =>
        {
            if (setting.Type != "map") return new JsonArray(entries.Select(e => e.Read()?.DeepClone()).ToArray());
            var map = new JsonObject();
            foreach (var entry in entries)
            {
                string key = entry.Key!();
                if (key.Length == 0 || map.ContainsKey(key)) throw new InvalidDataException(L.Text("Every map entry needs a unique, non-empty key."));
                map[key] = entry.Read()?.DeepClone();
            }
            return map;
        };
    }
    static JsonNode? Initial(ModSetting setting) => setting.Default?.DeepClone() ?? setting.Type switch
    {
        "bool" => JsonValue.Create(false), "integer" or "number" => JsonValue.Create(setting.Min ?? 0),
        "range" => new JsonArray(JsonValue.Create(setting.Min ?? 0), JsonValue.Create(setting.Min ?? 0)),
        "list" or "choices" => new JsonArray(), "map" or "group" => new JsonObject(),
        "choice" when setting.Options.Count > 0 => setting.Options[0].Value.DeepClone(), _ => JsonValue.Create(""),
    };
    static string Heading(ModSetting s) => L.Text(s.Title) + (s.DisplayUnit.Length > 0 ? " (" + L.Text(s.DisplayUnit) + ")" : "");
    static void Description(StackPanel panel, ModSetting s)
    {
        void Add(string text)
        {
            var hint = Note(text); hint.Margin = new Thickness(0, 3, 0, 0);
            Themed(hint, TextBlock.ForegroundProperty, "Shell.TextSecondary");
            panel.Children.Add(hint);
        }
        if (s.Description.Length > 0) Add(L.Text(s.Description));
        if (s.Source.Length > 0) Add(L.Text("Enter a game value of type: {0}", s.Source));
        if (s.Applies == "restart") Add(L.Text("Applies when the Gateway restarts."));
        if (s.Applies == "nextArea") Add(L.Text("Applies in the next area."));
    }
    static TextBlock Title(string text)
    {
        var title = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
#if WINDOWS
        title.FontWeight = FontWeights.SemiBold;
#else
        title.FontWeight = FontWeight.SemiBold;
#endif
        return title;
    }
    public static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
    public static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 8) };
    public static Button Button(string text, Action action)
    { var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 8, 4), Padding = new Thickness(12, 6, 12, 6) }; button.Click += (_, _) => action(); return button; }
    static void OnTextChanged(TextBox box, Action action)
    {
#if WINDOWS
        box.TextChanged += (_, _) => action();
#else
        // Avalonia posts TextChanged, including initial values, after construction. TextChanging
        // runs synchronously with the new Text, while the build and slider guards still apply.
        box.TextChanging += (_, _) => action();
#endif
    }
    internal static void CheckChanged(CheckBox box, Action action)
    {
#if WINDOWS
        box.Checked += (_, _) => action(); box.Unchecked += (_, _) => action();
#else
        box.IsCheckedChanged += (_, _) => action();
#endif
    }
    public static void Show(Element element, bool visible)
    {
#if WINDOWS
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
#else
        element.IsVisible = visible;
#endif
    }
}
