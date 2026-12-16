namespace Waypoint;

/// <summary>
/// The Volatile Vaal Orb rule for Waypoint's Unique crafter (LocalExile's VaalCorruption.VolatileCorrupt): a surviving
/// unique is corrupted, its explicit mods rerolled as a Divine Orb would roll them, then each explicit mod gets one
/// multiplier of 0.78-1.22 for its scalable stats, rounded away from zero.
/// </summary>
static class UniqueCrafting
{
    public const int MinPercent = 78, MaxPercent = 122, MaxFoulborn = 2;

    public static bool Scales(CraftMod mod, CraftStat stat) => !mod.Unscalable && stat.Scalable;

    public static bool HasFoulborn(CraftUnique unique) =>
        unique.Mods.Any(m => m.Section == "explicit" && m.Foulborn?.Count > 0);

    public static int FoulbornCount(CraftUnique unique, IReadOnlyList<CraftedMod> mods)
    {
        int count = 0;
        for (int i = 0; i < unique.Mods.Count && i < mods.Count; i++)
        {
            var uniqueMod = unique.Mods[i];
            if (uniqueMod.Section == "explicit" && uniqueMod.Foulborn is { Count: > 0 } options
                && mods[i].Section == "explicit" && options.Any(o => o.Id == mods[i].Id)) count++;
        }
        return count;
    }

    public static UniqueMod? ActiveMod(CraftUnique unique, CraftedMod mod)
    {
        if (unique.Mods.FirstOrDefault(m => m.Id == mod.Id && m.Section == mod.Section) is { } original) return original;
        foreach (var uniqueMod in unique.Mods)
            if (uniqueMod.Section == mod.Section
                && uniqueMod.Foulborn?.FirstOrDefault(o => o.Id == mod.Id) is { } option)
                return new UniqueMod(option.Id, uniqueMod.Section, option.Values, option.Ranges);
        return null;
    }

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
    public static List<CraftedMod> RollVolatile(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        IReadOnlyList<CraftedMod>? activeMods = null)
    {
        var source = activeMods ?? [.. unique.Mods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] })];
        var rolled = new List<CraftedMod>(source.Count);
        foreach (var active in source)
        {
            var uniqueMod = ActiveMod(unique, active);
            if (active.Section != "explicit" || uniqueMod is null || !catalogMods.TryGetValue(active.Id, out var mod))
            {
                rolled.Add(new CraftedMod { Id = active.Id, Section = active.Section, Values = [.. active.Values] });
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
            rolled.Add(new CraftedMod { Id = active.Id, Section = active.Section, Values = [.. values] });
        }
        return rolled;
    }

    static int Round(decimal value) =>
        (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
}
