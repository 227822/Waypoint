# Unique crafter Foulborn support design

## Intent

Extend the Unique crafter with exact Foulborn editing: a unique that has a Foulborn version can be marked Foulborn and
have one or two of its explicit modifiers replaced with their Foulborn counterparts, chosen by the user. Foulborn is
independent of the existing None / Vaal corruption / Volatile Vaal Orb modes and can be combined with them.

## Goals

- Show Foulborn replacement choices only for uniques that have Foulborn versions in LocalExile's
  `unique_item_foulborn_mods` data.
- Let the user replace one or two eligible explicit modifiers in place, choosing among all Foulborn counterparts the
  server would allow for that original modifier (some originals have two options). An original can be restored.
- Mark the item Foulborn so the game shows the `Foulborn {Name}` name and Foulborn icon, and the preview/saved list show
  it too.
- Keep Foulborn when combined with Vaal corruption or Volatile Vaal Orb results; Volatile rerolls use the active
  (original or Foulborn) modifier ranges.
- Save, Give item, and Copy `/item_give` all preserve Foulborn state and replacements.
- Work on both Windows (WPF) and Linux (Avalonia), with every new interface string translated.
- Keep existing catalog and `/item_give` behavior compatible.

## Non-goals

- A random Foulborn roll button or choosing random replacements.
- More than two replaced modifiers.
- Foulborn variants as separate entries in the unique list.
- Changing how non-unique items or existing currency systems handle Foulborn.
- Foulborn currencies, crafting, acquisition, or game rules.

## Constraints

- LocalExile changes stay in the Gateway item-crafter hook and `MutatedUniqueCatalog`; no mod change is required.
- Existing `ItemCrafter.Catalog(...)`, `ItemCrafter.Build(...)`, and old `/item_give` specs continue to work unchanged.
  New catalog and spec fields are additive and optional.
- Waypoint stays server-independent: it reads the Gateway catalog and sends `/item_give` through `WaypointToolsMod`.
- Retired Foulborn mods excluded by `MutatedUniqueCatalog.Mutate` stay excluded from the catalog choices.
- Follow the existing WPF/Avalonia duplication and `L.Text` / `{l:Loc ...}` localization pattern.

## Design

### LocalExile catalog and build

- Refactor `MutatedUniqueCatalog` to expose the per-explicit-slot replacement options it already computes for
  `Mutate`, using the same exact-Id-then-same-stats matching and retired-mod exclusions. `Mutate` calls the shared
  helper so its behavior is unchanged.
- In `ItemCrafter.Catalog`, each `unique` line's explicit mod entry gains an optional `foulborn` array. Each option
  carries `id`, `values` (representative values), and `ranges` (per-stat ranges) like the unique's own mod entries.
  Foulborn mods are also added to the catalog's normal `mod` lines so Waypoint can word them and emit their stat
  descriptions.
- `ItemCrafter.Spec` gains optional `foulborn` (boolean, default false). When true on a unique, `Build` sets
  `Item.Foulborn = true`; when true without a unique, it is refused with a clear error. Without it, old specs behave as
  before.
- `Agents/docs/dev/item-crafter.md` documents the new `foulborn` catalog field and spec field.

### Waypoint catalog, recipe model, and crafting helpers

- `CraftUnique`'s `UniqueMod` gains optional Foulborn replacement options parsed from the additive catalog field;
  catalogs without it parse exactly as before.
- `CraftedItem` gains persisted `Foulborn` (default false). Its `/item_give` JSON sends `foulborn: true` only when set,
  so old saved items and ordinary items are unchanged.
- The unique crafter tracks the selected Foulborn replacement for each eligible unique mod slot (none, or one of that
  slot's options). Replacing a mod swaps it in place in `_item.Mods` with the option's values and ranges; restoring or
  turning Foulborn off puts the original mod back.
- Volatile rolling and range clamping operate on the active mods: Foulborn replacements use their own catalog ranges,
  and a Volatile roll keeps Foulborn selections and the Foulborn flag.

### Waypoint Unique crafter UI

- Add a **FOULBORN** section beside the corruption controls with a **Foulborn unique** checkbox, enabled only when the
  unique has at least one eligible explicit mod. An ineligible unique shows a short explanation that it has no Foulborn
  version.
- While Foulborn is checked, eligible explicit mod cards show a picker listing **Original** and each Foulborn
  counterpart. Up to two modifiers can be replaced at once; remaining pickers are disabled once two are selected.
- Turning Foulborn off restores all originals and clears the flag. Give item requires at least one replacement when
  Foulborn is checked, matching real Foulborn items.
- Mod cards for replaced mods show a Foulborn tag; the preview title uses `Foulborn {Name}` and shows the active mods.
  Saved rows identify Foulborn items.
- Port the same behavior to the Linux window and add translations for all new text.
- Update `docs/launcher.md`.

## What is left to the builder

- Exact spacing and wording of new labels and hints beyond the terms named above.
- Whether the per-mod replacement picker is a ComboBox or an equivalent inline choice, following each window's existing
  controls.
- Internal helper layout so WPF and Avalonia share the non-UI Foulborn/replacement logic where practical.
- Test placement: Waypoint adds unit tests for catalog parsing, spec serialization, and Volatile/Foulborn range logic;
  LocalExile follows its no-committed-tests PR rule and verifies locally.
