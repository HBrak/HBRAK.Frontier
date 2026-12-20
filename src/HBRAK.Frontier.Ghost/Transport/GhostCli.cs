using System.Globalization;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost.Transport;

/// <summary>The only place that builds ghostprotocol argument lists. Never builds pilot-task, cockpit or connect.</summary>
public static class GhostCli
{
    public static IReadOnlyList<string> Call(GhostTransportOptions o, string? controllerId)
    {
        var a = new List<string> { "call-json", "--program", o.Program };
        if (controllerId is not null) { a.Add("--controller"); a.Add(controllerId); }
        return WithPid(a, o);
    }

    public static string CallStdin(string command, JsonObject arguments)
    {
        var root = new JsonObject { ["command"] = command, ["arguments"] = arguments.DeepClone() };
        return root.ToJsonString();
    }

    public static IReadOnlyList<string> Events(GhostTransportOptions o)
    {
        var a = new List<string> { "events", "--program", o.Program };
        if (o.EventFilter is { Count: > 0 }) { a.Add("--events"); a.Add(string.Join(',', o.EventFilter)); }
        return WithPid(a, o);
    }

    public static IReadOnlyList<string> Catalog(GhostTransportOptions o) => WithPid(new List<string> { "catalog", "--program", o.Program }, o);

    public static IReadOnlyList<string> Control(GhostTransportOptions o, ControlVerb verb, string controllerId)
    {
        List<string> a;
        switch (verb)
        {
            case ControlVerb.Claim:
            case ControlVerb.Renew:
                a = new List<string> { "control", verb == ControlVerb.Claim ? "claim" : "renew", "--seconds", o.LeaseSeconds.ToString(CultureInfo.InvariantCulture),
                    "--program", o.Program, "--controller", controllerId };
                break;
            case ControlVerb.Release:
                a = new List<string> { "control", "release", "--program", o.Program, "--controller", controllerId };
                break;
            case ControlVerb.Status:
                a = new List<string> { "control", "status", "--program", o.Program };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(verb));
        }
        return WithPid(a, o);
    }

    /// <summary>The scopes the app asks for. Never <c>wallet</c>: the app has no business with money.</summary>
    public static readonly IReadOnlyList<string> Scopes = ["cargo", "character", "industry", "nav", "observe", "player", "ship", "ui", "wallet"];

    /// <summary>Opens the popup in the game. Only after a click of the user on the page (spec 25); only the user can click Allow.</summary>
    public static IReadOnlyList<string> Pair(GhostTransportOptions o) => WithPid(new List<string> { "pair", "--program", o.Program, "--scopes", string.Join(',', Scopes) }, o);

    private static IReadOnlyList<string> WithPid(List<string> a, GhostTransportOptions o)
    {
        if (o.Pid is { } pid) { a.Add("--pid"); a.Add(pid.ToString(CultureInfo.InvariantCulture)); }
        return a;
    }
}
