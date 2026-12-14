using System.Text.Json.Nodes;

namespace Launcher.Core;

/// <summary>The leagues and game modes its user turned off: LocalExile's <c>data/disabled-leagues.json</c>
/// (<c>Game_DISABLED_LEAGUES</c> moves it), <c>{"leagues": [names], "modes": ["hardcore", "ssf", or a form such as
/// "ruthless"]}</c>, read by Auth and the Gateway when they start (LocalExile's LeagueCatalog.Disable). A league turned off is
/// not offered, nor a way to migrate, and its characters are listed, marked and cannot be entered until it is on again;
/// nothing of it is changed. scripts/LeagueData.py checks a change the same way.</summary>
public sealed partial class GameSystems
{
    /// <summary>The league names the file lists, as written.</summary>
    public IReadOnlyList<string> OffLeagues { get; private set; } = [];
    /// <summary>The modes the file lists, in lower case.</summary>
    public IReadOnlyList<string> OffModes { get; private set; } = [];
    /// <summary>Why the file could not be read (LocalExile then turns nothing off), or "".</summary>
    public string OffError { get; private set; } = "";
    /// <summary>The file as read, for the adapter to refuse a change made since.</summary>
    public string OffHash { get; private set; } = "missing";

    void ReadTurnedOff()
    {
        if (Environment.Disabled.Length == 0) return;
        OffHash = Hash(Environment.Disabled);
        if (!File.Exists(Environment.Disabled)) return;
        try
        {
            var json = Read(Environment.Disabled);
            OffLeagues = Strings(json["leagues"]);
            OffModes = [.. Strings(json["modes"]).Select(m => m.ToLowerInvariant()).Distinct()];
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or IOException)
        {
            OffLeagues = []; OffModes = [];
            OffError = L.Text("The file of turned-off leagues cannot be read, so LocalExile turns nothing off: {0}", e.Message);
        }
    }

    /// <summary>The modes a league can be turned off by: Hardcore, Solo Self-Found and each league form (Ruthless).</summary>
    public IReadOnlyList<string> ModeIds =>
        ["hardcore", "ssf", .. Leagues.Select(l => l.Form.ToLowerInvariant()).Where(f => f.Length > 0 && f is not ("hardcore" or "ssf")).Distinct().Order(StringComparer.Ordinal)];

    public static string ModeTitle(string mode) => mode switch
    {
        "hardcore" => L.Text("Hardcore"), "ssf" => L.Text("Solo self-found"), "ruthless" => L.Text("Ruthless"),
        _ => mode.Length == 0 ? mode : char.ToUpperInvariant(mode[0]) + mode[1..],
    };

    static bool OfMode(GameLeague league, string mode) => mode switch
    {
        "hardcore" => league.Hardcore, "ssf" => league.Ssf,
        _ => league.Form.Equals(mode, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>The leagues LocalExile turns off for these lists: the ones named, the ones of a mode named, and every league
    /// whose check box hangs on one of those (entryOf).</summary>
    public IReadOnlySet<string> TurnedOff(IEnumerable<string> leagues, IEnumerable<string> modes)
    {
        var off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modeList = modes.ToArray();
        foreach (string name in leagues)
            if (Leagues.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } league) off.Add(league.Name);
        foreach (var league in Leagues)
            if (modeList.Any(m => OfMode(league, m))) off.Add(league.Name);
        for (bool more = true; more;)
        {
            more = false;
            foreach (var league in Leagues)
                if (league.EntryOf.Length > 0 && off.Contains(league.EntryOf) && off.Add(league.Name)) more = true;
        }
        return off;
    }

    /// <summary>What the saved file turns off now: nothing when LocalExile would refuse it.</summary>
    public IReadOnlySet<string> CurrentlyOff =>
        OffError.Length > 0 || TurnOffError(OffLeagues, OffModes) is not null ? new HashSet<string>() : TurnedOff(OffLeagues, OffModes);

    public bool IsOff(GameLeague league) => CurrentlyOff.Contains(league.Name);

    /// <summary>Why LocalExile would not take these lists: a league that does not exist, or none left to create a character in.</summary>
    public string? TurnOffError(IEnumerable<string> leagues, IEnumerable<string> modes)
    {
        var names = leagues.ToArray();
        if (names.FirstOrDefault(n => !Leagues.Any(l => l.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) is { } missing)
            return L.Text("There is no league named {0}.", missing);
        var off = TurnedOff(names, modes);
        static bool Card(GameLeague l) => l.IsMain && l.Creatable && !l.Ended;
        if (Leagues.Any(Card) && !Leagues.Any(l => Card(l) && !off.Contains(l.Name)))
            return L.Text("At least one league must stay on for new characters.");
        return null;
    }

    /// <summary>The new file. Modes are lower case; a league keeps its definition's name.</summary>
    public JsonObject TurnOffPlan(IEnumerable<string> leagues, IEnumerable<string> modes)
    {
        if (!Environment.CanDisable) throw new InvalidOperationException(L.Text("Turning leagues and modes off needs a newer LocalExile."));
        var names = leagues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var modeList = modes.Select(m => m.ToLowerInvariant()).Distinct().ToArray();
        if (TurnOffError(names, modeList) is { } error) throw new InvalidOperationException(error);
        return new JsonObject
        {
            ["leagues"] = new JsonArray([.. names.Select(n => (JsonNode)JsonValue.Create(Leagues.First(l => l.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Name))]),
            ["modes"] = new JsonArray([.. modeList.Select(m => (JsonNode)JsonValue.Create(m))]),
        };
    }
}
