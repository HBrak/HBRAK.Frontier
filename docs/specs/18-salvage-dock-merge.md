# 18 Docking, salvage and merging

**Purpose.** Get items that others left: Supply Dock hold and fuel, NPC containers and wrecks, debris; later loose sections. **Project:** Automation `Jobs`. **Depends on:** 04, 07, 10 (A and B), 13, 14, 16 (cutting), 17, 19 (clamp).
**Scopes:** `nav` (dock, fly), `cargo` (take, loot), `ship` (clamp, fuel, merge). Final except for merging, which has no live evidence yet.

## Public interface
```csharp
public interface ISalvageJob : IInterruptible, INeedHandler      // errands loot_container and cut_debris (17)
    { Task<JobReport> LootAsync(long ballId, IReadOnlyDictionary<int,double> wanted, CancellationToken ct); }
public interface IDockJob : IInterruptible, INeedHandler         // errand dock_supply
    { Task<JobReport> DockAsync(long ballId, CancellationToken ct); Task<JobReport> TakeFromDockAsync(IReadOnlyDictionary<int,double> wanted, CancellationToken ct); Task<JobReport> UndockAsync(CancellationToken ct); Task<JobReport> MergeDockedAsync(CancellationToken ct); }
public static class SalvageRules { public static bool MayLoot(int groupId, int categoryId, long? ownerId, out string why); }   // pure
```

## Whose is it
Read from `list_nearby`. **Everything not listed here is left alone.**
| Object | `group_name` (id) | `category_name` (id) | `owner_id` | Allowed |
|---|---|---|---|---|
| Freighter Wreck, Inoculation Supply Locker, Insulated Tank | `Spawn Container` (306) | Entity (11) | 1000442, 500021 | loot |
| Salvageable Debris, Salvageable Cargo Debris | `Cuttable Container Debris` (5133) | Asteroid (25) | 500021 | cut (16) |
| pieces this app just cut | `Salvage` (4890) | Commodity (17) | 1 | take |
| **Assembly Wreck: a player's wreck** | `Modular` (5128) | Ship (6) | **1** | **never** |
| Assembly, parked ships | `Modular` | Ship | 1, 0 or a character | never |
`owner_id` 1 does not mean "nobody": a player's wreck shows it. So `MayLoot` is true only for group 306 **and** category 11 **and** an NPC owner (500000-599999 or 1000000-1999999). Names are not used.

## Loot
1. Candidates in `list_nearby {distance:100000, skip_category_ids:[2,25]}` that pass `MayLoot` and are not marked `emptied`. `IPilot.GoAsync` to 300 m clear distance (reach is 2.5 km; the live wreck was looted at 300 m).
2. `list_container {ball_id}`. If everything fits: `loot {ball_id}`; otherwise `take_from_container {ball_id, item_id, quantity}` for what open goals need, then for what fits. The volumes in `list_container` read 0, so use the volume book and `cargo_full`.
3. `loot` returns `contents` and `taken`. `pending` or an empty `taken`: wait up to 15 s for `list_cargo`. Record the container as emptied.
Live: 7 Control Frame, 6 Debris, 9 kg C-Salt, 6,512 kg Silica from one freighter wreck.

## Dock (errand `dock_supply`)
1. **Find**: `list_markers` (`Supply Dock`, also far out of range, with position) or `list_nearby` (group `Docking Interaction Points`). None: the errand is done.
2. **Clamp**: the Docking Clamp must be online (`set_module_online`); offline the game answers `NoPortFits`. Anchor off.
3. **Approach along the port's `facing`.** Go to 2 km, then to a point 200 m from the port in the direction it faces, `go_around:true`, gap 25 m. `list_dock_ports {ball_id}` works only within 250 m and gives the target port's `facing` and `position` in the dock's own axes.
   Live the port faced `up` and +y in space was right; that the dock's axes equal the space axes is unproven (Q22). So: first try +y (for `up`), and after a `blocked` approach try the opposite side, then the four others, once each.
4. `dock {ball_id}` (within 250 m), then `get_dock_status` every second: `docked` true is success (18 and 32 s live), also when `approach.state` ends as `captured`. `approach.ended` with `blocked`, `cannot_move`, `timed_out`, `plan_ended`, `failed`: next side. (The first live try came from below, stuck at 77 m, and ended `blocked`.)
   Interrupt, or 80 s without progress of `gap`: `cancel_docking`.
5. **Docked**: `get_dock_services`. `refueling`: `refuel_at_dock {}` (free; waits up to 40 s). `cargo_access`: `list_dock_hold`, then `take_from_dock {item_id}` for each item a tier's blueprint or goal wants and that fits. Other pilots share the hold: leave what is not wanted.
   Docked is also the fastest cooling: 490 to 230 K in 25 s.
6. **Leave**: `undock`, wait for `docked` false, `fly_to` 300 m outward along the same side, then clear of the platform (1.5 km sideways) before any Leap. Under the platform the hull freezes to 24 K; harmless, but a collision waits there.
7. Docked jobs end with `undock` unless the hull is still above `HeatResumeK`.

## Merge (M6, outline)
Docked to a loose section: `get_merge_preview`, then `merge_section`. **Always asks**: the question shows sections and modules now and after, `root_changes`, and every section in `shed_section_ids`. `mergeable` false: report `refusal_text`. Never with a player's Assembly. Afterwards: new snapshot, compare.

## Acceptance criteria
1. `MayLoot`: each table row gives its answer; group 5128 with owner 1, 0 or 500021 is always false; group 306 with a character as owner is false.
2. In a world with a player wreck at 1 km and a Spawn Container at 40 km only the second is approached, and no `loot`, `list_container` or `fly_to` names the first.
3. Contents that do not fit: only wanted stacks are taken, no `loot`.
4. Clamp offline: it is switched on before `dock`. `NoPortFits` afterwards: the next side, not a repeat.
5. `blocked` from below, success from above: one `cancel_docking` at most, second `dock` succeeds, tank full, only wanted items taken.
6. Interrupt during an approach sends `cancel_docking`. Docked and interrupted: the ship stays docked.
7. The Anchor taken from the hold is never left online (19). No merge without a yes.
