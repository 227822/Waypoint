using System.Text.Json;
using Waypoint;

namespace Waypoint.Tests;

public class UniqueCraftingTests
{
    static CraftMod Mod(string id, params (int Min, int Max)[] ranges) =>
        new(id, "", 1, 1, 1, [], [], [.. ranges.Select((r, i) => new CraftStat($"stat{i}", r.Min, r.Max))]);

    [Fact]
    public void ActiveMod_and_FoulbornCount_track_a_replaced_explicit_mod()
    {
        var foul = new UniqueFoulbornMod("Foul", [40], [(30, 40)]);
        var original = new UniqueMod("Orig", "explicit", [15], [(10, 20)], [foul]);
        var unique = new CraftUnique("Test Unique", "Metadata/Items/Amulets/Amulet1", "Amulet", 1, [], 0, true, [original]);
        var replaced = new CraftedMod { Id = "Foul", Section = "explicit", Values = [40] };
        var ordinary = new CraftedMod { Id = "Orig", Section = "explicit", Values = [15] };

        Assert.True(UniqueCrafting.HasFoulborn(unique));
        Assert.Equal(1, UniqueCrafting.FoulbornCount(unique, [replaced]));
        Assert.Equal(0, UniqueCrafting.FoulbornCount(unique, [ordinary]));
        var active = UniqueCrafting.ActiveMod(unique, replaced, 0);
        Assert.NotNull(active);
        Assert.Equal("Foul", active!.Id);
        Assert.Equal([(30, 40)], active.Ranges);
    }

    [Fact]
    public void RollVolatile_keeps_a_Foulborn_replacement_and_uses_its_range()
    {
        var foul = new UniqueFoulbornMod("Foul", [100], [(100, 100)]);
        var original = new UniqueMod("Orig", "explicit", [1], [(1, 1)], [foul]);
        var unique = new CraftUnique("Test Unique", "Metadata/Items/Amulets/Amulet1", "Amulet", 1, [], 0, true, [original]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["Foul"] = Mod("Foul", (100, 100)),
            ["Orig"] = Mod("Orig", (1, 1)),
            ["Implicit"] = Mod("Implicit", (5, 5)),
        };
        var active = new List<CraftedMod>
        {
            new() { Id = "Foul", Section = "explicit", Values = [100] },
            new() { Id = "Implicit", Section = "implicit", Values = [5] },
        };

        var rolled = UniqueCrafting.RollVolatile(unique, catalogMods, new Random(1), active);

        Assert.Equal("Foul", rolled[0].Id);
        Assert.InRange(rolled[0].Values[0], 78, 122);
        Assert.Equal(("Implicit", 5), (rolled[1].Id, rolled[1].Values[0]));
    }

    [Fact]
    public void A_Foulborn_spec_sets_its_flag_and_an_ordinary_spec_omits_it()
    {
        var foulborn = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique", Foulborn = true }.Spec());
        var ordinary = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique" }.Spec());

        Assert.True(foulborn.RootElement.GetProperty("foulborn").GetBoolean());
        Assert.False(ordinary.RootElement.TryGetProperty("foulborn", out _));
    }

    static CraftMod ModWithStats(string id, int[] families, params string[] stats) =>
        new(id, "", 1, 1, 1, families, [], [.. stats.Select(s => new CraftStat(s, 1, 1))]);

    static UniqueRollOption Option(string id, int value, (int Min, int Max) range, double weight = 1, string? label = null) =>
        new(id, [value], [range], weight, label);

    static CraftUnique Unique(IReadOnlyList<UniqueMod> mods, IReadOnlyList<UniqueRollPool>? rolls = null) =>
        new("Test Unique", "Base", "Amulet", 1, [], 0, true, mods, rolls);

    sealed class ScriptedRandom(params double[] rolls) : Random
    {
        readonly Queue<double> _rolls = new(rolls);

        public override double NextDouble() => _rolls.Count > 0 ? _rolls.Dequeue() : 0;

        public override int Next(int minValue, int maxValue) => minValue;
    }

    [Fact]
    public void RollModifiers_picks_options_by_weight_and_excludes_weight_zero()
    {
        var pool = new UniqueRollPool(null,
        [
            Option("A", 1, (1, 1), 0.05),
            Option("B", 2, (2, 2), 0.15),
            Option("C", 3, (3, 3), 0),
        ]);
        var unique = Unique([new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0)], [pool]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["A"] = Mod("A", (1, 1)),
            ["B"] = Mod("B", (2, 2)),
            ["C"] = Mod("C", (3, 3)),
        };

        foreach (var (roll, expected) in new[] { (0.0, "A"), (0.24, "A"), (0.25, "B"), (0.99, "B") })
        {
            var random = new ScriptedRandom(roll);
            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, random);
            Assert.Equal(expected, rolled[0].Id);
            Assert.Equal([expected == "A" ? 1 : expected == "B" ? 2 : 3], rolled[0].Values);
        }
    }

    [Fact]
    public void RollModifiers_never_draws_an_option_twice_and_leaves_other_mods_alone()
    {
        var pool = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3))]);
        var unique = Unique(
        [
            new UniqueMod("Fixed", "explicit", [7], [(7, 7)]),
            new UniqueMod("Implicit", "implicit", [5], [(5, 5)]),
            new UniqueMod("Hidden", "hidden", [4], [(4, 4)]),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
        ], [pool]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["Fixed"] = Mod("Fixed", (7, 7)),
            ["Implicit"] = Mod("Implicit", (5, 5)),
            ["Hidden"] = Mod("Hidden", (4, 4)),
            ["A"] = Mod("A", (1, 1)),
            ["B"] = Mod("B", (2, 2)),
            ["C"] = Mod("C", (3, 3)),
        };

        for (int seed = 0; seed < 50; seed++)
        {
            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, new Random(seed));
            Assert.Equal(["Fixed", "Implicit", "Hidden"], rolled.Take(3).Select(m => m.Id));
            Assert.Equal([[7], [5], [4]], rolled.Take(3).Select(m => m.Values));
            Assert.NotEqual(rolled[3].Id, rolled[4].Id);
            Assert.All(rolled.Skip(3), m => Assert.Contains(m.Id, new[] { "A", "B", "C" }));
        }
    }

    [Fact]
    public void Distinct_family_and_stats_keep_draws_and_offered_options_apart()
    {
        foreach (string distinct in new[] { "family", "stats" })
        {
            var pool = new UniqueRollPool(distinct,
            [
                Option("A", 1, (1, 1)),
                Option("B", 2, (2, 2)),
                Option("C", 3, (3, 3)),
                Option("Zero", 4, (4, 4), 0),
            ]);
            var unique = Unique(
            [
                new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
                new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            ], [pool]);
            var catalogMods = new Dictionary<string, CraftMod>
            {
                ["A"] = distinct == "family" ? ModWithStats("A", [1], "statX") : ModWithStats("A", [], "statX"),
                ["B"] = distinct == "family" ? ModWithStats("B", [1], "statY") : ModWithStats("B", [], "statX"),
                ["C"] = distinct == "family" ? ModWithStats("C", [2], "statZ") : ModWithStats("C", [], "statZ"),
                ["Zero"] = ModWithStats("Zero", [3], "statW"),
            };

            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, new ScriptedRandom(0, 0));
            Assert.Equal(["A", "C"], rolled.Select(m => m.Id));

            // With A in the other slot, B conflicts and A is already drawn: only C is offered.
            var withA = new List<CraftedMod>
            {
                new() { Id = "A", Section = "explicit", Values = [1] },
                new() { Id = "C", Section = "explicit", Values = [3] },
            };
            Assert.Equal(["C"], UniqueCrafting.OptionsForSlot(unique, withA, 1, catalogMods).Select(o => o.Id));
            // With C in the other slot, A and B are both offered; the zero-weight option is never offered.
            var withC = new List<CraftedMod>
            {
                new() { Id = "A", Section = "explicit", Values = [1] },
                new() { Id = "C", Section = "explicit", Values = [3] },
            };
            Assert.Equal(["A", "B"], UniqueCrafting.OptionsForSlot(unique, withC, 0, catalogMods).Select(o => o.Id));
        }
    }

    static Dictionary<string, CraftMod> Catalog(params string[] ids) =>
        ids.ToDictionary(id => id, id => Mod(id, (1, 1)));

    [Fact]
    public void RollModifiers_never_holds_the_same_option_across_pools()
    {
        // The third pool is the union of the first two, so a slot drawing from
        // it must not repeat an option another pool's slot already holds.
        var first = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3))]);
        var second = new UniqueRollPool(null, [Option("D", 4, (4, 4)), Option("E", 5, (5, 5)), Option("F", 6, (6, 6))]);
        var combined = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3)),
            Option("D", 4, (4, 4)), Option("E", 5, (5, 5)), Option("F", 6, (6, 6))]);
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("D", "explicit", [4], [(4, 4)], Roll: 1),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 2),
        ], [first, second, combined]);

        for (int seed = 0; seed < 500; seed++)
        {
            var rolled = UniqueCrafting.RollModifiers(unique, Catalog("A", "B", "C", "D", "E", "F"), new Random(seed));
            Assert.Equal(3, rolled.Select(m => m.Id).Distinct().Count());
        }
    }

    [Fact]
    public void A_pool_that_repeats_draws_an_option_again_but_none_it_excludes()
    {
        // Precursor's Emblem: A repeats, Max is drawn once and never with Intimidate, whatever pool drew the other.
        UniqueRollOption[] options = [Option("A", 1, (1, 1)), Option("Max", 1, (1, 1)) with { Excludes = ["Max", "Intimidate"] },
            Option("Intimidate", 1, (1, 1)) with { Excludes = ["Max"] }];
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 1),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 1),
        ], [new UniqueRollPool(null, options, Repeats: true), new UniqueRollPool(null, options, Repeats: true)]);
        var catalog = Catalog("A", "Max", "Intimidate");

        bool tripled = false;
        for (int seed = 0; seed < 500; seed++)
        {
            var ids = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed)).Select(m => m.Id).ToList();
            tripled |= ids.All(id => id == "A");
            Assert.True(ids.Count(id => id == "Max") <= 1);
            Assert.False(ids.Contains("Max") && ids.Contains("Intimidate"));
        }
        Assert.True(tripled);

        string[] Offered(params string[] ids) => [.. UniqueCrafting.OptionsForSlot(unique,
            [.. ids.Select(id => new CraftedMod { Id = id, Section = "explicit", Values = [1] })], 2, catalog).Select(o => o.Id)];
        Assert.Equal(["A", "Max", "Intimidate"], Offered("A", "A", "A"));
        Assert.Equal(["A"], Offered("Max", "A", "A"));
        Assert.Equal(["A", "Intimidate"], Offered("A", "Intimidate", "A"));
    }

    [Fact]
    public void OptionsForSlot_compares_across_pools_and_offers_its_own_option()
    {
        var first = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2))]);
        var second = new UniqueRollPool(null, [Option("C", 3, (3, 3)), Option("D", 4, (4, 4))]);
        var combined = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)),
            Option("C", 3, (3, 3)), Option("D", 4, (4, 4))]);
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("C", "explicit", [3], [(3, 3)], Roll: 1),
            new UniqueMod("B", "explicit", [2], [(2, 2)], Roll: 2),
        ], [first, second, combined]);
        var mods = new List<CraftedMod>
        {
            new() { Id = "A", Section = "explicit", Values = [1] },
            new() { Id = "C", Section = "explicit", Values = [3] },
            new() { Id = "B", Section = "explicit", Values = [2] },
        };

        var offered = UniqueCrafting.OptionsForSlot(unique, mods, 2, Catalog("A", "B", "C", "D")).Select(o => o.Id).ToList();

        Assert.DoesNotContain("A", offered); // held by slot 0, another pool
        Assert.DoesNotContain("C", offered); // held by slot 1, another pool
        Assert.Contains("B", offered);       // slot 2's own current option stays offered
        Assert.Contains("D", offered);
    }

    [Fact]
    public void ActiveMod_finds_the_drawn_option_whose_ranges_hold_the_values()
    {
        var pool = new UniqueRollPool(null,
        [
            Option("Shared", 5, (5, 8)),
            Option("Shared", 10, (10, 12)),
        ]);
        var unique = Unique([new UniqueMod("Shared", "explicit", [5], [(5, 8)], Roll: 0)], [pool]);
        var catalogMods = new Dictionary<string, CraftMod> { ["Shared"] = Mod("Shared", (0, 20)) };

        var low = UniqueCrafting.ActiveMod(unique, new CraftedMod { Id = "Shared", Section = "explicit", Values = [7] }, 0);
        var high = UniqueCrafting.ActiveMod(unique, new CraftedMod { Id = "Shared", Section = "explicit", Values = [11] }, 0);
        Assert.Equal([(5, 8)], low!.Ranges);
        Assert.Equal([5], low.Values);
        Assert.Equal([(10, 12)], high!.Ranges);
        Assert.Equal([10], high.Values);
        Assert.Equal([(10, 12)], UniqueCrafting.ActiveMod(unique,
            new CraftedMod { Id = "Shared", Section = "explicit", Values = [11] }, 0)!.Ranges);

        var single = new UniqueRollPool(null, [Option("Fixed", 50, (50, 50)), Option("Fixed", 100, (100, 100))]);
        var singleUnique = Unique([new UniqueMod("Fixed", "explicit", [50], [(50, 50)], Roll: 0)], [single]);
        var singleMods = new Dictionary<string, CraftMod> { ["Fixed"] = Mod("Fixed", (0, 200)) };
        var volatileRoll = UniqueCrafting.RollVolatile(singleUnique, singleMods, new ScriptedRandom(0),
            [new CraftedMod { Id = "Fixed", Section = "explicit", Values = [100] }]);
        Assert.Equal([78], volatileRoll[0].Values);
    }

    [Fact]
    public void MatchesChoice_requires_every_part_of_the_query_in_the_text_or_id()
    {
        Assert.True(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", ""));
        Assert.True(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", "fire  RESIST"));
        Assert.True(UniqueCrafting.MatchesChoice("Adds 5 to Maximum Life", "Life_Flat", "life flat"));
        Assert.False(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", "fire cold"));
    }
}
