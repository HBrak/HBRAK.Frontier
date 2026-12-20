using System.Text.Json;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.App.Commands;

public sealed record Hint(string Title, int Completed, int Total, string? Marker);

public sealed record PlanView(string TierTitle, DateTimeOffset At, WorldSnapshot World, Surroundings Surroundings, TierResult Tier, int TierIndex, int TierCount, PlannerResult Plan,
    IReadOnlyDictionary<int, IReadOnlyList<SourceOption>> Sources, NextStep Next, Hint? Hint);

/// <summary>One dry-run evaluation: snapshot, tier, plan, sources, next step. Keeps the hysteresis and tier memory between runs (M1: a single evaluation each time).</summary>
public sealed class PlanService(HostContext ctx)
{
    private IReadOnlySet<string> _active = new HashSet<string>();
    private string? _tierId;
    private string? _returnTo;
    private IReadOnlyDictionary<string, DateTimeOffset> _loss = new Dictionary<string, DateTimeOffset>();

    public async Task<PlanView> RunAsync(CancellationToken ct)
    {
        var world = await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false);
        var surr = await ctx.Scanner!.ScanAsync(world, ct).ConfigureAwait(false);
        ctx.Places!.RecordScan(surr);

        var tier = TierEngine.Evaluate(MakeInput(ctx, world, _tierId, _returnTo, _loss));
        _tierId = tier.TierId;
        _returnTo = tier.ReturnTo;
        _loss = tier.LossSince;

        var result = Planner.Build(new PlannerInput(world, ctx.Config, tier.Goals, tier.Limits, _active, new Dictionary<(int, int, int), double>()) { KnownOres = ResourceLocator.KnownOres(ctx.Places.All, world.Ship.SolarSystemId) });
        _active = result.ActiveGoals;

        var sources = new Dictionary<int, IReadOnlyList<SourceOption>>();
        foreach (var a in result.Plan.Acquisitions)
            if (!sources.ContainsKey(a.TypeId))
                sources[a.TypeId] = ResourceLocator.Find(a.TypeId, world, surr, ctx.Places.All, ctx.Config, tier.Limits, new LocatorContext(ctx.Places.RockOres));
        var next = NextStepPicker.Pick(tier, result.Plan, sources.Values.SelectMany(x => x).ToList());
        var hint = await ReadHintAsync(ct).ConfigureAwait(false);
        int index = Math.Max(0, ctx.Config.Tiers.ToList().FindIndex(t => t.Id == tier.TierId));
        return new PlanView(ctx.Config.Tiers.Count > index ? ctx.Config.Tiers[index].Title : tier.TierId, ctx.Env.Time.GetUtcNow(), world, surr, tier, index, ctx.Config.Tiers.Count, result, sources, next, hint);
    }

    /// <summary>The tier input with what the places store knows: ore evidence, threats and quiet sites with their times.</summary>
    internal static TierInput MakeInput(HostContext ctx, WorldSnapshot world, string? tierId, string? returnTo, IReadOnlyDictionary<string, DateTimeOffset> loss)
    {
        var quiet = ctx.Places!.QuietSites;
        return new TierInput(world, ctx.Config, tierId, returnTo, loss)
        {
            Places = ctx.Places.All,
            QuietSites = quiet.Where(q => q.Quiet).Select(q => (q.SolarSystemId, q.Position)).ToList(),
            QuietRecords = quiet,
        };
    }

    /// <summary>What the game itself suggests. Printed, never acted on.</summary>
    private async Task<Hint?> ReadHintAsync(CancellationToken ct)
    {
        try
        {
            var r = await ctx.Client.ReadAsync("list_objectives", null, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok || r.Result is not { } root || !root.TryGetProperty("objectives", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var o in arr.EnumerateArray())
            {
                if (o.TryGetProperty("completed", out var c) && c.ValueKind == JsonValueKind.True) continue;
                string title = o.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                if (title.Length == 0) continue;
                string? marker = null;
                if (o.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
                    foreach (var task in tasks.EnumerateArray())
                        if (task.TryGetProperty("marker", out var m) && m.ValueKind == JsonValueKind.True && task.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } ps)
                        { marker = ps; break; }
                int done = root.TryGetProperty("completed", out var d) && d.TryGetInt32(out var di) ? di : 0;
                int total = root.TryGetProperty("total", out var tt) && tt.TryGetInt32(out var ti) ? ti : 0;
                if (marker == null)
                {
                    var mr = await ctx.Client.ReadAsync("list_markers", null, ct).ConfigureAwait(false);
                    if (mr.Outcome == GhostOutcome.Ok && mr.Result is { } mroot && mroot.TryGetProperty("markers", out var ma) && ma.ValueKind == JsonValueKind.Array)
                    {
                        double? best = null;
                        foreach (var mk in ma.EnumerateArray())
                            if (mk.TryGetProperty("distance", out var dd) && dd.TryGetDouble(out var dv) && (best == null || dv < best)) best = dv;
                        if (best != null) marker = Text.Dist(best);
                    }
                }
                return new Hint(Text.Clean(title), done, total, marker);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return null;
    }
}
