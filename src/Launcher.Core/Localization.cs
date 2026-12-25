using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

[assembly: NeutralResourcesLanguage("en")]

namespace Launcher.Core;

/// <summary>An interface language: its BCP 47 tag, which names its catalog (Strings.&lt;tag&gt;.resx) and is what the settings
/// keep, and its name in itself, so that it reads the same in every language.</summary>
public sealed record InterfaceLanguage(string Tag, string Name);

/// <summary>Presentation text only. Protocol tokens, persisted data and raw diagnostics stay unchanged.</summary>
public sealed class L : INotifyPropertyChanged
{
    static readonly ResourceManager Resources = new("Launcher.Core.Resources.Strings", typeof(L).Assembly);
    /// <summary>Windows' display language (on Linux, the locale), read before Waypoint sets its own.</summary>
    static readonly CultureInfo SystemCulture = CultureInfo.CurrentUICulture;
    /// <summary>Every interface language, English (the source text) first. Another is a catalog beside the others and a line
    /// here (docs/localization.md).</summary>
    public static IReadOnlyList<InterfaceLanguage> Languages { get; } =
    [
        new("en", "English"),
        new("ru", "Русский"),
        new("zh-CN", "简体中文"),
    ];
    public static L Current { get; } = new();
    /// <summary>Language, UI culture and reverse lookup published together as one snapshot, so no reader sees a half-switched state.</summary>
    sealed record State(string Language, CultureInfo Culture, Dictionary<string, string[]> Shown);
    static readonly object _stateLock = new();
    static volatile State _state = new("en", CultureInfo.GetCultureInfo("en"), new(StringComparer.Ordinal));
    public CultureInfo Culture => _state.Culture;
    /// <summary>The shown language's tag, one of <see cref="Languages"/>.</summary>
    public string Language => _state.Language;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string this[string key] => Resources.GetString(key, _state.Culture) ?? key;
    public static string ResourceKey(string source) => "Text_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.ReplaceLineEndings("\n"))))[..12];
    // One lookup per (language, source): callers such as the filter search translate the same names on every keystroke,
    // and hashing them each time would dominate the search. Cleared together on a language switch.
    static readonly object _cacheLock = new();
    static Dictionary<(string Language, string Source), string?> _textCache = [];
    static string? CachedText(State state, string source)
    {
        string lang = state.Language;
        var key = (lang, source);
        lock (_cacheLock)
            if (_textCache.TryGetValue(key, out string? cached)) return cached;
        // Keep SHA-256 and resource lookup outside the lock; English is the source text itself.
        string? found = lang == "en" ? null : Resources.GetString(ResourceKey(source), state.Culture);
        lock (_cacheLock)
        {
            if (_state.Language == lang) _textCache[key] = found;
            return found;
        }
    }
    public static string Text(string source, params object?[] arguments)
    {
        // Capture the state once per call so a concurrent SetLanguage never splits culture and catalog.
        State state = _state;
        var culture = state.Culture;
        if (CachedText(state, source) is { } format)
            return arguments.Length == 0 ? format : string.Format(culture, format, arguments);
        // External labels can contain literal braces. Catalogs escape them for CompositeFormat validation.
        if (arguments.Length == 0 && source.AsSpan().ContainsAny('{', '}'))
        {
            string escaped = source.Replace("{", "{{").Replace("}", "}}");
            if (CachedText(state, escaped) is { } literal)
                return string.Format(culture, literal, arguments);
        }
        return arguments.Length == 0 ? source : string.Format(culture, source, arguments);
    }
    /// <summary>Translates a " › "-joined breadcrumb path one segment at a time, so every segment is a catalog key.</summary>
    public static string TextPath(string path)
    {
        State state = _state;
        if (path.Length == 0 || state.Language == "en") return path;
        if (!path.Contains(" › ", StringComparison.Ordinal)) return Text(path);
        var parts = path.Split(" › ");
        for (int i = 0; i < parts.Length; i++) parts[i] = Text(parts[i]);
        return string.Join(" › ", parts);
    }
    /// <summary>The English source text behind shown text. A mod's own data (an item name in a map setting, a monster id)
    /// is only shown translated, so what a text box holds comes back to the canonical source when saved.</summary>
    public static string Source(string shown, string source = "")
    {
        State state = _state;
        if (shown == source) return source;
        if (source.Length > 0 && shown == Text(source)) return source;
        if (state.Language == "en") return shown;
        return state.Shown.TryGetValue(shown, out var found) ? found.FirstOrDefault() ?? shown : shown;
    }
    /// <summary>Every canonical source that can be shown as <paramref name="shown"/>. Distinct English base types can share a
    /// translation, so reversing the catalog is a set, never a single first hit.</summary>
    public static IReadOnlyList<string> Sources(string shown) =>
        _state.Shown.TryGetValue(shown, out var found) ? found : [shown];
    static Dictionary<string, string[]> BuildShown(string language)
    {
        if (language == "en") return [];
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var culture = CultureInfo.GetCultureInfo(language);
        if (Resources.GetResourceSet(CultureInfo.InvariantCulture, true, false) is not { } english) return [];
        foreach (System.Collections.DictionaryEntry entry in english)
            if (entry.Key is string name && entry.Value is string source && Resources.GetString(name, culture) is { } shown)
            {
                if (!found.TryGetValue(shown, out var list)) found[shown] = list = [];
                if (!list.Contains(source, StringComparer.Ordinal)) list.Add(source);
            }
        return found.ToDictionary(g => g.Key, g => g.Value.ToArray(), StringComparer.Ordinal);
    }
    /// <summary>Language-tagged candidates for a localizable document (e.g. README.zh-CN.md, README.zh-Hans.md,
    /// README.zh.md, README.md), in the same culture order as the resource catalogs. The last one is the English default;
    /// English has no localized candidate, so README.en.md cannot shadow the online README.</summary>
    public static IEnumerable<string> LocalizedDocNames(string stem)
    {
        State state = _state;
        for (var culture = state.Culture; culture.Name.Length > 0 && culture.Name != "en"; culture = culture.Parent)
            yield return $"{stem}.{culture.Name}.md";
        yield return $"{stem}.md";
    }
    // These are presentation wrappers around the adapter's stable English contract. Captured
    // paths, process IDs, mod IDs and raw compiler/runtime diagnostics are never rewritten.
    static readonly (string Pattern, string Format)[] Descriptions =
    [
        (@"\ALocal runtime uses (.+)\z", "Local runtime uses {0}"),
        (@"\ANeeds: (.+)\z", "Needs: {0}"),
        (@"\ALinked to (.+)\z", "Linked to {0}"),
        (@"\AClient links to (.+), which has no client\. Run the setup guide to replace the link\.\z", "Client links to {0}, which has no client. Run the setup guide to replace the link."),
        (@"\AClient is a link to (.+), and other copies of LocalExile may share that folder, so Waypoint will not change it\. Prepare it there, or run the setup guide to put a client here\.\z",
            "Client is a link to {0}, and other copies of LocalExile may share that folder, so Waypoint will not change it. Prepare it there, or run the setup guide to put a client here."),
        (@"\A(.+) \| hot reload watcher PID (\d+)\z", "{0} | hot reload watcher PID {1}"),
        (@"\A(.+) · Checked (.+)\z", "{0} · Checked {1}"),
        (@"\AMultiple (Patch|Gateway|Auth) processes belong to this checkout\.\z", "Multiple {0} processes belong to this checkout."),
        (@"\APort (\d+) is used by another program \(PID (\d+)\)\. (Patch|Gateway|Auth) needs this port\.\z", "Port {0} is used by another program (PID {1}). {2} needs this port."),
        (@"\APort (\d+) is used by (.+) \(PID (\d+)\)\. (Patch|Gateway|Auth) needs this port\.\z", "Port {0} is used by {1} (PID {2}). {3} needs this port."),
        (@"\AAnother server or watcher is running \(PID (\d+)\)\. Stop it from its own installation before launching here\.\z", "Another server or watcher is running (PID {0}). Stop it from its own installation before launching here."),
        (@"\AGame\.patched\.exe import check failed: ([\s\S]+)\z", "Game.patched.exe import check failed: {0}"),
        (@"\AMissing ([^/]+) in Client/\.\z", "Missing {0} in Client/."),
        (@"\AMissing managed host bundle in Client/([^/]+)/\.\z", "Missing managed host bundle in Client/{0}/."),
        (@"\ANative shim DLL not found: '([\s\S]+)'\.\z", "Native shim DLL not found: '{0}'."),
        (@"\AManaged host bundle directory not found: '([\s\S]+)'\.\z", "Managed host bundle directory not found: '{0}'."),
        (@"\APE pre-check failed: ([\s\S]+)\z", "PE pre-check failed: {0}"),
        (@"\APE patch failed: ([\s\S]+)\z", "PE patch failed: {0}"),
        (@"\AFailed to unpatch Game\.patched\.exe: ([\s\S]+)\z", "Failed to unpatch Game.patched.exe: {0}")
    ];
    public static string Describe(string source)
    {
        foreach (var (pattern, format) in Descriptions)
        {
            var match = Regex.Match(source, pattern, RegexOptions.CultureInvariant);
            if (match.Success) return Text(format, match.Groups.Cast<Group>().Skip(1).Select((g, i) =>
                (object)(i == 0 && (format == "{0} | hot reload watcher PID {1}" || format == "{0} · Checked {1}")
                    ? Text(g.Value) : g.Value)).ToArray());
        }
        return Text(source);
    }
    /// <summary>The interface language a tag asks for, matched as .NET finds a culture's resources: the tag itself in any
    /// case ("zh-cn"), or a regional form of a language with the same script ("ru-RU" → ru, "en-GB" → en, "zh-SG" → zh-CN).
    /// Traditional Chinese is not Simplified Chinese, so "zh-TW" has none. Null when Waypoint doesn't have it.</summary>
    public static string? Supported(string? tag)
    {
        CultureInfo asked;
        try { asked = CultureInfo.GetCultureInfo(tag?.Trim() ?? ""); }
        catch (CultureNotFoundException) { return null; }
        for (var culture = asked; culture.Name.Length > 0; culture = culture.Parent)
            foreach (var language in Languages)
            {
                var own = CultureInfo.GetCultureInfo(language.Tag);
                // zh-CN's parent is zh-Hans, the script; zh-Hans's is zh, the language of both scripts.
                if (own.Name == culture.Name || own.Parent.Name == culture.Name && own.Parent.Parent.Name.Length > 0) return language.Tag;
            }
        return null;
    }

    /// <summary>The language to show for a saved choice: nothing saved follows the system's language when Waypoint has it,
    /// and anything Waypoint doesn't have is English.</summary>
    public static string Choose(string? saved, string system) =>
        string.IsNullOrWhiteSpace(saved) ? Supported(system) ?? "en" : Supported(saved) ?? "en";

    /// <summary>Shows the interface in a saved language (<see cref="Choose"/>, with <see cref="SystemCulture"/>). The UI
    /// culture follows, so the toolkits' own text (a text box's menu) matches; number formats and the culture commands are
    /// written in stay as they are.</summary>
    public void SetLanguage(string? language)
    {
        string selected = Choose(language, SystemCulture.Name);
        var culture = CultureInfo.GetCultureInfo(selected);
        lock (_stateLock)
        {
            // Always set the UI culture, even when the selected language matches the initial one (e.g. fr-FR -> en).
            CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
            if (_state.Language == selected) return;
            // Build the new reverse lookup and publish language, culture and lookup in one atomic state swap,
            // under the same lock as the cache clear so no concurrent miss can re-insert an old-language entry.
            var shown = BuildShown(selected);
            lock (_cacheLock)
            {
                _textCache.Clear();
                _state = new State(selected, culture, shown);
            }
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
    }
}
