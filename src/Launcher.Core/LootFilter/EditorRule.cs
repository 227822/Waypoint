using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Launcher.Core.LootFilter;

/// <summary>A colour as a filter writes it: <c>255 0 0 240</c>.</summary>
public readonly record struct FilterColor(byte R, byte G, byte B, byte A = 255)
{
    public static FilterColor? Parse(string? text)
    {
        var parts = (text ?? "").Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        var v = new byte[4];
        v[3] = 255;
        for (int i = 0; i < Math.Min(4, parts.Length); i++)
            if (!byte.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i])) return null;
        return new FilterColor(v[0], v[1], v[2], v[3]);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{R} {G} {B} {A}");
}

/// <summary>What a drop looks and sounds like, read from a rule's actions. A colour the filter leaves alone is null.</summary>
public sealed record FilterLook(int FontSize, FilterColor? Text, FilterColor? Border, FilterColor? Back, string? Sound, int Volume, string? OwnSound,
    int IconSize, string? IconColor, string? IconShape, string? Beam, bool BeamTemporary)
{
    /// <summary>A label as the editor draws it: smaller than in game, on the game's own ground where the filter says nothing.</summary>
    public double LabelSize => FontSize * 0.45;
    public FilterColor LabelText => Text ?? new(200, 200, 200);
    public FilterColor LabelBack => Back ?? new(0, 0, 0, 240);

    public const int DefaultFontSize = 32, MaxVolume = 300;

    public static readonly IReadOnlyList<string> Colors = ["Red", "Green", "Blue", "Brown", "White", "Yellow", "Cyan", "Grey", "Orange", "Pink", "Purple"];

    /// <summary>The minimap shapes, each drawn in a square of 10.</summary>
    public static readonly IReadOnlyDictionary<string, string> Shapes = new Dictionary<string, string>
    {
        ["Circle"] = "M5,0 A5,5 0 1 1 4.99,0 Z", ["Diamond"] = "M5,0 L10,5 L5,10 L0,5 Z", ["Hexagon"] = "M2.5,0 L7.5,0 L10,5 L7.5,10 L2.5,10 L0,5 Z",
        ["Square"] = "M1,1 L9,1 L9,9 L1,9 Z", ["Star"] = "M5,0 L6.1,3.5 L9.8,3.5 L6.8,5.7 L7.9,9.1 L5,7 L2.1,9.1 L3.2,5.7 L0.2,3.5 L3.9,3.5 Z",
        ["Triangle"] = "M5,0 L10,10 L0,10 Z", ["Cross"] = "M3.5,0 L6.5,0 L6.5,3.5 L10,3.5 L10,6.5 L6.5,6.5 L6.5,10 L3.5,10 L3.5,6.5 L0,6.5 L0,3.5 L3.5,3.5 Z",
        ["Moon"] = "M4,0 L7.5,1 L4.5,3 L4,5 L4.5,7 L7.5,9 L4,10 L1,7.5 L0,5 L1,2.5 Z", ["Raindrop"] = "M5,0 L8.5,5.5 L7,9.2 L3,9.2 L1.5,5.5 Z",
        ["Kite"] = "M5,0 L10,4 L5,10 L0,4 Z", ["Pentagon"] = "M5,0 L10,3.8 L8.2,10 L1.8,10 L0,3.8 Z", ["UpsideDownHouse"] = "M0,0 L10,0 L10,6 L5,10 L0,6 Z",
    };

    /// <summary>The colour a beam or minimap icon is drawn in, by its name in the filter.</summary>
    public static FilterColor Named(string? color) => color switch
    {
        "Red" => new(255, 59, 48), "Green" => new(52, 199, 89), "Blue" => new(61, 123, 255), "Brown" => new(181, 101, 29), "Yellow" => new(255, 214, 10),
        "Cyan" => new(50, 173, 230), "Grey" => new(154, 154, 154), "Orange" => new(255, 149, 0), "Pink" => new(255, 111, 181), "Purple" => new(180, 92, 240),
        _ => new(255, 255, 255),
    };

    public static FilterLook Of(Func<string, string?> line)
    {
        string[] Words(string keyword) => (line(keyword) ?? "").Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int Int(string[] words, int at, int other) => int.TryParse(words.ElementAtOrDefault(at), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : other;
        string[] sound = Words("PlayAlertSound"), icon = Words("MinimapIcon"), beam = Words("PlayEffect");
        string? own = line("CustomAlertSound") ?? line("CustomAlertSoundOptional");
        int volume = own is null ? Int(sound, 1, MaxVolume)
            : Regex.Match(own, "\\s(\\d+)\\s*$") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : MaxVolume;
        return new FilterLook(Int(Words("SetFontSize"), 0, DefaultFontSize), FilterColor.Parse(line("SetTextColor")), FilterColor.Parse(line("SetBorderColor")),
            FilterColor.Parse(line("SetBackgroundColor")), sound.FirstOrDefault(), volume, own is null ? null : CustomSounds.File(own),
            Int(icon, 0, 1), icon.ElementAtOrDefault(1), icon.ElementAtOrDefault(2), beam.FirstOrDefault(), beam.ElementAtOrDefault(1) == "Temp");
    }
}

/// <summary>A condition the player may change on a rule: <c>ItemLevel &gt;= 84</c>; without a number it is off. One that holds
/// something else, such as <c>Sockets &gt;= AAAA</c>, is not offered.</summary>
public sealed record RuleNumber(string Keyword, string Operator, string Number);

/// <summary>An item in a tier list paired with its shown name. Editing always uses <see cref="Original"/>; a Chinese name can
/// map to several English base types, so the shown text alone is never a safe key.</summary>
public sealed record ItemChoice(string Original, string Display)
{
    public override string ToString() => Display;
}

/// <summary>
/// One rule of the filter as the editor shows it: the base filter's state with the player's changes over it. Setting anything
/// changes the customization, and the bindings of the one row and the open details follow.
/// </summary>
public sealed partial class EditorRule(FilterEditor editor, OptionRule option, FilterBlock block) : INotifyPropertyChanged
{
    static readonly HashSet<string> Numeric = new(StringComparer.Ordinal)
    {
        "ItemLevel", "StackSize", "AreaLevel", "DropLevel", "Quality", "MapTier", "GemLevel", "Sockets", "LinkedSockets", "BaseDefencePercentile",
        "EnchantmentPassiveNum", "Height", "Width", "BaseArmour", "BaseEvasion", "BaseEnergyShield", "CorruptedMods",
    };

    readonly string _action = block.Disabled ? "Disable" : block.Action;
    readonly List<string> _items = option.TierList is null ? [] : FilterSyntax.List(block.Find(option.TierStat)?.Value ?? "").Values;
    // A tier with nothing in it is off, and comes on with its first item (FilterCustomization.ApplyTo).
    readonly bool _empty = option.TierList is not null && block.Disabled && block.Find(option.TierStat) is null;
    FilterLook? _look;

    public event PropertyChangedEventHandler? PropertyChanged;

    public OptionRule Option => option;
    public string Id => option.Id;
    /// <summary>FilterBlade's untrimmed English title: the catalog key and the search source.</summary>
    public string CanonicalTitle => option.Title;
    /// <summary>The title as shown, in the player's language, without a trailing colon.</summary>
    public string Title => L.Text(option.Title).TrimEnd(':', '：', ' ', '\u00A0');
    public string? Description => option.Description is { } d ? L.Text(d) : null;
    /// <summary>Where it is, for the search: chapter › section › subsection.</summary>
    public string Path { get; internal set; } = "";
    /// <summary>The same path with each segment localized for display.</summary>
    public string DisplayPath => L.TextPath(Path);
    public bool HasItems => option.TierList is not null;

    RuleChange? Change => editor.Custom.Rules.GetValueOrDefault(option.Id);
    public bool IsChanged => Change is { IsEmpty: false };

    /// <summary>A rule's line now: the player's, else the base filter's.</summary>
    public string? Line(string keyword) => Change is { } c && c.Lines.TryGetValue(keyword, out string? own) ? own : block.Find(keyword)?.Value;

    public FilterLook Look => _look ??= FilterLook.Of(Line);
    /// <summary>The label a list shows: an item of the rule, else its name, in the player's language.</summary>
    public string Sample => Items.FirstOrDefault() is { } first ? L.Text(first) : Title;
    public IReadOnlyList<string> Items => Change?.Items ?? _items;
    public IReadOnlyList<string> BaseItems => _items;
    public string Count => HasItems ? Items.Count.ToString(CultureInfo.CurrentCulture) : "";

    /// <summary>Show, Hide, Minimal or Disable.</summary>
    public string Action
    {
        get => Change?.Visibility ?? (_empty && Items.Count > 0 ? block.Action : _action);
        set
        {
            if (value == Action) return;
            Edit(c => c.Visibility = value == _action ? null : value);
        }
    }
    public bool IsShown => Action is "Show" or "Minimal";
    public bool IsHidden => Action == "Hide";
    public bool IsOff => Action == "Disable";
    public bool Can(string action) => option.Buttons.Contains(action[0]);

    /// <summary>Sets a line, or removes it with null; the base filter's own value is no change.</summary>
    public void Set(string keyword, string? value)
    {
        if (value == Line(keyword)) return;
        Edit(c => { if (value == block.Find(keyword)?.Value) c.Lines.Remove(keyword); else c.Lines[keyword] = value; });
    }

    public void SetColor(string keyword, FilterColor? color) => Set(keyword, color?.ToString());

    /// <summary>The game's sound by its id, or the player's file. One or the other: the game would play the file over its own.</summary>
    public void SetSound(string? id, string? file, int volume) => Edit(c =>
    {
        Put(c, "CustomAlertSoundOptional", null);
        Put(c, "CustomAlertSound", file is { Length: > 0 } ? string.Create(CultureInfo.InvariantCulture, $"\"{file}\" {volume}") : null);
        Put(c, "PlayAlertSound", id is { Length: > 0 } && file is not { Length: > 0 } ? string.Create(CultureInfo.InvariantCulture, $"{id} {volume}") : null);
    });

    void Put(RuleChange c, string keyword, string? value)
    {
        if (value == block.Find(keyword)?.Value) c.Lines.Remove(keyword); else c.Lines[keyword] = value;
    }

    public void SetIcon(int size, string? color, string? shape) => Set("MinimapIcon", color is { Length: > 0 } ? $"{size} {color} {shape ?? "Circle"}" : null);
    public void SetBeam(string? color, bool temporary) => Set("PlayEffect", color is { Length: > 0 } ? color + (temporary ? " Temp" : "") : null);

    public IReadOnlyList<RuleNumber> Numbers => [.. option.Controls.Select(c => c.TrimEnd('?')).Where(Numeric.Contains).Distinct().Select(k =>
        Line(k) is not { } line ? new RuleNumber(k, ">=", "")
            : NumberLine().Match(line) is { Success: true } m ? new RuleNumber(k, m.Groups[1].Value is { Length: > 0 } op ? op : "=", m.Groups[2].Value) : null).OfType<RuleNumber>()];

    /// <summary>Sets a condition's number, or removes the condition with none. What is not a number changes nothing, and
    /// neither does what it shows already.</summary>
    public void SetNumber(string keyword, string op, string number)
    {
        if (Numbers.FirstOrDefault(n => n.Keyword == keyword) is not { } now || (now.Operator, now.Number) == (op, number)) return;
        if (number.Length == 0) Set(keyword, null);
        else if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) Set(keyword, string.Create(CultureInfo.InvariantCulture, $"{op} {n}"));
    }

    public void AddItem(string item)
    {
        if (!Items.Contains(item, StringComparer.OrdinalIgnoreCase)) SetItems([.. Items, item]);
    }

    public void RemoveItems(IReadOnlyCollection<string> items) => SetItems([.. Items.Where(i => !items.Contains(i))]);

    /// <summary>The rules its items can move to: the other tiers of the same list.</summary>
    public IReadOnlyList<EditorRule> Siblings => [.. editor.Rules.Where(r => r != this && r.Option.TierList is { } list && list == option.TierList && r.Option.TierStat == option.TierStat && r.Section == Section)];
    internal object? Section { get; set; }

    public void MoveItems(IReadOnlyCollection<string> items, EditorRule to)
    {
        RemoveItems(items);
        to.SetItems([.. to.Items, .. items.Where(i => !to.Items.Contains(i, StringComparer.OrdinalIgnoreCase))]);
    }

    void SetItems(List<string> items) => Edit(c => c.Items = items.SequenceEqual(_items) ? null : items);

    public void Reset()
    {
        if (editor.Custom.Rules.Remove(option.Id)) Refresh();
    }

    void Edit(Action<RuleChange> edit)
    {
        var change = editor.Custom.For(option.Id);
        edit(change);
        if (change.IsEmpty) editor.Custom.Rules.Remove(option.Id);
        Refresh();
    }

    void Refresh()
    {
        _look = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
        editor.Touch();
    }

    [GeneratedRegex(@"^\s*(==|=|<=|>=|<|>)?\s*(\d+)\s*(#.*)?$")] private static partial Regex NumberLine();
}
