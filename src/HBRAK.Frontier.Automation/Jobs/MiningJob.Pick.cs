using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

public sealed partial class MiningJob
{
    private async Task<bool> PickUpStep(Run r, CancellationToken ct)
    {
        if (!r.BeamRan) return true;
        r.BeamRan = false;
        if (_steps is not null && !r.Sample) { r.PickShown = true; _steps.Start("pick", "Pick up the chunks"); }
        if (r.BeamMaybeOn && !await StopBeamAsync(r, "before pick-up").ConfigureAwait(false)) return Fail(r, JobOutcome.Unknown, "beam_not_off", "the beam could not be confirmed off");
        await Task.Delay(Second, _time, ct).ConfigureAwait(false);          // 1 s after the beam is off
        var arrived = await TakeNewAsync(r, IsChunk, ChunkReachM, ct).ConfigureAwait(false);
        if (arrived < 0) return false;
        var settled = await SettleAsync(r, arrived, ct).ConfigureAwait(false);
        if (r.PickShown) _steps?.Progress("pick", r.Chunks, null, "chunks");
        return settled;
    }

    /// <summary>
    /// Takes every object that appeared after this beam started and matches <paramref name="isTarget"/>, nearest first, 2 s apart. Chunks left behind from before the beam stay.
    /// Returns how many arrived (accepted, or unknown_object = most likely already aboard); -1 when a take was denied (result set).
    /// </summary>
    private async Task<int> TakeNewAsync(Run r, Func<Obj, bool> isTarget, double reach, CancellationToken ct)
    {
        var arrived = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            var list = await NearbyAsync(r, JobJson.Args(("distance", 2600), ("skip_category_ids", Ints(2, 6))), ct).ConfigureAwait(false);
            if (list is null) break;
            var fresh = list.Where(o => isTarget(o) && !r.Baseline.Contains(o.Ball) && !r.Handled.Contains(o.Ball) && o.Distance <= reach).OrderBy(o => o.Distance).ToList();
            if (fresh.Count == 0) break;
            foreach (var o in fresh)
            {
                r.Handled.Add(o.Ball);
                r.ChunkTypes.Add(o.Type);
                if (o.TypeName.Length > 0) r.Names[o.Type] = o.TypeName;
                var reply = await _client.ActAsync("take", JobJson.Args(("ball_id", JobJson.Id(o.Ball))), r.Intent, ct).ConfigureAwait(false);
                switch (JobJson.Classify(reply))
                {
                    case Reply.Ok:
                        arrived++;
                        break;
                    case Reply.Refused:
                        if (JobJson.Code(reply) == "unknown_object") arrived++;     // gone: almost always already aboard; the cargo counts it once
                        break;                                                       // not_takeable and the rest: left
                    case Reply.Denied:
                    case Reply.NotSent:
                        Fail(r, JobOutcome.Blocked, JobJson.Code(reply), $"take was not sent: {JobJson.Message(reply)}");
                        return -1;
                    default:
                        arrived++;                                                   // unknown outcome: never repeated, the cargo tells
                        break;
                }
                await Task.Delay(TwoSeconds, _time, ct).ConfigureAwait(false);
            }
        }
        return arrived;
    }

    /// <summary>
    /// Reads list_cargo until two reads 2 s apart agree (at most 10 s; it lags behind the hold, so with chunks taken and nothing yet arrived it keeps waiting).
    /// Mined = increase of the ore. Units per chunk is learned from the increase per arrived chunk, the largest seen.
    /// </summary>
    private async Task<bool> SettleAsync(Run r, int arrived, CancellationToken ct)
    {
        var begin = _time.GetUtcNow();
        CargoRead? prev = null;
        CargoRead? cur = null;
        while (true)
        {
            cur = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false) ?? cur;
            if (cur is not null && prev is not null && Same(prev.Totals, cur.Totals) && (arrived == 0 || Gain(r, cur) > 1e-9)) break;
            if (_time.GetUtcNow() - begin >= TimeSpan.FromSeconds(10)) break;
            prev = cur;
            await Task.Delay(TwoSeconds, _time, ct).ConfigureAwait(false);
        }
        if (cur is null) return Fail(r, JobOutcome.Blocked, "read_failed", "list_cargo could not be read");
        foreach (var (t, n) in cur.Names) r.Names[t] = n;
        r.TotalsBase ??= new Dictionary<int, double>();

        if (r.Ore is null)                                                           // a sample: the ore is what grew most among the chunk types
        {
            var best = r.ChunkTypes.Count > 0 ? r.ChunkTypes : cur.Totals.Keys.ToHashSet();
            r.Ore = best.OrderByDescending(t => cur.Totals.GetValueOrDefault(t) - r.TotalsBase.GetValueOrDefault(t)).Cast<int?>().FirstOrDefault();
            if (r.Sample && r.Order.WantedOreTypeId is { } wantOre && r.Ore == wantOre && r.Order.WantedUnits > 0) { r.Sample = false; r.Promoted = true; }   // 23 B5
        }
        if (r.Ore is { } ore)
        {
            r.OreName = r.Names.GetValueOrDefault(ore) ?? r.OreName;
            var gain = cur.Totals.GetValueOrDefault(ore) - r.TotalsBase.GetValueOrDefault(ore);
            if (gain > 0)
            {
                r.Mined += gain;
                if (arrived > 0) { r.Learned = Math.Max(r.Learned, gain / arrived); r.Upc = r.Learned; }
            }
            foreach (var t in r.ChunkTypes)
                if (t != ore && cur.Totals.GetValueOrDefault(t) - r.TotalsBase.GetValueOrDefault(t) is var g && g > 0) r.Other += g;
            if (gain > 0 && r.RockType is { } rt) _places?.RecordRock(rt, ore, r.Learned > 0 ? r.Learned : gain);
        }
        r.Chunks += arrived;
        r.TotalsBase = new Dictionary<int, double>(cur.Totals);
        return true;
    }

    private static double Gain(Run r, CargoRead cur)
    {
        var baseTotals = r.TotalsBase;
        if (baseTotals is null) return 0;
        var types = r.Ore is { } o ? [o] : r.ChunkTypes.ToList();
        return types.Sum(t => cur.Totals.GetValueOrDefault(t) - baseTotals.GetValueOrDefault(t));
    }

    private static bool Same(IReadOnlyDictionary<int, double> a, IReadOnlyDictionary<int, double> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && Math.Abs(v - kv.Value) < 1e-9);
}
