using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Waypoint;

namespace Waypoint.Tests;

public class SettingsFormTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-settings-" + Guid.NewGuid().ToString("N"));
    const string Schema = """
        {"version":1,"renamed":{"oldRate":"rate"},"settings":{
          "enabled":{"type":"bool","default":true},
          "rate":{"type":"number","default":0.5,"min":0,"max":1,"step":0.1,"format":"percent"},
          "count":{"type":"integer","default":2,"min":0,"max":10},
          "interval":{"type":"range","of":"integer","default":[1,3],"min":0,"max":10},
          "mode":{"type":"choice","default":"a","options":[{"value":"a","label":"First"},"b"]},
          "areas":{"type":"choices","default":["one"],"source":"area","maxItems":3},
          "name":{"type":"text","default":"abc","pattern":"[a-z]+","maxLength":8},
          "weights":{"type":"list","default":[1],"item":{"type":"number","min":0,"max":5},"maxItems":3},
          "bonuses":{"type":"map","default":{"a":1},"options":["a","b"],"value":{"type":"integer","min":0}},
          "profiles":{"type":"map","default":{},"value":{"type":"group","settings":{
            "enabled":{"type":"bool","default":true},"speed":{"type":"number","default":2,"min":0.25,"max":10,"when":{"enabled":true}}
          }}},
          "advanced":{"type":"group","advanced":true,"when":{"enabled":true},"settings":{
            "delay":{"type":"number","default":2,"format":"duration","min":0},
            "nested":{"type":"group","settings":{"active":{"type":"bool","default":false}}}
          }}
        }}
        """;
    ModSettingsForm Load(string? user = null)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "settings.json"), Schema);
        if (user is not null)
        {
            Directory.CreateDirectory(Path.Combine(_root, "data", "modules"));
            File.WriteAllText(Path.Combine(_root, "data", "modules", "example.json"), user);
        }
        return ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root, "modules");
    }
    [Theory]
    [InlineData("enabled", "true", "1")]
    [InlineData("rate", "0.7", "0.75")]
    [InlineData("count", "3", "3.5")]
    [InlineData("interval", "[2,5]", "[7,2]")]
    [InlineData("mode", "\"b\"", "\"unknown\"")]
    [InlineData("areas", "[\"one\",\"two\"]", "[\"one\",\"one\"]")]
    [InlineData("name", "\"hello\"", "\"123\"")]
    [InlineData("weights", "[1,2]", "[1,6]")]
    [InlineData("bonuses", "{\"b\":2}", "{\"bad\":2}")]
    [InlineData("advanced", "{\"delay\":5}", "{\"delay\":-1}")]
    public void All_declared_types_accept_valid_values_and_reject_invalid_values(string name, string valid, string invalid)
    {
        var setting = Load().Settings.Single(s => s.Name == name);
        Assert.Null(ModSettingsForm.Validate(setting, JsonNode.Parse(valid)));
        Assert.NotNull(ModSettingsForm.Validate(setting, JsonNode.Parse(invalid)));
    }
    [Fact]
    public void Saving_and_resetting_keep_unknown_values_in_nested_groups_and_apply_renames()
    {
        var form = Load("""{"oldRate":0.7,"future":123,"advanced":{"delay":6,"futureNested":42,"nested":{"active":true,"unknown":7}}}""");
        Assert.Equal(0.7, form.Current(form.Settings.Single(s => s.Name == "rate"))!.GetValue<double>());
        var defaults = form.Settings.ToDictionary(s => s.Name, s => s.Default?.DeepClone());
        var saved = form.Values(defaults);
        Assert.False(saved.ContainsKey("oldRate"));
        Assert.False(saved.ContainsKey("rate"));
        Assert.Equal(123, saved["future"]!.GetValue<int>());
        Assert.Equal(42, saved["advanced"]!["futureNested"]!.GetValue<int>());
        Assert.Equal(7, saved["advanced"]!["nested"]!["unknown"]!.GetValue<int>());
        Assert.Null(saved["advanced"]!["delay"]);
    }
    [Fact]
    public void Unreadable_user_settings_are_preserved_and_block_editing()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => Load("broken json"));
        Assert.Equal("broken json", File.ReadAllText(Path.Combine(_root, "data", "modules", "example.json")));
        Assert.Throws<InvalidDataException>(() => Load("[]"));
    }
    [Fact]
    public void A_mod_that_was_a_module_shows_the_module_values_until_it_has_its_own()
    {
        // LocalExile moves data/modules/<Id>.json to data/mods/<id>.json at its first start, unless the new file exists.
        Load();
        Directory.CreateDirectory(Path.Combine(_root, "data", "modules"));
        File.WriteAllText(Path.Combine(_root, "data", "modules", "Example.json"), """{"count":7}""");
        ModSettingsForm Mod() => ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root);
        var form = Mod();
        Assert.Equal(7, form.Current(form.Settings.Single(s => s.Name == "count"))!.GetValue<int>());
        Assert.Equal("missing", form.UserHash);
        Directory.CreateDirectory(Path.Combine(_root, "data", "mods"));
        File.WriteAllText(Path.Combine(_root, "data", "mods", "example.json"), """{"count":4}""");
        form = Mod();
        Assert.Equal(4, form.Current(form.Settings.Single(s => s.Name == "count"))!.GetValue<int>());
        Assert.NotEqual("missing", form.UserHash);
    }
    [Fact]
    public void Percent_input_round_trips_with_steps_and_kind_paths_are_distinct()
    {
        var setting = Load().Settings.Single(s => s.Name == "rate");
        var value = ModSettingsForm.Read(setting, "70", out var error);
        Assert.Null(error); Assert.Equal(0.7, value!.GetValue<double>());
        Assert.Equal("70", ModSettingsForm.Show(value, setting));
        Assert.NotEqual(ModSettingsForm.UserFile("example"), ModSettingsForm.UserFile("example", "modules"));
        Assert.Throws<ArgumentException>(() => ModSettingsForm.UserFile("example", "../outside"));
    }
    [Fact]
    public void Numeric_display_keeps_precision_beyond_six_decimal_places()
    {
        var setting = Load().Settings.Single(s => s.Name == "count") with { Type = "number", Min = null, Max = null, Step = null };
        var original = JsonValue.Create(0.123456789012345);
        var value = ModSettingsForm.Read(setting, ModSettingsForm.Show(original, setting), out var error);
        Assert.Null(error);
        Assert.True(ModSettingsForm.Equal(original, value));
    }
    [Fact]
    public void Editor_sliders_and_exact_values_share_the_same_validated_value()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var form = Load(); var editor = new SettingsEditor(form);
                Assert.True(editor.Children.Count > 0);
                var values = editor.Values();
                Assert.Empty(values);
                Assert.False(editor.Dirty);
                var controls = Walk(editor).ToArray();
                var advanced = controls.OfType<System.Windows.Controls.CheckBox>().First();
                advanced.IsChecked = true;
                Assert.False(editor.Dirty);
                var slider = controls.OfType<System.Windows.Controls.Slider>().First();
                slider.Value = 80;
                Assert.Equal(0.8, editor.Values()["rate"]!.GetValue<double>());
                Assert.True(editor.Dirty);
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        Assert.Null(failure);
    }
    [Fact]
    public void Editor_saves_profile_fields_once_and_preserves_undeclared_fields()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var form = Load("""{"profiles":{"Player":{"Enabled":false,"Speed":3,"future":42}}}""");
                var profile = Assert.IsType<JsonObject>(new SettingsEditor(form).Values()["profiles"]!["Player"]);
                Assert.Equal(3, profile.Count);
                Assert.False(profile["enabled"]!.GetValue<bool>());
                Assert.Equal(3, profile["speed"]!.GetValue<double>());
                Assert.Equal(42, profile["future"]!.GetValue<int>());
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        Assert.Null(failure);
    }
    [Fact]
    public void A_narrow_card_puts_its_control_under_its_text_and_a_wide_one_beside_it()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var editor = new SettingsEditor(Load());
                var row = Walk(editor).OfType<System.Windows.Controls.Grid>().First();
                var control = row.Children.OfType<System.Windows.Controls.StackPanel>().Last();
                void Lay(double width)
                {
                    editor.Measure(new System.Windows.Size(width, 5000));
                    editor.Arrange(new System.Windows.Rect(0, 0, width, 5000));
                    editor.UpdateLayout();
                }
                Lay(400);
                Assert.Equal((1, 0), (System.Windows.Controls.Grid.GetRow(control), System.Windows.Controls.Grid.GetColumn(control)));
                Assert.True(double.IsNaN(control.Width));
                Lay(900);
                Assert.Equal((0, 1), (System.Windows.Controls.Grid.GetRow(control), System.Windows.Controls.Grid.GetColumn(control)));
                Assert.False(double.IsNaN(control.Width));
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        Assert.Null(failure);
    }
    [Fact]
    public void MatchesSearch_and_CountSettings_cover_metadata_options_and_groups()
    {
        var form = Load();
        Assert.Equal(14, ModSettingsForm.CountSettings(form.Settings));
        Assert.Equal(0, ModSettingsForm.CountSettings([]));
        var rate = form.Settings.Single(s => s.Name == "rate");
        var mode = form.Settings.Single(s => s.Name == "mode");
        var enabled = form.Settings.Single(s => s.Name == "enabled");
        Assert.True(ModSettingsForm.MatchesSearch(rate, ""));
        Assert.True(ModSettingsForm.MatchesSearch(rate, "   "));
        Assert.True(ModSettingsForm.MatchesSearch(rate, "RATE"));
        Assert.True(ModSettingsForm.MatchesSearch(mode, "first"));
        Assert.True(ModSettingsForm.MatchesSearch(mode, "mode b"));
        Assert.False(ModSettingsForm.MatchesSearch(enabled, "rate"));
        Assert.True(ModSettingsForm.MatchesSearch(enabled, "Включено", s => s == "enabled" ? "Включено" : s));
    }
    [Fact]
    public void Search_uses_literal_tokens_across_original_and_translated_fields()
    {
        var mode = Load().Settings.Single(s => s.Name == "mode") with
        {
            Label = "Mode (v2)", Description = "Per-area", Unit = "points",
            Options = [(JsonValue.Create("a.b+"), "First")]
        };
        static string Translate(string s) => s switch
        {
            "Mode (v2)" => "Режим", "Per-area" => "区域", "points" => "очки", "First" => "Первый", _ => s
        };
        Assert.True(ModSettingsForm.MatchesSearch(mode, null));
        Assert.True(ModSettingsForm.MatchesSearch(mode, "  РЕЖИМ\t区域\u00a0очки  Первый a.b+ (v2)  ", Translate));
        Assert.False(ModSettingsForm.MatchesSearch(mode, "a.b+ missing", Translate));
        Assert.False(ModSettingsForm.MatchesSearch(mode, "a*b", Translate));
        Assert.True(ModSettingsForm.MatchesSearch(mode with { Format = "duration" }, "seconds"));
        Assert.True(ModSettingsForm.MatchesSearch(mode with { Format = "percent" }, "%"));
        Assert.True(ModSettingsForm.MatchesSearch(mode with { Format = "multiplier" }, "×"));
    }

    static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var nested in Walk(child)) yield return nested;
    }
    static void OnSta(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void Editor_search_restores_groups_even_when_advanced_visibility_changes() => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        int edits = 0;
        editor.Edited += () => edits++;
        var bar = editor.Children.OfType<DockPanel>().Single();
        var search = bar.Children.OfType<TextBox>().Single();
        var clear = bar.Children.OfType<Button>().Single();
        var count = bar.Children.OfType<TextBlock>().Single();
        var note = editor.Children.OfType<TextBlock>().Single();
        var advanced = editor.Children.OfType<WrapPanel>().Single().Children.OfType<CheckBox>().Single();
        var group = Walk(editor).OfType<Expander>().Single(e => Equals(e.Header, "advanced"));
        var nested = Walk(group).OfType<Expander>().Single(e => Equals(e.Header, "nested"));
        var rate = editor.Children.OfType<StackPanel>().First(p => Walk(p).OfType<Slider>().Any());
        nested.IsExpanded = false;
        Assert.False(group.IsExpanded);
        Assert.Equal(Visibility.Collapsed, clear.Visibility);

        search.Text = "active";
        Assert.Equal(Visibility.Visible, clear.Visibility);
        Assert.Equal(Visibility.Collapsed, rate.Visibility);
        Assert.Equal(Visibility.Visible, note.Visibility);
        Assert.Contains(L.Text("Show advanced settings"), note.Text);
        advanced.IsChecked = true;
        Assert.True(group.IsExpanded && nested.IsExpanded);
        Assert.Equal(L.Text("{0} matching", 1), count.Text);
        search.Text = "advanced";
        Assert.Equal(L.Text("{0} matching", 2), count.Text);
        search.Text = "nonexistent_setting_xyz";
        Assert.Equal(L.Text("No settings match your search."), note.Text);
        clear.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal("", search.Text);
        Assert.False(group.IsExpanded);
        Assert.False(nested.IsExpanded);
        Assert.Equal(Visibility.Collapsed, clear.Visibility);
        Assert.Equal(Visibility.Visible, rate.Visibility);

        nested.IsExpanded = true;
        search.Text = "delay";
        advanced.IsChecked = false;
        search.Text = "   ";
        advanced.IsChecked = true;
        Assert.False(group.IsExpanded);
        Assert.True(nested.IsExpanded);
        Assert.False(editor.Dirty);
        Assert.Equal(0, edits);
    });

    [Fact]
    public void Expand_all_and_collapse_all_reach_every_group_and_survive_a_search() => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        var tools = editor.Children.OfType<WrapPanel>().Single();
        var buttons = tools.Children.OfType<Button>().ToArray();
        var expand = buttons.Single(b => Equals(b.Content, L.Text("Expand all")));
        var collapse = buttons.Single(b => Equals(b.Content, L.Text("Collapse all")));
        var search = editor.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single();
        var expanders = Walk(editor).OfType<Expander>().ToArray();
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Click(expand);
        Assert.All(expanders, e => Assert.True(e.IsExpanded));
        Click(collapse);
        Assert.All(expanders, e => Assert.False(e.IsExpanded));

        // A search opens what it shows; what is clicked during it is what clearing the search restores.
        var advanced = tools.Children.OfType<CheckBox>().Single();
        advanced.IsChecked = true;
        var matched = expanders.Where(e => Equals(e.Header, "advanced") || Equals(e.Header, "nested")).ToArray();
        Assert.Equal(2, matched.Length);

        Click(expand);
        search.Text = "active";
        Assert.All(matched, e => Assert.True(e.IsExpanded));
        Click(collapse);
        Assert.All(expanders, e => Assert.False(e.IsExpanded));
        search.Text = "";
        Assert.All(expanders, e => Assert.False(e.IsExpanded));

        search.Text = "active";
        Assert.All(matched, e => Assert.True(e.IsExpanded));
        Click(expand);
        Assert.All(expanders, e => Assert.True(e.IsExpanded));
        search.Text = "";
        Assert.All(expanders, e => Assert.True(e.IsExpanded));
        Assert.False(editor.Dirty);
    });

    [Theory]
    [InlineData("active")] // opened by the search
    [InlineData("")] // opened by Expand all
    public void An_edit_keeps_a_group_closed_by_its_header_closed(string query) => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        var tools = editor.Children.OfType<WrapPanel>().Single();
        tools.Children.OfType<CheckBox>().Single().IsChecked = true;
        var nested = Walk(editor).OfType<Expander>().Single(e => Equals(e.Header, "nested"));
        if (query.Length > 0) editor.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single().Text = query;
        else tools.Children.OfType<Button>().Single(b => Equals(b.Content, L.Text("Expand all")))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.True(nested.IsExpanded);

        nested.IsExpanded = false;
        var edited = Walk(nested).OfType<CheckBox>().Single();
        edited.IsChecked = edited.IsChecked != true;
        Assert.True(editor.Dirty);
        Assert.False(nested.IsExpanded);
    });

    [Theory]
    [InlineData("Collapse all", false)]
    [InlineData("Expand all", true)]
    public void Clearing_a_search_restores_the_choice_for_a_group_shown_later(string button, bool expanded) => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        var tools = editor.Children.OfType<WrapPanel>().Single();
        var search = editor.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single();
        var later = Walk(editor).OfType<Expander>().Single(e => Equals(e.Header, "advanced"));
        search.Text = "active";
        tools.Children.OfType<Button>().Single(b => Equals(b.Content, L.Text(button)))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        tools.Children.OfType<CheckBox>().Single().IsChecked = true;
        Assert.Equal(expanded, later.IsExpanded);

        later.IsExpanded = !expanded;
        search.Text = "";
        Assert.Equal(expanded, later.IsExpanded);
    });

    [Fact]
    public void An_edit_during_a_search_keeps_what_was_closed_closed() => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        var tools = editor.Children.OfType<WrapPanel>().Single();
        var collapse = tools.Children.OfType<Button>().Single(b => Equals(b.Content, L.Text("Collapse all")));
        tools.Children.OfType<CheckBox>().Single().IsChecked = true;
        var search = editor.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single();
        var matched = Walk(editor).OfType<Expander>()
            .Where(e => Equals(e.Header, "advanced") || Equals(e.Header, "nested")).ToArray();
        Assert.Equal(2, matched.Length);

        search.Text = "active";
        Assert.All(matched, e => Assert.True(e.IsExpanded));
        collapse.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        // Matching ignores case: this is the same search.
        search.Text = "Active";
        Assert.All(matched, e => Assert.False(e.IsExpanded));
        var edited = Walk(matched[^1]).OfType<CheckBox>().Single();
        edited.IsChecked = edited.IsChecked != true;
        Assert.True(editor.Dirty);
        Assert.All(matched, e => Assert.False(e.IsExpanded));

        // Another query is another search: it opens what it shows, also what shows only later.
        var advanced = tools.Children.OfType<CheckBox>().Single();
        advanced.IsChecked = false;
        search.Text = "activ";
        advanced.IsChecked = true;
        Assert.All(matched, e => Assert.True(e.IsExpanded));

        // So is an earlier query typed again after one that hid them.
        collapse.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        search.Text = "activx";
        search.Text = "activ";
        Assert.All(matched, e => Assert.True(e.IsExpanded));

        // Collapse all closes what the search shows only later too.
        advanced.IsChecked = false;
        search.Text = "active";
        collapse.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        advanced.IsChecked = true;
        Assert.All(matched, e => Assert.False(e.IsExpanded));
    });

    [Fact]
    public void Expand_all_and_collapse_all_follow_added_and_removed_entries() => OnSta(() =>
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "settings.json"), """
            {"version":1,"settings":{"profiles":{"type":"map","default":{},"value":{"type":"group","settings":{"speed":{"type":"number","default":2}}}}}}
            """);
        var editor = new SettingsEditor(ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root, "modules"));
        var tools = editor.Children.OfType<WrapPanel>().Single();
        void Click(string name) => Walk(editor).OfType<Button>().Single(b => Equals(b.Content, L.Text(name)))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Assert.Equal(Visibility.Collapsed, tools.Visibility);
        Click("Add entry");
        Assert.Equal(Visibility.Visible, tools.Visibility);
        Assert.All(tools.Children.OfType<Button>(), b => Assert.Equal(Visibility.Visible, b.Visibility));
        Click("Expand all");
        Assert.All(Walk(editor).OfType<Expander>(), e => Assert.True(e.IsExpanded));
        Click("Remove");
        Assert.Equal(Visibility.Collapsed, tools.Visibility);
    });

    [Fact]
    public void Expand_all_and_collapse_all_come_and_go_beside_the_advanced_switch() => OnSta(() =>
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "settings.json"), """
            {"version":1,"settings":{"extra":{"type":"number","default":1,"advanced":true},
             "profiles":{"type":"map","default":{},"value":{"type":"group","settings":{"speed":{"type":"number","default":2}}}}}}
            """);
        var editor = new SettingsEditor(ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root, "modules"));
        var tools = editor.Children.OfType<WrapPanel>().Single();
        void Click(string name) => Walk(editor).OfType<Button>().Single(b => Equals(b.Content, L.Text(name)))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        void Shown(bool shown)
        {
            Assert.Equal(Visibility.Visible, tools.Visibility);
            Assert.All(tools.Children.OfType<Button>(), b => Assert.Equal(shown ? Visibility.Visible : Visibility.Collapsed, b.Visibility));
            // The gap below the row is the same with and without them.
            Assert.Equal(16, tools.Margin.Bottom + (shown ? tools.Children.OfType<Button>().First().Margin.Bottom : 0));
        }

        Shown(false);
        Click("Add entry");
        Shown(true);
        Click("Remove");
        Shown(false);
    });

    [Fact]
    public void Expand_all_and_collapse_all_count_source_choices_and_reach_what_a_condition_hides() => OnSta(() =>
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "settings.json"), """
            {"version":1,"settings":{"on":{"type":"bool","default":false},
             "a":{"type":"group","settings":{"x":{"type":"number","default":2}}},
             "areas":{"type":"choices","default":[],"source":"area"},
             "hidden":{"type":"group","when":{"on":true},"settings":{"y":{"type":"number","default":2}}}}}
            """);
        var editor = new SettingsEditor(ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root, "modules"));
        var buttons = editor.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
        var expanders = Walk(editor).OfType<Expander>().ToArray();
        Assert.Equal(3, expanders.Length);
        Assert.Equal(Visibility.Collapsed, ((StackPanel)((FrameworkElement)expanders[2].Parent).Parent).Visibility);
        // One group and the source-based choices are the two that can be opened.
        Assert.All(buttons, b => Assert.Equal(Visibility.Visible, b.Visibility));
        foreach (bool expanded in new[] { true, false })
        {
            buttons.Single(b => Equals(b.Content, L.Text(expanded ? "Expand all" : "Collapse all")))
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.All(expanders, e => Assert.Equal(expanded, e.IsExpanded));
        }
    });

    [Fact]
    public void Collapse_all_inside_league_settings_leaves_them_open() => OnSta(() =>
    {
        var editor = new SettingsEditor(Load());
        var settings = new StackPanel();
        settings.Children.Add(editor);
        var tab = new GameSystemsTab();
        var league = tab.LeagueSettings(settings);
        // What the tab shows after a refresh or for another league: a new expander, as this one was left.
        bool Reopens() => tab.LeagueSettings(new StackPanel()).IsExpanded;
        void Click(string name) => editor.Children.OfType<WrapPanel>().Single().Children.OfType<Button>()
            .Single(b => Equals(b.Content, L.Text(name)))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Click("Expand all");
        Assert.False(Reopens());
        league.IsExpanded = true;
        Assert.True(Reopens());
        Click("Collapse all");
        Assert.True(Reopens());
        league.IsExpanded = false;
        Assert.False(Reopens());
    });

    [Fact]
    public void Expand_all_and_collapse_all_show_only_with_something_to_open() => OnSta(() =>
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "settings.json"), """
            {"version":1,"settings":{"on":{"type":"bool","default":true},
             "a":{"type":"group","advanced":true,"when":{"on":true},"settings":{"x":{"type":"number","default":2}}},
             "b":{"type":"group","advanced":true,"settings":{"y":{"type":"number","default":2}}}}}
            """);
        var editor = new SettingsEditor(ModSettingsForm.Load("example", Path.Combine(_root, "settings.json"), _root, "modules"));
        var tools = editor.Children.OfType<WrapPanel>().Single();
        var advanced = tools.Children.OfType<CheckBox>().Single();
        void Shown(bool shown) => Assert.All(tools.Children.OfType<Button>(),
            b => Assert.Equal(shown ? Visibility.Visible : Visibility.Collapsed, b.Visibility));

        Shown(false);
        Assert.Equal(Visibility.Visible, tools.Visibility);
        advanced.IsChecked = true;
        Shown(true);
        var search = editor.Children.OfType<DockPanel>().Single().Children.OfType<TextBox>().Single();
        search.Text = "nothing";
        Shown(true);
        search.Text = "";
        var on = Walk(editor).OfType<CheckBox>().Single(c => !ReferenceEquals(c, advanced));
        on.IsChecked = false;
        Shown(false);
    });

    [Fact]
    public void Search_respects_conditions_and_keeps_hidden_edits_for_save_and_reset() => OnSta(() =>
    {
        var editor = new SettingsEditor(Load("""{"enabled":false,"advanced":{"delay":6,"future":42},"profiles":{"Player":{"enabled":false,"speed":3}}}"""));
        var search = Walk(editor).OfType<TextBox>().First();
        var note = editor.Children.OfType<TextBlock>().Single();
        search.Text = "delay";
        Assert.Equal(L.Text("No settings match your search."), note.Text);
        search.Text = "speed";
        Assert.Equal(Visibility.Visible, note.Visibility);
        search.Text = "profiles";
        var profiles = Walk(editor).OfType<Expander>().Single(e => Equals(e.Header, "profiles"));
        Assert.True(profiles.IsExpanded);
        Walk(profiles).OfType<CheckBox>().Single().IsChecked = true;
        search.Text = "speed";
        Assert.Equal(Visibility.Collapsed, note.Visibility);
        Walk(profiles).OfType<Slider>().Single().Value = 4;
        search.Text = "rate";
        Assert.True(editor.Dirty);
        var saved = editor.Values();
        Assert.Equal(4, saved["profiles"]!["Player"]!["speed"]!.GetValue<double>());
        Assert.Equal(6, saved["advanced"]!["delay"]!.GetValue<int>());
        Assert.False(saved["enabled"]!.GetValue<bool>());
        var reset = editor.Values(defaults: true);
        Assert.Null(reset["profiles"]);
        Assert.Null(reset["advanced"]!["delay"]);
        Assert.Equal(42, reset["advanced"]!["future"]!.GetValue<int>());
    });
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
