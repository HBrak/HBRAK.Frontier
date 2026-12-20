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

## State of the base (2026-12-19, 14:45)
- Works live: building and attaching a section, fitting modules into a chosen section, Command Pod and hatch link themselves, the second printer.
- Tested in simulation only: the flight to the hidden place and the detach (`FoundBaseJob`).
- Not built: boarding the base, moving goods between ship and base, the spare set, the base's processor, recovery after a death (22), stargates.
- Never print an item that is bigger than the hold (350 m3): it can not be collected and blocks its facility. The planner does not check this yet.
- The hidden place is chosen at 125-140 K in sunlight, 800 to 1,000 million km from the star, so that the base also cools the ship. The ship goes there when it is hot and finds no shade, but never when fleeing or while another pilot is in sight.
- Other systems (user, 2026-12-19): allowed when there is fuel for the way there, searching, mining and the way back. Read from the game that day: a cast to the nearest one takes 9,216 kg one way (the tank holds 1,998), so only the stargate is left (one jump, system ULV|L11, 0.9 % metallic against 1.0 % here: no better for Bloom). `jump` is still refused by the policy; a stargate needs no wallet, a player gate does. Check the gate's fuel for both directions with `get_deposit` first.
- Heat, measured 2026-12-19: the hull approaches (outside + 13 K) with a time constant of about 55 s; the mining lasers add nothing measurable at cool places, but about 10 K at 465 K outside (480 to 489 K, live 16:11), so the ship mines there in turns with shade; a Leap adds 3.5 K per second. So 465 K outside is workable in full sunlight (478 K), when the ship arrives cold.
- The Lagrange points of planets 1 and 2 are empty (5 of 10 looked at), and exactly on one `get_ship_state` failed with a ValueError until the next cast; the app then restarts again and again. Not looked at any more.
- Base place (2026-12-19): the user wants dead space, never on a line between two known points. The rule in HiddenPlace does that: 400 random choices against 75 known points were all at least 289 million km off every line. Casts go to coordinates, so no flight along a triangle is needed. Lagrange points refuse to be a cast target (NotACastTarget).
- The ship takes at most 15 exterior modules; the two Cargo Containers of the base do not fit until two others come off.
- Several bases (user, 2026-12-19): the first is home, the one the app works from; the user can make another one home (page, or `set home 2` in Discord). Later: a job "found another base", also in another system. It needs travel between systems (stargate) first, and the detach asks as always.
- Q17, live 2026-12-19: a detached Section without an Anchor stands still (5 readings in 35 s, 3.40 m from the ship each time, speed falling to 0). The game says of the Anchor (99419): "While powered on, the Anchor brings the Assembly to a stop and holds it fixed in place"; no place is named. It is a module of 96 m3 and has no upright spot in Exclave General Root 04; tipped spots were not tried.
- Anchor, live 2026-12-19: switching the ship's Anchor on in empty space was refused for power only: "Anchor needs 3.0 MW and the Assembly can supply at most 1.9 MW" (one Emergency Generator). So whether it holds away from a Lagrange point is still untested. A player says a detached assembly stays without an Anchor, and that others could otherwise cast it away if they can reach it; not checked by us yet.
- The ship carries 4 Leap Boosters; two have no link and stay offline ("it needs a link from an online Module"). They are spare and take exterior places.
- Visit to the base, live 2026-12-19 18:25-18:27: dock (14 s), `merge_section` (2 s, then the client hung about 40 s), `move_to_container` (3-5 s a stack, 24 m3 stored), `detach_section`. No damage, no question. Merged, the hull counts 15 of 15 exterior modules.
- The second Emergency Assembler (128 m3, 4 x 4 x 1) fits neither on the ship nor in the fitted-out Root 04. The first one is blocked by the finished Cargo Hold; the only command that clears it is `jettison_industry_items` (asks the user).
- 2026-12-19 18:32: the user let the stuck Cargo Hold be jettisoned (`jettison_industry_items`); the Emergency Assembler is free. The can stands beside the base, expires by itself, and needs one container with 384 m3 free to be picked up.
- Exclave General Section R0 (242 t) is small inside: 15 places for a one-cell module, one for a Printer, none for a 4 x 4 Assembler, Leap, Engine or Cargo Hold. The Utility Section 01v11 has the big room. Weight says nothing about room.
- The Anchor (2 x 2 x 3 cells) stood in the only 4 x 4 place: laid on its side (`tip_y` 90 at 0,-5, level 2, rotation 90) it clears level 3 of the Utility Section. The app's own room finder never moves the Anchor and never tips a module.
- The Emergency Printer lists Utility Section 01v11 (332: 1,041 Girders, 2,886 plates, 2.3 t solid) and 01v07 (328: 2,028 Girders, 2,894 plates). Not made yet. Idea of the user (2026-12-19): several of them on the free connectors of the R0 at the base. Open: how many connectors a new one has, and whether the base can power what goes inside.
- A cast takes along what stands right beside the ship, also when it is not docked: the first cast from 24 m carried the base 974,743 Mm to the mining place (2026-12-19), and the same way brought it home. The pilot now moves 3 km clear of own ships before any cast, except in an escape.
- `dock` with `ship_port` and `target_port` works: the base was put on the side of Root 02 that way (2026-12-19).
- The base's fuel bay was at 0 kg: a detached part has no power of its own without fuel (user, 2026-12-19).
- Anchor, live 2026-12-20 (D-Reactor online, ship with 5 Sections, empty space, not at a Lagrange point): it comes online and draws 6.39 MW. The whole ship then burns 20.5 kg D-Fuel a minute instead of 1.6, so a full tank (2,490 kg) lasts about 2 hours. Its draw rises with the mass of the ship (3.0 MW on 2026-12-19, 6.4 MW now). The ship already stood still, so this shows that it switches on anywhere, not how well it holds. A detached Section stands still without an Anchor.
- Base tank, live 2026-12-20: at two merges (07:52, 08:01) the fuel in the base's Fuel Bay was gone within seconds (214 and 488 kg) and turned up in no tank, online or offline, nor in the cargo. At the next two (08:27, 08:40) it stayed (69 of 70 and 477 of 479 kg). What differs is not known: the first two were on a port of Root 02, the last two on the factory Section. Keep watching; the big stock stays cargo.
- C-Fuel in a Fuel Bay: 18,730 kg against 499 kg D-Fuel (RootFit). Would keep the base's Anchor on for days. Needs Crude Matter; not tried. Can a bay with D-Fuel left in it take C-Fuel? Not known.
- Crude Matter, read in the game 2026-12-20: the Crude Matter Extractor (recipe 102) mines a Crude Rift, 2.7 m3 each 3 s from 35 km, and takes only a "Rift Mining Lens" (C-Lens). No recipe we know makes that lens. The own Network Relay (recipe 348) sells lenses for EVE tokens: money, so the user's own step, never the app's. A roaming trader may sell some; not seen. 30 Crude Matter (1.35 m3) give 24,360 kg of C-Fuel and as much C-Salt. Two Crude Rifts are known in the home system.
- Heat, live 2026-12-20: without the factory Section the ship heats much faster. At 465 K outside it ran to 537 K; the pilot is hurt above 500 K (26 points in about 8 minutes), the hull is not. The way out failed because pilots in sight ruled the base out, the cool cast was broken off above 510 K, and shade was searched for first. Now: leave at 470 K, shade only while below 478 K, no work in the sun above 440 K. Casts from one spot all quoted a chance of 0 except to a few sites: never commit without reading the chance.
- Landing error of a cast (quotes): about 160 km after 975 million km, about 10 m after 1,500 km. So a short hop can land in the shade of a rock.
- The way to a C-Lens (told by a tribe member, 2026-12-20; not tried): Feral Data goes into the own Network Relay, is sold there for LUX, LUX is swapped for EVE tokens in the wallet, and the Relay sells the lens for EVE tokens. Selling, swapping and buying are the user's own steps. The Relay is fitted in the Assembly (2x2x2) and needs a linked Transmitter on the hull.
