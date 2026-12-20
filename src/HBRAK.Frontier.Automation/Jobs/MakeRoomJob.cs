using System.Globalization;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>
/// A finished product does not fit in the hold (the Assembler: 256 m3): refine the ore aboard, which shrinks it, throw out by-products above their limits, and collect.
/// What is still short goes overboard at the base place, and only while the user allows it: <see cref="ExtraFile"/>, first line the time until which, then names that may go.
/// </summary>
public sealed class MakeRoomJob(IGhostClient client, IProductionJob production, ISnapshotBuilder snapshots, WasteDump waste, SnapshotLiveFacts facts,
    Func<string, CancellationToken, Task<JobReport?>> toBasePlace, Action<string> tell, TimeProvider time)
{
    private const double ExtraKeepM3 = 2, MarginM3 = 1;
    public string? ExtraFile { get; init; }

    private static double Free(WorldSnapshot w) => w.Containers.Where(c => !c.Dedicated).Select(c => c.Free).DefaultIfEmpty(0).Max();

    public async Task<JobReport> RunAsync(long facility, double needM3, string goalId, CancellationToken ct)
    {
        static JobReport No(string code, string text) => JobReport.Of(JobOutcome.Blocked, code, text);
        var failed = new HashSet<int>();
        bool extraDone = false, moved = false;
        for (int round = 0; round < 25; round++)
        {
            ct.ThrowIfCancellationRequested();
            if ((await snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot is not { } w) return No("read_failed", "the ship could not be read");
            if (Free(w) >= needM3 + MarginM3) return await production.CollectAsync(facility, ct).ConfigureAwait(false);
            if (await waste.RunAsync(w, goalId, ct).ConfigureAwait(false) > 0) { await Task.Delay(TimeSpan.FromSeconds(20), time, ct).ConfigureAwait(false); continue; }
            if (OreStep(w, goalId, failed) is { } step)
            {
                var r = await production.RunAsync(step, ct).ConfigureAwait(false);
                tell($"Making room: refining {step.StartableRuns} {step.RecipeName}: {r.Outcome}.");
                if (r.Outcome != JobOutcome.Done) failed.Add(step.RecipeId);
                continue;
            }
            if (!moved && Moves(w) is { Count: > 0 } moves)
            {
                moved = true;
                foreach (var (item, to) in moves)
                    await client.ActAsync("move_to_container", new JsonObject { ["item_id"] = JobJson.Id(item.ItemId), ["container_id"] = JobJson.Id(to), ["quantity"] = 0 },
                        new CommandIntent(IntentKind.Build, "room for a finished product", goalId), ct).ConfigureAwait(false);
                tell($"Making room: moved {moves.Sum(m => m.Item.Volume):0} m3 to the small containers.");
                continue;
            }
            if (extraDone || Extra() is not { } names) return No("no_room", $"the product needs {needM3:0} m3 and only {Free(w):0} m3 can be made free");
            if (await toBasePlace("make-room", ct).ConfigureAwait(false) is { } no) return no;
            if ((await snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot is not { } here) return No("read_failed", "the ship could not be read");
            extraDone = true;
            var out_ = ForRoom(here.Cargo, names, needM3 + MarginM3 - Free(here));
            if (out_.Count == 0) continue;
            facts.MarkWaste(out_.Select(s => s.ItemId));
            try
            {
                var r = await client.ActAsync("jettison", new JsonObject { ["item_ids"] = new JsonArray(out_.Select(s => (JsonNode?)JobJson.Id(s.ItemId)).ToArray()) },
                    new CommandIntent(IntentKind.Production, "room for a finished product", goalId), CancellationToken.None).ConfigureAwait(false);
                tell($"Making room: threw {out_.Sum(s => s.Volume):0} m3 overboard ({string.Join(", ", out_.Select(s => s.Name).Distinct())}): {r.Outcome}.");
            }
            finally { facts.MarkWaste([]); }
            await Task.Delay(TimeSpan.FromSeconds(20), time, ct).ConfigureAwait(false);
        }
        return No("no_room", "making room took too many steps");
    }

    /// <summary>Whole stacks from the largest container into the free room of the others.</summary>
    public static IReadOnlyList<(CargoStack Item, long To)> Moves(WorldSnapshot w)
    {
        var holds = w.Containers.Where(c => !c.Dedicated).OrderByDescending(c => c.Capacity).ToList();
        var res = new List<(CargoStack, long)>();
        if (holds.Count < 2) return res;
        var free = holds.Skip(1).ToDictionary(c => c.ContainerId, c => c.Free - 0.1);
        foreach (var s in w.Cargo.Where(c => c.ContainerId == holds[0].ContainerId && c.Volume >= 0.5).OrderByDescending(c => c.Volume))
            if (free.Where(f => f.Value >= s.Volume).OrderBy(f => f.Value).Select(f => (long?)f.Key).FirstOrDefault() is { } to) { res.Add((s, to)); free[to] -= s.Volume; }
        return res;
    }

    /// <summary>Named goods first, then by-products down to 2 m3 each, the largest first, and no more than what is short.</summary>
    public static IReadOnlyList<CargoStack> ForRoom(IReadOnlyList<CargoStack> cargo, IReadOnlySet<string> names, double shortM3)
    {
        var res = new List<CargoStack>();
        void Take(CargoStack s) { res.Add(s); shortM3 -= s.Volume; }
        foreach (var s in cargo.Where(c => names.Contains(c.Name)).OrderByDescending(c => c.Volume)) if (shortM3 > 0) Take(s);
        var left = cargo.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.Sum(c => c.Volume));
        foreach (var s in cargo.Where(c => !c.IsFuel && c.Unit == MaterialUnit.Kg && Stores.ByProducts.ContainsKey(c.Name)).OrderByDescending(c => c.Volume))
            if (shortM3 > 0 && left[s.Name] - s.Volume >= ExtraKeepM3) { Take(s); left[s.Name] -= s.Volume; }
        return res;
    }

    private static PlanStep? OreStep(WorldSnapshot w, string goalId, HashSet<int> failed)
    {
        double free = Free(w);
        foreach (var ore in w.Cargo.Where(c => c.Unit == MaterialUnit.Units).GroupBy(c => c.TypeId).OrderByDescending(g => g.Sum(c => c.Volume)))
            foreach (var r in w.Recipes.Where(r => r.Kind == RecipeKind.Refine && !failed.Contains(r.RecipeId) && r.Inputs.Count == 1 && r.Inputs[0].TypeId == ore.Key && r.Inputs[0].Unit == MaterialUnit.Units && r.Outputs.Count > 0))
            {
                if (w.Facilities.FirstOrDefault(f => f.Online && f.Job is null && r.FacilityIds.Contains(f.ModuleId)) is not { } at) continue;
                double made = r.Outputs.Sum(o => o.PerRun * w.VolumePerUnit.GetValueOrDefault(o.TypeId)), eats = ore.Sum(c => c.Volume) / ore.Sum(c => c.Quantity) * r.Inputs[0].PerRun;
                if (made <= 0 || made > eats * 0.9) continue;                      // refining must really shrink it (Bloom hardly does)
                int runs = (int)Math.Min(Math.Min(Math.Floor(ore.Sum(c => c.Quantity) / r.Inputs[0].PerRun), r.MaxRuns), Math.Floor((free - 2) / made));
                if (runs < 1) continue;
                return new PlanStep(goalId, r.RecipeId, r.Name, runs, runs, at.ModuleId, [new InputChoice(r.Inputs[0].Index, ore.Key, runs * r.Inputs[0].PerRun)],
                    r.Outputs.Select(o => o with { PerRun = o.PerRun * runs }).ToList(), StepState.Ready, true, "room for a finished product");
            }
        return null;
    }

    private IReadOnlySet<string>? Extra()
    {
        try
        {
            if (ExtraFile is not { } f || !File.Exists(f)) return null;
            var lines = File.ReadAllLines(f).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.Count > 0 && DateTimeOffset.TryParse(lines[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) && time.GetUtcNow() < until
                ? lines.Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        }
        catch (IOException) { return null; }
    }
}
