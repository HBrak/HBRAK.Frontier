using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Throws by-products above their limits overboard at a mining place, in one can. Never near the base: a can would mark it.</summary>
public sealed class WasteDump(IGhostClient client, SnapshotLiveFacts facts, IAssetBook assets, Action<string>? tell = null)
{
    private const double FarFromBaseM = 1_000_000;

    /// <summary>Returns the m3 thrown out; a refusal is no reason to stop mining.</summary>
    public async Task<double> RunAsync(WorldSnapshot w, string goalId, CancellationToken ct)
    {
        if (w.Ship.Position is not { } here) return 0;
        bool near = assets.All.Any(a => a.SolarSystemId == w.Ship.SolarSystemId && (a.Position is not { } p
            || Math.Sqrt(Math.Pow(p.X - here.X, 2) + Math.Pow(p.Y - here.Y, 2) + Math.Pow(p.Z - here.Z, 2)) < FarFromBaseM));
        var waste = near ? [] : Stores.Waste(w.Cargo);
        if (waste.Count == 0) return 0;
        ct.ThrowIfCancellationRequested();
        facts.MarkWaste(waste.Select(s => s.ItemId));
        try
        {
            var r = await client.ActAsync("jettison", new JsonObject { ["item_ids"] = new JsonArray(waste.Select(s => (JsonNode?)JobJson.Id(s.ItemId)).ToArray()) },
                new CommandIntent(IntentKind.Mining, "by-products above the limits", goalId), CancellationToken.None).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok) return 0;
        }
        finally { facts.MarkWaste([]); }
        double m3 = waste.Sum(s => s.Volume);
        tell?.Invoke($"Threw {m3:0} m3 of by-products overboard: {string.Join(", ", waste.Select(s => s.Name).Distinct())}.");
        return m3;
    }
}
