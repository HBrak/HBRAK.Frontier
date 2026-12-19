# 25 UI and job queue

**Purpose.** A simple page that shows what the app does now and what comes next, starts and stops auto mode, and takes single jobs such as "get 5,000 kg Iron". **User request, 2026-12-18.**
**Project:** queue and activity board in Automation, folder `Orchestration`; web host in App, folder `Ui`; the page is `src/HBRAK.Frontier.App/Ui/wwwroot`.
**Depends on:** 11, 15, 16, 23, 24 (`IUserEvents`, `IChoiceBroker`).

## What the user sees
A local page in the browser: `hbrak-frontier ui` starts the app and opens it. From top to bottom:
1. **Bar**: connection, Auto on/off, Stop, ship in short (fuel, hold, hull, power).
2. **Question**, only when there is one, with its buttons.
3. **Now**: one line, for example "Getting Iron, 1,200 of 5,000 kg". Opens to the single steps: fly to the rock, mine until 60, pick up, haul to base, refine.
4. **Next**: the queue, then what auto mode would do after it.
5. **Add a job**. 6. **Log** of the last messages.

## Modes
1. **Auto on**: queued jobs go first, in order. Queue empty: the tiers decide (15, 17).
2. **Auto off**: only queued jobs run. Queue empty: Rest (15), main power off.
3. Start of `ui`: auto is off, and a queue left from last time is **paused**, not started. Nothing acts before the user presses Auto or "Run queue". That press is the start approval of 11 rule 9, and the goals are shown beside it.
4. Auto off while working: the auto job is interrupted in a safe way (beam off, chunks picked up, ship stopped), then the queue or Rest. Industry jobs run on.
5. **Stop** = key `S`. **Park and stop** = `P`. Take over and resume = `T` and `R`. After a stop the page stays open and can start again.
6. Safety (13), the policy (04), reserves and Rest are the same for manual jobs. A manual job never allows more than auto mode does.

## Jobs
| Kind | Fields | What it does |
|---|---|---|
| `get` | item, amount | the planner with one goal: mines, searches and produces whatever is needed. An ore is only mined; a material such as Iron is mined and refined; an item is also made |
| `go` | known place | flies there, with the checks of 23 |
| `home` | | back to the base, or the last safe place |
| `search` | ore | the growing search of 23 until the ore is found |
| `rest` | | park if hot, power off |

1. `amount` means **extra**: at the first start the goal becomes stock at that moment + amount, and is saved. After a restart the job goes on from there and never begins again.
2. While a job runs, its goal alone is planned; it uses stock down to the reserves, as for tier goals. Its `GoalId` is `manual:<id>` and goes into `ApprovedIds`.
3. With a base: after the last step the ship hauls home. Without one that step does not exist.
4. Impossible from the start (no recipe, no such ore, amount <= 0, does not fit in hold): refused at once with one sentence. Stuck later (3 failures, nothing startable, all leads used): the job becomes `failed` with the reason, the next one starts. It keeps its place and can be tried again.
5. The queue can be reordered, entries removed, the running one skipped (interrupted safely, then `waiting` at the end).
6. `data/queue.json`, atomic, corrupt file to `.bad`. At most 50 entries.

```csharp
public enum ManualKind { Get, Go, Home, Search, Rest } public enum ManualState { Waiting, Running, Paused, Done, Failed }
public sealed record ManualJob(string Id, ManualKind Kind, int? TypeId, string? PlaceId, double Amount, double? GoalStock, ManualState State, string? Text, DateTimeOffset AddedAt);
public interface IJobQueue { IReadOnlyList<ManualJob> All { get; } (ManualJob? Job, string? Refused) Add(ManualKind kind, int? typeId, string? placeId, double amount); bool Remove(string id); bool Move(string id, int to); bool Retry(string id); event Action Changed; }
```

## Activity board
`IActivityBoard` (Automation) holds the whole picture in memory; the orchestrator and jobs write, the UI reads. Writing never waits and never throws.
1. **Now** has a title, the source (auto or manual), progress, and **steps**, all known from the start: the plan gives them, finished ones stay visible.
2. Steps of a `get` job, in the order of the work: per acquisition "Fly to <rock> (<distance>)" or "Search for <ore>", "Wait in the shade" only when needed, "Mine until <n> <ore>", "Pick up the chunks", "Haul to base" only with a base; then per plan step "Refine / Make <n> <item>" and "Collect"; refuel and power where planned.
3. States: `next`, `doing`, `done`, `failed`, `skipped`. Progress with numbers where there are any (units mined, runs done, km to go). A step that is repeated (beam, pick up) is **one** line with a growing number, never a line per beam.
4. Jobs report through `IStepReporter` (`Start(id, text)`, `Progress(id, done, total, unit)`, `End(id, state, text)`), optional constructor parameters, so existing tests keep working. Flying reports distance at most once per second.
5. Production that runs beside the flying is listed under `alongside`.
6. A new plan may change `next` steps, never the finished ones. Safety events replace Now while they last: "Escaping from 6 Caird", "Cooling down in the shade".
7. Texts are plain English for a player: no ids, no internal names.

## Web host
1. Kestrel inside the app (framework reference, no package), **bound to 127.0.0.1 only**, port 5317 or the next free one. `--port`, `--no-browser`.
2. A random key per start: the browser opens `/?k=<key>`, gets an HttpOnly, SameSite=Strict cookie and is redirected to `/`. Every `/api` call needs the cookie. `Host` must be `127.0.0.1:<port>` or `localhost:<port>`; a POST or DELETE needs the header `X-Frontier: 1` and a same-origin `Origin`. Otherwise 403. Reason: any web page in the same browser could otherwise press Start.
3. Content-Security-Policy `default-src 'self'`; no external files, fonts or scripts. Names from the game are data: the page only uses `textContent`.
4. `GET /api/events`: server-sent events, each with the whole state, on change, at most 2 per second, and every 15 s as a sign of life.
5. The page also works without the game: queue, log and settings are visible, and connection says what to do. The app tries to connect every 10 s.

### State
```json
{ "connection": { "state": "connected|no_game|not_paired|baseline|starting", "text": "", "action": "pair|accept_baseline|null" },
  "mode": { "auto": false, "active": false, "takeOver": false, "resting": true },
  "safety": { "level": "clear|hold|stopped", "cooling": false, "text": "" },
  "ship": { "fuel": 1057, "fuelMax": 1997, "cargo": 186.8, "cargoMax": 349.8, "hull": 0.76, "power": false, "place": "Crossing", "temperature": 287 },
  "tier": { "index": 5, "count": 11, "title": "Ore and fuel", "checks": [ { "text": "", "done": true } ] },
  "now": { "title": "", "source": "auto|manual", "jobId": null, "done": 1200, "total": 5000, "unit": "kg", "since": "<iso>",
           "steps": [ { "id": "", "text": "", "state": "next|doing|done|failed|skipped", "done": null, "total": null, "unit": null, "detail": null } ] },
  "alongside": [ { "title": "", "done": 40, "total": 83, "unit": "runs", "endsAt": "<iso>" } ],
  "queue": [ { "id": "", "title": "", "state": "waiting|running|paused|failed", "text": null } ],
  "autoNext": [ { "title": "", "why": "" } ],
  "goals": [ "" ],
  "question": { "id": "", "text": "", "options": [ "Yes", "No" ], "expiresAt": "<iso>" },
  "notice": "what the user should do, or null",
  "log": [ { "at": "<iso>", "text": "", "kind": "info|good|warn|danger" } ] }
```
`ship`, `tier`, `now`, `question` and every number may be null.

### Calls
`POST /api/auto {on}` · `POST /api/queue {kind, typeId?, placeId?, amount?}` (400 with `{error}`) · `DELETE /api/queue/{id}` · `POST /api/queue/{id}/move {to}` · `POST /api/queue/{id}/retry` · `POST /api/queue/run` · `POST /api/skip` · `POST /api/stop` · `POST /api/park` · `POST /api/takeover` · `POST /api/resume` · `POST /api/answer {id, index}` · `POST /api/connect {action}` · `GET /api/items?q=` -> `[{typeId, name, kind: "ore|material|item", unit}]`, at most 20 · `GET /api/places` -> `[{id, name, distanceKm}]`.
`connect pair` sends the pairing request with the scopes of 11 (never `wallet`); the user clicks Allow in the game. `accept_baseline` first shows the differences as a question.

## Structure
`RunSession` (App) builds what `RunCommand` builds today, for both `run` and `ui`; `run` stays as it is for the user.

## Acceptance criteria (fake game, fake clock, test server)
1. Start of `ui`: no act is sent, also with a saved queue, until Auto or "Run queue".
2. `get` 60 Bloom: steps appear in order before the work starts, go from `next` to `doing` to `done`; one "Mine" line whose number grows; job ends `Done`.
3. `get` 5,000 kg Iron: mined, refined, done when stock grew by 5,000, not before.
4. Two jobs and auto on: job 1, job 2, then the tiers. Auto off: after job 2 Rest with power off.
5. Restart in the middle of a job: paused; after "Run queue" only the rest is fetched.
6. Auto off during a beam: beam off, ship stopped, within 15 s; a smelting job runs on.
7. An attack during a manual job: Now shows the escape; afterwards the job goes on.
8. A failed job shows why, the next one starts, retry works.
9. A question is answered on the page: console and Discord close theirs.
10. Request without cookie, with a foreign `Host` or `Origin`, or a POST without the header: 403, nothing happens. The port does not listen on other addresses.
11. Without the game the page opens, shows `no_game`, and jobs can be added. When the game appears it connects by itself, and still nothing acts before the user starts it.
12. `<img onerror>` in a name is shown as text.
