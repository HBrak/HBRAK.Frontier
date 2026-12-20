# Plan for the ship (2026-12-19)

Goal (user): one ship that grows and gets more efficient. A separate anchored base for storage and big production comes only once anchoring is certain and it makes sense; the ship then mines and hauls.

## Limits that steer the plan
- **Outside: 15 of 15 modules used.** Two Leap Boosters are unlinked spares and there are two Hatches: those places could go to Cutting Lasers (asks the user: modules come off).
- **Inside: cells.** A module needs its whole box free in one Section. Big boxes decide which Section to build.
- **Connectors:** Root 02 has 4 free, Root 04 has 3, R0 has 5. Utility 01v11 has none left.
- **Power:** 3.76 MW from two Emergency Generators, 0.44 MW used at rest. The Anchor needs 3.0 MW.
- **Mass:** 2,556 t. A cast quote allowed 5,367 t. Each Utility Section 01v11 adds about 550 t.
- **Cast field:** it stands around the Cast Torches and must hold the whole ship. With Root 04 on the nose: "does not fit inside its own field", no cast. On the side of Root 02, beside the Torches: fine (both live, 2026-12-19). The second Utility Section (2026-12-19): on port 1 (nose) and port 3 of Root 02 no cast, on port 6 it fits (Torches at x -2 y 1 and x 1 y -3, level 2). The game itself moved both Torches when the Section was merged at port 3 (from x -1 y -1 and x 1 y 0, level 3; no command was sent), so read their places again after every merge; port 1 was only tried with the old places. One Torchlighter links up to 32 Cast Torches; whether more of them, spread out, make the field larger is not tested. So grow around the Torches, not in length, and ask `get_cast_quote` after every Section.
- **Collecting:** a finished item must fit in one container (now 349.8 m3 at most).

## Sections (RootFit, game build 3862672; masses are its estimates)
| Section | Cells | Connectors | Mass t | Made by |
|---|---|---|---|---|
| General R02 | 480 | 7 | 1,590 | not on our lists |
| General R01 | 296 | 4 | 1,976 | not on our lists |
| Utility 01v10 | 253 | 5 | 470 | not on our lists |
| **Utility 01v11** | 218 | 3 | 552 | Emergency Printer |
| Mobility Extension 01 | 138 | 3 | 841 | Emergency Printer |
| Utility 01v07 | 83 | 2 | 1,045 | Emergency Printer |
| Root 02 / 03 / 04 | 35 / 34 / 34 | 6 / 6 / 4 | 217 / 141 / 137 | Emergency Assembler |
| General R0 | 15 | 6 | 244 | Emergency Assembler |
| Joint 01v21 / 01v20 | 1 / 0 | 4 / 3 | 16 / 10 | Emergency Assembler |

Best room per tonne of what we can make: Utility 01v11. Cheapest extra connectors: the Joints, not another R0.

## Modules that matter (RootFit)
| Module | Box | Item m3 | Gives |
|---|---|---|---|
| Cargo Blister (inside) | 2x1x1 | 16 | 12.3 m3 |
| Launching Hold | 4x2x1 | 64 | 50.3 m3 |
| Crude Matter Hold | 3x3x4 | 288 | 262.4 m3 |
| Ore Hold | 4x4x3 | 384 | 352.9 m3 |
| Cargo Hold | 4x6x2 | 384 | 349.8 m3 (cannot be collected with our hold) |
| Printer | 4x4x1 | 128 | |
| Matter Processor | 4x4x1 | 128 | 50 runs a job instead of 25 |
| Assembler | 4x4x2 | 256 | |
| D-Reactor | 2x2x1 | 32 | 18 MW on D-Fuel |

## Where things go
- Heavy Sections close to the middle of the ship; light ones at the ends.
- Root 02: command and power. First Utility Section: flying (Leap, Engine, Shield, Fuel Bays). Second Utility Section: factory and the big holds, so their boxes stay in one piece. R0 and Root 04: Blisters and small modules.
- Keep one connector free on the outside for docking.

## Rocks (EF-Map, game table of 17 December)
- Noble: only Ingot (M-type), minor. Lampblack: Pitch moderate, many others minor. Adamant: Flint, Grist, Mire, Char, Spall, Bone, Soot, Ember, Scale, all minor.

## Steps
1. Six Blisters in the R0: +74 m3.
2. Second Utility Section 01v11. Sections are attached **only at the hidden base place, with nobody near** (user), at the port nearest the Torches. The app then asks for a cast quote; if the ship no longer fits its field, taking the Section off asks the user.
3. The full Assembler (4x4x2) in it.
4. D-Reactor, Matter Processor, Crude Matter Hold as our recipes allow; then a bigger Section.
5. Try the Anchor with both Generators on; with a good result, plan the base.

## Agreed for later (user, 2026-12-19)
- When the next large Section needs a larger cast field: at the base place, take off the two unlinked Leap Boosters and put two Cast Torches there (materials for five are aboard). First see with `get_cast_quote` whether that helps at all.
- No more Cutting Lasers for now. New Sections are attached only at the base place.

## State (2026-12-20)
- Fitted: full Assembler, Matter Processor, D-Reactor (18 MW), 18 Cargo Blisters.
- No anchored base yet: with the Anchor on this ship burns 20.5 kg D-Fuel a minute (see open-questions.md). A light base Section would draw less; not measured.
- Next candidates from the Assembler: Utility Section 01v10 (253 cells, 5 connectors; 876 Girders, 2,950 plates, 2.5 t solid), Printer (21,689 plates, 407 Signal Wiring, 203 Heating Elements).
