# Unique crafter design

## Intent

Add a **Unique crafter** tool to Waypoint that spawns any LocalExile unique item into the running game. It should feel
like the existing item crafter: search and pick the item, adjust it, preview it, save it, and give it to the character
in game. It must support either a Vaal Orb corruption implicit of choice or the surviving result of a Volatile Vaal Orb,
never both at once.

## Goals

- List every unique available from LocalExile's `UniqueCatalog`, including selectable variants (`Name (Variant)` and
  Forbidden Flame/Flesh class and Uber variants).
- Give a unique with a chosen corruption implicit from its base's Vaal Orb corruption pool. The chosen implicit is added
  alongside the unique's existing implicits; the item is marked Corrupted.
- Give the surviving result of a Volatile Vaal Orb: a Corrupted unique with no chosen corruption implicit, whose explicit
  scalable stats may be any value in the 0.78-1.22x range around the unique's native roll range. Manual editing uses
  sliders and boxes covering that range; a **Roll volatile** button rolls a valid result the way the server would.
- Show the item in a game-style preview and support Save, Give item, Copy `/item_give` and Reset like the item crafter.
- Work on both Windows (WPF) and Linux (Avalonia).
- Keep existing commands and tool APIs compatible.

## Non-goals

- Spawning the destroyed outcome of a Volatile Vaal Orb (there is no item to give).
- Importing copied unique item text into the existing item crafter.
- Changing the existing item crafter's behaviour for normal, magic and rare items.
- Adding arbitrary modifiers beyond the unique's own modifiers and the chosen corruption implicit.
- Game artwork; the tool reuses the existing Material icon style.

## Constraints

- LocalExile changes stay in the Gateway's existing item-crafter hook (`GameServer.Gateway/Item/ItemCrafter.cs` and
  supporting files). No mod change is required.
- Existing `ItemCrafter.Catalog(...)` and `ItemCrafter.Build(...)` signatures remain callable, and existing `/item_give`
  JSON keeps working unchanged. New catalog fields and spec fields are additive; old consumers ignore them.
- Waypoint does not reference server projects. It reads the Gateway's `crafter` output and gives items through
  `WaypointToolsMod`.
- New interface text uses `L.Text` / `{l:Loc ...}` so the existing language switch continues to work.

## Approaches considered

1. **Extend the server hook and add a dedicated Waypoint window (chosen).** LocalExile emits unique definitions and
   resolves a unique name in `ItemCrafter.Build`; Waypoint adds a focused tool beside the item crafter. This keeps
   unique identity, artwork and special creation rules on the server and keeps the UI simple.
2. **Add a unique mode to the existing item crafter.** Rejected: the user asked for a separate tool; mixing two item
   models, saved lists and validation would complicate an already large window.
3. **Reconstruct uniques in Waypoint from existing mod/base catalog data.** Rejected: the current catalog lacks unique
   name words, artwork, hidden mods, variants and unique-specific roll ranges. Duplicating that data in Waypoint would
   drift from the server.

## Design

### LocalExile catalog and build

- `ItemCrafter.Catalog` gains an overload taking a `UniqueCatalog`; the existing overload keeps its current output and
  signature. The Gateway's `crafter` mode calls the new overload.
- A new JSON line type `unique` describes each selectable unique:
  - `name` (the string `UniqueCatalog.Find` accepts), `base`, `class`, `itemLevel`, `states` (inherent corrupted,
    mirrored and influence states), `fractured`, `volatile` (whether the server accepts the item for a Volatile Vaal
    Orb), and `mods`.
  - Each mod entry carries `id`, `section`, `values` (a representative rolled value per stat) and `ranges` (the
    unique-specific range of each stat, falling back to the mod's own range).
  - The catalog builds a deterministic template through `UniqueCatalog.Create` so hidden and special mods are included;
    hidden mods are marked by their `hidden` section and preserved by the tool.
  - Mod lines add optional `unscalable` and per-stat `scalable` fields so the tool can apply the Volatile Vaal Orb rule,
    and stat descriptions for unique-only mods are emitted.
- `VaalCorruption` gets a shared eligibility check used by both `VolatileCorrupt` and the catalog so `volatile` is
  accurate.
- `ItemCrafter.Spec` gains optional `unique`. When present, `ItemCrafter.Build`:
  - resolves it with `UniqueCatalog.Find`, creates the authentic unique with `UniqueCatalog.Create`, and returns a clear
    error for an unknown unique;
  - keeps the unique's identity, name word, artwork, hidden mods and special creation data;
  - applies the tool's item level, quality, states, sockets and complete mod list (or keeps the created mods when the
    list is omitted);
  - accepts out-of-range values as the existing dev tool does, so Volatile Vaal results need no special server branch.
  - An overload taking `UniqueCatalog` is added; the existing overload lazily creates one when needed.
- `Agents/docs/dev/item-crafter.md` records the additive catalog and spec fields.

### Waypoint catalog and saved items

- `CrafterCatalog` parses the new `unique` lines into a `CraftUnique` record and reads optional `unscalable` / `scalable`
  flags with backward-compatible defaults.
- A pure helper computes the possible Volatile Vaal result range per stat:
  - only scalable stats of mods that are not `unscalable` expand;
  - the range spans the rounded 0.78 and 1.22 ends of the stat's native minimum and maximum, using
    `MidpointRounding.AwayFromZero`;
  - the roll helper rerolls each explicit stat in its native range, picks one percentage 78-122 per explicit mod, and
    multiplies that mod's scalable stats, rounding away from zero.
- `CraftedItem` gains optional `unique`. Its `/item_give` JSON includes `unique` only when set. Saved unique items use a
  separate file (`unique-crafted-items.json`) so the existing item crafter's saved list is unchanged.

### Waypoint Unique crafter window

- A **Unique crafter** card on Tools opens a separate window on both Windows and Linux, matching the item crafter's
  three-column layout.
- Left: a searchable unique list showing name, base and class, with a page for choosing corruption implicits.
- Center:
  - unique header, item level, quality and preview;
  - a mode choice: **None**, **Vaal corruption** or **Volatile Vaal Orb**;
  - in Vaal mode: the base's corruption implicit pool, filtered by search; choosing one adds it as an implicit and
    marks the item Corrupted; choosing another replaces the previously chosen corruption implicit;
  - in Volatile mode: corruption implicit selection is unavailable, no chosen corruption implicit is present, the item
    is Corrupted, explicit scalable stats use the expanded range, and **Roll volatile** rolls a valid result; switching
    back to None restores native ranges;
  - mod cards word each mod with the existing stat descriptions and expose per-stat sliders/boxes; hidden mods are kept
    but not displayed.
- Right: game-style preview with the unique name and base, item level, quality, implicits, explicits, corruption and
  inherent states.
- Toolbar/actions mirror the item crafter: Save/Saved, Give item through `WaypointToolsMod`, Copy `/item_give`, Reset.
- `docs/launcher.md` documents the new tool and its modes.

## What is left to the builder

- Exact visual spacing and wording of new labels beyond the terms named here.
- Whether to factor shared crafter UI helpers or duplicate the small pieces needed by the new window, following the
  existing WPF/Avalonia separation.
- Test placement in LocalExile follows its repository rules (temporary tests are removed before committing); Waypoint
  keeps its tests.
