using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.RunLog;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static HBRAK.Frontier.Tests.Support.FileKit;
using static HBRAK.Frontier.Tests.Support.Settling;

namespace HBRAK.Frontier.Tests.Spec05;

public class RunLogReplayTests : IDisposable
{
    private readonly TempDir dir = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 16, 20, 39, 1, TimeSpan.Zero));

    public RunLogReplayTests() => time.SetLocalTimeZone(TimeZoneInfo.Utc);
    public void Dispose() => dir.Dispose();

    private static GhostRequest Req(string command, JsonObject? args = null, CallPriority p = CallPriority.Normal) =>
        new(command, args ?? new JsonObject(), TimeSpan.FromSeconds(5), null, p);

    private static GhostEvent Ev(string name, string payload) => new(name, DateTimeOffset.UnixEpoch, Json(payload));

    private static async Task<List<GhostReply>> Run(IGhostTransport t, params GhostRequest[] requests)
    {
        var list = new List<GhostReply>();
        foreach (var r in requests) list.Add(await t.CallAsync(r, default));
        return list;
    }

    private static async Task<List<GhostEvent>> Events(IGhostTransport t)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var list = new List<GhostEvent>();
        await foreach (var e in t.EventsAsync(cts.Token)) list.Add(e);
        return list;
    }

    private static string Text(GhostReply r) => r.Result?.GetRawText() ?? "<none>";

    // ------------------------------------------------------------------ file location and format

    [Fact]
    public async Task C05_File_LivesInATimestampedFolderAsRunJsonl_AndCollisionsGetASuffix()
    {
        await using var a = new FileRunLog(dir.Path, time);
        await using var b = new FileRunLog(dir.Path, time);
        a.Write("note", new JsonObject { ["x"] = 1 });
        b.Write("note", new JsonObject { ["x"] = 2 });

        Assert.Equal("run.jsonl", Path.GetFileName(a.FilePath));
        Assert.Equal("run.jsonl", Path.GetFileName(b.FilePath));
        var folderA = Path.GetFileName(Path.GetDirectoryName(a.FilePath))!;
        var folderB = Path.GetFileName(Path.GetDirectoryName(b.FilePath))!;
        Assert.Matches(@"^20261216-203901$", folderA);
        Assert.Equal(folderA + "-2", folderB);
        Assert.StartsWith(Path.GetFullPath(dir.Path), Path.GetFullPath(a.FilePath));
    }

    [Fact]
    public async Task C05_1_SeqStartsAtOneHasNoGapsAndTimestampsAreUtcIso()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport();
        var t = new LoggingTransport(inner, log);
        await Run(t, Req("list_cargo"), Req("list_modules"));
        log.Write("decision", new JsonObject { ["why"] = "test" });
        await log.DisposeAsync();

        var lines = ReadLog(log.FilePath);
        Assert.True(lines.Count >= 5);
        Assert.Equal(Enumerable.Range(1, lines.Count).Select(i => (long)i), lines.Select(l => l.Seq()));
        foreach (var l in lines)
        {
            var stamp = (string)l["t"]!;
            Assert.EndsWith("Z", stamp);
            Assert.True(DateTimeOffset.TryParse(stamp, out _));
        }
    }

    [Fact]
    public async Task C05_CallAndResultLinesCarryTheDocumentedFields()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = r => Task.FromResult(ScriptedTransport.Ok("{\"n\":1}")) };
        var t = new LoggingTransport(inner, log);
        await t.CallAsync(Req("list_cargo", new JsonObject { ["a"] = 1 }, CallPriority.Safety), default);
        await log.DisposeAsync();

        var lines = ReadLog(log.FilePath);
        var call = lines.Single(l => l.Kind() == "call");
        var result = lines.Single(l => l.Kind() == "result");
        Assert.Equal("list_cargo", (string)call.Data()["command"]!);
        Assert.Equal(1, (int)call.Data()["arguments"]!["a"]!);
        Assert.Equal("Safety", (string)call.Data()["priority"]!);
        Assert.Equal((long)call.Data()["id"]!, (long)result.Data()["id"]!);
        Assert.Equal("Ok", (string)result.Data()["outcome"]!);
        Assert.NotNull(result.Data()["ms"]);
        Assert.Equal(1, (int)result.Data()["result"]!["n"]!);
        Assert.True(lines.IndexOf(call) < lines.IndexOf(result));
    }

    [Fact]
    public async Task C05_ErrorsAreLoggedWithCodeMessageAndRaw()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = r => Task.FromResult(ScriptedTransport.Fail(GhostOutcome.GameRefused, "no_ship", "no ship here", "{\"raw\":true}")) };
        await new LoggingTransport(inner, log).CallAsync(Req("list_cargo"), default);
        await log.DisposeAsync();
        var result = ReadLog(log.FilePath).Single(l => l.Kind() == "result").Data();
        Assert.Equal("GameRefused", (string)result["outcome"]!);
        Assert.Equal("no_ship", (string)result["error"]!["code"]!);
        Assert.Equal("no ship here", (string)result["error"]!["message"]!);
        Assert.NotNull(result["error"]!["raw"]);
    }

    [Fact]
    public async Task C05_ControlCallsAreLoggedAsKindControl_AndEventsAsKindEvent()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport();
        inner.Events.Add(Ev("fuel_low", "{\"fuel\":10}"));
        var t = new LoggingTransport(inner, log);
        await t.ControlAsync(ControlVerb.Claim, "ctrl", default);
        await Events(t);
        await log.DisposeAsync();
        var lines = ReadLog(log.FilePath);
        Assert.Contains(lines, l => l.Kind() == "control");
        var ev = lines.Single(l => l.Kind() == "event").Data();
        Assert.Equal("fuel_low", (string)ev["name"]!);
        Assert.Equal(10, (int)ev["payload"]!["fuel"]!);
    }

    [Fact]
    public async Task C05_OtherUnitsWriteTheirOwnKindsThroughIRunLog()
    {
        var log = new FileRunLog(dir.Path, time);
        foreach (var kind in new[] { "decision", "snapshot", "plan", "step", "safety", "note" })
            log.Write(kind, new JsonObject { ["kind_is"] = kind, ["nested"] = new JsonObject { ["a"] = new JsonArray(1, 2) } });
        await log.DisposeAsync();
        var lines = ReadLog(log.FilePath).Where(l => l.Kind() != "run_start").ToList();
        Assert.Equal(new[] { "decision", "snapshot", "plan", "step", "safety", "note" }, lines.Select(l => l.Kind()));
        Assert.All(lines, l => Assert.Equal(l.Kind(), (string)l.Data()["kind_is"]!));
        Assert.Equal(2, (int)lines[0].Data()["nested"]!["a"]![1]!);
    }

    [Fact]
    public async Task C05_CatalogRepliesStoreOnlyLengthAndSha256()
    {
        var log = new FileRunLog(dir.Path, time);
        var big = "{\"commands\":[{\"name\":\"UNIQUE_MARKER_" + new string('x', 40_000) + "\"}]}";
        var inner = new ScriptedTransport { Catalog = () => ScriptedTransport.Ok(big) };
        var reply = await new LoggingTransport(inner, log).CatalogAsync(default);
        await log.DisposeAsync();

        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.Equal(big, reply.Result!.Value.GetRawText());               // the caller still gets everything
        var text = ReadShared(log.FilePath);
        Assert.DoesNotContain("UNIQUE_MARKER_", text);
        Assert.True(text.Length < 5_000, $"log is {text.Length} chars");
        Assert.Matches(new Regex("[0-9a-fA-F]{64}"), text);
    }

    // ------------------------------------------------------------------ criterion 1

    [Fact]
    public async Task C05_1_ACallThatNeverReturnsStillHasItsCallLineOnDisk()
    {
        var log = new FileRunLog(dir.Path, time);
        var never = new TaskCompletionSource<GhostReply>();
        var inner = new ScriptedTransport { Handler = _ => never.Task };
        var pending = new LoggingTransport(inner, log).CallAsync(Req("start_job", new JsonObject { ["runs"] = 1 }), default);

        await WaitFor(() => File.Exists(log.FilePath) && ReadShared(log.FilePath).Contains("start_job"));
        var lines = ReadLog(log.FilePath);
        var call = lines.Single(l => l.Kind() == "call");
        Assert.Equal("start_job", (string)call.Data()["command"]!);
        Assert.DoesNotContain(lines, l => l.Kind() == "result");
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, inner.CallCount);

        never.SetResult(ScriptedTransport.Ok("{}"));
        await pending;
        await log.DisposeAsync();
    }

    // ------------------------------------------------------------------ criterion 2

    [Fact]
    public async Task C05_2_FiveCallsAndThreeEventsReplayStrictWithEqualOutcomesResultsErrorsAndEvents()
    {
        var log = new FileRunLog(dir.Path, time);
        var script = new Queue<GhostReply>(new[]
        {
            ScriptedTransport.Ok("{\"containers\":[],\"items\":[1,2]}"),
            ScriptedTransport.Fail(GhostOutcome.GameRefused, "no_ship", "no ship", "{\"code\":\"game_error\",\"data\":{\"code\":\"no_ship\"}}"),
            ScriptedTransport.Ok("{\"fuel\":499.4584,\"deep\":{\"a\":[1,2,{\"b\":null}]},\"text\":\"é ü\"}"),
            ScriptedTransport.Fail(GhostOutcome.Unknown, "timeout", "timed out", "timeout"),
            ScriptedTransport.Ok("{\"n\":2}")
        });
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(script.Dequeue()) };
        inner.Events.Add(Ev("fuel_low", "{\"fuel\":10}"));
        inner.Events.Add(Ev("hull_low", "{}"));
        inner.Events.Add(Ev("ship_lost", "{\"who\":\"me\",\"n\":[1,2]}"));
        var logging = new LoggingTransport(inner, log);

        var requests = new[]
        {
            Req("list_cargo"), Req("start_job", new JsonObject { ["runs"] = 2, ["recipe_id"] = 13 }), Req("get_vitals"),
            Req("stop_job", new JsonObject { ["now"] = true }, CallPriority.Safety), Req("list_cargo", new JsonObject { ["a"] = 1 })
        };
        var recorded = await Run(logging, requests);
        var recordedEvents = await Events(logging);
        await log.DisposeAsync();

        var replay = ReplayTransport.Load(log.FilePath, ReplayMode.Strict);
        var replayed = await Run(replay, requests);
        var replayedEvents = await Events(replay);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(recorded[i].Outcome, replayed[i].Outcome);
            Assert.Equal(recorded[i].Error?.Code, replayed[i].Error?.Code);
            Assert.Equal(recorded[i].Error?.Message, replayed[i].Error?.Message);
            Assert.Equal(recorded[i].Error?.RawJson, replayed[i].Error?.RawJson);
            Assert.True(JsonNode.DeepEquals(recorded[i].Result is { } a ? JsonNode.Parse(a.GetRawText()) : null, replayed[i].Result is { } b ? JsonNode.Parse(b.GetRawText()) : null), Text(replayed[i]));
        }
        var names = replayedEvents.Select(e => e.Name).Where(n => !n.StartsWith('$')).ToList();
        Assert.Equal(new[] { "fuel_low", "hull_low", "ship_lost" }, names);
        var payloads = replayedEvents.Where(e => !e.Name.StartsWith('$')).Select(e => e.Payload.GetRawText()).ToList();
        Assert.Equal(recordedEvents.Where(e => !e.Name.StartsWith('$')).Select(e => e.Payload.GetRawText()), payloads);
    }

    [Fact]
    public async Task C05_ResultsAreStoredUntouched_NumbersKeepTheirText()
    {
        var log = new FileRunLog(dir.Path, time);
        const string json = "{\"a\":1.0,\"b\":9223372036849496846,\"c\":\"\\u00e9\",\"d\":[],\"e\":1e5,\"f\":-0.0}";
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(ScriptedTransport.Ok(json)) };
        await new LoggingTransport(inner, log).CallAsync(Req("get_vitals"), default);
        await log.DisposeAsync();
        var replay = ReplayTransport.Load(log.FilePath, ReplayMode.Strict);
        var r = await replay.CallAsync(Req("get_vitals"), default);
        Assert.Equal(1.0, r.Result!.Value.GetProperty("a").GetDouble());
        Assert.Equal(9223372036849496846L, r.Result.Value.GetProperty("b").GetInt64());
        Assert.Equal("é", r.Result.Value.GetProperty("c").GetString());
        Assert.Equal(100000, r.Result.Value.GetProperty("e").GetDouble());
        Assert.Equal("1.0", r.Result.Value.GetProperty("a").GetRawText());
    }

    // ------------------------------------------------------------------ criterion 3

    [Fact]
    public async Task C05_3_AChangedArgumentInStrictModeGivesReplayMismatch()
    {
        var path = await RecordSimple(Req("list_cargo", new JsonObject { ["a"] = 1 }), Req("list_modules"));
        var replay = ReplayTransport.Load(path, ReplayMode.Strict);
        var reply = await replay.CallAsync(Req("list_cargo", new JsonObject { ["a"] = 2 }), default);
        Assert.Equal(GhostOutcome.Unknown, reply.Outcome);
        Assert.Equal("replay_mismatch", reply.Error!.Code);
        Assert.Contains("list_cargo", reply.Error.Message);
    }

    [Fact]
    public async Task C05_3_ADifferentCommandMismatchesAndTheMessageNamesBothCalls()
    {
        var path = await RecordSimple(Req("list_cargo"), Req("list_modules"));
        var replay = ReplayTransport.Load(path, ReplayMode.Strict);
        var reply = await replay.CallAsync(Req("get_vitals"), default);
        Assert.Equal("replay_mismatch", reply.Error!.Code);
        Assert.Contains("list_cargo", reply.Error.Message);                // the recorded call
        Assert.Contains("get_vitals", reply.Error.Message);                // the actual call
    }

    [Fact]
    public async Task C05_8_StrictComparesArgumentsAsCanonicalJsonSoKeyOrderDoesNotMatter()
    {
        var path = await RecordSimple(Req("start_job", JsonNode.Parse("{\"runs\":2,\"recipe_id\":13,\"nested\":{\"b\":1,\"a\":2}}")!.AsObject()));
        var replay = ReplayTransport.Load(path, ReplayMode.Strict);
        var reply = await replay.CallAsync(Req("start_job", JsonNode.Parse("{\"nested\":{\"a\":2,\"b\":1},\"recipe_id\":13,\"runs\":2}")!.AsObject()), default);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
    }

    [Fact]
    public async Task C05_8_StrictCallsRecordedConcurrentlyMayArriveInAnyOrder()
    {
        var log = new FileRunLog(dir.Path, time);
        var gates = new Dictionary<string, TaskCompletionSource<GhostReply>>
        {
            ["list_cargo"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["list_modules"] = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var inner = new ScriptedTransport { Handler = r => gates[r.Command].Task };
        var t = new LoggingTransport(inner, log);
        var a = t.CallAsync(Req("list_cargo"), default);
        var b = t.CallAsync(Req("list_modules"), default);
        await WaitFor(() => CallLineCount(log.FilePath) >= 2);   // both call lines are on disk
        gates["list_modules"].SetResult(ScriptedTransport.Ok("{\"which\":\"modules\"}"));
        gates["list_cargo"].SetResult(ScriptedTransport.Ok("{\"which\":\"cargo\"}"));
        await Task.WhenAll(a, b);
        await log.DisposeAsync();

        var replay = ReplayTransport.Load(log.FilePath, ReplayMode.Strict);
        var second = await replay.CallAsync(Req("list_modules"), default);      // reverse of the recorded call order
        var first = await replay.CallAsync(Req("list_cargo"), default);
        Assert.Equal(GhostOutcome.Ok, second.Outcome);
        Assert.Equal("modules", second.Result!.Value.GetProperty("which").GetString());
        Assert.Equal("cargo", first.Result!.Value.GetProperty("which").GetString());
    }

    private static int CallLineCount(string path)
    {
        try { return File.Exists(path) ? ReadLog(path).Count(l => l.Kind() == "call") : 0; }
        catch (JsonException) { return 0; }
    }

    private async Task<string> RecordSimple(params GhostRequest[] requests)
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = r => Task.FromResult(ScriptedTransport.Ok("{\"command\":\"" + r.Command + "\"}")) };
        await Run(new LoggingTransport(inner, log), requests);
        await log.DisposeAsync();
        return log.FilePath;
    }

    // ------------------------------------------------------------------ criterion 4

    [Fact]
    public async Task C05_4_LookupReturnsRecordedResultsInOrderThenRepeatsTheLast()
    {
        var log = new FileRunLog(dir.Path, time);
        var n = 0;
        var inner = new ScriptedTransport { Handler = r => Task.FromResult(ScriptedTransport.Ok("{\"n\":" + (++n) + "}")) };
        await Run(new LoggingTransport(inner, log), Req("list_cargo"), Req("list_cargo"));
        await log.DisposeAsync();

        var replay = ReplayTransport.Load(log.FilePath, ReplayMode.Lookup);
        var seen = new List<int>();
        for (var i = 0; i < 4; i++) seen.Add((await replay.CallAsync(Req("list_cargo"), default)).Result!.Value.GetProperty("n").GetInt32());
        Assert.Equal(new[] { 1, 2, 2, 2 }, seen);
    }

    [Fact]
    public async Task C05_9_LookupWithNothingRecordedIsUnknownReplayMissing_PerCommandAndArguments()
    {
        var path = await RecordSimple(Req("list_cargo", new JsonObject { ["a"] = 1 }));
        var replay = ReplayTransport.Load(path, ReplayMode.Lookup);
        var other = await replay.CallAsync(Req("list_modules"), default);
        Assert.Equal(GhostOutcome.Unknown, other.Outcome);
        Assert.Equal("replay_missing", other.Error!.Code);
        var otherArgs = await replay.CallAsync(Req("list_cargo", new JsonObject { ["a"] = 2 }), default);
        Assert.Equal("replay_missing", otherArgs.Error!.Code);
        Assert.Equal(GhostOutcome.Ok, (await replay.CallAsync(Req("list_cargo", new JsonObject { ["a"] = 1 }), default)).Outcome);
    }

    [Fact]
    public async Task C05_9_LookupDoesNotCareAboutTheOrderBetweenDifferentCommands()
    {
        var path = await RecordSimple(Req("list_cargo"), Req("list_modules"), Req("get_vitals"));
        var replay = ReplayTransport.Load(path, ReplayMode.Lookup);
        foreach (var c in new[] { "get_vitals", "list_cargo", "list_modules" })
            Assert.Equal(c, (await replay.CallAsync(Req(c), default)).Result!.Value.GetProperty("command").GetString());
    }

    // ------------------------------------------------------------------ criterion 5

    [Fact]
    public async Task C05_5_BigIdenticalResultsAreStoredAsSameAsAndReplayAsTheFullJson()
    {
        var log = new FileRunLog(dir.Path, time);
        var big = "{\"blob\":\"" + new string('z', 25_000) + "\"}";
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(ScriptedTransport.Ok(big)) };
        var t = new LoggingTransport(inner, log);
        await Run(t, Req("list_cargo"), Req("list_cargo"), Req("list_cargo", new JsonObject { ["other"] = true }), Req("list_cargo"));
        await log.DisposeAsync();

        var lines = ReadLog(log.FilePath);
        var calls = lines.Where(l => l.Kind() == "call").ToList();
        var results = lines.Where(l => l.Kind() == "result").ToList();
        Assert.Equal(4, results.Count);
        Assert.NotNull(results[0].Data()["result"]!["blob"]);                                          // first is stored in full
        Assert.Equal((long)calls[0].Data()["id"]!, (long)results[1].Data()["result"]!["same_as"]!);     // second refers to it
        Assert.NotNull(results[2].Data()["result"]!["blob"]);                                          // other arguments: stored in full
        Assert.Equal((long)calls[0].Data()["id"]!, (long)results[3].Data()["result"]!["same_as"]!);     // same command and arguments as the first
        Assert.True(new FileInfo(log.FilePath).Length < 3 * big.Length, "same_as saved space");

        foreach (var mode in new[] { ReplayMode.Strict, ReplayMode.Lookup })
        {
            var replay = ReplayTransport.Load(log.FilePath, mode);
            foreach (var r in await Run(replay, Req("list_cargo"), Req("list_cargo"), Req("list_cargo", new JsonObject { ["other"] = true }), Req("list_cargo")))
                Assert.Equal(big, r.Result!.Value.GetRawText());
        }
    }

    [Fact]
    public async Task C05_4_SmallIdenticalResultsAreNeverReplacedBySameAs()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(ScriptedTransport.Ok("{\"small\":true}")) };
        await Run(new LoggingTransport(inner, log), Req("list_cargo"), Req("list_cargo"));
        await log.DisposeAsync();
        Assert.DoesNotContain("same_as", ReadShared(log.FilePath));
    }

    [Fact]
    public async Task C05_4_BigResultsThatDifferAreNotReplacedBySameAs()
    {
        var log = new FileRunLog(dir.Path, time);
        var n = 0;
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(ScriptedTransport.Ok("{\"i\":" + (++n) + ",\"blob\":\"" + new string('q', 25_000) + "\"}")) };
        await Run(new LoggingTransport(inner, log), Req("list_cargo"), Req("list_cargo"));
        await log.DisposeAsync();
        Assert.DoesNotContain("same_as", ReadShared(log.FilePath));
    }

    // ------------------------------------------------------------------ criterion 6

    [Fact]
    public async Task C05_6_RemovingTheLastTenBytesOfTheFileDoesNotPreventLoading()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = r => Task.FromResult(ScriptedTransport.Ok("{\"command\":\"" + r.Command + "\"}")) };
        await Run(new LoggingTransport(inner, log), Req("list_cargo"), Req("list_modules"), Req("get_vitals"));
        await log.DisposeAsync();

        using (var fs = new FileStream(log.FilePath, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length - 10);

        var replay = ReplayTransport.Load(log.FilePath, ReplayMode.Strict);
        Assert.Equal("list_cargo", (await replay.CallAsync(Req("list_cargo"), default)).Result!.Value.GetProperty("command").GetString());
        Assert.Equal("list_modules", (await replay.CallAsync(Req("list_modules"), default)).Result!.Value.GetProperty("command").GetString());
    }

    [Fact]
    public async Task C05_11_ATruncatedLastLineIsIgnoredWhetherOrNotItEndsInANewline()
    {
        var folder = dir.File("hand");
        Directory.CreateDirectory(folder);
        var lines = new[]
        {
            Line(1, "run_start", "{}"),
            Line(2, "call", "{\"id\":1,\"command\":\"list_cargo\",\"arguments\":{},\"priority\":\"Normal\"}"),
            Line(3, "result", "{\"id\":1,\"outcome\":\"Ok\",\"ms\":5,\"result\":{\"n\":1}}"),
            "{\"seq\":4,\"t\":\"2026-12-16T20:39:01.123Z\",\"kind\":\"call\",\"data\":{\"id\":2,\"comm"
        };
        File.WriteAllText(Path.Combine(folder, "run.jsonl"), string.Join("\n", lines), new UTF8Encoding(false));
        var replay = ReplayTransport.Load(folder, ReplayMode.Strict);
        var r = await replay.CallAsync(Req("list_cargo"), default);
        Assert.Equal(1, r.Result!.Value.GetProperty("n").GetInt32());
    }

    private static string Line(int seq, string kind, string data) => $"{{\"seq\":{seq},\"t\":\"2026-12-16T20:39:01.123Z\",\"kind\":\"{kind}\",\"data\":{data}}}";

    [Fact]
    public async Task C05_6_LoadAcceptsAFolderOrAFileAndReadsAllPartsInOrder()
    {
        var folder = dir.File("parts");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run.jsonl"), string.Join("\n", new[]
        {
            Line(1, "run_start", "{}"),
            Line(2, "call", "{\"id\":1,\"command\":\"list_cargo\",\"arguments\":{},\"priority\":\"Normal\"}"),
            Line(3, "result", "{\"id\":1,\"outcome\":\"Ok\",\"ms\":5,\"result\":{\"part\":1}}"),
            Line(4, "event", "{\"name\":\"fuel_low\",\"payload\":{\"p\":1}}")
        }) + "\n");
        File.WriteAllText(Path.Combine(folder, "run.002.jsonl"), string.Join("\n", new[]
        {
            Line(5, "call", "{\"id\":2,\"command\":\"list_modules\",\"arguments\":{},\"priority\":\"Normal\"}"),
            Line(6, "result", "{\"id\":2,\"outcome\":\"Ok\",\"ms\":5,\"result\":{\"part\":2}}"),
            Line(7, "event", "{\"name\":\"hull_low\",\"payload\":{\"p\":2}}")
        }) + "\n");

        var replay = ReplayTransport.Load(folder, ReplayMode.Strict);
        Assert.Equal(1, (await replay.CallAsync(Req("list_cargo"), default)).Result!.Value.GetProperty("part").GetInt32());
        Assert.Equal(2, (await replay.CallAsync(Req("list_modules"), default)).Result!.Value.GetProperty("part").GetInt32());
        Assert.Equal(new[] { "fuel_low", "hull_low" }, (await Events(replay)).Select(e => e.Name).Where(n => !n.StartsWith('$')));

        var fromFile = ReplayTransport.Load(Path.Combine(folder, "run.jsonl"), ReplayMode.Lookup);
        Assert.Equal(1, (await fromFile.CallAsync(Req("list_cargo"), default)).Result!.Value.GetProperty("part").GetInt32());
        Assert.Equal(2, (await fromFile.CallAsync(Req("list_modules"), default)).Result!.Value.GetProperty("part").GetInt32());   // the first file reaches its siblings
    }

    [Fact]
    public async Task C05_Replay_ErrorsAreRebuiltFromCodeMessageAndRaw()
    {
        var folder = dir.File("err");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run.jsonl"), string.Join("\n", new[]
        {
            Line(1, "call", "{\"id\":1,\"command\":\"start_job\",\"arguments\":{},\"priority\":\"Normal\"}"),
            Line(2, "result", "{\"id\":1,\"outcome\":\"GameRefused\",\"ms\":5,\"error\":{\"code\":\"missing_input\",\"message\":\"need more\",\"raw\":\"{\\\"code\\\":\\\"x\\\"}\"}}")
        }) + "\n");
        var r = await ReplayTransport.Load(folder, ReplayMode.Strict).CallAsync(Req("start_job"), default);
        Assert.Equal(GhostOutcome.GameRefused, r.Outcome);
        Assert.Equal("missing_input", r.Error!.Code);
        Assert.Equal("need more", r.Error.Message);
        Assert.Equal("{\"code\":\"x\"}", r.Error.RawJson);
        Assert.Null(r.Result);
    }

    [Fact]
    public async Task C05_10_EventSpeedZeroReplaysWithoutAnyDelay()
    {
        var folder = dir.File("ev");
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var stamp = new DateTimeOffset(2026, 12, 16, 10 + i, 0, 0, TimeSpan.Zero).ToString("O");
            lines.Add($"{{\"seq\":{i + 1},\"t\":\"{stamp}\",\"kind\":\"event\",\"data\":{{\"name\":\"e{i}\",\"payload\":{{\"i\":{i}}}}}}}");
        }
        File.WriteAllText(Path.Combine(folder, "run.jsonl"), string.Join("\n", lines) + "\n");
        var sw = Stopwatch.StartNew();
        var events = (await Events(ReplayTransport.Load(folder, ReplayMode.Strict, eventSpeed: 0))).Where(e => !e.Name.StartsWith('$')).ToList();
        Assert.Equal(new[] { "e0", "e1", "e2", "e3", "e4" }, events.Select(e => e.Name));
        Assert.Equal(3, events[3].Payload.GetProperty("i").GetInt32());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------ criteria 7 and 8

    [Fact]
    public async Task C05_7_WithAnUnwritableFolderWriteDoesNotThrowAndCallsStillGoThrough()
    {
        var blocker = dir.File("not-a-folder");
        File.WriteAllText(blocker, "I am a file");
        var root = Path.Combine(blocker, "logs");

        var log = new FileRunLog(root, time);
        var inner = new ScriptedTransport { Handler = _ => Task.FromResult(ScriptedTransport.Ok("{\"ok\":true}")) };
        var t = new LoggingTransport(inner, log);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 50; i++) log.Write("note", new JsonObject { ["i"] = i });
        var reply = await t.CallAsync(Req("list_cargo"), default);
        await Settle(5);
        for (var i = 0; i < 50; i++) log.Write("note", new JsonObject { ["i"] = i });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "Write never blocks");
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.True(reply.Result!.Value.GetProperty("ok").GetBoolean());
        await log.DisposeAsync();                                           // does not throw either
    }

    [Fact]
    public async Task C05_8_ThousandConcurrentWritesGiveThousandValidLinesWithConsecutiveSeq()
    {
        var log = new FileRunLog(dir.Path, time);
        Parallel.For(0, 1000, i => log.Write("note", new JsonObject { ["i"] = i, ["text"] = "line " + i }));
        await log.DisposeAsync();

        var lines = ReadLog(log.FilePath);                                  // every line parses
        var notes = lines.Where(l => l.Kind() == "note").ToList();
        Assert.Equal(1000, notes.Count);
        Assert.Equal(Enumerable.Range(1, lines.Count).Select(i => (long)i), lines.Select(l => l.Seq()));
        Assert.Equal(Enumerable.Range(0, 1000), notes.Select(l => (int)l.Data()["i"]!).OrderBy(i => i));
    }

    [Fact]
    public async Task C05_2_ConcurrentCallsAreLoggedWithDistinctIdsAndMatchingResults()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport { Handler = async r => { await Task.Yield(); return ScriptedTransport.Ok("{\"c\":\"" + r.Command + "\"}"); } };
        var t = new LoggingTransport(inner, log);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => t.CallAsync(Req("cmd" + i), default)));
        await log.DisposeAsync();
        var lines = ReadLog(log.FilePath);
        var calls = lines.Where(l => l.Kind() == "call").ToDictionary(l => (long)l.Data()["id"]!, l => (string)l.Data()["command"]!);
        var results = lines.Where(l => l.Kind() == "result").ToList();
        Assert.Equal(50, calls.Count);
        Assert.Equal(50, results.Count);
        Assert.All(results, r => Assert.Equal(calls[(long)r.Data()["id"]!], (string)r.Data()["result"]!["c"]!));
        Assert.Equal(Enumerable.Range(1, lines.Count).Select(i => (long)i), lines.Select(l => l.Seq()));
    }

    // ------------------------------------------------------------------ lines on disk without disposing

    [Fact]
    public async Task C05_2_CallLinesAreFlushedWithoutWaitingForDispose()
    {
        var log = new FileRunLog(dir.Path, time);
        var inner = new ScriptedTransport();
        await new LoggingTransport(inner, log).CallAsync(Req("list_cargo"), default);
        await WaitFor(() => File.Exists(log.FilePath) && ReadShared(log.FilePath).Contains("list_cargo"));
        await log.DisposeAsync();
    }
}
