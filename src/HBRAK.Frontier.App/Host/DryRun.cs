using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.App.Host;

/// <summary>
/// <c>run --dry-run</c>: the one place that keeps acts away from the game. It sits directly on top of the real transport, below the logging transport,
/// the client, the policy and every job, so no caller can get round it. Only commands the catalog calls reads, and the lease status, reach the game.
/// </summary>
public sealed class DryRunTransport(IGhostTransport inner, Func<ICatalogGuard?> guard, Action<string> announce) : IGhostTransport
{
    private int _refused;
    public int Refused => Volatile.Read(ref _refused);

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        var cmd = guard()?.Find(request.Command);
        if (cmd is { Effect: "read" }) return inner.CallAsync(request, ct);
        Interlocked.Increment(ref _refused);
        announce($"DRY RUN: would send {request.Command} {request.Arguments.ToJsonString()}");
        return Task.FromResult(Denied("the app is in dry-run mode: nothing is sent to the game except reads"));
    }

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct)
        => verb == ControlVerb.Status ? inner.ControlAsync(verb, controllerId, ct) : Task.FromResult(Denied("dry run: control is never claimed"));

    public Task<GhostReply> CatalogAsync(CancellationToken ct) => inner.CatalogAsync(ct);
    public IAsyncEnumerable<GhostEvent> EventsAsync(CancellationToken ct) => inner.EventsAsync(ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private static GhostReply Denied(string why) => new(GhostOutcome.Denied, null, new GhostError("dry_run", why, ""), TimeSpan.Zero);
}

/// <summary>For a dry run: the baseline is not needed because nothing is sent, so the client may get as far as the transport and the intended arguments can be printed.</summary>
public sealed class DryRunCatalogGuard(ICatalogGuard inner) : ICatalogGuard
{
    public CatalogCommand? Find(string name) => inner.Find(name);
    public bool ControlAllowed => true;
    public IReadOnlyList<string> Differences => inner.Differences;
}

/// <summary>A lease that is "held" so that a dry run can get past the client; the dry-run transport refuses the acts anyway.</summary>
public sealed class DryRunLease : IControlLease
{
    public string ControllerId => "dry-run";
    public bool IsHeld => true;
    public event Action<string>? Lost { add { } remove { } }
    public Task<bool> ClaimAsync(CancellationToken ct) => Task.FromResult(true);
    public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The client is built before the supervisor; the supervisor is the gate once it exists. Until then every act is refused.</summary>
public sealed class DeferredSafetyGate : ISafetyGate
{
    private volatile ISafetyGate? _target;
    public void Attach(ISafetyGate gate) => _target = gate;
    public bool Allows(CommandIntent intent, out string reason)
    {
        var t = _target;
        if (t is null) { reason = "the safety supervisor is not running yet"; return false; }
        return t.Allows(intent, out reason);
    }
}

/// <summary>Asks on the console; the key loop of <c>run</c> stops reading keys while a question is open.</summary>
public sealed class PausableApprovalBroker(IApprovalBroker inner) : IApprovalBroker
{
    private volatile int _asking;
    public bool Asking => _asking > 0;

    public async Task<bool> AskAsync(string question, CancellationToken ct)
    {
        Interlocked.Increment(ref _asking);
        try { return await Task.Run(() => inner.AskAsync(question, ct), ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _asking); }
    }
}
