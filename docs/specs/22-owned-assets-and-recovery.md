# 22 Owned assets and recovery after a death

**Purpose.** Never forget the base, and after losing the ship: wake up, get mobile, go back. **Project:** Automation, folder `Recovery`. **Depends on:** 02, 04, 07, 10, 13, 15, 17; tests use 06.
**Scopes:** `character` (respawn), `nav`. The user has approved automatic respawn in the Wilderness (`approvals.respawn_wilderness`, default true).

## Public interface
```csharp
public interface IAssetBook      // data/assets.json, atomic write, corrupt file -> .bad
{ IReadOnlyList<RememberedAssembly> All { get; } RememberedAssembly? Base(int solarSystemId); void Record(RememberedAssembly a); void SetStatus(long shipItemId, AssetStatus s, DateTimeOffset at); }
public interface IAssetVerifier { Task<AssetStatus> VerifyAsync(RememberedAssembly a, CancellationToken ct); }
public enum RecoveryEnd { Alive, BackAtBase, StartedOver, NeedsUser }
public interface IRecovery { Task<RecoveryEnd> RecoverAsync(CancellationToken ct); }      // called by 15 while safety holds with reason "dead"
public static class RespawnChooser { public static RespawnChoice? Choose(IReadOnlyList<RespawnLocation> locations, int? baseSystem, int? deathSystem); }   // pure
public sealed record RespawnLocation(int SolarSystemId, int SpawnIndex, int MethodIndex, string Method, bool Available, string? Ship); public sealed record RespawnChoice(int SolarSystemId, int SpawnIndex, int MethodIndex, string Why);
```

## Owned assets
This is the one exception to "state is never saved" (17): it records what the user owns, not how far the program is.
1. **What**: every assembly of the user the pilot is not aboard. Role, item id, system, position, modules, sections, cargo, `SeenAt`, `Status`, `VerifiedAt`. No names of persons. The current ship is **not** an asset: it is read live.
2. **When**: after founding the base (21), and before leaving any own assembly (undock, board another ship). Position from `get_ship_state` while aboard.
3. **Verify live**, the file is only a hint. Within 100 km: `list_nearby {mine:true, distance:100000}` contains the `item_id` -> Confirmed, with the new position. In the same system but farther: stays as it is. In place (within 20 km) and absent in 3 reads over 30 s -> **Missing**, tell the user. Other system: Unverified.
   Whether `list_nearby` with `mine` shows an own assembly is unproven (Q23); if it does not, compare positions of `Modular` objects within 500 m of the recorded place.
4. `WorldSnapshot.OtherAssemblies` is filled from the book (C4), without Missing ones. `status` and `plan` print role, distance, age and status.
5. A Missing asset is kept in the file for the user, but counts as not existing.

## Recovery
Entered when `get_respawn_state.phase` is not `none`, on `ship_lost` or `death_screen`, and at program start in that state. Log every reply of `get_respawn_state` raw.
| Phase | Action |
|---|---|
| `dying` | poll every 2 s, up to 60 s |
| `death_screen` | tell the user `death.cause` and system; `sever_connection` once; wait for the `respawn_map` event or the next phase, up to 60 s |
| `choosing_location` | `Choose`, then `respawn_at {solar_system_id, spawn_index, method_index}` |
| `none` | wait up to 120 s for `get_ship_state.in_space` with a new `ship_item_id`, then go on |
1. **Choose**: only available rows with method `solo` (the Wilderness): first one in the base's system, else one in the system of the death, else the first. No such row: NeedsUser, with the list shown. Never `creche` without the user.
2. The shape of the `choosing_location` reply was **never captured**; field names come from the catalog text. A reply that cannot be mapped is NeedsUser, never a guess, and its capture is an exit criterion of M3.
3. Unknown outcome of `respawn_at` or `sever_connection`: read the phase again; repeat only if it has not changed after 20 s, at most twice.
4. Scope `character` missing, or `RespawnWilderness` false: NeedsUser, "Choose Wilderness on the respawn map"; the app waits and goes on by itself when a ship is in space.
5. At most **2 respawns per session**; a third death stops the run in front of the death screen. The place of death becomes a `ThreatSpot` with `Attacked`.
6. After waking: safety clears `dead`, `CurrentTierId`, `ReturnTo`, and errands done are reset, yields, places, rocks, threats and assets are kept. The new ship goes to shade first, powered up by tier 1.

## Back to the base
Decided once after waking, and shown to the user:
| Base | What happens |
|---|---|
| none, or Missing | start over: the normal tiers, using the known places, rocks, threats and quiet sites |
| same system, within `MaxLeapM` | tiers until `can_leap`, then `return_to_base` |
| same system, farther | tiers until `can_cast`, then `return_to_base` by hops. It needs 4 kg C-Salt for a Cast Torch (tiers-cycle8) |
| **another system** | casting between systems is outside v1. Ask: "go back yourself" or "start over here". No answer in 10 minutes: start over here; the record stays |
`return_to_base` is an errand added in front of the tier's own ones while a base exists and is not Confirmed: `IPilot.GoAsync` to 30 km, look (10, route check), then to 2 km, then verify. Attacked place: keep away, Unverified, start over and tell the user. Confirmed: `BackAtBase`; the tier engine now counts what stands there (`role: any`).
The stock aboard the base is shown but not used in plans until it is boarded (21).

## Acceptance criteria (fake, fake clock)
1. Start in `death_screen`: `sever_connection`, `respawn_at` with the `solo` row's own indices, once each; a new ship gives Alive and tier `leap` on a Wilderness ship.
2. Rows `creche` (available) and `solo` (not available): no `respawn_at`, NeedsUser.
3. `solo` in the base's system is chosen before `solo` in the system of the death.
4. `respawn_at` times out but worked: no second call. A reply without `method_index`: NeedsUser, no call.
5. `RespawnWilderness` false, or scope refused: no call; the user wakes up by hand and the run goes on.
6. Third death in a session: the run ends.
7. Base in the same system at 90,000 km: no hop before `can_cast`; then hop, look at 30 km, verify Confirmed, and no second Assembler is planned when one stands on the base.
8. At the recorded place, nothing there in 3 reads: Missing, the user is told, normal tiers go on.
9. Base in another system: one question; no answer: start over, record unchanged.
10. Program restart: the same base is known from the file, and its status is Unverified until seen.

## Out of scope
Looting the own lost ship (a player's wreck looks the same), insurance, clones and Nests, casting to other systems.
