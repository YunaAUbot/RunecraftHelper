# RunecraftHelper

A [GH](https://github.com/Gordin/GameHelper2) plugin that draws live prices from the host-wide
**NinjaPricer** provider, in Exalted Orbs, directly onto the rewards shown in the in-game
**Runeshape Combinations** panel.

While the panel is open, the plugin reads the visible reward rows straight from the game's UI tree
and paints each row's total value at its right edge — so you can compare combination outcomes at a
glance without leaving the panel and without a separate window stealing focus.

## Features

- **In-panel price overlay.** The value is drawn (with a drop shadow) on each visible row; the in-game
  reward name is never duplicated — you read it from the panel in your own client language. Font size
  tracks the row height. No screen OCR — rows are read directly from the UI tree.
- **Rune chains.** A green frame marks the most valuable priced reward. An amber frame
  marks the strongest beneficial rune the gold socket can propagate, even on unpriced rows.
  A rune marked “taken” is already in the chain.
- **Expedition planner.** Adjust rune weights and socket thresholds, then use **Run** or
  the optional hotkey to recalculate. The route accounts for exploding props and logbook
  remnants. Large-map overlays follow both players in local co-op.
- **Value color-coding** (`ColorMode`): *Off* (neutral), *Relative* (green/yellow/red vs. the median
  of the rows on screen) or *Absolute* (fixed Exalted thresholds). Default: Relative.
- **Adjustable X offset** for the price text. Prices start just beyond the right edge of each
  reward, so even long names remain readable. GameHelper accounts for letterboxing.
- Resolves the panel by **UI Flags fingerprint with backtracking**, so it survives child-index
  shuffles between game restarts and patches instead of breaking on a fixed path.
- **Language-independent reward matching.** The panel only shows the reward as *localized* text, so
  matching that text to poe.ninja (English) breaks on non-English clients. Instead the plugin
  translates the localized name → the item's internal identifiers via the game's own `BaseItemTypes`
  data, then prices by those. Works on any client language (EN / RU / KR / …), and the quantity
  prefix/suffix (`"6x …"` vs `"… (6)"`) is parsed for both locale styles. Matching keys, by priority:
  - **metaId** (`BaseItemType.Id`) — for shared-icon tier families (Regal / Greater / Perfect).
  - **dds-art + level** — for shared-icon *leveled* families where one icon covers every level:
    Thaumaturgic Flux (level from `…Level<n>`) and **Uncut Skill / Support / Spirit Gems** (level
    from the metaId's trailing digits, e.g. `SkillGemUncut19` → Level 19). Untradable base/quest
    variants resolve to no price.
  - **dds-art** — for non-leveled distinct-icon families (Jeweller's `…01/02/03`).
  - localized name — English clients / unmapped items.
- **Optional debug window** (`ShowWindow`) listing each visible row's count, resolved metaId, dds-art,
  price and poe.ninja English name — to see at a glance which reward failed to resolve to a price.
- Reuses NinjaPricer's selected source, league, cache, conversion rates, and refresh lifecycle.
- Performs no price HTTP requests and owns no independent price cache.
- Shows per-reward total value in Exalted Orbs (uses the live Divine→Exalted rate).

## Requirements

- A working [GH](https://github.com/Gordin/GameHelper2) checkout (this is a plugin, not a
  standalone app).
- .NET 10 SDK (the project targets `net10.0-windows`, x64).
- The shared GameHelper price contract and an enabled NinjaPricer plugin.

## Build & install

This private adaptation lives outside the GameHelper2 fork. Supply the host checkout explicitly:

   ```
   GAMEHELPER2_HOST_ROOT=/path/to/GameHelper2-LinuxFork \
     dotnet build RunecraftHelper.csproj -c Release -p:EnableWindowsTargeting=true
   ```

In the local PoE2 workspace, edit `Plugins/RunecraftHelper` and use
`Start-GameHelper2.sh --build-plugins` from the workspace root. The starter
builds the managed host and plugins together and copies declared artifacts
into `GameHelper2-LinuxFork/dist/GameHelper2-linux/Plugins/RunecraftHelper`.
That runtime directory contains compiled artifacts and personal state, not
a symlink to the editable sources.

## Settings

| Setting | Default | Notes |
|---|---|---|
| **Color mode** | `Relative` | Price-text tint: `Off` / `Relative` (vs. on-screen median) / `Absolute` (fixed Exalted thresholds). |
| **Price X offset** | `0` | Move prices left or right from the end of each reward row (−400…+400 px). |
| **Show debug list window** | `off` | Per-row table: count · metaId · dds-art · price · poe.ninja name. |
| **Run hotkey** | `off` | Runs the planner while an expedition is active, even with its window collapsed. |

The settings panel shows NinjaPricer's provider/source, league, refresh state, item count, and last
update time. **Refresh now** delegates to NinjaPricer.

## Credits

- Built as a plugin for [GameHelper2](https://github.com/Gordin/GameHelper2).
- Upstream source and exact imported commit: see `UPSTREAM.md`.
- Price data is supplied by the separately installed NinjaPricer provider.

## Disclaimer

This is a read-only overlay tool for personal use. Use at your own risk and in accordance with the game's terms of service.

## Repository layout verification

Production source and the plugin project live at repository root; tests and any
auxiliary tools belong under `test/`. See [ROOT_LAYOUT.md](ROOT_LAYOUT.md) for the
verified Git importer contract, test commands, and builds against an already-built
GameHelper2 host without modifying it.
