# From starter ship to base: what Cycle 8 requires

Derived on 2026-12-17 from the installed client's data tables (build 3856649) and the live API. Tables are exported to `data/static/` (git-ignored, not for redistribution).
**The live game wins** over this file. Corrected on 2026-12-17 after the play session; the tiers with quantities are in [tiers-cycle8.md](tiers-cycle8.md). Read-only data tables only: no client code was unpacked or decompiled.

## Machines and recipes (262 recipes in the tables; 6 facilities)
| Facility | Recipes | Where it comes from |
|---|---|---|
| Emergency Printer / Emergency Processor | 75 / 24 | fitted on the starter ship |
| Assembler | 93 | Emergency Printer, recipe 312 |
| Printer, Matter Processor | 71 / 26 | Assembler, recipes 109 and 110 |
| Nursery | 5 | Assembler, recipe 313 (Shells) |

Built in the Assembler: Anchor (345), Ore Hold (335), D-Reactor (333), C-Reactor (334), Crude Matter Hold (336), Torch Ejector (318), Docking Exchange Storage (354), Network Relay (348), Material Analyzer (350) and most sections.

## The starter tutorial gives the first propulsion away
Objective chain: fly to the marker; **dock and resupply** (take Leap and Boosters from the dock, refuel, undock); install them; **dock and take the Gravity Sensor**;
then cut and refine debris, print a Directional Scanner; **take a Displacement Shield**; leave through the Slingshot; cast a short hop; build a shelter.
Solo (Wilderness) start: fly to an asteroid, mine it, refine it, **print** boosters and the Leap, install, leap.
What each dock really offers is decided by the server: read `list_dock_hold`. The Wilderness Supply Dock offered a Displacement Shield and an Anchor (99419), and free D-Fuel.

## Raw cost of the key items
Volumes are solid m3 of material. "Metal" = Nickel-iron, Copper, Tetrataenite or Platinoids. "Trace" = under 1 kg of Silica, Copper and similar.
| Item | Needs, all the way down |
|---|---|
| Leap Booster | 361 kg metal, 296 kg Carbon/Silica/SiC/Chromite, plates |
| Leap | 11,352 kg conductor metal, 4,800 kg hot-strength material, 3 m3 dielectric (Feldspar, Olivine, ...), plates, trace |
| Thruster | 238 kg refractory, 67 kg Organics, 28 kg glass former, 28 kg Coolant Gel, plates |
| Propulsion Engine R10 | 53,474 kg of ONE refractory material, **10 Catalytic Dust: no recipe makes it** |
| Cargo Hold | 7,647 kg Silica or Feldspar, 389 plates |
| Assembler | 10,320 kg signal metal, 31,590 kg Carbon/SiC/Platinoids, 20,000 kg wear-resistant material, about 16 m3 metal + 5 m3 rock for plates, trace |
| Torchlighter | 464 kg metal, plates, trace, 0.012 m3 Resonance (Silica, Feldspar, Salts) |
| Cast Torch | 206 kg metal, plates, trace, **0.002 m3 C-Salt (about 4 kg)** |
| Anchor | 4,128 kg metal, 8.5 m3 structural metal, **1,000 kg C-Salt**, trace |
| D-Reactor | 47,678 kg conductor metal, 24,347 kg magnetic metal, about 13 m3 for plates |

**C-Salt** is needed in grams for casting and in bulk only for a printed Anchor. The first 9 kg came from a freighter wreck (2 Cast Torches), and the first Anchor was free. In bulk it comes only from Crude Matter (recipe 298: 30 units give 24,360 kg each of C-Fuel, C-Salt and Brine), so one good rift trip supplies both.
That needs a Crude Matter Extractor (recipe 102, Emergency Printer) and a C-Lens, **which no recipe makes**: the Network Relay can buy lenses, which needs the wallet scope, so it is the user's step.

## Densities (kg/m3): cargo need is now predictable
Organics 1100, Water 998, Carbon Dioxide 1178, Light Volatiles 720, Carbon 2260, Silica 2650, Feldspar 2700, Serpentine 2700, Olivine 3300, Pyroxene 3300, Silicon carbide 3210, Chromite-spinel 4400,
Iron sulfide 4720, Magnetite 5200, Schreibersite 7100, Nickel-iron 7900, Tetrataenite 8290, Copper 8960, Platinoids 18550, Salts 2500, C-Salt 2000, Brine 1200, D-Fuel 800, C-Fuel 30000.

## Gaps found
1. **Printed modules are bigger than the hold.** As items: Leap 96 m3, Leap Booster 11.1, Thruster 4.7, Anchor 96 (type 99419) or 12 (99000), Assembler 256, Cargo Hold and Ore Hold 384; the Creche hold is 12.3 m3, the Wilderness hold 349.8 m3, where everything but the Cargo and Ore Hold fits.
   `install_module` takes an item id from cargo, and `collect_output` mints into cargo or a container in reach. 0.8.1.0 lets the game window install straight from a job; no API command for that is described. Experiment: collect into a container in reach, then install from there.
2. Two types are called "Anchor" (99000, 99419) and two "Docking Clamp": tier files must name the `type_id`.
3. Catalytic Dust and C-Lens have no recipe: loot or trade.
4. Heat: overheating starts at 500 K (`get_temperature`). Shadow cools; see spec 13.
5. A material fits an input by the quality of the stack, not only by its type: these tables are necessary, not sufficient.
