# Unique Crafter Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a Waypoint Unique crafter tool that spawns any LocalExile unique with a chosen Vaal corruption implicit or a Volatile Vaal Orb surviving result, while keeping existing `/item_give` and crafter APIs compatible.

**Architecture:** Extend LocalExile's existing `crafter` catalog and `ItemCrafter.Build` additively to describe and create uniques by name. Waypoint parses those additions, computes Volatile Vaal ranges in shared pure code, and adds a WPF and an Avalonia window using the existing Waypoint Tools mod for giving items.

**Tech Stack:** C# / .NET 10, LocalExile Gateway item catalog, WPF (Windows Waypoint), Avalonia (Linux Waypoint), xUnit tests in Waypoint.

**Spec:** `docs/superpowers/specs/2026-12-16-unique-crafter-design.md` (Waypoint repo)

## Global Constraints

- Existing `ItemCrafter.Catalog(...)` and `ItemCrafter.Build(...)` signatures must remain callable; existing `/item_give` JSON must keep working unchanged.
- New catalog fields and `/item_give` fields are additive and optional.
- LocalExile does not commit tests in PRs: temporary tests may be added and run, then removed before committing.
- Waypoint UI must work on both Windows and Linux; new shared files must be added to `src/Waypoint.Linux/Waypoint.Linux.csproj`.
- Vaal corruption implicit and Volatile Vaal Orb result are mutually exclusive modes in the Unique crafter.
- Volatile Vaal Orb range applies only to scalable stats of mods that are not `unscalable`, multiplying by 0.78-1.22 and rounding with `MidpointRounding.AwayFromZero`.
- Saved unique items use `unique-crafted-items.json`, separate from `crafted-items.json`.
- New human-visible text uses `L.Text` / `{l:Loc ...}`.

## Review Focus

- An old Gateway without unique catalog lines: Unique crafter shows an empty list and does not crash.
- Existing `/item_give` spec with no `unique` field: byte-for-byte shape and behavior remain equivalent for normal/magic/rare items.
- Volatile mode on an ineligible unique (e.g. corrupted, jewel, flask, map): mode is disabled; a manually sent spec is still accepted as the existing dev tool accepts arbitrary values.
- Switching modes: Volatile clears the chosen corruption implicit; returning to None removes a tool-added corruption implicit and corruption state unless inherent.
- Hidden unique mods: preserved in the generated spec and ignored by preview/edit controls.
- Unique variants and names with apostrophes: selectable names from the catalog resolve through `UniqueCatalog.Find`.

---

### Task 1: Server catalog metadata and volatile eligibility

**Files:**
- Modify: `LocalExile/src/GameServer.Gateway/Item/ItemCrafter.cs`
- Modify: `LocalExile/src/GameServer.Gateway/Item/VaalCorruption.cs`

**Interfaces:**
- Consumes: existing `ModCatalog.Mod`, `ModCatalog.ModStat`.
- Produces:
  - `mod` catalog lines gain `"unscalable": bool` and each stat gains `"scalable": bool`.
  - `public static bool VaalCorruption.CanVolatileCorrupt(ItemCatalog catalog, Item item)` used by both `VolatileCorrupt` and Task 2.

- [ ] **Step 1: Add a temporary LocalExile test for metadata and eligibility**

Add a temporary test file under `LocalExile/tests/GameServer.Gateway.Tests/` (remove before Task 2 commit) that checks:
- a `mod` JSON object from `ItemCrafter.Catalog(...)` includes `"unscalable"` and each `stats` element includes `"scalable"` when the catalog is generated;
- `VaalCorruption.CanVolatileCorrupt` returns false for a unique jewel/flask/corrupted locked item and true for an ordinary uncorrupted unique equipment item.

Use the existing `TestEnvironment` setup pattern in that test project.

- [ ] **Step 2: Run the temporary test and verify it fails**

Run in `LocalExile`: `dotnet test tests/GameServer.Gateway.Tests --filter <temporary test name>`.
Expected: FAIL because the fields and helper do not exist.

- [ ] **Step 3: Emit the optional mod flags**

In `ItemCrafter.Catalog` where `mod` objects are written, add:
```csharp
["unscalable"] = m.Unscalable,
```
and inside each stat object add:
```csharp
["scalable"] = s.Scalable,
```

- [ ] **Step 4: Extract the volatility admission check**

In `VaalCorruption` add:
```csharp
public static bool CanVolatileCorrupt(ItemCatalog catalog, Item item)
```
Move the admission condition from the start of `VolatileCorrupt` into this method unchanged (unique rarity, not locked by corruption, not mirrored/vestigial, identified, no SkillGem/Flask/Tincture, has Mods, supported type, not unmodifiable, corruptible, not map, not jewel/AbyssJewel, class is FishingRod or `type.CanBeMirrored`). `VolatileCorrupt` begins:
```csharp
if (!CanVolatileCorrupt(catalog, item)) return null;
```
Keep the later `type` lookup using `catalog.ByHash(item.TypeHash)!` after the check.

- [ ] **Step 5: Run the temporary test and existing Gateway tests**

Run in `LocalExile`: `dotnet test tests/GameServer.Gateway.Tests --filter <temporary test name>` then `dotnet test tests/GameServer.Gateway.Tests`.
Expected: temporary test passes; existing suite passes.

---

### Task 2: Server unique catalog lines and unique `/item_give` build

**Files:**
- Modify: `LocalExile/src/GameServer.Gateway/Item/ItemCrafter.cs`
- Modify: `LocalExile/src/GameServer.Gateway/Item/UniqueCatalog.cs`
- Modify: `LocalExile/src/GameServer.Gateway/Item/ForbiddenJewels.cs`
- Modify: `LocalExile/src/GameServer.Gateway/Connection/Program.cs`
- Modify: `LocalExile/Agents/docs/dev/item-crafter.md`
- Modify: `LocalExile/Agents/status/items-and-crafting.md`

**Interfaces:**
- Consumes: Task 1 `VaalCorruption.CanVolatileCorrupt`, existing `UniqueCatalog.Find/Create/All/RollsOf/DefinitionOf`.
- Produces:
  - `UniqueCatalog.SelectableNames(Definition definition) -> IReadOnlyList<string>`
  - `ForbiddenJewels.VariantNames() -> IReadOnlyList<string>`
  - `ItemCrafter.Catalog(ItemCatalog items, ItemRolls rolls, BenchCrafting bench, StatDescriptions descriptions, UniqueCatalog uniques, string folder = "data")` (existing overload preserved)
  - `ItemCrafter.Spec` gains `string? Unique = null`
  - `ItemCrafter.Build(ItemCatalog items, ItemRolls rolls, UniqueCatalog uniques, string json, int level, Random random, out string? error)` (existing overload preserved)
  - new `"unique"` catalog line with fields `name`, `base`, `class`, `itemLevel`, `states`, `fractured`, `volatile`, `mods` (`id`, `section`, `values`, `ranges`).

- [ ] **Step 1: Add temporary failing tests**

Add temporary Gateway tests (removed before commit) asserting:
- `CrafterCatalog`/`Catalog` output contains a `"unique"` line for a known base unique and a variant selectable name, with mods carrying `id`, `section`, `values`, `ranges`;
- `ItemCrafter.Build` with the old spec shape (no `unique`) still creates the same normal/rare item;
- `ItemCrafter.Build` with `{"unique":"Mageblood","base":"...","mods":[...],"states":["corrupted"]}` creates a unique with the unique name word/visual identity and the supplied mod values;
- an unknown `unique` returns an error and null;
- a unique spec without `mods` keeps the unique's created mods.

- [ ] **Step 2: Run temporary tests and verify they fail**

Run: `dotnet test tests/GameServer.Gateway.Tests --filter <temporary unique test names>`.
Expected: FAIL because unique lines/field/build support are missing.

- [ ] **Step 3: Add selectable-name helpers**

In `ForbiddenJewels` add:
```csharp
public static IReadOnlyList<string> VariantNames() =>
    [.. Classes, "Uber", .. Classes.Select(c => "Uber " + c)];
```
In `UniqueCatalog` add:
```csharp
public IReadOnlyList<string> SelectableNames(Definition definition)
```
return `[definition.Name]`, plus `$"{definition.Name} ({variant.Name})"` for each `definition.Variants`, plus `$"{definition.Name} ({variant})"` for `ForbiddenJewels.VariantNames()` when `ForbiddenJewels.Is(definition.Name)`.

- [ ] **Step 4: Emit unique catalog lines**

Keep the existing `Catalog(...)` overload delegating to a new overload with `UniqueCatalog? uniques = null` semantics via a separate overload (do not change the old method signature). In the new overload:
- Collect unique templates by iterating `uniques.All`, then each `uniques.SelectableNames(definition)`, resolving with `uniques.Find(selectableName)` and creating a template with `uniques.Create(resolved, new Random(0))`. Skip null templates.
- Add every template mod's `Mod` row to the catalog `mods` dictionary and its stats to the description collection.
- Emit a line:
```json
{"type":"unique","name":"<selectable>","base":"<type.Id>","class":"<type.Class>","itemLevel":<item.ItemLevel>,"states":["corrupted"],"fractured":0,"volatile":true,"mods":[{"id":"...","section":"explicit","values":[1],"ranges":[[1,1]]}]}
```
  - `states` includes `"corrupted"`, `"mirrored"`, and influence names from `item` (`shaper`, `elder`, `crusader`, `redeemer`, `hunter`, `warlord`).
  - `volatile` is `VaalCorruption.CanVolatileCorrupt(items, item)`.
  - `ranges` for each stat uses `uniques.RollsOf(item)?.Invoke(row, mod.Section, statIndex) ?? row.RangeAt(statIndex)`, normalised min/max.
  - `section` is `mod.Section.ToString().ToLowerInvariant()`.
- Update `Program.CrafterCatalog` to pass `new UniqueCatalog(Items, "data", Rolls)` to the new overload.

- [ ] **Step 5: Add unique support to `Spec` and `Build`**

In `Spec` add optional `string? Unique = null`.

Keep existing `Build(items, rolls, json, level, random, out error)` unchanged in signature; implement a new overload taking `UniqueCatalog uniques` and have the old overload call a shared implementation with `uniques: null`. In the shared implementation:
- Parse the spec as before.
- If `spec.Unique` is non-empty:
  - lazy-create `uniques ??= new UniqueCatalog(items, "data", rolls)`;
  - `var definition = uniques.Find(spec.Unique)`; if null return error `$"No unique \"{spec.Unique}\""`;
  - `var created = uniques.Create(definition, random)`; if null return error `$"{spec.Unique} could not be created"`;
  - resolve `type = items.ByHash(created.TypeHash)`; if null return error;
  - start from `created` with `ItemLevel = (byte)Math.Clamp(spec.ItemLevel ?? created.ItemLevel, 1, 100)`, `Quality = (byte)Math.Clamp(spec.Quality ?? created.Quality, 0, 100)`, `Identified = spec.Identified`;
  - mods: if `spec.Mods is null`, keep `created.Mods`; otherwise resolve each `SpecMod` exactly as the existing loop does and use that list;
  - keep `NameWords`, `VisualIdentity`, `CustomName`, `ContentData` and other unique fields from `created`;
  - `FracturedCount = spec.Fractured > 0 ? clamp(spec.Fractured) : created.FracturedCount`;
  - `NameWords` remains the created unique's;
  - apply states with the existing `On(...)` loop and the existing sockets block.
- Otherwise keep the existing normal/magic/rare path exactly as it is.

- [ ] **Step 6: Update `Agents/docs/dev/item-crafter.md` and status**

Document the additive `unique` catalog line, the optional mod flags, and the optional `"unique"` field in `/item_give`, including that existing JSON still works. Update the item crafter status line in `Agents/status/items-and-crafting.md`.

- [ ] **Step 7: Run temporary tests and Gateway suite, then remove temporary tests**

Run temporary tests, then `dotnet test tests/GameServer.Gateway.Tests`. Expected: all pass. Delete the temporary test files before committing per repo rules.

- [ ] **Step 8: Commit LocalExile changes**

```bash
git add src/GameServer.Gateway/Item/ItemCrafter.cs src/GameServer.Gateway/Item/VaalCorruption.cs src/GameServer.Gateway/Item/UniqueCatalog.cs src/GameServer.Gateway/Item/ForbiddenJewels.cs src/GameServer.Gateway/Connection/Program.cs Agents/docs/dev/item-crafter.md Agents/status/items-and-crafting.md
git commit -m "feat: expose unique items in the item crafter hook"
```

---

### Task 3: Waypoint unique catalog model and Volatile Vaal helpers

**Files:**
- Modify: `Waypoint/src/Waypoint/CrafterCatalog.cs`
- Create: `Waypoint/src/Waypoint/UniqueCrafting.cs`
- Modify: `Waypoint/src/Waypoint.Linux/Waypoint.Linux.csproj`
- Test: `Waypoint/tests/Waypoint.Tests/CrafterCatalogTests.cs` (or a new `UniqueCraftingTests.cs`)

**Interfaces:**
- Consumes: `CraftBase`, `CraftMod`, `CraftStat`, `CrafterCatalog` from existing code.
- Produces:
  - `sealed record UniqueMod(string Id, string Section, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges);`
  - `sealed record CraftUnique(string Name, string Base, string Class, int ItemLevel, IReadOnlyList<string> States, int Fractured, bool Volatile, IReadOnlyList<UniqueMod> Mods);`
  - `CrafterCatalog.Uniques : IReadOnlyList<CraftUnique>`
  - `CraftMod.Unscalable : bool`, `CraftStat.Scalable : bool`
  - `static class UniqueCrafting`:
    - `public static bool Scales(CraftMod mod, CraftStat stat)`
    - `public static (int Min, int Max) VolatileRange(CraftMod mod, CraftStat stat, (int Min, int Max) native)`
    - `public static int VolatileValue(int nativeValue, int percent)`
    - `public static List<CraftedMod> RollVolatile(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> mods, Random random)`

- [ ] **Step 1: Write failing tests**

Add tests in `Waypoint/tests/Waypoint.Tests/`:
- Parsing a `unique` line fills `CraftUnique` fields and mod ranges; parsing `unscalable`/`scalable` sets flags; omitted flags default to `false`/`true`.
- `UniqueCrafting.VolatileRange` for native `(80, 99)` returns `(62, 121)`; for native `(-20, -10)` returns `(-24, -8)`; for `mod.Unscalable == true` or `stat.Scalable == false` returns the native range.
- `UniqueCrafting.VolatileValue(-10, 122)` returns `-12` and `VolatileValue(10, 122)` returns `12` (round away from zero).
- `RollVolatile` preserves non-explicit mods, rerolls explicit mods within native ranges then scales only scalable stats, and every result stays in the computed Volatile range (use a seeded `Random`).

- [ ] **Step 2: Run tests to verify failure**

Run in `Waypoint`: `dotnet test Waypoint.slnx --filter UniqueCrafting`.
Expected: FAIL because types/helpers do not exist.

- [ ] **Step 3: Extend catalog parsing**

Update `CraftStat`/`CraftMod` records with optional defaulted properties. In `CrafterCatalog.Parse`:
- read `"unscalable"` with `TryGetProperty` defaulting false;
- read each stat's `"scalable"` defaulting true;
- add `Uniques` list and parse `"unique"` lines (`name`, `base`, `class`, `itemLevel`, `states`, `fractured`, optional `volatile` default false, `mods` with `id`, `section`, default `values`, `ranges`).

- [ ] **Step 4: Implement `UniqueCrafting`**

Create `src/Waypoint/UniqueCrafting.cs` with the interfaces above. `VolatileRange` uses four end products `min*0.78`, `min*1.22`, `max*0.78`, `max*1.22`, rounds each with `MidpointRounding.AwayFromZero`, and returns the min/max of the rounded ends. `RollVolatile` iterates `unique.Mods`, keeps non-explicit mods unchanged, and for each explicit mod picks one `percent = random.Next(78, 123)`, rolls each stat in its native range, and scales only `Scales(mod, stat)` stats via `VolatileValue`. Add `<Compile Include="../Waypoint/UniqueCrafting.cs" ... />` to `Waypoint.Linux.csproj`'s shared compile list.

- [ ] **Step 5: Run tests and build both projects**

Run: `dotnet test Waypoint.slnx --filter UniqueCrafting` and `dotnet build Waypoint.Linux.slnx`.
Expected: tests pass, both builds succeed.

- [ ] **Step 6: Commit**

```bash
git add src/Waypoint/CrafterCatalog.cs src/Waypoint/UniqueCrafting.cs src/Waypoint.Linux/Waypoint.Linux.csproj tests/Waypoint.Tests/
git commit -m "feat: parse unique crafter catalog and volatile rolls"
```

---

### Task 4: Waypoint unique item spec and saved file

**Files:**
- Modify: `Waypoint/src/Waypoint/CraftedItems.cs`
- Test: `Waypoint/tests/Waypoint.Tests/CrafterCatalogTests.cs` or new test file

**Interfaces:**
- Consumes: existing `CraftedItem`, `CraftedMod`, `CraftedItems`.
- Produces:
  - `CraftedItem.Unique : string?`
  - `CraftedItems.Load(string fileName = "crafted-items.json")`
  - `CraftedItems.Save(IEnumerable<CraftedItem> items, string fileName = "crafted-items.json")`
  - `CraftedItem.Spec()` includes `"unique"` only when `Unique` is non-empty.

- [ ] **Step 1: Write failing test**

Assert:
- `new CraftedItem { Base = "...", Rarity = "rare" }.Spec()` does not contain `"unique"` and keeps existing fields;
- `new CraftedItem { Base = "...", Rarity = "unique", Unique = "Mageblood", States = ["corrupted"], Mods = [new CraftedMod { Id = "X", Section = "explicit", Values = [5] }] }.Spec()` contains `"unique":"Mageblood"` and the mod values.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test Waypoint.slnx --filter Crafted`.
Expected: FAIL.

- [ ] **Step 3: Implement the additive spec field and file overload**

Add `public string? Unique { get; set; }` to `CraftedItem`. In `Spec()`, include `unique = string.IsNullOrEmpty(Unique) ? null : Unique` alongside existing fields with the same null-omitting JSON options. Change `CraftedItems.File` to a method `File(string fileName)` and update `Load`/`Save` to accept optional `fileName` defaulting to `"crafted-items.json"`; keep existing callers unchanged.

- [ ] **Step 4: Run test and existing Waypoint tests**

Run: `dotnet test Waypoint.slnx --filter Crafted` then `dotnet test Waypoint.slnx`.
Expected: pass.

- [ ] **Step 5: Commit**

```bash
git add src/Waypoint/CraftedItems.cs tests/Waypoint.Tests/
git commit -m "feat: add unique field to crafted item specs"
```

---

### Task 5: Windows Unique crafter window and Tools card

**Files:**
- Create: `Waypoint/src/Waypoint/UniqueCrafterWindow.xaml`
- Create: `Waypoint/src/Waypoint/UniqueCrafterWindow.xaml.cs`
- Modify: `Waypoint/src/Waypoint/ToolsTab.xaml`
- Modify: `Waypoint/src/Waypoint/ToolsTab.xaml.cs`

**Interfaces:**
- Consumes: Task 3 `CrafterCatalog.Uniques`, `CraftUnique`, `UniqueMod`, `UniqueCrafting`; Task 4 `CraftedItem.Unique`, `CraftedItems.Load/Save` with `"unique-crafted-items.json"`; existing `WaypointToolsMod`, `CrafterLanguage`, `Theme`, `Dialog`.
- Produces: `UniqueCrafterWindow(Shared shared)`; `ToolsTab.OpenUniqueCrafter`.

- [ ] **Step 1: Add the Tools card**

In `ToolsTab.xaml`, add a card next to the item crafter card with `UniqueCrafterButton` ("Open unique crafter"), title "Unique crafter" and text describing choosing any unique, corruption implicit or Volatile Vaal Orb result, preview and Give item. In `ToolsTab.xaml.cs` add `UniqueCrafterWindow? _uniqueCrafter` and `OpenUniqueCrafter` mirroring `OpenItemCrafter` (one window, bring forward, center on main window). Keep existing `L.Text` localization pattern.

- [ ] **Step 2: Create the window layout**

Create `UniqueCrafterWindow.xaml` as a `FormWindow` like `ItemCrafterWindow.xaml` with the same three columns and styles (`Shell.*` / `Crafter.*` resources):
- left: tabs/pages `Uniques` (search box + `UniqueList`) and `Corruption` (search box + `CorruptionList`), plus `Saved` page using the same list pattern as the item crafter;
- center: unique header (`UniqueTitle`, `UniqueSummary`, icon), item level slider/box, quality slider/box, mode buttons (`None`, `Vaal corruption`, `Volatile Vaal Orb`), volatile notice + `Roll volatile` button, mod cards (`ModRows`), empty-state text;
- right: preview card and bottom action panel (`LabelBox`, `SaveButton`, `GiveButton`, `CopyButton`, reset) plus status row, matching the item crafter's structure.

- [ ] **Step 3: Implement selected-unique and mode behavior**

In `UniqueCrafterWindow.xaml.cs`:
- Load `CrafterCatalog.LoadAsync()` and `CraftedItems.Load("unique-crafted-items.json")`; on load if catalog has no uniques, show status text that the Gateway does not list uniques yet and keep the editor disabled.
- Left list shows `catalog.Uniques` filtered by search over `Name`, `Base` and `Class`; selecting a unique creates a fresh `CraftedItem` with `Unique = u.Name`, `Base = u.Base`, `Rarity = "unique"`, `ItemLevel = u.ItemLevel`, `States = [..u.States]`, `Mods = [..u.Mods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [..m.Values] })]`.
- Load `CrafterLanguage.Load(catalog)` for wording; use `catalog.Lines(mod, values)` and `_display.ModName(mod)` as the item crafter does. Keep hidden mods in `_item.Mods` but skip them in mod cards and preview.
- Mode enum/state: `None`, `Vaal`, `Volatile`.
  - Selecting `Vaal`: if `_item.States` lacks `"corrupted"` add it; show/allow corruption page; keep existing unique implicits; when a corruption mod is chosen, remove any previously chosen tool corruption mod and append `new CraftedMod { Id = mod.Id, Section = "implicit", Values = [.. max range values] }`; track its id/section so it can be replaced or removed.
  - Selecting `Volatile`: remove any chosen tool corruption implicit; ensure `"corrupted"` state; refuse/disable if the unique's `Volatile` flag is false (show tooltip/status); immediately call `RollVolatile` for the current explicit mods; set `_volatile = true`.
  - Selecting `None`: remove chosen tool corruption implicit and remove `"corrupted"` unless inherent to the unique; set `_volatile = false`; clamp explicit values back to native ranges where needed.
- Mod cards: each visible mod gets kind label, wording (`ModLine` with `_display.Lines`), and one slider + text box per stat. Range is `UniqueCrafting.VolatileRange(mod, stat, native)` for explicit mods in Volatile mode and when the stat scales, otherwise the unique mod range; any whole number is accepted in boxes. Hidden mods stay untouched. Corruption implicit card has Remove. No add/remove controls for fixed unique mods.
- `Roll volatile` calls `UniqueCrafting.RollVolatile(unique, catalog.Mods, Random.Shared)`, replaces `_item.Mods` with the returned list (hidden mods included), then redraws.
- Preview: use unique rarity color (orange), unique name as the title, base name under it, then class, quality, item level, requirements, implicits (including chosen corruption), explicits (skip hidden), and states/corrupted marks like the item crafter. Use game wording from catalog; hidden mods excluded.
- Save/Give/Copy/Reset/Saved list mirror `ItemCrafterWindow` using `CraftedItems.Save(_saved, "unique-crafted-items.json")`; Give uses `WaypointToolsMod` with `_item.Spec()` and the same install offer/status handling. Copy uses `"/item_give " + _item.Spec()` and warns over `SwitchToSource.ChatBoxLimit`.
- Reset clears search, mode to None, selection, and opens an empty `CraftedItem`.

- [ ] **Step 4: Build and verify Windows project**

Run in `Waypoint`: `dotnet build src/Waypoint/Waypoint.csproj`.
Expected: build succeeds with no warnings (warnings are errors). Run `dotnet test Waypoint.slnx`.

- [ ] **Step 5: Commit**

```bash
git add src/Waypoint/UniqueCrafterWindow.xaml src/Waypoint/UniqueCrafterWindow.xaml.cs src/Waypoint/ToolsTab.xaml src/Waypoint/ToolsTab.xaml.cs
git commit -m "feat: add Windows unique crafter window"
```

---

### Task 6: Linux Unique crafter window and Tools card

**Files:**
- Create: `Waypoint/src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml`
- Create: `Waypoint/src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml.cs`
- Modify: `Waypoint/src/Waypoint.Linux/Views/ToolsTab.axaml`
- Modify: `Waypoint/src/Waypoint.Linux/Views/ToolsTab.axaml.cs`

**Interfaces:**
- Consumes: Task 3/4 shared types and `UniqueCrafting.cs` linked by Task 3; Avalonia `FormWindow`, `Material.Icons.Avalonia`, `AppTheme`, `Dialog`, `ViewTools.Copy`, `WaypointToolsMod`.
- Produces: Avalonia `UniqueCrafterWindow(Shared shared)`; Linux Tools card and `OpenUniqueCrafter`.

- [ ] **Step 1: Add the Linux Tools card and localization**

In `Views/ToolsTab.axaml` add the unique crafter card matching the item crafter card pattern. In `Views/ToolsTab.axaml.cs` add the localization lines (`UniqueCrafterButton`, `UniqueCrafterTitle`, `UniqueCrafterText`), `UniqueCrafterWindow? _uniqueCrafter`, and `OpenUniqueCrafter` mirroring `OpenItemCrafter`.

- [ ] **Step 2: Port the Unique crafter window to Avalonia**

Create `UniqueCrafterWindow.axaml` and `.axaml.cs` mirroring Task 5 with Avalonia APIs:
- copy the item crafter's toolbar/page/layout patterns and local styles from `ItemCrafterWindow.axaml`;
- use `MaterialIconKind`, `IsVisible`, `Tapped`/`DoubleTapped`, `SelectionChanged`, `IsCheckedChanged`, `Dispatcher.UIThread.Post`, `ViewTools.Copy`, `AppTheme.Brush`, and `CraftedItems.Load/Save("unique-crafted-items.json")` as in the existing Linux item crafter;
- preserve the same mode rules, hidden-mod handling, corruption implicit replacement, Volatile range/Roll volatile, preview and Give/Save/Copy/Reset behavior as Task 5.

- [ ] **Step 3: Build and verify Linux project**

Run in `Waypoint`: `dotnet build Waypoint.Linux.slnx` and `dotnet test Waypoint.slnx`.
Expected: builds succeed and tests pass.

- [ ] **Step 4: Commit**

```bash
git add src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml.cs src/Waypoint.Linux/Views/ToolsTab.axaml src/Waypoint.Linux/Views/ToolsTab.axaml.cs
git commit -m "feat: add Linux unique crafter window"
```

---

### Task 7: Documentation and final verification

**Files:**
- Modify: `Waypoint/docs/launcher.md`

**Interfaces:**
- Consumes: completed tool behavior from Tasks 1-6.
- Produces: user-facing documentation for the Unique crafter and updated Tools table.

- [ ] **Step 1: Update docs**

In `Waypoint/docs/launcher.md`:
- update the Tools section table row to mention both item crafter and unique crafter;
- add a "Tools: the unique crafter" section describing the unique list, Vaal corruption implicit mode, Volatile Vaal Orb mode (mutually exclusive, expanded 0.78-1.22 range, Roll volatile), Save/Give/Copy/Reset, and saved file;
- note that uniques come from the Gateway's additive `unique` catalog lines and that older Gateways show no uniques.

- [ ] **Step 2: Run final verification**

In `Waypoint`: `dotnet test Waypoint.slnx`, `dotnet build Waypoint.Linux.slnx`, `dotnet build src/Waypoint/Waypoint.csproj`.
In `LocalExile`: `dotnet build GameServer.slnx`, `dotnet test tests/GameServer.Gateway.Tests`.
Expected: all builds and tests pass.

- [ ] **Step 3: Commit**

```bash
git add docs/launcher.md
git commit -m "docs: describe the unique crafter"
```
