# 17 Tiers and blueprints

**Purpose.** Take a ship from fresh starter to finished base: pick the current tier from the live state, compare it with the wanted state, and turn the difference into goals and steps.
Built in **M1** (read-only). Rules marked C5 are the **M1 change C5**: files `Domain/Progression/*`; the loader part is C6: `Automation/Config/TierLoader.cs`, `config/tiers/*`. The tier contents are in [tiers-cycle8.md](../tiers-cycle8.md). **Projects:** Domain `Progression` (pure), Automation `Config` (tier files). **Depends on:** 02; loader also 08; the host uses 09 and 10.

## Model
- A **tier** is one flow in one file: entry condition, stock targets, blueprint, limits, and a **milestone** that hands over to the next tier. Only the current tier creates new work.
- **Upkeep** goals (`upkeep` in `automation.yaml`, spec 08) are separate. They are active from their `from_tier` on, in every later tier.
- There is **one planner** (09). A missing item in a blueprint becomes an ordinary cargo goal for it. The difference itself is plain comparison, not search.
- Recipes are always read live from the fitted facilities. A new facility brings its recipes at the next snapshot; no file lists recipes.

- There can be several **assemblies**: the `ship`, and later a separate anchored `base` (21). Each has its own blueprint. All game reads describe the one the pilot is aboard (`AssemblyRole`). **M1 evaluates only `ship`**;
  needs of another role are listed with the blocker "handled after milestone M7" and create no goals.

## Tier file `config/tiers/<nn>-<id>.yaml` (order = file name order)
```yaml
version: 1
id: bigger-ship
title: More room and an Assembler
enter:                                   # if not met: ask the user, see `help`
  - { check: can_mine }
stock:                                   # same fields as upkeep goals
  - { id: plates, item: Structural Plate, measure: cargo, minimum: 100, target: 400, priority: 10 }
blueprints:                              # one per assembly; list order = order of work
  ship:
    modules:
      - { item: Cargo Hold, count: 1 }   # count = wanted total on that assembly
      - { item: Assembler, count: 1, online: true, link_to: [], charge: null }
    sections: []                         # - { item: <section type name>, count: 1 }
errands:                                 # C5/C6: one-off trips, done in this order; see below
  - { name: dock_supply, optional: true, done_when: [ { check: module_fitted, item: Displacement Shield } ] }
limits: { recipes: all, ores: all, places: all }      # or lists of names / place ids
milestone:                               # all true -> next tier
  - { check: facility, item: Assembler }
keep:                                    # capabilities; one lost -> back to this tier
  - { check: module_fitted, item: Assembler }
help: Make room in the hold or add a storage nearby, then continue.
```
`item` may be a name or `{ name: ..., type_id: ... }`. The last tier has no milestone.

## Checks
Module and section checks take an optional `role` (default `ship`; C5: `any` = the ship or any known assembly, so a machine that moved to the base is not a loss). For a role the pilot is not aboard they use what was last seen; never seen gives False.

| Check | Arguments | True when |
|---|---|---|
| `powered` | | `ShipPowered` |
| `module_fitted` | `item` or `group`, `count` (1) | so many are on the ship |
| `module_online` | same | so many are online |
| `facility` | `item` | it is among `Facilities` and online |
| `can_mine` | | a module of group `Extractor` is online and has a charge |
| `can_fly` | | `MaxSpeed > 0`; Unknown while power is off |
| `can_leap` C5 | | `CanLeap`: a Leap and a Leap Booster online; Unknown while power is off |
| `can_cast` | | `CanCast` (C4: means castable by quote, not only fitted) |
| `left_start` | | `InStartCloud` is false |
| `cargo_capacity` | `at_least` (m3) | sum of container capacities |
| `source_known` C5 | `any_of` (ore names) | a place in this system has evidence `mined` or `seen` for one of them, not depleted, not blocked by a threat |
| `quiet_site` C5 | | a place in this system was recorded quiet within 48 h and no threat or player ship was recorded there since |
| `sections` | `at_least`, `item` optional | |
| `assembly` | `role`, `complete: true` optional | that assembly is known (and its blueprint was met when last seen) |
| `stock` | `item`, `at_least`, `measure` | **not allowed in `keep`**, nor are `source_known` and `quiet_site` |

Missing data gives Unknown. Unknown never advances a tier and never counts as lost.

## Public interface
```csharp
public sealed record TierInput(WorldSnapshot World, AutomationConfig Config, string? CurrentTierId, string? ReturnTo /* both memory only, null at start */, IReadOnlyDictionary<string, DateTimeOffset> LossSince)
{ public IReadOnlyList<PlaceRecord> Places { get; init; } = []; public IReadOnlyList<(int System, Vec3 At)> QuietSites { get; init; } = []; public IReadOnlySet<string> ErrandsDone { get; init; } = new HashSet<string>();   // C5; an entry is the need id "errand-<tier>-<name>"
    public IReadOnlyList<QuietSite> QuietRecords { get; init; } = []; // C9: quiet sites with their time (QuietSite of Domain/Locating); when given, "quiet within 48 h, nothing seen near it since" is checked
    public IReadOnlyDictionary<string, int> ErrandFailures { get; init; } = new Dictionary<string, int>(); }   // C9: errand need id -> failed tries; 3 closes an optional errand, asks the user for a required one with the tier help
public sealed record TierResult(string TierId, string? ReturnTo, string? PreviousTierId, string Reason, IReadOnlyList<ConditionResult> Enter, IReadOnlyList<ConditionResult> Milestone,
    IReadOnlyList<GoalConfig> Goals, TierLimits Limits, IReadOnlyList<BuildNeed> Needs, IReadOnlyList<UserRequest> Requests, IReadOnlyDictionary<string, DateTimeOffset> LossSince);
public static class TierEngine { public static TierResult Evaluate(TierInput input); }
public enum NextStepKind { AppAction, RunJob, Wait, Obtain, AskUser, Done }
public sealed record NextStep(NextStepKind Kind, string Text);
public static class NextStepPicker { public static NextStep Pick(TierResult tier, Plan plan, IReadOnlyList<SourceOption> sources); }   // never null
```

## Choosing the tier
1. **Start** (no current tier): only live state counts. Exceptions (C5): places and quiet sites seen earlier, and the owned assemblies (22); both are records of what was seen, never of which tier was reached. Take the unbroken run of tiers from the first whose `keep` is all True. None: the first tier. Otherwise the last tier of that run; if its milestone is also True, the one after it.
   So the app can start at any point. After a restart it may repeat a tier whose stock has dropped, but only if no later tier's `keep` holds.
2. **Advance**: all milestone checks True and (C5) no errand of the tier still open -> next tier, one per evaluation. After that the old tier's milestone is not looked at again, so a falling stock never moves back.
3. **Fall back**: an earlier tier has a `keep` check that is False in two evaluations at least 10 s apart -> that tier (the earliest such). Example: ship lost, laser gone, power off after a new login. Not evaluated while the app itself has the power off (15, Rest).
   Remember the tier it came from as `ReturnTo`. When the `keep` checks of all tiers before `ReturnTo` are True again, go straight back to it, without redoing any milestone. A changed ship id clears `ReturnTo`.
4. `enter` not met: stay in the tier, create no needs or stock goals from it, and ask the user with `help`. Upkeep goes on.

## Goals
Tier stock goals plus upkeep goals with `from_tier` at or before the current tier. The same item in both: the larger minimum, the larger target, the smaller priority number, the upkeep id.
Per blueprint module type: fitted `f`, in cargo `c`, wanted `n`.
- `f + c < n`: `ObtainItem`, plus a goal `build-<item-slug>` with cargo minimum = target = `n - f`, priority 50 + its place in the list (at most 99), so earlier entries come first.
- `f < n` and `c > 0`: `InstallModule`.
- Fitted, `online: true`, but offline: `BringOnline`; `OfflineReason` goes in the explanation. If the reason mentions a link: `LinkModule` instead.
- While main power is off, every `BringOnline` need has the blocker "main power is off", and the need for the generator comes first.
- `charge` set and nothing loaded: `LoadCharge` (with `any`: whatever `list_charges` offers).
- Sections below count: `AddSection`. A role with a blueprint but no known assembly: `FoundAssembly`.
- A blueprint with no entry for the role aboard creates no needs.
- C5: each errand whose `done_when` is not all True and that is not in `ErrandsDone` gives one need of kind `Errand`, id `errand-<tier>-<name>`, after the modules that are already in cargo and before new mining for the tier. Only the first one is unblocked.
  `optional: true`: done for this session after one success or 3 failures. Not optional: after 3 failures the user is asked with the tier's `help`. Known names: `dock_supply`, `loot_container`, `cut_debris` (`pieces`), `slingshot`, `scout`, `return_to_base`; another name is a configuration error.
  C5: a blueprint item that no visible recipe makes, in a tier with an errand that may bring it (`dock_supply`, `loot_container`), is a need for that errand, not "Blocked: unknown name"; once the errand is done without it, it is listed as information only.
  An errand that cannot apply (no Supply Dock or Slingshot in `list_markers` and none nearby) counts as done.
More than wanted is fine; nothing is ever removed.

## Names that are not known yet
Items are named by exact type name, with an optional `type_id`. A name is known if it is in `TypeNames` (visible recipes, cargo, modules, `data/type-names.json` from earlier runs).
- Unknown in a **later** tier: information only ("not visible yet").
- Unknown in the **current** tier: the need is Blocked with "no fitted facility shows <name>; check the spelling or fit the facility that makes it", and the user is asked.
- With `type_id`, only the id counts in every comparison; another type with the same name never satisfies it. The host checks the name with `show_info {type_id}` at start. A different title is a configuration error.
- When a name first becomes visible, log it; two ids with one name is an error asking for `type_id`.

## Default tiers
Contents, quantities and YAML: [tiers-cycle8.md](../tiers-cycle8.md) (C6). Eleven tiers: `power-up`, `get-moving`, `leap`, `leave-start`, `ore-and-fuel`, `more-room`, `casting`, `scout`, `assembler`, `base`, `maintain`.
Both starts use the same files: a check that already holds passes the tier at once. The app never asks which start it was.

## Picking the next step (first that applies)
App can do a need now -> Ready plan step -> job running (Wait) -> acquisition with an unblocked source (Obtain) -> a request or the first blocked need, worded as one concrete action for the user (AskUser) -> all conditions met (Done). Text always names the tier.
In M1 every AppAction is worded as what the app *would* do.

## Acceptance criteria
1. From the samples: tier `power-up`; milestone results `powered` False and both `facility` False; needs include BringOnline for generator, laser and both facilities, and LoadCharge for the laser; the next step is about main power.
2. Same world, power on, both facilities online, lens loaded, `MaxSpeed` 0: tier `get-moving`, next step AskUser with the tier's help. `MaxSpeed` 100: tier `leap` on the next evaluation.
3. `ore-and-fuel` done, then D-Fuel drops to 0: the next tier stays; the upkeep goal for fuel is active.
4. In `casting` the power goes off: one evaluation keeps it; a second after 10 s gives `power-up`; power back on leads straight back.
5. A new starter ship in `base` leads to the earliest tier whose `keep` fails.
6. Starting with everything of tiers 1-5 fitted, can fly and outside the start cloud, gives tier 5 or later, with no file on disk. C5: the Wilderness ship with power on starts in `leap`, because `can_fly` holds and no Leap Booster is fitted.
7. Blueprint wants 2 Thruster, 1 fitted, 1 in cargo: one InstallModule, no goal. None in cargo: ObtainItem 1 and a goal with minimum = target = 1.
8. Unknown item name: Blocked in the current tier with the text above, information only in a later one.
9. `stock` in `keep`, an unknown check, a tier without `keep`, or a milestone on the last tier: configuration error with file and line.
10. A tier with blueprints `ship` and `base`, pilot aboard the ship: needs for `base` are listed as blocked and no goal comes from them.
11. `NextStepPicker` gives a step for every combination of the cases above.
12. C5: two open errands give two needs, the second blocked by the first. An optional errand in `ErrandsDone` gives none. An unknown errand name is a configuration error.
13. C5: an Assembler that is only on the known base satisfies `module_fitted` with `role: any`, and not with the default role.
14. C5: `source_known` is False when the only place is blocked by a threat; losing it later never moves back a tier.

## Out of scope
Carrying out needs (18-21), evaluating assemblies other than the ship, reading objectives as conditions.

## Game objectives in the tiers (2026-12-19)
`ObjectiveGuide.Evaluate` wraps `TierEngine.Evaluate`. The open objectives (`list_objectives`, read every minute) add to the tier the ship is in and never hold it back: "Install the X 1/2" is a module of the ship blueprint, "Print/Mine/Refine N X" a stock goal, "Refuel", "Continue" and the casts are acts (`Orchestrator.Objectives.cs`). They show as extra lines of the milestone. A text that is not understood is shown and told to the user once.
