# 15 Orchestrator

> **Changed by [23](23-free-mining-and-scouting.md):** no approval per rock, look first, growing search.

**Purpose.** The main loop of `run`: snapshot, tier, plan, start work, learn, repeat. **Project:** Automation, folder `Orchestration`.
**Depends on:** 07, 09, 10 part A, 13, 14, 17. The pilot (10 part B), mining (16), recovery (22) and the building units (18-21) are optional parts, absent in M2.

## Public interface
```csharp
public sealed class Orchestrator
{
    public Orchestrator(ISnapshotBuilder snapshots, IProductionJob production, IShipServices ship, ISafetySupervisor safety, IMiningJob? mining, IPilot? pilot, IRecovery? recovery, IReadOnlyList<INeedHandler> needHandlers,
        ISurroundingsScanner scanner, IPlacesStore places, IAssetBook assets, ISessionState state, AutomationConfig config, IUserFeed feed, TimeProvider time, IRunLog log);
    public Task<RunEnd> RunAsync(CancellationToken ct);
}
// INeedHandler is defined in 14; 14 and 18-21 implement it
public sealed record RunEnd(string Reason, bool Ok);
public interface IUserFeed { void Info(string text); void Alert(string key, string text); void Status(string line); }
public interface ISessionState { IReadOnlySet<string> ActiveGoals { get; set; } IReadOnlyDictionary<(int,int,int),double> YieldFactors { get; } void SetYield(int recipeId, int materialTypeId, int outputTypeId, double factor); void Save(); }   // data/state.json
```
`IMiningJob` is defined in 16, `IPilot` in 10, `IRecovery` and `IAssetBook` in 22; if they are not built yet, add the interfaces exactly as given there.

## Loop
One pass runs at start, after a job ends, when safety changes, and every 30 s. Passes never overlap.
1. Safety Stopped: end the run. Hold with reason `dead`: run `IRecovery.RecoverAsync` (22), then a new pass. Other Hold: still do 2-5, skip 6. Cooling: skip 6.
2. Snapshot. On failure: wait 5, 10, 20, 30 s (then every 30 s) and tell the user once. Drift ends the run: "the game's data changed; update the app".
3. For every facility with a `Ready` job that no job of ours is handling: `CollectAsync`, whoever started it. Never touch `Running` or `Paused` jobs the app did not start.
4. Refuel if the tank is below `RefuelBelowKg` and fuel is in cargo.
5. `TierEngine.Evaluate`, then the planner with its goals and limits. Tell the user about every tier change and why. Save `ActiveGoals`; the tier itself is kept in memory only.
   Hand each need that a handler accepts to it, one at a time; flying ones count as the flying job. Errands (17) are needs of kind `Errand`; handlers: `DockSupply`, `LootContainer`, `CutDebris` (18), `Slingshot`, `Scout`, `ReturnToBase` (this unit, `ErrandRunner`, through `IPilot`). Fitting (19) runs only while no flying job runs. Start every step that is `Ready` in a free facility, one task each. If the only obstacle is `FacilityOffline`, run `EnsurePowerAsync` for the facilities needed by the plan, then do a new pass.
   Do not start a job that cannot finish before an announced server shutdown.
6. **One flying job at a time.** If none runs, and an acquisition of an active goal has a source without blockers (10): take the highest-priority acquisition and its first source.
   Any tier of distance: one mining job; it flies to the rock itself through `IPilot`. Amount = min(acquisition, the place's `MaxUnitsPerTrip`, what fits). No approval for the place yet: ask "Mine <ore> at <rock>, <distance>?" once per rock and session.
   **Production goes on while the ship flies**: start every Ready step before the flying job, and do not wait for jobs before leaving.
   Do not mine while free cargo is below `CargoMarginM3`.
   **Hold full** (`CargoFull`, `DestinationFull`): first run any Ready step that uses leftovers. If none helps, ask what to throw away: show `Plan.Surplus`, largest volume first, and the room needed. After a yes: `jettison {item_ids}` with exactly those stacks
   (from M3, scope `cargo`; before that the user does it by hand). Never offer goal items, fuel, reserves, blueprint items, or a type that any recipe needed by the current or the next two tiers can use (the 80 plates and the Silicon carbide of the starting cargo looked like surplus and were the Booster's material).
7. Nothing running and nothing startable while the tier is not finished: ask the user for the one action from `NextStepPicker` (power, room, approve a place, lens, scope, the tier's help).
   **Requests**: shown in the console and with `notify_player`, repeated after 10 minutes, at most one open at a time. The user just does it; every pass checks the live state, and the request closes by itself when the step is no longer needed.
   `ask_player` is only for yes/no questions. A pass that neither starts, waits for, nor asks for something is a bug: log it as an error and show the tier's help.
8. **Idle means switched off**: see "Rest" below.
9. Last tier and all goals idle: report it and keep watching; stock falls again when used.

## Rest (user rule, 2026-12-17: an idle ship must not burn fuel)
Live proof: switching main power off takes the burn from 0.58 kg/min to exactly 0; finished jobs keep waiting as `ready`.
1. **When**: for 60 s no flying or fitting job runs, no industry job is `running` or `paused` (whoever started it), no Ready step or need can start, and safety has no open threat. Waiting for an answer of the user counts as idle.
2. **How**: first collect every `ready` job that fits. Hull above 450 K and not docked: `IPilot.ParkAsync` (shade and shield). Still moving: `stop` and wait, 60 s at most. Then, if speed is 0, `set_ship_power {on:false}` and verify with `get_vitals`: `power_output` 0 and `fuel` unchanged over 20 s.
3. **Stay on instead** (parked with shield, and say why) if the hull is above 450 K after parking, a dangerous NPC ship (23: not a kind known as peaceful) is within 50 km by a live `list_ships`, a threat was open in the last 10 minutes, or `PowerShip` is not approved.
4. **While off**: safety keeps watching, since reads and events work without power. Main power off by our own Rest is not a fault: no tier evaluation, no fall back (17), no `need_power` request, no `fuel_low` alert. Keep the last tier and plan. The dashboard says "Resting, power off, no fuel used".
5. **Wake** (`EnsurePowerAsync`, 14, then a normal pass on a fresh snapshot) when: the user answers, approves or changes the config; cargo or the open request's live check changes; a back-off (10 min, 2 min) ends and work is then possible; hull above 480 K; hull damage, a threat or `IPilot` needed by safety. Safety never waits for the orchestrator: it powers on by itself first.
6. The session end (time over, key `P`) also ends in Rest. Key `S` and Stopped do not: they leave the power as it is and say so.
7. Only power switched off by the app is switched on again without asking. After a restart with power off, tier 1 and the `power_ship` approval decide, as before. Rest at most once per 5 minutes, so it never flaps.

## Learning and back-off
- After a job: `SetYield` per output for a factor below 0.95 (0 for `low_yield` on that output). Entries expire after 24 h.
- Refused/`quality`: read the recipe's `stacks` again and plan anew; the planner now knows what fits (C4, C8). A new stack of the same type from another rock may fit.
- The same step (recipe and material) or place that fails 3 times in a row is skipped for 10 minutes, and the user is told once. Outcome Unknown skips it for 2 minutes and forces a new snapshot.
- Scouting: at most 6 clusters per session, not below 500 kg of fuel, and back to the last quiet place or the base at the end.
- `data/state.json` is written atomically (temporary file, then replace). A corrupt file is renamed to `.bad`; start with empty state.

## End
Session time over, or key `P` ("park and stop"): Rest first (park if hot, power off), at most 5 minutes. On `S`, cancellation or Stopped: start nothing new, interrupt flying jobs, stop waiting for industry jobs, save state, release the lease. Report what still runs in the game. At most 15 s.

## Acceptance criteria (fake ghost, fake clock)
1. Fuel 150, target 1000, 4 Floe in cargo, power on, large hold: the run makes fuel without help until tank + cargo >= 1000, then reports the goal idle. Refining, printing Oxidiser and Field Fuel happen in that order.
2. Fuel 499 with minimum 200: no act is sent in 10 minutes.
3. Restart in the middle of criterion 1 (new orchestrator, same state file and world): the goal stays active and is completed; no job is started twice.
4. Two facilities with Ready steps run at the same time, and go on during a mining trip; never two jobs in one facility; never two flying jobs.
5. Hold: no mining starts, production continues. Stopped: the run ends, the lease is released, state saved.
6. Full hold: one question listing surplus stacks, needed and free room; "no" sends nothing; after room appears the run continues.
7. A step that always fails is tried 3 times, then not for 10 minutes.
8. A foreign `running` job is never stopped or collected before it is ready.
9. No approved place: the request names the ore and the place entry to add, once, and closes when the place exists after a restart.
10. Tier 1 finished by hand (power and lens): the request closes and tier 2 starts without input to the app.
11. A new ship in the middle of tier 5 (after the safety Hold was cleared): work goes on in the tier chosen from live state.
12. In a world where nothing is possible there is always exactly one open request.
13. After a low by-product (0.33) the main output of the same ore is still planned with factor 1.
14. Idle for 60 s at 600 K: one `ParkAsync`, then power off if the hull falls below 450 K, else power stays on. At 290 K: power off without a flight. Key `P`: park if hot, power off, then end. Key `S`: end within 15 s, no flight.
16. Resting: 30 minutes without any act, tier unchanged, no request about power. Then the user approves a place: power on, then mining starts.
17. A running industry job, or an NPC ship at 30 km: power is not switched off. A threat during Rest: safety switches power on before it flies.
15. A scout errand ends after the sixth cluster or when fuel falls to 500 kg, with a message.

## Out of scope
Several characters, schedules, more than one ship.

## Scout errand (part of `ErrandRunner`)
Until its `done_when` holds: take the best cluster of `Surroundings.Signals` (10, rule 10) not visited within 24 h, go there with the 30 km stop and look. Clear: go in to the nearest rock, read `list_nearby {category_ids:[25]}` and record every rock type at its place; for an unknown type run one sample chunk (16, asks or follows the rules for approval).
Then the **quiet check**: ships in `list_ships` with `npc:false` within 50 km, also empty ones, and NPC ships within 50 km. None in 3 reads over 5 minutes, taken from inside: `RecordQuiet(true)`; else false. Reading from outside is not enough: one field showed 8 player ships within 20 km only from inside.


**Review fixes (2026-12-19).** A queued get job keeps the fuel goal while fuel is below the reserve. Rest and `EnsurePower` send intent Safety, so Conserve never blocks them. An aborted scan is a failed snapshot (back-off); any other exception ends the run with a message, and the shut-down always runs. A paused industry job no longer prevents Rest; a mode change or a new queue entry wakes a resting ship. Jobs are registered before their task starts.
