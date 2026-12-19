using System.Text.Json;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.World;

public static class ObjectiveReader
{
    private static string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool B(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    private static int N(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    /// <summary>The open objectives with their required tasks. Null = not readable now.</summary>
    public static async Task<GameObjectives?> ReadAsync(IGhostClient client, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_objectives", null, ct).ConfigureAwait(false);
        return r.Outcome == GhostOutcome.Ok && r.Result is { ValueKind: JsonValueKind.Object } root ? Parse(root) : null;
    }

    public static GameObjectives Parse(JsonElement root)
    {
        if (!root.TryGetProperty("objectives", out var list) || list.ValueKind != JsonValueKind.Array) return GameObjectives.None;
        return new GameObjectives(N(root, "completed"), N(root, "total"), list.EnumerateArray().Where(o => !B(o, "completed") && S(o, "key").Length > 0).Select(o => new OpenObjective(S(o, "key"), S(o, "title"),
            o.TryGetProperty("tasks", out var ts) && ts.ValueKind == JsonValueKind.Array
                ? ts.EnumerateArray().Where(t => S(t, "kind") is "required" or "").Select(t => new ObjectiveTask(S(t, "title"), B(t, "completed"), S(t, "value"))).ToList() : [])).ToList());
    }
}
