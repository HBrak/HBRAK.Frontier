using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using static HBRAK.Frontier.Automation.Flight.PilotJson;

namespace HBRAK.Frontier.Automation.Flight;

// Hop, cast to a site, slingshot and the unstick routine (spec 10 B, with the facts of play session 2).
public sealed partial class Pilot
{
    public const double HopToleranceM = 10_000;
    public const double SiteToleranceM = 400_000;
    public const double HopShortM = 2_500;
    public const double ClearOfRockM = 2_000;
    public const double HopMaxInternalK = 800;
    /// <summary>From this chance on the ship turns to the plot first and the chance is read again.</summary>
    public const double WorthAligningFor = 0.3;
    /// <summary>The floor of a safety cast (the way out of a hot place).</summary>
    public const double RescueArrivalChance = 0.7;
    public const int MaxCasts = 3;
    public const int MaxPlotTries = 3;
    private static readonly TimeSpan AlignLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LandLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(30);
    private static readonly Regex Seconds = new(@"(\d+(?:\.\d+)?)\s*s", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // ------------------------------------------------------------------ hop and site

    /// <summary>Hop to open space: quote, plot, align, commit, land; at most three casts until the ship is within 10 km of the aim.</summary>
    private Task<TravelResult> HopCoreAsync(Vec3 point, CommandIntent intent, CancellationToken ct) =>
        CastEngineAsync(null, point, intent, ct);

    /// <summary>How many of the nearest cast targets are asked for their temperature.</summary>
    public const int CoolSitesAsked = 25;
    /// <summary>For the search every site of the system: the cold outer belt was beyond the nearest 25 and never looked at, and the ship stood idle (live 2026-12-20).</summary>
    public const int ScoutSitesAsked = 100;

    public int HopsLanded { get; private set; }
    public int SiteCastsLanded { get; private set; }

    public async Task<IReadOnlyList<ScoutSite>> FindScoutSitesAsync(CancellationToken ct) =>
        (await NaturalSitesAsync(1e9, ScoutSitesAsked, ct).ConfigureAwait(false)).Where(s => s.Site.Kelvin < 450).Select(s => s.Site).ToList();

    public async Task<IReadOnlyList<long>> FindCoolSitesAsync(CancellationToken ct)
    {
        // live 2026-12-20: fled 530 km, the nearest "other" site was the one with the attackers; real other sites are many million km away
        var cool = (await NaturalSitesAsync(1_000_000_000, CoolSitesAsked, ct).ConfigureAwait(false)).Where(s => s.Site.Kelvin < NoShadeNeededBelowK).ToList();
        return cool.Where(s => s.Visited).Concat(cool.Where(s => !s.Visited)).Take(3).Select(s => s.Site.Id).ToList();
    }

    private async Task<List<(ScoutSite Site, bool Visited)>> NaturalSitesAsync(double fromM, int ask, CancellationToken ct)
    {
        var list = await ReadAsync("list_cast_targets", null, ct).ConfigureAwait(false);
        if (Get(list, "targets") is not { ValueKind: JsonValueKind.Array } arr) return [];
        var found = new List<(ScoutSite, bool)>();
        foreach (var t in arr.EnumerateArray().Where(t => Str(t, "kind") == "site" && (Num(t, "distance") ?? 0) > fromM)
                     .OrderBy(t => Num(t, "distance") ?? double.MaxValue).Take(ask))
        {
            if (Get(t, "target_id") is not { } tid) continue;
            var id = GhostJson.ReadId(tid);
            var info = await ReadAsync("get_map_info", new JsonObject { ["item_id"] = GhostJson.WriteId(id) }, ct).ConfigureAwait(false);
            if (Get(info, "body") is not { ValueKind: JsonValueKind.Array } body) continue;
            string Line(string caption) => body.EnumerateArray().Where(b => Str(b, "caption") == caption).Select(b => Str(b, "text")).FirstOrDefault() ?? "";
            var m = Regex.Match(Line("Local Temperature"), @"^\s*(\d+(?:\.\d+)?)\s*K", RegexOptions.CultureInvariant);
            if (!m.Success || Line("Classification") != "NATURAL") continue;
            found.Add((new ScoutSite(id, Str(t, "name") ?? "", double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Num(t, "distance") ?? 0), Line("Status").StartsWith("VISITED", StringComparison.OrdinalIgnoreCase)));
        }
        return found;
    }

    public Task<TravelResult> CastToCoolSiteAsync(long siteId, CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Safety, $"cast to the cool site {siteId}", null, CallPriority.Safety);
        return RunAsync(intent, false, ct, t => CastToSiteCoreAsync(siteId, intent, t));
    }

    private Task<TravelResult> CastToSiteCoreAsync(long siteId, CommandIntent intent, CancellationToken ct) =>
        CastEngineAsync(siteId, null, intent, ct);

    /// <summary>
    /// The one cast loop. Facts: arrival.off_m is no miss distance (read get_direction after a site cast and recast, at most 3 casts, until within 400 km);
    /// the quote near a rock is 0.0 (fly 2 km clear and plot again; never commit below the floor); a settling refusal is waited out; the old arrival stays visible until the new cast ends;
    /// a broken cast can wedge the ship (unstick).
    /// </summary>
    private async Task<TravelResult> CastEngineAsync(long? siteId, Vec3? aim, CommandIntent intent, CancellationToken ct)
    {
        for (var cast = 1; cast <= MaxCasts; cast++)
        {
            if (await IsSuppressedAsync(ct).ConfigureAwait(false) && !await UnstickAsync(intent, ct).ConfigureAwait(false))
                return Fail("wedged", "the flight input is suppressed and the unstick routine did not free the ship");

            var w = await WorldAsync(ct).ConfigureAwait(false);
            if (w is null) return Fail("no_snapshot", "the world could not be read");
            if (w.Vitals.Docked || w.Ship.Berthed) return Fail("docked", "undock first");
            if (w.CanCast != true) return Fail("cannot_cast", w.CanCast is null ? "movement unknown: main power is off" : "no working cast module (needs a Torchlighter and a Cast Torch)");
            if (w.Heat is { } heat && heat.InternalK > HopMaxInternalK) return Fail("too_hot", "the hull is too hot to cast");
            if (w.Ship.Position is not { } here) return Fail("no_position", "ship position unknown");

            if (cast == 1 && await KeepClearAsync(here, intent, ct).ConfigureAwait(false) is { } tooNear) return tooNear;

            var remaining = aim is { } a ? ResourceLocator.Distance(here, a) : double.MaxValue;
            if (aim is not null && remaining <= HopToleranceM) return Ok("arrived", "already there");

            // 1. quote
            var quoteArgs = siteId is { } sid ? new JsonObject { ["target_id"] = GhostJson.WriteId(sid) }
                : new JsonObject { ["target_id"] = 0, ["distance"] = remaining, ["x"] = aim!.Value.X, ["y"] = aim.Value.Y, ["z"] = aim.Value.Z };
            var quoteRaw = await ReadAsync("get_cast_quote", quoteArgs, ct).ConfigureAwait(false);
            if (quoteRaw is null) return Fail("no_quote", "get_cast_quote gave no answer");
            var reaches = Num(Get(quoteRaw, "reaches"), "fathom");
            var isHop = siteId is null;
            var (go, reasons) = TravelDecision.Evaluate(ToQuote(quoteRaw.Value), w.Vitals, _config, true, true, true);
            if (!go && !reasons.All(r => r.StartsWith("arrival chance", StringComparison.Ordinal)))     // the arrival is judged on the plot, where it is real
            {
                var settle = Num(quoteRaw, "settle_left_s") ?? 0;
                if (settle > 0 && settle <= SettleLimit.TotalSeconds) { await Wait(TimeSpan.FromSeconds(settle + 1), ct).ConfigureAwait(false); cast--; continue; }
                return Fail("cast_refused", string.Join("; ", reasons));
            }
            var legM = remaining;
            // past the fathom limit the landing only spreads wider; two Cast Torches land within 10 m at any distance (live 2026-12-19): then one cast does it
            var spread = Num(quoteRaw, "landing_spread");
            if (isHop && reaches is { } fathom && remaining > fathom && spread is null or > HopToleranceM) { legM = Math.Min(remaining, (reaches ?? remaining) * 0.9); }

            // 2. plot, judge the chance on the plot's own quote, flying clear of a rock when it is 0.0
            var plot = await PlotAsync(siteId, aim, legM, here, intent, ct).ConfigureAwait(false);
            if (plot is not null) return plot;

            // 3. commit and land
            var committed = await CommitAsync(intent, ct).ConfigureAwait(false);
            if (committed is not null) return committed;
            var arrival = await WaitLandedAsync(ct).ConfigureAwait(false);
            if (arrival is null) return Fail("cast_unknown", "the cast did not end in 120 s; read get_cast_status before anything else");
            var outcome = Str(arrival, "outcome") ?? "";
            _log.Write("note", new JsonObject { ["text"] = "cast ended", ["outcome"] = outcome, ["off_m"] = Num(arrival, "off_m"), ["cast"] = cast });
            // "off_target" was 18 m off (live 2026-12-19): the distance measured below decides
            if (!string.Equals(outcome, "arrived", StringComparison.OrdinalIgnoreCase) && outcome != "off_target") return Fail("cast_" + (outcome.Length == 0 ? "failed" : outcome), Str(arrival, "text") ?? "the cast did not arrive");

            if (isHop) HopsLanded++; else SiteCastsLanded++;
            // 4. after landing: where are we really? off_m is not the miss
            await WaitSettledAsync(quoteArgs, ct).ConfigureAwait(false);
            var miss = await MissAsync(siteId, aim, ct).ConfigureAwait(false);
            var tolerance = isHop ? HopToleranceM : SiteToleranceM;
            _ = await ShipsAsync(ct).ConfigureAwait(false);
            _ = await ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
            if (miss is null) return Ok("arrived", "landed; the miss distance could not be read");
            if (miss <= tolerance) { if (aim is { } p) Visited(p); return Ok("arrived", $"landed {miss:0} m from the aim"); }
            // close enough to go on by Leap: cheaper than another cast, and it works next to rocks (live 2026-12-19). The trip looks again and chooses
            if (isHop && w.CanLeap == true && miss < _config.Travel.HopAboveM) return Ok("landed_near", $"landed {miss:0} m from the aim; the rest by Leap");
            _log.Write("note", new JsonObject { ["text"] = "cast landed short", ["miss_m"] = miss, ["cast"] = cast });
        }
        return Fail("cast_missed", $"still not within {(siteId is null ? HopToleranceM : SiteToleranceM) / 1000:0} km after {MaxCasts} casts");
    }

    private static CastQuote ToQuote(JsonElement q) =>
        new(Bool(q, "castable") ?? false, Num(q, "arrival"), Num(q, "fuel_kg"), Num(q, "fuel_held_kg"), Num(q, "charge_s"), Num(q, "transit_s"), Bool(q, "over_capacity") ?? false, Str(q, "why_not"));

    /// <summary>cast_plot, then wait until aligned. Null = ready to commit, else the failure (cast_abort already sent).</summary>
    private async Task<TravelResult?> PlotAsync(long? siteId, Vec3? aim, double legM, Vec3 here, CommandIntent intent, CancellationToken ct)
    {
        // out of a hot place without shade a broken cast costs 60 kg of fuel; staying costs the ship
        var floor = intent.Kind == IntentKind.Safety ? Math.Min(_config.Travel.MinArrivalChance, RescueArrivalChance) : _config.Travel.MinArrivalChance;
        for (var tryNo = 1; tryNo <= MaxPlotTries; tryNo++)
        {
            var args = siteId is { } sid ? new JsonObject { ["target_id"] = GhostJson.WriteId(sid) }
                : new JsonObject { ["target_id"] = 0, ["distance"] = Math.Max(1, legM - HopShortM), ["x"] = aim!.Value.X, ["y"] = aim.Value.Y, ["z"] = aim.Value.Z };
            if (siteId is null && aim is { } a && legM < ResourceLocator.Distance(here, a))
            {
                var u = Unit(Sub(a, here));      // a partial hop: aim along the line
                args["x"] = here.X + u.X * legM; args["y"] = here.Y + u.Y * legM; args["z"] = here.Z + u.Z * legM;
            }
            var r = await _client.ActAsync("cast_plot", args, intent, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok) return Fail("plot_" + Code(r), r.Error?.Message ?? "cast_plot refused");

            var chance = Num(Get(Get(r.Result, "plot"), "quote"), "arrival");
            if (chance is null && await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false) is { } st) chance = Num(Get(Get(st, "plot"), "quote"), "arrival");
            // live 2026-12-19: 0.78 while the ship still turned, though the quote said 1.0. A middling chance is judged again when aligned; near a rock it is 0
            if (chance is { } early && early >= WorthAligningFor && early < floor)
            {
                var since = _time.GetTimestamp();
                while (_time.GetElapsedTime(since) < AlignLimit)
                {
                    await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    if (await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false) is not { } turning) continue;
                    chance = Num(Get(Get(turning, "plot"), "quote"), "arrival") ?? chance;
                    if (Bool(Get(turning, "plot"), "aligned") == true) break;
                }
                _log.Write("note", new JsonObject { ["text"] = "arrival chance judged again when aligned", ["before"] = early, ["now"] = chance });
            }
            if (chance is not { } c || c < floor)
            {
                // never commit below the floor: abort, fly clear of whatever is near and try again
                await _client.ActAsync("cast_abort", null, intent, ct).ConfigureAwait(false);
                // a rock in the way gives 0; a middling chance belongs to the target, and flying clear only costs time and heat
                if (chance is >= WorthAligningFor || tryNo == MaxPlotTries || !await ClearAwayAsync(ClearOfRockM, intent, ct).ConfigureAwait(false))
                    return Fail("arrival_low", $"the plot's arrival chance is {(chance is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "unknown")}, below {floor:0.##}");
                if (await ShipAsync(ct).ConfigureAwait(false) is { } s) here = s.Position;
                continue;
            }

            var t0 = _time.GetTimestamp();
            while (_time.GetElapsedTime(t0) < AlignLimit)
            {
                await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                if (await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false) is { } status && Bool(Get(status, "plot"), "aligned") == true) return null;
            }
            await _client.ActAsync("cast_abort", null, intent, ct).ConfigureAwait(false);
            return Fail("align_timeout", "the cast did not line up in 120 s; plot cleared");
        }
        return Fail("arrival_low", "no plot reached the arrival floor");
    }

    /// <summary>cast_commit. "Recharging: 12 s" (a settling refusal) is waited out and retried; it is not a failure. Never repeated once it was accepted.</summary>
    private async Task<TravelResult?> CommitAsync(CommandIntent caller, CancellationToken ct)
    {
        var commit = new CommandIntent(caller.Kind, "cast commit", caller.GoalId, caller.Priority);
        var t0 = _time.GetTimestamp();
        while (_time.GetElapsedTime(t0) < LandLimit)
        {
            var r = await _client.ActAsync("cast_commit", null, commit, ct).ConfigureAwait(false);
            var text = (r.Error?.Code + " " + r.Error?.Message + " " + Str(r.Result, "refused") + " " + Str(Get(r.Result, "refused"), "text")).ToLowerInvariant();
            var refused = r.Outcome == GhostOutcome.GameRefused || Bool(r.Result, "committed") == false;
            if (!refused && r.Outcome == GhostOutcome.Ok) return null;
            if (text.Contains("settl") || text.Contains("recharg"))
            {
                var m = Seconds.Match(text);
                var wait = m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + 1 : 6;
                await Wait(TimeSpan.FromSeconds(Math.Min(wait, 30)), ct).ConfigureAwait(false);
                continue;
            }
            if (r.Outcome == GhostOutcome.Unknown || r.Outcome == GhostOutcome.WaitTimeout)
                return Fail("cast_unknown", "cast_commit has an unknown outcome; it is never repeated, read get_cast_status");
            await _client.ActAsync("cast_abort", null, commit, ct).ConfigureAwait(false);
            return Fail("commit_" + Code(r), r.Error?.Message ?? "cast_commit refused");
        }
        await _client.ActAsync("cast_abort", null, commit, ct).ConfigureAwait(false);
        return Fail("commit_settling", "the cast still recharged after 120 s");
    }

    /// <summary>
    /// The old arrival stays visible until the new cast ends, so a result counts only after the phase was seen charge, formation or transit,
    /// and then landing with 0 s left, or the phase gone. Null = unknown after 120 s (never recommit).
    /// </summary>
    private async Task<JsonElement?> WaitLandedAsync(CancellationToken ct)
    {
        var t0 = _time.GetTimestamp();
        var seenActive = false;
        while (_time.GetElapsedTime(t0) < LandLimit)
        {
            await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            if (await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false) is not { } st) continue;
            var phase = Get(st, "phase");
            var name = Str(phase, "name");
            if (name is "charge" or "formation" or "transit" || Bool(st, "charging") == true) { seenActive = true; continue; }
            if (!seenActive) continue;
            var landing = name == "landing" && (Num(phase, "left_s") ?? 0) <= 0.5;
            if ((landing || phase is null) && Get(st, "arrival") is { } arrival) return arrival;
        }
        return null;
    }

    private async Task WaitSettledAsync(JsonObject quoteArgs, CancellationToken ct)
    {
        var t0 = _time.GetTimestamp();
        while (_time.GetElapsedTime(t0) < TimeSpan.FromSeconds(25))
        {
            if (await ReadAsync("get_cast_quote", quoteArgs, ct).ConfigureAwait(false) is not { } q || (Num(q, "settle_left_s") ?? 0) <= 0) return;
            await Wait(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The real distance to the aim: for a point from get_ship_state, for a site from get_direction {ball_id} (null when unreadable).</summary>
    private async Task<double?> MissAsync(long? siteId, Vec3? aim, CancellationToken ct)
    {
        if (aim is { } a) return await ShipAsync(ct).ConfigureAwait(false) is { } s ? ResourceLocator.Distance(s.Position, a) : null;
        var d = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(siteId!.Value) }, ct).ConfigureAwait(false);
        return Num(d, "centre_distance") ?? Num(d, "distance");
    }

    // ------------------------------------------------------------------ unstick

    private async Task<bool> IsSuppressedAsync(CancellationToken ct) =>
        Bool(await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false), "suppressed") == true;

    /// <summary>cast_abort (clears the held plot and `suppressed`), then 2.5 s strafes in each direction until free, then fly off.</summary>
    private async Task<bool> UnstickAsync(CommandIntent intent, CancellationToken ct)
    {
        _log.Write("note", new JsonObject { ["text"] = "unstick: flight input suppressed" });
        await _client.ActAsync("cast_abort", null, intent, ct).ConfigureAwait(false);
        if (!await IsSuppressedAsync(ct).ConfigureAwait(false)) return true;
        foreach (var (h, v) in new[] { (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0) })
        {
            _stickMoved = true;
            await _client.ActAsync("set_flight_input", StickArgs(h, v), intent, ct).ConfigureAwait(false);
            await Wait(TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
            await _client.ActAsync("set_flight_input", StickArgs(0, 0), intent, ct).ConfigureAwait(false);
            _stickMoved = false;
            if (!await IsSuppressedAsync(ct).ConfigureAwait(false))
            {
                await ClearAwayAsync(ClearOfRockM * 2.5, intent, ct).ConfigureAwait(false);     // fly off, about 5 km
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ slingshot

    /// <summary>
    /// Start area, one way. Find the Creation Spawner (type 98610) in list_markers, go to it, initiate_static_cast, fly into the field centre,
    /// wait until static.ready, commit, land as a hop does. Live: 412,757 km in 20 s. The static cast is not repeated when its outcome is unknown.
    /// </summary>
    private async Task<TravelResult> SlingshotCoreAsync(CommandIntent intent, CancellationToken ct)
    {
        var markers = await ReadAsync("list_markers", null, ct).ConfigureAwait(false);
        long? ball = null;
        if (Get(markers, "markers") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var m in arr.EnumerateArray())
                if (Num(m, "type_id") == 98610 && Get(m, "ball_id") is { } id) { ball = GhostJson.ReadId(id); break; }
        if (ball is not { } spawner) return Fail("no_slingshot", "no Creation Spawner in list_markers");

        var dir = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(spawner) }, ct).ConfigureAwait(false);
        if (await ShipAsync(ct).ConfigureAwait(false) is not { } s || Vec(dir, "direction") is not { } u || Num(dir, "centre_distance") is not { } cd) return Fail("no_slingshot", "the Creation Spawner could not be located");
        var go = await GoCoreAsync(Add(s.Position, u, cd), 400, intent, ct).ConfigureAwait(false);
        if (!go.Arrived) return go;

        var init = await _client.ActAsync("initiate_static_cast", new JsonObject { ["ball_id"] = GhostJson.WriteId(spawner) }, intent, ct).ConfigureAwait(false);
        if (init.Outcome != GhostOutcome.Ok) return Fail("static_" + Code(init), r(init));
        var status = await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false);
        if (Vec(Get(Get(status, "static"), "field"), "centre") is not { } centre) return Fail("static_no_field", "get_cast_status.static.field.centre is missing");
        var fly = await FlyAsync(centre, 15, intent, ct).ConfigureAwait(false);
        if (!fly.Arrived) return fly;

        var t0 = _time.GetTimestamp();
        var ready = false;
        while (_time.GetElapsedTime(t0) < AlignLimit && !ready)
        {
            await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            ready = Bool(Get(await ReadAsync("get_cast_status", null, ct).ConfigureAwait(false), "static"), "ready") == true;
        }
        if (!ready) { await _client.ActAsync("cast_abort", null, intent, ct).ConfigureAwait(false); return Fail("static_not_ready", "the field did not become ready in 120 s"); }

        var committed = await CommitAsync(intent, ct).ConfigureAwait(false);
        if (committed is not null) return committed;
        var arrival = await WaitLandedAsync(ct).ConfigureAwait(false);
        if (arrival is null) return Fail("cast_unknown", "the slingshot did not end in 120 s; read get_cast_status");
        return string.Equals(Str(arrival, "outcome"), "arrived", StringComparison.OrdinalIgnoreCase)
            ? Ok("arrived", Str(arrival, "text") ?? "slingshot done") : Fail("cast_" + (Str(arrival, "outcome") ?? "failed"), Str(arrival, "text") ?? "the slingshot did not arrive");

        static string r(GhostReply x) => x.Error?.Message ?? "initiate_static_cast refused";
    }
}
