using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>The cast field stands around the Cast Torches and must hold the whole ship (live 2026-12-19: with the base on the nose no cast was possible).</summary>
internal static class CastField
{
    /// <summary>Null = the game gave no quote.</summary>
    public static async Task<bool?> FitsAsync(IGhostClient client, CancellationToken ct)
    {
        var q = await client.ReadAsync("get_cast_quote", new JsonObject { ["target_id"] = 0, ["distance"] = 1_500_000 }, ct).ConfigureAwait(false);
        for (int i = 0; i < 4 && q.Outcome is (GhostOutcome.Unknown or GhostOutcome.NoClient); i++)      // a slow game: ask again
            q = await client.ReadAsync("get_cast_quote", new JsonObject { ["target_id"] = 0, ["distance"] = 1_500_000 }, ct).ConfigureAwait(false);
        if (q.Outcome != GhostOutcome.Ok || JobJson.Bool(q.Result, "castable") is not { } castable) return null;
        return castable || !(JobJson.Str(q.Result, "why_not") ?? "").Contains("own field", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Ports where something once stopped the ship from casting, one "section,connector" a line. Never used again.</summary>
    public static HashSet<string> BadPorts(string? file)
    {
        try { return file is not null && File.Exists(file) ? File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet() : []; }
        catch (IOException) { return []; }
    }

    public static void AddBadPort(string? file, string port)
    {
        try { if (file is not null && !BadPorts(file).Contains(port)) File.AppendAllText(file, port + Environment.NewLine); } catch (IOException) { }
    }

    /// <summary>For every Section the number of joints to the nearest Section with a Cast Torch. Empty when the ship has none or the reads failed.</summary>
    public static async Task<IReadOnlyDictionary<long, int>> StepsFromTorchesAsync(IGhostClient client, CancellationToken ct)
    {
        var steps = new Dictionary<long, int>();
        var modules = await client.ReadAsync("list_modules", null, ct).ConfigureAwait(false);
        var sections = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        var joints = new Dictionary<long, List<long>>();
        foreach (var s in JobJson.Arr(sections.Result, "sections"))
            if (JobJson.Id(s, "section_id") is { } id) joints[id] = JobJson.Arr(s, "joints").Select(j => JobJson.Id(j, "section_id")).OfType<long>().ToList();
        var queue = new Queue<long>();
        foreach (var m in JobJson.Arr(modules.Result, "modules").Where(m => JobJson.Str(m, "type_name") == "Cast Torch"))
            if (JobJson.Id(JobJson.Get(m, "placement"), "section_id") is { } at && steps.TryAdd(at, 0)) queue.Enqueue(at);
        while (queue.TryDequeue(out var at))
            foreach (var next in joints.GetValueOrDefault(at) ?? [])
                if (steps.TryAdd(next, steps[at] + 1)) queue.Enqueue(next);
        return steps;
    }
}
