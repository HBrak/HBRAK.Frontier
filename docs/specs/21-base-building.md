# 21 Base: a second, anchored assembly  (outline, finalise before M7; facts of 2026-12-17 added)

**Purpose.** Found, fit and supply the base. The base is **not** built from structures: it is a second assembly of the player, held in place by an Anchor module, with its own blueprint (`base`), storage and big machines.
**Project:** Automation `Jobs`. **Depends on:** 10, 13, 17, 19, 20. **Scopes:** `ship`, `nav`, `cargo`. No `wallet`, no `build`.

## Why not structures
`list_build_options` (live, Cycle 8) offers the Network Node with `buildable: false` ("the server refuses this structure (NotAStructure)"). Buildable are only SEER, HARBINGER and RAINMAKER I/II, 2400 Building Foam each. They are no base parts and are not used.

## How a second assembly can come about, per catalog
| Way | Catalog | Assessment |
|---|---|---|
| A. Detach | `detach_section`: the part beyond the joint leaves as its own Assembly **with its modules and their cargo**; without `confirm` it only lists what would leave | Proposed: build and test the base part on the ship, then detach it |
| B. Jettison a new section | `jettison_section`: a finished section goes adrift beside the ship as its own Assembly | It has no modules, so it must be boarded or merged to fit it; unclear |
| C. Shelter | `launch_item`: a Shelter unpacks into a small Assembly in about 20 s | Where a Shelter comes from is unknown |

| D. Anchor a whole ship | an Anchor is fitted on the ship itself; another ship is needed to fly on | Cheapest test: switch the Anchor on at the quiet site and look. A second ship comes only from way A or C |

Boarding: `board_ship {ball_id}` works on an empty ship within 6,550 m; the old one stays where it is. It needs a hatch linked to the command module (`CantBoardNoHatch`). All reads (`list_modules`, `list_cargo`, `list_industry`, ...) describe the ship the pilot is aboard.
Transfers: while docked, modules and cargo of the other assembly are not listed by any command found. `get_merge_preview` and `merge_section` join them again.

## Rules
0. **Site.** Only a place recorded quiet (15, quiet check): no player ship, also no empty one, and no NPC ship within 50 km in 3 reads over 5 minutes, read from inside. Cast there first, check again, then anchor. The field visited in the session had good ore and 8 player ships within 20 km: not a base site.
1. Proposed order for way A: the `base` blueprint is first added to the ship as sections and modules (20, 19) including command module, linked hatch, generator, fuel, storage, machines and Anchor; then fly to the place the user chose; then detach; then board it and switch the Anchor on; then board the ship again.
2. Detaching, jettisoning, merging and boarding **always ask**. The detach question shows `sections_leaving`, `modules_leaving`, `groups_lost` and `links_cut` from the call without `confirm`.
3. The app remembers the base as a `RememberedAssembly` in `data/assets.json` (22), written right after the Anchor is on and again after each visit.
4. Never leave the pilot without a ship that can fly: check the remaining ship's blueprint before detaching.

## Unknown, settle before finalising
- **Answered:** the Anchor is type 99419, group Propulsion, 96 m3. One came free from the Supply Dock; otherwise recipe 345 in an Assembler (1,000 kg C-Salt). It is switched with `set_module_online` and comes **online by itself** when fitted (19).
- What an online Anchor does: does the ship stop moving, what does it cost, is it refused near rocks, stations or other ships? Test at the quiet site, with the user watching (Q17).
- Whether production at the base goes on without the pilot. The patch notes say assemblies keep running, but `industry_job_ready` says a job was seen ending early "when the pilot boarded another ship". This decides what a base is worth.
- How goods move between ship and base: docked, through boarding, or only by merging.
- Whether `list_my_structures` or any other read shows an own assembly from a distance.

## Acceptance criteria (finalise later)
1. Nothing is detached, jettisoned or boarded without a yes showing what leaves. 2. If the remaining ship would lose `can_fly`, the detach is refused before asking. 3. `build_structure` and wallet commands are never sent. 4. Needs for role `base` are never carried out on the ship role, except rule 1's preparation.

## Goal set by the user (2026-12-19)
1. **Hidden place.** Empty space that others hardly find: no listed site, no signal cluster, no rock within 1,000 km, far from the straight lines between sites, below 350 K and not deep in a shadow that moves. A cast costs about 60 kg at any distance and two Cast Torches land within 10 m, so distance is no argument. The position is kept only in `data/` (private), never in messages or docs.
2. **Base of operations.** Storage, Assembler, printer, processor, fuel. The ship does mining and hauling only.
3. **Spare set.** The base keeps everything that rebuilds the ship to its present fit after a loss: 2 Cast Torches, Torchlighter, Leap, 2 Boosters, 2 Thrusters, 2 Cutting Lasers, lenses, Displacement Shield, Anchor, repair unit, 2 Inoculations, 1,000 kg D-Fuel, plates, wiring, Control Frames and C-Salt for another set. The list follows the ship: what is fitted and not in the spare set is a need.
4. After a death (22): respawn, power up, get the Leap, cast to the base, fit the spare set.
Unknown: can others see an anchored assembly from far (EM signature of the Generator), and does it stay when the pilot logs out? Test with a small section before anything valuable is left there.
5. **Defence, only if it can be controlled.** Never against members of the user's tribe; else only players who were aggressive first (`TribeRoster.IsAggressor`). Nothing is built or armed before it is proven that the target rule can be set that way. Today nothing can be built for it: SEER, HARBINGER and RAINMAKER are monuments without weapons, and no turret module is printable. Hiding comes first.
