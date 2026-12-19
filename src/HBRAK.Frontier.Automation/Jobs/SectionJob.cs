using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Builds a ship Section in the Assembler and attaches it (spec 20, short form). Materials come from the tier goals; nothing is ever detached here.</summary>
public sealed class SectionJob(IGhostClient client, TimeProvider time, Action<string>? tell = null) : INeedHandler
{
    private const int MaxPorts = 3;

    public bool CanHandle(BuildNeed need) => need.Kind == NeedKind.AddSection && need.Role == "ship";
    public bool IsFlyingJob(BuildNeed need) => false;

    private async Task<int?> CountAsync(int type, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        return r.Outcome != GhostOutcome.Ok ? null : JobJson.Arr(r.Result, "sections").Count(s => JobJson.Int(s, "type_id") == type);
    }

    /// <summary>The facility that can make the section, with its recipe and the job it has now.</summary>
    private async Task<(long Module, JsonElement Recipe, string? JobState, int? JobRecipe)?> BuilderAsync(int type, CancellationToken ct)
    {
        var ind = await client.ReadAsync("list_industry", null, ct).ConfigureAwait(false);
        var rows = JobJson.Arr(ind.Result, "facilities");
        if (rows.Count == 0) rows = JobJson.Arr(ind.Result, "modules");
        foreach (var f in rows.Where(f => (JobJson.Str(f, "name") ?? JobJson.Str(f, "type_name") ?? "").Contains("Assembler", StringComparison.OrdinalIgnoreCase)))
        {
            if (JobJson.Id(f, "module_id") is not { } id) continue;
            var list = await client.ReadAsync("list_recipes", JobJson.Args(("module_id", JobJson.Id(id))), ct).ConfigureAwait(false);
            foreach (var x in JobJson.Arr(list.Result, "recipes"))
                if (JobJson.Arr(x, "outputs_per_run").Any(o => JobJson.Int(o, "type_id") == type))
                    return (id, x, JobJson.Str(JobJson.Get(f, "job"), "state"), JobJson.Int(JobJson.Get(f, "job"), "recipe_id"));
        }
        return null;
    }

    public async Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        if (need.TypeId is not int type) return JobReport.Of(JobOutcome.Refused, "unknown_section", $"the type of {need.ItemName} is not known");
        if (await CountAsync(type, ct).ConfigureAwait(false) is not { } before) return JobReport.Of(JobOutcome.Blocked, "read_failed", "the sections could not be read");
        if (await BuilderAsync(type, ct).ConfigureAwait(false) is not { } b) return JobReport.Of(JobOutcome.Blocked, "no_builder", $"no Assembler aboard can make {need.ItemName}");
        int recipe = JobJson.Int(b.Recipe, "recipe_id") ?? 0;

        // a finished section waits in the builder: deliver it, whoever started it
        var ports = await PortsAsync(b.Module, ct).ConfigureAwait(false);
        if (ports is null)
        {
            if (b.JobState is not null && b.JobRecipe != recipe) return JobReport.Of(JobOutcome.Blocked, "busy", "the Assembler is busy with another job");
            if (b.JobState is null)
            {
                var start = await client.ActAsync("start_job", JobJson.Args(("module_id", JobJson.Id(b.Module)), ("recipe_id", recipe), ("runs", 1)), new CommandIntent(IntentKind.Production, "build section " + need.ItemName, need.Id), ct).ConfigureAwait(false);
                if (start.Outcome == GhostOutcome.GameRefused) return JobReport.Of(JobOutcome.Blocked, JobJson.Code(start), $"{need.ItemName}: {JobJson.Message(start)}");
                if (start.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Blocked, "denied", JobJson.Message(start));
                tell?.Invoke($"The Assembler builds a {need.ItemName}.");
            }
            for (int i = 0; i < 60 && ports is null; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), time, ct).ConfigureAwait(false);
                ports = await PortsAsync(b.Module, ct).ConfigureAwait(false);
            }
            if (ports is null) return JobReport.Of(JobOutcome.Blocked, "not_ready", $"{need.ItemName} is not finished yet");
        }
        if (ports.Count == 0) return JobReport.Of(JobOutcome.Blocked, "no_port", $"{need.ItemName} is built, but no free port of the ship takes it");

        string why = "";
        foreach (var port in ports.Take(MaxPorts))
        {
            ct.ThrowIfCancellationRequested();
            var r = await client.ActAsync("deliver_section", new JsonObject { ["module_id"] = JobJson.Id(b.Module), ["port"] = JsonNode.Parse(port.Port.GetRawText()), ["item_connector"] = port.Connector, ["rotation"] = port.Rotation },
                new CommandIntent(IntentKind.Build, "attach " + need.ItemName, need.Id), CancellationToken.None).ConfigureAwait(false);
            if (r.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Blocked, "denied", JobJson.Message(r));
            if (r.Outcome == GhostOutcome.GameRefused) { why = JobJson.Message(r); continue; }
            for (int i = 0; i < 20; i++)
            {
                if (await CountAsync(type, CancellationToken.None).ConfigureAwait(false) > before) return JobReport.Of(JobOutcome.Done, "attached", need.ItemName + " attached to the ship");
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
            }
            return JobReport.Of(JobOutcome.Blocked, "not_seen", $"{need.ItemName} was delivered but does not show after 20 s");
        }
        return JobReport.Of(JobOutcome.Blocked, "refused", $"{need.ItemName} was refused at {Math.Min(MaxPorts, ports.Count)} places: {why}");
    }

    private sealed record Pose(JsonElement Port, int Connector, int Rotation);

    /// <summary>Null = nothing made yet. The first pose of every port comes before the second pose of any.</summary>
    private async Task<List<Pose>?> PortsAsync(long module, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_deliver_ports", JobJson.Args(("module_id", JobJson.Id(module))), ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok) return null;
        var all = new List<(int Turn, Pose P)>();
        foreach (var p in JobJson.Arr(r.Result, "ports"))
        {
            if (JobJson.Get(p, "port") is not { ValueKind: JsonValueKind.Array } id) continue;
            int n = 0;
            foreach (var pose in JobJson.Arr(p, "fits")) all.Add((n++, new Pose(id, JobJson.Int(pose, "item_connector") ?? -1, JobJson.Int(pose, "rotation") ?? -1)));
        }
        return all.OrderBy(x => x.Turn).Select(x => x.P).ToList();
    }
}
