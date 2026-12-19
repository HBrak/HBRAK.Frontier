# 19 Module fitting

**Purpose.** Carry out `InstallModule` and `LinkModule` needs of the blueprint. **Project:** Automation `Jobs`. **Depends on:** 04, 07, 14 (power), 17. **Scope:** `ship`.

## Public interface
```csharp
public interface IFittingJob : INeedHandler, IInterruptible { }   // INeedHandler: see 14
public static class SpotChooser { public static IReadOnlyList<FitSpot> Rank(string typeName, IReadOnlyList<FitSpot> spots, IReadOnlyList<ModuleState> fitted, FitContext c); }   // pure
```
Fitting runs only while no flying job runs. `SnapshotMapper` must read `placement` (`section_id`, `x`, `y`, `level`, `facing` or `rotation`) from `list_modules` for this unit.

## Install
1. Interior or exterior: try `list_fit_spots {item_id}`; on `not_an_interior_module` use `list_exterior_spots {item_id}`; `not_an_exterior_module` too: ask the user (a Docking Clamp has no listed spot). Both return at most 60 of `count`: **page with `offset`** (476 anchors live).
2. No spot: `why`. `hull_limit`: impossible on this hull. `too_big`: ask. `only_tipped`: again with `tipped:true`. `no_room`: see 4.
3. **Plan all interior modules of the tier that are in cargo before installing the first.** Read the spots of each. Install the one with the fewest spots first, at the spot whose `x`, `y` is farthest from all spots of the others. (Live both Shield and Anchor had 6 spots; the first listed spot of the Shield, level 2 at (-1, -4), stood over all of the Anchor's at level 1, y -4 to -2. The Shield's spot (-2, 0, level 4) left them free.)
4. `no_room`: for each module the app installed this session, newest first, try `move_module {module_id, section_id, x, y, level, rotation}` to another of its spots (`list_fit_spots` accepts a fitted `module_id`), then ask for the spots again. At most 3 moves; then ask the user. Modules the app did not install are never moved.
5. Install with the values copied from the spot: `install_module {item_id, section_id, x, y, level, rotation}` (plus `tip_x`, `tip_y`) or `install_exterior_module {item_id, section_id, x, y, level, facing, quarter_turns}`.
6. **Pending is normal**: `fitted:false, pending:true` came back and the module was there 3 s later. Poll `list_modules` up to 30 s for one more module of the type. Never repeat the call within that time; repeat once only if it is still missing and still in cargo. `no_fit` right after another install: read the spots again, they have changed.
7. After each install read cargo and spots anew; a stack keeps its `item_id` while it shrinks.
Installing sends any fitting change the user has drafted in the game window, and leaves a dock. Say so before the first install of a session.

## Where it goes
| Type | Rule |
|---|---|
| Leap Booster, Thruster, Engine | only spots with the `facing` of the Thrusters already fitted (live `y-`), nearest to them. Offline reason `misaligned`: report |
| Cutting Laser | facing sideways, farthest from the other exterior modules |
| **Cast Torch** | needs a free field: on the nose the quote said "Your ship does not fit inside its own field"; `up`, mid-hull, highest level of the command section worked. Order: facing `up` nearest the middle of the hull, then `down`, then the sides; never the nose first |
| others | root section first, then lowest level, then smallest x, y, rotation; skip sections whose load would pass `limit_t` |

**Torch check**: with Torchlighter and Torch online ask `get_cast_quote {target_id:0, distance:1500000}`. `castable` false although `settle_left_s` is 0, `fuel_short`, `over_capacity`, `no_generator` are false and `temperature_k` is below `heat_limit_k`: wrong spot. `uninstall_module {module_id}` (this Torch only, installed by the app), wait until it is back in cargo, next candidate; at most 4, then ask the user.

## The Anchor
**A fitted Anchor comes online by itself.** After installing type 99419 or 99000, poll `list_modules` every second and send `set_module_online {online:false}` until it reads offline (10 s at most, then alert and forbid all flight). `EnsurePowerAsync` does the same after power-on. No Leap, fly or hop starts while an Anchor is online. Only spec 21 switches it on.

## Link, online and charge
Boosters stay offline with "Held back: a Module it is linked from is not online" until the Leap is online: that is no fault of the spot.
`list_module_links`: links are made at install. Act only if `offline_because` names a missing link or `link_to` is not met: `link_modules {source_id, target_id}`; `full`: ask, never `swap_off`.
Switching on and loading is done by 14. Not enough power: blocked "needs a generator", with `power_load` and `power_output`.

## Approval
A blueprint entry approves installing, moving the app's own modules, linking, switching on and loading. Uninstalling is limited to the Torch check.

## Acceptance criteria
1. A module in cargo that is in the blueprint is installed once at a listed spot and verified; one not in the blueprint never.
2. `pending:true`, module visible after 5 s: one install call, Done. Unknown outcome with the module fitted: the same.
3. Two Boosters and 224 spots on four pages, 18 of them facing `y-`: both go to `y-` spots, the second after a new read.
4. The live spot lists of Shield and Anchor: the Shield goes to x -2 or -1, y 0, level 4, and both are installed without a move. If the Shield already stands at (-1, -4): one `move_module`, then the Anchor.
5. Anchor installed and online after 1 s: switched off; if it stays online, `IPilot` refuses to move.
6. Torch quote not castable at the first spot: uninstalled, second spot, castable, Done. Not castable because of fuel: nothing is uninstalled.
7. `hull_limit` and `no_room` give different messages. No `uninstall_module` for any other module.

## Built 2026-12-19
`Jobs/FittingJob.cs`: install with `SpotChooser`, pending handling and Anchor off. A second Cast Torch goes on the side of the first, same facing, apart. Not built: planning several interior modules together (3), `move_module` (4), the Torch quote check and uninstalling.
