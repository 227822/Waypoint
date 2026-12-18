using Waypoint;

namespace Waypoint.Tests;

public class CrafterCatalogTests
{
    // As the Gateway's crafter mode prints them, with a log line between.
    const string Lines = """
        {"type":"class","id":"Ring","name":"Rings"}
        {"type":"pool","id":0,"mods":["IncreasedLife6","IncreasedLife7","ReducedMana1"]}
        [gateway] catalogs: 3 lines that are not JSON
        {"type":"mod","id":"IncreasedLife6","name":"Robust","generation":1,"domain":1,"level":36,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":80,"max":99}]}
        {"type":"mod","id":"IncreasedLife7","name":"Virile","generation":1,"domain":1,"level":44,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":100,"max":114}]}
        {"type":"mod","id":"ReducedMana1","name":"","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"stats":[{"id":"mana_+%","min":-20,"max":-10},{"id":"mana_regeneration_rate_per_minute","min":60,"max":90}]}
        {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
        {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} to maximum Life","handlers":[]}]}
        {"type":"desc","stats":["mana_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased maximum Mana","handlers":[]},{"when":["#|-1"],"text":"{0}% reduced maximum Mana","handlers":[["negate",1]]}]}
        {"type":"desc","stats":["mana_regeneration_rate_per_minute"],"variants":[{"when":["!0"],"text":"Regenerate {0} Mana per second","handlers":[["per_minute_to_per_second",1]]}]}
        {"type":"word","list":1,"key":4053401100,"text":"Dire"}
        """;

    [Fact]
    public void Client_translations_change_display_without_changing_the_crafting_catalog()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var display = CrafterLanguage.Parse(catalog, """
            {"type":"class","id":"Ring","name":"戒指"}
            {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"锻铁戒指"}
            {"type":"mod","id":"IncreasedLife6","name":"丰腴的"}
            {"type":"word","list":1,"key":4053401100,"text":"灾祸"}
            {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["80|99"],"text":"{0:+d} 最大生命","handlers":[]}]}
            {"type":"desc","stats":["mana_+%","unsupported_stat"],"variants":[{"when":["#","#"],"text":"{0}%","handlers":[]}]}
            """.Split('\n'));

        var ring = Assert.Single(catalog.Bases);
        var pool = catalog.Pool(ring, "pool");
        Assert.Equal("戒指", display.ClassName(ring.Class));
        Assert.Equal("锻铁戒指", display.BaseName(ring));
        Assert.Equal("丰腴的", display.ModName(pool[0]));
        Assert.Equal("灾祸", display.WordText(Assert.Single(catalog.Words)));
        Assert.Equal(["+85 最大生命"], display.Lines(pool[0], [85]));
        Assert.Equal(["+105 to maximum Life"], display.Lines(pool[1], [105]));
        Assert.Equal(catalog.Lines(pool[2]), display.Lines(pool[2]));
        Assert.Equal("Iron Ring", ring.Name);
        Assert.Equal("Robust", pool[0].Name);
        Assert.Equal(["+85 to maximum Life"], catalog.Lines(pool[0], [85]));
        Assert.Equal("Dire", Assert.Single(catalog.Words).Text);
    }

    [Fact]
    public void The_bundled_item_catalog_works_without_import_and_fills_gaps_in_local_translations()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        var life = catalog.Mods["IncreasedLife6"];
        var mana = catalog.Mods["ReducedMana1"];
        string folder = Directory.CreateTempSubdirectory("waypoint-crafter-language-").FullName;
        try
        {
            var bundled = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("戒指", bundled.ClassName(ring.Class));
            Assert.Equal("锻铁戒指", bundled.BaseName(ring));
            Assert.Equal(["最大生命 +85"], bundled.Lines(life, [85]));
            Assert.Equal(catalog.Lines(mana), bundled.Lines(mana));

            string local = Path.Combine(folder, "localization");
            Directory.CreateDirectory(local);
            string file = Path.Combine(local, "crafter.zh-CN.jsonl");
            File.WriteAllText(file, """{"type":"class","id":"Ring","name":"本地戒指"}""");
            var imported = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("本地戒指", imported.ClassName(ring.Class));
            Assert.Equal(["最大生命 +85"], imported.Lines(life, [85]));

            File.AppendAllText(file, "\n{");
            var invalid = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("戒指", invalid.ClassName(ring.Class));
            Assert.Equal(["最大生命 +85"], invalid.Lines(life, [85]));

            var english = CrafterLanguage.Load(catalog, "en", folder);
            Assert.Equal("Rings", english.ClassName(ring.Class));
            Assert.Equal(catalog.Lines(life), english.Lines(life));

            Assert.True(CrafterLanguage.HasBundledCatalog("zh-CN"));
            Assert.False(CrafterLanguage.HasBundledCatalog("en"));
            Assert.Equal("先祖秘藏日志", bundled.ClassName("ExpeditionLogbook"));

            string importSource = Path.Combine(folder, "custom.jsonl");
            File.WriteAllText(importSource, "{\"type\":\"class\",\"id\":\"Ring\",\"name\":\"导入戒指\"}\n{\"type\":\"base\",\"id\":\"Metadata/Items/Rings/Ring1\",\"name\":\"导入锻铁戒指\"}\n");
            Assert.Equal(2, CrafterLanguage.ImportFile(importSource, "zh-CN", folder));
            var afterImport = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("导入戒指", afterImport.ClassName(ring.Class));
            Assert.Equal("导入锻铁戒指", afterImport.BaseName(ring));

            string badSource = Path.Combine(folder, "bad.jsonl");
            File.WriteAllText(badSource, "{\"type\":\"unknown\",\"id\":\"x\"}\n");
            Assert.Throws<InvalidDataException>(() => CrafterLanguage.ImportFile(badSource, "zh-CN", folder));
            Assert.Equal("导入戒指", CrafterLanguage.Load(catalog, "zh-CN", folder).ClassName(ring.Class));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_mod_reads_as_the_game_words_it_with_its_range_or_its_values()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        Assert.Equal(("Iron Ring", "Rings", 3), (ring.Name, catalog.Classes[ring.Class], catalog.Pool(ring, "pool").Count));
        var life = catalog.Mods["IncreasedLife7"];
        Assert.Equal(["+(100-114) to maximum Life"], catalog.Lines(life));
        Assert.Equal(["+105 to maximum Life"], catalog.Lines(life, [105]));
        // A negative stat takes its "reduced" variant and is negated; per-minute regeneration shows per second.
        var mana = catalog.Mods["ReducedMana1"];
        Assert.Equal(["(10-20)% reduced maximum Mana", "Regenerate (1-1.5) Mana per second"], catalog.Lines(mana));
        Assert.Equal(["15% reduced maximum Mana", "Regenerate 1.2 Mana per second"], catalog.Lines(mana, [-15, 72]));
        Assert.Equal(["Regenerate 1.2 Mana per second"], catalog.Lines(mana, [0, 72]).Where(l => l.Length > 0));
        // Tiers count down from the highest level of a group.
        Assert.Equal((1, 2), (catalog.Tier(0, life), catalog.Tier(0, catalog.Mods["IncreasedLife6"])));
        Assert.Equal(["IncreasedLife7", "IncreasedLife6"], catalog.Tiers(0, life).Select(m => m.Id));
        Assert.Equal("Dire", Assert.Single(catalog.Words).Text);
    }

    [Fact]
    public void An_item_Path_of_Building_copied_opens_with_its_modifiers_found_by_their_words()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """{"type":"word","list":2,"key":1222507149,"text":" Abyss"}""");
        // As PoB copies an item it crafted: the prefix's Id, then lines with its tags; the mana mod's two lines go together.
        var read = ItemImport.Read("""
            Rarity: RARE
            Dire Abyss
            Iron Ring
            Crafted: true
            Prefix: {range:0}IncreasedLife7
            Suffix: None
            Item Level: 70
            Implicits: 0
            {tags:life}{prefix}+100 to maximum Life
            15% reduced maximum Mana
            Regenerate 1.2 Mana per second
            {crafted}Has no modifier in the crafter
            Corrupted
            """, catalog);
        var item = read.Item;
        Assert.Equal(("Metadata/Items/Rings/Ring1", "rare", 70, "Dire Abyss"), (item.Base, item.Rarity, item.ItemLevel, item.Label));
        Assert.Equal([4053401100u, 1222507149u], item.Name);
        Assert.Equal(["corrupted"], item.States);
        Assert.Equal(["IncreasedLife7", "ReducedMana1"], item.Mods.Select(m => m.Id));
        Assert.Equal([100], item.Mods[0].Values);
        Assert.Equal(["15% reduced maximum Mana", "Regenerate 1.2 Mana per second"], catalog.Lines(catalog.Mods["ReducedMana1"], item.Mods[1].Values));
        Assert.Equal(["{crafted}Has no modifier in the crafter"], read.Unmatched.Select(l => l.Text.Trim()));
        // A value no tier rolls is kept as it is; a unique is not read.
        Assert.Equal([130], ItemImport.Read("Rarity: MAGIC\nIron Ring\nImplicits: 0\n+130 to maximum Life", catalog).Item.Mods.Single().Values);
        Assert.Equal(0, Assert.Throws<ImportException>(() => ItemImport.Read("Doedre's Damning\nIron Ring\nImplicits: 0", catalog)).Line);
    }

    [Fact]
    public void An_item_the_game_copied_takes_the_tier_its_ranges_name()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        // The game's Ctrl+Alt+C: a header per modifier, each value with its tier's range. 500 is beyond every tier: the range
        // picks the tier, and the value stays.
        var read = ItemImport.Read("""
            Item Class: Rings
            Rarity: Rare
            Sol Hold
            Iron Ring
            --------
            Requirements:
            Level: 44
            --------
            Item Level: 84
            --------
            { Prefix Modifier "Robust" (Tier: 2) — Life }
            +500(80-99) to maximum Life
            { Suffix Modifier "" — Mana }
            15(10-20)% reduced maximum Mana
            Regenerate 1.2(1-1.5) Mana per second
            (Mana is what skills cost)
            { Suffix Modifier "of Nothing" — Attribute }
            Allocates a passive the crafter has no modifier for
            --------
            Hunter Item
            """, catalog);
        Assert.Equal(("rare", 84, "Sol Hold"), (read.Item.Rarity, read.Item.ItemLevel, read.Item.Label));
        Assert.Equal(["hunter"], read.Item.States);
        Assert.Equal(["IncreasedLife6", "ReducedMana1"], read.Item.Mods.Select(m => m.Id));
        Assert.Equal([500], read.Item.Mods[0].Values);
        Assert.Equal(["Allocates a passive the crafter has no modifier for"], read.Unmatched.Select(l => l.Text.Trim()));
        Assert.Equal(ImportStatus.Skipped, read.Lines.Single(l => l.Text.StartsWith('(')).Status);
    }

    // A cluster jewel as the Gateway's crafter mode prints it: no implicit, the enchantments a tool starts with, and what
    // they can be changed to. A theme opens its own pool, where its notables are.
    const string ClusterLines = """
        {"type":"class","id":"Jewel","name":"Jewels"}
        {"type":"pool","id":0,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_"]}
        {"type":"pool","id":1,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_","AfflictionNotablePrismaticHeart__"]}
        {"type":"pool","id":2,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_"]}
        {"type":"mod","id":"JewelExpansionPassiveNodes","name":"","generation":3,"domain":21,"level":1,"families":[3829],"tags":[],"stats":[{"id":"local_jewel_expansion_passive_node_index","min":0,"max":0},{"id":"local_jewel_expansion_passive_node_count","min":0,"max":0}]}
        {"type":"mod","id":"JewelExpansionJewelNodesLarge1","name":"of Potential","generation":3,"domain":21,"level":1,"families":[3830],"tags":[],"stats":[{"id":"local_jewel_expansion_jewels_count","min":1,"max":1}]}
        {"type":"mod","id":"JewelExpansionJewelNodesLarge2___","name":"of Possibility","generation":3,"domain":21,"level":1,"families":[3830],"tags":[],"stats":[{"id":"local_jewel_expansion_jewels_count","min":2,"max":2}]}
        {"type":"mod","id":"AfflictionJewelSmallPassivesGrantLife_","name":"Hale","generation":1,"domain":21,"level":1,"families":[4150],"tags":["life"],"stats":[{"id":"local_affliction_jewel_small_nodes_grant_maximum_life","min":2,"max":3}]}
        {"type":"mod","id":"AfflictionJewelSmallPassivesGrantLife2_","name":"Healthy","generation":1,"domain":21,"level":1,"families":[4150],"tags":["life"],"stats":[{"id":"local_affliction_jewel_small_nodes_grant_maximum_life","min":4,"max":7}]}
        {"type":"mod","id":"AfflictionNotablePrismaticHeart__","name":"Notable","generation":1,"domain":21,"level":1,"families":[4200],"tags":[],"stats":[{"id":"local_affliction_notable_prismatic_heart","min":1,"max":1}]}
        {"type":"base","id":"Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge","name":"Large Cluster Jewel","class":"Jewel","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchants":[{"id":"JewelExpansionPassiveNodes","values":[1,8],"ranges":[[1,17],[8,12]]},{"id":"JewelExpansionJewelNodesLarge2___","values":[2],"ranges":[[2,2]]},{"id":"NotInTheCatalog","values":[1],"ranges":[[1,1]]}],"cluster":{"size":2,"passives":{"mod":"JewelExpansionPassiveNodes","min":8,"max":12},"sockets":[{"count":1,"mod":"JewelExpansionJewelNodesLarge1"},{"count":2,"mod":"JewelExpansionJewelNodesLarge2___"}],"themes":[{"value":1,"name":"Axe and Sword Damage","tag":"affliction_axe_and_sword_damage","stats":[{"id":"axe_damage_+%","value":12},{"id":"sword_damage_+%","value":12}],"pool":2},{"value":13,"name":"Fire Damage","tag":"affliction_fire_damage","stats":[{"id":"fire_damage_+%","value":12}],"pool":1}]}}
        {"type":"desc","stats":["local_jewel_expansion_passive_node_index"],"variants":[{"when":["#"],"text":"{0}","handlers":[["tree_expansion_jewel_passive",1]]}]}
        {"type":"desc","stats":["local_jewel_expansion_passive_node_count"],"variants":[{"when":["1"],"text":"Adds 1 Passive Skill","handlers":[]},{"when":["#"],"text":"Adds {0} Passive Skills","handlers":[]}]}
        {"type":"desc","stats":["local_jewel_expansion_jewels_count"],"variants":[{"when":["1"],"text":"1 Added Passive Skill is a Jewel Socket","handlers":[]},{"when":["2|#"],"text":"{0} Added Passive Skills are Jewel Sockets","handlers":[]}]}
        {"type":"desc","stats":["local_affliction_jewel_small_nodes_grant_maximum_life"],"variants":[{"when":["#"],"text":"Added Small Passive Skills also grant: {0:+d} to Maximum Life","handlers":[]}]}
        {"type":"desc","stats":["local_affliction_notable_prismatic_heart"],"variants":[{"when":["#"],"text":"1 Added Passive Skill is Prismatic Heart","handlers":[]}]}
        {"type":"desc","stats":["fire_damage_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased Fire Damage","handlers":[]}]}
        {"type":"desc","stats":["axe_damage_+%"],"variants":[{"when":["1|#"],"text":"Axe Attacks deal {0}% increased Damage","handlers":[]}]}
        {"type":"desc","stats":["sword_damage_+%"],"variants":[{"when":["1|#"],"text":"Sword Attacks deal {0}% increased Damage","handlers":[]}]}
        """;

    [Fact]
    public void A_cluster_jewel_starts_with_its_enchantments_and_its_theme_opens_its_notables()
    {
        var catalog = CrafterCatalog.Parse(ClusterLines);
        var large = Assert.Single(catalog.Bases);
        var cluster = large.Cluster!;
        Assert.Equal(("JewelExpansionPassiveNodes", 8, 12, 2), (cluster.Passives, cluster.Min, cluster.Max, cluster.Themes.Count));
        Assert.Equal([(1, "JewelExpansionJewelNodesLarge1"), (2, "JewelExpansionJewelNodesLarge2___")], cluster.Sockets);

        // No implicit and no pool names them: the base does, with the values of the jewel a tool starts with.
        var mods = catalog.NewMods(large);
        Assert.Equal([("JewelExpansionPassiveNodes", "enchant"), ("JewelExpansionJewelNodesLarge2___", "enchant")], mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[1, 8], [2]], mods.Select(m => m.Values));
        var passives = catalog.Mods[mods[0].Id];
        // The passive count has no range in the game's data: the base's is used.
        Assert.Equal(((1, 17), (8, 12)), (CrafterCatalog.Range(large, mods[0], passives, 0), CrafterCatalog.Range(large, mods[0], passives, 1)));

        // The mod's first value names the theme, which the game words as what the small passives grant; alone, the mod
        // has no line for it rather than a bare number.
        Assert.Equal(["Adds 8 Passive Skills"], catalog.Lines(passives, mods[0].Values));
        Assert.Equal("Axe and Sword Damage", catalog.Theme(large, mods)!.Name);
        Assert.Equal(["Adds 8 Passive Skills", "Added Small Passive Skills grant: Axe Attacks deal 12% increased Damage",
            "Added Small Passive Skills grant: Sword Attacks deal 12% increased Damage"], catalog.Lines(large, mods[0], passives));
        // A theme opens its own affixes: Fire Damage has a notable the first theme and a jewel without one do not.
        Assert.DoesNotContain(catalog.Pool(large, "pool", mods), m => m.Id == "AfflictionNotablePrismaticHeart__");
        mods[0].Values[catalog.ThemeIndex(large)] = 13;
        Assert.Equal(("Fire Damage", 1), (catalog.Theme(large, mods)!.Name, catalog.PoolId(large, "pool", mods)));
        Assert.Contains(catalog.Pool(large, "pool", mods), m => m.Id == "AfflictionNotablePrismaticHeart__");
        Assert.DoesNotContain(catalog.Pool(large, "pool"), m => m.Id == "AfflictionNotablePrismaticHeart__");
        mods[0].Values[0] = 99;
        Assert.Null(catalog.Theme(large, mods));
        Assert.Equal(0, catalog.PoolId(large, "pool", mods));
        mods[0].Values[0] = 13;
        // What /item_give is sent names each in the enchant list.
        string spec = new CraftedItem { Base = large.Id, Rarity = "normal", Mods = mods }.Spec();
        Assert.Contains("""{"id":"JewelExpansionPassiveNodes","section":"enchant","values":[13,8]}""", spec);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(spec, "\"section\":\"enchant\"").Count);

        // An item copied from the game: its count, its sockets and its theme are read from its enchantment lines, and its
        // notable is found among the theme's affixes.
        var read = ItemImport.Read("""
            Item Class: Jewels
            Rarity: Rare
            Armageddon Joy
            Large Cluster Jewel
            --------
            Item Level: 84
            --------
            Adds 10 Passive Skills (enchant)
            1 Added Passive Skill is a Jewel Socket (enchant)
            Added Small Passive Skills grant: 12% increased Fire Damage (enchant)
            Allocates something the crafter has no enchantment for (enchant)
            --------
            Added Small Passive Skills also grant: +7 to Maximum Life
            1 Added Passive Skill is Prismatic Heart
            """, catalog);
        Assert.Equal([("JewelExpansionPassiveNodes", "enchant"), ("JewelExpansionJewelNodesLarge1", "enchant"),
            ("AfflictionJewelSmallPassivesGrantLife2_", "explicit"), ("AfflictionNotablePrismaticHeart__", "explicit")], read.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[13, 10], [1], [7], [1]], read.Item.Mods.Select(m => m.Values));
        Assert.Equal(["Allocates something the crafter has no enchantment for (enchant)"], read.Unmatched.Select(l => l.Text.Trim()));

        // A Gateway that does not list them yet: the base has none, as before.
        var ring = CrafterCatalog.Parse(Lines).Bases.Single();
        Assert.Empty(ring.Enchants);
        Assert.Null(ring.Cluster);
        Assert.Empty(CrafterCatalog.Parse(Lines).NewMods(ring));
    }

    [Fact]
    public void A_unique_catalog_line_keeps_its_Foulborn_replacement_options()
    {
        const string lines = """
            {"type":"unique","name":"Test Unique","base":"Metadata/Items/Amulets/Amulet1","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Original","section":"explicit","values":[15],"ranges":[[10,20]],"foulborn":[{"id":"Foulborn","values":[40],"ranges":[[30,40]]}]}]}
            {"type":"unique","name":"Old Unique","base":"Metadata/Items/Amulets/Amulet1","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Original","section":"explicit","values":[15],"ranges":[[10,20]]}]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var replacement = Assert.Single(Assert.Single(catalog.Uniques[0].Mods).Foulborn!);
        Assert.Equal("Foulborn", replacement.Id);
        Assert.Equal([40], replacement.Values);
        Assert.Equal([(30, 40)], replacement.Ranges);
        Assert.Empty(Assert.Single(catalog.Uniques[1].Mods).Foulborn ?? []);
    }

    [Fact]
    public void A_unique_catalog_line_keeps_its_random_roll_pools_and_drawn_mods()
    {
        const string lines = """
            {"type":"unique","name":"Random Unique","base":"B","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"rolls":[{"distinct":"family","options":[{"id":"ModA","values":[12],"ranges":[[10,15]],"weight":0.25,"label":"Elemental Overload"},{"id":"ModB","values":[1],"ranges":[[1,2]]}]}],"mods":[{"id":"ModA","section":"explicit","values":[12],"ranges":[[10,15]],"roll":0},{"id":"Fixed","section":"implicit","values":[3],"ranges":[[3,3]]}]}
            {"type":"unique","name":"Old Random Unique","base":"B","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Fixed","section":"explicit","values":[3],"ranges":[[3,3]]}]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var unique = catalog.Uniques[0];
        var pool = Assert.Single(unique.Rolls!);
        Assert.Equal("family", pool.Distinct);
        Assert.Equal(2, pool.Options.Count);
        var first = pool.Options[0];
        Assert.Equal(("ModA", 0.25, "Elemental Overload"), (first.Id, first.Weight, first.Label));
        Assert.Equal([12], first.Values);
        Assert.Equal([(10, 15)], first.Ranges);
        var second = pool.Options[1];
        Assert.Equal(("ModB", 1.0, (string?)null), (second.Id, second.Weight, second.Label));
        Assert.Equal([1], second.Values);
        Assert.Equal([(1, 2)], second.Ranges);
        Assert.Equal(0, unique.Mods[0].Roll);
        Assert.Null(unique.Mods[1].Roll);
        var old = catalog.Uniques[1];
        Assert.Null(old.Rolls);
        Assert.Null(old.Mods[0].Roll);
    }

    [Fact]
    public void A_catalog_with_crafting_sources_keeps_them_and_marks_legacy_mods()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """
            {"type":"source","id":"beastcraft","name":"Beastcrafted"}
            {"type":"source","id":"beastcraft","name":"Duplicate"}
            {"type":"source","id":"","name":"Missing id"}
            {"type":"source","id":"incursion","name":""}
            {"type":"mod","id":"EssenceMod","name":"Essenced","generation":1,"domain":1,"level":1,"families":[0],"tags":[],"sources":["beastcraft","incursion"],"legacy":false,"stats":[{"id":"base_maximum_life","min":1,"max":2}]}
            {"type":"mod","id":"LegacyMod","name":"Old","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"sources":null,"legacy":true,"stats":[{"id":"mana_+%","min":-1,"max":-1}]}
            {"type":"mod","id":"EnchantMod","name":"Enchanted","generation":10,"domain":1,"level":1,"families":[2],"tags":[],"stats":[{"id":"base_maximum_life","min":1,"max":1}]}
            {"type":"mod","id":"ImplicitMod","name":"Implicit","generation":3,"domain":1,"level":1,"families":[3],"tags":[],"stats":[{"id":"base_maximum_life","min":1,"max":1}]}
            """);

        Assert.Equal([("beastcraft", "Beastcrafted"), ("incursion", "incursion")],
            catalog.Sources.Select(s => (s.Id, s.Name)));
        Assert.Equal(["beastcraft", "incursion"], catalog.Mods["EssenceMod"].Sources);
        Assert.False(catalog.Mods["EssenceMod"].Legacy);
        Assert.Null(catalog.Mods["LegacyMod"].Sources);
        Assert.True(catalog.Mods["LegacyMod"].Legacy);
        Assert.Equal("explicit", catalog.Mods["EssenceMod"].DefaultSection);
        Assert.Equal("explicit", catalog.Mods["LegacyMod"].DefaultSection);
        Assert.Equal("enchant", catalog.Mods["EnchantMod"].DefaultSection);
        Assert.Equal("implicit", catalog.Mods["ImplicitMod"].DefaultSection);

        // A Gateway from before crafting sources: the additive fields are simply absent.
        var older = CrafterCatalog.Parse(Lines);
        Assert.Empty(older.Sources);
        Assert.Null(older.Mods["IncreasedLife6"].Sources);
        Assert.False(older.Mods["IncreasedLife6"].Legacy);
        Assert.Equal("explicit", older.Mods["IncreasedLife6"].DefaultSection);
    }

    [Fact]
    public void A_quality_line_and_a_bases_quality_types_are_read()
    {
        const string lines = """
            {"type":"quality","id":"JewelleryElementalQuality","name":"Quality (Elemental Damage Modifiers)","item":"Turbulent Catalyst","tags":["elemental_damage"],"raises":["implicit","prefix","suffix","explicit"]}
            {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"qualityTypes":["JewelleryElementalQuality","Unknown"]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var quality = catalog.Qualities["JewelleryElementalQuality"];
        Assert.Equal("Turbulent Catalyst", quality.Item);
        Assert.Equal(["elemental_damage"], quality.Tags);
        Assert.Equal(["implicit", "prefix", "suffix", "explicit"], quality.Raises);
        Assert.Equal(["JewelleryElementalQuality", "Unknown"], catalog.Bases[0].QualityTypes);
        Assert.Equal([quality], catalog.QualitiesOf(catalog.Bases[0]));
    }

    [Fact]
    public void A_quality_type_raises_only_the_mods_it_names_and_truncates_toward_zero()
    {
        var quality = new CraftQuality("Elemental", "Quality (Elemental Damage Modifiers)", "Turbulent Catalyst", ["elemental_damage"], ["prefix", "implicit"]);
        var fire = new CraftMod("Fire1", "", 1, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)]);
        var prefix = new CraftedMod { Id = "Fire1", Section = "explicit", Values = [15] };
        Assert.Equal([19], CrafterCatalog.Raised(prefix, fire, quality, 30).Values);

        var suffix = new CraftMod("Fire2", "", 2, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)]);
        var suffixMod = new CraftedMod { Id = "Fire2", Section = "explicit", Values = [15] };
        Assert.Same(suffixMod, CrafterCatalog.Raised(suffixMod, suffix, quality, 30));

        var mana = new CraftMod("Mana1", "", 1, 1, 1, [0], ["mana"], [new CraftStat("mana", 10, 20)]);
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, mana, quality, 30));

        var unscalable = new CraftMod("Fire3", "", 1, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)], Unscalable: true);
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, unscalable, quality, 30));
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, fire, null, 30));
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, fire, quality, 0));

        // -15 times 1.3 is -19.5: toward zero, -19.
        var cold = new CraftMod("Cold1", "", 3, 1, 1, [0], ["elemental_damage"], [new CraftStat("cold", -20, -10)]);
        var rolled = new CraftedMod { Id = "Cold1", Section = "implicit", Values = [-15] };
        Assert.Equal([-19], CrafterCatalog.Raised(rolled, cold, quality, 30).Values);
    }

    [Fact]
    public void A_quality_type_is_in_the_spec_only_with_an_ordinary_quality_above_zero()
    {
        var item = new CraftedItem { Base = "B", Rarity = "normal", QualityType = "JewelleryElementalQuality", Quality = 20 };
        Assert.Contains("\"qualityType\":\"JewelleryElementalQuality\"", item.Spec());
        item.Quality = 0;
        Assert.DoesNotContain("qualityType", item.Spec());
    }

    [Fact]
    public void A_line_break_in_a_description_makes_two_lines()
    {
        var description = new StatDescription(["charges"], [new DescriptionVariant(["#"], @"Used {0} times\nDoes not Queue", [])]);
        var mod = new CraftMod("Charges1", "", 1, 1, 1, [0], [], [new CraftStat("charges", 3, 3)]);
        Assert.Equal(["Used 3 times", "Does not Queue"], ModText.Lines(mod, _ => description, [3]));
    }

    [Fact]
    public void A_Gateway_is_only_asked_for_the_crafter_when_its_assembly_has_the_hook()
    {
        // One built before the hook would take `crafter` for a normal start; its assembly is read, not run.
        string folder = Directory.CreateTempSubdirectory("waypoint-crafter-").FullName;
        try
        {
            string with = Assembly(folder, "WithHook", "ItemCrafter"), without = Assembly(folder, "WithoutHook", "ItemRolls");
            Assert.True(CrafterCatalog.HasCrafter(with));
            Assert.False(CrafterCatalog.HasCrafter(without));
            Assert.False(CrafterCatalog.HasCrafter(Path.Combine(folder, "missing.dll")));
            File.WriteAllText(Path.Combine(folder, "text.dll"), "not an assembly");
            Assert.False(CrafterCatalog.HasCrafter(Path.Combine(folder, "text.dll")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void A_releases_Gateway_is_read_from_the_assembly_beside_its_host()
    {
        Assert.Equal(Path.Combine("app", "GameServer.Gateway.dll"), CrafterCatalog.GatewayAssembly(Path.Combine("app", "GameServer.Gateway.exe")));
        Assert.Equal(Path.Combine("app", "GameServer.Gateway.dll"), CrafterCatalog.GatewayAssembly(Path.Combine("app", "GameServer.Gateway")));
        string built = Path.Combine("src", "GameServer.Gateway", "bin", "Debug", "net10.0", "GameServer.Gateway.dll");
        Assert.Equal(built, CrafterCatalog.GatewayAssembly(built));
    }

    /// <summary>A small assembly on disk that defines one type, as a Gateway build defines ItemCrafter.</summary>
    static string Assembly(string folder, string name, string type)
    {
        var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName(name), typeof(object).Assembly);
        builder.DefineDynamicModule(name).DefineType(type, System.Reflection.TypeAttributes.Public).CreateType();
        string file = Path.Combine(folder, name + ".dll");
        builder.Save(file);
        return file;
    }

    [Fact]
    public void A_window_stays_inside_its_monitor()
    {
        // Centred on a small owner in a corner: moved, as far as it takes and no further.
        Assert.Equal((0, 0, 1320, 840), FormWindow.Fit((-210, -140, 1320, 840), (0, 0, 1920, 1040)));
        // Larger than a laptop's screen at 150%.
        Assert.Equal((0, 0, 1280, 672), FormWindow.Fit((-20, -84, 1320, 840), (0, 0, 1280, 672)));
        // Already inside, on a monitor to the left of the main one: left alone.
        Assert.Equal((-1800, 100, 1320, 840), FormWindow.Fit((-1800, 100, 1320, 840), (-1920, 0, 1920, 1040)));
    }
}
