# Open questions

Ordered by impact. Numbers are kept from earlier versions; missing numbers are answered (see the end).

## For the user
| # | Question | Recommended |
|---|---|---|
| U1 | May the app choose rocks to mine by itself under rules (within 500 km, at most 150 kg of fuel per trip, NPC-owned rock, no threat near)? Otherwise it asks "Mine <ore> at <rock>?" once per rock and session, and scouting stops at every new rock. | Yes: `mining.mode: rules` |
| U2 | Is an immediate escape right, without a countdown (`take_over_seconds: 0`)? A false alarm costs about 2 minutes and a few kg of fuel; 10 s of waiting cost about 12 % hull and 250 K in the measured attack. | Yes |
| U3 | If the base is in another solar system than the only Wilderness spawns: start over, or wait for the user to fly back? | Ask; after 10 minutes start over and keep the record |

## To be settled by experiments
| # | Question | Until then | Experiment |
|---|---|---|---|
| Q18 | **Do NPC attacks raise `attacked_by` and `locked_by`?** No events were recorded in the play session. | Poll `list_ships` every 2-3 s outside | M2: keep `events` running in every session |
| Q19 | **What does the respawn map reply look like** (`choosing_location`, its locations, the word for the Wilderness)? Only `death_screen` was seen. | Map strictly, else ask the user | At the next death: capture before answering |
| Q21 | **Does the Assembler (256 m3) fit inside the Wilderness hull** with Shield and Anchor? Cells are known only from `list_fit_spots` with the item in cargo. | Assume yes after moving the Shield; otherwise it goes to the base | M4: `show_info {type_id}` of the Assembler; M5: `list_fit_spots` |
| Q17 | **What does an online Anchor do, and does a base work without the pilot?** A job was once seen ending early "when the pilot boarded another ship". How do goods move between ship and base? | Anchor always off; no unattended production planned | M5: at a quiet site, Anchor on, read speed, fuel and jobs; then off |
| Q23 | **Is an own assembly visible in `list_nearby` with `mine: true`**, and from how far? | Also compare positions | M7, or any time the user leaves a ship behind |
| Q20 | **At what distance do NPC ships attack?** Six attacked at 0.6-9 km; one at 7 km did nothing for a minute; six at 37 km did nothing to a passing ship. | Stay 30 km from groups, 50 km from attackers | Collected from `ThreatSpot`s |
| Q24 | **Which rock types give Noble, Adamant, Lampblack?** | Unknown rock: one sample chunk | M4 scouting |
| Q22 | **Are a dock's port axes the axes of space?** The port said `up`, and +y was right once. | Try +y, then the other sides | M4: a second dock elsewhere |
| Q25 | Does the Supply Dock hold refill, and for whom? | Visit once per session | M4 |
| Q13 | Are the `target_id`s of `list_cast_targets` stable between sessions? | Match by id or position; hops need none | Read before and after a relog |
| Q7 | Is an act refused without a control claim, and what error comes when external control is paused in the game? | Always claim; any unknown refusal is Hold | M2: pause in the GHOST PROTOCOL window |
| Q1 | Can the **Creche** ship move once powered? | Tier 2 measures it | Only if someone starts there |
| Q14 | Where are loose sections that can be merged? | Not needed in the Wilderness | M6 |
| Q16 | Can the Emergency Printer build sections? | Assume an Assembler is needed | M6: `preview_recipe` on recipe 292 |
| Q6 | Is a long-lived `mcp` child faster and reliable? | Process per call: 0.2-0.5 s per read was enough to fly | 100 x `get_vitals` both ways |

## Decided by the user
2026-12-16: Routine work without asking (power, refuel, modules, production, installing and linking from the blueprint). Trade, jettison, detach, merge, money always ask. By-products: use leftovers and low-waste routes, then ask what to jettison. Fuel reserve: the larger of 100 kg and 60 minutes.
2026-12-17: Never seek combat; retreat when targeted. Leave player wrecks alone. Base only at a quiet site, checked for other players first. Remember owned assets and return to the base after a death. Automatic respawn in the Wilderness.

## Answered
- **Q1** (Wilderness ship): flies at 78 m/s, leaps at 2.5 km/s with a Booster. **Q2**: D-Fuel. **Q3**: 0.3-0.6 kg/min parked, 2.5-5 while the Capacitors charge or the Leap runs.
- **Q4**: the beam makes loose chunks, 7 or 12 m3 each; nothing overfills the hold by itself. **Q8**: densities are in progression-cycle8.md and matched.
- **Q5**: `warp_to` is not needed: hops and the Slingshot work through the API; the Slingshot is one-way.
- **Q11**: C-Salt for the first Torches comes from a freighter wreck; one Torch is enough inside a system. **Q12**: one ore per rock type; the rock's name is not the ore's name.
- **Q15**: not needed in the Wilderness. Beam range 11,708 m. `control claim` and `renew` take `--seconds` (default 60). Structures (Network Node) cannot be placed in Cycle 8.

## State after the live runs (2026-12-19, 12:00)
**Proven live through the app:** scouting, sampling, refining (Bloom, Bitumen), fuel making, printing up to the Emergency Assembler, fitting exterior modules, looting an NPC wreck, healing, escape from two NPC ships (Leap 2 s after the lock, no damage), cool cast without shade, long casts with two Cast Torches (18 million km in one), safe state before the shutdown, refuel objective.

**Open:**
1. The Emergency Assembler is in the hold (128 m3) but has no free room in the ship: `FittingJob` cannot move modules yet (spec 19, rule 4). Until then the hold is nearly full, so do not mine.
2. Reconnecting after a downtime: the app asks for access by itself, the login and the click on Allow stay with the user. Not tested live.
3. "Logged out by the server shutdown" message after the connection ended: fixed, not seen live yet.
4. Untested live: docking, mining a full load with two lasers, the Section Repair Unit (parts half made), an attack by a player.
5. "Cast to a site" does not tick for a cast by the app; it is skipped 90 s after the app made one.
6. After a crash the ship is unwatched for up to about 60 s (the game keeps the control lock).
7. Test `P24_AC1_the_idle_and_start_messages...` failed once in about 20 runs (timing in the test).
8. `next` gives no amounts and no time. Other players' modules cannot be read.
9. Not built: recovery (22), sections (20), base (21), moving modules and links (19).
