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
        var active = UniqueCrafting.ActiveMod(unique, replaced);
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
}
