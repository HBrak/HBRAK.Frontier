# Roadmap

Each milestone ends with a live session with the user present. Nobody but the user performs git actions.
M1 (read-only) and unit 12 are built. The play session of 2026-12-17 settled most unknowns; units 10 B, 13-16, 18, 19 and 22 are now specified in full, 20 and 21 remain outlines.

| Milestone | Tiers it carries | Units | New scopes |
|---|---|---|---|
| M1 look, plan, log | shows all, acts on none | done | `observe`, `player` |
| M1b rework | - | changes C1-C9 below | - |
| M2 alive: power, production, shade, escape | 1 power-up, 2 get-moving | 10 B (Fly, Leap, Shade, Park, Escape), 13, 14, 15, `run` in 11 | `industry`, `ship`, `nav` |
| M3 mining, fitting, waking up | 3 leap; fuel part of 5 | 16, 19, 22 (respawn part), making room in 15 | `cargo`, `character` |
| M4 dock, loot, hop, scout | 4-8 | 18 (without merging), 10 B (Slingshot, Hop), scout errand in 15, 22 (return) | - |
| M5 Assembler | 9 | tier files, gaps found in M4 | - |
| M6 sections and merging | Creche tier 6 | 20, merging in 18; only if wanted | - |
| M7 base | 10, 11 | 21 | - |

## M1b: changes to code that is already built
Find every place with `grep -rn "M1 change C" docs/specs`.
| Id | Where | What | Spec |
|---|---|---|---|
| C1 | `Domain/Contracts.cs`, `Ghost/Contracts.cs` | new init-only members, `HeatState`, `ThreatSpot`, `AssetStatus`, `FittingStack`, `ErrandWish`, `IntentKind.Recovery`, `NeedKind.Errand` | 02 |
| C2 | `Ghost/Safety/CommandPolicy.cs`, `UsedCommands.cs`, `GhostClient.cs` | rows for Leap, dock, loot, fitting, remedies, respawn; `ILiveFacts`; then `baseline accept` by the user | 04 |
| C3 | `Domain/Locating/*`, `Automation/Places/*` | rock type -> ore map, approval function with rules, distances, signal clusters, threats, quiet sites | 10 A |
| C4 | `Automation/World/SnapshotBuilder.cs`, `SnapshotMapper.cs` | heat, radius, `CanLeap`, `CanCast` by quote, fitting stacks, threats and assets | 07 |
| C5 | `Domain/Progression/*` | errands, new checks, role `any`, places as input | 17 |
| C6 | `Automation/Config/*`, `config/automation.yaml`, `config/tiers/*` | new keys and defaults (take-over 0, fuel 1000/2500, fly 15 km), eleven tier files | 08, tiers-cycle8 |
| C7 | `tests/HBRAK.Frontier.Testing` | verified shapes, chunks, heat, Leap, hop, attacks | 06 |
| C8 | `Domain/Planning/*` | quality, yield per output, split runs | 09 |
| C9 | `App` | shows the new facts; wiring | 11 |

**Exit:** all tests green; read-only `plan` on the live Wilderness ship names a sensible tier, the heat and the rocks; the user has accepted the new baseline.

## M2: alive
**Exit criteria**
- `run --dry-run` first. Then tier 1 by the app, and the ship parks in the shade by itself with the hull below 300 K.
- One job started, collected and verified while the ship flies.
- A test switch raises a fake attack: the Leap starts within 1.5 s, then shade and shield; with `T` the app lets go. Once in empty space, with the user watching.
- Stop, a closed game client and a restart each end in a correct state with the Leap released.
- Recorded: `events` during a real or provoked NPC lock, if it happens (Q18).

## M3: mining, fitting, waking up
**Exit criteria**
- Tier 3 from a fresh Wilderness ship without help: 12 Bloom mined from the shade, 2 Boosters printed and fitted, one Leap. Reference: 10 minutes by script.
- The fuel chain once: 2 chunks of Bitumen to D-Fuel in the tank.
- 10 ordered units end with whole chunks, beam proven off, three times.
- At the next death: the `choosing_location` reply is captured first, then the respawn runs by itself (22). Not provoked on purpose.

## M4: dock, loot, hop, scout
**Exit criteria**
- Dock, free fuel, Shield and Anchor taken and fitted, Anchor off. Slingshot. Freighter wreck looted, no player wreck touched.
- Torchlighter and Torch printed and placed; one hop with the fuel within 5 % of the quote; a second hop not fooled by the old arrival.
- Scouting: 3 clusters looked at from 30 km first; every rock type met has its ore recorded; one quiet site found.
- `return_to_base` tested with a recorded position of an own or marked object.

## M5-M7
- **M5 exit:** Assembler printed and online. Needs a known source of Noble, Adamant or Lampblack, and Q21.
- **M6 exit:** one section built and delivered, continued once over a restart; one merge after a yes.
- **M7 exit:** the base stands anchored at a quiet site and is in the asset book; the pilot's ship still flies; after a restart the app finds it again. Needs Q17, Q23.

Before M6 and M7: finalise the outline spec with captures, then build.

## Later
Visual tree editor, `mcp` transport, other systems, crude matter.

## Build order and parallel work
| Wave | Units in parallel | Waits for |
|---|---|---|
| A | C1 alone | - |
| B | C2, C3, C4, C5, C6, C7, C8 (different folders) | A |
| C | C9, then the read-only live check | B |
| D | 10 B pure part (`Route`) and `IPilot` Fly/Leap/Shade/Park/Escape; 14 | B |
| E | 13; 19; 16 | D (16 also 14) |
| F | 15 and `run` in 11 -> **M2 session** | 13, 14, 10 B |
| G | 22; tier 3 wiring -> **M3 session** | F, 16, 19 |
| H | 18; 10 B Hop and Slingshot; scout errand -> **M4 session** | M2 passed; can start beside G |
| I | 21, 20 | the milestone before |

Folders: 10 B `Domain/Locating` and `Automation/Flight`, 13 `Automation/Safety`, 14, 16, 18, 19 own files in `Automation/Jobs`, 15 `Automation/Orchestration`, 22 `Automation/Recovery`.
Shared files are changed only by their owner: contracts by C1, project files by 01, `Program.cs` and wiring by 11. Tests for spec NN go in `tests/HBRAK.Frontier.Tests/SpecNN/`, written from the spec by the test writer.
