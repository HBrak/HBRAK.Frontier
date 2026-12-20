# Plan for the base and the ship's kits (2026-12-20)

Idea (user): the base is a collection of exchangeable modules for the ship. Dock, fit the mining kit, go mining. Next to that: much storage, spare parts, big crafts, fuel.

Sizes and fuel figures are from RootFit (game build 3862672), costs from our own recipe lists of today. **Live** = seen in our game; everything else still has to be proven.

## How a kit is swapped
A kit is one Section with its modules inside and outside, its "pack". It is swapped whole, not module by module.

- **Take:** the pack hangs on the base. The ship docks at the pack's other port, merges, and lets go at the joint between pack and base.
- **Bring back:** the ship docks the base at the pack's free port, merges, and lets go at the joint between ship and pack.
- So a pack needs **two ports**. Utility 01v09 and 01v05 have them; 01v01, 01v02, 01v03, 01v06 and 01v08 have one and are no use as packs.
- **No Fuel Bay in a pack:** at two of four merges the base's own tank was empty seconds later (live: 214 and 488 kg); why is not known.
- 15 modules outside per ship, all 15 in use. The core has to give places up: the two unlinked Leap Boosters first.
- After each swap: cast quote, power, links. No quote = the pack goes back.

## The core: always on the ship
Root 02, the first Utility 01v11 (Leap, Engine, Shield, Fuel Bays, Repair Unit), R0 with Blisters; Emergency Printer, Processor and two Emergency Assemblers for quick crafts and emergency fuel.
Without the factory Section one Emergency Generator (1.88 MW) is left for about 0.5 MW of load.

## The packs
Section: Utility 01v09 (66 cells, 2 ports, 264 t; 495 Girders, 1,501 plates = about 236 t Nickel-iron).

| Pack | Inside (cells) | Outside | What it gives | Open |
|---|---|---|---|---|
| **Mining** | 20 Cargo Blisters (40), Handling Room (2), M-Lens Rack (3) | 2 Cutting Lasers | +246 m3, 4 lasers in all | do the boxes fit |
| **Fuel** | Blisters, Handling Room (2) | 1 Crude Matter Extractor | Crude Matter for C-Fuel | where Crude Matter is; which container takes it |
| **Hauling** | 30 Cargo Blisters (60) | - | +369 m3 | - |

The fighting pack is dropped for now (user, 2026-12-20). The app never starts a fight: it flees.

## The base
| Part | What | State |
|---|---|---|
| Heart | Root 04: Pod, Emergency Generator, Emergency Printer, Fuel Bay | stands, works alone (live: 59 of 59 runs) |
| Factory | Utility 01v11: Assembler, Matter Processor, D-Reactor, 8 Blisters, the Anchor | handed over 2026-12-20, live; Anchor on since 08:46 |
| Hub and storage | Utility 01v10: 253 cells, 5 ports (876 Girders, 2,950 plates = about 421 t Nickel-iron), first 20 Blisters | tiers 18 and 19 |
| More ports | Joint 01v21: 4 ports for 30 Girders and 121 plates | one per two packs |
| Printer | 21,689 plates, 407 Signal Wiring, 203 Heating Elements | later; see Engines |

## Power and fuel of the base
- The Anchor draws with the mass it holds: 3.0 MW at about 2,550 t, 6.4 MW at about 4,420 t (live). For a base of about 800 t that suggests roughly 1.2 MW. **To be measured.**
- D-Fuel: 499 kg in a bay, so only **about 2 hours** of Anchor for each bay.
- C-Fuel: 18,730 kg in the same bay. The Emergency Generator burns it: **about 2 to 3 days**. The C-Reactor (54 MW) uses it better: **about a week**. One run makes 24,360 kg from 30 Crude Matter in 3 s.
- So the Anchor stays on for good once there is C-Fuel. Until then the base stands still without it (live), and the D-Fuel stock is kept as cargo.

## Engines
R25: 4x3x2 cells, 192 m3, twice the thrust budget and 4 Thrusters instead of 2. R50: 4x4x2, 256 m3, three times, 6 Thrusters. Both also need more places outside. Their "Chambers" are on none of our three recipe lists; the full Printer may have them. Distance is covered by casting, so the engine comes after storage and C-Fuel.

## Order
The aim (user, 2026-12-20): a bigger, better ship, and the spare parts to go on from the same level after a death.
1. Done: factory Section and Anchor to the base. Open: measure the Anchor's fuel.
2. Storage: Utility 01v10 on the base, 20 Blisters (tiers 18 and 19).
3. Network Relay with a Transmitter (tier 20). Then read its prices: what Feral Data pays, what a C-Lens costs.
4. With a lens (the user sells, swaps and buys): Crude Matter Extractor, Crude Matter, C-Fuel: Anchor on for good.
5. Spare set: what the ship has, made one by one and kept in the base.
6. Mining pack, then the bigger ship. Printer: look for the engine's Chambers on its list.
