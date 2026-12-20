# The tiers, from reality (Cycle 8)

Contents of `config/tiers/*.yaml` (**M1 change C6**: replace the eight files by these eleven). Format and rules: [17](specs/17-tiers-and-blueprints.md). Quantities come from the live recipes, runs rounded up; "live" = done in the session of 2026-12-17.
Written for the Wilderness start; what differs for the Creche is in the last column.

| # | File / id | Does | Milestone | Keep | Creche start |
|---|---|---|---|---|---|
| 1 | `01-power-up` | main power; the rest follows by itself in 4 s; lens loads | `powered`, both `facility`, `can_mine` | `powered`, `module_fitted` group Power Generator | same; generator first if modules stay off |
| 2 | `02-get-moving` | nothing: 2 Thrusters and an Engine are fitted, 78 m/s | `can_fly` | `can_fly` | no thrust seen: the user is asked (dock, merge, or respawn in the Wilderness) |
| 3 | `03-leap` | shade, 12 Bloom, print and fit 2 Leap Boosters | `can_leap` | `module_fitted` Leap Booster | dock first: it hands out the Leap and the Boosters (game data, not seen live) |
| 4 | `04-leave-start` | nothing: not in a start cloud | `left_start` | `left_start` | errand `slingshot` |
| 5 | `05-ore-and-fuel` | errands `dock_supply`, `slingshot`, `scout`; fuel from Bitumen | D-Fuel 1000, a known source of fuel ore and of Feldspar ore | `module_fitted` Extractor group, both Emergency machines | Bitumen only: a Bloom chunk (12 m3) does not fit beside the cargo |
| 6 | `06-more-room` | nothing: hold 349.8 m3 | `cargo_capacity` 300 | same | ends here for now, see below |
| 7 | `07-casting` | errands `loot_container`, `cut_debris`; Torchlighter, Cast Torch | `can_cast` | `module_fitted` Torchlighter, role any | - |
| 8 | `08-scout` | hop from cluster to cluster; find the Assembler's ores and a quiet site | three sources known and `quiet_site` | `module_fitted` Cast Torch, role any | - |
| 9 | `09-assembler` | the Assembler, then a second Cutting Laser | `facility` Assembler | `module_fitted` Assembler, role any | - |
| 10 | `10-base` | the anchored base at the quiet site (21) | `assembly` base complete | `assembly` base | - |
| 11 | `11-ship-expansion-1` | second Emergency Assembler (the first is blocked) | 2 fitted | `assembly` base | - |
| 12 | `12-ship-expansion-2` | a second Utility Section on the ship | 2 on the ship | the same | - |
| 13 | `13-ship-expansion-3` | the full Assembler | 1 fitted | `assembly` base | - |
| 14 | `14-ship-expansion-4` | six Cargo Blisters in the R0 | 6 fitted | the same | - |
| 15 | `15-ship-expansion-5` | the Matter Processor | 1 fitted | the same | - |
| 16 | `16-ship-expansion-6` | the D-Reactor (18 MW) | 1 fitted | the same | - |
| 17 | `17-ship-expansion-7` | twelve more Cargo Blisters | 18 fitted | the same | - |
| 18 | `18-base-2` | a Utility Section 01v10 on the base | section present | the same | - |
| 19 | `19-base-3` | 20 Cargo Blisters in it | 38 fitted in all | the same | - |
| 20 | `20-relay` | the Network Relay in the base: the ship brings the parts, the base makes it; sells the C-Lens, buys Feral Data (wallet steps: user only) | `module_fitted` Network Relay, Transmitter | `assembly` base | - |
| 21 | `21-maintain` | upkeep | none | `assembly` base | - |

A tier is left when its milestone holds **and** none of its errands is still open (17).

## Quantities
| Item | Runs (recipe) | Raw material | Ore | Print time |
|---|---|---|---|---|
| 2 Leap Boosters (live) | Conductor Winding 1 (66), Booster 2 (343); 80 plates and 592 kg Silicon carbide are in the starting cargo | 1,032 kg Nickel-iron | 1 Bloom; one chunk is 12 | 40 s |
| Fuel (live: half of it) | Oxidiser 1 (73), Field Fuel 11 (300) = 2,074 kg D-Fuel | 1,125 kg Water, 1,100 kg Organics | 12 Bitumen = 2 chunks | 164 s |
| Thermal Salve x 5 | Coolant Gel 1 (63), Salve 5 (121) | 2.9 kg Water, 0.25 kg Feldspar or Silica, 5.2 kg Organics | leftovers | 110 s |
| Torchlighter + Cast Torch (live) | plates 5 (69), Signal Wiring 1 (65), Conductor Winding 1 (66) or leftovers, 316, 315 | 0.85 m3 = 6,730 kg Nickel-iron, 0.28 m3 rock, 2,064 kg metal, 35 kg fitting Feldspar, **4 kg C-Salt** | 2 Bloom, 1 Inkstone | 152 s |
| 13 Control Frames for them | 7 from the freighter wreck; 3 per 10 Debris (158); 3 per Control Board (198), each from 1 Logic Die (197) | grams | - | 135 s per 3 |
| Homeostatic Inoculation | Scavenger Catalyst 1 (64), 1 (122) | 0.63 kg C-Salt | - | 40 s |
| **Assembler** (312) | plates 84, Girder 10 (301), Signal Wiring 10, Heating Element 30 (68), Control Board 6, Logic Die 6 | 136,900 kg Nickel-iron; 37,600 kg Olivine (20,000 heat and wear, the rest as plate rock); **31,590 kg Carbon, Silicon carbide or Platinoids** | 21 Bloom; 28 Inkstone (or 15 Peridotite, 25 Fieldstone); 37 Lampblack, 30 Adamant or 22 Noble | 38 min |
| second Cutting Laser | Optic 1, Laser Beam Head 1, plates 1 | 3,170 kg Nickel-iron, about 1,100 kg Olivine or Feldspar | leftovers | 2 min |

Notes
- **Best ore for the Assembler: Noble.** 22 Noble give the 31,590 kg of Platinoids and 123,000 kg of Nickel-iron; only 3 Bloom are missing then. No rock type that gives Noble, Adamant or Lampblack is known yet.
- Each Heating Element run needs 1,053 kg of one material, but the 30 runs may be split over jobs with different materials.
- The finished Assembler is 256 m3 as an item: refine all ore first and have at least 256 m3 free, that is at most 93 m3 used, before starting recipe 312. Whether it fits beside the Shield and the Anchor inside the hull is unknown (Q21).
- Production runs while the ship flies, so most of the 38 minutes cost nothing. Mining takes 6-9 s per chunk.
- The first Anchor came free from the Supply Dock, as did the Displacement Shield; the first C-Salt (9 kg) from the freighter wreck at the Slingshot's end. 9 kg are 2 Cast Torches and 1 Inoculation.

## Files
Only the fields that differ from the defaults (`enter: []`, `stock: []`, `limits` all). Titles and `help` texts in plain English; keep those of today where the tier stays.
```yaml
# 01-power-up, 02-get-moving: as today
# 03-leap
blueprints: { ship: { modules: [ { item: Leap, count: 1, online: true }, { item: Leap Booster, count: 2, online: true } ] } }
errands: [ { name: dock_supply, optional: true, done_when: [ { check: can_leap } ] } ]
milestone: [ { check: can_leap } ]
keep: [ { check: module_fitted, item: Leap Booster } ]
# 04-leave-start
errands: [ { name: slingshot, optional: false, done_when: [ { check: left_start } ] } ]
# 05-ore-and-fuel
stock:
  - { id: oxidiser, item: Oxidiser, measure: cargo, minimum: 20, target: 100, priority: 10 }
  - { id: salve, item: Thermal Salve, measure: cargo, minimum: 2, target: 5, priority: 20 }
blueprints: { ship: { modules: [ { item: Displacement Shield, count: 1 }, { item: { name: Anchor, type_id: 99419 }, count: 1 } ] } }
errands:
  - { name: dock_supply, optional: true, done_when: [ { check: module_fitted, item: Displacement Shield } ] }
  - { name: slingshot, optional: true, done_when: [ { check: can_cast } ] }
  - { name: scout, optional: false, done_when: [ { check: source_known, any_of: [Bitumen, Floe] }, { check: source_known, any_of: [Inkstone, Fieldstone, Clinker, Basalt] } ] }
milestone: [ { check: can_mine }, { check: stock, item: D-Fuel, at_least: 1000, measure: tank_and_cargo }, { check: source_known, any_of: [Bitumen, Floe] } ]
# 06-more-room
milestone: [ { check: cargo_capacity, at_least: 300 } ]
keep: [ { check: cargo_capacity, at_least: 300 } ]
# 07-casting
stock: [ { id: inoculation, item: Homeostatic Inoculation, measure: cargo, minimum: 1, target: 2, priority: 60 } ]
blueprints: { ship: { modules: [ { item: Torchlighter, count: 1, online: true }, { item: Cast Torch, count: 1, online: true } ] } }
errands:
  - { name: loot_container, optional: true, done_when: [ { check: module_fitted, item: Cast Torch } ] }
  - { name: cut_debris, pieces: 10, optional: true, done_when: [ { check: module_fitted, item: Torchlighter } ] }
milestone: [ { check: can_cast } ]
keep: [ { check: module_fitted, item: Torchlighter, role: any } ]
# 08-scout
errands: [ { name: scout, optional: false, done_when: <the milestone> } ]
milestone: [ { check: source_known, any_of: [Noble, Adamant, Lampblack] }, { check: source_known, any_of: [Bloom, Noble] }, { check: source_known, any_of: [Inkstone, Fieldstone, Peridotite] }, { check: quiet_site } ]
keep: [ { check: module_fitted, item: Cast Torch, role: any } ]
# 09-assembler
blueprints: { ship: { modules: [ { item: Assembler, count: 1, online: true }, { item: Cutting Laser, count: 2, online: true } ] } }
milestone: [ { check: facility, item: Assembler } ]
keep: [ { check: module_fitted, item: Assembler, role: any } ]
# 10-base: as 07-base today, without the Anchor's price: the Anchor fitted in tier 5 is used
# 21-maintain: as 08-maintain today
```
A module in a ship blueprint without `online: true` is left as it is, except the Anchor, which is kept **off** (19).
If the dock has no Shield, it is printed (342: 970 plates, 16 Sensor Proof Mass, 5 kg Brine). The Anchor can only be made in an Assembler (345, 1,000 kg C-Salt): without it tier 5 goes on, and tier 10 asks for it.

## The Creche start
It works up to tier 5: power, then whatever the Creche docks give, leaving by the Slingshot, Bitumen for fuel in a 12.3 m3 hold. It then stops at `more-room`: a printed Cargo Hold is a 384 m3 item and cannot be collected into that hold.
The help text says so and offers the two ways on: merge a section with a Cargo Hold by hand, or start in the Wilderness, whose ship already has everything up to tier 6.

## After a death with a base
See [22](specs/22-owned-assets-and-recovery.md): tiers 1-3 (and 5, 7 if the base is far) give mobility, then `return_to_base`; the tiers with `role: any` then count what stands on the base.
