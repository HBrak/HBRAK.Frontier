# 11 Console host

**Purpose.** The program the user runs: wiring, commands, readable output, stop button. **Project:** App.
**Depends on:** 03-05, 07-10 part A, 17 (M1). The `run` command is added after 12-15 (M2).

## Commands
| Command | Does | Milestone |
|---|---|---|
| `status` | one snapshot, printed | M1 |
| `plan [--watch]` | dry run: snapshot, current tier, difference to the blueprint, goals, plan, sources, next step. `--watch` repeats every 30 s | M1 |
| `places` | scan and print known places, ores, distances, blockers, paste-ready config entries | M1 |
| `tiers` | all tiers with milestone and keep checks, true / false / unknown | M1 |
| `capture <command> [json] [--out file]` | runs one **read** command and writes its raw JSON to `data/captures/` | M1 |
| `events` | prints and logs events until stopped | M1 |
| `baseline accept [--from <catalog.json>]` | shows differences, asks, writes `config/ghost-baseline.json` | M1 |
| `replay <log folder> plan` | `plan` from a recorded run, no game | M1 |
| `run [--dry-run]` | the orchestrator (15). `--dry-run` prints what it would send; act commands never reach the transport | M2 |

Options for all: `--config <path>`, `--no-color`. Exit codes: 0 ok, 1 runtime failure, 2 bad usage or config, 3 game not available, 4 refused for safety, 130 stopped by user.

## Rules
1. Composition: `ProcessGhostTransport` -> `LoggingTransport` -> `GhostClient`; one run log per start. Nothing else may construct a transport.
2. M1 commands never claim control and never call `ActAsync`. In M1 register a `DenyAllSafetyGate`.
3. Start-up checks in order, each failure with one clear sentence and what to do: config valid; exe exists; client running; catalog readable; baseline; names resolve.
   In M1 a missing baseline is only a warning.
4. `NoClient` -> "Start EVE Frontier and log in to your character." `AmbiguousClient` -> "More than one game client is running. Close the others." Scope refusals -> name the scope and say to add it in the in-game GHOST PROTOCOL window.
5. Stop (from M2): `S`, `Esc` or Ctrl+C calls the supervisor's user stop, prints progress, and exits within 15 s. A second Ctrl+C exits at once. The key line always shows `S = stop`.
   Say at start that industry jobs continue in the game after a stop, and that the game's own GHOST PROTOCOL window can also pause or revoke this program.
6. **Dashboard** for `plan --watch` (M1) and `run` (M2): a fixed screen redrawn each second with plain console calls, no UI library needed. Parts: tier and milestone checks; current jobs with time left; stock (each goal: have, minimum, target) with fuel and hold; next step or open request; last 8 messages; key line.
   M1 shows the same screen with "DRY RUN", jobs read from the game, and the keys `R` refresh and `Q` quit; there is nothing to stop. M2 adds safety level and `S = stop`; M2 adds `T = take over`, `R = resume` (13) and `P = park and stop` (15), hull temperature and its limit, open threats, and the known base with its age and status (22).
   **M1 change C9** (project App): `status` and `plan` show hull temperature, threats, known base and errands; `places` shows rock type -> ore, signal clusters and quiet sites; `baseline accept` after C2; the sample output below changes with the tiers.
   `status`, `plan`, `tiers`, `places` print plain text. When output is redirected: plain text, no colour, no redraw. Below 80 x 24 characters: plain text.
7. Player-written text is printed with control characters removed and cut to 80 characters.
8. `IApprovalBroker`: asks through `ask_player` when the `player` scope allows it (it waits up to 120 s, only outcome `answered` with `Yes` is yes), otherwise `[y/N]` in the console.
   One question at a time; stop cancels it. Alerts may use `notify_player` (at most 500 characters and 10 per minute; drop extra ones, they are in the console too).
9. `run` shows the standing approvals and asks once at start: "Start with these goals and approvals? [y/N]", listing goals, reserves, approved places, approvals. `--yes` is not offered.

## Output of `plan`
```
Fuel 150.0 / 499.5 kg   Cargo 2.0 / 12.3 m3   Power OFF   Jobs: none   In the starter area
TIER 1 of 11: power-up "Bring the ship to life".  Milestone: powered NO, Emergency Processor NO, Emergency Printer NO, can_mine NO
NEEDED: switch on Emergency Processor and Emergency Printer (main power is off); load a charge in Cutting Laser (1 Chipped Lens in cargo)
HINT from the game: "Practice maneuvering your Vessel" (0 of 46 done), marker at 691 m
GOAL fuel (priority 1): ACTIVE. Have 150 kg (tank 150, cargo 0), minimum 200, target 1000. Need 850 kg.
  1. WAITING   Refine 4 x Floe -> Organics 540 kg, Water 1500 kg, +5 by-products      needs 4 Floe
  2. WAITING   Print 1 x Oxidiser -> 100 units                                         uses Water 1125 kg
  3. WAITING   Print 5 x Field Fuel -> D-Fuel 942.9 kg                                 uses Organics 500 kg, Oxidiser 45
TO OBTAIN: 4 Floe
  home-rocks (approved, configured): 3.2 km, blocked: no lens loaded
WASTE of this plan: 1763 kg.  SURPLUS in the hold: none
OTHER PLACES: 13 known sites, nearest "Wreck, Ruin & Debris" 473,947 km. Blocked: movement unknown, main power is off.
NEXT STEP (you): switch on main power in the ship management view. From M2 on the app does this itself.
NOTE: amounts are standard yields, not confirmed. Main power is off, so the game cannot preview recipes.
DRY RUN: nothing was sent to the game except reads.
```
Distances: m below 10 km, km above. The hint comes from `list_objectives` and `list_markers`; it is printed, never acted on.
In M1 the tier choice is a single evaluation from live state, also in `--watch` (keep the last result in memory).

## Acceptance criteria
1. `plan` on `FakeGhost.FromSamples` (fuel 499.4584) exits 0, prints tier `power-up`, its open milestone checks, the needs, exactly one NEXT STEP, and the fuel goal as active (C6: minimum 1000) with the reason.
2. With fuel 150 and Floe, Bitumen and Lampblack approved, the three steps above appear in that order with those amounts.
3. During every M1 command, all calls in the fake have effect `read`, and no control call is made.
4. `capture start_job` exits 2 without a call; `capture list_nearby` writes the raw JSON.
5. Each start-up failure gives the exit code above and a message without a stack trace (the trace goes to the log).
6. `baseline accept` writes nothing when the answer is not `y`.
7. `replay` of a recorded `plan` prints the same plan.
8. `run --dry-run` on a fake with a Ready step prints the intended `start_job` arguments; the transport receives no act.
9. `ask_player` outcome `no_answer`, an error, or any answer other than `Yes` counts as no.

10. `plan --watch` with redirected output prints text blocks without control codes; on a screen it shows all parts listed in rule 6.

## Out of scope
Graphical UI, system tray, global hotkeys, editing config from the app.
