using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Core.LootFilter;

/// <summary>A heading between rules in a section's list. <see cref="Text"/> stays the canonical English source;
/// <see cref="DisplayText"/> is what the window shows in the current language.</summary>
public sealed record EditorHeading(string Text, string? Display = null)
{
    /// <summary>Localizes each " › "-separated segment; a caller with an already formatted message passes <see cref="Display"/>.</summary>
    public string DisplayText => Display ?? L.TextPath(Text);
}

/// <summary>An entry of the editor's left list: one section of a chapter, with its headings and rules in order.</summary>
public sealed record EditorSection(string Chapter, string Title, IReadOnlyList<object> Rows)
{
    public string DisplayChapter => L.Text(Chapter);
    public string DisplayTitle => L.Text(Title);
}

/// <summary>An item and what the filter does with it. <see cref="Rule"/> is the rule that decides it, null when that is one the
/// editor does not show; <see cref="Why"/> says so in words.</summary>
public sealed record EditorDrop(SimItem Item, bool Hidden, FilterLook Look, EditorRule? Rule, string Why)
{
    /// <summary>The label's colour: the filter's, else the game's own for such an item.</summary>
    public FilterColor Text => Look.Text ?? Item switch
    {
        { Rarity: "Unique" } => new(175, 96, 37), { Rarity: "Rare" } => new(255, 255, 119), { Rarity: "Magic" } => new(136, 136, 255),
        { Class: "Divination Cards" } => new(14, 186, 255), _ when Item.Class.Contains("Currency", StringComparison.Ordinal) => new(170, 158, 130),
        _ when Item.Class.Contains("Gems", StringComparison.Ordinal) => new(27, 162, 155), _ => new(200, 200, 200),
    };
    public string Label => Item.StackSize > 1 ? $"{Item.StackSize}x {L.Text(Item.BaseType)}" : L.Text(Item.BaseType);
}

/// <summary>An item the player copied in game: its facts, notes, the rules it passes and those that cannot be told.</summary>
public sealed record EditorItem(EditorDrop Drop, string Facts, IReadOnlyList<string> Notes, IReadOnlyList<(string Text, EditorRule? Rule)> Chain, IReadOnlyList<EditorRule> Unsure);

/// <summary>What Save to game or an import did: the file written, or the filter opened.</summary>
public sealed record EditorResult(string? File, int Changes, IReadOnlyList<string> Removed, int Disabled, IReadOnlyList<string> MissingSounds, IReadOnlyList<string> ModProblems);

/// <summary>
/// The loot filter editor without its window: the player's filters, the open one's sections and rules, and what can be done with
/// them. A window calls it on its own thread and binds to what it returns; reading, parsing and matching run off that thread.
/// </summary>
public sealed partial class FilterEditor
{
    readonly HttpClient _http;
    readonly Func<string?> _checkout;
    readonly Func<string> _game;
    readonly string _data;
    readonly FilterLibrary _library;
    // Sounds wait for a download and a decoder, and share nothing with the filter.
    readonly SemaphoreSlim _gate = new(1, 1), _sounds = new(1, 1);
    // The newest edit of each filter on disk: an older save that comes late is left out.
    readonly Dictionary<string, long> _onDisk = [];
    readonly Dictionary<string, string> _bases = [];
    IReadOnlyList<OptionChapter>? _chapters;
    ItemCatalog? _catalog;
    (string? Checkout, ClientItemNames Names)? _names;
    (string Key, FilterDocument Filter)? _prepared, _applied;
    Dictionary<string, EditorRule> _byId = [], _byKey = [];
    string[]? _itemNames;
    string _itemNamesFor = "";
    long _edits, _saved;

    /// <param name="gameFolder">Where the game looks for .filter files (Documents\My Games\Path of Exile), asked each time.</param>
    /// <param name="dataFolder">Waypoint's own folder for the player's filters, the downloads and the decoded sounds.</param>
    /// <param name="checkout">The LocalExile checkout Waypoint runs, asked each time: its client's item names and sounds, and
    /// its mods' loot-filter.json files (<see cref="ModFilters"/>).</param>
    public FilterEditor(Func<string> gameFolder, string dataFolder, HttpClient http, Func<string?> checkout)
    {
        (_game, _data, _http, _checkout) = (gameFolder, dataFolder, http, checkout);
        _library = new FilterLibrary(Path.Combine(dataFolder, "filters"));
    }

    public string GameFolder => _game();
    public string Id { get; private set; } = "";
    public FilterCustomization Custom { get; private set; } = new();
    /// <summary>The player's filters: id and name.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Filters { get; private set; } = [];
    public IReadOnlyList<EditorSection> Sections { get; private set; } = [];
    public IReadOnlyList<EditorRule> Rules { get; private set; } = [];
    public IReadOnlyList<string> ModProblems { get; private set; } = [];
    public IReadOnlyList<string> SoundFiles { get; private set; } = [];
    public bool Unsaved => _edits != _saved;

    /// <summary>The open filter changed; the window saves a little later (<see cref="SaveAsync"/>).</summary>
    public event Action? Changed;

    internal void Touch()
    {
        if (Id.Length == 0) return;
        _edits++;
        Changed?.Invoke();
    }

    /// <summary>The player changed something of the filter itself: its name, own rules, beams.</summary>
    public void Edited() => Touch();

    /// <summary>The file a filter is written to: named so the player tells it apart from retail's, which share the folder.</summary>
    public static string OutputName(string name)
    {
        var clean = new string(name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray()).Trim();
        return $"LocalExile - {(clean.Length > 0 ? clean : "filter")}.filter";
    }

    // ---- The player's filters --------------------------------------------------------------------------------------

    /// <summary>Opens a filter, the first without an id (made when there is none). Nothing of the open one changes unless it
    /// could be opened whole.</summary>
    public Task OpenAsync(string? id = null, CancellationToken stop = default) => OpenAsync(id, null, stop: stop);

    async Task OpenAsync(string? id, string? strictness, string? delete = null, CancellationToken stop = default)
    {
        await SaveAsync();
        var loaded = await Background(() => LoadAsync(id, strictness, delete, stop), stop);
        (Id, Custom, Filters, ModProblems, SoundFiles) = (loaded.Id, loaded.Custom, loaded.Filters, loaded.Problems, loaded.Sounds);
        _saved = _edits;
        (Sections, Rules, _byId, _byKey) = loaded.Built;
    }

    sealed record Loaded(string Id, FilterCustomization Custom, IReadOnlyList<KeyValuePair<string, string>> Filters, (string Key, FilterDocument Filter) Prepared,
        BuiltRules Built, List<string> Problems, List<string> Sounds);

    sealed record BuiltRules(IReadOnlyList<EditorSection> Sections, IReadOnlyList<EditorRule> Rules, Dictionary<string, EditorRule> ById, Dictionary<string, EditorRule> ByKey);

    async Task<Loaded> LoadAsync(string? id, string? strictness, string? delete, CancellationToken stop)
    {
        id ??= _library.Names().FirstOrDefault().Key ?? _library.Save(null, new FilterCustomization(), Written);
        var custom = _library.Read(id) ?? throw new InvalidDataException(L.Text("This filter is gone."));
        if (strictness is not null) custom.Strictness = strictness;
        if (!FilterSources.Strictness.Any(s => s.Id == custom.Strictness)) custom.Strictness = new FilterCustomization().Strictness;
        var (mods, problems) = Mods();
        try
        {
            (_prepared, _applied) = (null, null);
            var prepared = await PreparedAsync(custom.Strictness, mods, problems, stop);
            var chapters = await ChaptersAsync(mods, stop);
            await CatalogAsync(stop);
            stop.ThrowIfCancellationRequested();
            if (strictness is not null) _library.Save(id, custom, Written);
            if (delete is not null) _library.Delete(delete);
            // The rules are made here, off the window's thread; nothing has them yet.
            return new Loaded(id, custom, _library.Names(), prepared, Build(prepared.Filter, chapters), problems, CustomSounds.In(GameFolder));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw DownloadFailed(e);
        }
    }

    static IOException DownloadFailed(Exception e) =>
        new(L.Text("The base filter could not be downloaded; it is needed once. Check the connection and try again. ({0})", e.Message), e);

    /// <summary>The open filter at another strictness: the changes apply to each.</summary>
    public Task SetStrictnessAsync(string strictness, CancellationToken stop = default) => OpenAsync(Id.Length > 0 ? Id : null, strictness, stop: stop);

    public async Task RenameAsync(string name)
    {
        if (Id.Length == 0 || name.Trim().Length == 0 || name.Trim() == Custom.Name) return;
        Custom.Name = name.Trim();
        Touch();
        await SaveAsync();
        Filters = await Background(() => Task.FromResult(_library.Names()));
    }

    public async Task NewAsync(bool copy, CancellationToken stop = default)
    {
        await SaveAsync();
        var filter = copy ? Snapshot() : new FilterCustomization();
        string id = await Background(() => Task.FromResult(_library.Save(null, filter, Written)), stop);
        try { await OpenAsync(id, stop); }
        catch { _library.Delete(id); throw; }
    }

    /// <summary>Deletes the open filter and opens another, or leaves everything as it is when either fails. Its copy in the
    /// game's folder stays.</summary>
    public async Task DeleteAsync(CancellationToken stop = default)
    {
        if (Filters.FirstOrDefault(f => f.Key != Id).Key is { } next) await OpenAsync(next, null, delete: Id, stop: stop);
    }

    /// <summary>Saves the open filter when it has changes. A name another filter has gets a number.</summary>
    public async Task SaveAsync()
    {
        if (!Unsaved) return;
        var (id, edits, filter) = (Id, _edits, Snapshot());
        await Task.Run(() => Save(id, edits, filter));
        if (id != Id) return;
        Custom.Name = filter.Name;
        _saved = edits;
    }

    /// <summary>Saves before the window goes, waiting for nothing but the file.</summary>
    public void SaveNow()
    {
        if (!Unsaved) return;
        Save(Id, _edits, Custom);
        _saved = _edits;
    }

    void Save(string id, long edits, FilterCustomization filter)
    {
        lock (_onDisk)
        {
            if (_onDisk.GetValueOrDefault(id, -1) >= edits) return;
            _library.Save(id, filter, Written);
            _onDisk[id] = edits;
        }
    }

    FilterCustomization Snapshot() => Custom.Copy();
    bool Written(string file) => File.Exists(Path.Combine(GameFolder, file));

    /// <summary>One thing at a time off the window's thread: the caches and the files are not for two.</summary>
    Task<T> Background<T>(Func<Task<T>> work, CancellationToken stop = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(stop);
        try { return await work(); }
        finally { _gate.Release(); }
    }, stop);

    // ---- Sections and rules ----------------------------------------------------------------------------------------

    BuiltRules Build(FilterDocument prepared, IReadOnlyList<OptionChapter> chapters)
    {
        var blocks = prepared.ByKey();
        var sections = new List<EditorSection>();
        var rules = new List<EditorRule>();
        foreach (var chapter in chapters)
            foreach (var section in chapter.Children.OfType<OptionSection>())
            {
                var rows = new List<object>();
                Walk(section, section.Children, $"{chapter.Title} › {section.Title}", "");
                if (rows.Count > 0) sections.Add(new EditorSection(chapter.Title, section.Title, rows));

                void Walk(OptionSection scope, IReadOnlyList<OptionNode> nodes, string path, string heading)
                {
                    string pending = heading;
                    foreach (var node in nodes)
                        switch (node)
                        {
                            case OptionText { Kind: "Title" } t: pending = heading.Length > 0 ? $"{heading} › {t.Text}" : t.Text; break;
                            case OptionSection s: Walk(s, s.Children, $"{path} › {s.Title}", heading.Length > 0 ? $"{heading} › {s.Title}" : s.Title); break;
                            case OptionRule r when blocks.TryGetValue(r.Key, out var block):
                                if (pending.Length > 0) rows.Add(new EditorHeading(pending));
                                pending = "";
                                var rule = new EditorRule(this, r, block) { Path = path, Section = scope };
                                rows.Add(rule);
                                rules.Add(rule);
                                break;
                        }
                }
            }
        return new BuiltRules(sections, rules, rules.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First()),
            rules.GroupBy(r => r.Option.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase));
    }

    public EditorRule? Rule(string? id) => id is not null ? _byId.GetValueOrDefault(id) : null;
    public EditorSection? SectionOf(EditorRule rule) => Sections.FirstOrDefault(s => s.Rows.Contains(rule));

    /// <summary>The rules whose title, place, description or items hold every word, under headings of where they are.</summary>
    public IReadOnlyList<object> Search(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rows = new List<object>();
        string? path = null;
        foreach (var rule in Rules.Where(r => words.All(w => r.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
            || r.CanonicalTitle.Contains(w, StringComparison.OrdinalIgnoreCase) || r.Path.Contains(w, StringComparison.OrdinalIgnoreCase)
            || L.TextPath(r.Path).Contains(w, StringComparison.OrdinalIgnoreCase)
            || r.Id.Contains(w, StringComparison.OrdinalIgnoreCase) || r.Description?.Contains(w, StringComparison.OrdinalIgnoreCase) == true
            || r.Option.Description?.Contains(w, StringComparison.OrdinalIgnoreCase) == true
            || r.Items.Any(i => i.Contains(w, StringComparison.OrdinalIgnoreCase) || L.Text(i).Contains(w, StringComparison.OrdinalIgnoreCase)))))
        {
            if (rule.Path != path) rows.Add(new EditorHeading(path = rule.Path));
            rows.Add(rule);
        }
        return rows;
    }

    // ---- Item names ------------------------------------------------------------------------------------------------

    /// <summary>Every name a tier list can hold: the client's items and the mods' own, or what the base filter lists there.</summary>
    string[] NamesFor(EditorRule rule)
    {
        if (rule.Option.TierStat != "BaseType")
            return [.. Rules.Where(r => r.Option.TierList == rule.Option.TierList).SelectMany(r => r.BaseItems).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (_itemNames is null || _itemNamesFor != Id)
            (_itemNames, _itemNamesFor) = ([.. (_names?.Names.All(FilterNames.BaseType) ?? []).Concat(_names?.Names.Read == true ? [] : _catalog?.ByName.Keys ?? [])
                .Concat(Rules.Where(r => r.Option.TierStat == "BaseType").SelectMany(r => r.BaseItems)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)], Id);
        return _itemNames;
    }

    /// <summary>The first names that fit what is typed, in English or in the player's language: those that start with it,
    /// then those that hold it. Returns canonical English names.</summary>
    public IReadOnlyList<string> Suggest(EditorRule rule, string text, int count = 8)
    {
        text = text.Trim();
        if (text.Length == 0) return [];
        var names = NamesFor(rule);
        bool Starts(string n) => n.StartsWith(text, StringComparison.OrdinalIgnoreCase)
            || L.Text(n).StartsWith(text, StringComparison.OrdinalIgnoreCase);
        bool Fits(string n) => n.Contains(text, StringComparison.OrdinalIgnoreCase)
            || L.Text(n).Contains(text, StringComparison.OrdinalIgnoreCase);
        return [.. names.Where(Starts).OrderBy(n => n.Length)
            .Concat(names.Where(n => !Starts(n) && Fits(n))).Take(count)];
    }

    /// <summary>The item as the game spells it, or why it cannot be added.</summary>
    public (string? Item, string? Problem) Check(EditorRule rule, string text)
    {
        text = text.Trim();
        var names = NamesFor(rule);
        if (names.FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } exact) return (exact, null);
        // A shown name may be typed straight in; reverse it to a canonical English name in this rule's list.
        foreach (var canonical in L.Sources(text))
            if (canonical != text && names.FirstOrDefault(n => n.Equals(canonical, StringComparison.OrdinalIgnoreCase)) is { } reverse)
                return (reverse, null);
        if (rule.Option.TierStat == "SocketGroup" && SocketGroup().IsMatch(text)) return (text.ToUpperInvariant(), null);
        if (rule.Option.TierStat == "BaseType" && !rule.Option.TierFlags.Contains('O') && _names?.Names is { Read: true } known && known.Has(FilterNames.BaseType, text, false)) return (text, null);
        string problem = L.Text("The game has no item called \"{0}\".", text);
        var near = names.Where(n => Math.Abs(n.Length - text.Length) <= 4).Select(n => (Name: n, By: Distance(n.ToLowerInvariant(), text.ToLowerInvariant()))).OrderBy(n => n.By).FirstOrDefault();
        return (null, near.Name is not null && near.By <= 4 ? problem + " " + L.Text("Did you mean {0}?", near.Name) : problem);
    }

    static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int corner = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
                (corner, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[^1];
    }

    // ---- What the filter does with items ---------------------------------------------------------------------------

    /// <summary>A preset's sample of drops ("currency", "mixed" …) run through the filter as it is now.</summary>
    public Task<IReadOnlyList<EditorDrop>> PreviewAsync(string preset, int count, int areaLevel, int seed)
    {
        var custom = Snapshot();
        return Drops(custom, areaLevel, (prepared, catalog) => DropSimulation.Generate(preset, Math.Clamp(count, 1, 100), areaLevel, seed, prepared, catalog));
    }

    /// <summary>The items whose names hold the text, each as a plain drop, with the rule that decides it.</summary>
    public Task<IReadOnlyList<EditorDrop>> LookupAsync(string text, int areaLevel)
    {
        text = text.Trim();
        if (text.Length == 0) return Task.FromResult<IReadOnlyList<EditorDrop>>([]);
        var custom = Snapshot();
        return Drops(custom, areaLevel, (_, catalog) => DropSimulation.Named(catalog.ByName.Values
            .Where(i => i.BaseType.Contains(text, StringComparison.OrdinalIgnoreCase) || L.Text(i.BaseType).Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.BaseType.StartsWith(text, StringComparison.OrdinalIgnoreCase)
                || L.Text(i.BaseType).StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(i => i.BaseType.Length).Take(6).Select(i => i.BaseType), areaLevel, catalog));
    }

    async Task<IReadOnlyList<EditorDrop>> Drops(FilterCustomization custom, int areaLevel, Func<FilterDocument, ItemCatalog, IEnumerable<SimItem>> sample)
    {
        var (rules, edit) = (_byKey, Edit);
        return await Background(async () =>
        {
            var mods = Mods().Mods;
            var catalog = ModFilters.Catalog(await CatalogAsync(), mods);
            var filter = await AppliedAsync(custom, edit, mods);
            var items = sample((await PreparedAsync(custom.Strictness, mods, [])).Filter, catalog).ToList();
            return (IReadOnlyList<EditorDrop>)[.. items.Select(i => Drop(i, FilterMatcher.Match(filter, i, areaLevel), rules))];
        });
    }

    static EditorDrop Drop(SimItem item, FilterMatch match, Dictionary<string, EditorRule> rules)
    {
        var decider = match.Rules.LastOrDefault();
        var rule = RuleOf(decider, rules);
        bool hidden = match.Visibility == "Hide";
        string why = rule is not null ? L.Text(hidden ? "Hide" : "Show") + ": " + rule.Title
            : decider is null ? L.Text("No rule matches it; the game shows it plainly.")
            : L.Text(hidden ? "Hide" : "Show") + ": " + L.Text("Decided by a rule the editor does not show: {0}", Describe(decider));
        return new EditorDrop(item, hidden, FilterLook.Of(k => match.Actions.GetValueOrDefault(k)), rule, why);
    }

    static EditorRule? RuleOf(FilterBlock? block, Dictionary<string, EditorRule> rules) => block?.Key is { } k ? rules.GetValueOrDefault(k) : null;
    static string Describe(FilterBlock block) => block.Key?.Replace(';', ' ') ?? block.HeaderRest.TrimStart('#', ' ');

    /// <summary>An item the player copied in game (Ctrl+C): what the editor read from it and what the filter does with it.</summary>
    public async Task<EditorItem> IdentifyAsync(string text, int areaLevel)
    {
        if (!ItemText.Looks(text)) throw new InvalidDataException(L.Text("An item copied in game starts with \"Item Class:\"; this text does not."));
        var custom = Snapshot();
        var (rules, edit) = (_byKey, Edit);
        return await Background(async () =>
        {
            var mods = Mods().Mods;
            var read = ItemText.Parse(text, ModFilters.Catalog(await CatalogAsync(), mods));
            var item = read.Item;
            var match = FilterMatcher.Match(await AppliedAsync(custom, edit, mods), item, areaLevel);
            var facts = new List<string> { L.Text(item.Class), L.Text(item.Rarity) };
            if (item.ItemLevel > 1) facts.Add(L.Text("Item level {0}", item.ItemLevel));
            if (item.StackSize > 1) facts.Add(L.Text("Stack {0}", item.StackSize));
            if (item.Quality > 0) facts.Add(L.Text("Quality {0}", item.Quality));
            if (item.MapTier > 0) facts.Add(L.Text("Map tier {0}", item.MapTier));
            if (item.GemLevel > 0) facts.Add(L.Text("Gem level {0}", item.GemLevel));
            if (item.SocketGroups.Count > 0) facts.Add(L.Text("Sockets {0}", string.Join(" ", item.SocketGroups)));
            if (!item.Identified) facts.Add(L.Text("Unidentified"));
            if (item.Corrupted) facts.Add(L.Text("Corrupted"));
            if (item.Mirrored) facts.Add(L.Text("Mirrored"));
            facts.AddRange(item.Influences.Select(s => L.Text(s)));
            facts.AddRange(item.Flags.Select(s => L.Text(s)));
            if (item.ExplicitMods.Count > 0) facts.Add(L.Text("Mods: {0}", string.Join(", ", item.ExplicitMods)));
            return new EditorItem(Drop(item, match, rules), (read.Name is { } name ? name + ", " : "") + L.Text(item.BaseType) + ": " + string.Join(" · ", facts),
                [.. read.Notes.Select(n => n.Arg is null ? L.Text(n.Text) : L.Text(n.Text, n.Arg))],
                [.. match.Rules.Select(b => ((RuleOf(b, rules)?.Title ?? Describe(b)) + ": " + (b.Find("Continue") is not null ? L.Text("continues") : L.Text(b.Action == "Hide" ? "Hide" : "Show")), RuleOf(b, rules)))],
                [.. match.Unsure.Select(b => RuleOf(b, rules)).OfType<EditorRule>().Distinct()]);
        });
    }

    // ---- Sounds ----------------------------------------------------------------------------------------------------

    /// <summary>The file that plays a game sound, decoded from the client's bank the first time.</summary>
    public async Task<string?> SoundAsync(string id)
    {
        if (FilterSounds.Sample(id) is not { } sample) return null;
        string folder = await Task.Run(async () =>
        {
            await _sounds.WaitAsync();
            try
            {
                return _checkout() is { Length: > 0 } checkout ? await FilterSounds.FolderAsync(_http, Path.Combine(checkout, "Client"), _data)
                    : throw new InvalidOperationException(L.Text("Waypoint has no LocalExile checkout with a client yet."));
            }
            finally { _sounds.Release(); }
        });
        string file = Path.Combine(folder, sample + ".wav");
        return File.Exists(file) ? file : null;
    }

    /// <summary>A sound file of the player's own, when it is there.</summary>
    public string? OwnSound(string name) => CustomSounds.In(GameFolder).FirstOrDefault(f => f.Equals(name.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)) is { } file ? Path.Combine(GameFolder, file) : null;

    public async Task ReadSoundsAsync() => SoundFiles = await Task.Run(() => CustomSounds.In(GameFolder));

    // ---- Writing and importing -------------------------------------------------------------------------------------

    /// <summary>Writes the filter into the game's folder: a fresh copy of the base filter with the mods' parts and the player's
    /// changes. The rules other mods wrote into the file themselves, between their marker lines, stay at its top. A filter the
    /// client would refuse is not written, and the one before stays.</summary>
    public async Task<EditorResult> WriteAsync()
    {
        if (Id.Length == 0) throw new InvalidOperationException(L.Text("No filter is open."));
        await SaveAsync();
        var custom = Snapshot();
        return await Background(async () =>
        {
            var (mods, problems) = Mods();
            if (await ProblemsAsync(custom) is { Count: > 0 } refused)
                throw new InvalidDataException(L.Text("Not saved to the game: it would refuse the filter. Fix this first.") + " " + string.Join(" ", refused));
            var (filter, left) = await ApplyAsync(custom, mods);
            string file = Path.Combine(GameFolder, OutputName(custom.Name));
            if (File.Exists(file))
                filter.Parts.InsertRange(0, ModFilters.Foreign(await File.ReadAllTextAsync(file), mods.Select(m => m.ModId)).Select(l => new FilterText(l)));
            var sounds = CustomSounds.MakeOptional(filter, GameFolder);
            await WriteFileAsync(file, filter.ToString());
            return new EditorResult(file, 0, left, 0, sounds, problems);
        });
    }

    /// <summary>The player's other filters, for Import: those in the game's folder and the ones synced to their account.</summary>
    public Task<List<KeyValuePair<string, string>>> FilesAsync() => Background(() =>
    {
        var files = new List<FileInfo>();
        var folder = new DirectoryInfo(GameFolder);
        if (folder.Exists) files.AddRange(folder.EnumerateFiles("*.filter").Where(f => !f.Name.StartsWith("LocalExile - ", StringComparison.OrdinalIgnoreCase)));
        var online = new DirectoryInfo(Path.Combine(GameFolder, "OnlineFilters"));
        if (online.Exists) files.AddRange(online.EnumerateFiles());
        return Task.FromResult(files.OrderByDescending(f => f.LastWriteTimeUtc).Select(f => KeyValuePair.Create(f.FullName, NameOf(f.FullName))).ToList());
    });

    /// <summary>A filter's name: a synced one's file has an id for a name, and its own in its "#name:" header line.</summary>
    static string NameOf(string path) =>
        Path.GetFileName(Path.GetDirectoryName(path)) == "OnlineFilters" && File.ReadLines(path).Take(12).FirstOrDefault(l => l.StartsWith("#name:", StringComparison.Ordinal)) is { } line
            ? line[6..].Trim() : Path.GetFileNameWithoutExtension(path);

    /// <summary>
    /// A filter made elsewhere. One with NeverSink's tags opens as a filter of the editor's own. With <paramref name="convert"/>,
    /// or without the tags, a copy the client loads goes straight into the game's folder.
    /// </summary>
    public async Task<EditorResult> ImportAsync(string path, bool convert, CancellationToken stop = default)
    {
        await SaveAsync();
        var (id, result) = await Background(async () =>
        {
            string name = NameOf(path), text = await File.ReadAllTextAsync(path, stop);
            // A synced filter starts with its own "#key:value" lines, which would make the copy look synced too.
            if (text.StartsWith("#Online Item Filter", StringComparison.Ordinal))
                text = string.Join('\n', text.Split('\n').Skip(1).SkipWhile(l => SyncedHeader().IsMatch(l)));
            var theirs = FilterDocument.Parse(text);
            if (!theirs.Blocks.Any()) throw new InvalidDataException(L.Text("This file is not a loot filter."));
            try
            {
                var names = await NamesAsync(stop);
                if (!names.Read) throw new InvalidOperationException(L.Text("Waypoint has no LocalExile folder with the client's item names yet, so it cannot check another filter."));
                if (!convert && theirs.ByKey().Count >= 100)
                {
                    string strictness = FilterImport.Strictness(text);
                    var @base = FilterDocument.Parse(await BaseAsync(strictness, stop));
                    if (FilterImport.Opens(theirs, @base))
                    {
                        var filter = FilterImport.Read(theirs, @base, OptionFile.Rules(await ChaptersAsync([], stop)), names);
                        (filter.Name, filter.Strictness) = (name.Length > 0 ? name : filter.Name, strictness);
                        stop.ThrowIfCancellationRequested();
                        return ((string?)_library.Save(null, filter, Written), new EditorResult(null, filter.Rules.Count, [], 0, [], []));
                    }
                }
                var converted = FilterConverter.Convert(text, names);
                stop.ThrowIfCancellationRequested();
                if (converted.DisabledRules * 4 > theirs.Blocks.Count())
                    throw new InvalidDataException(L.Text("Most of this filter is for things this client does not have. It may be a Path of Exile 2 filter."));
                string target = Path.Combine(GameFolder, OutputName(name));
                for (int n = 2; File.Exists(target); n++) target = Path.Combine(GameFolder, OutputName($"{name} {n}"));
                var document = FilterDocument.Parse(converted.Text);
                LegacyItems.KeepShown(document, names);
                var sounds = CustomSounds.MakeOptional(document, GameFolder);
                await WriteFileAsync(target, document.ToString());
                return (null, new EditorResult(target, 0, [.. converted.Removed], converted.DisabledRules, sounds, []));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                throw DownloadFailed(e);
            }
        }, stop);
        if (id is not null)
            try { await OpenAsync(id, stop); }
            catch { _library.Delete(id); throw; }
        return result;
    }

    static async Task WriteFileAsync(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false));
        File.Move(temp, file, overwrite: true);
    }

    // ---- The base filter with everything over it; on the background thread --------------------------------------------

    async Task<string> BaseAsync(string strictness, CancellationToken stop = default) =>
        _bases.TryGetValue(strictness, out string? text) ? text : _bases[strictness] = await FilterSources.ReadAsync(_http, FilterSources.For(strictness), _data, stop);

    async Task<IReadOnlyList<OptionChapter>> ChaptersAsync(IReadOnlyList<ModFilter> mods, CancellationToken stop = default)
    {
        _chapters ??= OptionFile.Parse(await FilterSources.ReadAsync(_http, FilterSources.Options, _data, stop));
        return ModFilters.Chapter(mods, L.Text("Mods")) is { } chapter ? [.. _chapters, chapter] : _chapters;
    }

    async Task<ItemCatalog> CatalogAsync(CancellationToken stop = default) => _catalog ??= ItemCatalog.Parse(await FilterSources.ReadAsync(_http, FilterSources.BaseTypes, _data, stop));

    async Task<ClientItemNames> NamesAsync(CancellationToken stop = default)
    {
        string? checkout = _checkout();
        if (_names is null || _names.Value.Checkout != checkout)
        {
            var catalog = await CatalogAsync(stop);
            stop.ThrowIfCancellationRequested();
            _names = (checkout, ClientItemNames.Load(checkout, [.. catalog.ByName.Keys]));
        }
        return _names.Value.Names;
    }

    /// <summary>The mods the checkout has on that have a loot-filter.json, and what is wrong with the others.</summary>
    (List<ModFilter> Mods, List<string> Problems) Mods()
    {
        var problems = new List<string>();
        return (ModFilters.Read(_checkout(), problems), problems);
    }

    /// <summary>NeverSink's filter at a strictness with the mods' rules and items: what the player's changes apply to. Made for
    /// 3.29, it fits that client as it is; for another, what that lacks goes first.</summary>
    async Task<(string Key, FilterDocument Filter)> PreparedAsync(string strictness, IReadOnlyList<ModFilter> mods, List<string> problems, CancellationToken stop = default)
    {
        var names = await NamesAsync(stop);
        string key = strictness + "\n" + _checkout() + "\n" + JsonSerializer.Serialize(mods);
        if (_prepared is { } ready && ready.Key == key) return ready;
        var filter = FilterDocument.Parse(FilterConverter.Convert(await BaseAsync(strictness, stop), names).Text);
        ModFilters.Apply(filter, mods, problems);
        return (_prepared = (key, filter)).Value;
    }

    /// <summary>Which state of which filter: every edit has a number of its own.</summary>
    string Edit => $"{Id} {_edits} {Custom.Strictness}\n";

    async Task<FilterDocument> AppliedAsync(FilterCustomization custom, string edit, IReadOnlyList<ModFilter> mods)
    {
        string key = edit + JsonSerializer.Serialize(mods);
        if (_applied?.Key != key) _applied = (key, (await ApplyAsync(custom, mods)).Filter);
        return _applied.Value.Filter;
    }

    /// <summary>The whole filter, and what was left out of it because this game does not have it.</summary>
    async Task<(FilterDocument Filter, List<string> Left)> ApplyAsync(FilterCustomization custom, IReadOnlyList<ModFilter> mods)
    {
        var names = await NamesAsync();
        var rules = OptionFile.Rules(await ChaptersAsync(mods)).ToList();
        var modItems = mods.SelectMany(m => m.Items).Select(i => i.BaseType).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.Where(r => r.TierStat == "BaseType").DistinctBy(r => r.Id))
            if (custom.Rules.TryGetValue(rule.Id, out var change) && change.Items is { } items)
                foreach (string item in items.Where(i => !modItems.Contains(i) && !names.Has(FilterNames.BaseType, i, rule.TierFlags.Contains('O'))).ToList())
                {
                    items.Remove(item);
                    left.Add(item);
                }
        var filter = (await PreparedAsync(custom.Strictness, mods, [])).Filter.Copy();
        var skipped = custom.ApplyTo(filter, rules);
        ModFilters.Restore(filter, mods);
        LegacyItems.KeepShown(filter, names);
        return (filter, [.. skipped, .. left]);
    }

    /// <summary>What in the player's own rules the client would refuse the whole filter over, in words; empty when it loads.</summary>
    async Task<List<string>> ProblemsAsync(FilterCustomization custom)
    {
        var names = await NamesAsync();
        var problems = new List<string>();
        for (int n = 0; n < custom.OwnRules.Count; n++)
        {
            string text = custom.OwnRules[n].Text.Trim().Replace("\r", "");
            var converted = FilterConverter.Convert(text, names);
            string? bad = FilterConverter.Unreadable(text) ?? (converted.Removed.Count > 0 ? string.Join(", ", converted.Removed) : converted.Text != text ? text.Split('\n')[0] : null);
            if (bad is not null) problems.Add(L.Text("Your own rule {0} has something the game does not know: {1}", n + 1, bad));
        }
        return problems;
    }

    [GeneratedRegex("^#[A-Za-z]+:")] private static partial Regex SyncedHeader();
    [GeneratedRegex(@"^\d?[RGBWAD]+$", RegexOptions.IgnoreCase)] private static partial Regex SocketGroup();
}
