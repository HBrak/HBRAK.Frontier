using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Support;

public sealed class NullTypeNames : ITypeNameBook
{
    public IReadOnlyDictionary<int, string> Names { get; } = new Dictionary<int, string>();
    public void Remember(IReadOnlyDictionary<int, string> names) { }
}

/// <summary>A real GhostClient (real policy, real catalog guard) over FakeGhost, for read-only units.</summary>
public sealed class WorldRig : IDisposable
{
    public FakeGhost Ghost { get; }
    public FakeTimeProvider Time { get; }
    public GhostClient Client { get; }
    public ListRunLog Log { get; } = new();
    public TempDir Dir { get; } = new();
    public FileVolumeBook Volumes { get; }

    public WorldRig(bool powerUp = false)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        Ghost = FakeGhost.FromSamples(Time);
        if (powerUp) Ghost.PowerUp();
        var catalog = FakeCatalog.Build(Ghost.CatalogCommands, Ghost.CatalogEvents);
        var guard = CatalogGuard.Create(catalog, CatalogGuard.CreateBaseline(catalog, UsedCommands.Commands, UsedCommands.Events));
        Client = new GhostClient(Ghost, new CommandPolicy(new PolicyOptions(true, true, new HashSet<string>())), guard, new StubLease(), new DenyGate(), new StubBroker { Handler = _ => Task.FromResult(false) }, Log);
        Volumes = new FileVolumeBook(Dir.File("volumes.json"));
    }

    private sealed class DenyGate : ISafetyGate
    {
        public bool Allows(CommandIntent intent, out string reason) { reason = "read only"; return false; }
    }

    public SnapshotBuilder NewBuilder() => new(Client, Volumes, Time, Log, new NullTypeNames());

    /// <summary>Lets a task finish while advancing the fake clock one second whenever it is still waiting.</summary>
    public async Task<T> Drive<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            if (await Task.WhenAny(task, Task.Delay(3)) == task) break;
            Time.Advance(TimeSpan.FromSeconds(1));
        }
        return await task;
    }

    public async Task<WorldSnapshot> Snapshot(SnapshotBuilder? builder = null)
    {
        var r = await Drive((builder ?? NewBuilder()).BuildAsync(default));
        Assert.True(r.Snapshot != null, r.Failure?.Code + ": " + r.Failure?.Message);
        return r.Snapshot!;
    }

    /// <summary>Every call that reached the game was a read, and no control call was made.</summary>
    public void AssertOnlyReads()
    {
        var effects = Ghost.CatalogCommands.ToDictionary(c => c.Name, c => c.Effect);
        foreach (var call in Ghost.Calls)
            Assert.True(effects.TryGetValue(call.Command, out var effect) && effect == "read", $"{call.Command} is not a read command");
        Assert.Empty(Ghost.ControlCalls);
    }

    public void Dispose() => Dir.Dispose();
}
