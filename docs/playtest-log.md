# Playtest log, Cycle 8 (0.8.1.0), Wilderness start, 2026-12-17

Played through the Ghost Protocol API by script. Every call and reply is recorded. Purpose: turn each step into an automatable tier step.

## Measured facts
| Topic | Measured |
|---|---|
| Wilderness ship | Cargo Hold 349.8 m3, 4 Fuel Bays (1,998 kg D-Fuel), Engine R10, 2 Thrusters, Leap, Gravity Sensor, 2 Capacitors, all fitted. Differs a lot from the Creche join-code ship (12.3 m3, no engine) |
| `set_ship_power {on:true}` | brings every module online within 4 s (not CHISTA) and loads the lens from cargo |
| Fuel burn | 2.5-5.2 kg/min while the Capacitors charge; **0.3-0.5 kg/min** parked with them full |
| Heat | 471 K outside in sunlight, 178 K in shadow. Internal went 374 -> 500 K in about 2 min in the sun; in shadow 505 -> 362 K in about 1.5 min. Damage starts above 500 K |
| Two stars | `get_map_info` lists `stellar_object`s; `get_direction {ball_id:<item_id>}` gives direction and distance. The nearest star dominates. Shade = the far side of the rock from that star |
| `fly_to` | reliable; stops within 3 m of the asked gap; 78 m/s |
| Laser | first chunk after about 8 s, then one per 8-9 s. Chunks float in space: `take` each (range 2.5 km). **One chunk = 12 units (12 m3)** |
| `list_cargo` | quantities lag a few seconds behind `cargo_used` |
| Refine Bloom | preview matched the result; 1 unit (1 m3) -> 6,664 kg Nickel-iron + by-products in 0.93 m3. Schreibersite gave 94 kg, nominal 287 |
| Installing | `install_exterior_module` may answer `fitted:false, pending:true` and succeed a moment later: verify with `list_modules`, never repeat blindly |
| Leap | needs the Leap and a Booster online; 1,764 m/s after 4 s; `deactivate_module` then `stop` |
| Objectives | `list_objectives` gives key, text, tasks and progress; `list_markers` gives the target position, also far out of range |

## Steps and how they automate
| # | Step | Commands | Tier |
|---|---|---|---|
| 1 | Power on, lens loads itself | `set_ship_power` | 1 |
| 2 | Fly to the marked asteroid | `list_markers`, `fly_to` | 2 |
| 3 | Park in shadow (star direction, rock centre and radius) | `get_map_info`, `get_direction`, `fly_to` | heat rule, all tiers |
| 4 | Mine, pick up chunks | `start_mining`, `stop_mining`, `list_nearby`, `take` | 4 |
| 5 | Refine, print Conductor Winding, print 2 Leap Boosters | `preview_recipe`, `start_job`, `collect_output` | 4 |
| 6 | Install Boosters facing the same way as the Thrusters | `list_exterior_spots`, `install_exterior_module` | 5 |
| 7 | Leap to a far marker | `fly_to` to align, `activate_module`, `deactivate_module` | 3 |

## Design changes these facts require
1. Safety needs a **heat rule**: above 470 K go to shadow; never start a long job in sunlight.
2. Mining quantity is per chunk: order in chunks of 12, and the pick-up step is part of the job.
3. Tier 2 differs by start type: check for an engine, do not assume it is missing.
4. Surplus must consider what the current objective needs (the 80 plates and the Silicon carbide were for the Boosters).

## Session 1, continued
| # | Step | What happened | Lesson for the tool |
|---|---|---|---|
| 8 | Supply Dock, 104 km | leap 45 s, 2.5 km/s, brakes over about 8-10 km | release at 12-14 km |
| 9 | First dock attempt | Docking Clamp was offline; then approached from below and hit the platform | clamp online first; approach along the port's `facing` (here: up) from 200-300 m |
| 10 | Under the platform | outside 2.7 K; hull 395 -> 24 K in about 2 min | **cold rule**: shadow of a structure freezes; below 170 K leave |
| 11 | Docked | free D-Fuel; hold offered **Displacement Shield and Anchor (99419)** | docked = fast cooling (490 -> 230 K in 25 s) and free fuel |
| 12 | Install shield, Anchor | the shield took the Anchor's only room; `move_module` fixed it. A fitted Anchor comes ONLINE by itself | plan positions for all modules first; switch the Anchor off at once |
| 13 | Leap pressed against the station | speed stayed near 0 for 55 s, hull 480 K | abort a leap if speed < 100 m/s after 3 s; fly clear first |
| 14 | Slingshot | `initiate_static_cast`, fly to `static.field.centre`, `cast_commit` when `ready`: 412,757 km, about 20 s, no heat | fully automatable |
| 15 | Freighter wreck | `loot`: 7 Control Frames, 6 Debris, **9 kg C-Salt**, 6,512 kg Silica | wrecks are the early source of C-Salt: enough for 2 Cast Torches |
| 16 | Print Torchlighter | Silica did not qualify for Resonance | qualification depends on the stack's quality, not only its type. Use `you_have` and `preview_recipe` per stack |
| 17 | Debris field | signal clusters (`list_signatures`, `count` high) turn out to be debris or rock fields | locator: rank signal clusters by `count` |

## Requirements from the user during play
- Never seek combat. Leave player wrecks alone; retreat when targeted.
- Base site: cast somewhere quiet first; check `list_ships` and signals for other players before anchoring.
- **Remember owned assets.** Keep a persistent record of the base (system, position, assembly id, contents, last seen), verified live. After a death the recovery flow is: respawn -> get mobile -> return to the base; start over only if there is none or it is gone. This is an exception to "state is never saved" in spec 17.
- After a death: respawn (Wilderness) and repeat the flow with what was learned.

## Session 1, part 3: own casting and own fuel
| # | Step | What happened | Lesson for the tool |
|---|---|---|---|
| 18 | Cut debris from 800 m | 2-3 pieces per 4 s burst; 10 Debris -> 3 Control Frame, 1,089 kg Organics, Nickel-iron, Silica, Copper | early source of electronics and Organics |
| 19 | Logic Die, Control Board (recipes 197, 198) | printed while leaping and mining | production does run in parallel with flying |
| 20 | Shade behind any object | rock or wreck; star direction x (radius + gap) | one reusable action "go to shade of X", verified 4 times |
| 21 | Deep shadow | can be 2.7 K; hull 10 K for minutes: no damage or failure seen | cold is tolerable; heat is the real limit |
| 22 | Heal | Scavenger Catalyst (64) -> Homeostatic Inoculation (122), `use_item`: vitality 95 -> 100 | keep one in stock |
| 23 | Signal clusters | 40 signals at 232 km: mixed field with Bone, Pitch, Ingot, debris and Salvageable Sections | good resources but **crowded**: `list_ships` showed 8 players within 20 km once close. Check ships from inside the field before choosing a base |
| 24 | Bone asteroid | Inkstone: Olivine, Pyroxene, Feldspar, Chromite-spinel. Its Feldspar qualified for Resonance | asteroid type predicts ore: Ingot -> Bloom, Bone -> Inkstone, Pitch -> Bitumen |
| 25 | Torchlighter and Cast Torch | printed. Torch on the nose: "does not fit inside its own field"; on top, mid-hull: castable | try faces, ask `get_cast_quote` |
| 26 | Hop 38.6 km with `cast_plot` + `cast_commit` | landed within metres. 60 kg fuel per cast, almost independent of distance | leap under about 100 km, cast beyond |
| 27 | Cast result | `get_cast_status.arrival` keeps the PREVIOUS result until the new cast ends | wait for the `cast_arrived` event or `phase` to end; never trust the old text |
| 28 | Laser | `cooldown` refusal about 2 s after stopping | wait, not an error |
| 29 | **Fuel loop** | 21 Bitumen (24 s of laser) -> 20 refined -> 1 Oxidiser job -> 5 Field Fuel -> **942.9 kg D-Fuel**, about 3 minutes in all | tier 4 works on the Wilderness ship with no base |

Recipe quantities matched the planner for Field Fuel, Oxidiser, Bitumen and Bloom. Last by-product of each ore came out at 26-33 % of nominal.

## Session 1, part 4: first attack
| # | Step | What happened | Lesson for the tool |
|---|---|---|---|
| 30 | One ore per asteroid | 4 faces of the Pitch rock all gave Bitumen | the type name is enough to plan with, once learned |
| 31 | Scouted a cluster of 27 signals, 86 km away | arrived among 6 NPC "Caird" ships at 1-9 km; all attacked within seconds. `list_ships` marks them `npc:true`, `targeting_me`, `attacking_me` | scan for `npc` ships from outside: stop at 30 km, look, then close in |
| 32 | Escape by Leap | hull damage 160 -> 449 of 2,100, then out of range (74 km) in 33 s. Player ships parked nearby never interfered | **retreat = Leap in the current direction at once**; `fly_to` at 78 m/s would have lost the ship. Align only if already safe |
| 33 | Weapons add heat | 426 -> 1,078 K; far more dangerous than the hull loss | after an attack: Thermal Salve, then nearest shade. Vitality 100 -> 97 with a salve |
| 34 | Flew back in a straight line | passed the same NPCs again: 53 more hull damage, +90 K | record threat positions; a route must keep 50 km away from them |
| 35 | Parked | Displacement Shield online in deep shade, 0.6 kg/min | default "park" action: shade + shield; needed before any unattended wait |

## Open after session 1
- **Assembler** needs 31,590 kg of ONE of Carbon, Silicon carbide or Platinoids for Heating Elements. Seen so far: none in quantity. Look for Lampblack (863 kg Carbon per unit), Adamant (1,078 kg SiC), Noble (1,488 kg Platinoids), or Industrial Waste (930 kg Platinoids per 5).
- It is 256 m3 as an item: the hold must be nearly empty, which the Wilderness ship (349.8 m3) can do.
- Hull repair: Section Repair Unit, recipe 80.
- Quiet base site: not found yet. The visited site is crowded.

Recordings: `data/playtest/session1.jsonl` (every call and reply) and the scripts that worked, `data/playtest/scripts/` (both git-ignored).

## Corrections after reading the recording (architect, 2026-12-17)
The specs follow these where they differ from the notes above.
| Note above | What the recording shows |
|---|---|
| One chunk = 12 units | True for Bloom only. Bitumen: 7; Inkstone: 6 or 7. Chunks broken off early are smaller |
| `take` refused `unknown_object` | Usually the chunk was already aboard: 16 Bitumen chunks arrived with 11 accepted calls |
| Cold rule (leave below 170 K) | Dropped: the hull stood at 10 K for minutes without harm (row 21) |
| `arrival` keeps the previous result | So does `phase`, which still reads `landing` with 0 s left before the new commit; and a hop quote has `arrival` null, only the plot's quote has the chance |
| NPC ships appeared on arrival | They were in `list_ships` before: at 37-41 km in passing, and at 65 km from the last parking place, about where the app then flew |
| First damage | 14 s before the Leap; 433 of the 449 hull damage fell in 18 s, half of it while the app was still deciding |
| 31,590 kg of ONE material | Per run of 1,053 kg; the 30 runs may use different materials |
| Wrecks | A player's wreck (`Assembly Wreck`, group `Modular`, category Ship) has `owner_id` 1, the same as a mined chunk. The looted freighter wreck is group `Spawn Container`, owner 1000442 |
| Module planning | Shield and Anchor had 6 spots each; the first listed Shield spot blocked all of the Anchor's |

## Session 2, 2026-12-17 morning
| # | Step | What happened | Lesson for the tool |
|---|---|---|---|
| 36 | Parked 3.5 hours unattended | shade + Displacement Shield: no damage, still paired, 0.6 kg/min | the park action is proven |
| 37 | Site temperatures | `get_map_info {item_id:<site>}` gives each site's temperature and kind (NATURAL, INSTALLATION, RUINS). Below about 450 K no shade is needed at all | rank sites by temperature first; prefer under 400 K |
| 38 | Crossing 901266821 (329 K) | first cast (10.8 million km) says "arrived, off 0" but ends **150,776 km short**; a second cast lands 46 km off | after every cast read `get_direction` to the site; recast until within 400 km. `arrival.off_m` is not the miss distance |
| 39 | Same place | no players, no NPCs, one Bone asteroid in 100 km | **quiet base candidate** (saved in `data/playtest`). A spot between sites, reached by a short cast, is hidden |
| 40 | Tallyport 901266819 (323 K) | two casts; nobody there; Bone, Flint, Spar asteroids, sparse | quiet, cool, stony ores |
| 41 | Ore per asteroid | Ingot: Bloom. Bone: Inkstone. Pitch: Bitumen. Flint: Fieldstone. Spar: Pyroxenite. Not seen yet: Marrow, Char, Mire, Soot, Scale, Ember, Grist, Spall, Rind, Murk, Glaze, Tinder | keep this map in the places store |
| 42 | Cast beside an asteroid | quote said arrival 0.0; committed anyway: "broke 99 % short", 60 kg lost, **ship wedged inside the rock's shell**, flight input `suppressed` | never commit below the arrival floor; first fly 5 km clear |
| 43 | Getting free | `cast_abort` (clears the held plot and `suppressed`), then `set_flight_input` strafes in all four directions: free after the second | "unstick" routine: cast_abort, strafe each way 2.5 s, then fly off |
| 44 | Casting too soon after a cast | refused, `RefuseSettling`, "Recharging: 12 s" | wait the stated time, then quote again |
| 45 | Crossing 901266822 (292 K) | Flint asteroid, 3 NPC wrecks, "Frail Mycena" drones | cool, but not empty: second choice for a base |
| 46 | Three NPC wrecks looted | Control Frames, C-Salt, Fossilized Exotronics; about 10 Control Frames a wreck | only source of Control Frames so far. Wrecks of players stay untouched |
| 47 | Leap beside a wreck | blocked against the hull; the unstick routine of step 43 freed the ship | clear any hull by 300-500 m before a leap; unstick is confirmed twice |
| 48 | Crossing 901266820 (287 K) | sparse, no players, no NPCs | safe waiting place |
| 49 | Waiting there, unshielded, about 4 h | position and hull unchanged; fuel 1,210 to 1,058 kg (0.6 kg/min) | a cool, empty place needs neither shade nor shield |
| 50 | Main power off while idle | burn 0.58 to 0 kg/min, tank unchanged over 90 s; both `ready` jobs kept | idle ship = power off (15, Rest). Not tested yet: power-on time from this state, long stay without power |

### Stock-take for the Assembler (recipe 312)

Needs 200 Signal Wiring, 12,500 plates, 20,000 kg of wear-resistant material (Olivine does), 150 Heating Elements, 18 Control Frames, 30 Girders. The item is 256 m³.
The bottleneck is the Heating Elements: 31,590 kg of Carbon, Silicon carbide or Platinoids, of which the cargo can give about 8 t. The next mining goal is therefore a carbon ore, not more Bloom.

### Decision after session 2

No more flying by the assistant. From here on the app plays and these logs are its test material.
