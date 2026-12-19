using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using HBRAK.Frontier.Tests.Support;
using HBRAK.Frontier.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static HBRAK.Frontier.Tests.Support.Settling;

namespace HBRAK.Frontier.Tests.Spec03;

public class ProcessGhostTransportTests
{
    private const string Exe = @"C:\fake\ghostprotocol-not-started.exe";

    private static (ProcessGhostTransport T, FakeProcessRunner R, FakeTimeProvider Time) Make(GhostTransportOptions? o = null)
    {
        var runner = new FakeProcessRunner();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var t = new ProcessGhostTransport(o ?? new GhostTransportOptions(Exe), runner, time, NullLogger<ProcessGhostTransport>.Instance);
        return (t, runner, time);
    }

    private static GhostRequest Req(string command = "list_cargo", JsonObject? args = null, string? controller = null, CallPriority p = CallPriority.Normal, double seconds = 7) =>
        new(command, args ?? new JsonObject(), TimeSpan.FromSeconds(seconds), controller, p);

    // ------------------------------------------------------------------ 1 command line and stdin

    [Fact]
    public async Task C03_1_CallSendsExactlyTheJsonAndTheArgumentsOfTheTable()
    {
        var (t, r, _) = Make();
        var args = new JsonObject { ["module_id"] = 1000000480254, ["name"] = "Zoë", ["nested"] = new JsonObject { ["a"] = 1 } };
        var reply = await t.CallAsync(Req("start_job", args, "ctrl-1"), default);

        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var call = Assert.Single(r.Calls);
        Assert.Equal(Exe, call.Exe);
        Assert.Equal(new[] { "call-json", "--program", "hbrak-frontier", "--controller", "ctrl-1" }, call.Args);
        Assert.NotNull(call.Stdin);
        Assert.False(call.Stdin!.StartsWith('\uFEFF'), "no BOM");
        var sent = JsonNode.Parse(call.Stdin)!;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["command"] = "start_job", ["arguments"] = args.DeepClone() }, sent), call.Stdin);
        Assert.Equal(new[] { "arguments", "command" }, sent.AsObject().Select(p => p.Key).OrderBy(x => x));
    }

    [Fact]
    public async Task C03_1_CallWithoutControllerHasNoControllerOption()
    {
        var (t, r, _) = Make();
        await t.CallAsync(Req(), default);
        Assert.Equal(new[] { "call-json", "--program", "hbrak-frontier" }, r.Calls[0].Args);
    }

    [Fact]
    public async Task C03_1_ProgramAndPidComeFromTheOptions()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, "my-program", Pid: 4242));
        await t.CallAsync(Req(controller: "c"), default);
        var a = r.Calls[0].Args.ToList();
        Assert.Equal("call-json", a[0]);
        Assert.Equal("my-program", a[a.IndexOf("--program") + 1]);
        Assert.Equal("4242", a[a.IndexOf("--pid") + 1]);
        Assert.Equal("c", a[a.IndexOf("--controller") + 1]);
    }

    [Fact]
    public async Task C03_1_OnlyTheFourDocumentedSubcommandsAreEverBuilt()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, EventFilter: new[] { "fuel_low" }));
        await t.CallAsync(Req(), default);
        await t.ControlAsync(ControlVerb.Claim, "c", default);
        await t.ControlAsync(ControlVerb.Renew, "c", default);
        await t.ControlAsync(ControlVerb.Release, "c", default);
        await t.ControlAsync(ControlVerb.Status, "c", default);
        await t.CatalogAsync(default);
        var allowed = new[] { "call-json", "control", "catalog", "events" };
        Assert.All(r.Calls, c => Assert.Contains(c.Args[0], allowed));
        Assert.DoesNotContain(r.Calls, c => c.Args.Any(a => a is "pilot-task" or "cockpit" or "pair" or "connect" or "mcp"));
    }

    // ------------------------------------------------------------------ 2 exit codes

    [Theory]
    [InlineData(2, GhostOutcome.BadRequest, "bad_request")]
    [InlineData(3, GhostOutcome.NoClient, "no_client")]
    [InlineData(4, GhostOutcome.AmbiguousClient, "ambiguous_client")]
    [InlineData(5, GhostOutcome.WaitTimeout, "wait_timeout")]
    [InlineData(6, GhostOutcome.ProtocolMismatch, "protocol_mismatch")]
    [InlineData(99, GhostOutcome.Unknown, "unknown")]
    [InlineData(-1, GhostOutcome.Unknown, "unknown")]
    public async Task C03_2_ExitCodesMapToOutcomesWithSnakeCaseCodeAndTrimmedStderr(int exit, GhostOutcome outcome, string code)
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(exit, "", "  boom happened \r\n"));
        var reply = await t.CallAsync(Req(), default);
        Assert.Equal(outcome, reply.Outcome);
        Assert.Null(reply.Result);
        Assert.Equal(code, reply.Error!.Code);
        Assert.Equal("boom happened", reply.Error.Message);
    }

    [Fact]
    public async Task C03_2_ExitZeroIsOkAndStdoutIsTheBareResult()
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, "{\"containers\":[1],\"items\":[]}\r\n"));
        var reply = await t.CallAsync(Req(), default);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.Null(reply.Error);
        Assert.Equal(1, reply.Result!.Value.GetProperty("containers")[0].GetInt32());
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("")]
    [InlineData("{\"half\":")]
    public async Task C03_2_ExitZeroWithInvalidJsonIsUnknownBadOutput(string stdout)
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, stdout));
        var reply = await t.CallAsync(Req(), default);
        Assert.Equal(GhostOutcome.Unknown, reply.Outcome);
        Assert.Equal("bad_output", reply.Error!.Code);
    }

    [Fact]
    public async Task C03_8_NeverRetries()
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(3, "", "no client"));
        await t.CallAsync(Req(), default);
        Assert.Single(r.Calls);
        r.Handler = (_, _) => Task.FromResult(new ProcessResult(-1, "", "", true));
        await t.CallAsync(Req(), default);
        Assert.Equal(2, r.Calls.Count);
    }

    // ------------------------------------------------------------------ 3, 4 error parsing on exit 1

    [Fact]
    public async Task C03_3_DataCodeWinsOverCode()
    {
        const string json = "{\"code\":\"game_error\",\"data\":{\"code\":\"no_ship\"},\"message\":\"x\"}";
        var e = await OneError(stdout: json);
        Assert.Equal("no_ship", e.Code);
        Assert.Equal("x", e.Message);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(e.RawJson)));
    }

    [Fact]
    public async Task C03_3_WithoutDataTheCodeIsUsed()
    {
        var e = await OneError(stdout: "{\"code\":\"game_error\",\"message\":\"x\"}");
        Assert.Equal("game_error", e.Code);
    }

    [Fact]
    public async Task C03_3_StderrOnlyWorks()
    {
        var e = await OneError(stdout: "", stderr: "{\"code\":\"game_error\",\"data\":{\"code\":\"not_in_space\"},\"message\":\"m\"}");
        Assert.Equal("not_in_space", e.Code);
        Assert.Contains("not_in_space", e.RawJson);
    }

    [Fact]
    public async Task C03_3_StdoutThatIsNotJsonFallsBackToStderr()
    {
        var e = await OneError(stdout: "garbage", stderr: "{\"code\":\"game_error\",\"data\":{\"code\":\"x_y\"},\"message\":\"m\"}");
        Assert.Equal("x_y", e.Code);
    }

    [Theory]
    [InlineData("{\"code\":\"game_error\",\"data\":{\"code\":\"\"},\"message\":\"m\"}", "game_error")]
    [InlineData("{\"code\":\"game_error\",\"data\":{\"code\":5},\"message\":\"m\"}", "game_error")]
    [InlineData("{\"code\":\"game_error\",\"data\":null,\"message\":\"m\"}", "game_error")]
    [InlineData("{\"message\":\"m\"}", "unparsed_error")]
    [InlineData("not json at all", "unparsed_error")]
    [InlineData("[1,2,3]", "unparsed_error")]
    public async Task C03_3_CodeFallbacks(string stdout, string expected)
    {
        var e = await OneError(stdout);
        Assert.Equal(expected, e.Code);
        Assert.False(string.IsNullOrEmpty(e.RawJson));
    }

    [Fact]
    public async Task C03_3_UnparsableErrorKeepsTheRawTextAndNeverThrows()
    {
        var e = await OneError(stdout: "", stderr: "Something exploded: 0xDEAD");
        Assert.Equal("unparsed_error", e.Code);
        Assert.Contains("0xDEAD", e.RawJson);
    }

    [Fact]
    public async Task C03_4_NumericCodeWithoutDataGivesItsText()
    {
        var e = await OneError("{\"code\":-32000,\"message\":\"server error\"}");
        Assert.Equal("-32000", e.Code);
        Assert.Equal("server error", e.Message);
    }

    private static async Task<GhostError> OneError(string stdout, string stderr = "")
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(1, stdout, stderr));
        var reply = await t.CallAsync(Req(), default);
        Assert.Equal(GhostOutcome.GameRefused, reply.Outcome);
        return reply.Error!;
    }

    // ------------------------------------------------------------------ 5 timeout, cancellation, missing exe

    [Fact]
    public async Task C03_5_TimeoutIsUnknownTimeoutAndTheRunnerGotTheRequestsTimeout()
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(new ProcessResult(-1, "partial", "", true));
        var reply = await t.CallAsync(Req("start_job", seconds: 7), default);
        Assert.Equal(GhostOutcome.Unknown, reply.Outcome);
        Assert.Equal("timeout", reply.Error!.Code);
        Assert.Equal(TimeSpan.FromSeconds(7), r.Calls[0].Timeout);
    }

    [Fact]
    public async Task C03_5_CancellationThrowsOperationCanceled()
    {
        var (t, r, _) = Make();
        r.Handler = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeProcessRunner.Exit(0, "{}"); };
        using var cts = new CancellationTokenSource();
        var task = t.CallAsync(Req(), cts.Token);
        await Settle(5);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Theory]
    [InlineData("win32")]
    [InlineData("filenotfound")]
    public async Task C03_6_FailureToStartTheExeIsBadRequestExeNotFound(string kind)
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => throw (kind == "win32" ? new Win32Exception(2, "not found") : new FileNotFoundException("not found"));
        var reply = await t.CallAsync(Req(), default);
        Assert.Equal(GhostOutcome.BadRequest, reply.Outcome);
        Assert.Equal("exe_not_found", reply.Error!.Code);
    }

    // ------------------------------------------------------------------ 7 concurrency (criterion 6)

    [Fact]
    public async Task C03_6_FourSlots_FourNormalCallsRunThree_ThenASafetyCallStartsImmediately()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, MaxConcurrentCalls: 4));
        var release = new TaskCompletionSource();
        var running = 0;
        r.Handler = async (c, ct) =>
        {
            Interlocked.Increment(ref running);
            await release.Task.WaitAsync(ct);
            return FakeProcessRunner.Exit(0, "{}");
        };

        var normal = Enumerable.Range(0, 4).Select(i => t.CallAsync(Req($"cmd{i}", seconds: 9 + i), default)).ToList();
        await WaitFor(() => Volatile.Read(ref running) >= 3);
        await Settle();
        Assert.Equal(3, Volatile.Read(ref running));                  // the fourth normal call is waiting
        Assert.Equal(3, r.Calls.Count);

        var safety = t.CallAsync(Req("stop", p: CallPriority.Safety), default);
        await WaitFor(() => Volatile.Read(ref running) == 4);          // starts at once in the reserved slot
        Assert.Equal(4, r.Calls.Count);

        release.SetResult();
        var all = await Task.WhenAll(normal.Append(safety));
        Assert.All(all, reply => Assert.Equal(GhostOutcome.Ok, reply.Outcome));
        Assert.Equal(5, r.Calls.Count);

        // waiting time does not count towards the timeout: the queued call still got its own full timeout
        var queued = r.Calls.Single(c => c.Stdin!.Contains("\"cmd3\"") || c.Stdin.Contains("cmd3"));
        Assert.Equal(TimeSpan.FromSeconds(12), queued.Timeout);
    }

    [Fact]
    public async Task C03_6_SafetyCallsMayUseEverySlot()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, MaxConcurrentCalls: 4));
        var release = new TaskCompletionSource();
        var running = 0;
        r.Handler = async (c, ct) => { Interlocked.Increment(ref running); await release.Task.WaitAsync(ct); return FakeProcessRunner.Exit(0, "{}"); };
        var calls = Enumerable.Range(0, 4).Select(i => t.CallAsync(Req($"s{i}", p: CallPriority.Safety), default)).ToList();
        await WaitFor(() => Volatile.Read(ref running) == 4);
        var fifth = t.CallAsync(Req("s5", p: CallPriority.Safety), default);
        await Settle();
        Assert.Equal(4, Volatile.Read(ref running));
        release.SetResult();
        await Task.WhenAll(calls.Append(fifth));
        Assert.Equal(5, r.Calls.Count);
    }

    [Fact]
    public async Task C03_6_AFinishedCallFreesItsSlotForTheWaitingOne()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, MaxConcurrentCalls: 2));   // one normal slot
        var gates = new ConcurrentDictionary<string, TaskCompletionSource>();
        r.Handler = async (c, ct) =>
        {
            var key = JsonNode.Parse(c.Stdin!)!["command"]!.GetValue<string>();
            await gates.GetOrAdd(key, _ => new TaskCompletionSource()).Task.WaitAsync(ct);
            return FakeProcessRunner.Exit(0, "{}");
        };
        var first = t.CallAsync(Req("first"), default);
        await WaitFor(() => r.Calls.Count == 1);
        var second = t.CallAsync(Req("second"), default);
        await Settle();
        Assert.Single(r.Calls);
        gates.GetOrAdd("first", _ => new TaskCompletionSource()).SetResult();
        await first;
        await WaitFor(() => r.Calls.Count == 2);
        gates.GetOrAdd("second", _ => new TaskCompletionSource()).SetResult();
        await second;
    }

    // ------------------------------------------------------------------ events (criteria 7, 8)

    private sealed class Consumer
    {
        public ConcurrentQueue<GhostEvent> Events { get; } = new();
        public CancellationTokenSource Cts { get; } = new();
        public Task Task { get; }
        public Consumer(IGhostTransport t) => Task = Task.Run(async () =>
        {
            try { await foreach (var e in t.EventsAsync(Cts.Token)) Events.Enqueue(e); }
            catch (OperationCanceledException) { }
        });
        public int Count(string name) => Events.Count(e => e.Name == name);
        public async Task Stop() { Cts.Cancel(); await Task.WhenAny(Task, Task.Delay(2000)); }
    }

    [Fact]
    public async Task C03_7_BothLinesOfTheSampleFileGiveTheRightNameAndPayload()
    {
        var (t, r, time) = Make();
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "samples", "events.jsonl")).Where(l => l.Trim().Length > 0).ToArray();
        Assert.Equal(2, lines.Length);
        r.StreamHandler = (_, _) => FakeProcessRunner.Lines(lines);
        var c = new Consumer(t);
        await WaitFor(() => c.Count("$disconnected") >= 1);
        await c.Stop();

        var events = c.Events.ToList();
        Assert.Equal("$connected", events[0].Name);
        Assert.Equal("object_removed", events[1].Name);
        Assert.Equal("9223372036821346413", events[1].Payload.GetProperty("ball_id").GetString());
        Assert.Equal(95748, events[1].Payload.GetProperty("type_id").GetInt32());
        Assert.Equal("object_added", events[2].Name);
        Assert.Equal("Ship", events[2].Payload.GetProperty("category_name").GetString());
        Assert.Equal(84752.8352622568, events[2].Payload.GetProperty("distance").GetDouble(), 6);
        Assert.Equal("$disconnected", events[3].Name);
        Assert.Equal(time.GetUtcNow(), events[1].ReceivedAt);          // local clock, not the unix 'time' field
        Assert.Equal(time.GetUtcNow(), events[2].ReceivedAt);
    }

    [Fact]
    public async Task C03_7_GarbageLinesBecomeUnparsedAndTheStreamContinues()
    {
        var (t, r, _) = Make();
        r.StreamHandler = (_, _) => FakeProcessRunner.Lines(
            "this is garbage",
            "",
            "   ",
            "[1,2,3]",
            "{\"time\":1.5,\"payload\":{}}",
            "{\"event\":\"fuel_low\",\"time\":1.5}",
            "{\"event\":\"hull_low\",\"time\":2,\"payload\":{\"hull\":0.4}}");
        var c = new Consumer(t);
        await WaitFor(() => c.Count("$disconnected") >= 1);
        await c.Stop();

        var events = c.Events.Where(e => !e.Name.StartsWith("$connected") && e.Name != "$disconnected").ToList();
        Assert.Equal(new[] { "$unparsed", "$unparsed", "$unparsed", "fuel_low", "hull_low" }, events.Select(e => e.Name));
        Assert.Equal("this is garbage", events[0].Payload.GetProperty("line").GetString());
        Assert.Equal("[1,2,3]", events[1].Payload.GetProperty("line").GetString());
        Assert.Contains("payload", events[2].Payload.GetProperty("line").GetString());
        Assert.Equal(JsonValueKind.Object, events[3].Payload.ValueKind);            // missing payload becomes an empty object
        Assert.Empty(events[3].Payload.EnumerateObject());
        Assert.Equal(0.4, events[4].Payload.GetProperty("hull").GetDouble());
    }

    [Fact]
    public async Task C03_7_EventsArgumentsFollowTheTable()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, EventFilter: new[] { "fuel_low", "hull_low" }, Pid: 9));
        var c = new Consumer(t);
        await WaitFor(() => r.Streams.Count >= 1);
        await c.Stop();
        var a = r.Streams[0].Args.ToList();
        Assert.Equal("events", a[0]);
        Assert.Equal("hbrak-frontier", a[a.IndexOf("--program") + 1]);
        Assert.Equal("fuel_low,hull_low", a[a.IndexOf("--events") + 1]);
        Assert.Equal("9", a[a.IndexOf("--pid") + 1]);
        Assert.Equal(Exe, r.Streams[0].Exe);
    }

    [Fact]
    public async Task C03_7_WithoutAFilterThereIsNoEventsOption()
    {
        var (t, r, _) = Make();
        var c = new Consumer(t);
        await WaitFor(() => r.Streams.Count >= 1);
        await c.Stop();
        Assert.Equal(new[] { "events", "--program", "hbrak-frontier" }, r.Streams[0].Args);
    }

    [Fact]
    public async Task C03_8_AfterTheChildExitsDisconnectedIsSeenAndRestartHappensAfterOneThenTwoSeconds()
    {
        var (t, r, time) = Make();
        var c = new Consumer(t);
        await WaitFor(() => c.Count("$disconnected") == 1);
        await Settle();
        Assert.Single(r.Streams);

        time.Advance(TimeSpan.FromMilliseconds(900));
        await Settle();
        Assert.Single(r.Streams);                                       // not yet
        time.Advance(TimeSpan.FromMilliseconds(100));
        await WaitFor(() => r.Streams.Count == 2);
        await WaitFor(() => c.Count("$connected") == 2 && c.Count("$disconnected") == 2);

        await Settle();
        time.Advance(TimeSpan.FromMilliseconds(1900));
        await Settle();
        Assert.Equal(2, r.Streams.Count);                               // second delay is 2 s
        time.Advance(TimeSpan.FromMilliseconds(100));
        await WaitFor(() => r.Streams.Count == 3);
        await c.Stop();
    }

    [Fact]
    public async Task C03_8_RestartDelaysDoubleUpToFifteenSeconds()
    {
        var (t, r, time) = Make();
        var c = new Consumer(t);
        var expected = new[] { 1, 2, 4, 8, 15, 15, 15 };
        for (var i = 0; i < expected.Length; i++)
        {
            await WaitFor(() => r.Streams.Count == i + 1);
            await WaitFor(() => c.Count("$disconnected") == i + 1);
            await Settle();
            time.Advance(TimeSpan.FromSeconds(expected[i]) - TimeSpan.FromMilliseconds(100));
            await Settle(10);
            Assert.Equal(i + 1, r.Streams.Count);
            time.Advance(TimeSpan.FromMilliseconds(100));
            await WaitFor(() => r.Streams.Count == i + 2);
        }
        await c.Stop();
    }

    [Fact]
    public async Task C03_8_TheDelayResetsAfterSixtySecondsOfUptime()
    {
        var (t, r, time) = Make();
        var gate = new TaskCompletionSource();
        r.StreamHandler = (call, ct) => r.Streams.Count == 2 ? FakeProcessRunner.LinesThenWait(gate.Task, ct) : FakeProcessRunner.Lines();
        var c = new Consumer(t);
        await WaitFor(() => c.Count("$disconnected") == 1);
        await Settle();
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitFor(() => r.Streams.Count == 2);                      // second child is up and stays up
        await Settle();
        time.Advance(TimeSpan.FromSeconds(61));
        await Settle();
        gate.SetResult();                                               // it exits after 61 s
        await WaitFor(() => c.Count("$disconnected") == 2);
        await Settle();

        time.Advance(TimeSpan.FromMilliseconds(900));
        await Settle(10);
        Assert.Equal(2, r.Streams.Count);
        time.Advance(TimeSpan.FromMilliseconds(200));                   // 1 s again, not 2 s
        await WaitFor(() => r.Streams.Count == 3);
        await c.Stop();
    }

    [Fact]
    public async Task C03_12_OverflowDropsTheOldestAndYieldsOverflow()
    {
        var (t, r, _) = Make();
        const int total = 10_200;
        var produced = new TaskCompletionSource();
        r.StreamHandler = (_, _) => Produce();
        async IAsyncEnumerable<string> Produce()
        {
            for (var i = 0; i < total; i++) yield return $"{{\"event\":\"tick\",\"time\":1,\"payload\":{{\"n\":{i}}}}}";
            produced.TrySetResult();
            await Task.CompletedTask;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var e = t.EventsAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        Assert.Equal("$connected", e.Current.Name);
        await produced.Task.WaitAsync(TimeSpan.FromSeconds(20));        // the transport buffers while the consumer is not reading
        await Settle();

        var seen = new List<GhostEvent>();
        while (await e.MoveNextAsync())
        {
            seen.Add(e.Current);
            if (e.Current.Name == "$disconnected") break;
        }
        var ticks = seen.Where(x => x.Name == "tick").ToList();
        Assert.True(seen.Any(x => x.Name == "$overflow"), $"no $overflow among {seen.Count} events; names: {string.Join(",", seen.GroupBy(x => x.Name).Select(g => g.Key + "x" + g.Count()))}; first tick n={ticks.FirstOrDefault()?.Payload.GetProperty("n").GetInt32()}");
        Assert.True(ticks.Count <= 10_000, $"buffer holds at most 10,000 events, got {ticks.Count}");
        Assert.Equal(total - 1, ticks[^1].Payload.GetProperty("n").GetInt32());   // the newest survives
        Assert.True(ticks[0].Payload.GetProperty("n").GetInt32() > 0);              // the oldest were dropped
    }

    // ------------------------------------------------------------------ ids (criterion 9)

    [Fact]
    public void C03_9_ReadIdAcceptsNumberAndDecimalStringAndTheyAreEqual()
    {
        var fromString = GhostJson.ReadId(JsonDocument.Parse("\"9223372036849496846\"").RootElement);
        var fromNumber = GhostJson.ReadId(JsonDocument.Parse("9223372036849496846").RootElement);
        Assert.Equal(9223372036849496846L, fromString);
        Assert.Equal(fromString, fromNumber);
        Assert.Equal(-5L, GhostJson.ReadId(JsonDocument.Parse("-5").RootElement));
        Assert.Equal(42L, GhostJson.ReadId(JsonDocument.Parse("\"42\"").RootElement));
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\"99999999999999999999\"")]
    public void C03_13_ReadIdRejectsEverythingElseWithFormatException(string json) =>
        Assert.Throws<FormatException>(() => GhostJson.ReadId(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void C03_9_WriteIdUsesAStringAboveTwoToThe53AndANumberOtherwise()
    {
        var big = GhostJson.WriteId(9223372036849496846L);
        Assert.Equal(JsonValueKind.String, big.GetValueKind());
        Assert.Equal("9223372036849496846", big.GetValue<string>());
        Assert.Equal(JsonValueKind.Number, GhostJson.WriteId(42).GetValueKind());
        Assert.Equal(JsonValueKind.Number, GhostJson.WriteId(-42).GetValueKind());
        Assert.Equal(JsonValueKind.Number, GhostJson.WriteId(0).GetValueKind());
        const long limit = 1L << 53;
        Assert.Equal(JsonValueKind.Number, GhostJson.WriteId(limit).GetValueKind());           // |id| > 2^53 is the rule
        Assert.Equal(JsonValueKind.String, GhostJson.WriteId(limit + 1).GetValueKind());
        Assert.Equal(JsonValueKind.String, GhostJson.WriteId(-(limit + 1)).GetValueKind());
        Assert.Equal(JsonValueKind.Number, GhostJson.WriteId(limit - 1).GetValueKind());
    }

    // ------------------------------------------------------------------ control and catalog (criterion 10)

    [Theory]
    [InlineData(ControlVerb.Claim, "control", "claim")]
    [InlineData(ControlVerb.Renew, "control", "renew")]
    public async Task C03_10_ClaimAndRenewGiveExactlyTheArgumentsOfTheTable(ControlVerb verb, string first, string second)
    {
        var (t, r, _) = Make();
        await t.ControlAsync(verb, "ctrl-9", default);
        Assert.Equal(new[] { first, second, "--seconds", "60", "--program", "hbrak-frontier", "--controller", "ctrl-9" }, r.Calls[0].Args);
        Assert.Null(r.Calls[0].Stdin);
    }

    [Fact]
    public async Task C03_10_ReleaseAndStatusGiveExactlyTheArgumentsOfTheTable()
    {
        var (t, r, _) = Make();
        await t.ControlAsync(ControlVerb.Release, "ctrl-9", default);
        await t.ControlAsync(ControlVerb.Status, "ctrl-9", default);
        Assert.Equal(new[] { "control", "release", "--program", "hbrak-frontier", "--controller", "ctrl-9" }, r.Calls[0].Args);
        Assert.Equal(new[] { "control", "status", "--program", "hbrak-frontier" }, r.Calls[1].Args);
    }

    [Fact]
    public async Task C03_10_CatalogGivesExactlyTheArgumentsOfTheTable_AndTheResultIsTheStdout()
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, "{\"commands\":[]}"));
        var reply = await t.CatalogAsync(default);
        Assert.Equal(new[] { "catalog", "--program", "hbrak-frontier" }, r.Calls[0].Args);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.Equal(JsonValueKind.Array, reply.Result!.Value.GetProperty("commands").ValueKind);
    }

    [Fact]
    public async Task C03_10_WithAPidEveryCommandContainsPid()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, Pid: 777, EventFilter: new[] { "a" }));
        await t.CallAsync(Req(controller: "c"), default);
        foreach (var verb in Enum.GetValues<ControlVerb>()) await t.ControlAsync(verb, "c", default);
        await t.CatalogAsync(default);
        var c = new Consumer(t);
        await WaitFor(() => r.Streams.Count >= 1);
        await c.Stop();

        Assert.Equal(6, r.Calls.Count);
        foreach (var call in r.Calls.Concat(r.Streams.Take(1)))
        {
            var a = call.Args.ToList();
            var i = a.IndexOf("--pid");
            Assert.True(i >= 0, string.Join(' ', a));
            Assert.Equal("777", a[i + 1]);
        }
    }

    [Fact]
    public async Task C03_10_LeaseSecondsOptionIsUsedForClaimAndRenew()
    {
        var (t, r, _) = Make(new GhostTransportOptions(Exe, LeaseSeconds: 30));
        await t.ControlAsync(ControlVerb.Claim, "c", default);
        var a = r.Calls[0].Args.ToList();
        Assert.Equal("30", a[a.IndexOf("--seconds") + 1]);
    }

    [Fact]
    public async Task C03_10_AClaimRefusedByTheGameIsGameRefused()
    {
        var (t, r, _) = Make();
        r.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(1, "{\"code\":\"game_error\",\"data\":{\"code\":\"control_held\"},\"message\":\"held\"}"));
        var reply = await t.ControlAsync(ControlVerb.Claim, "c", default);
        Assert.Equal(GhostOutcome.GameRefused, reply.Outcome);
        Assert.Equal("control_held", reply.Error!.Code);
    }

    // ------------------------------------------------------------------ 11 the real exe is never started

    [Fact]
    public void C03_11_TheseTestsNeverUseARealExecutable()
    {
        Assert.False(File.Exists(Exe));
    }
}
