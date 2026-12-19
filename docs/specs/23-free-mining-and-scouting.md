# 23 Free mining and growing search

**Purpose.** The app chooses rocks itself. Unknown place: go near, look, and only go in when it is safe. Ore needed but no source known: search outward from the base in growing rings. **User decision, 2026-12-17**: no approval per rock.
**Changes** 08, 10, 11, 15, 16, 17. Where those still speak of approving a place, this document wins.
**Owners:** part A `Domain/Locating`, `Automation/Places`, config. Part B `Automation/Jobs` (mining). Part C `Automation/Orchestration`, App.

## A. Choosing a source
1. `mining.mode` defaults to `rules`. `approved` stays possible for a user who wants the old behaviour; nothing below applies to it.
2. In `rules` mode "not approved" is never a blocker and no question is asked. `mining.places` becomes optional: a listed place keeps its limits (`max_units_per_trip`) and is preferred. New `mining.avoid`: a list of `{solar_system_id, position, radius_m}` or `{site_id}` the app never goes to.
3. New config `mining.rules`: `max_distance_m` (null = no fixed limit, the rings decide; default null), `max_trip_fuel_kg` (default 400), `no_threats` (default true). `travel.allow_cast` defaults to true and `travel.min_arrival_chance` to 0.8 (live floor, playtest-log 42).
4. A source in sight or remembered may be travelled to when: not in `avoid`; no blocking threat within `ThreatClearanceM` (10, rule 11); not depleted in 24 h; not marked `Busy` in the last hour; and fuel for the way there **and back to home** leaves at least the fuel reserve. Not enough fuel: blocker `not enough fuel for the way back`. A rock that is not in sight is allowed: its check happens on arrival (B).
5. Order: no blockers, then remembered safe places, then nearest to **home**, then evidence, then distance to the ship.
6. **Home** = the base (`IAssetBook.Base`), else `travel.home`, else the last place where the ship rested safely (kept in `data/places.json`). Never an attacked place.

## B. Look before going in
For every place without a safe visit in the last hour:
1. Stop 30 km short (`GoAsync` does this already), read `list_ships` and the hull temperature.
2. **Not safe** (see "Who is dangerous"): a dangerous NPC ship or a stranger within 50 km of the rock or the ship, anyone hostile, or no shade while the place is above 450 K. Record NPCs as threats, pilots as `Busy` for 1 h, and leave for the next source.
3. Safe: go in to the rock, then **look again from inside** before the first beam. From outside one field showed none of the 8 player ships that stood in it.
4. While mining: read `list_ships` before every beam and at least every 10 s. Not safe any more: beam off, leave the chunks, end with `unsafe`. Attacks and targeting are handled faster by 13.
5. An unknown rock type gets one sample chunk (16). If it is the wanted ore, mining goes on at once.
6. Only rocks owned by the NPC corporation (500021) are mined. Own chunks only, as in 16.

## Who is dangerous (user rules, 2026-12-17)
One reader for `list_ships`: `ShipReader` (Automation/World). No other code interprets `npc`, `pilot_id`, `attacking_me` or `targeting_me`. There is no field `empty`: an empty ship is `npc:false` with `pilot_id` null (about half of all rows live).
| Who | How known | Treated as |
|---|---|---|
| Empty ship or wreck | no pilot | ignored |
| **Tribe member** | `pilot_id` in `list_tribe_members` (`ITribeRoster`, read every 10 minutes) | safe, also when locking the ship |
| Tribe member who attacked | `attacking_me` or an `attacked_by` event | a stranger from then on, kept in `data/tribe.json` until the user clears it; the user is told once |
| Other player | any other pilot | place is `Busy` for 1 h |
| **NPC type that attacked** once | `data/npc-types.json`; built in: `Caird` | dangerous: 50 km, also a single one |
| **NPC type known as peaceful** | 3 minutes in total within 10 km without lock or attack | ignored, also in groups |
| Unknown NPC type | neither | single ship: keep 5 km away. Two or more: such a lead goes last in its ring, then careful approach |
1. An NPC tribe (every new pilot starts in one) gives no member list, so nobody in it counts as a friend.
2. **Careful approach** to a group of an unknown type: hull at or above `min_hull_fraction` and Leap ready; stop at 30, 20 and 12 km for 60 s each, reading `list_ships` every 2 s. A lock or an attack: the type is dangerous from now on, and 13 escapes. Nothing happened: go in, and the 3 minutes count.
3. The type is judged, never the single ship. One attack makes a type dangerous for good, also after it counted as peaceful. Only an attack counts for that; a lock without an attack keeps the type unknown and ends the approach.
4. `ThreatSpot`s are made only for dangerous types and unknown groups. A spot of a type that became peaceful is dropped.
5. Safety (13) reacts to every attack by anyone. A lock counts as a threat unless it comes from a tribe member. Hull damage with an unknown source is an attack.

## C. The growing search
**Starts** by itself in any tier, as soon as the ship can leap or cast: an acquisition of an active goal has no source that can be reached. The scout errand of tiers 5 and 8 uses the same search; its `done_when` is then what is wanted.
1. **Leads**: signal clusters (10, rule 10), rocks in sight of unknown type, and the sites of `list_cast_targets`. Positions are stored, so a lead seen once is not lost.
2. **Rings** around home: 200 km, 1,000 km, 1 million km, 5 million km, 20 million km, then the whole system. Only leads inside the current ring are visited; the ring grows when none is left there that is unvisited and not avoided. The current ring is saved per wanted ore set in `data/places.json`, so a restart does not begin again.
3. **Order inside a ring**: leads without a threat; below 450 K (`get_map_info`) first; clusters of 10 or more first; then the nearest to the ship.
4. Each lead: part B; then note every rock type there, take samples of unknown types, do the quiet check only if a tier asks for it. Known results count for all later needs, not only the current one.
5. **Found**: mine up to the need or a full hold, then go home if a base exists. Without a base everything needed is aboard, so the ship does not fly back for nothing: it goes to the nearest safe place.
6. **Fuel** is the limit, not a number of clusters: before every leg, fuel for that leg, one more for the way back, and the reserve (never below 500 kg) must be there. If not: go home, make fuel (the fuel goal comes first), then go on in the same ring. The old limit of 6 clusters is gone.
7. Other solar systems stay out of scope. All leads used up: one message with the wanted ore and what was found instead, then Rest (15). Leads become usable again after 24 h.
8. Production goes on during the search (15). Two unsafe leads in a row that involved an attack: stop searching for 30 minutes in a safe place.

## Shown to the user
One line when a search starts, when the ring grows and when something is found, for example: "Searching for Noble, Adamant or Lampblack within 1,000 km of home. 3 places looked at, 1 unsafe." `run` lists the mining rules at the start instead of approved places. `S`, `P` and `T` work at every moment.

## Acceptance criteria (fake, fake clock)
1. Default config, one safe Bone rock at 60 km, Inkstone wanted: the ship goes there and mines it. No question is asked.
2. Two NPC ships at the rock: the ship stops 30 km short, never enters, records the threat, takes the next source.
3. Nothing seen at 30 km, a piloted ship seen from inside: no `start_mining`, the place is `Busy`, next source. It is a candidate again after 1 h.
4. A piloted ship arrives during the beam: beam off within 10 s, outcome `unsafe`.
5. No source for a wanted ore: all leads of ring 1 are visited before any of ring 2; the ring grows only after that. After a restart it continues in the same ring.
6. Leads at the same distance from the ship: the one nearer to home is in the smaller ring and goes first.
7. An unknown type that gives the wanted ore: sampled, then mined in the same visit. Another ore: remembered, search goes on.
8. Fuel not enough for leg, way back and reserve: no departure; home, fuel goal, then the search continues.
9. All leads used: one message, then Rest; no endless loop.
10. A place in `mining.avoid` is never entered, and the route check keeps clear of it.
11. `mode: approved`: everything as before this document.
12. With a base, the ship is home after mining; without one it does not fly back.
13. A tribe member at 5 km, also one that locks the ship: mining goes on. The same member attacks: escape, and after a restart still a stranger.
14. An NPC tribe or a failed first read: every pilot is a stranger. A later failed read keeps the last list.
15. Five wrecks and empty ships around the rock: the place is safe and not `Busy`.
16. One `Caird` at 20 km: not safe. Two ships of a peaceful type at 3 km: mining goes on.
17. Two ships of an unknown type: stops at 30, 20 and 12 km, then mining; after 3 minutes the type is peaceful, also after a restart. If they attack at 12 km: escape, type dangerous.


**Review fixes (2026-12-19).** A threat spot where the ship was attacked blocks whoever attacked (player or NPC) for 24 h. The mining locator now receives the home position, the busy places and the places visited safely in the last hour.
