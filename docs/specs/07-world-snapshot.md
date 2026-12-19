# 07 World snapshot

**Purpose.** Read the game into one immutable `WorldSnapshot`. **Project:** Automation, folder `World`. **Depends on:** 02; tests use 06.

## Public interface
```csharp
public interface ISnapshotBuilder { Task<SnapshotResult> BuildAsync(CancellationToken ct); }
public sealed record SnapshotResult(WorldSnapshot? Snapshot, SnapshotFailure? Failure);
public sealed record SnapshotFailure(string Code, string Message, bool IsDrift);
public sealed class SnapshotBuilder : ISnapshotBuilder { public SnapshotBuilder(IGhostClient client, IVolumeBook volumes, TimeProvider time, IRunLog log); }
public interface IVolumeBook { IReadOnlyDictionary<int,double> PerUnit { get; } void Learn(IReadOnlyList<CargoStack> cargo, IReadOnlyList<CargoContainer> containers); }
public sealed class FileVolumeBook : IVolumeBook { public FileVolumeBook(string path); }   // data/volumes.json
```

## Ghost reads, in this order
1. In parallel: `get_ship_state`, `get_vitals`, `list_modules`, `list_abilities`.
2. `list_industry`, then `list_cargo`, then `list_industry` again. If a job's state changed or a job appeared/disappeared, repeat step 2 (at most 3 times, then add warning `unstable_jobs`).
3. `list_recipes {module_id}` for each facility. Cache by facility set and drop after 10 minutes; a newly fitted facility is read at the next snapshot.
4. `list_sections`, reused for 60 s.

**M1 change C4** (files `World/SnapshotBuilder.cs`, `SnapshotMapper.cs`), all optional parts: a refused read gives null and a warning, never a failed snapshot.
5. `get_temperature` -> `Heat`; `radius` of `get_ship_state` -> `RadiusM`.
6. `CanLeap`: null while power is off; else a module `Leap` and a module `Leap Booster` online. `list_modules` `placement` is kept for unit 19.
7. `CanCast`: only when a cast module is online: `get_cast_quote {target_id:0, distance:1500000}`; true when `castable`, or when it is false only because of `settle_left_s`, `fuel_short` or temperature. A Torch inside the ship's own field gives false. Reread when the modules change or after 10 minutes.
8. `you_have` of each input is kept in `YouHave`. For the recipes of the last plan (a set the orchestrator passes in) also `list_recipes {module_id, recipe_id}`: its `stacks` become `Fitting`. Cached until the set of cargo item ids changes.
9. `OtherAssemblies` from the asset book (22), `Threats` from the places store (10).
The shape of a job in `list_industry` is now **verified**: `recipe` is the name, `recipe_id` the number, plus `runs`, `runs_done`, `seconds_left`, `state` (`running`, `ready`), `started_by_you`, `consumed`, `makes`. The built mapper reads it correctly.

## Mapping
Field names are those in `samples/`. Required fields missing or of the wrong type: failure with `IsDrift=true` naming command and JSON path. Extra fields are ignored. `null` becomes `null`, never 0.
- `ShipPowered` = `list_abilities.ship_powered`. Fuel = `fuel`, capacity `fuel_capacity`, offline `fuel_offline`.
- `Docked` = `docked_point_id` is not null. `InStartCloud` = `scrambler` is not null (the Creche cloud holds the ship); `WarpScrambled` = `warp_scrambled`.
- `CanCast`: null while power is off; else true when `list_abilities` has an online module with `slot_mode` `cast`. Do not decide by item names: Lanterns, Emitters and Cast Torches are the same things.
- `Sections`: `section_id`, `type_id`, `type_name`, `root`, number of `free_connectors`, `load_t`, `limit_t`. 
- `AssemblyRole` is `ship` and `OtherAssemblies` is empty until unit 21 exists.
- Positions are `[x,y,z]`.
- Units: text `kg` -> Kg, anything else -> Units.
- `module_id`, `item_id`, `container_id`, `ball_id` via `GhostJson.ReadId` (number or string).
- `charge`: null or an object; `TypeId` from `type_id`, `Health` from `health` if present.
- A recipe offered by several facilities with equal inputs and outputs becomes one `Recipe` with several `FacilityIds`.
- Recipe inputs: `inputs_per_run`; `type_id` null means trait input with `qualifying_types[].type_id`. `per_run_m3` optional.
- `TypeNames`: from recipe inputs, outputs, `qualifying_types[].type_name`, cargo, modules, and sections, plus names remembered in `data/type-names.json` (updated by this unit). Duplicate names for different ids are allowed.
- Job (`list_industry.modules[].job`): null = idle. `state` maps case-insensitively, unknown text -> `Unknown`. `recipe` may be a number, or an object with `recipe_id`; also accept `recipe_id` on the job.
  If the recipe cannot be found, `RecipeId` is null and a warning is added. `runs`, `runs_done`, `seconds_left`, `job_id` are optional. (Shape of a running job is unverified.)

## Volumes
`list_cargo.items[].volume` is meant to be the stack's total. Compare with the containers' `used` (tolerance 1 %):
- sum of `volume` matches: total confirmed. Learn `volume / quantity` per type.
- only sum of `volume x quantity` matches: the value is per unit. Learn it as is and convert `CargoStack.Volume` to a total.
- neither matches: learn nothing, warn `volume_mismatch`. Both match (all quantities 1): learn it.
Learned values are saved and reused in later runs; a new value more than 5 % different replaces the old one with a warning.

## Plausibility
Sensor readings are sometimes wrong. Compared with the previous snapshot of the same ship:
- Fuel changed by more than 20 % of capacity, or hull by more than 30 % of maximum, or cargo became empty: read that command again after 1 s and use the second value, with warning `reread:<command>`.
- `fuel > fuel_capacity x 1.01` or any negative quantity: same.

## Failures
- `no_ship`, `ship_not_loaded`, `no_character`, `NoClient`, `AmbiguousClient`: failure with that code, `IsDrift=false`.
- One failed read is retried once after 1 s. A second failure fails the whole snapshot; never return a partly filled one.
- Success writes a `snapshot` log line with fuel, free volume, job states and warnings only (the raw data is already logged).

## Acceptance criteria
1. From the samples: fuel 499.4584, one container with 10.3 free, 14 modules, 2 facilities offline, ship power off, in the start cloud, `CanCast` null, 1 section with 4 free connectors, 99 recipes (24 + 75), recipe 73 with 4 qualifying types.
2. Recipe 69 keeps `PerRunM3` 0.17047.
3. Removing `fuel` from `get_vitals` gives a drift failure mentioning `get_vitals` and `fuel`; adding an unknown field changes nothing.
4. A job finishing between the two `list_industry` reads causes a second round, and cargo and jobs agree.
5. 100 kg with `volume` 0.2 and container `used` 0.2 teaches 0.002; with `volume` 0.002 and `used` 0.2 it teaches 0.002 and reports a stack volume of 0.2.
6. Fuel 499 -> 12 -> (re-read) 499 gives 499 and a warning; 499 -> 12 -> 12 gives 12.
7. A null `fuel_burn_per_minute` stays null.
8. `list_recipes` without `recipe_id` is called once per facility for two snapshots 1 minute apart.
9. C4: `castable:false` with `why_not` about the own field gives `CanCast` false; with `settle_left_s` 12 it stays true. A refused `get_temperature` gives `Heat` null and a complete snapshot.
10. C4: `stacks` empty gives `Fitting` empty (not null); a recipe outside the plan has `Fitting` null.

## Out of scope
Surroundings and places (10), threats (13).
