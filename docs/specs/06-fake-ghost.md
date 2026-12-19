# 06 Fake Ghost client

**Purpose.** A small simulated game behind `IGhostTransport`, so every later unit is tested without the game.
**Project:** `tests/HBRAK.Frontier.Testing`. **Depends on:** 02.

## Public interface
```csharp
public sealed class FakeGhost : IGhostTransport
{
    public FakeGhost(FakeTimeProvider time);
    public static FakeGhost FromSamples(FakeTimeProvider time);               // loads samples/*.json
    public FakeWorld World { get; }                                           // mutable state, see below
    public IReadOnlyList<GhostRequest> Calls { get; }
    public void Override(string command, Func<GhostRequest, GhostReply?> handler);   // null = default behaviour
    public void FailNext(string command, GhostOutcome outcome, string code, bool effectHappens = false);
    public void Raise(string eventName, object payload);
}
public sealed class FakeWorld { /* power, fuel, tank capacity, hull, cargo stacks, containers, module online flags, jobs, rocks, recipes, volumes per type, yield factor per type */ }
public static class Samples { public static JsonElement Load(string name); }
```

## Simulated behaviour
Reads return JSON with the same field names as the files in `samples/`. The FakeWorld is the source; fields it does not model keep their sample value.
1. `get_vitals` `get_ship_state` `list_cargo` `list_modules` `list_abilities` `list_industry` `list_recipes` `list_overview` `list_sites` `list_cast_targets` `list_nearby` `list_sections` `list_objectives` `show_info` reflect the world or return the sample.
2. `set_ship_power` switches power; off takes every module with a power switch offline. `set_module_online` with power off is refused `ship_powered_off`.
3. `preview_recipe` refuses `offline` when power or the facility is off, `unknown_recipe`, and `missing_input`. It fills each input from **one** material only.
   Reply: `runs`, `max_runs`, `seconds`, `inputs` (each with `draws`: `item_id`, `takes`, `holds`), `outputs` (`type_id`, `name`, `quantity`, `yield`), `skipped_outputs`.
4. `start_job` checks as preview, refuses `busy`, removes the inputs at once, and returns the preview reply. `runs` 0 means all covered runs for a refine, 1 for a print.
5. A job is `running` until its time is up on the fake clock, then `ready`, and `industry_job_ready` is raised once (`job_id`, `module_id`, `runs`, `runs_made`, `ended_early`).
   `collect_output` refuses `not_finished`, `nothing_made`, and `refused` with message `DestinationFull` when outputs do not fit; otherwise it adds the outputs. Cargo may be split over stacks.
6. `stop_job` ends after the current run; `collect_output` then also returns the unused inputs under `returned`.
7. `refuel` moves fuel up to the tank room. It refuses `tank_full`, `not_fuel`, and `other_fuel` if the world's tank fuel type differs.
8. `start_mining` refuses `offline`, `unknown_object`, `not_mineable`. While active, a rock's ore is added per fake second at the rock's rate; with no charge loaded it raises `beam_failed` with `NoCharges` instead.
   `stop_mining` refuses `not_firing`; after it the beam reads `stopping:true` for a configurable time while ore keeps arriving.
   `get_beam_state` returns `firing`, `range`, `hitting`, `hit_ball_id`, `stopping`, `failures`, `last_seq`.
9. `list_charges` and `load_charge` work from cargo. `list_nearby` lists the rocks and ships (`objects`: `ball_id`, `type_id`, `type_name`, `category_id`, `distance`).
10. `ControlAsync` grants one holder; tests can revoke it. `CatalogAsync` returns a catalog generated from a small test table (name, scope, effect, schema).
11. Any other command: BadRequest with code `fake_unsupported`, so a missing fake is noticed. `Override` can add it.
12. `FailNext(..., effectHappens:true)` applies the effect and still returns the failure: this simulates an action whose outcome is unknown.

Output shapes of `preview_recipe`, `start_job`, `collect_output`, and a running job in `list_industry` are taken from catalog text, not from live data.
Keep each in one builder method marked `// shape unverified`, so a live capture can correct it.

**M1 change C7** (`tests/HBRAK.Frontier.Testing`), needed before 13, 16, 18, 19 and 22 are tested:
- The shapes of `preview_recipe`, `start_job`, `collect_output` and a running job are now known from `data/playtest/session1.jsonl`; correct the builders and remove `// shape unverified`. Put one cleaned example of each live reply in `docs/samples/live/` (no player names, no character or ship name).
- New behaviour: stacks that do not qualify (per recipe input); yield per output; chunks that float and need `take`, `cooldown` after `stop_mining`, `unknown_object` for a chunk that did arrive, `list_cargo` lagging by n seconds; hull and outside temperature with sun and shade; a Leap with speed, blocking and `not_active`; a hop with the stale `arrival`; install with `pending` and an Anchor that comes online; NPC ships that attack; the respawn phases (shape unverified).
- Physics stay simple: positions move at 78 m/s or 2.5 km/s in straight lines.

## Acceptance criteria
1. `FromSamples` + `get_vitals` returns `fuel` 499.4584 and `cargo_capacity` 12.3.
2. With power on, starting recipe 13 (Bitumen) for 2 runs with 2 ore removes the ore at once; after 2 s collecting adds 996 kg Organics and 192 kg Water.
3. Recipe 73 with 600 kg Water and 600 kg Salts is refused: no single material covers 1125 kg.
4. Collecting into a hold that is too full is refused, and the job stays `ready`.
5. After `stop_mining` with a 3 s stopping delay at 10 ore/s, 30 more ore arrives.
6. `FailNext("start_job", Unknown, "timeout", effectHappens:true)` leaves a running job.
7. Nothing happens while the fake clock stands still; the same script gives the same calls and events twice.

## Out of scope
Flight physics, combat, casting (tests use `Override` for these).
