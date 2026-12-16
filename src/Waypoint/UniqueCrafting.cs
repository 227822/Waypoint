namespace Waypoint;

/// <summary>
/// The Volatile Vaal Orb rule for Waypoint's Unique crafter (LocalExile's VaalCorruption.VolatileCorrupt): a surviving
/// unique is corrupted, its explicit mods rerolled as a Divine Orb would roll them, then each explicit mod gets one
/// multiplier of 0.78-1.22 for its scalable stats, rounded away from zero.
/// </summary>
static class UniqueCrafting
{
    public const int MinPercent = 78, MaxPercent = 122;

    public static bool Scales(CraftMod mod, CraftStat stat) => !mod.Unscalable && stat.Scalable;

    /// <summary>The range a scalable stat can show after a Volatile Vaal Orb: the rounded 0.78 and 1.22 ends of the
    /// native min and max. An unscalable mod or stat keeps its native range.</summary>
    public static (int Min, int Max) VolatileRange(CraftMod mod, CraftStat stat, (int Min, int Max) native)
    {
        if (!Scales(mod, stat)) return native;
        decimal[] ends =
        [
            native.Min * 0.78m, native.Min * 1.22m,
            native.Max * 0.78m, native.Max * 1.22m,
        ];
        int a = Round(ends.Min()), b = Round(ends.Max());
        return (Math.Min(a, b), Math.Max(a, b));
    }

    /// <summary>One scaled value, rounded to the nearest integer with halves away from zero, as the server does.</summary>
    public static int VolatileValue(int nativeValue, int percent) =>
        Round((decimal)nativeValue * percent / 100);

    /// <summary>The explicit mods of a unique rerolled as a surviving Volatile Vaal Orb result, in item mod order. Hidden,
    /// implicit and other non-explicit mods stay as they were.</summary>
    public static List<CraftedMod> RollVolatile(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random)
    {
        var rolled = new List<CraftedMod>(unique.Mods.Count);
        foreach (var uniqueMod in unique.Mods)
        {
            if (uniqueMod.Section != "explicit" || !catalogMods.TryGetValue(uniqueMod.Id, out var mod))
            {
                rolled.Add(new CraftedMod { Id = uniqueMod.Id, Section = uniqueMod.Section, Values = [.. uniqueMod.Values] });
                continue;
            }
            int percent = random.Next(MinPercent, MaxPercent + 1);
            var values = new int[mod.Stats.Count];
            for (int i = 0; i < values.Length; i++)
            {
                var (min, max) = i < uniqueMod.Ranges.Count
                    ? uniqueMod.Ranges[i]
                    : (Math.Min(mod.Stats[i].Min, mod.Stats[i].Max), Math.Max(mod.Stats[i].Min, mod.Stats[i].Max));
                if (min > max) (min, max) = (max, min);
                int value = random.Next(min, max + 1);
                values[i] = Scales(mod, mod.Stats[i]) ? VolatileValue(value, percent) : value;
            }
            rolled.Add(new CraftedMod { Id = uniqueMod.Id, Section = uniqueMod.Section, Values = [.. values] });
        }
        return rolled;
    }

    static int Round(decimal value) =>
        (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
}
