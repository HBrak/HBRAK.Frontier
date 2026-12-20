using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>The queued jobs "dock" and "undock" (a short form of spec 18: approach, dock, try the other sides, free fuel).</summary>
public sealed partial class Orchestrator
{
    private static readonly TimeSpan DockLimit = TimeSpan.FromSeconds(120);
    private const double DockRangeM = 200;                       // dock and list_dock_ports work within 250 m
    private static readonly Vec3[] DockSides = [new(0, 1, 0), new(0, -1, 0), new(1, 0, 0), new(-1, 0, 0), new(0, 0, 1), new(0, 0, -1)];

    private static JsonElement? Prop(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    private static double? NumberOf(JsonElement? e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
    private static bool IsTrue(JsonElement? e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.True };
    private static string? TextOf(JsonElement? e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    private static string Why(GhostReply r) => r.Error?.Message is { Length: > 0 } m ? m : r.Outcome.ToString();

    private async Task<JsonElement?> LookAsync(string command, JsonObject? args, CancellationToken ct)
    {
        var r = await _client!.ReadAsync(command, args, ct).ConfigureAwait(false);
        return r.Outcome == GhostOutcome.Ok ? r.Result : null;
    }

    private async Task<(Vec3 Centre, double Radius, double Gap)?> WhereAsync(long ball, CancellationToken ct)
    {
        var me = Prop(await LookAsync("get_ship_state", null, ct).ConfigureAwait(false), "position");
        var d = await LookAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(ball) }, ct).ConfigureAwait(false);
        if (me is not { ValueKind: JsonValueKind.Array } p || Prop(d, "direction") is not { ValueKind: JsonValueKind.Array } u || NumberOf(d, "centre_distance") is not { } cd || NumberOf(d, "distance") is not { } gap) return null;
        double At(int i) => p[i].GetDouble() + u[i].GetDouble() * cd;
        return (new Vec3(At(0), At(1), At(2)), Math.Max(0, cd - gap), gap);
    }

    private async Task<JobReport> DockAsync(long ball, WorldSnapshot w, CommandIntent intent, CancellationToken ct, Func<Task<bool>>? isRight = null, (long Section, int Connector)? port = null)
    {
        if (_pilot is null || _client is null) return JobReport.Of(JobOutcome.Refused, "no_pilot", "Flying is not available in this version.");
        if (IsTrue(await LookAsync("get_dock_status", null, ct).ConfigureAwait(false), "docked")) return JobReport.Of(JobOutcome.Done, "docked", "The ship is docked already.");
        if (!w.ShipPowered && await _ship.EnsurePowerAsync(w.Facilities.Select(x => x.ModuleId).ToList(), ct).ConfigureAwait(false) is { Outcome: not JobOutcome.Done } power) return power;
        var clamp = w.Modules.FirstOrDefault(m => m.Name == "Docking Clamp");
        if (clamp is { Online: false })
            await _client.ActAsync("set_module_online", new JsonObject { ["module_id"] = GhostJson.WriteId(clamp.ModuleId), ["online"] = true }, intent, ct).ConfigureAwait(false);

        if (await WhereAsync(ball, ct).ConfigureAwait(false) is not { } at) return JobReport.Of(JobOutcome.Blocked, "unknown_dock", "The dock cannot be seen from here any more.");
        if (at.Gap > 2_500)
        {
            var near = await _pilot.GoAsync(at.Centre, at.Radius + 2_000, intent, ct).ConfigureAwait(false);
            if (!near.Arrived) return Travel(near);
        }
        string last = "no side of the dock could be reached";
        for (int side = -1; side < DockSides.Length; side++)         // first the way the ship comes from, then each side once
        {
            ct.ThrowIfCancellationRequested();
            if (side >= 0)
            {
                var s = DockSides[side];
                double r = at.Radius + DockRangeM;
                var go = await _pilot.GoAsync(new Vec3(at.Centre.X + s.X * r, at.Centre.Y + s.Y * r, at.Centre.Z + s.Z * r), 25, intent, ct).ConfigureAwait(false);
                if (!go.Arrived) { if (Travel(go).Outcome == JobOutcome.Interrupted) return Travel(go); last = go.Message; continue; }
            }
            else if (at.Gap > DockRangeM + 40)
            {
                var go = await _pilot.GoAsync(at.Centre, at.Radius + DockRangeM, intent, ct).ConfigureAwait(false);
                if (!go.Arrived) { if (Travel(go).Outcome == JobOutcome.Interrupted) return Travel(go); last = go.Message; continue; }
            }
            if (isRight is not null && !await isRight().ConfigureAwait(false)) return JobReport.Of(JobOutcome.Blocked, "not_the_base", "what stands here is not the base the app knows");
            var (done, why) = await TryDockAsync(ball, intent, ct, port, side + 1).ConfigureAwait(false);
            if (done)
            {
                string fuel = "";
                var services = await LookAsync("get_dock_services", null, ct).ConfigureAwait(false);
                if (services is { } sv && sv.GetRawText().Contains("refuel", StringComparison.OrdinalIgnoreCase)
                    && (await _client.ActAsync("refuel_at_dock", null, intent, ct).ConfigureAwait(false)).Outcome == GhostOutcome.Ok) fuel = " The tank was filled for free.";
                _feed.Info("Docked." + fuel);
                return JobReport.Of(JobOutcome.Done, "docked", "Docked." + fuel);
            }
            last = why;
        }
        return JobReport.Of(JobOutcome.Blocked, "dock_failed", "Docking did not work from any side: " + last);
    }

    /// <summary>One given port of the ship with the n-th ready port of the target.</summary>
    private async Task<(JsonArray Ship, JsonArray Target)?> PairAsync(long ball, (long Section, int Connector) own, int n, CancellationToken ct)
    {
        var ports = await LookAsync("list_dock_ports", new JsonObject { ["ball_id"] = GhostJson.WriteId(ball) }, ct).ConfigureAwait(false);
        static bool Ready(JsonElement p) => JobJson.Str(p, "mark") == "ready" && JobJson.Arr(p, "port").Count == 2;
        static JsonArray Port(JsonElement p) => new(JobJson.Arr(p, "port").Select(x => (JsonNode?)JsonNode.Parse(x.GetRawText())).ToArray());
        var pairs = (from lane in JobJson.Arr(ports, "lanes")
                     from s in JobJson.Arr(lane, "ship_ports").Where(Ready)
                     where long.TryParse(JobJson.Arr(s, "port")[0].ToString(), out var id) && id == own.Section && JobJson.Arr(s, "port")[1].ToString() == own.Connector.ToString(System.Globalization.CultureInfo.InvariantCulture)
                     from t in JobJson.Arr(lane, "target_ports").Where(Ready)
                     select (Port(s), Port(t))).ToList();
        return pairs.Count > 0 ? pairs[n % pairs.Count] : null;
    }

    private async Task<(bool Docked, string Why)> TryDockAsync(long ball, CommandIntent intent, CancellationToken ct, (long Section, int Connector)? port = null, int n = 0)
    {
        var args = new JsonObject { ["ball_id"] = GhostJson.WriteId(ball) };
        if (port is { } own)
        {
            if (await PairAsync(ball, own, n, ct).ConfigureAwait(false) is not { } pair) return (false, "no free pair of ports there");
            args["ship_port"] = pair.Ship; args["target_port"] = pair.Target;
        }
        var reply = await _client!.ActAsync("dock", args, intent, ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok) return (false, Why(reply));
        bool docked = false;
        string why = "it took longer than two minutes";
        try
        {
            var t0 = _time.GetTimestamp();
            while (_time.GetElapsedTime(t0) < DockLimit)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
                var st = await LookAsync("get_dock_status", null, ct).ConfigureAwait(false);
                if (IsTrue(st, "docked")) { docked = true; return (true, ""); }
                var ap = Prop(st, "approach");
                string state = TextOf(ap, "state") ?? "";
                if (IsTrue(ap, "ended") && state is not ("captured" or "docked")) { why = "the approach ended: " + state.Replace('_', ' '); break; }
            }
        }
        finally
        {
            if (!docked) await _client.ActAsync("cancel_docking", null, new CommandIntent(IntentKind.Safety, "docking ended"), CancellationToken.None).ConfigureAwait(false);
        }
        return (false, why);
    }

    private async Task<JobReport> UndockAsync(CommandIntent intent, CancellationToken ct)
    {
        if (_client is null) return JobReport.Of(JobOutcome.Refused, "no_client", "Not available in this version.");
        if (!IsTrue(await LookAsync("get_dock_status", null, ct).ConfigureAwait(false), "docked")) return JobReport.Of(JobOutcome.Done, "undocked", "The ship is not docked.");
        var r = await _client.ActAsync("undock", null, intent, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok) return JobReport.Of(JobOutcome.Blocked, "undock_refused", Why(r));
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
            if (await LookAsync("get_dock_status", null, ct).ConfigureAwait(false) is { } st && !IsTrue(st, "docked")) return JobReport.Of(JobOutcome.Done, "undocked", "Undocked.");
        }
        return JobReport.Of(JobOutcome.Blocked, "undock_timeout", "The ship did not come free within 30 seconds.");
    }

    private static long? BallOf(string? id) => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long b) && b > 0 ? b : null;
}
