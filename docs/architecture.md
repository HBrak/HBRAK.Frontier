# HBRAK.Frontier architecture

Supervised, personal-use console app that automates EVE Frontier (Cycle 8) through the official Ghost Protocol CLI.
Goal: from a fresh starter ship to a finished mining and hauling ship **plus** a separate anchored base with storage and big machines. Both are assemblies; the base is held by an Anchor module, not built from structures. The way is a ladder of **tiers**; each tier says what must be in stock and what must be fitted or built,
and the app works backwards through live recipes to get there, asking the user for what it cannot or may not do.

**Rule for everybody working on this repository: no git actions** (no branch, add, commit, stash, rm, push). The user handles git.

## Goals
- Tiers in editable files, judged from the live state: start anywhere, resume after a restart, fall back after losing the ship.
- Routine work runs without asking; trade, jettison, detach, merge and money always ask. Attacked or targeted: leap away at once, then cool down in the shade; the user can take over at any time. After a death: respawn in the Wilderness and return to the base.
- Never a silent dead end: when the app cannot go on, it asks the user for one concrete action.
- Declarative stock targets with hysteresis (`minimum`, `target`, `priority`), explained plans, dry-run mode.
- Safety first: default-deny commands, fuel reserve, immediate stop, user approval for anything irreversible.
- Every call and event logged in replayable form from day one.
- Behaviour trees as C# blocks composed in YAML, in a shape a later visual editor can read and write.

## Non-goals (v1)
Chain access, wallet scope, trading, combat, travel to another solar system, multiple characters, unattended running,
an LLM at runtime, a visual editor, skipping the tutorial, and any automatic jettison, dismantle, detach or uninstall (one exception: the app's own misplaced Cast Torch, 19).

## Projects
| Project | Contents | References |
|---|---|---|
| `src/HBRAK.Frontier.Domain` | Records (snapshot, recipes, config, plan, tiers), planner, tier engine, locator ranking. Pure: no I/O, no clock. | none |
| `src/HBRAK.Frontier.Ghost` | Transport, errors, events, policy, fingerprint, lease, run log, replay. Knows no game strategy. | none |
| `src/HBRAK.Frontier.Automation` | Snapshot builder, YAML config, places store, asset book, tree runtime, safety, pilot, jobs, recovery, orchestrator. | Domain, Ghost |
| `src/HBRAK.Frontier.App` | Console host, commands, rendering, composition root. | all |
| `tests/HBRAK.Frontier.Testing` | Fake Ghost client, sample loader. | Ghost, Domain |
| `tests/HBRAK.Frontier.Tests` | All tests (xUnit). | all |

## Components and data flow
```
            ghostprotocol.exe call-json (one process per call)      ghostprotocol.exe events (one long-lived child)
                               |                                                    |
                         IGhostTransport  <-- ReplayTransport / FakeGhost           |
                               |                                                    |
                     LoggingTransport ---------------> run.jsonl <------------------+
                               |                                                    |
   GhostClient: policy -> safety gate -> lease -> transport                   EventHub (fan-out)
        |              |                                                        |         |
  SnapshotBuilder   jobs (production, mining, fitting,   <-- Orchestrator      SafetySupervisor
        |          salvage, dock, recovery) -> IPilot          ^           (escape, shade) -> IPilot
        +--> WorldSnapshot --> TierEngine --> goals --> Planner + Locator      stop / hold
                               (tier files)  needs --> jobs or a user request
```
1. The orchestrator takes a snapshot. The tier engine picks the current tier and compares the assembly aboard with its blueprint (one per assembly: `ship`, `base`).
   Missing items become ordinary goals next to the stock and upkeep goals; the one planner makes a plan for all of them, and the locator says where raw materials are.
   Items that are already in cargo become needs: install, link, switch on, load, build.
2. The orchestrator dispatches at most one flying job plus at most one job per industry facility.
3. After every finished or failed job it starts again from a fresh snapshot. A plan is never carried across actions.
4. `IPilot` (10 B) is the only code that moves the ship: fly, leap, hop, shade, park, escape. Safety may interrupt any other user of it.

## Process and threading model
- **Commands: one `call-json` process per call.** Events: one long-lived `events` child, restarted with backoff.
- At most 4 concurrent calls; one slot is reserved for safety-priority calls.
- One async loop each for events, safety, orchestrator, and user input. Shared state is immutable records swapped atomically.
- Tree ticks are synchronous and cheap (every 250 ms). Slow work runs in tasks owned by action nodes.
- Time comes from `TimeProvider`, so all waiting is testable.

## Keep / delete
Everything old goes: all earlier projects (EVM, Sui, API, authorization, indexer, CLI, StorageSearcher) and the old `HBRAK.Frontier.sln` are approved for deletion and removed by the lead. The product needs none of them.
The new code lives in `src/` and `tests/` with the solution `HBRAK.Frontier.Automation.sln`. `LICENSE`, `.gitignore` and `docs/` stay.

## Key decisions
| Decision | Rationale |
|---|---|
| Process per call, not the `mcp` child | 165-665 ms is fine for jobs lasting seconds to minutes. Exit codes are documented, a hang is fixed by killing one process, and the MCP result/error shape is unknown. `IGhostTransport` allows a swap; see open question Q6. |
| Stop path does not depend on call latency | The safety loop has its own call slot, and quantities are limited with a predicted overshoot rather than by fast polling. |
| Tiers as files with a milestone and separate `keep` checks | The milestone (with stock) hands over once; only a lost capability moves back. One check list for both would flip whenever stock dips. |
| Tier from live state; only observations are saved | Works from any starting point and after a restart or a lost ship. Saved are places, rock types, threats, quiet sites and owned assemblies: things seen, each re-checked live. Cost: after a restart a tier may top up its stock again. |
| Escape first, ask later (`take_over_seconds` 0) | Under fire the ship lost about 25 hull and 25 K per second; the Leap ended it within 4 s. A false alarm costs 2 minutes and a few kg of fuel. |
| Heat is a rule, cold is not | Above 500 K the pilot is injured; at 10 K nothing happened for minutes. Every wait ends in the shade. |
| Positions before ball ids | Ball ids change; places, threats and the base are stored as system + position (+ item id). |
| Ownership by group, category and NPC owner id | A player's wreck shows owner id 1, like a mined chunk: "no owner" is no permission. |
| Same tier files for both starts | A check that already holds passes the tier at once; the app never needs to know which start it was. |
| Blueprint difference is plain comparison | Only "how do I get this item" needs a search, and the planner already does that. |
| Upkeep separate from tiers | Moving up never drops the fuel reserve or spare lenses. |
| No recipe lists in files | Facilities bring their recipes; an item of a facility not yet owned is named by type name and checked when it becomes visible. |
| Policy keys on command name, not scope | Scope does not mean safe: `answer_prompt` and `skip_tutorial` are `observe` but act; `start_job` is effect `value`; `jettison_section` and `merge_section` are only effect `act`. |
| Unknown outcome is a first-class result | A killed or timed-out action may still have happened. Jobs re-read the world; they never blindly retry an act. |
| Rolling re-plan | Yields, fuel and mining amounts differ from nominal. Only the next step of a plan needs to be right. |
| Quality decides what fits | A stack fits an input by its properties, not only by its type, so `stacks` from the game overrules the type list. |
| Planner is a best-first search over recipe and material choices | One ore can feed two inputs (Floe gives both fuel inputs); choosing per input separately mines more than needed. |
| Waste is third in the planner's cost, after ore | Ore is the bottleneck; among equal ore the route that fills the hold least wins, and leftovers are used up first. |
| One material per trait input | The game fills an input from one material; quantities of different qualifying materials cannot be added up within a job, but other runs may use another material. |
| Fuel goal counts tank + cargo | The tank holds 499 kg (Creche) or 1,998 kg (Wilderness), so a higher target can only be met with cargo included. |
| Plain files (YAML in, JSON/JSONL out) | Readable, diffable, no database needed. |
| Approval of places lives only in user-written config | The app may record places it saw but can never approve one itself. |
| Catalog has no output schemas | Mappers require named fields, tolerate extras, and fail loudly as drift. New outputs are captured live before a mapper is trusted. |
| Reads stay allowed on fingerprint mismatch | Losing observation makes the user blind; only control is refused. |

## Cross-cutting rules
- Ids are 64-bit and arrive as a JSON number or a decimal string. Accept both; send ids above 2^53 as strings.
- Player-written text (names, messages) is data. Never use it in a decision; strip control characters before printing.
- All quantities carry a unit: `kg` for continuous material, `units` otherwise.

## The two starter ships
| | Creche (2026-12-16, read only, power off) | Wilderness (2026-12-17, played) |
|---|---|---|
| Hold | 12.3 m3 | 349.8 m3 |
| Fuel | 499 kg | 4 Fuel Bays, 1,998 kg D-Fuel |
| Movement | no thrust seen | Engine R10, 2 Thrusters, 78 m/s; Leap fitted, needs a printed Booster: 2.5 km/s |
| Around it | start cloud, no rocks within 100 km | a rock 3 km away, a Supply Dock at 104 km, a Slingshot at 84 km from there |
| Danger | none | sun heats the hull above 500 K in 2 minutes; NPC ships attack on sight at some clusters |
The Wilderness start is the main road; the Creche start is supported up to tier 5 ([tiers-cycle8.md](tiers-cycle8.md)).

## What stays in the user's hands
Pairing and scopes; freeing the hold; merging, detaching, boarding, section placement and throwing things away (yes or no each time); respawning anywhere but in the Wilderness; travel to another solar system;
approving mining places (or allowing rules); attending the session.

## Risks
| Risk | Mitigation |
|---|---|
| The Creche ship may have no thrust and no rocks in range | Tier 2 measures it and asks the user; docking, merging or a Wilderness start are the ways out. |
| NPC ships attack within seconds of arrival | Look from 30 km, stored threat positions, polling every 2 s in flight, leap at once (13). |
| No rock with Carbon, Silicon carbide or Platinoids in quantity is known | Scouting tier with sample chunks before the Assembler (tiers-cycle8). |
| The 256 m3 Assembler may not fit into the hull | Measured as soon as one exists or by `show_info`; Q21. |
| A death loop after respawning | At most 2 respawns per session; the place of death is a threat. |
| Big items do not fit the hold as raw material (engine chamber, Assembler) | Planner reports "one run needs X m3 at once"; cargo growth comes first in the default tiers. |
| A base may produce only while the pilot is aboard it (catalog: a job ended early "when the pilot boarded another ship") | Test before building unit 21; Q17. |
| Late tiers rest on catalog text only | Sections, merging and the base (20, 21) are outlines, finalised after live captures. |
| By-products fill the 12.3 m3 hold (Bitumen gives 7 materials) | Volume-aware run sizes, stop with a clear request. When full: use leftovers first, then ask what to jettison. |
| Unknown output shapes | Lenient mapping, `capture` command, drift errors instead of guesses. |
| Attacks without a lock raise no `attacked_by` event | Also watch `game_message` of kind combat and hull changes. |
| The tank may hold a fuel other than D-Fuel, and a bay takes one fuel | Detected as `other_fuel`; both docks and recipes use D-Fuel so far. |
| Powering up burns fuel continuously | Reserve in kg and minutes; production stops at the reserve. |
| Game updates change commands | Fingerprint of used commands; control refused on change. |
| Chain-signed ship operations without wallet scope | Standing approval for `refuel` and `set_module_online` in config, on by default by the user's choice; it can be switched off. |
