# 05 Run log and replay

**Purpose.** Record every call, event and decision of a run, and play a recorded run back as a transport.
**Project:** Ghost, folder `RunLog`. **Depends on:** 02 (`IGhostTransport`, `IRunLog`).

## Public interface
```csharp
public sealed class FileRunLog : IRunLog, IAsyncDisposable { public FileRunLog(string rootFolder, TimeProvider time); public string FilePath { get; } }
public sealed class LoggingTransport : IGhostTransport { public LoggingTransport(IGhostTransport inner, IRunLog log); }
public enum ReplayMode { Strict, Lookup }
public sealed class ReplayTransport : IGhostTransport { public static ReplayTransport Load(string path, ReplayMode mode, double eventSpeed = 0); }
```

## File format
`logs/<yyyyMMdd-HHmmss>/run.jsonl` (local time, `-2`, `-3` appended on collision). One JSON object per line:
```json
{"seq":12,"t":"2026-12-16T20:39:01.123Z","kind":"call","data":{"id":7,"command":"list_cargo","arguments":{},"priority":"Normal"}}
{"seq":13,"t":"...","kind":"result","data":{"id":7,"outcome":"Ok","ms":182,"result":{}}}
{"seq":14,"t":"...","kind":"event","data":{"name":"fuel_low","payload":{}}}
```
Kinds written here: `run_start` (first line: app version, machine time zone, exe path), `call`, `result` (with `error` as code, message, raw), `control`, `event`.
Other units write `decision`, `snapshot`, `plan`, `step`, `safety`, `note` through `IRunLog`.

## Behaviour
1. `seq` starts at 1 and has no gaps. A `call` line is on disk before the inner call starts.
2. Lines are written by one background writer and flushed after every `call`, `control`, `safety` line and at least once per second.
3. `Write` never throws and never blocks for more than 50 ms. On a disk failure, log one error to the console and drop lines; the app keeps running, and the next `note` after recovery says how many lines were lost.
4. Results are stored untouched, so a replay sees the same JSON. Results over 20 KB that are identical to the previous result of the same command and arguments
   are stored as `{"same_as":<id>}`; replay resolves the reference.
5. Catalog replies store only length and SHA-256.
6. Rotate to `run.002.jsonl`, ... at 100 MB. `Load` accepts a folder or a file and reads all parts in order.
7. The log may contain names and locations of players. It is local only; nothing uploads it.

### Replay
8. `Strict`: the n-th call must have the same command and (canonical JSON) arguments as the n-th recorded call, otherwise return Unknown with code `replay_mismatch` and name both calls.
   Calls recorded concurrently (overlapping call/result) may arrive in any order within that group.
9. `Lookup`: return the results recorded for the same command and arguments, in order, repeating the last one. Nothing recorded: Unknown/`replay_missing`.
10. `EventsAsync` yields recorded events in order; `eventSpeed` 0 = no delay, 1 = recorded pace.
11. Replay never starts a process. A truncated last line is ignored.

## Acceptance criteria
1. A call that never returns still has its `call` line on disk.
2. Logging 5 calls and 3 events and replaying them `Strict` gives equal outcomes, results, errors and events.
3. A changed argument in `Strict` mode gives `replay_mismatch`.
4. In `Lookup` mode, two recorded `list_cargo` results come back in order, then the second repeats.
5. `same_as` results replay as the full JSON.
6. Removing the last 10 bytes of the file does not prevent loading.
7. With an unwritable folder, `Write` does not throw and calls still go through.
8. 1,000 concurrent `Write` calls give 1,000 valid lines with consecutive `seq`.

## Out of scope
Log viewer, uploads, deleting old logs.
