# 08 Configuration

**Purpose.** Load and validate the user's YAML, including the tier files of spec 17, into `AutomationConfig`, with errors a non-programmer can act on.
**Project:** Automation, folder `Config`. **Depends on:** 02.
**M1 change C6**: the lines marked C6 below, in `ConfigLoader.cs`, `TierLoader.cs`, `config/automation.yaml` and the tier files ([tiers-cycle8.md](../tiers-cycle8.md)). `ConfigTests` asserts the old values (take-over 10, fuel 200/1000) and must follow.

## Public interface
```csharp
public static class ConfigLoader { public static ConfigResult Load(string path); public static ConfigResult Parse(string yaml, string sourceName); }
public sealed record ConfigResult(AutomationConfig? Config, IReadOnlyList<ConfigIssue> Issues);      // Config is null if there is any error
public sealed record ConfigIssue(bool IsError, string Path, int Line, string Message);               // Path like "goals[0].target"
public static class ConfigResolver { public static IReadOnlyList<ConfigIssue> Check(AutomationConfig config, WorldSnapshot world); }
```

## File `config/automation.yaml` (ship this file with exactly these values)
```yaml
version: 1
program: hbrak-frontier
ghost_exe: 'C:\CCP\EVE Frontier\stillness\bin64\ghostprotocol.exe'

# Upkeep: what to keep in stock in every tier from from_tier on (no from_tier = always).
# What each tier adds is in config/tiers/*.yaml. Production starts below minimum and continues to target.
# Listing an item here is approval to consume materials for it, down to the reserves below.
upkeep:
  - id: fuel
    item: D-Fuel               # exact in-game name, or a type id
    measure: tank_and_cargo    # or: cargo
    minimum: 1000              # C6: was 200; a cast costs 60 kg, parking about 30 kg per hour
    target: 2500               # C6: was 1000; the Wilderness tank alone holds 1998
    priority: 1                # 1 = most important
  - id: lenses
    item: M-Lens
    minimum: 1
    target: 2
    priority: 5
    from_tier: ore-and-fuel

reserves: []                   # e.g.  - { item: Oxidiser, keep: 20 }

mining:
  mode: approved               # places listed below, or a yes to the question "Mine <ore> at <rock>?" (that session only)
  # mode: rules                # C6: the app chooses rocks itself, within the rules
  # rules: { max_distance_m: 500000, max_trip_fuel_kg: 150, no_threats: true }
  max_beam_seconds: 120
  cargo_margin_m3: 1.0
  min_lens_health: 0.1
  places: []
  # - id: home-rocks
  #   solar_system_id: 30000001
  #   site_id: 901266817               # target_id from `places`; needed to travel there
  #   position: [0, 0, 0]              # or site_id; where the ship was when you approved it
  #   radius_m: 50000
  #   ores: [Floe, Bitumen]
  #   max_units_per_trip: 10

travel:
  allow_cast: false
  min_arrival_chance: 0.95
  fuel_safety_factor: 1.25
  max_local_flight_m: 15000    # C6: was 100000. fly_to makes 78 m/s and ends after 15 minutes
  max_leap_m: 200000           # C6
  hop_above_m: 100000          # C6: beyond this cast, if the ship can
  allow_hop: true              # C6: casts to open space in this system; allow_cast is for sites
  home: null                   # { solar_system_id: 30000001, site_id: "..." }
  retreat_position: null       # C6: no longer used, still accepted

safety:
  fuel_reserve_kg: 100
  fuel_reserve_minutes: 60
  refuel_below_kg: 300
  min_hull_fraction: 0.7
  min_capacitor_fraction: 0.35
  max_session_minutes: 240
  auto_retreat: true           # leap away when attacked or targeted; T takes over at any time
  take_over_seconds: 0         # C6: was 10. Wait before the escape; each second under fire costs about 1 % hull and 25 K
  heat_limit_k: 470            # C6: go to shade at this hull temperature ...
  heat_resume_k: 400           # C6: ... and work again below this one
  threat_clearance_m: 50000    # C6: distance kept from places where the ship was attacked

approvals:
# Routine work runs without asking. Trade, jettison, detach, merge and money always ask, whatever is set here.
  signed_ship_operations: true    # refuel and module switches (the client may sign these on chain)
  power_ship: true                # main power on and off
  respawn_wilderness: true        # C6: after a death wake up in the Wilderness by itself
# A blueprint entry in a tier file is approval to consume materials for it, install it and link it.

production:
  min_yield_ratio: 0.5            # refuse a job that would give less than half the normal output
```

## Validation
Errors:
1. Not YAML, not a mapping, `version` not 1, unknown key anywhere (suggest the closest known key), wrong type, missing required key.
   Required: `version`, and per goal `id`, `item`, `minimum`, `target`, `priority`. Other sections fall back to the values above (`measure` to `cargo`).
2. Goal and place ids: unique, `[a-z0-9-]{1,32}`.
3. `0 <= minimum < target`, all numbers finite; `priority` 1-99; two goals for the same item within `upkeep` or within one tier; unknown `from_tier`.
4. Fractions and chances in 0..1; `min_capacitor_fraction` >= 0.25 (a warp needs a quarter); `fuel_safety_factor` >= 1; durations > 0; reserves >= 0.
5. A place needs `position` or `site_id`, `radius_m` in 1..1,000,000, at least one ore and `max_units_per_trip` > 0.
6. `allow_cast: true` without `home`.
7. `measure: tank_and_cargo` is only allowed for one item.
8. C6: `mining.mode: rules` is accepted and needs all three `rules` values; `no_threats: false` is refused. `take_over_seconds` is 0-120; `heat_resume_k` < `heat_limit_k` <= 495; `threat_clearance_m` 10,000-200,000; `hop_above_m` <= `max_leap_m`.
   C6, tier files: `errands` with a known `name`, `done_when` with at least one known check; `source_known` needs `any_of`; `stock`, `source_known` and `quiet_site` not in `keep`.
9. Tier files: the format and errors of spec 17; no tier file at all is an error; tier ids are unique; `limits.places` names known place ids; a blueprint `count` is 1-100. Goal ids starting with `build-` are reserved.

Warnings: `fuel_reserve_kg` >= `refuel_below_kg`; no upkeep goals.

`ConfigResolver.Check` (needs a snapshot): an **upkeep** item without `from_tier` that matches no `TypeNames` entry is an error with up to 3 close names; an **ore** of a place that matches none is a **warning** with the same hint (a pasted place may name a rock not seen in a recipe yet, and must not block every command); items of tiers and of upkeep with `from_tier` follow "Names that are not known yet" in spec 17; a name that matches several ids is an error asking for the id; (Whether a target fits in the hold is checked by the planner.)
Matching is exact, then case-insensitive. An all-digit item is a type id.
A place outside the current solar system is a warning ("out of scope in v1").

The file is read once at start. Changes need a restart; say so in a comment at the top of the shipped file.
No secrets belong in this file. `config/automation.local.yaml`, if present, is used instead of `automation.yaml`.

## Acceptance criteria
1. The file above loads with no issues and gives the values shown, including 64-bit site ids (quoted or not).
2. `targt: 1000` gives an error at the right line that suggests `target`.
3. `minimum: 1000, target: 200` gives one error naming both values.
4. Three independent mistakes are reported together.
5. A minimal file with `version` and one upkeep goal, plus one tier file, loads with the defaults.
   The shipped tier files load with no errors.
6. Against the samples, `D-Fuel` resolves; `D-Feul` gives an error that suggests `D-Fuel`.
7. Parsing under the `nl-NL` culture reads `0.95` as 0.95.
8. C6: an old file without the new keys loads with the defaults above; `heat_limit_k: 600` and an errand `name: dance` are errors with line numbers.

## Out of scope
Writing the file, hot reload, behaviour trees (12).
