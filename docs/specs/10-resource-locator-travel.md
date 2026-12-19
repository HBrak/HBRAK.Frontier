# 10 Resource locator and travel

> **Changed by [23](23-free-mining-and-scouting.md):** no approval per rock, look first, growing search.

**Purpose.** Answer "where can I get this ore, and may the ship go there?". The game has no such query, so the app combines what it can see with a local record of places.
**Depends on:** 02, 04 (client), 07 (snapshot); part B also the interface `IInterruptible` of 13 (whoever comes first creates that file exactly as given there). **Projects:** Domain `Locating` (pure), Automation `Places` (store, scanner) and `Flight` (pilot). Tiers (17) decide what is wanted; this unit decides where from.
**Part A** (read-only) is built in M1; **part B** (flying) is new. Rules marked C3 are the **M1 change C3**: files `Domain/Locating/ResourceLocator.cs`, `Automation/Places/*`.

## Public interface
```csharp
// Domain, pure
public enum TravelTier { InRange, SameGrid, CastInSystem, OtherSystem, Unknown }
public sealed record SeenObject(long BallId, int? TypeId, string TypeName, string Kind, double? DistanceM);
public sealed record Surroundings(DateTimeOffset At, int SolarSystemId, Vec3? ShipPosition, IReadOnlyList<SeenObject> Nearby, bool NearbyCut,
    IReadOnlyList<SeenObject> Sites /* from list_cast_targets */, IReadOnlyList<SeenObject> Markers, int UnresolvedSignatures, IReadOnlyDictionary<string,double> SystemComposition, double? BeamRangeM, bool? CanFly);   // null = unknown because main power is off; CanCast is in the snapshot
public sealed record PlaceRecord(string Id, int SolarSystemId, long? SiteId, string Kind, Vec3? Position, IReadOnlyDictionary<string,double> OresSeen,
    IReadOnlyDictionary<string,double> OresMined, double BeamSeconds /* yield = mined / seconds */, int ThreatCount, DateTimeOffset? LastThreat, DateTimeOffset LastSeen, DateTimeOffset? DepletedAt);
public sealed record SourceOption(string PlaceId, bool Approved, string Ore, TravelTier Tier, double? DistanceM, string Evidence /* mined | seen | configured */, IReadOnlyList<string> Blockers);
public static class ResourceLocator { public static IReadOnlyList<SourceOption> Find(int oreTypeId, WorldSnapshot w, Surroundings s, IReadOnlyList<PlaceRecord> places, AutomationConfig c, TierLimits limits); }
public sealed record CastQuote(bool Castable, double? ArrivalChance, double? FuelKg, double? FuelHeldKg, double? ChargeS, double? TransitS, bool OverCapacity, string? WhyNot);
public static class TravelDecision { public static (bool Go, IReadOnlyList<string> Reasons) Evaluate(CastQuote q, Vitals v, AutomationConfig c, bool destinationApproved, bool homeIsCastTarget, bool isHop /* C3 */); }
// Automation
public interface ISurroundingsScanner { Task<Surroundings> ScanAsync(WorldSnapshot w, CancellationToken ct); }
public interface IPlacesStore { IReadOnlyList<PlaceRecord> All { get; } void RecordScan(Surroundings s); void RecordMined(string placeId, string ore, double units, double beamSeconds); void RecordThreat(string placeId); void RecordDepleted(string placeId); }
// C3: added to the store; also kept in data/places.json
public sealed record SignalCluster(Vec3 Centre, int Count, double RadiusM, double DistanceM);      // Surroundings gets { IReadOnlyList<SignalCluster> Signals { get; init; } = []; }
// IPlacesStore: IReadOnlyList<ThreatSpot> Threats; void RecordThreatSpot(ThreatSpot t); void RecordRock(int rockTypeId, int oreTypeId, double units); int? OreOfRock(int rockTypeId); void RecordQuiet(int system, Vec3 at, bool quiet);
// Part B
public enum TravelMode { Fly, Leap, Hop, CastToSite, Blocked }
public static class Route     // Domain, pure
{ public static TravelMode Choose(double distanceM, WorldSnapshot w, AutomationConfig c, out string why); public static Vec3 ShadePoint(Vec3 rock, double rockRadius, Vec3 star, double gap);
  public static bool IsClear(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance); public static Vec3? Detour(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance); }
public interface IPilot : IInterruptible       // the only code that moves the ship; one movement at a time
{
    Task<TravelResult> GoAsync(Vec3 point, double gapM, CommandIntent intent, CancellationToken ct);       // chooses fly, leap or hop, with the route check
    Task<TravelResult> GoToShadeAsync(long? ballId, CommandIntent intent, CancellationToken ct);           // null = best rock in reach
    Task<TravelResult> ParkAsync(CancellationToken ct);                                                    // shade + shield
    Task<TravelResult> EscapeAsync(CancellationToken ct);                                                  // used by 13 only
    Task<TravelResult> SlingshotAsync(CancellationToken ct); Task<TravelResult> CastToSiteAsync(long siteId, CancellationToken ct);
    void ReleaseLeap();                                                                                    // at once, from any thread
}
public sealed record TravelResult(bool Arrived, string Code, string Message);
```

## Part A: observe and rank (reads only)
Ghost reads: `list_nearby` twice: `category_ids:[25]` (asteroids) and `skip_category_ids:[2,25]` (hides scenery; a result holds at most 100 objects, `truncated` sets `NearbyCut`), `list_overview`, `list_markers`, `list_signatures` (count only),
`list_cast_targets` (names and distances of all sites; works without cast modules; page with `offset`), `list_sites` (kinds only),
`get_system_map` (composition is for the whole system: show it, never treat it as a location), `show_info {item_id:<mining module>}` for beam range.
A refused read gives an empty part and a warning, not a failure. Never call `directional_scan`: the ship has no scanner.

1. **Beam range**: attribute 54 (`Range`) of the mining laser from `show_info`, or `get_beam_state.range`; both gave 11,708 m on the starter laser, also with power off. Not found: null, and tier InRange is impossible.
2. **CanFly**: null while power is off, else `MaxSpeed > 0`.
3. **Store** `data/places.json`. A site id is the `target_id` of `list_cast_targets`. The `site_id` of `list_sites` is a different (ball) id; the sample's distances differ by a constant 60 km, so never join the two lists by nearest distance. Print kinds separately.
   A record matches a scan when the system is equal and the site id is equal, or the positions are within 50 km. New sites become `auto-<system>-<last 6 digits of site id>`.
   What is in beam or grid range is recorded under the place whose radius contains the ship, else `auto-<system>-here-<x>_<y>_<z>` (whole km), derived from the position and never from a counter, so an id is never reused for another location. Configured places use their config id.
   A place counts as approved only when its id is in the config AND its record lies at the configured location (same site id, or within `radius_m` of `position`). Approval does not depend on where the ship is, or it could never travel there. Being *at* the place is separate: the ship within `radius_m`; unknown ship position is never "here" and gives a blocker. A spot made up from rocks in sight is never approved. **The store has no approval field**; only the config approves.
4. **Ore to place** (C3): the name of a rock is not the name of its ore. The store keeps a map rock type -> ore, filled by what was mined, with these measured starting values: `Ingot` -> Bloom, `Bone` -> Inkstone, `Pitch` -> Bitumen. Four faces of one rock gave one ore.
   Evidence: `mined` there; `seen`: a rock whose type maps to the ore; `configured`. A rock of an unknown type is reported as "unknown rock <name>: one sample chunk needed".
   **Approval**, one function: (a) the config approves the place; (b) the user said yes this session to "Mine <ore> at <rock>, <distance>?"; (c) with `mining.mode: rules`: within `max_distance_m`, trip fuel within `max_trip_fuel_kg`, the rock's owner is NPC (500021), and no threat or NPC ship within the clearance.
5. **Tier** (C3): distance <= 0.9 x beam range -> InRange; same system with a known position: <= `MaxLeapM` -> SameGrid, farther -> CastInSystem (a hop needs no site); another system -> OtherSystem; else Unknown.
6. **Blockers**, text: not approved; `the ship cannot move (no thrust)`; `cannot cast: needs a Torchlighter and a Cast Torch`; C3: `beyond <MaxLocalFlightM> and no Leap`; `threat within 50 km, seen <time>`; `movement unknown: main power is off`; casting not allowed in config; other system (out of scope); depleted in the last 24 h; threat in the last 24 h; no mining module or lens.
7. **Order**: no blockers first, then tier, then evidence (mined, seen, configured), then distance, then id.
8. **Prerequisites** for flying and casting are not handled here: they are the blueprints of tiers `get-moving` and `casting` (17). The locator only names the blocker.
9. The host prints an unapproved place as a ready-to-paste `mining.places` entry.

10. **Signals** (C3): `list_signatures` gives distance, unit direction, blur radius and `count`; centre = ship position + direction x distance. Rank for scouting: not near a threat, then in reach, then `count` 10 or more, then distance. A cluster of 40 was a rich field; one of 27 was an ambush.
11. **Threats** (C3): every NPC ship (`npc:true`) becomes a `ThreatSpot`; position from `get_direction {ball_id}`. `list_ships` shows them from far away: the six ships that attacked had already been listed at 65 km, from where the ship was parked.
    `Attacked` spots block everything within `ThreatClearanceM` for 24 h. Others block when two or more ships stand together; a single NPC ship that never attacked blocks only 5 km (one stood 7 km away for a minute without harm).

## Part B: flying (scopes `nav`, `ship`)
All numbers were measured on the Wilderness ship on 2026-12-17. Positions are metres in the axes of `get_ship_state`.
**Intent**: whoever calls, `IPilot` sends every flight, Leap and cast command with intent Travel and keeps the caller's `GoalId`; only calls from the supervisor (escape, cool down, park) carry intent Safety. So mining, docking, errands and the way back to the base all pass the policy of 04.

**Fly**: `fly_to {ball_id:0, x, y, z, distance, go_around:true}` (or a `ball_id`), then poll `get_flight_input` every 2.5 s until `guided.flight` is null. Success only if `guided.last_end` starts with `arrived`. 78 m/s; the game ends any flight after 15 minutes, so only up to `MaxLocalFlightM` (C6: default 15 km).

**Leap**: 1.5 km/s after 4 s, 2.5 km/s after 15 s, coasts 7-11 km after release, 3-5 kg/min. In sunlight the hull gains about 3.5 K/s.
1. Before: not docked, `CanLeap`, no Anchor online, more than `MaxLocalFlightM` to go, and `InternalK + 3.5 x distance / 2300 <= 490`; else first `GoToShadeAsync` until `HeatResumeK`, or go in two legs.
2. Align: `fly_to` the point with `distance` 3000, poll `get_flight_input.forward` until its dot product with the direction is >= 0.9998, at most 30 s (else `not_aligned`).
3. `activate_module {module_id:<Leap>}` (it engages every Leap and ends the `fly_to`), then poll `get_ship_state` every 0.5 s.
4. Speed < 100 m/s at 3 s and still at 4 s: **blocked** (the pilot stops at once and does not wait longer). Release, `stop`, fly 1.5 km along the first clear direction of `look_around {directions:"all", reach:6000, width:50}`, try once more, then fail `leap_blocked`. (Pressed against the station, the Leap held 55 s, moved nothing and heated the hull from 421 to 480 K.)
5. Release at 14 km from the point, when the distance grows by 3 km, at 490 K, or on interrupt: `deactivate_module`; `not_active` counts as released. Wait until the speed is below 100 m/s (25 s), then **Fly** the rest. Every exit path releases the Leap.

**Hop** (cast to open space in the system): 60 kg whatever the distance, 27 s from commit to landing, no heat. Used beyond `HopAboveM`, or when a threat lies on the way.
1. Before: `CanCast`, undocked, `InternalK` <= 800, `get_cast_quote {target_id:0, distance, x, y, z}`: `castable`, `settle_left_s` 0, `distance` <= `reaches.fathom` (321,000 km; else several hops), `fuel_held_kg >= fuel_kg x FuelSafetyFactor + FuelReserveKg`. `arrival` is **null** in this quote.
2. `cast_plot {target_id:0, distance: d - 2500, x, y, z}`. Judge `arrival` in `plot.quote` (1.0 live) against `MinArrivalChance`. Poll `get_cast_status` every second until `plot.aligned`, at most 120 s, else `cast_abort`.
3. `cast_commit`; note the time. **Trap: `arrival` and `phase` still show the PREVIOUS cast.** Landed = a `cast_arrived` event received after the commit; or, by polling, `phase.name` was seen as `charge`, `formation` or `transit` after the commit and is now `landing` with `left_s` 0. Timeout 120 s: `cast_unknown`.
4. Accept only outcome `arrived` and a position within 10 km of the aim. Then read `list_ships` and `get_temperature` before anything else. Wait until `settle_left_s` is 0 (20 s) before the next cast.
`cast_commit` with an unknown outcome: never repeat; read `get_cast_status`.
**Play session 2 (2026-12-17), these facts win over the lines above where they differ:**
- `arrival.off_m` is **not** the miss distance. After a cast read the real distance (`get_ship_state` for a point, `get_direction {ball_id: target}` for a site) and cast again, at most 3 casts in all, until within 10 km (hop) or 400 km (site). The first 10.8 million km cast ended 150,776 km short.
- `cast_commit` may answer RefuseSettling ("Recharging: 12 s"): wait that long (plus 1 s) and commit again. It is not a failure and nothing was committed.
- **Never commit below the arrival floor** (`MinArrivalChance`, judged on `plot.quote.arrival`). Near a rock the quote is 0.0 and a commit "broke 99 % short", cost 60 kg and wedged the ship in the rock's shell. On a low value: `cast_abort`, fly 2 km clear (`look_around`), plot again, at most 3 tries, then fail `arrival_low`.
- A broken cast can leave `get_flight_input.suppressed` true. **Unstick**: `cast_abort`, then `set_flight_input` strafes of 2.5 s in each direction (right, left, up, down; arguments `horizontal_strafe` and `vertical_strafe`, UNVERIFIED names), checking `suppressed` after each, then fly 5 km clear. Every exit path sends the zero stick. The pilot checks `suppressed` before each cast.
- `arrival` **and** `phase` keep the previous cast until the new one ends: a result counts only after `phase.name` was seen as `charge`, `formation` or `transit` (or `charging` true) after the commit.
- A site under about 450 K needs no shade: `GoToShadeAsync` returns `no_shade_needed` while `get_temperature.external` is below 400 K.
- `set_flight_input` is a policy row (Travel, Safety) and in `UsedCommands`; it needs `baseline accept` once more.

**CastToSite** (`target_id` from `list_cast_targets`): as Hop, but with the rules of `TravelDecision`, C3 for `isHop: true`: no home rule, fuel for one way, null arrival allowed before plotting. Not tried live. `AllowCast` switches it, `AllowHop` the hop. `warp_to` is not used.

**Slingshot** (start area; one way): find it in `list_markers` (`Creation Spawner`, type 98610) or by `static:true` in `list_nearby`. Leap there, `initiate_static_cast {ball_id}`, `fly_to` `static.field.centre` with `distance` 15, wait until `static.ready`, `cast_commit`, then as Hop step 3. Live: 412,757 km in 20 s.

**Shade of X**: rock centre = ship + direction x `centre_distance` (`get_direction`); rock radius = `centre_distance - distance - ShipState.RadiusM`; stars = `celestials` of kind `stellar_object` in `get_map_info`, position from `get_direction {ball_id:<item_id>}`. **Use only the nearest star.**
Point = centre + unit(centre - star) x (radius + gap), gap 350 m. X = the given object, else the nearest rock or wreck of at least 75 m radius in reach. Farther than `MaxLocalFlightM`: leap to the point with gap 1500 first.
Check after 10 s: `get_temperature.external` < 300 K (in sun 462-471, in shade 178 or 3). Not so: try the next star, then another rock, then fail `no_shade`. Shade cools by 2.5-3.5 K/s. Cold is not avoided: the hull stood at 10 K for minutes without harm.

**Escape** (`EscapeAsync`, supervisor only): `activate_module` on the Leap is the first command sent, in the current direction. If the Leap's id is not known yet, one `list_modules` read comes before it, never a full snapshot. No heat limit and no aligning. Hold at least 20 s and until 70 km from the start, at most 60 s, then release. Speed below 100 m/s at 4 s: release and return `leap_blocked`; the supervisor (13) clears the side and tries again. A hull at 633 K at the start must not end it.

**Park**: `GoToShadeAsync`, then `stop`, then `set_module_online` for the Displacement Shield if fitted. 0.3-0.6 kg/min. For waits with power on. Long idle waits switch main power off instead (15, Rest); `ParkAsync` itself never touches main power.

**Route check** (`GoAsync`, every mode but Hop): the straight line must stay `ThreatClearanceM` from every blocking threat; otherwise one detour point, else Hop, else `route_blocked`. `Choose`: <= `MaxLocalFlightM` Fly; <= `HopAboveM` Leap; beyond: Hop if `CanCast` and `AllowHop`, else Leap up to `MaxLeapM`.
The **end point** must lie outside every blocking area in all modes, also for a hop.
A destination never visited before: stop 30 km short, read `list_ships`; NPC ships within 30 km of the destination: do not go in, record them.

## Acceptance criteria
1. From the samples: the sites of `list_cast_targets` with names (`count` 74, 60 per page), nearest 473,886,633 m, `CanFly` null, beam range 11,708 m, no InRange option.
2. C3: with a rock of type `Bone` at 5 km, beam range 10 km and an approved place: one Inkstone option, InRange, no blockers. Unapproved: the same option with the blocker `not approved`. An unknown rock type gives no ore option.
3. A 60 km rock with power on and `MaxSpeed` 0 is SameGrid with the "cannot move" blocker; with power off, "movement unknown".
4. `mined` beats `seen` at the same tier; an unblocked option beats a nearer blocked one.
5. Scanning twice does not duplicate places; a corrupt store file is renamed to `.bad` and a new one started.
6. `Evaluate`: each failed test alone gives No with its reason; null `FuelKg` gives No. With fuel 400, held 400, cost 100, factor 1.25, reserve 100: Go (350 needed); with fuel 340: No.
7. Hop: quote, plot, status, commit in that order; alignment timeout, or an `arrival` below the limit in `plot.quote`, sends `cast_abort` and no `cast_commit`. A null `arrival` in the first quote does not stop it.
8. Hop with a status that shows `arrived` / `landing` / 0 from the previous cast throughout: not a success, but `cast_unknown` after 120 s.
9. Leap with speed 5 m/s: released between 4 and 5 s, one new try, then `leap_blocked`. Cancel, an exception or an interrupt during a leap: `deactivate_module` is sent within 1 s.
10. `ShadePoint`: rock at the origin, radius 600, star at (0, 0, 1e10), gap 350 gives (0, 0, -950). With two stars at 7.9e9 and 1.2e11 m the nearer one is used.
11. `IsClear` is false for a line passing 49 km from an attacked spot and true at 51 km. An NPC pair 20 km from the destination gives a blocker before the ship moves.
12. `GoToShadeAsync` called by a mining job with a Mining intent sends `fly_to` with intent Travel and the job's `GoalId`; called by the supervisor while Cooling it sends Safety, and the gate lets it through.

## Out of scope
Scanning with a module, other solar systems, docking (18), warp, installing modules (19).


**Review fixes (2026-12-19).** A hot leap inside a shade trip no longer starts another shade trip (it leaps as far as the heat allows, or the next rock is tried); an unreachable shade rock moves on to the next. Align and cast commit use the caller's intent, so safety leaps work while the gate is closed for Travel. A travel Leap is released after 3 s without a readable position and after 110 s at most. An escape clears the list of visited places.
