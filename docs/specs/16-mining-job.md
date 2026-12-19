# 16 Mining job

> **Changed by [23](23-free-mining-and-scouting.md):** no approval per rock, look first, growing search.

**Purpose.** Mine a limited amount of one ore from one rock, in the shade, and pick the chunks up; also cut debris. **Project:** Automation, folder `Jobs`.
**Depends on:** 04, 07, 10 (A and B), 12, 13, 14 (power, lens); tests use 06. **Scopes:** `industry` (beam), `ship` (lens), `cargo` (`take`), `nav`.

## Public interface
```csharp
public sealed record MiningOrder(string GoalId, string PlaceId, long? RockId, int? OreTypeId /* null = sample one chunk of an unknown rock */, double Units);
public sealed record MiningReport(JobOutcome Outcome, string Code, string Message, int? OreTypeId, double Mined, int Chunks, double OtherMinedUnits, double BeamSeconds);
public interface IMiningJob : IInterruptible { Task<MiningReport> RunAsync(MiningOrder order, CancellationToken ct); Task<MiningReport> CutDebrisAsync(string goalId, double pieces, CancellationToken ct); }
```
Ship `behaviours/mining.yaml`: `always_after` (first: `guarded_sequence` of `at_place`, `safe`, `go_to_shade`, `prepare_laser`, then `repeat_until` `enough` of `beam`, `pick_up`; second: `beam_off`).

## Measured
| Fact | Value |
|---|---|
| What the beam makes | chunks that float beside the rock (`group_name` ends in `Regoliths`, category 25, `owner_id` 1), 390-730 m from a ship that stands 350 m off the rock. Nothing goes straight into the hold |
| Units per chunk | **per ore**: Bloom 12, Bitumen 7, Inkstone 6 or 7 (48 units from 8 chunks or so); a chunk broken off by stopping the beam is smaller. 1 unit = 1 m3 |
| Time per chunk | 6-9 s; a beam of 18-20 s gave 2 to 4 chunks |
| `take` | reach 2.5 km, one every 1.8-2.2 s. **`unknown_object` usually means the chunk is already aboard**: 16 Bitumen chunks arrived with 11 accepted calls |
| `list_cargo` | lags a few seconds behind `get_vitals.cargo_used` |
| `start_mining` soon after `stop_mining` | refused `cooldown` for about 2 s: wait, no error |
| Beam from 5 km | works, but the chunks are out of reach of `take` |
| Debris | `Salvageable Debris` (group `Cuttable Container Debris`) from 800 m: 1.5 s of beam gives 2-5 pieces `Debris` (group `Salvage`, category 17) |

## Steps
1. **Place**: approved (10, rule 4) and the rock within reach; checked again before every rock. Otherwise Refused/`not_at_place`.
2. **Rock**: the given one, else from `list_nearby {category_ids:[25]}` with `group_name` `Asteroid`, the nearest whose type maps to the ore. None: Blocked/`no_rock`, and `RecordDepleted` if the place had one before.
3. **Position**: `GoToShadeAsync(rock)` (gap 350 m). The ship must stand in shade (`external` < 300 K) and within 2.0 km of the surface; without shade: Blocked/`no_shade`.
4. **Laser and lens**: the module of group `Extractor` online (14), capacitor >= `MinCapacitorFraction` (else wait up to 5 minutes), lens loaded and health >= `MinLensHealth` (else `load_charge`; none: Blocked/`no_lens`).
5. **Room**: one chunk must fit: free room >= units per chunk + `CargoMarginM3` (unknown ore: 12). Otherwise Blocked/`chunk_too_big`. (A Creche hold of 12.3 m3 takes a Bitumen chunk, but no Bloom chunk beside its starting cargo.)
6. **How many**: chunks = ceil((Units - mined) / units per chunk), at least 1, limited by room and the place's `MaxUnitsPerTrip`. The order is always met by whole chunks; overshoot up to one chunk is normal.
7. **Beam**: note the `ball_id`s in `list_nearby {distance:2600, skip_category_ids:[2,6]}`; `start_mining {module_id, ball_id}`; every second `get_beam_state {module_id}`, every 2 s count new chunks. Stop at the wanted number of chunks, after 20 s, when `firing` is false for 3 s, or when the capacitor is below the minimum.
8. **Pick up**: after the beam is off wait 1 s, then `take` every new chunk within 2.5 km, nearest first, 2 s apart. `unknown_object`: gone, go on. `not_takeable`: leave it. Only objects that appeared after this beam started are taken, so another pilot's chunks stay.
9. **Count**: read `list_cargo` until two reads 2 s apart agree (at most 10 s). Mined = increase of the ore. Learn units per chunk as the largest increase seen for one `take`; keep it in `data/places.json` with the rock-to-ore map (`RecordRock`).
10. **Nothing came** after 20 s of hitting beam: aim at up to 4 points `x`, `y` = +/- 0.4 x rock radius, then the next rock.
11. **Failures** (`beam_failed`): `NoCharges` -> step 4; `NotEnoughEnergy` -> wait for the capacitor; `TooHot` (heat of the beam, not of the hull) -> wait `heat.release_in_s` or 60 s, after 3 times Blocked/`overheating`; `MiningLaserTooWeak` -> next rock; anything else twice -> Blocked.
12. **Beam off** (always, also on cancel, exception and unknown outcome of `start_mining`): `stop_mining`, then `get_beam_state` until neither `firing` nor `stopping`, at most 10 s, up to 3 times; then alert. `not_firing` is success.
13. At the end `RecordMined`, and report real numbers. Chunks left behind are reported, not chased.

**Sample** (`OreTypeId` null): one chunk of the rock, then report what arrived. Used by scouting (17) to learn what an unknown rock gives.

**CutDebrisAsync** (intent Mining for beam and `take`, with the errand's id as `GoalId`): go to 800 m from the nearest `Cuttable Container Debris` (shade of it if its radius is at least 75 m, else watch the heat rule). Then until enough: beam 1.5 s, `stop_mining`, wait 1.5 s, `take` the new pieces of group `Salvage`. Three bursts without a piece: next debris. 10 `Debris` are one run of recipe 158.

## Acceptance criteria (fake)
1. 30 Bloom wanted, 12 per chunk, 8 s each: three chunks, at least two beams, every beam off before its `take`s; Mined 36, Done.
2. Place not approved, wrong system, or no shade: no `start_mining`.
3. Cancel at any step after `start_mining`: the beam is off and `stop_mining` is the last act.
4. `start_mining` with an unknown outcome but a real beam: the beam is stopped. Refused `cooldown` twice: started at the third try.
5. `take` refused with `unknown_object` while the chunk did arrive: counted once, outcome Done.
6. `list_cargo` that lags 4 s: the full amount is reported.
7. A chunk that lay there before the beam, and a `Spawn Container`, are never taken by this job.
8. Free room 10 m3 and Bloom: Blocked/`chunk_too_big`; Bitumen (7): one chunk.
9. Units per chunk 7 learned in the first beam changes the number of chunks in the next.
10. Unknown rock `Wedge` giving `Noble`: after one sample chunk the map has `Wedge` -> Noble.
11. When safety interrupts, the job sends `stop_mining` and ends; it never flies. The escape belongs to 13.

## Out of scope
Gas or crude extraction, several lasers at once, `get_rock_analysis` (it returned nothing without an analyser).
