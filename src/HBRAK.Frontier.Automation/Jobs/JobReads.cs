using System.Text.Json;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

internal sealed record CargoItem(long ItemId, int TypeId, string Name, double Quantity, bool IsFuel);

internal sealed record CargoRead(IReadOnlyList<CargoItem> Items, IReadOnlyDictionary<int, double> Totals, IReadOnlyDictionary<int, string> Names, double Free);

internal sealed record IndustryJob(long? JobId, int? RecipeId, string State, double Runs, double RunsDone, double SecondsLeft);

internal sealed record ModuleRow(long Id, int TypeId, string Name, string Group, bool Online, bool HasSwitch, string? OfflineReason, bool HasCharge, int? ChargeType);

/// <summary>Shared reads of the job units.</summary>
internal static class JobReads
{
    public static async Task<CargoRead?> CargoAsync(IGhostClient client, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_cargo", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || r.Result is not { } res) return null;
        var items = new List<CargoItem>();
        var totals = new Dictionary<int, double>();
        var names = new Dictionary<int, string>();
        foreach (var i in JobJson.Arr(res, "items"))
        {
            if (JobJson.Int(i, "type_id") is not { } t) continue;
            var q = JobJson.Num(i, "quantity") ?? 0;
            var name = JobJson.Str(i, "type_name") ?? "";
            items.Add(new CargoItem(JobJson.Id(i, "item_id") ?? 0, t, name, q, JobJson.Bool(i, "is_fuel") == true));
            totals[t] = totals.GetValueOrDefault(t) + q;
            if (name.Length > 0) names[t] = name;
        }
        double free = 0;
        foreach (var c in JobJson.Arr(res, "containers"))
            if (JobJson.Bool(c, "dedicated") != true) free += JobJson.Num(c, "free") ?? 0;
        return new CargoRead(items, totals, names, free);
    }

    public static async Task<int?> StacksAsync(IGhostClient client, CancellationToken ct) => (await CargoAsync(client, ct).ConfigureAwait(false))?.Items.Count;

    /// <summary>ReadOk false: the read itself failed (nothing is known). Job null with ReadOk true: the facility has no job.</summary>
    public static async Task<(bool ReadOk, IndustryJob? Job)> JobAsync(IGhostClient client, long facilityId, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_industry", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || r.Result is not { } res) return (false, null);
        foreach (var m in JobJson.Arr(res, "modules"))
        {
            if (JobJson.Id(m, "module_id") != facilityId) continue;
            if (JobJson.Get(m, "job") is not { ValueKind: JsonValueKind.Object } j) return (true, null);
            return (true, new IndustryJob(JobJson.Id(j, "job_id"), JobJson.Int(j, "recipe_id"), JobJson.Str(j, "state") ?? "", JobJson.Num(j, "runs") ?? 0,
                JobJson.Num(j, "runs_done") ?? 0, JobJson.Num(j, "seconds_left") ?? 0));
        }
        return (true, null);
    }

    public static async Task<IReadOnlyList<ModuleRow>?> ModulesAsync(IGhostClient client, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_modules", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || r.Result is not { } res) return null;
        var rows = new List<ModuleRow>();
        foreach (var m in JobJson.Arr(res, "modules"))
        {
            if (JobJson.Id(m, "module_id") is not { } id) continue;
            var charge = JobJson.Get(m, "charge");
            rows.Add(new ModuleRow(id, JobJson.Int(m, "type_id") ?? 0, JobJson.Str(m, "type_name") ?? "", JobJson.Str(m, "group_name") ?? "",
                JobJson.Bool(m, "online") == true, JobJson.Bool(m, "power_switch") != false, JobJson.Str(m, "offline_reason"), charge != null, JobJson.Int(charge, "type_id")));
        }
        return rows;
    }
}
