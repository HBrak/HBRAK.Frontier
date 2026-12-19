using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost.Safety;

/// <summary>The only door to the game. Denies by default; see spec 04.</summary>
public sealed class GhostClient : IGhostClient
{
    private static readonly CommandIntent ReadIntent = new(IntentKind.User, "read");

    private readonly IGhostTransport _transport;
    private readonly CommandPolicy _policy;
    private readonly ICatalogGuard _catalog;
    private readonly IControlLease _lease;
    private readonly ISafetyGate _gate;
    private readonly IApprovalBroker _approval;
    private readonly IRunLog _log;

    public GhostClient(IGhostTransport t, CommandPolicy p, ICatalogGuard c, IControlLease l, ISafetyGate g, IApprovalBroker a, IRunLog log)
    {
        _transport = t;
        _policy = p;
        _catalog = c;
        _lease = l;
        _gate = g;
        _approval = a;
        _log = log;
    }

    public async Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal)
    {
        var arguments = args is null ? new JsonObject() : (JsonObject)args.DeepClone();
        var cmd = _catalog.Find(command);
        if (cmd is null) return DeniedRead(command, arguments, "policy", "not in the catalog");
        if (cmd.Effect != "read") return DeniedRead(command, arguments, "policy", $"{command} is not a read");
        var decision = _policy.Decide(cmd, arguments, ReadIntent);
        if (decision.Verdict != Verdict.Allow) return DeniedRead(command, arguments, "policy", decision.Reason);
        return await _transport.CallAsync(new GhostRequest(command, arguments, Timeout(cmd), null, priority), ct).ConfigureAwait(false);
    }

    public async Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct)
    {
        var arguments = args is null ? new JsonObject() : (JsonObject)args.DeepClone();
        var cmd = _catalog.Find(command);
        if (cmd is null) return Stop(command, arguments, intent, "deny", "policy", "not in the catalog");

        var decision = _policy.Decide(cmd, arguments, intent);
        if (decision.Verdict == Verdict.Deny) return Stop(command, arguments, intent, "deny", "policy", decision.Reason);

        if (decision.Verdict == Verdict.Ask)
        {
            var question = $"Allow {command} {arguments.ToJsonString()}? Why: {intent.Reason} ({decision.Reason})";
            bool yes;
            try { yes = await _approval.AskAsync(question, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { yes = false; }
            if (!yes) return Stop(command, arguments, intent, "ask", "declined", "the user did not approve");
        }

        var always = _policy.IsAlwaysAttempted(command, arguments);
        if (!always)
        {
            if (!_catalog.ControlAllowed)
                return Stop(command, arguments, intent, decision.Verdict.ToString().ToLowerInvariant(), "catalog_changed", string.Join("; ", _catalog.Differences));
            if (!_gate.Allows(intent, out var why))
                return Stop(command, arguments, intent, decision.Verdict.ToString().ToLowerInvariant(), "safety", why);
            if (decision.RequiresLease && !_lease.IsHeld)
                return Stop(command, arguments, intent, decision.Verdict.ToString().ToLowerInvariant(), "no_control", "the control lease is not held");
        }

        _log.Write("decision", new JsonObject
        {
            ["command"] = command, ["intent"] = intent.Kind.ToString(), ["goalId"] = intent.GoalId, ["reason"] = intent.Reason,
            ["verdict"] = decision.Verdict.ToString(), ["policy"] = decision.Reason, ["sent"] = true,
        });
        return await _transport.CallAsync(new GhostRequest(command, arguments, Timeout(cmd), _lease.ControllerId, always ? CallPriority.Safety : intent.Priority), ct).ConfigureAwait(false);
    }

    private static TimeSpan Timeout(CatalogCommand c) => TimeSpan.FromSeconds(c.MaxDurationS + 5);

    private GhostReply Stop(string command, JsonObject args, CommandIntent intent, string verdict, string code, string reason)
    {
        _log.Write("decision", new JsonObject
        {
            ["command"] = command, ["arguments"] = args.DeepClone(), ["intent"] = intent.Kind.ToString(), ["goalId"] = intent.GoalId, ["reason"] = intent.Reason,
            ["verdict"] = verdict, ["sent"] = false, ["code"] = code, ["detail"] = reason,
        });
        return Denied(code, reason);
    }

    private GhostReply DeniedRead(string command, JsonObject args, string code, string reason)
    {
        _log.Write("decision", new JsonObject { ["command"] = command, ["arguments"] = args.DeepClone(), ["read"] = true, ["sent"] = false, ["code"] = code, ["detail"] = reason });
        return Denied(code, reason);
    }

    private static GhostReply Denied(string code, string reason) => new(GhostOutcome.Denied, null, new GhostError(code, reason, ""), TimeSpan.Zero);
}
