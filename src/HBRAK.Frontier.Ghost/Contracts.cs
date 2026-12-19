using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost;

public enum GhostOutcome { Ok, GameRefused, BadRequest, NoClient, AmbiguousClient, WaitTimeout, ProtocolMismatch, Unknown, Denied }
public enum CallPriority { Normal, Safety }
public enum ControlVerb { Claim, Renew, Release, Status }

// Code: the most specific code available, e.g. "ship_powered_off" or "not_in_space". RawJson: the untouched error text.
public sealed record GhostError(string Code, string Message, string RawJson);
public sealed record GhostRequest(string Command, JsonObject Arguments, TimeSpan Timeout, string? ControllerId = null, CallPriority Priority = CallPriority.Normal);
public sealed record GhostReply(GhostOutcome Outcome, JsonElement? Result, GhostError? Error, TimeSpan Elapsed);
public sealed record GhostEvent(string Name, DateTimeOffset ReceivedAt, JsonElement Payload);

public interface IGhostTransport : IAsyncDisposable
{
    Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct);
    Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct);
    Task<GhostReply> CatalogAsync(CancellationToken ct);
    IAsyncEnumerable<GhostEvent> EventsAsync(CancellationToken ct);   // also yields "$connected" and "$disconnected"
}

// Why an action is done. GoalId is the goal or blueprint-need id it serves; null for safety, travel and user actions.
public sealed record CommandIntent(IntentKind Kind, string Reason, string? GoalId = null, CallPriority Priority = CallPriority.Normal);
public enum IntentKind { Production, Mining, Travel, Build, Safety, User, Recovery }   // C1: Recovery = waking up after a death (22)

public interface IGhostClient
{
    Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal);
    Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct);
}
public interface ISafetyGate { bool Allows(CommandIntent intent, out string reason); }
public interface IApprovalBroker { Task<bool> AskAsync(string question, CancellationToken ct); }   // no answer = false
public interface IRunLog { void Write(string kind, JsonNode data); }                             // never throws
