# 14 Production job

**Purpose.** Carry out one Ready `PlanStep` in one facility, safely and verified; also power and refuelling. **Project:** Automation, folder `Jobs`.
**Depends on:** 04, 07, 09 (`PlanStep`), 12; tests use 06. **Scopes:** `industry`; `ship` for power and refuel.

## Public interface
```csharp
public enum JobOutcome { Done, Partial, Refused, Blocked, Interrupted, Unknown }
public sealed record JobReport(JobOutcome Outcome, string Code, string Message, IReadOnlyDictionary<int,double> Produced, IReadOnlyDictionary<int,double> OutputYields /* output type -> share of nominal */);
public interface IProductionJob : IInterruptible { Task<JobReport> RunAsync(PlanStep step, CancellationToken ct); Task<JobReport> CollectAsync(long facilityId, CancellationToken ct); }
public interface INeedHandler { bool CanHandle(BuildNeed need); bool IsFlyingJob(BuildNeed need); Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct); }   // also implemented by 18-21
public interface IShipServices : INeedHandler { Task<JobReport> EnsurePowerAsync(IReadOnlyList<long> facilityIds, CancellationToken ct); Task<JobReport> RefuelAsync(double maxKg, CancellationToken ct); }
```
Ship `behaviours/production.yaml`: a `sequence` of the actions `preview`, `check_preview`, `start_job`, `verify_started`, `wait_ready`, `collect`, `verify_collected`.

## RunAsync
All reply shapes below were seen live on 2026-12-17 (18 jobs). Jobs run on while the ship flies, leaps, mines or casts.
A step whose recipe makes a ship section is refused with `section_recipe`: its output cannot be collected (unit 20).
1. **Stacks**: `list_recipes {module_id, recipe_id}` gives per input `stacks` (`item_id`, `type_id`, `quantity`) and `you_have`. **Whether a stack fits depends on its quality, not only its type**: 6,512 kg of looted Silica did not fit an input that names Silica; Feldspar from an Inkstone rock did.
   Use only listed stacks, of the planned material, largest first, until the runs are covered. Empty although the cargo holds that type: Refused/`quality`, with recipe, input and type; the planner then takes another material (09, C8). Too little: Refused/`stock_changed`.
2. **Preview**: `preview_recipe {module_id, recipe_id, item_ids, runs}` with `runs` = `StartableRuns`. On `too_many_runs` use `max_runs` once. `missing_input` lists `missing` (`name`, `per_run`, `per_run_m3`, `you_have`): Refused/`quality` or `stock_changed` as above.
3. **Check**: every input draws (`inputs[].draws[].takes`) the planned material; the total per type <= planned x 1.01 and keeps the reserve. The factor of the **planned output** is its `yield` (0..1).
   Below `MinYieldRatio`, or the output is in `skipped_outputs`: Refused/`low_yield`. The other outputs do not matter: one by-product of each ore gave only 26-33 % while the rest gave 100 %. Report all `yield`s in `OutputYields`.
4. **Start**: `start_job` with exactly the previewed arguments; never `runs: 0`.
   - `busy`: Blocked. `not_started`: nothing was taken; retry once. Any other refusal: Refused with the game's code.
   - Unknown outcome: do not retry. Read `list_industry` up to 5 times, 1 s apart. A job with this recipe in this facility: go on. None: compare cargo; unchanged -> Refused/`not_started`, otherwise Unknown.
5. **Verify**: the reply has `job_id` and `started:true`; `list_industry` shows the job (`state` running, `runs`, `seconds_left`) within 5 s. `list_cargo` may lag a few seconds; do not judge by it before 10 s. Fewer runs than asked (`runs_requested` present) is fine: use the actual number.
6. **Wait**: until `industry_job_ready` for this module, or `list_industry` says `ready`; poll every max(2 s, remaining/4), at most 30 s. A `paused` job: try `EnsurePowerAsync` once, else Blocked/`paused`. Give up at 3 x the expected time + 60 s: Unknown.
7. **Collect** (`CollectAsync`, also used for jobs found at start-up): `collect_output {module_id}` returns `items` (`item_id`, `type_id`, `quantity`). `not_finished`: wait `seconds_left` + 0.5 s and try again; this is normal.
   `DestinationFull`: Blocked/`cargo_full` with needed and free room; the job stays in the facility; the orchestrator asks to make room. This unit never jettisons. `nothing_made`: treat as done with 0.
8. **Verify**: cargo grew by the returned amounts (tolerance 1 %) within 10 s. `ended_early` or fewer runs: Partial.

`InterruptAsync` stops waiting and returns Interrupted; the game job continues and is found again at the next start.

## EnsurePowerAsync
Skip what is already right; after each act re-read `list_modules` (up to 10 s).
1. Power off: `set_ship_power {on:true}` (answers `pending:true`). On the Wilderness ship this alone brought every module online in 4 s and loaded the lens, so wait up to 10 s before going on.
2. What is still offline: the Fuel Bay, then the module of group `Power Generator`, then the named facilities, with `set_module_online`. 3. An Anchor (types 99419, 99000) that is online is switched **off** (19).
Not online afterwards: Blocked with the module's `offline_reason`. If power output is too small, say so. Switch modules off only for a blueprint reason; this unit has none.
Declined or no `ship` scope: Blocked/`need_power`, message "Switch on main power, the generator and <facility> in the ship management view."

## Needs handled here (tier 1)
`BringOnline`: `EnsurePowerAsync` for the module. `LoadCharge`: `list_charges {module_id}`; if nothing is loaded (`list_modules` shows `charge` too), `load_charge {module_id, type_id}` with the named charge, or for `any` the available type with the lowest id; confirm within 10 s. Nothing available: Blocked/`no_charge`. Intent kind Build with the need's id.

## Measured chain for fuel
12 Bitumen refine to 5,976 kg Organics and 1,152 kg Water; 1 Oxidiser run takes 1,125 kg Water and makes 100; each Field Fuel run takes 100 kg Organics and 9 Oxidiser and makes 188.58 kg D-Fuel in 14 s, at most 5 runs per job. So 12 Bitumen give up to 11 runs = 2,074 kg. Live: 5 runs, 942.9 kg, in about 3 minutes.

## RefuelAsync
When the tank is below `RefuelBelowKg` and cargo has a stack with `is_fuel` of the goal's type: `refuel {type_id, amount}`, amount = whole kg of min(maxKg, room, cargo).
Intent kind Safety. Verify with `get_vitals`. `amount` null and `pending:true` are normal: wait up to 30 s for the tank to rise. The call itself took over 15 s once, so use a 40 s timeout and treat a timeout as unknown: read the tank, do not repeat. `other_fuel`: Blocked, tell the user which fuel is in the tank, do not try again this session. `tank_full`: Done.

## Acceptance criteria
1. Happy path on the fake: 4 Floe give 540 Organics and 1500 Water, outcome Done, factor 1; calls in the order above.
2. Yield 0.3 on the planned output: no `start_job`, `low_yield`. Yield 0.3 on a by-product only: the job runs and `OutputYields` contains it.
3. A preview that draws another material is refused.
4. `start_job` times out but took effect: exactly one `start_job` was sent, and the job completes.
5. `start_job` times out without effect: Refused/`not_started`, one call.
6. Full hold: Blocked/`cargo_full`, job still `ready`, no `jettison_industry_items`; after room is made `CollectAsync` succeeds.
7. Missed `industry_job_ready` event: polling still finishes the job.
8. Job ended early with 2 of 4 runs: Partial, and returned inputs are not counted as produced.
9. With power off and `PowerShip` approved: `set_ship_power`; nothing more if all modules follow by themselves, else generator, then facility. Without approval and the answer no: Blocked/`need_power`.
10. `other_fuel` gives Blocked, and no second `refuel` call.
11. `LoadCharge` with `any` and one Chipped Lens in cargo sends one `load_charge`; with a charge loaded it sends nothing.
12. Silica in cargo, but `stacks` empty for the input: Refused/`quality`, no `start_job`.
13. `collect_output` answering `not_finished` with 2 s left is repeated once after 2.5 s.

## Out of scope
Choosing steps (09, 15), building sections, moving stacks between containers, `stop_job` (reserved for later).
