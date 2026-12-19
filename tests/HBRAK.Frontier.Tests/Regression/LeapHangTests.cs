using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>The game does not answer one read for 15 s while the ship is in a Leap: the Leap is released within about 6 s of that moment (the pilot never waits for a read while the ship flies blind).</summary>
public class LeapHangTests
{
    private sealed class HangOnce(FakeGhost inner, FakeTimeProvider time) : IGhostTransport
    {
        public volatile bool Armed;
        public DateTimeOffset? HangStarted;
        public async Task<GhostReply> CallAsync(GhostRequest r, CancellationToken ct)
        {
            if (Armed && r.Command == "get_ship_state")
            {
                Armed = false;
                HangStarted = time.GetUtcNow();
                await Task.Delay(TimeSpan.FromSeconds(15), time, ct).ConfigureAwait(false);
            }
            return await inner.CallAsync(r, ct).ConfigureAwait(false);
        }
        public Task<GhostReply> ControlAsync(ControlVerb v, string id, CancellationToken ct) => inner.ControlAsync(v, id, ct);
        public Task<GhostReply> CatalogAsync(CancellationToken ct) => inner.CatalogAsync(ct);
        public IAsyncEnumerable<GhostEvent> EventsAsync(CancellationToken ct) => inner.EventsAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task RX5_Travel_Leap_one_get_ship_state_that_does_not_answer_for_15_seconds_releases_the_Leap_within_about_6_seconds()
    {
        using var dir = new TempDir();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var ghost = FakeGhost.FromSamples(time);
        foreach (var name in UsedCommands.Commands.Where(c => ghost.CatalogCommands.All(x => x.Name != c)))
        {
            bool read = name.StartsWith("get_") || name.StartsWith("list_") || name is "available_commands";
            ghost.CatalogCommands.Add(new CatalogEntry(name, read ? "observe" : "ship", read ? "read" : "act"));
        }
        foreach (var name in UsedCommands.Events.Where(e => ghost.CatalogEvents.All(x => x.Name != e))) ghost.CatalogEvents.Add(new EventEntry(name));
        var catalog = FakeCatalog.Build(ghost.CatalogCommands, ghost.CatalogEvents);
        var guard = CatalogGuard.Create(catalog, CatalogGuard.CreateBaseline(catalog, UsedCommands.Commands, UsedCommands.Events));
        var transport = new HangOnce(ghost, time);
        var log = new ListRunLog();
        var facts = new SnapshotLiveFacts();
        var client = new GhostClient(transport, new CommandPolicy(new PolicyOptions(true, true, new HashSet<string>()) { Facts = facts, RespawnWilderness = true }), guard, new StubLease(), new StubGate(), new StubBroker { Handler = _ => Task.FromResult(false) }, log);
        var cfg = TestWorld.Config();
        cfg = cfg with { Travel = cfg.Travel with { AllowCast = true, AllowHop = true, MaxLeapM = 200_000, HopAboveM = 100_000, MaxLocalFlightM = 15_000 } };
        var store = new FilePlacesStore(dir.File("places.json"), time, new List<MiningPlace>());
        var builder = new SnapshotBuilder(client, new FileVolumeBook(dir.File("volumes.json")), time, log, new NullTypeNames(), store, () => new List<RememberedAssembly>(), facts);
        var pilot = new Pilot(client, builder, cfg, time, log, store, new SurroundingsScanner(client, time, log));
        ghost.PowerUp();
        ghost.World.MaxSpeed = 78;
        ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999001, TypeId = 95500, Name = "Leap", Group = "Propulsion", Online = true });
        ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999002, TypeId = 95501, Name = "Leap Booster", Group = "Propulsion", Online = true });
        var o = JsonNode.Parse(Samples.Load("list_abilities").GetRawText())!.AsObject();
        o["ship_powered"] = true; o["modules"]![0]!["online"] = true; o["modules"]![0]!["slot_mode"] = "cast";
        ghost.Override("list_abilities", _ => new GhostReply(GhostOutcome.Ok, JsonSerializer.SerializeToElement(o), null, TimeSpan.Zero));

        var start = ghost.World.ShipPosition;
        var task = pilot.GoAsync(new Vec3(start.X + 150_000, start.Y, start.Z), 100, new CommandIntent(IntentKind.Travel, "test", null), default);
        async Task Step(double s) { await Task.Delay(1); time.Advance(TimeSpan.FromSeconds(s)); }
        for (var i = 0; i < 4000 && !(ghost.World.LeapActive && ghost.World.Speed > 500); i++) await Step(0.25);
        Assert.True(ghost.World.LeapActive, "the Leap is on");
        transport.Armed = true;                       // the next get_ship_state gets no answer for 15 s
        for (var i = 0; i < 400 && transport.HangStarted is null; i++) await Step(0.25);
        Assert.NotNull(transport.HangStarted);
        for (var i = 0; i < 200 && ghost.World.LeapActive; i++) await Step(0.25);
        var took = (time.GetUtcNow() - transport.HangStarted!.Value).TotalSeconds;
        Assert.False(ghost.World.LeapActive, "the Leap must be off");
        Assert.True(took <= 6.5, $"the Leap was released {took:0.0} s after the read hung");
        for (var i = 0; i < 400 && !task.IsCompleted; i++) await Step(0.5);
        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
