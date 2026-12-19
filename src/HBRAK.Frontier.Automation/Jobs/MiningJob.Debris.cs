using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

public sealed partial class MiningJob
{
    private const double DebrisGapM = 800;
    private const double DebrisBurstS = 1.5;

    /// <summary>
    /// Cuts Salvageable Debris from 800 m (in its shade if its radius is at least 75 m): a burst of 1.5 s, stop_mining, wait 1.5 s, take the new pieces of group Salvage.
    /// Three bursts without a piece: the next debris. Debris needs no mining place. Mined = pieces that arrived in the cargo.
    /// </summary>
    public async Task<MiningReport> CutDebrisAsync(string goalId, double pieces, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = new Run(new MiningOrder(goalId, "", null, null, pieces), cts, new CommandIntent(IntentKind.Mining, "cut debris", goalId),
            new CommandIntent(IntentKind.Travel, "to the debris", goalId)) { Sample = false, AtPlace = true };
        lock (_gate) _active.Add(run);
        var normal = false;
        try
        {
            if (!(pieces > 0)) return Finish(run, JobOutcome.Refused, "no_amount", "no pieces are asked for");
            await CutAsync(run, pieces, cts.Token).ConfigureAwait(false);
            normal = true;
            return Finish(run);
        }
        catch (OperationCanceledException)
        {
            if (run.Interrupted && !ct.IsCancellationRequested)
            {
                run.Result = null;
                return Finish(run, JobOutcome.Interrupted, "interrupted", "the job was interrupted; the beam is off");
            }
            throw;
        }
        finally
        {
            await StopBeamAsync(run, "debris run ended", force: !normal).ConfigureAwait(false);
            lock (_gate) _active.Remove(run);
        }
    }

    private async Task CutAsync(Run r, double wanted, CancellationToken ct)
    {
        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (w is null) { Fail(r, JobOutcome.Blocked, "no_snapshot", "the world could not be read"); return; }
        if (!w.Ship.InSpace || w.Ship.Berthed || w.Vitals.Docked) { Fail(r, JobOutcome.Refused, "not_in_space", "the ship is not in space"); return; }
        if (!await PrepareLaserAsync(r, w, ct).ConfigureAwait(false)) return;
        var cargo0 = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        if (cargo0 is null) { Fail(r, JobOutcome.Blocked, "read_failed", "list_cargo could not be read"); return; }
        if (cargo0.Free < 1) { Fail(r, JobOutcome.Blocked, "chunk_too_big", $"only {Fmt(cargo0.Free)} m3 are free"); return; }
        r.TotalsBase = new Dictionary<int, double>(cargo0.Totals);
        r.Ore = null;

        var pieceType = 0;
        while (r.Mined < wanted - 1e-9)
        {
            var list = await NearbyAsync(r, JobJson.Args(("category_ids", Ints(25)), ("distance", 100000)), ct).ConfigureAwait(false);
            if (list is null) { Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read"); return; }
            var debris = list.Where(o => IsDebris(o) && !r.Tried.Contains(o.Ball)).OrderBy(o => o.Distance).FirstOrDefault();
            if (debris is null) { Fail(r, JobOutcome.Blocked, "no_debris", "no Salvageable Debris is in sight"); return; }
            if (!await ApproachAsync(r, debris, ct).ConfigureAwait(false)) return;

            var empty = 0;
            while (empty < 3 && r.Mined < wanted - 1e-9)
            {
                if (r.Beams >= MaxBeams * 3) { Fail(r, JobOutcome.Blocked, "no_progress", "too many bursts"); return; }
                var heat = await _client.ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
                if (heat.Outcome == GhostOutcome.Ok && JobJson.Num(heat.Result, "internal") is { } hot && hot >= _config.Safety.HeatLimitK)
                { Fail(r, JobOutcome.Blocked, "too_hot", $"the hull is at {hot:0} K"); return; }

                var before = await NearbyAsync(r, JobJson.Args(("distance", 2600), ("skip_category_ids", Ints(2, 6))), ct).ConfigureAwait(false);
                if (before is null) { Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read"); return; }
                r.Baseline.Clear();
                foreach (var o in before) r.Baseline.Add(o.Ball);

                var s = await StartBeamAsync(r, debris.Ball, null, IsDebris, ct).ConfigureAwait(false);
                if (s == Start.Failed) return;
                if (s == Start.RockGone) { r.Tried.Add(debris.Ball); break; }
                r.Beams++;
                var begin = _time.GetUtcNow();
                try { await Task.Delay(TimeSpan.FromSeconds(DebrisBurstS), _time, ct).ConfigureAwait(false); }
                finally
                {
                    r.BeamSeconds += (_time.GetUtcNow() - begin).TotalSeconds;
                    await StopBeamAsync(r, "debris burst").ConfigureAwait(false);
                }
                if (r.BeamMaybeOn) { Fail(r, JobOutcome.Unknown, "beam_not_off", "the beam could not be confirmed off"); return; }
                await Task.Delay(TimeSpan.FromSeconds(DebrisBurstS), _time, ct).ConfigureAwait(false);

                var got = await TakeNewAsync(r, IsPiece, ChunkReachM, ct).ConfigureAwait(false);
                if (got < 0) return;
                if (got == 0)
                {
                    empty++;
                    await Task.Delay(TimeSpan.FromSeconds(0.6), _time, ct).ConfigureAwait(false);   // the laser refuses a new beam for 2 s after a stop
                    continue;
                }
                empty = 0;
                if (r.ChunkTypes.Count > 0) pieceType = r.ChunkTypes.First();
                r.Ore = pieceType;
                if (!await SettleAsync(r, got, ct).ConfigureAwait(false)) return;
            }
            r.Tried.Add(debris.Ball);
        }
        r.Finished = true;
    }

    /// <summary>Goes to 800 m from the debris, or into its shade when it is big (radius at least 75 m).</summary>
    private async Task<bool> ApproachAsync(Run r, Obj debris, CancellationToken ct)
    {
        var dir = await _client.ReadAsync("get_direction", JobJson.Args(("ball_id", JobJson.Id(debris.Ball))), ct).ConfigureAwait(false);
        var ship = await _client.ReadAsync("get_ship_state", null, ct).ConfigureAwait(false);
        var d = Vec(dir.Result, "direction");
        var p = Vec(ship.Result, "position");
        if (dir.Outcome != GhostOutcome.Ok || ship.Outcome != GhostOutcome.Ok || d is null || p is null || JobJson.Num(dir.Result, "centre_distance") is not { } centre)
            return Fail(r, JobOutcome.Blocked, "read_failed", "the position of the debris could not be read");
        var radius = centre - debris.Distance;
        if (radius >= 75)
        {
            r.Rock = debris.Ball;
            var go = await _pilot.GoToShadeAsync(debris.Ball, r.TravelIntent, ct).ConfigureAwait(false);
            if (!go.Arrived) return Fail(r, JobOutcome.Blocked, go.Code, go.Message);
        }
        else if (Math.Abs(debris.Distance - DebrisGapM) > 100 || radius < 75)
        {
            var target = new Vec3(p.Value.X + d.Value.X * centre, p.Value.Y + d.Value.Y * centre, p.Value.Z + d.Value.Z * centre);
            var go = await _pilot.GoAsync(target, DebrisGapM, r.TravelIntent, ct).ConfigureAwait(false);
            if (!go.Arrived) return Fail(r, JobOutcome.Blocked, go.Code, go.Message);
        }
        var f = await _client.ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
        if (f.Outcome == GhostOutcome.Ok && JobJson.Get(JobJson.Get(f.Result, "guided"), "flight") is not null) return Fail(r, JobOutcome.Blocked, "still_flying", "the ship is still flying");
        return true;
    }

    private static Vec3? Vec(JsonElement? e, string name)
    {
        var a = JobJson.Arr(e, name);
        return a.Count == 3 && a.All(x => x.ValueKind == JsonValueKind.Number) ? new Vec3(a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble()) : null;
    }
}
