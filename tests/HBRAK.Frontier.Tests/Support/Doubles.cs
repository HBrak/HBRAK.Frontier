using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.Tests.Support;

public sealed class StubGuard : ICatalogGuard
{
    private readonly Dictionary<string, CatalogCommand> commands = new();
    public bool ControlAllowed { get; set; } = true;
    public List<string> DifferencesList { get; } = new();
    public IReadOnlyList<string> Differences => DifferencesList;
    public CatalogCommand? Find(string name) => commands.TryGetValue(name, out var c) ? c : null;
    public StubGuard Add(CatalogCommand c) { commands[c.Name] = c; return this; }
    public StubGuard Remove(string name) { commands.Remove(name); return this; }

    public static CatalogCommand Cmd(string name, string scope = "ship", string effect = "act", double maxDuration = 5, string? walletWhen = null) =>
        new(name, scope, effect, walletWhen, maxDuration, JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone(), "text");
}

public sealed class StubLease : IControlLease
{
    public string ControllerId { get; set; } = "ctrl-test";
    public bool IsHeld { get; set; } = true;
    public event Action<string>? Lost;
    public int Claims, Releases;
    public bool OtherHolds { get; set; }          // another program holds control: the game refuses the claim
    public Task<bool> ClaimAsync(CancellationToken ct) { Claims++; if (OtherHolds) return Task.FromResult(false); IsHeld = true; return Task.FromResult(true); }
    public Task ReleaseAsync(CancellationToken ct) { Releases++; IsHeld = false; return Task.CompletedTask; }
    public void Lose() { IsHeld = false; Lost?.Invoke("lost in test"); }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class StubGate : ISafetyGate
{
    public bool Open { get; set; } = true;
    public string Why { get; set; } = "closed in test";
    public List<CommandIntent> Seen { get; } = new();
    public bool Allows(CommandIntent intent, out string reason)
    {
        lock (Seen) Seen.Add(intent);
        reason = Open ? "" : Why;
        return Open;
    }
}

public sealed class StubBroker : IApprovalBroker
{
    public Func<string, Task<bool>> Handler { get; set; } = _ => Task.FromResult(true);
    public ConcurrentQueue<string> Questions { get; } = new();
    public Task<bool> AskAsync(string question, CancellationToken ct) { Questions.Enqueue(question); return Handler(question); }
}

public sealed class ListRunLog : IRunLog
{
    private readonly List<(string Kind, JsonNode Data)> lines = new();
    public IReadOnlyList<(string Kind, JsonNode Data)> Lines { get { lock (lines) return lines.ToList(); } }
    public void Write(string kind, JsonNode data) { lock (lines) lines.Add((kind, data.DeepClone())); }
}

/// <summary>Records what reaches the transport and answers Ok {} (or whatever Reply says).</summary>
public sealed class RecordingTransport : IGhostTransport
{
    private readonly List<GhostRequest> calls = new();
    public IReadOnlyList<GhostRequest> Calls { get { lock (calls) return calls.ToList(); } }
    public Func<GhostRequest, GhostReply> Reply { get; set; } = _ => new GhostReply(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero);

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        lock (calls) calls.Add(request);
        return Task.FromResult(Reply(request));
    }

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct) =>
        Task.FromResult(new GhostReply(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero));

    public Task<GhostReply> CatalogAsync(CancellationToken ct) =>
        Task.FromResult(new GhostReply(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero));

    public async IAsyncEnumerable<GhostEvent> EventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Live facts of the latest snapshot as a test sets them (C2). Unknown ids are false.</summary>
public sealed class StubFacts : ILiveFacts
{
    public HashSet<long> Leaps { get; } = new();
    public HashSet<long> InstalledByApps { get; } = new();
    public HashSet<long> Remedies { get; } = new();
    public bool IsLeap(long moduleId) => Leaps.Contains(moduleId);
    public bool InstalledByApp(long moduleId) => InstalledByApps.Contains(moduleId);
    public bool IsRemedy(long itemId) => Remedies.Contains(itemId);
}
