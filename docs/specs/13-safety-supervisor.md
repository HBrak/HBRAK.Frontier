# 13 Safety supervisor

**Purpose.** Watch for danger independently of all jobs, stop them, close the gate in front of the game, and get the ship away.
**Project:** Automation, folder `Safety`. **Depends on:** 02, 04 (asks `ISafetyGate` before every act), 10 part B (`IPilot`); tests use 06. Build it in M2; without `IPilot` (M2 before 10 B) escape and shade end as an alert.

## Public interface
```csharp
public enum SafetyLevel { Clear, Hold, Stopped }
public sealed record SafetyStatus(SafetyLevel Level, bool Conserve, bool Cooling, IReadOnlyList<string> Reasons, DateTimeOffset Since);
public interface ISafetySupervisor : ISafetyGate
{
    SafetyStatus Status { get; }
    event Action<SafetyStatus>? Changed;
    Task RunAsync(CancellationToken ct);                 // own loop: events and polling
    Task StopByUserAsync(); void TakeOver(); void Resume();       // keys S, T, R
    void Register(IInterruptible job); void Unregister(IInterruptible job);
}
public interface IInterruptible { string Name { get; } IntentKind Kind { get; } Task InterruptAsync(string reason); }   // must return within 15 s
```

## What the gate allows
| State | Allowed intents |
|---|---|
| Clear | all |
| Clear + Conserve | Safety, User, and Production or Mining whose `GoalId` is the `TankAndCargo` goal (making fuel is the way out) |
| Clear + Cooling | Safety, User, Production, Build |
| Hold | Safety, User, Recovery, and Production (industry jobs do not expose the ship) |
| Stopped | Safety only |

## Triggers
| Signal | Effect | Ends when |
|---|---|---|
| **Attack**: `attacked_by`, `locked_by`, a ship in `list_ships` with `targeting_me` or `attacking_me`, a `game_message` of kind `combat` containing `from`, or hull damage up by 10 or more since the last poll without a `collision` | Hold + **escape** | nobody targets or attacks for 120 s |
| hull fraction < `MinHullFraction`, `hull_low` | Hold; escape if the damage is still growing | user restarts |
| `hull_critical` | Stopped + escape | restart |
| **Heat**: `InternalK` >= `HeatLimitK` (470) while not leaping, docked or already going to shade | Cooling + **cool down** | `InternalK` < `HeatResumeK` (400) |
| `status_effect_armed` or `status_effect_triggered` for `heat` | as Heat, plus one Thermal Salve | as Heat |
| `shell_injured`, other status effects | Hold | 120 s without a new one |
| `ship_lost`, `death_screen`, or `get_respawn_state.phase` not `none` | Hold with reason `dead`; spec 22 takes over | 22 reports a new ship in space |
| `collision` with `intensity` >= 1, or 3 in 60 s | Hold | 60 s without one |
| `prompt_opened` | Hold, show the text | `list_prompts` is empty |
| `server_shutdown`: `at` > 0 | Hold and park; Stopped when 120 s are left | `at` = 0 |
| tank fuel < reserve, `fuel_low` | Conserve, plus one alert "refuel or power down" | fuel >= reserve x 1.2 |
| no event connection for 10 s, or `$overflow` | Hold | connected and one good poll |
| 3 polls in a row failed | Hold | a good poll |
| lease lost | Hold | claimed again by itself every 5 s; refused while another program holds it, and not tried while the user flies |
| `MaxSessionMinutes` reached | park, then Stopped | restart |
| user stop | Stopped | restart |

Reserve = max(`FuelReserveKg`, `FuelBurnPerMinute` x `FuelReserveMinutes`); unknown burn counts as 0. Hull fraction = 1 - `HullDamage` / `HullHp`.
There is **no cold rule**: the hull stood at 10 K for minutes without damage.

## Polling
| Situation | `list_ships` | `get_vitals` | `get_temperature` |
|---|---|---|---|
| docked, or no session work outside | 30 s | 5 s | 30 s |
| parked or mining | 3 s | 3 s | 5 s |
| flying, and 60 s after every arrival | 2 s | 2 s | 2 s |
All with Safety priority; events are handled at once. Polling `list_ships` in Clear is required: no event was recorded in the play session, so it is **unproven** that NPC attacks raise `attacked_by` (Q18).

## Escape
Measured: the ship came to rest among six NPC ships. First damage at 0 s, all six attacking; hull damage 160 at 6 s, 433 at 18 s; the Leap was engaged at 14 s and after it only 16 more were lost. The hull heated from 633 to 1,078 K. Flying at 78 m/s would have lost the ship.
1. Close the gate. At the same time, without waiting for jobs: `stop_mining` (and `cast_abort` if charging), then **`activate_module` on the Leap in the direction the ship points now**. No aligning, no countdown. Goal: the Leap is sent within 1.5 s of the first signal.
2. While leaping: `get_direction` for each attacker, store `ThreatSpot`s with `Attacked` (position to within a few km is enough), tell the user.
3. Blocked (10, Leap rule 4): release, `stop`, `fly_to` 1.5 km to the clearest side, leap again. Up to 3 tries.
4. Hold the Leap until nobody targets the ship and the nearest attacker is 70 km away, at least 20 s, at most 60 s. The heat limit of the Leap does not apply here (the hull cooled while leaping at 2.5 km/s). Then release.
5. If the heat effect is armed: `use_item` one Thermal Salve, again after 60 s at the earliest. Then `GoToShadeAsync` at a place whose route and end are clear of all threats, then `ParkAsync`. Never fly back the same way: on the straight way back the same NPC ships took another 53 hull and 90 K.
6. No usable Leap: `fly_to` directly away from the nearest attacker, 15 km at a time, and say clearly that the ship is too slow to escape. Cannot move or docked: say so; stay docked.
7. The user takes over with `T` at any time, also during the Leap: release it, send no flight command until `R`. Held flight keys in `get_flight_input` count as `T`.
   **Power off** (the ship may be resting, 15): `EnsurePowerAsync` (14) before the first flight command; without it the escape cannot fly.
8. One escape at a time; a new attack during the follow-up starts a new one. After 3 attacks in a session: escape, park, then Stopped.
`AutoRetreat: false`: only the stop actions and the alert.

**`TakeOverSeconds`, new default 0** (C6; was 10). It is the wait before step 1. In the measured attack each second cost about 25 hull of 2,100 and 25 K, so 10 s would have added some 12 % hull damage and put the hull well above 1,100 K.
The price of 0: a false alarm (for example a passing player who only locks the ship) breaks off the work and costs about 2 minutes and 3-5 kg of fuel. A value above 0 only makes sense for a user who sits at the keys.

## Cool down
Interrupt jobs of kind Mining and Travel, `GoToShadeAsync(null)`, wait until `HeatResumeK`, then Clear. Production goes on. No shade found: switch off the laser and printers' new jobs, alert, and try again every 60 s.
Above 500 K the heat effect injures the pilot (vitality 100 -> 94 in 40 s); the hull itself lost nothing at 506 K.

## Behaviour
1. Raising the level is immediate. One bad low reading (fuel or hull) starts an immediate re-read; act when the second read agrees, except for the attack row, which acts at once. Events are trusted at once.
2. On a change to Hold or Stopped: close the gate first, then interrupt in parallel all jobs of kind Mining and Travel (Stopped: all jobs), and send the stop actions directly: `stop_mining` for every module that is firing, `cast_abort` if a cast is charging, `ReleaseLeap` (not during an escape), `stop` if `MaxSpeed` > 0.
   `not_firing`, `not_active` and `NotCasting` count as success. Retry others every 2 s, at most 5 times, then alert the user to act by hand.
3. Industry jobs are never stopped by safety.
4. Several reasons can be active; the level is the highest, and it drops only when every reason has ended.
5. Every change is logged as kind `safety` with the trigger and shown; attack, hull, heat and death also go to `notify_player`. NPC type names may be shown; player names are never stored.
6. The supervisor never fires weapons or answers prompts. `RunAsync` never ends because of an exception: log it, set Hold, continue. Before the first good poll the state is Hold, reason "starting".

## Acceptance criteria (fake clock)
1. Each trigger row gives its effect and its end.
2. `Allows` is false for Mining before any job has been interrupted.
3. A poll that shows `attacking_me` while mining, default config: `stop_mining` and `activate_module` (Leap) are both sent within 1.5 s, before any `fly_to`, also when a job ignores `InterruptAsync`.
4. The Leap is released after 20 s once the attacker is 70 km away; then shade, then shield; no `fly_to` line passes within 50 km of the attackers.
5. With `TakeOverSeconds` 10 and `T` at 5 s: no flight command at all. With 0 and `T` during the Leap: `deactivate_module` within 1 s and nothing more until `R`.
6. Leap speed stays at 5 m/s: released, side step, second Leap.
7. `InternalK` 471 in sunlight: Cooling, jobs interrupted, one trip to shade, Clear below 400. 471 while leaping or docked: nothing.
8. Heat effect armed with two salves aboard: one `use_item` in the first 60 s.
9. Internal 10 K for 10 minutes: no reaction.
10. Fuel 400 -> 5 -> 400 on re-read changes nothing; 400 -> 5 -> 5 sets Conserve, in which `start_job` is allowed only for the fuel goal.
11. `stop_mining` with an unknown outcome is retried; five failures give one alert.
12. Two reasons, one ends: still Hold. User stop returns within 15 s with the gate closed at once.
13. `server_shutdown` with 900 s left gives Hold, and Stopped at 120 s.

## Out of scope
Fighting, repair, respawn (22).


**Review fixes (2026-12-19).** `ISafetySupervisor.SafetyFlight` is a Task that lasts while an escape, cool-down or park runs; every end of a run except the user's own Stop waits for it (about 3 min) before the pilot is interrupted or the lease released. Background work is tied to `RunAsync` and cancelled when it ends. `T` cancels flights and interrupts the pilot and the mining and travel jobs. `R` after `lease_lost` claims the lease again and drops the reason only on success. Poll failure, lost events and internal errors close the gate through the same reaction as other Holds; `no_events` clears only after 10 s of stable connection. `fuel_low` only asks for a re-read. Under Conserve, Travel with the fuel goal id passes. Power on or off uses intent Safety.

## Changes after the first live runs (2026-12-19, these win over the text above)
1. Hot and main power off, outside below 495 K: leave it off. Off the hull follows the outside (471 K); the power alone took it to 500 K in 95 s.
2. No shade: cast to one of the three nearest natural sites below 400 K, visited ones first, with an arrival chance of at least 0.7 (normal travel keeps `min_arrival_chance`). Above 510 K before the cast starts, or no cast possible: main power off and wait for the user.
3. Stop and Rest in a hot place switch the power off, unless a threat was near.
4. A pilot who is no friend within 100 km: ships are read every second, the user is told once per 30 minutes, the ship stays powered, and an idle ship turns its nose away. Targeted or attacked: leap at once, as before.
