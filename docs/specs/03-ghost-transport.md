# 03 Ghost transport

**Purpose.** Run `ghostprotocol.exe` and turn its output into `GhostReply` and `GhostEvent`. **Project:** Ghost, folder `Transport`.
**Depends on:** 02 (`IGhostTransport`, `GhostRequest`, `GhostReply`, `GhostError`, `GhostEvent`).

## Public interface
```csharp
public sealed record GhostTransportOptions(string ExePath, string Program = "hbrak-frontier", int MaxConcurrentCalls = 4, int? Pid = null, IReadOnlyList<string>? EventFilter = null, int LeaseSeconds = 60);
public sealed class ProcessGhostTransport : IGhostTransport { public ProcessGhostTransport(GhostTransportOptions o, IProcessRunner runner, TimeProvider time, ILogger<ProcessGhostTransport> log); }

public interface IProcessRunner   // seam for tests
{
    Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken ct);
    IAsyncEnumerable<string> StreamLinesAsync(string exe, IReadOnlyList<string> args, CancellationToken ct);   // ends when the process exits
}
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);
public static class GhostCli { /* the only place that builds argument lists */ }
public static class GhostJson { public static long ReadId(JsonElement e); public static JsonNode WriteId(long id); }
```

## Command lines
| Use | Arguments | stdin |
|---|---|---|
| call | `call-json --program <program>` plus `--controller <id>` when `ControllerId` is set | `{"command":"...","arguments":{...}}` |
| events | `events --program <program>` plus `--events A,B,...` when a filter is set | none |
| catalog | `catalog --program <program>` | none |
| claim, renew | `control claim --seconds 60 --program <program> --controller <id>`, same with `renew` | none |
| release, status | `control release --program <program> --controller <id>`, `control status --program <program>` | none |

Source: `docs/samples/cli-help.txt`. `--program` and `--controller` are global options; `--controller` needs `--program`, and the claim persists across calls of the same controller id.
When options has a process id, add `--pid <n>` to every row. Whether an act without a claim is refused is not documented; always pass `--controller` for acts.
Keep all of this in `GhostCli`. It must never build `pilot-task` (a local AI model plays), `cockpit`, `pair` or `connect`. Never use a shell; pass arguments as a list. UTF-8 both ways, no window.

## Behaviour
1. stdout of a successful call is the bare result object, for example `{"containers":[...],"items":[...]}`.
2. Exit code mapping: 0 Ok; 1 GameRefused; 2 BadRequest; 3 NoClient; 4 AmbiguousClient; 5 WaitTimeout; 6 ProtocolMismatch; anything else Unknown.
   Exit 0 with stdout that is not valid JSON gives Unknown with code `bad_output`.
3. On exit 1, parse the error from stdout, or from stderr when stdout is empty or not JSON. Shape: `{"code":...,"data":{"code":"..."},"message":"..."}`.
   `GhostError.Code` is `data.code` if it is a non-empty string, else `code` as text, else `unparsed_error`. Always fill `RawJson`.
4. For other non-zero exits, `Code` is the snake_case outcome name (`no_client`, ...), and the message is trimmed stderr.
5. Timeout: kill the process tree and return Unknown with code `timeout`. The action may still have happened.
   Cancellation by the caller does the same kill, then throws `OperationCanceledException`.
6. Failure to start the exe gives BadRequest with code `exe_not_found`.
7. At most `MaxConcurrentCalls` processes run at once. Normal calls may use all slots but one; Safety calls may use any slot. Waiting time does not count towards the timeout.
8. The transport never retries.

### Events
9. Read the child line by line; skip blank lines. Each line is `{"event":"<name>","time":<unix seconds, fraction>,"payload":{...}}` (see `samples/events.jsonl`). `ReceivedAt` is the local clock, not `time`.
   A missing `payload` becomes an empty object.
10. A line that is not an object, or has no name, becomes an event named `$unparsed` with payload `{"line":"..."}`. Never throw for bad input.
11. Yield `$connected` when the process has started and `$disconnected` (payload `{"exitCode":n}`) when it ends.
    Restart after 1, 2, 4, 8, 15 s (then every 15 s); the delay resets after 60 s of uptime.
12. One consumer is supported. Buffer up to 10,000 events; on overflow drop the oldest and yield `$overflow`.

### Ids
13. `ReadId` accepts a JSON integer or a decimal string, else throws `FormatException`. `WriteId` returns a string when `|id| > 2^53`, otherwise a number.

## Acceptance criteria
1. A call sends exactly the JSON above, with no BOM, and the arguments of the table.
2. Each exit code 0-6 and 99 maps as in rule 2.
3. `{"code":"game_error","data":{"code":"no_ship"},"message":"x"}` on stdout gives code `no_ship`; without `data` gives `game_error`; on stderr only works too.
4. A numeric `code` with no `data` gives its text, for example `-32000`.
5. A timeout gives Unknown/`timeout`, and the runner was told the request's timeout.
6. With 4 slots, 4 pending normal calls run only 3 processes; a Safety call then starts immediately.
7. Both lines of `samples/events.jsonl` give the right name and payload; a garbage line gives `$unparsed` and the stream continues.
8. After the child exits, `$disconnected` is seen, and a restart happens at 1 s and then 2 s of fake time.
9. `ReadId("9223372036849496846")` and the same value as a number are equal; `WriteId` of it is a JSON string, `WriteId(42)` a number.
10. Claim, renew, release and status give exactly the arguments of the table; with a pid, every command contains `--pid`.
11. No test starts the real exe.

## Out of scope
Deciding whether a command is allowed (04), logging (05), the `mcp` transport, `wait`-style commands.
