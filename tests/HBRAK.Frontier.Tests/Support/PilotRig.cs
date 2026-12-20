using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Tests.Support;

/// <summary>A real GhostClient (open gate, held lease, real policy and catalog guard) over FakeGhost, with the real snapshot builder, scanner and places store, for the pilot and the production job.</summary>
public sealed class PilotRig : IDisposable
{
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    public FakeGhost Ghost { get; }
    public StubGate Gate { get; } = new();
    public StubLease Lease { get; } = new();
    public SnapshotLiveFacts Facts { get; } = new();
    public ListRunLog Log { get; } = new();
    public TempDir Dir { get; } = new();
    public HashSet<string> Approved { get; }
    public Func<IApprovalBroker, GhostClient> ClientWith { get; }
    public GhostClient Client { get; }
    public AutomationConfig Config { get; }
    public SnapshotBuilder Builder { get; }
    public FilePlacesStore Store { get; }
    public Pilot Pilot { get; }
    public DateTimeOffset Start { get; }

    public PilotRig(Func<AutomationConfig, AutomationConfig>? configure = null, ISafetyGate? gate = null, params string[] approvedGoals)
    {
        Ghost = FakeGhost.FromSamples(Time);
        Start = Time.GetUtcNow();
        // the guard compares the live catalog with every used command: add the ones the fake does not simulate (they are never sent here)
        foreach (var name in UsedCommands.Commands.Where(c => Ghost.CatalogCommands.All(x => x.Name != c)))
            Ghost.CatalogCommands.Add(new CatalogEntry(name, name.StartsWith("get_") || name.StartsWith("list_") || name is "available_commands" ? "observe" : "ship", name.StartsWith("get_") || name.StartsWith("list_") || name is "available_commands" ? "read" : "act"));
        foreach (var name in UsedCommands.Events.Where(e => Ghost.CatalogEvents.All(x => x.Name != e))) Ghost.CatalogEvents.Add(new EventEntry(name));
        var catalog = FakeCatalog.Build(Ghost.CatalogCommands, Ghost.CatalogEvents);
        var guard = CatalogGuard.Create(catalog, CatalogGuard.CreateBaseline(catalog, UsedCommands.Commands, UsedCommands.Events));
        Approved = new HashSet<string>(approvedGoals);
        var options = new PolicyOptions(true, true, Approved) { Facts = Facts, RespawnWilderness = true };
        Client = new GhostClient(Ghost, new CommandPolicy(options), guard, Lease, gate ?? Gate, new StubBroker { Handler = _ => Task.FromResult(false) }, Log);
        ClientWith = broker => new GhostClient(Ghost, new CommandPolicy(options), guard, Lease, gate ?? Gate, broker, Log);
        var cfg = TestWorld.Config();
        cfg = cfg with { Travel = cfg.Travel with { AllowCast = true, AllowHop = true, MaxLeapM = 200_000, HopAboveM = 100_000, MaxLocalFlightM = 15_000 } };
        Config = configure?.Invoke(cfg) ?? cfg;
        var volumes = new FileVolumeBook(Dir.File("volumes.json"));
        Store = new FilePlacesStore(Dir.File("places.json"), Time, new List<MiningPlace>());
        Builder = new SnapshotBuilder(Client, volumes, Time, Log, new NullTypeNames(), Store, () => new List<RememberedAssembly>(), Facts);
        Pilot = new Pilot(Client, Builder, Config, Time, Log, Store, new SurroundingsScanner(Client, Time, Log));
    }

    /// <summary>Power on, can fly, a Leap with a Booster online, a cast module online, nothing in the way.</summary>
    public PilotRig Ready(bool leap = true, bool cast = true)
    {
        Ghost.PowerUp();
        Ghost.World.MaxSpeed = 78;
        if (leap)
        {
            Ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999001, TypeId = 95500, Name = "Leap", Group = "Propulsion", Online = true });
            Ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999002, TypeId = 95501, Name = "Leap Booster", Group = "Propulsion", Online = true });
        }
        if (cast)
            Ghost.Override("list_abilities", _ =>
            {
                var o = JsonNode.Parse(Samples.Load("list_abilities").GetRawText())!.AsObject();
                o["ship_powered"] = true;
                o["modules"]![0]!["online"] = true;
                o["modules"]![0]!["slot_mode"] = "cast";
                return new GhostReply(GhostOutcome.Ok, JsonSerializer.SerializeToElement(o), null, TimeSpan.Zero);
            });
        return this;
    }

    public Vec3 Ahead(double metres) => new(Ghost.World.ShipPosition.X + metres, Ghost.World.ShipPosition.Y, Ghost.World.ShipPosition.Z);
    public CommandIntent Travel(string? goal = null) => new(IntentKind.Travel, "test", goal);
    public double Elapsed => (Time.GetUtcNow() - Start).TotalSeconds;
    public int Count(string command) => Ghost.Calls.Count(c => c.Command == command);
    public IEnumerable<DateTimeOffset> TimesOf(string command) => Ghost.Calls.Zip(Ghost.CallTimes).Where(p => p.First.Command == command).Select(p => p.Second);

    /// <summary>Lets a task run while the fake clock advances <paramref name="step"/> every round.</summary>
    public async Task<T> Drive<T>(Task<T> task, double step = 0.5, int maxRounds = 6000)
    {
        for (var i = 0; i < maxRounds && !task.IsCompleted; i++)
        {
            await Task.WhenAny(task, Task.Delay(1));
            if (task.IsCompleted) break;
            Time.Advance(TimeSpan.FromSeconds(step));
        }
        return await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public async Task Drive(Task task, double step = 0.5, int maxRounds = 6000)
    {
        for (var i = 0; i < maxRounds && !task.IsCompleted; i++)
        {
            await Task.WhenAny(task, Task.Delay(1));
            if (task.IsCompleted) break;
            Time.Advance(TimeSpan.FromSeconds(step));
        }
        await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public void Dispose() => Dir.Dispose();
}
