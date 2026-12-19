# 09 Planner

**Purpose.** From a snapshot and one list of goals (upkeep, tier stock and blueprint items, put together by spec 17), decide what to make, refine or obtain, and explain why. Pure and deterministic.
**Project:** Domain, folder `Planning`. **Depends on:** 02 (all record types used here).

**M1 change C8** (files `Domain/Planning/*`), from the play session:
1. **Quality.** For a trait input with `Fitting` not null, stock is the sum of the fitting stacks of one type; other stacks of that type count as not there. `Fitting` null: as before, by type, and the step is `Confirmed=false`. A type that is aboard but does not fit is tried after all other qualifying types.
2. **Yield per output.** `PlannerInput.YieldFactors` gets the key `(RecipeId, MaterialTypeId, OutputTypeId)`: the last by-product of each ore came out at 26-33 %, the rest at 100 %. One factor per recipe would spoil the plan for the main output.
3. **Split runs.** When no single material covers all runs of an input, plan the runs it does cover as one step and the rest as another (30 Heating Element runs of 1,053 kg each may use three materials). Runs are never mixed inside one step.
4. `per_run` is 0 for volume inputs (`per_run_m3` is set): never treat this as "needs nothing". The built code already does this right; keep the test.
Criteria: 6,512 kg Silica with `Fitting` empty and 576 kg Feldspar fitting gives a step with Feldspar; a factor 0.33 on Schreibersite leaves Nickel-iron at 6,664 per Bloom; 10,530 kg Carbon and 21,060 kg Platinoids give two Heating Element steps of 10 and 20 runs.

## Public interface
```csharp
public sealed record PlannerInput(WorldSnapshot World, AutomationConfig Config, IReadOnlyList<GoalConfig> Goals, TierLimits Limits, IReadOnlySet<string> ActiveGoals,
    IReadOnlyDictionary<(int RecipeId, int MaterialTypeId, int OutputTypeId /* C8 */), double> YieldFactors);   // measured/nominal; 0 = do not use; absent = 1
public sealed record PlannerResult(Plan Plan, IReadOnlySet<string> ActiveGoals);
public static class Planner { public static PlannerResult Build(PlannerInput input, PlannerLimits? limits = null); }
public sealed record PlannerLimits(int MaxExpansions = 50_000, int MaxDepth = 12);
```

## 1. Goal state
- The planner does not know tiers or blueprints; it uses `Goals`, not `Config.Upkeep` or `Config.Tiers`. Blueprint goals have `minimum` = `target`; all rules below also hold then.
- A goal item that is in no `TypeNames` entry: Blocked, problem "unknown item <name>: no fitted facility shows it". A known item that no visible recipe makes is raw (section 3).
- `Limits`: recipes not in `Recipes` are ignored; an ore outside `Ores`, or a place outside `Places`, does not count as a source. null = no limit. Limits never apply to upkeep fuel (`TankAndCargo`).
- `Have` = cargo quantity of the type; with `TankAndCargo` add `Vitals.Fuel + FuelOffline` (null fuel: goal Blocked, problem "fuel unknown").
- `InFlight` = nominal output of this type from facility jobs not yet collected (recipe output x job runs; unknown recipe: 0).
- Active when `Have < minimum`, or when it was active and `Have < target`. Otherwise Idle. This is the hysteresis; the returned `ActiveGoals` is fed back next time.
- Storage check: with a known volume per unit, if (target - tank capacity, or target for `Cargo`) x volume exceeds the total `Capacity` of non-dedicated containers, the goal is Blocked: "target does not fit: needs X m3, hold is Y m3".
  If it only exceeds the room left after other cargo, keep planning and add a problem. Unknown volume: add a problem "storage need unknown".
- Deficit = target - Have - InFlight. Active with deficit <= 0 is Completing: no steps.

## 2. Stock ledger
Start with cargo plus in-flight outputs; tank fuel is never an ingredient. When consuming a type, keep back the larger of: its reserve; and, if another goal has this type,
that goal's `minimum` (its `target` when that goal is active with higher priority). Process active goals by priority, then id, sharing one ledger, so by-products of one goal serve the next.

## 3. Search, per goal
Best-first search. A state holds open needs (a list; new needs go in front), the ledger, chosen recipe runs, raw amounts, and a cost. Start with one need: the goal's type and deficit.
Skip the ledger for the goal's own type at this first need.
Repeat: take the cheapest state. No open needs: done. Otherwise take its first need:
- **Type need** (type, quantity): use the ledger first. If something is left: for each recipe that outputs the type, make a new state with `runs = ceil(left / (perRun x f) - 1e-9)`, `f` = yield factor (see below);
  add all outputs, times `f`, to the ledger, take `left` from it, and put one need per input in front, in input order. If no recipe makes the type, it is **raw**: add `left` (rounded up for `Units`) to the raw amounts.
- **Trait need** (qualifying types, quantity): one new state per qualifying type, as a type need. **One material must cover the whole input; never add different materials together.**
- An input with `PerRunM3`: quantity in kg = `PerRunM3 x runs / VolumePerUnit[type]`. Volume unknown: that material is not usable; note it in `Problems`.
- Too big: if the inputs of one single run, all with known volume, need more than the total container capacity, the recipe is not usable here; problem "one run of <recipe> needs X m3 at once, the hold is Y m3".
  If that leaves no way, the goal is Blocked with this problem, not treated as raw.
- Cycles: each need carries the types it is being made for. Never choose a recipe or material whose type is in that set. Deeper than `MaxDepth`: drop the state.

Cost, compared left to right: (1) raw amount with no approved source, (2) raw amount with one, (3) **waste**, (4) total job seconds, (5) number of recipe uses,
(6) the ids chosen so far (a recipe id when a recipe is chosen, a type id when a material is chosen for a trait input), in the order chosen,
compared element by element, smaller id first, a prefix before a longer list. Waste = kg in the final ledger minus kg in the starting ledger, over all types measured in kg that are not a goal item. Using up leftovers lowers it, so it may be negative.
(1), (2), (4), (5) never shrink, but waste can. Therefore order the queue by (1), (2), (4), (5), (6); after the first finished state go on until the cheapest open state is worse in (1) or (2);
of all finished states take the best by the full order. Reaching `MaxExpansions` with a finished state: use the best so far and add a problem. A raw type has a source when an approved place in the current system lists it in `Ores`.
Yield factors: a material with factor 0 is not usable in that recipe (for a fixed input: the recipe is not usable). If a recipe's usable materials have different factors, make one state per
distinct value `f`, in which every trait input may only use materials with a factor of at least `f`. Without entries there is one state with `f` = 1.
If nothing finishes: goal Blocked, with a problem saying which.

## 4. Steps
- Merge uses of the same recipe with the same materials. Order steps so that a step comes after the steps that feed it; then by goal priority.
- Walk the steps in order and hand out **cargo that is there now** (respecting section 2). `StartableRuns` = the whole runs covered, at most `MaxRuns`.
- Cargo room: inputs leave when the job starts, outputs need room when collected. Let `in` and `out` be m3 per run and `free` the sum of `Free` (not below 0) of non-dedicated containers.
  If `out > in`, limit to `floor(free / (out - in))`. If a volume is unknown: at most 1 run, and say so in the explanation.
- Facility: an online idle one from `FacilityIds`, lowest id. Give each facility to one step only.
- State, first match: no material -> WaitingForInput; no room -> CargoFull; none online -> FacilityOffline; none idle -> FacilityBusy; else Ready.
- `Confirmed` is always false here; the production job confirms with `preview_recipe`.
- Raw amounts become `Acquisition`s. `Plan.WasteKg` is the sum over goals.
- `Surplus`: cargo that is no goal item or fuel, and is above what the plan's steps use and the reserves keep. Never surplus: modules, charges or sections the blueprint names, and any charge a fitted module can use. When that cannot be determined, it is not surplus.

## 5. Explanation
Plain sentences with names and numbers, invariant format, at most 2 decimals. A goal line says why it is active and the deficit. A step line says what it is for, the material chosen, and what is missing.
Example: `Refine 4 x Floe: gives Organics 540 kg (need 500) and Water 1500 kg (need 1125).`

## Acceptance criteria
Use recipes from `samples/`, empty cargo, facilities online, no limits, one goal: D-Fuel 200/1000 `TankAndCargo`, fuel in tank **150** (deficit 850) unless stated. Every case also needs Field Fuel (300) x5 and, unless stated, Oxidiser (73) x1.

| # | Approved ores / cargo | Expected refining and acquisitions |
|---|---|---|
| 1 | none approved | Hoarfrost x2, Evaporite x1 (no known source), waste 1630 kg. Bitumen x2 + Ochre x1 costs the same ore but wastes more |
| 2 | Bitumen, Lampblack, Floe | Floe x4 only (Organics 540, Water 1500), waste 1763 kg |
| 3 | Bitumen only | Bitumen x12 (Water 96 each; Carbon Dioxide does not count towards the same input) |
| 4 | Bitumen, Evaporite | Bitumen x2, Evaporite x1, waste 1986 kg |
| 5 | as 2, 3 Floe in cargo | refine Floe x4, acquire 1 Floe; StartableRuns 3 if room allows |
| 6 | Bitumen, Floe; 98 Oxidiser in cargo, reserve 50 | Bitumen x2 and no Oxidiser step; at least 50 Oxidiser stays; waste 1268 kg |
| 7 | Lampblack only | Lampblack x3, plus Evaporite x1 without source; waste 5447 kg |
| 7b | Bitumen, Evaporite, Hoarfrost, Ochre | Hoarfrost x2, Evaporite x1, waste 1630 kg |
| 7c | none approved; 600 kg Organics and 45 Oxidiser in cargo | Field Fuel x5 only, nothing to obtain, waste -500 kg, `Surplus` Organics 100 kg |

8. Fuel 499.4584, not active: Idle, no steps. Same but previously active: Field Fuel x3, Oxidiser x1, Hoarfrost x1, Evaporite x1. Fuel 1000: Idle and removed from `ActiveGoals`.
9. Case 2 with a Field Fuel job of 5 runs in flight: Completing, no steps.
10. Step order in case 2: Floe, Oxidiser, Field Fuel, all WaitingForInput. With 4 Floe in cargo and room: only the Floe step is Ready.
11. A recipe pair A->B, B->A with no other source ends as a raw need, not an endless loop.
12. Volumes: out 0.9, in 0.5, free 1.0 gives at most 2 runs; unknown volume gives 1 run with a note; free 0 with out > in gives CargoFull.
13. A yield factor 0 for (23, Floe) in case 2 gives Bitumen x12. A factor 0.5 for (300, Organics) in case 2 gives Field Fuel x10, Bitumen x3, Floe x3, Oxidiser x1 (StartableRuns of Field Fuel is never above its `MaxRuns` 5).
14. Target 1000, tank capacity 499, D-Fuel at 0.03 m3/kg, hold 12.3 m3: Blocked (needs 15.03 m3); at 0.001: not blocked. Two goals: the lower-priority one may not use the other's item below its floor.
15. Same input 100 times, with lists shuffled, gives an equal result. Each case runs in under 200 ms.

16. A goal with minimum = target = 1 for an item not in cargo is Active; with 1 in cargo Idle.
17. Case 2 with the goal measured as `Cargo` 200/850 and limit `Ores` = [Bitumen] gives Bitumen x12; measured as `TankAndCargo` 200/1000 the limit has no effect. An unknown item blocks only its own goal.
18. Goal R10 Chamber x1 (recipe 33: 53,474 kg of one material), all candidate volumes set to 0.0003 m3/kg, hold 12.3 m3: Blocked, needs 16.04 m3.

## Accepted limits
By-products created for a later need are not credited to an earlier one. Fuel burned meanwhile is ignored; re-planning corrects it.

## Out of scope
Choosing places and travel (10), starting jobs (14), tiers and blueprints (17), making sections (20).
