using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Jobs;

public sealed partial class MiningJob
{
    private sealed record BeamRead(bool Firing, bool Stopping, string? NewFailure, double? HeatReleaseS, double? Range, bool Ok);
    private enum Start { Started, RockGone, Failed }

    // ------------------------------------------------------------------ one beam

    private async Task<bool> BeamStep(Run r, CancellationToken ct)
    {
        r.BeamRan = false;
        r.BeamChunks.Clear();
        if (r.Enough) return true;
        if (_steps is not null && !r.Sample && !r.MineShown) { r.MineShown = true; _steps.Start("mine", $"Mine until {Fmt(r.Target)} {r.OreName ?? "ore"}"); }
        if (r.Beams >= MaxBeams) return Fail(r, JobOutcome.Blocked, "no_progress", $"{MaxBeams} beams were not enough");
        if (_config.Mining.MaxBeamSeconds > 0 && r.BeamSeconds >= _config.Mining.MaxBeamSeconds)
            return Fail(r, JobOutcome.Blocked, "beam_time_limit", $"the beam ran {Fmt(r.BeamSeconds)} s, the limit is {Fmt(_config.Mining.MaxBeamSeconds)} s");

        // place again, before every rock and every beam
        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (w is null) return Fail(r, JobOutcome.Blocked, "no_snapshot", "the world could not be read");
        if (PlaceProblem(r, w) is { } pp) { r.AtPlace = false; return Fail(r, JobOutcome.Refused, pp.Code, pp.Message); }
        if (!await PrepareLaserAsync(r, w, ct).ConfigureAwait(false)) return false;

        // room for one chunk, then how many chunks
        var cargo = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        if (cargo is null) return Fail(r, JobOutcome.Blocked, "read_failed", "list_cargo could not be read");
        r.TotalsBase ??= new Dictionary<int, double>(cargo.Totals);
        foreach (var (t, n) in cargo.Names) r.Names[t] = n;
        if (r.Rock is null && !await ChooseRockAsync(r, ct).ConfigureAwait(false)) return false;
        var margin = _config.Mining.CargoMarginM3;
        var upc = Math.Max(0.1, r.Upc);
        if (cargo.Free < upc + margin - 1e-9)
            return Fail(r, JobOutcome.Blocked, "chunk_too_big", $"one chunk holds about {Fmt(upc)} m3 and {Fmt(margin)} m3 margin, but only {Fmt(cargo.Free)} m3 are free");
        var wanted = r.Sample ? 1 : Math.Max(1, (int)Math.Ceiling((r.Target - r.Mined) / upc - 1e-9));
        wanted = Math.Min(wanted, Math.Max(1, (int)Math.Floor((cargo.Free - margin) / upc + 1e-9)));
        if (r.Cfg is { MaxUnitsPerTrip: > 0 } cfg)
        {
            var left = cfg.MaxUnitsPerTrip - r.Mined - r.Other;
            if (left <= 0) return Fail(r, JobOutcome.Blocked, "trip_limit", $"the place allows {Fmt(cfg.MaxUnitsPerTrip)} units per trip");
            wanted = Math.Min(wanted, Math.Max(1, (int)Math.Floor(left / upc + 1e-9)));
        }

        if (!await ReadyToFireAsync(r, ct).ConfigureAwait(false)) return false;
        if (RulesMode && !await LookAsync(r, "before the beam", ct).ConfigureAwait(false)) return false;

        return await FireAsync(r, wanted, ct).ConfigureAwait(false);
    }

    /// <summary>Flying is over, the rock is in sight, the ship stands in shade within 2 km. A lost rock is replaced.</summary>
    private async Task<bool> ReadyToFireAsync(Run r, CancellationToken ct)
    {
        if (r.Rock is null && !await ChooseAndShadeAsync(r, ct).ConfigureAwait(false)) return false;
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; ; i++)
            {
                var f = await _client.ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
                var flying = f.Outcome == GhostOutcome.Ok && JobJson.Get(JobJson.Get(f.Result, "guided"), "flight") is not null;
                var ss = await _client.ReadAsync("get_ship_state", null, ct).ConfigureAwait(false);
                var leaping = ss.Outcome == GhostOutcome.Ok && string.Equals(JobJson.Str(ss.Result, "mode_name"), "leap", StringComparison.OrdinalIgnoreCase);
                if (!flying && !leaping) break;
                if (i >= 23) return Fail(r, JobOutcome.Blocked, "still_flying", "the ship is still flying after 60 s");
                await Task.Delay(TimeSpan.FromSeconds(2.5), _time, ct).ConfigureAwait(false);
            }
            var rock = r.Rock!.Value;
            var list = await NearbyAsync(r, JobJson.Args(("category_ids", Ints(25)), ("distance", 100000)), ct).ConfigureAwait(false);
            if (list is null) return Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read");
            var obj = list.FirstOrDefault(o => o.Ball == rock && IsRock(o));
            if (obj is null)
            {
                r.Tried.Add(rock);
                r.Rock = null;
                if (!await ChooseAndShadeAsync(r, ct).ConfigureAwait(false)) return false;
                continue;
            }
            var t = await _client.ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
            var shade = t.Outcome == GhostOutcome.Ok && JobJson.Num(t.Result, "external") is { } e && e < ShadeBelowK
                && (e < Pilot.HotOutsideK || JobJson.Num(t.Result, "internal") is { } hull && hull < Pilot.SunWorkHullK);
            r.HotOutside = t.Outcome == GhostOutcome.Ok && JobJson.Num(t.Result, "external") is >= Pilot.HotOutsideK;
            if (shade && obj.Distance <= MaxSurfaceGapM) return true;
            if (round == 1) return Fail(r, JobOutcome.Blocked, shade ? "out_of_range" : "no_shade", shade ? $"the rock is {obj.Distance:0} m away" : "the ship stands in the light and the hull is too hot to fire");
            if (!await EnsureShadeAsync(r, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }

    private async Task<bool> ChooseAndShadeAsync(Run r, CancellationToken ct) =>
        await ChooseRockAsync(r, ct).ConfigureAwait(false) && await EnsureShadeAsync(r, ct).ConfigureAwait(false);

    private async Task<bool> FireAsync(Run r, int wanted, CancellationToken ct)
    {
        var rock = r.Rock!.Value;
        // what floats here before this beam: never ours
        var before = await NearbyAsync(r, JobJson.Args(("distance", 2600), ("skip_category_ids", Ints(2, 6))), ct).ConfigureAwait(false);
        if (before is null) return Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read");
        r.Baseline.Clear();
        foreach (var o in before) r.Baseline.Add(o.Ball);
        foreach (var h in r.Handled) r.Baseline.Add(h);

        var st = await ReadBeamAsync(r, ct).ConfigureAwait(false);
        if (st.Firing || st.Stopping)
        {
            r.BeamTouched = true; r.BeamMaybeOn = true;        // a beam of ours that nobody stopped
            if (!await StopBeamAsync(r, "beam still on before a new one").ConfigureAwait(false)) return Fail(r, JobOutcome.Unknown, "beam_not_off", "a running beam could not be stopped");
        }

        (double X, double Y)? aim = null;
        if (r.AimStep > 0)
        {
            var k = 0.4 * r.RockRadius;
            aim = r.AimStep switch { 1 => (k, 0), 2 => (-k, 0), 3 => (0, k), _ => (0, -k) };
        }
        var s = await StartBeamAsync(r, rock, aim, IsRock, ct).ConfigureAwait(false);
        if (s == Start.Failed) { await StopBeamAsync(r, "start failed").ConfigureAwait(false); return false; }
        if (s == Start.RockGone) { r.Tried.Add(rock); r.Rock = null; return true; }

        r.Beams++;
        r.BeamRan = true;
        var begin = _time.GetUtcNow();
        var lastCount = begin;
        var notFiring = 0;
        var lastLook = begin;
        string stop = "time";
        string? failure = null;
        double? release = null;
        try
        {
            while (true)
            {
                await Task.Delay(Second, _time, ct).ConfigureAwait(false);
                var b = await ReadBeamAsync(r, ct).ConfigureAwait(false);
                if (b.NewFailure is { } f) { failure = f; release = b.HeatReleaseS; stop = "failure"; break; }
                notFiring = b.Ok && !b.Firing ? notFiring + 1 : 0;
                var now = _time.GetUtcNow();
                if (now - lastCount >= TwoSeconds)
                {
                    lastCount = now;
                    await CountChunksAsync(r, ct).ConfigureAwait(false);
                    var frac = CapacitorFraction(await _client.ReadAsync("get_vitals", null, ct).ConfigureAwait(false));
                    if (frac is { } fr && fr < _config.Safety.MinCapacitorFraction) { stop = "capacitor"; break; }
                }
                if (RulesMode && now - lastLook >= LookEvery)
                {
                    lastLook = now;
                    if (!await LookAsync(r, "during the beam", ct, record: true).ConfigureAwait(false)) { stop = "unsafe"; break; }     // 23 B4: beam off, leave the chunks
                }
                if (r.BeamChunks.Count >= wanted) { stop = "enough"; break; }
                if ((now - begin).TotalSeconds >= (r.HotOutside ? HotBeamSecondsMax : BeamSecondsMax)) { stop = "time"; break; }
                if (notFiring >= 3) { stop = "not_firing"; break; }
            }
        }
        finally
        {
            r.BeamSeconds += (_time.GetUtcNow() - begin).TotalSeconds;
            await StopBeamAsync(r, "beam ended: " + stop).ConfigureAwait(false);
        }
        if (r.BeamMaybeOn) return Fail(r, JobOutcome.Unknown, "beam_not_off", "the beam could not be confirmed off");

        if (stop == "unsafe") return false;          // LookAsync set the result
        switch (stop)
        {
            case "failure": return await HandleFailureAsync(r, failure!, release, ct).ConfigureAwait(false);
            case "capacitor": return await WaitCapacitorAsync(r, ct).ConfigureAwait(false);
            case "not_firing" when r.BeamChunks.Count == 0:
                r.Tried.Add(rock); r.Rock = null;               // the rock gave nothing and the beam died: another rock
                return true;
            case "time" when r.BeamChunks.Count == 0:
                if (r.AimStep < 4) r.AimStep++;                  // aim at another point of the rock, then the next rock
                else { r.Tried.Add(rock); r.Rock = null; }
                return true;
        }
        return true;
    }

    private async Task CountChunksAsync(Run r, CancellationToken ct)
    {
        var list = await NearbyAsync(r, JobJson.Args(("distance", 2600), ("skip_category_ids", Ints(2, 6))), ct).ConfigureAwait(false);
        if (list is null) return;
        foreach (var o in list.Where(IsChunk))
            if (!r.Baseline.Contains(o.Ball) && !r.BeamChunks.ContainsKey(o.Ball)) { r.BeamChunks[o.Ball] = o.Type; r.ChunkTypes.Add(o.Type); if (o.TypeName.Length > 0) r.Names[o.Type] = o.TypeName; }
    }

    private async Task<bool> HandleFailureAsync(Run r, string reason, double? releaseS, CancellationToken ct)
    {
        var n = r.Failures[reason] = r.Failures.GetValueOrDefault(reason) + 1;
        switch (reason)
        {
            case "NoCharges":
                if (n >= 2) return Fail(r, JobOutcome.Blocked, "no_lens", "the laser reports NoCharges again after a lens was loaded");
                r.LensSpent = true;                               // it may still show as loaded: the next round swaps it
                return true;
            case "NotEnoughEnergy":
                return await WaitCapacitorAsync(r, ct).ConfigureAwait(false) && (n < 6 || Fail(r, JobOutcome.Blocked, "low_capacitor", "the laser keeps running short of energy"));
            case "TooHot":
                if (n >= 3) return Fail(r, JobOutcome.Blocked, "overheating", "the beam overheated three times");
                await Task.Delay(TimeSpan.FromSeconds(releaseS is > 0 ? Math.Min(releaseS.Value + 1, 120) : 60), _time, ct).ConfigureAwait(false);
                return true;
            case "MiningLaserTooWeak":
                if (r.Rock is { } rock) r.Tried.Add(rock);
                r.Rock = null;
                return true;
            default:
                if (n >= 2) return Fail(r, JobOutcome.Blocked, "beam_failed", $"the beam failed twice: {reason}");
                return true;
        }
    }

    // ------------------------------------------------------------------ start

    private async Task<Start> StartBeamAsync(Run r, long ball, (double X, double Y)? aim, Func<Obj, bool> valid, CancellationToken ct)
    {
        var unknown = 0;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            // the target is looked at again just before it is hit
            var list = await NearbyAsync(r, JobJson.Args(("category_ids", Ints(25)), ("distance", 100000)), ct).ConfigureAwait(false);
            if (list is null) { Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read"); return Start.Failed; }
            var target = list.FirstOrDefault(o => o.Ball == ball);
            if (target is null || !valid(target)) return Start.RockGone;

            var args = JobJson.Args(("module_id", JobJson.Id(r.ModuleId)), ("ball_id", JobJson.Id(ball)));
            if (aim is { } a) { args["x"] = a.X; args["y"] = a.Y; args["z"] = 0; }
            r.BeamTouched = true;
            r.BeamMaybeOn = true;                                  // before the call: an unknown outcome may still have started it
            var reply = await _client.ActAsync("start_mining", args, r.Intent, ct).ConfigureAwait(false);
            switch (JobJson.Classify(reply))
            {
                case Reply.Ok:
                    await StartHelpersAsync(r, args, ct).ConfigureAwait(false);
                    return Start.Started;
                case Reply.Refused:
                    var code = JobJson.Code(reply);
                    if (code == "already_firing") return Start.Started;     // stopped with the others at the end
                    r.BeamMaybeOn = false;
                    if (code == "cooldown" || JobJson.Mentions(reply, "cooldown")) { await Task.Delay(TwoSeconds, _time, ct).ConfigureAwait(false); continue; }
                    if (code == "unknown_object") return Start.RockGone;
                    if (++r.OtherRefusals >= 2) { Fail(r, JobOutcome.Blocked, code, $"start_mining: {JobJson.Message(reply)}"); return Start.Failed; }
                    await Task.Delay(TwoSeconds, _time, ct).ConfigureAwait(false);
                    continue;
                case Reply.Denied:
                case Reply.NotSent:
                    r.BeamMaybeOn = false;
                    Fail(r, JobOutcome.Blocked, JobJson.Code(reply), $"start_mining was not sent: {JobJson.Message(reply)}");
                    return Start.Failed;
                default:
                    // unknown outcome: it may be firing. Look, never fire blindly twice.
                    await Task.Delay(Second, _time, ct).ConfigureAwait(false);
                    var st = await ReadBeamAsync(r, ct).ConfigureAwait(false);
                    if (st.Firing) return Start.Started;
                    if (++unknown >= 2) { Fail(r, JobOutcome.Unknown, "start_unconfirmed", "start_mining had an unknown outcome and no beam was seen"); return Start.Failed; }
                    continue;
            }
        }
        Fail(r, JobOutcome.Blocked, "cooldown", "start_mining stayed in cooldown");
        return Start.Failed;
    }

    /// <summary>The other lasers on the same rock. Best effort: the first laser decides about the job.</summary>
    private async Task StartHelpersAsync(Run r, JsonObject first, CancellationToken ct)
    {
        foreach (var id in r.Helpers)
        {
            var args = (JsonObject)first.DeepClone();
            args["module_id"] = JsonNode.Parse(GhostJson.WriteId(id).ToJsonString());
            r.HelpersOn.Add(id);
            var reply = await _client.ActAsync("start_mining", args, r.Intent, ct).ConfigureAwait(false);
            if (JobJson.Classify(reply) is Reply.Denied or Reply.NotSent) r.HelpersOn.Remove(id);
        }
    }

    private async Task StopHelpersAsync(Run r, CommandIntent intent)
    {
        foreach (var id in r.HelpersOn.ToList())
            for (var attempt = 0; attempt < 3 && r.HelpersOn.Contains(id); attempt++)
            {
                await _client.ActAsync("stop_mining", JobJson.Args(("module_id", JobJson.Id(id))), intent, CancellationToken.None).ConfigureAwait(false);
                for (var i = 0; i < 4; i++)
                {
                    var st = await _client.ReadAsync("get_beam_state", JobJson.Args(("module_id", JobJson.Id(id))), CancellationToken.None, CallPriority.Safety).ConfigureAwait(false);
                    if (st.Outcome == GhostOutcome.Ok && JobJson.Bool(st.Result, "firing") != true && JobJson.Bool(st.Result, "stopping") != true) { r.HelpersOn.Remove(id); break; }
                    await Task.Delay(Second, _time, CancellationToken.None).ConfigureAwait(false);
                }
            }
    }

    // ------------------------------------------------------------------ beam state and stop

    private async Task<BeamRead> ReadBeamAsync(Run r, CancellationToken ct, CallPriority priority = CallPriority.Normal)
    {
        var reply = await _client.ReadAsync("get_beam_state", JobJson.Args(("module_id", JobJson.Id(r.ModuleId))), ct, priority).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || reply.Result is not { } res) return new BeamRead(false, false, null, null, null, false);
        string? fresh = null;
        var max = r.SeenSeq;
        var index = 0;
        foreach (var f in JobJson.Arr(res, "failures"))
        {
            var seq = f.ValueKind == JsonValueKind.Object ? (long?)JobJson.Num(f, "seq") : null;
            var reason = f.ValueKind == JsonValueKind.String ? f.GetString() : JobJson.Str(f, "reason") ?? JobJson.Str(f, "code") ?? JobJson.Str(f, "type");
            var key = seq ?? index;
            index++;
            if (key > r.SeenSeq && reason is { Length: > 0 }) fresh = reason;
            max = Math.Max(max, key);
        }
        r.SeenSeq = max;
        return new BeamRead(JobJson.Bool(res, "firing") == true, JobJson.Bool(res, "stopping") == true, fresh,
            JobJson.Num(JobJson.Get(res, "heat"), "release_in_s"), JobJson.Num(res, "range"), true);
    }

    /// <summary>
    /// <paramref name="force"/> sends stop_mining even when the beam is believed off (an abnormal exit: cancel, interrupt, exception): the last act is then always a stop.
    /// stop_mining, then get_beam_state until neither firing nor stopping (at most 10 s), up to 3 times, then an alert. not_firing is success.
    /// Idempotent and serialised: a second caller waits and finds the beam off. Sent with Safety priority; never cancelled by the run's token.
    /// </summary>
    private async Task<bool> StopBeamAsync(Run r, string why, bool force = false)
    {
        await r.StopLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var intent = new CommandIntent(IntentKind.Mining, "beam off: " + why, r.Order.GoalId, CallPriority.Safety);
            if (r.HelpersOn.Count > 0) await StopHelpersAsync(r, intent).ConfigureAwait(false);
            if (!r.BeamTouched || (!r.BeamMaybeOn && !force)) return true;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await _client.ActAsync("stop_mining", JobJson.Args(("module_id", JobJson.Id(r.ModuleId))), intent, CancellationToken.None).ConfigureAwait(false);
                for (var i = 0; i <= 10; i++)
                {
                    if (i > 0) await Task.Delay(Second, _time, CancellationToken.None).ConfigureAwait(false);
                    var st = await ReadBeamAsync(r, CancellationToken.None, CallPriority.Safety).ConfigureAwait(false);
                    if (st.Ok && !st.Firing && !st.Stopping) { r.BeamMaybeOn = false; return true; }
                }
            }
            _log?.Write("alert", new JsonObject { ["unit"] = "mining", ["message"] = $"the beam of module {r.ModuleId} could not be confirmed off after 3 stop_mining calls ({why})" });
            return false;
        }
        finally
        {
            r.StopLock.Release();
        }
    }
}
