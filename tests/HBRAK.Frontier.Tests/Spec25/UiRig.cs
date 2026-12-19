using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Ghost.Transport;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec25;

/// <summary>All the tests that start the real page share one collection and run one after the other: they all move a fake clock by polling.</summary>
[CollectionDefinition("ui", DisableParallelization = true)]
public sealed class UiCollection { }

/// <summary>The transport the page talks to: it can be "not running", it logs every call and control call in one order, and a test can hold one call back.</summary>
public sealed class SpyTransport(IGhostTransport inner) : IGhostTransport
{
    public volatile bool GameUp = true;
    public int CatalogTries;
    /// <summary>The game answers, but this program is not paired with it.</summary>
    public volatile bool NotPaired;
    private readonly object _lock = new();
    public List<string> Order { get; } = new();
    /// <summary>Called when a control verb arrives (before the answer). Used to look at the world at that moment.</summary>
    public Action<ControlVerb>? OnControl { get; set; }
    /// <summary>A task a control verb waits for before it is passed on.</summary>
    public Func<ControlVerb, Task?>? HoldControl { get; set; }

    private static GhostReply Down => new(GhostOutcome.NoClient, null, null, TimeSpan.Zero);

    public async Task<GhostReply> CallAsync(GhostRequest r, CancellationToken ct)
    {
        if (!GameUp) return Down;
        lock (_lock) Order.Add("call:" + r.Command);
        return await inner.CallAsync(r, ct).ConfigureAwait(false);
    }

    public async Task<GhostReply> ControlAsync(ControlVerb v, string id, CancellationToken ct)
    {
        if (!GameUp) return Down;
        if (HoldControl?.Invoke(v) is { } hold) await hold.WaitAsync(ct).ConfigureAwait(false);
        lock (_lock) Order.Add("control:" + v);
        OnControl?.Invoke(v);
        return await inner.ControlAsync(v, id, ct).ConfigureAwait(false);
    }

    public Task<GhostReply> CatalogAsync(CancellationToken ct) { Interlocked.Increment(ref CatalogTries); if (NotPaired) return Task.FromResult(new GhostReply(GhostOutcome.GameRefused, null, new GhostError("not_paired", "this program is not paired", ""), TimeSpan.Zero)); return GameUp ? inner.CatalogAsync(ct) : Task.FromResult(Down); }
    public IAsyncEnumerable<GhostEvent> EventsAsync(CancellationToken ct) => inner.EventsAsync(ct);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public IReadOnlyList<string> Log { get { lock (_lock) return Order.ToList(); } }
}

/// <summary>
/// The page over the fake game: <c>ui</c> runs through <see cref="Cli"/> on a temporary folder, the tests talk to it over real HTTP on 127.0.0.1.
/// Time never moves by itself: everything that waits goes through <see cref="Drive"/> or <see cref="WaitStateAsync"/>, which move the fake clock while they wait.
/// </summary>
public sealed class UiRig : IDisposable
{
    public TempDir Dir { get; } = new();
    public string Root => Dir.Path;
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    public FakeGhost Ghost { get; }
    public SpyTransport Spy { get; }
    public StringWriter Out { get; } = new();
    public StringWriter Err { get; } = new();
    public FakeProcessRunner Pair { get; } = new();
    public int TransportCreations;
    public Func<GhostTransportOptions, IGhostTransport>? Factory { get; set; }
    public string ConfigFile => Path.Combine(Root, "config", "automation.yaml");
    public string DataDir => Path.Combine(Root, "data");
    public int Port { get; private set; }
    public HttpClient Http { get; }
    public string? Cookie { get; private set; }
    public Task<int>? Ui;
    public CancellationTokenSource Cts { get; private set; } = new();
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public const int Bone = 98858, Inkstone = 97937, Bloom = 97947, Ingot = 98859, NickelIron = 96710;

    public UiRig(bool baseline = true, Func<string, string>? yamlTransform = null)
    {
        Ghost = FakeGhost.FromSamples(Time);
        foreach (var name in UsedCommands.Commands.Where(c => Ghost.CatalogCommands.All(x => x.Name != c)))
        {
            bool read = name.StartsWith("get_") || name.StartsWith("list_") || name is "available_commands";
            Ghost.CatalogCommands.Add(new CatalogEntry(name, read ? "observe" : "ship", read ? "read" : "act"));
        }
        foreach (var name in UsedCommands.Events.Where(e => Ghost.CatalogEvents.All(x => x.Name != e))) Ghost.CatalogEvents.Add(new EventEntry(name));
        Spy = new SpyTransport(Ghost);
        var source = Path.Combine(Samples.FindRepoRoot(), "config");
        Directory.CreateDirectory(Path.Combine(Root, "config", "tiers"));
        Directory.CreateDirectory(DataDir);
        string yaml = File.ReadAllText(Path.Combine(source, "automation.yaml"));
        // never message a real person from a test: Discord is off in the temporary config, and we check that it really is
        yaml = System.Text.RegularExpressions.Regex.Replace(yaml, @"(?m)^(discord:.*\r?\n\s+enabled:) true", "$1 false");
        Assert.Matches(@"(?m)^discord:.*\r?\n\s+enabled: false", yaml);
        if (yamlTransform != null) yaml = yamlTransform(yaml);
        File.WriteAllText(ConfigFile, yaml);
        foreach (var f in Directory.GetFiles(Path.Combine(source, "tiers"), "*.yaml")) File.Copy(f, Path.Combine(Root, "config", "tiers", Path.GetFileName(f)));
        // invented names for the types the fake game uses; no file of the repo's data folder is read
        File.WriteAllText(Path.Combine(DataDir, "type-names.json"), new JsonObject
        {
            [Inkstone.ToString()] = "Inkstone", [Bloom.ToString()] = "Bloom", [NickelIron.ToString()] = "Nickel-iron", ["97938"] = "Bitumen", ["2"] = "<img src=x onerror=alert(1)>",
        }.ToJsonString());
        File.WriteAllText(Path.Combine(DataDir, "volumes.json"), new JsonObject { [Inkstone.ToString()] = 0.1 }.ToJsonString());   // what one unit takes in the hold
        if (baseline) WriteBaseline();
        // polling opens thousands of short connections: close them with a reset so no ports stay in TIME_WAIT
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, LingerState = new LingerOption(true, 0) };
                try { await socket.ConnectAsync(ctx.DnsEndPoint, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            },
        };
        Http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    // ---------------------------------------------------------------- the world

    /// <summary>The world of the spec 23 tests: ship powered, laser with a lens, rocks 12 km ahead.</summary>
    public void SeedQueue(params (string Id, string Kind, int? TypeId, string? PlaceId, double Amount, double? GoalStock, string State)[] jobs)
    {
        var arr = new JsonArray();
        foreach (var j in jobs)
            arr.Add(new JsonObject { ["id"] = j.Id, ["kind"] = j.Kind, ["typeId"] = j.TypeId, ["placeId"] = j.PlaceId, ["amount"] = j.Amount, ["goalStock"] = j.GoalStock, ["state"] = j.State, ["text"] = null, ["addedAt"] = "2026-12-15T10:00:00.0000000+00:00" });
        File.WriteAllText(Path.Combine(DataDir, "queue.json"), new JsonObject { ["counter"] = jobs.Length, ["jobs"] = arr }.ToJsonString());
    }

    /// <summary>Writes the places file the app starts with: known places, and the last safe place to rest.</summary>
    public void WritePlaces((string Id, HBRAK.Frontier.Domain.Vec3 At)[] places, HBRAK.Frontier.Domain.Vec3? safeRest = null)
    {
        var arr = new JsonArray();
        foreach (var (id, at) in places)
            arr.Add(new JsonObject { ["id"] = id, ["solarSystemId"] = 30000001, ["siteId"] = null, ["kind"] = "belt", ["position"] = new JsonArray(at.X, at.Y, at.Z), ["oresSeen"] = new JsonObject(), ["rocksSeen"] = new JsonObject(), ["oresMined"] = new JsonObject(), ["beamSeconds"] = 0, ["threatCount"] = 0, ["lastThreat"] = null, ["lastSeen"] = "2026-12-15T10:00:00.0000000+00:00", ["depletedAt"] = null });
        var root = new JsonObject { ["places"] = arr };
        if (safeRest is { } r) root["rest"] = new JsonObject { ["solarSystemId"] = 30000001, ["position"] = new JsonArray(r.X, r.Y, r.Z), ["at"] = "2026-12-15T10:00:00.0000000+00:00" };
        File.WriteAllText(Path.Combine(DataDir, "places.json"), root.ToJsonString());
    }

    public async Task<JsonArray> PlacesAsync()
    {
        var r = await Api(HttpMethod.Get, "/api/places");
        Assert.Equal(200, r.Status);
        return r.Body!.AsArray();
    }

    public (FakeRock Inkstone, FakeRock Bloom) PrepareWorld(double rockM = 12_000, bool leap = false)
    {
        var w = Ghost.World;
        if (leap)
        {
            w.Modules.Add(new FakeModule { ModuleId = 1000000999001, TypeId = 95319, Name = "Leap", Group = "Propulsion", Online = true });
            w.Modules.Add(new FakeModule { ModuleId = 1000000999002, TypeId = 98872, Name = "Leap Booster", Group = "Propulsion", Online = true });
        }
        w.Power = true;
        foreach (var m in w.Modules.Where(m => m.ModuleId is FakeWorld.ProcessorId or FakeWorld.PrinterId or FakeWorld.LaserId)) m.Online = true;
        w.MaxSpeed = 78;
        var start = w.ShipPosition;
        w.ChunksFloat = true;
        w.ChunkSeconds = 8;
        w.ChunkUnitsByOre[Inkstone] = 7;
        w.ChunkUnitsByOre[Bloom] = 12;
        w.MiningCooldown = TimeSpan.FromSeconds(2);
        w.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        foreach (var c in w.Containers.Where(c => !c.Dedicated)) c.Capacity = w.Used(c.ContainerId) + 400;
        w.Fuel = w.TankCapacity;
        var ink = w.AddRock(Inkstone, "Inkstone", 1, rockTypeName: "Bone");
        ink.TypeId = Bone;
        ink.Position = new HBRAK.Frontier.Domain.Vec3(start.X + rockM, start.Y, start.Z);
        ink.ChunkGroup = "Carbonaceous Regoliths";
        var bloom = w.AddRock(Bloom, "Bloom", 1, rockTypeName: "Ingot");
        bloom.TypeId = Ingot;
        bloom.Position = new HBRAK.Frontier.Domain.Vec3(start.X + rockM, start.Y + 3000, start.Z);
        bloom.ChunkGroup = "Carbonaceous Regoliths";
        w.ChunkUnitsByOre[97938] = 7;
        var pitch = w.AddRock(97938, "Bitumen", 1, rockTypeName: "Pitch");
        pitch.TypeId = 98853;
        pitch.Position = new HBRAK.Frontier.Domain.Vec3(start.X + rockM, start.Y - 3000, start.Z);
        pitch.ChunkGroup = "Carbonaceous Regoliths";
        return (ink, bloom);
    }

    public void WriteBaseline()
    {
        var cat = Ghost.CatalogAsync(default).GetAwaiter().GetResult();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, "config", "ghost-baseline.json"))!);
        File.WriteAllText(Path.Combine(Root, "config", "ghost-baseline.json"), CatalogGuard.CreateBaseline(cat.Result!.Value.GetRawText(), UsedCommands.Commands, UsedCommands.Events));
    }

    // ---------------------------------------------------------------- the app

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public void Start(params string[] extra)
    {
        Port = FreePort();
        var env = new CliEnvironment(Out, Err, new StringReader(""), true, Time, Root, Root,
            o => { Interlocked.Increment(ref TransportCreations); return Factory != null ? Factory(o) : Spy; }, _ => true, new StubScreen())
        { PairRunner = Pair };
        var args = new List<string> { "ui", "--no-browser", "--port", Port.ToString(), "--config", ConfigFile };
        args.AddRange(extra);
        Ui = Task.Run(() => Cli.RunAsync(args.ToArray(), env, Cts.Token));
    }

    private string? PrintedUrl()
    {
        var text = Out.ToString();
        int at = text.IndexOf("Open http://", StringComparison.Ordinal);
        return at >= 0 ? text[(at + 5)..].Split('\n')[0].Trim() : null;
    }

    public async Task SignInAsync()
    {
        string? url = null;
        await Settling.WaitFor(() => (url = PrintedUrl()) != null || Ui!.IsCompleted, 20);
        if (url is null) throw new Xunit.Sdk.XunitException("the app ended without a link: " + Ui!.Result + "\n" + Out + Err);
        Port = new Uri(url).Port;   // the app takes the next free port when ours is taken
        var r = await Http.GetAsync(url);
        Assert.Equal(302, (int)r.StatusCode);
        Cookie = r.Headers.GetValues("Set-Cookie").First().Split(';')[0];
    }

    public async Task<UiRig> StartAndSignInAsync(params string[] extra) { Start(extra); await SignInAsync(); return this; }

    /// <summary>The app ends (Ctrl+C) and starts again on the same folder and the same game.</summary>
    public async Task RestartAsync()
    {
        await EndAsync();
        Cts = new CancellationTokenSource();
        Out.GetStringBuilder().Clear();
        Cookie = null;
        Start();
        await SignInAsync();
    }

    /// <summary>Ctrl+C: ends the app and waits for it, moving the clock meanwhile.</summary>
    public async Task<int> EndAsync()
    {
        Cts.Cancel();
        return await Drive(Ui!);
    }

    // ---------------------------------------------------------------- time

    /// <summary>Waits for a task while moving the fake clock one second every few milliseconds.</summary>
    public async Task<T> Drive<T>(Task<T> task, double realSeconds = 60)
    {
        var stop = DateTime.UtcNow.AddSeconds(realSeconds);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > stop) throw new Xunit.Sdk.XunitException("timed out");
            if (await Task.WhenAny(task, Task.Delay(3)) == task) break;
            Time.Advance(TimeSpan.FromSeconds(1));
        }
        return await task;
    }

    public async Task Drive(Task task, double realSeconds = 60)
    {
        var stop = DateTime.UtcNow.AddSeconds(realSeconds);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > stop) throw new Xunit.Sdk.XunitException("timed out");
            if (await Task.WhenAny(task, Task.Delay(3)) == task) break;
            Time.Advance(TimeSpan.FromSeconds(1));
        }
        await task;
    }

    /// <summary>Moves the fake clock by <paramref name="span"/> in steps, giving the app time to react after each one.</summary>
    public async Task PassAsync(TimeSpan span, double step = 1)
    {
        for (double s = 0; s < span.TotalSeconds; s += step)
        {
            Time.Advance(TimeSpan.FromSeconds(step));
            await Task.Delay(2);
        }
        await Settling.Settle(10);
    }

    // ---------------------------------------------------------------- http

    public HttpRequestMessage Req(HttpMethod m, string path, string? body = null, bool cookie = true, bool header = true, string? origin = "same", string? host = null)
    {
        var req = new HttpRequestMessage(m, BaseUrl + path);
        if (cookie && Cookie != null) req.Headers.Add("Cookie", Cookie);
        if (header) req.Headers.Add("X-Frontier", "1");
        if (origin == "same") req.Headers.Add("Origin", BaseUrl);
        else if (origin != null) req.Headers.Add("Origin", origin);
        if (host != null) req.Headers.Host = host;
        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return req;
    }

    public async Task<(int Status, JsonNode? Body)> Api(HttpMethod m, string path, string? body = null)
    {
        var call = Task.Run(async () =>
        {
            var r = await Http.SendAsync(Req(m, path, body));
            var text = await r.Content.ReadAsStringAsync();
            JsonNode? node = null;
            try { node = text.Length > 0 ? JsonNode.Parse(text) : null; } catch (System.Text.Json.JsonException) { }
            return ((int)r.StatusCode, node);
        });
        return await Drive(call);
    }

    public Task<(int Status, JsonNode? Body)> Post(string path, string? body = null) => Api(HttpMethod.Post, path, body ?? "{}");
    public async Task RunQueueAsync() { var r = await Post("/api/queue/run"); Assert.True(r.Status == 200, "Run queue: " + r.Body + " " + Out + Err); }
    public Task<(int Status, JsonNode? Body)> AddJob(string json) => Post("/api/queue", json);
    public async Task<string> AddGetAsync(int typeId, double amount)
    {
        var r = await AddJob($$"""{"kind":"get","typeId":{{typeId}},"amount":{{amount}}}""");
        Assert.True(r.Status == 200, r.Body?.ToJsonString());
        return r.Body!["id"]!.ToString();
    }

    public async Task<JsonObject> StateAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var req = Req(HttpMethod.Get, "/api/events");
        using var r = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var s = await r.Content.ReadAsStreamAsync(cts.Token);
        using var rd = new StreamReader(s);
        while (true)
        {
            var line = await rd.ReadLineAsync(cts.Token);
            if (line is null) throw new Exception("stream ended");
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return JsonNode.Parse(line[6..])!.AsObject();
        }
    }

    /// <summary>Looks at the page again and again, moving the fake clock between looks, until <paramref name="until"/> holds. Fails with the last state.</summary>
    public async Task<JsonObject> WaitStateAsync(Func<JsonObject, bool> until, string why, double realSeconds = 90, List<JsonObject>? seen = null)
    {
        var stop = DateTime.UtcNow.AddSeconds(realSeconds);
        JsonObject? last = null;
        while (DateTime.UtcNow < stop)
        {
            try { last = await StateAsync(); seen?.Add(last); if (until(last)) return last; } catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { }
            for (int i = 0; i < 4; i++) { Time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(3); }
        }
        throw new Xunit.Sdk.XunitException("waited for: " + why + "; last state: " + (last?.ToJsonString() ?? "none"));
    }

    public Task<JsonObject> WaitConnectedAsync() =>
        WaitStateAsync(x => x["connection"]!["state"]!.ToString() == "connected" && x["ship"] is not null, "connected with a ship");

    /// <summary>Moves the clock until <paramref name="cond"/> holds on the world (no page call).</summary>
    public async Task WaitWorldAsync(Func<bool> cond, string why, double realSeconds = 90)
    {
        var stop = DateTime.UtcNow.AddSeconds(realSeconds);
        while (!cond())
        {
            if (DateTime.UtcNow > stop) throw new Xunit.Sdk.XunitException("waited for: " + why);
            Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(3);
        }
    }

    // ---------------------------------------------------------------- what the game saw

    private bool IsRead(string command) => Ghost.CatalogCommands.FirstOrDefault(c => c.Name == command)?.Effect == "read";

    /// <summary>Acts that reached the game, by name; claim and release of the lease are not acts.</summary>
    public List<string> Acts() => Ghost.Calls.Where(c => !IsRead(c.Command)).Select(c => c.Command).ToList();

    public void AssertNoAct()
    {
        var acts = Acts();
        Assert.True(acts.Count == 0, "acts were sent: " + string.Join(",", acts.Distinct()));
        Assert.DoesNotContain(Ghost.ControlCalls, c => c.Verb != ControlVerb.Release && c.Verb != ControlVerb.Claim && c.Verb != ControlVerb.Renew);
    }

    public void AssertNoControl() => Assert.True(Ghost.ControlCalls.Count == 0, "the lease was touched: " + string.Join(",", Ghost.ControlCalls.Select(c => c.Verb)));

    public void Dispose()
    {
        try
        {
            Cts.Cancel();
            var stop = DateTime.UtcNow.AddSeconds(30);
            while (Ui is { IsCompleted: false } && DateTime.UtcNow < stop) { Time.Advance(TimeSpan.FromSeconds(1)); Thread.Sleep(3); }
        }
        catch (Exception) { }
        Http.Dispose();
        Dir.Dispose();
    }
}

public static class UiRigRun
{
    /// <summary>Runs the console <c>run</c> command on the same fake game (stdin answers the start question with y). Returns the exit code when it ends.</summary>
    public static Task<int> StartRun(this UiRig rig, CancellationToken ct, params string[] extra)
    {
        var env = new CliEnvironment(rig.Out, rig.Err, new StringReader("y\n"), true, rig.Time, rig.Root, rig.Root, _ => rig.Spy, _ => true, new StubScreen());
        var args = new List<string> { "run", "--config", rig.ConfigFile };
        args.AddRange(extra);
        return Task.Run(() => Cli.RunAsync(args.ToArray(), env, ct));
    }
}
