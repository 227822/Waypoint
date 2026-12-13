using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Waypoint.Pob;

// ---------------------------------------------------------------------------
// ModCatalog (PR #114: ModStat(Id, Name, ...), TalismanEnchantment, Vestigial, no Stat.g.cs coupling)
// ---------------------------------------------------------------------------

internal sealed class ModCatalog
{
    public sealed record ModStat(uint Id, string Name, int Min, int Max, bool Local = false, bool Scalable = true);

    public sealed record Mod(
        int Row,
        string Id,
        ushort Hash,
        string Name,
        int Domain,
        int GenerationType,
        int Level,
        IReadOnlyList<ModStat> Stats)
    {
        public IReadOnlyList<int> Families { get; init; } = [];
        public IReadOnlyList<(string Tag, int Weight)> SpawnWeights { get; init; } = [];
        public IReadOnlyList<(string Tag, int Weight)> GenerationWeights { get; init; } = [];
        public IReadOnlyList<int> CraftingClasses { get; init; } = [];
        public bool FitsCraft(int itemClass) => Domain == 9 && (CraftingClasses.Count == 0 || CraftingClasses.Contains(itemClass));
        public bool IsMutation => Id.StartsWith("Mutated", StringComparison.Ordinal);

        public bool BelongsToMutation(string? prefix) => prefix is not null && Id.StartsWith(prefix, StringComparison.Ordinal)
            && Id.Length > prefix.Length && !char.IsDigit(Id[prefix.Length]);

        public PobItemInfluence Influence { get; init; }
        public IReadOnlyList<string>? ElevatedInfluenceTags { get; init; }
        public bool FitsAffixTags(IReadOnlySet<string> tags) =>
            ElevatedInfluenceTags is { } elevated ? elevated.Any(tags.Contains) : WeightFor(tags) > 0;
        public bool EssenceOnly { get; init; }
        public string ModType { get; init; } = "";
        public IReadOnlySet<string> Tags { get; init; } = new HashSet<string>();
        public int? BuffTemplate { get; init; }
        public string MonsterOnDeath { get; init; } = "";
        public int GrantedEffects { get; init; }
        public bool Unscalable { get; init; }

        public int WeightFor(IReadOnlySet<string> tags)
        {
            int weight = SpawnWeights.FirstOrDefault(w => tags.Contains(w.Tag)).Weight;
            if (weight > 0 && GenerationWeights.FirstOrDefault(w => tags.Contains(w.Tag)) is { Tag: not null } g)
                weight = weight * g.Weight / 100;
            return weight;
        }

        /// <summary>An enchantment: GenerationType 10, or a 3.29 talisman enchantment (TalismanEnchant*).</summary>
        public bool Enchantment => GenerationType == 10 || TalismanEnchantment;
        public bool TalismanEnchantment => GenerationType == 3 && Id.StartsWith("TalismanEnchant", StringComparison.Ordinal);

        /// <summary>A 3.29 vestigial implicit: Divergent copy of a unique modifier.</summary>
        public bool Vestigial => GenerationType == 3 && Id.StartsWith("Divergent", StringComparison.Ordinal);

        public PobModSection DefaultSection =>
            Enchantment ? PobModSection.Enchant : GenerationType is 1 or 2 ? PobModSection.Explicit : PobModSection.Implicit;

        public override string ToString() => $"{Id} (row {Row})";
    }

    readonly List<Mod> _rows;
    readonly Dictionary<ushort, Mod> _byHash;
    readonly Dictionary<string, Mod> _byId;

    public ModCatalog(PobDataContext context, bool ruthless = false)
    {
        (_rows, _byHash, _byId) = Load(context, ruthless);
    }

    public bool Loaded => _rows.Count > 0;
    public Mod? Row(int row) => row >= 0 && row < _rows.Count ? _rows[row] : null;
    public Mod? ByHash(ushort hash) => _byHash.GetValueOrDefault(hash);
    public Mod? ById(string id) => _byId.GetValueOrDefault(id);
    public IReadOnlyList<Mod> All => _rows;

    static (List<Mod>, Dictionary<ushort, Mod>, Dictionary<string, Mod>) Load(PobDataContext ctx, bool ruthless)
    {
        var rows = new List<Mod>();
        if (!ctx.HasTable("Mods") || !ctx.HasTable("Stats"))
            return (rows, [], []);

        var statsTable = ctx.Table("Stats");
        var stats = new (string Id, bool Local, bool Scalable)[statsTable.Count];
        bool hasIsScalable = statsTable.HasColumn("IsScalable");
        for (int i = 0; i < statsTable.Count; i++)
        {
            var r = statsTable[i];
            stats[i] = (
                r.Text("Id") ?? "",
                r.BoolOrFalse("IsLocal"),
                !hasIsScalable || r.BoolOrFalse("IsScalable"));
        }

        string[] modTypes = ctx.HasTable("ModType")
            ? [.. ctx.Table("ModType").Select(r => r.Text("Name") ?? "")]
            : [];

        string[] tags = ctx.HasTable("Tags")
            ? [.. ctx.Table("Tags").Select(r => r.Text("Id") ?? "")]
            : [];

        List<(string, int)> Weights(PobClientRow r, string keysCol, string valuesCol)
        {
            int[] k = r.Ints(keysCol);
            int[] v = r.Ints(valuesCol);
            int len = Math.Min(k.Length, v.Length);
            var list = new List<(string, int)>(len);
            for (int i = 0; i < len; i++)
                list.Add((k[i] >= 0 && k[i] < tags.Length ? tags[k[i]] : $"#{k[i]}", v[i]));
            return list;
        }

        var modsTable = ctx.Table("Mods");
        // Elevated affixes retain their class-specific influence tags but have zero
        // spawn weight. Identify upgrade targets from the same catalogue as the items.
        var elevatedRows = ctx.TableOrEmpty("InfluenceModUpgrades").Where(r => r.BoolOrFalse("HighestTier"))
            .Select(r => r.IntOrNull("UpgradedMod")).OfType<int>().ToHashSet();
        var influenceTagIds = ctx.TableOrEmpty("InfluenceTags").Select(r => r.IntOrNull("Tag")).OfType<int>().ToHashSet();
        bool hasHardmode = modsTable.HasColumn("HasHardmodeStatValues");
        bool hasTagsKeys = modsTable.HasColumn("TagsKeys");
        bool hasImplicitTagsKeys = modsTable.HasColumn("ImplicitTagsKeys");
        bool hasIsUnscalable = modsTable.HasColumn("IsUnscalable");

        foreach (var r in modsTable)
        {
            bool alternate = ruthless && hasHardmode && r.BoolOrFalse("HasHardmodeStatValues");
            string suffix = alternate ? "Hardmode" : "";
            var modStats = new List<ModStat>();
            for (int i = 1; i <= 8; i++)
            {
                string keyCol = $"StatsKey{i}";
                if (!r.Has(keyCol) || r.IsNull(keyCol)) break;
                int key = r.Int(keyCol);
                var (statId, local, scalable) = key >= 0 && key < stats.Length ? stats[key] : ($"#{key}", false, false);
                modStats.Add(new ModStat(
                    (uint)key + 1,
                    statId,
                    r.Int($"Stat{i}Min{suffix}"),
                    r.Int($"Stat{i}Max{suffix}"),
                    local,
                    scalable));
            }

            var modTags = new HashSet<string>(StringComparer.Ordinal);
            if (hasTagsKeys)
                foreach (int k in r.Ints("TagsKeys"))
                    if (k >= 0 && k < tags.Length) modTags.Add(tags[k]);
            if (hasImplicitTagsKeys)
                foreach (int k in r.Ints("ImplicitTagsKeys"))
                    if (k >= 0 && k < tags.Length) modTags.Add(tags[k]);

            int? mt = r.IntOrNull("ModTypeKey");
            rows.Add(new Mod(
                rows.Count,
                r.Text("Id") ?? "",
                (ushort)r.Int("HASH16"),
                r.Text("Name") ?? "",
                r.Int("Domain"),
                r.Int("GenerationType"),
                r.Int("Level"),
                modStats)
            {
                Influence = r.IntOrNull("InfluenceTypes") is int influence and >= 0 and < 6
                    ? (PobItemInfluence)(1 << influence) : PobItemInfluence.None,
                ElevatedInfluenceTags = elevatedRows.Contains(r.Index)
                    ? r.Ints("SpawnWeight_TagsKeys").Where(k => k >= 0 && k < tags.Length && influenceTagIds.Contains(k))
                        .Select(k => tags[k]).ToArray()
                    : null,
                Families = r.Ints("Families"),
                CraftingClasses = r.Has("CraftingItemClassRestrictions") ? r.Ints("CraftingItemClassRestrictions") : [],
                SpawnWeights = Weights(r, "SpawnWeight_TagsKeys", "SpawnWeight_Values"),
                GenerationWeights = Weights(r, "GenerationWeight_TagsKeys", "GenerationWeight_Values"),
                EssenceOnly = r.BoolOrFalse("IsEssenceOnlyModifier"),
                ModType = mt is >= 0 && mt.Value < modTypes.Length ? modTypes[mt.Value] : "",
                BuffTemplate = r.IntOrNull("BuffTemplate1"),
                MonsterOnDeath = r.TextOrNull("MonsterOnDeath") ?? "",
                GrantedEffects = r.Has("GrantedEffectsPerLevelKeys") ? r.ArrayLength("GrantedEffectsPerLevelKeys") : 0,
                Unscalable = hasIsUnscalable && r.BoolOrFalse("IsUnscalable"),
                Tags = modTags,
            });
        }

        var byHash = new Dictionary<ushort, Mod>(rows.Count);
        var byId = new Dictionary<string, Mod>(rows.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var m in rows)
        {
            byHash.TryAdd(m.Hash, m);
            byId.TryAdd(m.Id, m);
        }
        return (rows, byHash, byId);
    }
}

// ---------------------------------------------------------------------------
// ItemCatalog
// ---------------------------------------------------------------------------

internal sealed class ItemCatalog
{
    readonly PobDataContext _ctx;
    readonly Lazy<(List<BaseType> Rows, string? Error)> _rows;
    readonly Lazy<Dictionary<int, GemType>> _gems;
    readonly Lazy<Dictionary<int, BaseDefences>> _defences;
    Dictionary<uint, BaseType>? _byHash;
    (BaseType[] All, Dictionary<string, BaseType[]> ByName)? _baseIndex;
    (BaseType Type, GemVariant Variant)[]? _obtainableGems;

    public ModCatalog Mods { get; }

    public ItemCatalog(PobDataContext ctx)
    {
        _ctx = ctx;
        Mods = new ModCatalog(ctx);
        _rows = new(() => Load(ctx, Mods));
        _gems = new(() => LoadGems(ctx, ruthless: false));
        _defences = new(() => LoadDefences(ctx));
    }

    public string? Error => _rows.Value.Error;
    public IReadOnlyList<BaseType> All => _rows.Value.Rows;
    public GemType? Gem(BaseType type) => _gems.Value.GetValueOrDefault(type.Row);
    public BaseDefences? Defences(BaseType type) => _defences.Value.TryGetValue(type.Row, out var value) ? value : null;

    public BaseType[] OrdinaryBases => GetBaseIndex().All;
    public BaseType[] BasesNamed(string name) => GetBaseIndex().ByName.GetValueOrDefault(name) ?? [];

    (BaseType[] All, Dictionary<string, BaseType[]> ByName) GetBaseIndex()
    {
        if (_baseIndex is { } cached) return cached;
        var all = All.Where(t => t.Supported && !t.Id.Contains("Royale", StringComparison.OrdinalIgnoreCase)).ToArray();
        var byName = all.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        _baseIndex = (all, byName);
        return _baseIndex.Value;
    }

    public (BaseType Type, GemVariant Variant)[] ObtainableGems =>
        _obtainableGems ??= All
            .Where(t => t.Supported && !t.Id.Contains("Royale", StringComparison.OrdinalIgnoreCase) && Gem(t) is not null)
            .SelectMany(t => Gem(t)!.Variants.Where(v => v.Creatable).Select(v => (t, v)))
            .ToArray();

    public IEnumerable<int> GemEffects(NativeItem gem)
    {
        _byHash ??= All.GroupBy(t => t.Hash).ToDictionary(g => g.Key, g => g.First());
        var type = _byHash.GetValueOrDefault(gem.TypeHash);
        if (type is null || Gem(type) is not { IsSupport: false } g) yield break;
        var activeEffects = NativeActiveEffects.Load(_ctx);
        var v = g.Variant(gem.GemVariant);
        if (activeEffects.Contains(v.Effect)) yield return v.Effect;
        if (activeEffects.Contains(v.Effect2)) yield return v.Effect2;
    }

    public static NativeItem Create(BaseType type, IReadOnlyList<ItemSocket>? sockets = null,
        IReadOnlyList<byte>? links = null, byte? defenceBaseRoll = null) =>
        new(type.Hash, type.Components, type.VisualIdentity)
        {
            Charges = type.MaxCharges,
            Sockets = sockets ?? [],
            Links = links,
            DefenceBaseRoll = defenceBaseRoll ?? 0,
            Mods = [],
        };

    public sealed record BaseType(
        int Row,
        string Id,
        string Name,
        uint Hash,
        byte Width,
        byte Height,
        ushort VisualIdentity,
        IReadOnlyList<string> Components,
        int MaxCharges,
        string Class = "",
        byte Stance = 0xff,
        int DropLevel = 0,
        ushort MaxStack = 1,
        int FullStackRow = -1,
        IReadOnlyList<ModCatalog.Mod>? Implicits = null)
    {
        public IReadOnlySet<string> Tags { get; init; } = new HashSet<string>();
        public int ModDomain { get; init; } = 1;
        public int ClassRow { get; init; } = -1;
        public bool Supported => Components.Count > 0 && NativeItem.CanSerialize(Components);
        public override string ToString() => $"{Name} ({Id}, row {Row})";
    }

    public sealed record GemVariant(int Index, string Name, int Effect, int Effect2, bool Creatable)
    {
        public string Id { get; init; } = "";
    }

    public sealed record GemType(int Row, bool IsSupport, IReadOnlyList<GemVariant> Variants, IReadOnlyList<int> Thresholds)
    {
        public int Colour { get; init; }
        public bool IsVaalOrAwakened { get; init; }
        public bool IsVaal { get; init; }
        public int MaxLevel => Thresholds.Count;
        public int ExperienceFor(int level) => Thresholds.Count == 0 ? 0 : Thresholds[Math.Clamp(level, 1, MaxLevel) - 1];
        public GemVariant Variant(int index) => index > 0 && index < Variants.Count ? Variants[index] : Variants[0];
    }

    public readonly record struct BaseDefences(
        int ArmourMin,
        int ArmourMax,
        int EvasionMin,
        int EvasionMax,
        int EnergyShieldMin = 0,
        int EnergyShieldMax = 0,
        int WardMin = 0,
        int WardMax = 0)
    {
        public (int Armour, int Evasion, int EnergyShield) AtRoll(byte roll)
        {
            if (roll > NativeItem.SpecialDefenceBaseRoll)
                throw new ArgumentOutOfRangeException(nameof(roll), roll, "Defence base roll must be 0..32.");
            int effective = roll == NativeItem.SpecialDefenceBaseRoll ? 0 : roll;
            int At(int minimum, int maximum) =>
                (int)(minimum + (((long)maximum - minimum) * effective + 15) / NativeItem.MaximumDefenceBaseRoll);
            return (At(ArmourMin, ArmourMax), At(EvasionMin, EvasionMax), At(EnergyShieldMin, EnergyShieldMax));
        }
    }

    static Dictionary<int, BaseDefences> LoadDefences(PobDataContext ctx)
    {
        var result = new Dictionary<int, BaseDefences>();
        if (!ctx.HasTable("ArmourTypes")) return result;
        foreach (var r in ctx.Table("ArmourTypes"))
        {
            if (r.IntOrNull("BaseItemTypesKey") is not int key) continue;
            result[Math.Max(0, key)] = new BaseDefences(
                r.Int("ArmourMin"),
                r.Int("ArmourMax"),
                r.Int("EvasionMin"),
                r.Int("EvasionMax"),
                r.IntOrNull("EnergyShieldMin") ?? 0,
                r.IntOrNull("EnergyShieldMax") ?? 0,
                r.IntOrNull("WardMin") ?? 0,
                r.IntOrNull("WardMax") ?? 0);
        }
        return result;
    }

    static Dictionary<int, GemType> LoadGems(PobDataContext ctx, bool ruthless)
    {
        var result = new Dictionary<int, GemType>();
        string[] needed = ["SkillGems", "GemEffects", "BaseItemTypes", "ItemExperiencePerLevel", "ItemExperienceTypes"];
        if (needed.Any(n => !ctx.HasTable(n))) return result;

        var g = ctx.Table("SkillGems");
        var e = ctx.Table("GemEffects");
        var b = ctx.Table("BaseItemTypes");
        var x = ctx.Table("ItemExperiencePerLevel");

        int Effect(PobClientRow r, string name) =>
            ruthless && r.IntOrNull(name + "Hardmode") is int alt and >= 0 ? alt : r.IntOrNull(name) ?? -1;

        var thresholds = x.GroupBy(r => r.IntOrNull("ItemExperienceType") ?? -1)
            .ToDictionary(
                t => t.Key,
                t => (IReadOnlyList<int>)[.. t.OrderBy(r => r.IntOrNull("ItemCurrentLevel") ?? -1).Select(r => r.IntOrNull("Experience") ?? 0)]);

        string Name(int row) => e[row].Text("Name") ?? "";
        var regular = new Dictionary<int, string>();
        var rows = new List<(int BaseRow, PobClientRow Row, string BaseName)>();

        foreach (var r in g)
        {
            int baseRow = r.IntOrNull("BaseItemTypesKey") ?? -1;
            if (baseRow < 0 || baseRow >= b.Count) continue;
            string baseName = b[baseRow].Text("Name") ?? "";
            rows.Add((baseRow, r, baseName));
            if (r.BoolOrFalse("IsVaalVariant") || baseName.StartsWith('[')) continue;
            int[] variantRows = r.Ints("GemVariants");
            for (int i = 0; i < variantRows.Length; i++)
            {
                int v = variantRows[i];
                if (v < 0 || v >= e.Count) continue;
                if (Effect(e[v], "GrantedEffect") is int ge and >= 0 && !Name(v).StartsWith("[DNT]", StringComparison.Ordinal))
                    regular.TryAdd(ge, i == 0 ? baseName : Name(v));
            }
        }

        foreach (var (baseRow, r, baseName) in rows)
        {
            bool vaal = r.BoolOrFalse("IsVaalVariant");
            int expType = r.IntOrNull("ItemExperienceType") ?? -1;
            bool rowCreatable = !baseName.StartsWith('[') && !baseName.StartsWith("WIP", StringComparison.Ordinal);
            var variants = new List<GemVariant>();
            int[] variantRows = r.Ints("GemVariants");
            for (int i = 0; i < variantRows.Length; i++)
            {
                int v = variantRows[i];
                if (v < 0 || v >= e.Count) continue;
                int effect = Effect(e[v], "GrantedEffect");
                int effect2 = Effect(e[v], "GrantedEffect2");
                string name = i == 0 ? baseName : Name(v);
                bool creatable = rowCreatable && !name.StartsWith("[DNT]", StringComparison.Ordinal);
                if (vaal && effect2 >= 0)
                {
                    creatable &= regular.TryGetValue(effect2, out var baseSkill);
                    if (i > 0 && baseSkill is not null) name = "Vaal " + baseSkill;
                }
                variants.Add(new GemVariant(i, name, effect, effect2, creatable)
                {
                    Id = e[v].TextOrNull("Id") ?? "",
                });
            }
            if (variants.Count == 0) continue;
            result.TryAdd(baseRow, new GemType(
                baseRow,
                r.BoolOrFalse("IsSupport"),
                variants,
                thresholds.GetValueOrDefault(expType) ?? [])
            {
                Colour = r.IntOrNull("GemColour") ?? 0,
                IsVaal = vaal,
                IsVaalOrAwakened = vaal || (r.IntOrNull("RegularVariant") ?? -1) >= 0,
            });
        }

        return result;
    }

    static (List<BaseType>, string?) Load(PobDataContext ctx, ModCatalog mods)
    {
        if (!ctx.HasTable("BaseItemTypes") || !ctx.HasTable("ItemVisualIdentity"))
            return ([], "BaseItemTypes or ItemVisualIdentity is missing from data/client.db.");

        var components = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var itemTags = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        if (ctx.HasTable("item_types"))
        {
            foreach (var t in ctx.Table("item_types"))
            {
                string typeId = t.Text("type") ?? "";
                int read = t.IntOrNull("read") ?? 0;
                components[typeId] = [.. t.Texts("components").Take(read)];
                if (t.Has("tags"))
                    itemTags[typeId] = t.Texts("tags");
            }
        }
        else
        {
            string typesFile = Path.Combine(ctx.DataDirectory, "item-types.json");
            if (!File.Exists(typesFile))
                return ([], "item_types table is missing from data/client.db and data/item-types.json was not found.");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(typesFile));
            foreach (var t in doc.RootElement.GetProperty("types").EnumerateArray())
            {
                string typeId = t.GetProperty("type").GetString() ?? "";
                int read = t.GetProperty("read").GetInt32();
                components[typeId] = [.. t.GetProperty("components").EnumerateArray().Take(read).Select(c => c.GetString() ?? "")];
                if (t.TryGetProperty("tags", out var tg))
                    itemTags[typeId] = [.. tg.EnumerateArray().Select(x => x.GetString() ?? "")];
            }
        }

        ushort[] visualHashes = [.. ctx.Table("ItemVisualIdentity").Select(r => (ushort)r.Int("HASH16"))];

        var charges = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ctx.HasTable("ComponentCharges"))
            foreach (var r in ctx.Table("ComponentCharges"))
                charges[r.Text("BaseItemTypesKey") ?? ""] = r.Int("MaxCharges");

        var stackSizes = new Dictionary<int, ushort>();
        var fullStacks = new Dictionary<int, int>();
        if (ctx.HasTable("CurrencyItems"))
        {
            foreach (var r in ctx.Table("CurrencyItems"))
            {
                if (r.IntOrNull("BaseItemTypesKey") is int b && r.Int("StackSize") is > 1 and var size)
                {
                    stackSizes.TryAdd(b, (ushort)Math.Min(size, ushort.MaxValue));
                    if (r.IntOrNull("FullStack_BaseItemTypesKey") is int full) fullStacks.TryAdd(b, full);
                }
            }
        }

        string[] classes = ctx.HasTable("ItemClasses")
            ? [.. ctx.Table("ItemClasses").Select(r => r.Text("Id") ?? "")]
            : [];
        byte[] stances = ctx.HasTable("ItemClasses")
            ? [.. ctx.Table("ItemClasses").Select(r => r.IntOrNull("ItemStance") is int s ? (byte)s : (byte)0xff)]
            : [];
        string[] tagIds = ctx.HasTable("Tags")
            ? [.. ctx.Table("Tags").Select(r => r.Text("Id") ?? "")]
            : [];

        var rows = new List<BaseType>();
        foreach (var r in ctx.Table("BaseItemTypes"))
        {
            string id = r.Text("Id") ?? "";
            var itemComponents = components.GetValueOrDefault(id) ?? [];
            int visual = r.IntOrNull("ItemVisualIdentity") ?? -1;
            int? classRow = r.IntOrNull("ItemClassesKey");
            int? stance = r.IntOrNull("ItemStance");

            var baseTags = new HashSet<string>(itemTags.GetValueOrDefault(id) ?? [], StringComparer.Ordinal);
            foreach (int k in r.Ints("TagsKeys"))
                if (k >= 0 && k < tagIds.Length) baseTags.Add(tagIds[k]);

            var implicits = r.Ints("Implicit_ModsKeys")
                .Select(k => mods.Row(k))
                .OfType<ModCatalog.Mod>()
                .ToArray();

            rows.Add(new BaseType(
                rows.Count,
                id,
                r.Text("Name") ?? "",
                r.UInt("HASH32"),
                (byte)r.Int("Width"),
                (byte)r.Int("Height"),
                visual >= 0 && visual < visualHashes.Length ? visualHashes[visual] : (ushort)0,
                itemComponents,
                charges.GetValueOrDefault(id),
                classRow is >= 0 && classRow.Value < classes.Length ? classes[classRow.Value] : "",
                stance is int st ? (byte)st : classRow is >= 0 && classRow.Value < stances.Length ? stances[classRow.Value] : (byte)0xff,
                r.Int("DropLevel"),
                itemComponents.Contains("Stack") ? stackSizes.GetValueOrDefault(rows.Count, (ushort)1) : (ushort)1,
                fullStacks.GetValueOrDefault(rows.Count, -1),
                implicits)
            {
                Tags = baseTags,
                ModDomain = r.Int("ModDomain"),
                ClassRow = classRow ?? -1,
            });
        }

        return (rows, null);
    }
}

// ---------------------------------------------------------------------------
// CatalystQuality & HeistModifierMagnitudes (dynamic stat resolution by Name)
// ---------------------------------------------------------------------------

internal static class CatalystQuality
{
    public sealed record Rule(IReadOnlySet<string> Tags, bool Explicit, bool Implicit, bool Prefix, bool Suffix, bool Enchant)
    {
        public bool Matches(ItemMod mod, ModCatalog.Mod row) => (mod.Section switch
        {
            PobModSection.Implicit => Implicit,
            PobModSection.Explicit => Explicit || Prefix && row.GenerationType == 1 || Suffix && row.GenerationType == 2,
            PobModSection.Enchant => Enchant,
            _ => false,
        }) && (Tags.Count == 0 || row.Tags.Any(Tags.Contains));
    }

    public static Rule? For(NativeItem item, PobDataContext ctx)
    {
        if (item.Quality == 0 || item.AlternateQualityType is not byte quality) return null;
        var rules = ctx.Shared("catalyst-rules", static c =>
        {
            var next = new Dictionary<byte, Rule>();
            if (!c.HasTable("Tags") || !c.HasTable("ModEffectStats") || !c.HasTable("AlternateQualityTypes"))
                return next;
            string[] tags = [.. c.Table("Tags").Select(r => r.Text("Id") ?? "")];
            var effects = c.Table("ModEffectStats");
            int index = 0;
            foreach (var row in c.Table("AlternateQualityTypes"))
            {
                int at = index++;
                if (row.IntOrNull("ModEffectStat") is not int effect || effect < 0 || effect >= effects.Count) continue;
                var rule = effects[effect];
                var ruleTags = rule.Ints("TagsKeys").Where(t => t >= 0 && t < tags.Length).Select(t => tags[t]).ToHashSet(StringComparer.Ordinal);
                next[checked((byte)at)] = new Rule(
                    ruleTags,
                    rule.BoolOrFalse("ApplyToExplicit"),
                    rule.BoolOrFalse("ApplyToImplicit"),
                    rule.BoolOrFalse("ApplyToPrefix"),
                    rule.BoolOrFalse("ApplyToSuffix"),
                    rule.BoolOrFalse("ApplyToEnchant"));
            }
            return next;
        });
        return rules.GetValueOrDefault(quality);
    }
}

internal static class HeistModifierMagnitudes
{
    const string LocalEnchantStatMagnitude = "local_enchant_stat_magnitude_+%";
    const string LocalImplicitStatMagnitude = "local_implicit_stat_magnitude_+%";

    public static ItemModStats.ModifierValueRule? For(NativeItem item, ModCatalog mods, PobDataContext ctx)
    {
        Dictionary<string, long>? effects = null;
        var catalyst = CatalystQuality.For(item, ctx);
        long enchantEffect = 0;
        long implicitEffect = 0;
        bool hasEffectStat = false;

        foreach (var mod in item.Mods)
        {
            if (mods.ByHash(mod.Hash) is not { } row) continue;
            for (int index = 0; index < row.Stats.Count && index < mod.Values.Count; index++)
            {
                string statName = row.Stats[index].Name;
                if (statName == LocalEnchantStatMagnitude)
                {
                    enchantEffect += mod.Values[index];
                    hasEffectStat = true;
                    continue;
                }
                if (statName == LocalImplicitStatMagnitude)
                {
                    implicitEffect += mod.Values[index];
                    hasEffectStat = true;
                    continue;
                }
                if (Tag(statName) is not { } tag) continue;
                hasEffectStat = true;
                if (mod.Section != PobModSection.Enchant) continue;
                effects ??= new Dictionary<string, long>(StringComparer.Ordinal);
                effects[tag] = effects.GetValueOrDefault(tag) + mod.Values[index];
            }
        }

        return hasEffectStat || catalyst is not null ? Adjust : null;

        int? Adjust(ItemMod mod, ModCatalog.Mod row, int index, long ordinaryEffect)
        {
            var stat = row.Stats[index];
            int value = mod.Values[index];
            if (Tag(stat.Name) is not null || stat.Name == LocalEnchantStatMagnitude || stat.Name == LocalImplicitStatMagnitude)
                return value;
            if (row.Unscalable || row.GrantedEffects != 0 || !stat.Scalable)
                return null;

            long effect = 0;
            if (mod.Section == PobModSection.Explicit && effects is not null)
                foreach (var (tag, percent) in effects)
                    if (row.Tags.Contains(tag)) effect += percent;
            if (catalyst?.Matches(mod, row) == true) effect += item.Quality;
            if (mod.Section == PobModSection.Enchant) effect += enchantEffect;
            if (mod.Section == PobModSection.Implicit) effect += implicitEffect;
            if (effect == 0) return null;

            decimal scaled = (decimal)value * (100 + ordinaryEffect + effect) / 100;
            return (int)Math.Clamp(decimal.Truncate(scaled), int.MinValue, int.MaxValue);
        }
    }

    static string? Tag(string id)
    {
        const string prefix = "heist_enchantment_", suffix = "_mod_effect_+%";
        if (id.Length <= prefix.Length + suffix.Length || !id.StartsWith(prefix, StringComparison.Ordinal) || !id.EndsWith(suffix, StringComparison.Ordinal))
            return null;
        return id[prefix.Length..^suffix.Length] switch
        {
            "defence" => "defences",
            "casterdamage" => "caster_damage",
            var tag => tag,
        };
    }
}

internal static class ItemModStats
{
    public delegate int? ModifierValueRule(ItemMod mod, ModCatalog.Mod row, int statIndex, long ordinaryEffect);

    public static Dictionary<string, int> Local(NativeItem item, ModCatalog mods, PobDataContext ctx)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        long All(string name) => item.Mods.Sum(m => mods.ByHash(m.Hash) is { } row
            ? row.Stats.Select((s, i) => s.Name == name && i < m.Values.Count ? (long)m.Values[i] : 0).Sum() : 0);

        long explicitEffect = All("local_explicit_mod_effect_+%");
        long prefix = All("local_prefix_mod_effect_+%");
        long suffix = All("local_suffix_mod_effect_+%");
        var rule = HeistModifierMagnitudes.For(item, mods, ctx);

        foreach (var mod in item.Mods)
        {
            if (mods.ByHash(mod.Hash) is not { } row) continue;
            for (int i = 0; i < row.Stats.Count && i < mod.Values.Count; i++)
            {
                if (!row.Stats[i].Local) continue;
                long pct = mod.Section != PobModSection.Explicit ? 0
                    : explicitEffect + (row.GenerationType == 1 ? prefix : row.GenerationType == 2 ? suffix : 0);
                string id = row.Stats[i].Name;
                int value = id is "local_explicit_mod_effect_+%" or "local_prefix_mod_effect_+%" or "local_suffix_mod_effect_+%"
                    ? mod.Values[i]
                    : rule?.Invoke(mod, row, i, pct)
                        ?? (int)Math.Clamp(Math.Floor((decimal)mod.Values[i] * (100 + pct) / 100), int.MinValue, int.MaxValue);
                result[id] = (int)Math.Clamp((long)result.GetValueOrDefault(id) + value, int.MinValue, int.MaxValue);
            }
        }
        return result;
    }
}

internal static class ItemDefences
{
    public static (int Armour, int Evasion, int EnergyShield) Calculate(
        NativeItem item, ItemCatalog.BaseDefences defences, ModCatalog mods, PobDataContext ctx, byte? baseRoll = null) =>
        CalculateLocal(defences.AtRoll(baseRoll ?? item.DefenceBaseRoll), ItemModStats.Local(item, mods, ctx), item.Quality);

    public static int Ward(NativeItem item, ItemCatalog.BaseDefences defences, ModCatalog mods, PobDataContext ctx, byte? baseRoll = null)
    {
        int roll = baseRoll ?? item.DefenceBaseRoll;
        if (roll > NativeItem.SpecialDefenceBaseRoll) throw new ArgumentOutOfRangeException(nameof(baseRoll));
        if (roll == NativeItem.SpecialDefenceBaseRoll) roll = 0;
        long basis = defences.WardMin + (((long)defences.WardMax - defences.WardMin) * roll + 15) / 31;
        var local = ItemModStats.Local(item, mods, ctx);
        long quality = local.GetValueOrDefault("local_quality_does_not_increase_defences") != 0 ? 0
            : Math.Max(0L, (long)item.Quality + local.GetValueOrDefault("local_item_quality_+"));
        float factor = Math.Max(0f, 1f + local.GetValueOrDefault("local_ward_+%") * 0.01f) * (1f + quality * 0.01f);
        float value = Math.Max(0L, basis + local.GetValueOrDefault("local_ward")) * factor + 0.5f;
        return value >= int.MaxValue ? int.MaxValue : (int)value;
    }

    static (int Armour, int Evasion, int EnergyShield) CalculateLocal(
        (int Armour, int Evasion, int EnergyShield) basis, IReadOnlyDictionary<string, int> local, int itemQuality)
    {
        long Get(string name) => local.GetValueOrDefault(name);
        long quality = Get("local_quality_does_not_increase_defences") != 0 ? 0
            : Math.Max(0L, (long)itemQuality + Get("local_item_quality_+"));
        int Rating(int b, long added, long increased)
        {
            float factor = Math.Max(0f, 1f + increased * 0.01f) * (1f + quality * 0.01f);
            float value = Math.Max(0L, b + added) * factor + 0.5f;
            return value >= int.MaxValue ? int.MaxValue : (int)value;
        }

        long shared = Get("local_armour_and_evasion_+%") + Get("local_armour_and_evasion_and_energy_shield_+%");
        int armour = Rating(basis.Armour, Get("local_base_physical_damage_reduction_rating"),
            Get("local_physical_damage_reduction_rating_+%") + Get("local_armour_and_energy_shield_+%") + shared);
        int evasion = Rating(basis.Evasion, Get("local_base_evasion_rating") + Get("local_evasion_rating_and_energy_shield"),
            Get("local_evasion_rating_+%") + Get("local_evasion_and_energy_shield_+%") + shared);
        int energyShield = Get("local_no_energy_shield") != 0
            || Get("local_unique_tabula_rasa_no_requirement_or_energy_shield") != 0 ? 0
            : Rating(basis.EnergyShield, Get("local_energy_shield") + Get("local_evasion_rating_and_energy_shield"),
                Get("local_energy_shield_+%") + Get("local_armour_and_energy_shield_+%")
                + Get("local_evasion_and_energy_shield_+%") + Get("local_armour_and_evasion_and_energy_shield_+%"));
        return (armour, evasion, energyShield);
    }
}

// ---------------------------------------------------------------------------
// UniqueCatalog (world.db unique_items + unique_item_mods, with catalog_entries fallback)
// ---------------------------------------------------------------------------

internal sealed class UniqueCatalog
{
    public sealed record RadiusDefinition(string Conversion, int Radius, HashSet<string> Variants, bool KeepsConversion);

    public sealed record UniqueDefinition(
        string Name,
        string BaseTypeId,
        string[] Mods,
        byte ItemLevel = 86,
        bool Corrupted = false,
        bool OwnImplicits = false,
        string[]? Implicits = null,
        bool Mirrored = false, RadiusDefinition? Jewel = null,
        IReadOnlySet<string>? RollOptions = null);

    readonly Dictionary<string, HashSet<string>> _basesByName;
    readonly Dictionary<(string Name, string BaseTypeId), UniqueDefinition> _byKey;
    readonly Dictionary<(string Name, string BaseName), RadiusDefinition> _jewels;

    UniqueCatalog(
        Dictionary<string, HashSet<string>> basesByName,
        Dictionary<(string Name, string BaseTypeId), UniqueDefinition> byKey,
        Dictionary<(string Name, string BaseName), RadiusDefinition> jewels)
    {
        _basesByName = basesByName;
        _byKey = byKey;
        _jewels = jewels;
    }

    public static UniqueCatalog Load(PobDataContext ctx)
    {
        var basesByName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var byKey = new Dictionary<(string, string), UniqueDefinition>();
        var jewels = new Dictionary<(string Name, string BaseName), RadiusDefinition>();

        if (!File.Exists(ctx.WorldDbPath))
            return new UniqueCatalog(basesByName, byKey, jewels);

        try
        {
            using var db = PobDataContext.OpenReadOnly(ctx.WorldDbPath);
            using var check = db.CreateCommand();
            check.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('unique_items', 'catalog_entries', 'radius_jewels', 'radius_jewel_variants', 'unique_item_roll_options')";
            var tables = new HashSet<string>(StringComparer.Ordinal);
            using (var r = check.ExecuteReader())
                while (r.Read()) tables.Add(r.GetString(0));

            if (tables.Contains("radius_jewels") && tables.Contains("radius_jewel_variants"))
            {
                try
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        SELECT j.name, j.conversion_mod, j.radius, j.variant_keeps_conversion_mod, v.mod_id, j.base
                        FROM radius_jewels j LEFT JOIN radius_jewel_variants v USING (kind, name, base)
                        WHERE j.enabled = 1 AND j.conversion_mod IS NOT NULL
                        """;
                    using var rows = cmd.ExecuteReader();
                    while (rows.Read())
                    {
                        var key = (rows.GetString(0), rows.GetString(5));
                        if (!jewels.TryGetValue(key, out var jewel))
                            jewels[key] = jewel = new(rows.GetString(1), rows.GetInt32(2), [], rows.GetBoolean(3));
                        if (!rows.IsDBNull(4)) jewel.Variants.Add(rows.GetString(4));
                    }
                }
                catch (SqliteException)
                {
                    // Older extracts may have only part of the radius catalogue.
                    jewels.Clear();
                }
            }

            if (tables.Contains("unique_items"))
            {
                var explicitMods = new Dictionary<(string, string), List<string>>();
                var implicitMods = new Dictionary<(string, string), List<string>>();

                using (var mCmd = db.CreateCommand())
                {
                    mCmd.CommandText = "SELECT name, base_type, implicit, mod FROM unique_item_mods ORDER BY name, base_type, implicit, ord";
                    using var mr = mCmd.ExecuteReader();
                    while (mr.Read())
                    {
                        var key = (mr.GetString(0), mr.GetString(1));
                        bool isImplicit = mr.GetInt64(2) != 0;
                        var map = isImplicit ? implicitMods : explicitMods;
                        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
                        list.Add(mr.GetString(3));
                    }
                }

                var rollOptions = new Dictionary<(string, string), HashSet<string>>();
                if (tables.Contains("unique_item_roll_options"))
                {
                    try
                    {
                        using var oCmd = db.CreateCommand();
                        oCmd.CommandText = """
                            SELECT name, base_type, mod FROM unique_item_roll_options
                            WHERE name IS NOT NULL AND base_type IS NOT NULL AND mod IS NOT NULL
                            """;
                        using var or = oCmd.ExecuteReader();
                        while (or.Read())
                        {
                            var key = (or.GetString(0), or.GetString(1));
                            if (!rollOptions.TryGetValue(key, out var options))
                                rollOptions[key] = options = new HashSet<string>(StringComparer.Ordinal);
                            options.Add(or.GetString(2));
                        }
                    }
                    catch (SqliteException)
                    {
                        // Partial extracts can lack the option columns. Keep the base and fixed modifiers.
                        rollOptions.Clear();
                    }
                }

                using var uCmd = db.CreateCommand();
                using var columns = db.CreateCommand();
                columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('unique_items') WHERE name='mirrored'";
                string mirroredColumn = Convert.ToInt64(columns.ExecuteScalar()) > 0 ? "mirrored" : "0";
                uCmd.CommandText = $"SELECT name, base_type, item_level, corrupted, own_implicits, {mirroredColumn} FROM unique_items WHERE enabled = 1";
                using var ur = uCmd.ExecuteReader();
                while (ur.Read())
                {
                    string name = ur.GetString(0);
                    string baseType = ur.GetString(1);
                    byte ilvl = (byte)Math.Clamp(ur.GetInt64(2), 1, 100);
                    bool corrupted = ur.GetInt64(3) != 0;
                    bool ownImplicits = ur.GetInt64(4) != 0;

                    if (!basesByName.TryGetValue(name, out var set))
                        basesByName[name] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(baseType);

                    var key = (name, baseType);
                    byKey[key] = new UniqueDefinition(
                        name,
                        baseType,
                        explicitMods.TryGetValue(key, out var ex) ? [.. ex] : [],
                        ilvl,
                        corrupted,
                        ownImplicits,
                        ownImplicits ? (implicitMods.TryGetValue(key, out var imp) ? [.. imp] : []) : null,
                        ur.GetInt64(5) != 0,
                        RollOptions: rollOptions.GetValueOrDefault(key));
                }
            }
            else if (tables.Contains("catalog_entries"))
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT payload FROM catalog_entries WHERE kind='unique_item' AND enabled=1";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0)) continue;
                    using var doc = JsonDocument.Parse(r.GetString(0));
                    var root = doc.RootElement;
                    string? name = root.TryGetProperty("Name", out var n) ? n.GetString() : null;
                    string? baseType = root.TryGetProperty("BaseTypeId", out var bt) ? bt.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(baseType)) continue;
                    string[] mods = root.TryGetProperty("Mods", out var m) && m.ValueKind == JsonValueKind.Array
                        ? [.. m.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0)]
                        : [];
                    byte ilvl = root.TryGetProperty("ItemLevel", out var il) && il.TryGetInt32(out int iv)
                        ? (byte)Math.Clamp(iv, 1, 100) : (byte)86;
                    bool corrupted = root.TryGetProperty("Corrupted", out var c) && c.ValueKind == JsonValueKind.True;
                    bool ownImplicits = root.TryGetProperty("Implicits", out var imp) && imp.ValueKind == JsonValueKind.Array;
                    string[]? implicits = ownImplicits
                        ? [.. imp.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0)]
                        : null;

                    if (!basesByName.TryGetValue(name, out var set))
                        basesByName[name] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(baseType);
                    byKey[(name, baseType)] = new UniqueDefinition(name, baseType, mods, ilvl, corrupted, ownImplicits, implicits,
                        root.TryGetProperty("Mirrored", out var mirrored) && mirrored.ValueKind == JsonValueKind.True);
                }
            }
        }
        catch (SqliteException)
        {
            // Older or minimal test world.db without unique tables: fall back cleanly to text-parsed mods.
        }

        return new UniqueCatalog(basesByName, byKey, jewels);
    }

    static readonly HashSet<string> EmptySet = new(StringComparer.Ordinal);

    public IReadOnlySet<string> UniqueBases(string title)
    {
        const string foulborn = "Foulborn ";
        return _basesByName.GetValueOrDefault(title)
            ?? (title.StartsWith(foulborn, StringComparison.Ordinal) ? _basesByName.GetValueOrDefault(title[foulborn.Length..]) : null)
            ?? (IReadOnlySet<string>)EmptySet;
    }

    public UniqueDefinition? Definition(string title, ItemCatalog.BaseType type, NativeItem item)
    {
        if (item.Rarity != PobItemRarity.Unique || item.FracturedCount > 0) return null;
        const string foulborn = "Foulborn ";
        string normalized = title.StartsWith(foulborn, StringComparison.Ordinal) ? title[foulborn.Length..] : title;
        var definition = _byKey.GetValueOrDefault((title, type.Id)) ?? _byKey.GetValueOrDefault((normalized, type.Id));
        return definition is not null && _jewels.TryGetValue((definition.Name, type.Name), out var jewel)
            ? definition with { Jewel = jewel } : definition;
    }

    public static NativeItem Completed(NativeItem item, ItemCatalog.BaseType type, UniqueDefinition unique, ModCatalog mods)
    {
        var parsed = item.Mods.ToList();
        bool Has(string id) => parsed.Any(m => m.Section == PobModSection.Explicit && mods.ByHash(m.Hash)?.Id == id);
        var jewel = unique.Jewel;
        bool variant = jewel?.Variants.Any(Has) == true;
        bool hasConversion = jewel is not null && (Has(jewel.Conversion) || variant);

        // Text resolution already identified the exported roll and section. A standard
        // unique definition can describe a different corruption, mutation or jewel variant.
        foreach (string id in unique.Mods)
        {
            if (Has(id) || item.Foulborn) continue;
            // Pearl of Tsoatha drops with one support or two; world.db lists only the two-support variant.
            if (id == "UniquePearlSupportTwo" && Has("UniquePearlSupportOne")) continue;
            var mod = mods.ById(id) ?? throw new ArgumentException($"Native unique modifier '{id}' is unavailable.");
            if (parsed.Any(m => m.Hash == mod.Hash && m.Section == PobModSection.Hidden)) continue;
            if (jewel is not null && hasConversion && (mod.Stats.Any(s => s.Name == "local_jewel_effect_base_radius")
                || variant && !jewel.KeepsConversion && id == jewel.Conversion)) continue;
            if (mod.Stats.Any(s => s.Min != s.Max))
                throw new ArgumentException($"{type.Name}: the export omits the original roll of '{mod.Id}'.");
            parsed.Add(new ItemMod(PobModSection.Explicit, mod.Hash, [.. mod.Stats.Select(s => s.Max)]));
        }

        if (jewel is { Radius: > 0 } && hasConversion && (item.JewelRadius ?? jewel.Radius) == jewel.Radius
            && !parsed.Any(m => mods.ByHash(m.Hash)?.Stats.Any(s => s.Name is
                "local_jewel_effect_base_radius" or "local_jewel_variable_ring_radius_value") == true)
            && mods.ById("JewelEffectBaseRadiusUnique__1") is { Stats.Count: 1 } radiusMod
            && radiusMod.Stats[0] is { Name: "local_jewel_effect_base_radius" } stat
            && stat.Min == jewel.Radius && stat.Max == jewel.Radius)
            parsed.Add(new ItemMod(PobModSection.Explicit, radiusMod.Hash, [jewel.Radius]));

        int? requiredLevel = item.RequiredLevel;
        var completed = item with
        {
            Mods = parsed,
            Corrupted = item.Corrupted || unique.Corrupted,
            ItemLevel = item.ItemLevel > 1 ? item.ItemLevel : unique.ItemLevel,
        };
        return completed with { RequiredLevel = requiredLevel };
    }

    public static string Title(string text) =>
        text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SkipWhile(l => !l.StartsWith("Rarity:", StringComparison.Ordinal))
            .Skip(1)
            .FirstOrDefault() ?? "";
}

// ---------------------------------------------------------------------------
// NativeNames, NativeActiveEffects, PlayerInventories, CurrencyEffects
// ---------------------------------------------------------------------------

internal static class NativeNames
{
    sealed record Word(int Index, string Text, string Alternate, uint Hash, int List);
    sealed record Data(Word[] Prefixes, Dictionary<string, Word> Suffixes, Dictionary<string, Word[]> Uniques, Dictionary<int, (ushort Hash, string? Id)> Visuals);

    static string Plain(string text) => string.Concat(text.Select(c =>
        "àáâãäåèéêëìíîïòóôõöùúûüñçýÀÁÂÃÄÅÈÉÊËÌÍÎÏÒÓÔÕÖÙÚÛÜÑÇÝ".IndexOf(c) is int i and >= 0
            ? "aaaaaaeeeeiiiiooooouuuuncyAAAAAAEEEEIIIIOOOOOUUUUNCY"[i] : c));

    static Data Load(PobDataContext ctx) => ctx.Shared("native-names", static c =>
    {
        var words = c.Table("Words");
        var uniques = c.Table("UniqueStashLayout");
        var visuals = c.Table("ItemVisualIdentity");

        var names = new Word[words.Count];
        bool hasText2 = words.HasColumn("Text2");
        for (int i = 0; i < words.Count; i++)
        {
            var r = words[i];
            names[i] = new Word(i, r.Text("Text") ?? "", hasText2 ? r.Text("Text2") ?? "" : "", r.UInt("HASH32"), r.Int("Wordlist"));
        }

        var art = new Dictionary<int, (ushort Hash, string? Id)>();
        bool hasAltArt = uniques.HasColumn("IsAlternateArt");
        foreach (var row in uniques)
        {
            if (hasAltArt && row.BoolOrFalse("IsAlternateArt")) continue;
            int wordsKey = row.IntOrNull("WordsKey") ?? -1;
            int visKey = row.IntOrNull("ItemVisualIdentityKey") ?? -1;
            if (wordsKey >= 0 && visKey >= 0 && visKey < visuals.Count)
                art.TryAdd(wordsKey, ((ushort)visuals[visKey].Int("HASH16"), visuals[visKey].TextOrNull("Id")));
        }

        var byName = names.Where(w => w.List == 6)
            .SelectMany(w => new[] { (Key: Plain(w.Text), Word: w), (Key: Plain(w.Alternate), Word: w) })
            .Where(p => p.Key.Length > 0)
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Word).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);

        return new Data(
            names.Where(w => w.List == 1).ToArray(),
            names.Where(w => w.List == 2).GroupBy(w => w.Text).ToDictionary(g => g.Key, g => g.First()),
            byName,
            art);
    });

    public static NativeItem WithName(NativeItem item, string title, PobDataContext ctx, List<string> warnings)
    {
        var data = Load(ctx);
        if (item.Rarity == PobItemRarity.Unique)
        {
            if (title.StartsWith("Foulborn ", StringComparison.Ordinal)) title = title[9..];
            var name = (data.Uniques.GetValueOrDefault(Plain(title)) ?? [])
                .OrderByDescending(w => w.Text == title)
                .FirstOrDefault()
                ?? throw new PobUnsupportedException($"unique name '{title}' cannot be identified in this client");
            if (!data.Visuals.TryGetValue(name.Index, out var art))
                throw new PobUnsupportedException($"unique artwork for '{title}' is unavailable");
            return item with { NameWords = [name.Hash], VisualIdentity = art.Hash, MutationPrefix = art.Id is null ? null : "Mutated" + art.Id.TrimEnd('_') };
        }
        foreach (var prefix in data.Prefixes.Where(w => title.StartsWith(w.Text, StringComparison.Ordinal)))
            if (data.Suffixes.TryGetValue(title[prefix.Text.Length..], out var suffix))
                return item with { NameWords = [prefix.Hash, suffix.Hash] };
        warnings.Add($"Rare item name '{title}' has no native Words.dat match; its base name is used while keeping all stats.");
        return item;
    }
}

internal static class NativeActiveEffects
{
    public static HashSet<int> Load(PobDataContext ctx) => ctx.Shared("native-active-effects", static c =>
    {
        var set = new HashSet<int>();
        if (!c.HasTable("GrantedEffects")) return set;
        var table = c.Table("GrantedEffects");
        for (int i = 0; i < table.Count; i++)
        {
            var r = table[i];
            if (!r.BoolOrFalse("IsSupport") && !r.IsNull("ActiveSkill")) set.Add(i);
        }
        return set;
    });
}

internal static class PlayerInventories
{
    public const byte Flask = 11;
    public const byte PassiveJewels = 23;

    public static readonly byte[] Replaced = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 14, 15, 23, 102];

    static readonly HashSet<string> Weapons =
    [
        "Wand", "Dagger", "Rune Dagger", "Claw", "One Hand Sword", "Thrusting One Hand Sword",
        "One Hand Axe", "One Hand Mace", "Sceptre", "Two Hand Sword", "Two Hand Axe", "Two Hand Mace",
        "Bow", "Staff", "Warstaff", "FishingRod",
    ];

    public static bool Accepts(byte row, string type) => row switch
    {
        1 => type == "Body Armour",
        4 => type == "Helmet",
        5 => type == "Amulet",
        6 or 7 or 102 => type == "Ring",
        8 => type == "Gloves",
        9 => type == "Boots",
        10 => type == "Belt",
        11 => type is "LifeFlask" or "ManaFlask" or "HybridFlask" or "UtilityFlask" or "UtilityFlaskCritical" or "Tincture",
        2 or 14 => Weapons.Contains(type),
        3 or 15 => Weapons.Contains(type) || type is "Shield" or "Quiver",
        _ => false,
    };
}

internal static class CurrencyEffects
{
    public static int SocketCapacity(NativeItem item, ItemCatalog.BaseType type)
    {
        if (!item.Components.Contains("Sockets") || !type.Components.Contains("Sockets")) return 0;
        int maximum = type.Class switch
        {
            "Body Armour" or "Bow" or "Staff" or "Warstaff" or "Two Hand Sword" or "Two Hand Axe" or "Two Hand Mace" or "FishingRod" => 6,
            "Helmet" or "Gloves" or "Boots" => 4,
            "Shield" or "Claw" or "Dagger" or "Rune Dagger" or "Wand" or "One Hand Sword" or "Thrusting One Hand Sword" or "One Hand Axe" or "One Hand Mace" or "Sceptre" => 3,
            _ => 0,
        };
        return Math.Min(maximum, type.Width * type.Height);
    }
}

// ---------------------------------------------------------------------------
// PassiveTree, JewelCells, ClusterTemplates, NativeProgress, TattooResolver
// ---------------------------------------------------------------------------

internal sealed class PassiveTree
{
    public sealed record Node(
        ushort GraphId,
        string Id,
        string Name,
        IReadOnlyList<(uint Key, int Value)> Stats,
        int PointsGranted,
        bool IsAscendancy,
        bool IsStart,
        int MasteryGroup);

    public sealed record MasteryEffect(int Row, ushort Hash, string Id, IReadOnlyList<(uint Key, int Value)> Stats);

    readonly Dictionary<ushort, Node> _nodes;
    readonly Dictionary<int, MasteryEffect> _effects;
    readonly Dictionary<int, List<MasteryEffect>> _groups;

    public PassiveTree(PobDataContext ctx, bool ruthless = false)
    {
        _nodes = LoadNodes(ctx, ruthless);
        _effects = LoadEffects(ctx);
        _groups = LoadGroups(ctx, _effects);
    }

    public Node? Find(ushort graphId) => _nodes.GetValueOrDefault(graphId);

    public IReadOnlyList<MasteryEffect> EffectsFor(ushort graphId) =>
        Find(graphId) is { MasteryGroup: >= 0 } node && _groups.TryGetValue(node.MasteryGroup, out var effects)
            ? effects : [];

    public MasteryEffect? FindEffect(int id) =>
        _effects.Values.FirstOrDefault(e => e.Hash == id) ?? _effects.GetValueOrDefault(id);

    public int PointsGranted(IEnumerable<ushort> nodes) => nodes.Sum(n => Find(n)?.PointsGranted ?? 0);

    public bool IsEffectFor(ushort graphId, MasteryEffect effect) =>
        EffectsFor(graphId).Any(e => e.Row == effect.Row && e.Hash == effect.Hash);

    static Dictionary<ushort, Node> LoadNodes(PobDataContext ctx, bool ruthless)
    {
        var nodes = new Dictionary<ushort, Node>();
        if (!ctx.HasTable("PassiveSkills")) return nodes;
        var table = ctx.Table("PassiveSkills");
        bool hasHardmode = table.HasColumn("HasHardmodeAlternate");

        foreach (var r in table)
        {
            int graphId = r.Int("PassiveSkillGraphId");
            if (graphId is <= 0 or > ushort.MaxValue) continue;
            bool alternate = ruthless && hasHardmode && r.BoolOrFalse("HasHardmodeAlternate");
            int[] keys = r.Ints(alternate ? "StatsHardmode" : "Stats");
            var stats = new List<(uint, int)>();
            for (int i = 0; i < keys.Length && i < 5; i++)
                stats.Add(((uint)keys[i] + 1, r.Int($"Stat{i + 1}Value{(alternate ? "Hardmode" : "")}")));
            int masteryGroup = r.IntOrNull("MasteryGroup") ?? -1;
            string name = r.Text("Name") ?? "";
            if (alternate && r.TextOrNull("NameHardmode") is { Length: > 0 } altName) name = altName;
            nodes.TryAdd((ushort)graphId, new Node(
                (ushort)graphId,
                r.Text("Id") ?? "",
                name,
                stats,
                r.Int(alternate ? "SkillPointsGrantedHardmode" : "SkillPointsGranted"),
                !r.IsNull("AscendancyKey"),
                r.ArrayLength("Characters") > 0,
                masteryGroup));
        }
        return nodes;
    }

    static Dictionary<int, MasteryEffect> LoadEffects(PobDataContext ctx)
    {
        var effects = new Dictionary<int, MasteryEffect>();
        if (!ctx.HasTable("PassiveSkillMasteryEffects")) return effects;
        int row = 0;
        foreach (var r in ctx.Table("PassiveSkillMasteryEffects"))
        {
            int[] keys = r.Ints("Stats");
            var stats = new List<(uint, int)>();
            for (int i = 0; i < keys.Length && i < 3; i++)
                stats.Add(((uint)keys[i] + 1, r.Int($"Stat{i + 1}Value")));
            effects[row] = new MasteryEffect(row, (ushort)r.Int("HASH16"), r.Text("Id") ?? "", stats);
            row++;
        }
        return effects;
    }

    static Dictionary<int, List<MasteryEffect>> LoadGroups(PobDataContext ctx, Dictionary<int, MasteryEffect> effects)
    {
        var groups = new Dictionary<int, List<MasteryEffect>>();
        if (!ctx.HasTable("PassiveSkillMasteryGroups")) return groups;
        int row = 0;
        foreach (var r in ctx.Table("PassiveSkillMasteryGroups"))
        {
            var list = new List<MasteryEffect>();
            foreach (int e in r.Ints("MasteryEffects"))
                if (effects.TryGetValue(e, out var effect)) list.Add(effect);
            groups[row++] = list;
        }
        return groups;
    }
}

internal sealed class JewelCells
{
    public Dictionary<ushort, int> ByNode { get; } = [];
    public Dictionary<int, int> Size { get; } = [];
    public Dictionary<int, int> Index { get; } = [];
    public Dictionary<int, int[]> Starts { get; } = [];
    public Dictionary<int, int> ParentOf { get; } = [];
    public List<int> Large { get; } = [];

    public int? Parent(int cell) => ParentOf.TryGetValue(cell, out int p) ? p : null;
    public IEnumerable<int> Children(int cell) => ParentOf.Where(kv => kv.Value == cell).Select(kv => kv.Key).OrderBy(c => Index[c]);

    public int Base(int cell)
    {
        if (Parent(cell) is not int parent) return 39 * Index[cell];
        if (Parent(parent) is null) return 39 * Index[parent] + 9 * Index[cell] + 12;
        return Base(parent) + 6;
    }

    public static JewelCells Load(PobDataContext ctx)
    {
        var cells = new JewelCells();
        if (!ctx.HasTable("PassiveJewelSlots") || !ctx.HasTable("PassiveSkills")) return cells;
        var slots = ctx.Table("PassiveJewelSlots");
        var passives = ctx.Table("PassiveSkills");
        bool hasCol6 = slots.HasColumn("__col6");

        for (int cell = 0; cell < slots.Count; cell++)
        {
            var row = slots[cell];
            int passiveRow = row.IntOrNull("Slot") ?? -1;
            if (passiveRow < 0 || passiveRow >= passives.Count || !passives[passiveRow].BoolOrFalse("IsJewelSocket")) continue;
            if (hasCol6 && row.BoolOrFalse("__col6") && row.IsNull("ReplacesSlot")) continue;
            int graphId = passives[passiveRow].Int("PassiveSkillGraphId");
            if (graphId is > 0 and <= ushort.MaxValue)
                cells.ByNode.TryAdd((ushort)graphId, cell);
            cells.Size[cell] = row.IntOrNull("ClusterJewelSize") ?? -1;
            cells.Index[cell] = row.IntOrNull("ClusterIndex") ?? 0;
            cells.Starts[cell] = row.Ints("StartIndices");
            if (row.IntOrNull("ReplacesSlot") is int replaces)
                cells.ParentOf[cell] = replaces;
            else if (cells.Size[cell] == 2)
                cells.Large.Add(cell);
        }
        return cells;
    }
}

internal static class ClusterTemplates
{
    public sealed record Template(int[] Socket, int Total);

    public static Dictionary<int, Template> Load(PobDataContext ctx)
    {
        var result = new Dictionary<int, Template>();
        if (!ctx.HasTable("PassiveTreeExpansionJewels")) return result;
        foreach (var r in ctx.Table("PassiveTreeExpansionJewels"))
            result[r.Int("PassiveTreeExpansionJewelSizesKey")] = new Template(r.Ints("SocketIndices"), r.Int("TotalIndices"));
        return result;
    }
}

internal static class NativeProgress
{
    sealed record AscNode(int Ascendancy, int Points);
    sealed record Data(Dictionary<string, int> Ascendancies, Dictionary<uint, AscNode> Nodes);

    public static int AscendancyPoints(ParsedPobBuild build, PobDataContext ctx)
    {
        var data = ctx.Shared("native-progress", static c =>
        {
            var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var asc = c.Table("Ascendancy");
            for (int i = 0; i < asc.Count; i++)
            {
                if (asc[i].Text("Id") is { Length: > 0 } id) names.TryAdd(id, i);
                if (asc[i].Text("Name") is { Length: > 0 } name) names.TryAdd(name, i);
            }
            var nodes = new Dictionary<uint, AscNode>();
            foreach (var row in c.Table("PassiveSkills"))
                if (row.IntOrNull("AscendancyKey") is int key && !row.BoolOrFalse("IsAscendancyStartingNode"))
                    nodes.TryAdd(row.UInt("PassiveSkillGraphId"), new AscNode(key, row.Int("SkillPointsGranted")));
            return new Data(names, nodes);
        });

        if (build.Ascendancy is null || !data.Ascendancies.TryGetValue(build.Ascendancy, out int selected)) return 0;
        return build.Tree.Nodes.Distinct()
            .Where(id => data.Nodes.TryGetValue(id, out var node) && node.Ascendancy == selected)
            .Sum(id => data.Nodes[id].Points);
    }
}

internal static class TattooResolver
{
    public sealed record Result(Dictionary<ushort, string> Tattoos, Dictionary<ushort, ushort> Keystones);

    public const int TotalLimit = 50;
    public const int GroupLimit = 1;
    public const string Makanui = "Journey Tattoo of Makanui";

    sealed record Entry(string Name, string Target, int Limit, bool Forbidden);
    sealed record Catalogue(Dictionary<string, Entry> Entries, Dictionary<string, ushort> Keystones, string[] StatIds);

    public static Result Prepare(
        IReadOnlyList<ParsedPobOverride> overrides,
        PassiveTree tree,
        PobDataContext ctx,
        bool strict,
        List<string> warnings)
    {
        var result = new Result([], []);
        if (overrides.Count == 0) return result;
        if (Load(ctx) is not { } catalogue)
            throw new ArgumentException("The client tattoo/Runegraft tables are missing from data/client.db.");

        var rows = ctx.Shared("passive-rows-by-graph", static c =>
        {
            var map = new Dictionary<uint, int>();
            var ps = c.Table("PassiveSkills");
            for (int i = 0; i < ps.Count; i++)
            {
                uint graphId = ps[i].UInt("PassiveSkillGraphId");
                if (graphId > 0) map.TryAdd(graphId, i);
            }
            return map;
        });
        var passiveTable = ctx.Table("PassiveSkills");

        foreach (var over in overrides.OrderBy(o => o.NodeId))
        {
            string label = over.Name.Length > 0 ? $"'{over.Name}'" : "an unnamed override";
            if (over.NodeId > ushort.MaxValue || tree.Find((ushort)over.NodeId) is not { } passive || !rows.TryGetValue(over.NodeId, out int rowIndex))
            {
                string msg = $"Unknown passive {over.NodeId} for override {label}.";
                if (strict) throw new ArgumentException(msg);
                warnings.Add($"Skipped passive override {label}: {msg}");
                continue;
            }

            var raw = passiveTable[rowIndex];
            ushort node = (ushort)over.NodeId;
            string where = $"on passive {node} ({passive.Name})";
            ushort? keystone = null;
            var entry = catalogue.Entries.GetValueOrDefault(over.Name);
            if (entry is null && catalogue.Keystones.TryGetValue(over.Name, out ushort chosen))
            {
                entry = catalogue.Entries.GetValueOrDefault(Makanui);
                keystone = chosen;
            }
            if (entry is null)
            {
                string msg = $"Unknown native passive-tree override {label} {where}.";
                if (strict) throw new ArgumentException(msg);
                warnings.Add($"Skipped passive override: {msg}");
                continue;
            }

            string what = keystone is null ? $"tattoo '{entry.Name}'" : $"tattoo '{entry.Name}' ({over.Name})";
            string? refusal =
                entry.Forbidden && keystone is null ? "the chosen ascendancy notable must be specified"
                : !TargetMatches(passive, raw, entry.Target, catalogue.StatIds) ? $"it replaces {entry.Target} passives, not this one"
                : keystone == node ? "the chosen keystone is the tattooed keystone itself"
                : !entry.Name.StartsWith("Runegraft ", StringComparison.Ordinal)
                    && result.Tattoos.Values.Count(n => !n.StartsWith("Runegraft ", StringComparison.Ordinal)) >= TotalLimit
                    ? $"a character can have at most {TotalLimit} tattoos"
                : LimitName(entry.Limit) is { } group
                    && result.Tattoos.Values.Count(name => catalogue.Entries.GetValueOrDefault(name)?.Limit == entry.Limit) >= GroupLimit
                    ? $"only {(GroupLimit == 1 ? "one" : GroupLimit.ToString())} {group} can be applied"
                : null;

            if (refusal is not null)
            {
                string msg = $"Cannot import {what} {where}: {refusal}.";
                if (strict) throw new ArgumentException(msg);
                warnings.Add($"Skipped {what} {where}: {refusal}.");
                continue;
            }

            result.Tattoos[node] = entry.Name;
            if (keystone is ushort graphId) result.Keystones[node] = graphId;
        }
        return result;
    }

    static bool TargetMatches(PassiveTree.Node node, PobClientRow raw, string target, string[] statIds)
    {
        bool Has(string stat, int value) =>
            node.Stats.Any(s => s.Key >= 1 && s.Key <= statIds.Length && statIds[s.Key - 1] == stat && s.Value == value);
        bool notable = raw.BoolOrFalse("IsNotable");
        bool keystone = raw.BoolOrFalse("IsKeystone");
        bool mastery = node.MasteryGroup >= 0;
        bool Attribute(string stat) => node.Stats.Count == 1 && Has(stat, node.Stats[0].Value) && node.Stats[0].Value > 0;
        bool small = !notable && !keystone && !node.IsAscendancy && !node.IsStart && !raw.BoolOrFalse("IsJewelSocket")
            && !mastery && !raw.BoolOrFalse("IsProxyPassive") && !raw.BoolOrFalse("IsExpansion");

        return target switch
        {
            "Small Strength" => small && Attribute("base_strength"),
            "Small Dexterity" => small && Attribute("base_dexterity"),
            "Small Intelligence" => small && Attribute("base_intelligence"),
            "Small Attribute" => small && (Attribute("base_strength") || Attribute("base_dexterity") || Attribute("base_intelligence")),
            "Notable (+30 to Strength)" => notable && Has("base_strength", 30),
            "Notable (+30 to Dexterity)" => notable && Has("base_dexterity", 30),
            "Notable (+30 to Intelligence)" => notable && Has("base_intelligence", 30),
            "Keystone" => keystone,
            "Mastery" => mastery,
            "Ascendancy Notable" => node.IsAscendancy,
            _ => false,
        };
    }

    static string? LimitName(int limit) => limit switch
    {
        0 => "Loyalty Tattoo",
        4 => "Attribute Notable Tattoo",
        5 => "Ancestral Tattoo",
        6 => "Keystone Tattoo",
        40 => "Ascendancy Tattoo",
        >= 8 and <= 39 => "Runegraft " + limit,
        _ => null,
    };

    static Catalogue? Load(PobDataContext ctx)
    {
        string[] tables = ["Stats", "BaseItemTypes", "PassiveSkillTattoos", "PassiveSkillTattooTargetSets", "PassiveSkillOverrides", "PassiveSkills"];
        if (tables.Any(t => !ctx.HasTable(t))) return null;
        return ctx.Shared("tattoo-catalogue", static c =>
        {
            string[] statIds = [.. c.Table("Stats").Select(r => r.Text("Id") ?? "")];
            var passives = c.Table("PassiveSkills");
            var limits = new List<int>();
            var keystones = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in c.Table("PassiveSkillOverrides"))
            {
                limits.Add(row.IntOrNull("Limit") ?? -1);
                if (row.IntOrNull("Type") == 15
                    && row.IntOrNull("AllocatedPassiveSkill") is int passiveRow && passiveRow >= 0 && passiveRow < passives.Count)
                {
                    var passive = passives[passiveRow];
                    if (passive.BoolOrFalse("IsKeystone")
                        && passive.UIntOrNull("PassiveSkillGraphId") is uint graphId and > 0 and <= ushort.MaxValue
                        && passive.TextOrNull("Name") is { Length: > 0 } keystoneName)
                    {
                        keystones.TryAdd(keystoneName, (ushort)graphId);
                    }
                }
            }

            var sets = new List<string>();
            foreach (var row in c.Table("PassiveSkillTattooTargetSets"))
            {
                string name = row.Text("Name") ?? "";
                string qualifier = row.Text("Qualifier") ?? "";
                sets.Add(qualifier.Length > 0 ? $"{name} ({qualifier})" : name);
            }

            var targets = new Dictionary<int, (int Set, int Override)>();
            foreach (var row in c.Table("PassiveSkillTattoos"))
                targets[row.Int("Tattoo")] = (row.Int("Set"), row.Int("Override"));

            var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var bases = c.Table("BaseItemTypes");
            for (int index = 0; index < bases.Count; index++)
            {
                string name = bases[index].Text("Name") ?? "";
                if ((name.Contains("Tattoo", StringComparison.Ordinal) || name.StartsWith("Runegraft ", StringComparison.Ordinal))
                    && targets.TryGetValue(index, out var target))
                {
                    entries.TryAdd(name, new Entry(
                        name,
                        target.Set >= 0 && target.Set < sets.Count ? sets[target.Set] : "unknown",
                        target.Override >= 0 && target.Override < limits.Count ? limits[target.Override] : -1,
                        name.StartsWith("Forbidden Tattoo", StringComparison.Ordinal)));
                }
            }

            return new Catalogue(entries, keystones, statIds);
        });
    }
}
