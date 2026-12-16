# Unique Crafter Foulborn Support Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let Waypoint's Unique crafter create Foulborn uniques with one or two exact chosen Foulborn modifier replacements, combinable with Vaal and Volatile modes.

**Architecture:** LocalExile exposes Foulborn replacement options on each unique catalog mod and accepts `foulborn: true` in `/item_give`. Waypoint parses those additive fields, saves the Foulborn flag, selects replacements through shared non-UI helpers, and mirrors the UI in WPF and Avalonia.

**Tech Stack:** C#/.NET 10 Gateway and Waypoint, WPF + MaterialDesign, Avalonia, xUnit, Python translation tools.

**Spec:** `Waypoint/docs/superpowers/specs/2026-12-16-unique-crafter-foulborn-design.md`

## Global Constraints

- Work on `feat/unique-crafter` in both repos; merge completed work into `playtest/integration` in both and push both branches.
- In this WSL workspace run dotnet through `"/mnt/c/Program Files/dotnet/dotnet.exe"` and Python as `python3.12`.
- Do not commit test changes in LocalExile (`CONTRIBUTING.md`); run local tests if useful and remove them before committing.
- Keep existing `ItemCrafter.Catalog` / `ItemCrafter.Build` overloads and old catalog/spec JSON compatible; new fields are additive and optional.
- Retired Foulborn mods excluded by `MutatedUniqueCatalog.Mutate` stay excluded from catalog choices.
- All new Waypoint UI text must use `L.Text` / `{l:Loc ...}` and exist in `Strings.resx`, `Strings.ru.resx`, and `Strings.zh-CN.resx`. Also fix the existing missing unique-crafter translations reported by `tools/missing-translations.py`.
- No random Foulborn button, no more than two replacements, no new mod or server endpoint.

## Review Focus

- Old catalogs without `foulborn` options and saved items without `Foulborn` must load and serialize exactly as before.
- A Foulborn replacement must remain selected and use its own ranges through Volatile rolls, Vaal clamping, mode changes and saved-item reopen.
- Turning Foulborn off or opening another unique must restore originals and clear stale Foulborn replacements.
- Giving or copying must not emit `foulborn` for ordinary items or permit a Foulborn item with zero replacements, and must not exceed two replacements.
- Foulborn mods must be in the catalog `mod` lines with stats and descriptions so cards and preview word them; all new/old missing strings must translate.

---

### Task 1: LocalExile Foulborn catalog and build contract

**Files:**
- Modify: `LocalExile/src/GameServer.Gateway/Item/MutatedUniqueCatalog.cs`
- Modify: `LocalExile/src/GameServer.Gateway/Item/ItemCrafter.cs`
- Modify: `LocalExile/Agents/docs/dev/item-crafter.md`
- Test (temporary only, do not commit): `LocalExile/tests/GameServer.Gateway.Tests/FoulbornCrafterTests.cs`

**Interfaces:**
- Produces `MutatedUniqueCatalog.FoulbornSlot(int Index, string OriginalId, IReadOnlyList<ModCatalog.Mod> Options)` and `IReadOnlyList<FoulbornSlot> FoulbornSlots(Item uniqueItem, string uniqueName, ModCatalog mods)`.
- Produces optional unique mod JSON key `foulborn`: array of `{id, values, ranges}` objects; objects otherwise have the existing `{id, section, values, ranges}` shape.
- Produces `ItemCrafter.Spec.Foulborn` (`bool?` parameter mapped to JSON `foulborn`); `ItemCrafter.Build` sets `Item.Foulborn = true` when true on a unique and refuses `foulborn: true` without `unique`.

- [ ] **Step 1: Write a temporary failing test** covering `FoulbornSlots` options matching exact Ids, same-stats fallback, excluded retired mod ids, and no options for an ineligible unique. Run `"/mnt/c/Program Files/dotnet/dotnet.exe" test tests/GameServer.Gateway.Tests -c Release --filter FullyQualifiedName~FoulbornCrafterTests --nologo`; expect compile/test failure because `FoulbornSlots` does not exist.
- [ ] **Step 2: Refactor `MutatedUniqueCatalog`** to implement `FoulbornSlot`/`FoulbornSlots` with the existing exact-Id-then-same-stats matching and retired-id exclusions; make `Mutate` consume `FoulbornSlots` without changing its result rules (`Foulborn = true`, replace `count` slots).
- [ ] **Step 3: Extend `ItemCrafter.Catalog`** to look up `FoulbornSlots` for each deterministic template, add every option mod to the catalog `mods` dictionary, and attach a `foulborn` array to each matching explicit mod entry. Emit option `values` as each stat's top native value and `ranges` as the mod's native ranges; omit `foulborn` where there are no options.
- [ ] **Step 4: Extend `ItemCrafter.Spec` and `Build`** with optional `bool? Foulborn`. In `Build`, set `item = item with { Foulborn = true }` for a unique when true; return an error when true without `unique`. Update `Agents/docs/dev/item-crafter.md` for the new unique-mod key and additive spec flag.
- [ ] **Step 5: Run temporary test and existing Gateway checks** (`FoulbornCrafterTests`, then `Data`, `Core`, `Gateway` test suites). Delete the temporary test file. Run `"/mnt/c/Program Files/dotnet/dotnet.exe" build GameServer.slnx -c Release -p:Precompile=false`; expect 0 warnings/errors.
- [ ] **Step 6: Commit even though LocalExile tests are not committed:**
  ```bash
  git add src/GameServer.Gateway/Item/MutatedUniqueCatalog.cs src/GameServer.Gateway/Item/ItemCrafter.cs Agents/docs/dev/item-crafter.md
  git commit -m "feat(items): expose Foulborn options in the unique crafter"
  ```

---

### Task 2: Waypoint catalog, saved item spec, and Foulborn crafting helpers

**Files:**
- Modify: `Waypoint/src/Waypoint/CrafterCatalog.cs`
- Modify: `Waypoint/src/Waypoint/CraftedItems.cs`
- Modify: `Waypoint/src/Waypoint/UniqueCrafting.cs`
- Test: `Waypoint/tests/Waypoint.Tests/CrafterCatalogTests.cs`
- Test: `Waypoint/tests/Waypoint.Tests/UniqueCraftingTests.cs` (create)

**Interfaces:**
- Adds `UniqueFoulbornMod(string Id, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges)` and optional fifth `UniqueMod` parameter `IReadOnlyList<UniqueFoulbornMod>? Foulborn = null`.
- Adds `CraftedItem.Foulborn` (`bool`, default false) and `Spec()` emits `"foulborn": true` only when true.
- Adds `UniqueCrafting.HasFoulborn(CraftUnique)`, `UniqueCrafting.FoulbornCount(CraftUnique, IReadOnlyList<CraftedMod>)`, `UniqueCrafting.ActiveMod(CraftUnique, CraftedMod)`, and optional `IReadOnlyList<CraftedMod>? activeMods = null` parameter on `RollVolatile`.

- [ ] **Step 1: Write failing Waypoint tests**:
  - In `CrafterCatalogTests.cs`: parse a unique line whose explicit mod has `foulborn` options and assert ids/values/ranges; parse an older unique line without `foulborn` and assert empty options.
  - In `UniqueCraftingTests.cs`: assert `ActiveMod` resolves original and Foulborn options; assert `RollVolatile(..., activeMods)` keeps a Foulborn id and rolls its values from the Foulborn option's range; assert `FoulbornCount` counts one/two replacements; assert `CraftedItem.Spec()` includes `"foulborn":true` only when `Foulborn` is set.
  Run `"/mnt/c/Program Files/dotnet/dotnet.exe" test tests/Waypoint.Tests/Waypoint.Tests.csproj --filter "FullyQualifiedName~Foulborn|FullyQualifiedName~unique_catalog" --nologo`; expect failures.
- [ ] **Step 2: Implement catalog parsing** in `CrafterCatalog.cs` with optional additive `foulborn` array parsing (`id`, optional `values`, optional `ranges`), defaulting to null/empty for old catalogs.
- [ ] **Step 3: Add `CraftedItem.Foulborn` and spec serialization** in `CraftedItems.cs`; update `CraftedItem.Copy` untouched (JSON handles it).
- [ ] **Step 4: Implement `UniqueCrafting` helpers** in `UniqueCrafting.cs`:
  - `HasFoulborn` true when any explicit unique mod has Foulborn options.
  - `FoulbornCount` counts slots whose current crafted mod id matches one of that slot's Foulborn option ids.
  - `ActiveMod` returns the original `UniqueMod` or a synthesized `UniqueMod` from the matching Foulborn option for the crafted mod id/section.
  - `RollVolatile` accepts optional active mods; iterates active mods (or the original unique template mods when null), rolls only explicit known mods, uses ranges from `ActiveMod`/mod, and preserves non-explicit mods and Foulborn ids.
- [ ] **Step 5: Run the two test files and then all Waypoint tests**, expecting all pass. Commit:
  ```bash
  git add src/Waypoint/CrafterCatalog.cs src/Waypoint/CraftedItems.cs src/Waypoint/UniqueCrafting.cs tests/Waypoint.Tests/CrafterCatalogTests.cs tests/Waypoint.Tests/UniqueCraftingTests.cs
  git commit -m "feat(crafter): model Foulborn replacements and spec"
  ```

---

### Task 3: WPF Unique crafter Foulborn UI

**Files:**
- Modify: `Waypoint/src/Waypoint/UniqueCrafterWindow.xaml`
- Modify: `Waypoint/src/Waypoint/UniqueCrafterWindow.xaml.cs`

**Interfaces:**
- Consumers: Task 2 `CraftUnique.Mod.Foulborn`, `UniqueCrafting.HasFoulborn/FoulbornCount/ActiveMod/RollVolatile`, `CraftedItem.Foulborn`.
- Produces handlers `FoulbornChanged`, per-mod replacement state in `_item.Mods`, active-range clamping, and Foulborn validation in `GiveItem`.

- [ ] **Step 1: Add the Foulborn section and remove the Random roll button in XAML**: after `VolatilePanel`, add a `FOULBORN` heading, `FoulbornCheck` checkbox (`Foulborn unique`) with `Checked`/`Unchecked="FoulbornChanged"`, and `FoulbornHint` text. Remove the `RollVolatileButton` from `VolatilePanel` (keep the explanatory text; selecting Volatile mode still rolls its initial result).
- [ ] **Step 2: Add window state/behavior**:
  - On open/new item default `Foulborn=false`; on saved reopen keep `saved.Foulborn`; if false, original mods remain; if Foulborn option id is in `_item.Mods`, keep it selected.
  - `ShowItem` sets checkbox enabled only when `UniqueCrafting.HasFoulborn(_unique)`, sets checked from `_item.Foulborn`, shows hint: ineligible explanation, or choose up-to-two guidance; `ShowItem`/`ShowModRows` mark replaced mods.
  - `FoulbornChanged`: checked sets `_item.Foulborn=true`; unchecked restores original mods for all replaced explicit slots and sets false; refresh item/cards/preview.
  - `ShowModRows` iterates item mod indices; for eligible explicit slots while `_item.Foulborn` is true adds a `ComboBox` choice list `[Original, ...Foulborn options]`, binds selected choice, replaces `_item.Mods[slot]` with option values or restores original values; disables unselected pickers once `FoulbornCount >= 2`; raises item refresh without recursion guards breaking.
  - `ModCard`/`KindOf` shows Foulborn tag on replaced mods; active mod lookup uses `UniqueCrafting.ActiveMod`; clamping uses active ranges.
  - `SetMode` passes `_item.Mods` into `RollVolatile`, preserving Foulborn mods/flag; delete the unused `RollVolatile` button handler.
  - Header/preview title uses localized `Foulborn {0}` when `_item.Foulborn`; saved rows include Foulborn in name/detail; Give and Copy validate at least one Foulborn replacement when Foulborn is checked.
- [ ] **Step 3: Build the WPF project** and run Waypoint tests; expect 0 warnings/errors and all tests pass.
- [ ] **Step 4: Commit:**
  ```bash
  git add src/Waypoint/UniqueCrafterWindow.xaml src/Waypoint/UniqueCrafterWindow.xaml.cs
  git commit -m "feat(crafter): add Foulborn editing to the Windows unique crafter"
  ```

---

### Task 4: Linux Avalonia Unique crafter Foulborn UI

**Files:**
- Modify: `Waypoint/src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml`
- Modify: `Waypoint/src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml.cs`

**Interfaces:**
- Consumes the same Task 2 APIs and mirrors Task 3 behavior in Avalonia controls.

- [ ] **Step 1: Mirror the Foulborn section and remove the Volatile roll button** in `UniqueCrafterWindow.axaml` with Avalonia `CheckBox` (`IsCheckedChanged="FoulbornChanged"`), hint text, and heading; remove the roll-volatile button from `VolatilePanel` and its handler.
- [ ] **Step 2: Port Task 3 behavior** to the Avalonia code-behind: saved/new Foulborn state, `ShowItem` eligibility/hint, checkbox restore/clear, per-mod `ComboBox` replacement picker with max two replacements, Foulborn card tag, preview/header/title prefix, saved row, active ranges through `ActiveMod`, Volatile active mods, and Give/Copy validation.
- [ ] **Step 3: Build and test Linux solution** with `dotnet build Waypoint.Linux.slnx -c Release` and `dotnet test Waypoint.Linux.slnx -c Release --no-build`; expect 0 warnings/errors and all tests pass.
- [ ] **Step 4: Commit:**
  ```bash
  git add src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml src/Waypoint.Linux/Views/UniqueCrafterWindow.axaml.cs
  git commit -m "feat(crafter): add Foulborn editing to the Linux unique crafter"
  ```

---

### Task 5: Translations, docs, full headless verification, and playtest integration

**Files:**
- Modify: `Waypoint/src/Launcher.Core/Resources/Strings.resx`
- Modify: `Waypoint/src/Launcher.Core/Resources/Strings.ru.resx`
- Modify: `Waypoint/src/Launcher.Core/Resources/Strings.zh-CN.resx`
- Modify: `Waypoint/docs/launcher.md`
- Modify/commit: the new design and plan docs if not already committed.

- [ ] **Step 1: Run `python3.12 tools/missing-translations.py`**, collecting all new Foulborn strings and existing missing unique-crafter strings. Add all of them with `python3.12 tools/add-translations.py <batch.json>` to all three catalogs, with proper ru/zh-CN text and placeholders.
- [ ] **Step 2: Update `docs/launcher.md`** documenting Foulborn support, up-to-two replacements, independence from Vaal/Volatile, and saved/give behavior; remove references to the removed Roll volatile button.
- [ ] **Step 3: Run complete headless checks** in Waypoint:
  - Release Windows build `dotnet build Waypoint.slnx -c Release`
  - Release tests `dotnet test Waypoint.slnx -c Release --no-build`
  - Core checks `dotnet run --project tests/Launcher.Checks -c Release --no-build`
  - Linux Release build/tests `dotnet build Waypoint.Linux.slnx -c Release` and `dotnet test Waypoint.Linux.slnx -c Release --no-build`
  - `python3.12 tools/missing-translations.py`
  - `git diff --check`
  And in LocalExile run Release build, Data/Core/Gateway tests, and `mod-compat`.
- [ ] **Step 4: Commit translations/docs/design/plan**, push both `feat/unique-crafter` branches, then merge each into `playtest/integration` and push both playtest branches.
