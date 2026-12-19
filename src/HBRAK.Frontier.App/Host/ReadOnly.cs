using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.App.Host;

/// <summary>M1 client: reads go through the real client (catalog and policy in front); acts never leave this object.</summary>
public sealed class ReadOnlyClient(IGhostClient inner, IRunLog log) : IGhostClient
{
    public Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal)
        => inner.ReadAsync(command, args, ct, priority);

    public Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct)
    {
        log.Write("decision", new JsonObject { ["command"] = command, ["sent"] = false, ["code"] = "read_only", ["detail"] = "this version of the app only reads" });
        return Task.FromResult(new GhostReply(GhostOutcome.Denied, null, new GhostError("read_only", "this version of the app only reads", ""), TimeSpan.Zero));
    }
}

public sealed class DenyAllSafetyGate : ISafetyGate
{
    public bool Allows(CommandIntent intent, out string reason)
    {
        reason = "this version of the app is read-only";
        return false;
    }
}

/// <summary>M1 never takes control of the ship.</summary>
public sealed class NoControlLease : IControlLease
{
    public string ControllerId => "";
    public bool IsHeld => false;
    public event Action<string>? Lost { add { } remove { } }
    public Task<bool> ClaimAsync(CancellationToken ct) => Task.FromResult(false);
    public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Asks on the console. Nothing in M1 asks through the game.</summary>
public sealed class ConsoleApprovalBroker(TextReader input, TextWriter output) : IApprovalBroker
{
    public Task<bool> AskAsync(string question, CancellationToken ct)
    {
        output.Write(question + " [y/N] ");
        var answer = input.ReadLine();
        return Task.FromResult(answer is not null && answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class NullRunLog : IRunLog
{
    public void Write(string kind, JsonNode data) { }
}

/// <summary>For replays: the recorded log holds reads only, and the catalog is not recorded. Every name counts as a read; control is never allowed.</summary>
public sealed class ReplayCatalogGuard : ICatalogGuard
{
    private static readonly JsonElement EmptySchema = JsonDocument.Parse("{}").RootElement.Clone();
    public CatalogCommand? Find(string name) => new(name, "observe", "read", null, 10, EmptySchema, "");
    public bool ControlAllowed => false;
    public IReadOnlyList<string> Differences { get; } = ["replay: the catalog is not recorded"];
}
