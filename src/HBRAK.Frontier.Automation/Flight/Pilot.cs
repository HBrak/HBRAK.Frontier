using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using static HBRAK.Frontier.Automation.Flight.PilotJson;

namespace HBRAK.Frontier.Automation.Flight;

/// <summary>
/// The only code that moves the ship (spec 10 B). One movement at a time. Every loop waits with a token that <see cref="InterruptAsync"/> cancels,
/// so a movement stops within one tick, and every exit path leaves the Leap off, the flight stick released and the throttle at zero (`stop`).
/// All commands go out with intent Travel and the caller's goal id; only Safety callers (escape, cool down, park) send Safety.
/// </summary>
public sealed partial class Pilot : IPilot
{
    public const double LeapMetresPerSecond = 2300;
    public const double LeapHeatKPerMetre = 3.5 / LeapMetresPerSecond;     // 3.5 K per second of leaping
    public const double LeapHeatLimitK = 490;
    private const double EscapeMinS = 20, EscapeMaxS = 60, EscapeDistanceM = 70_000;
    public const double LeapReleaseM = 14_000;
    public const double SlowSpeed = 100;
    public const double AlignDot = 0.9998;
    public const double ShadeGapM = 350;
    public const double ShadeCoolBelowK = 300;
    public const double NoShadeNeededBelowK = 400;
    /// <summary>For work, not for cooling: hotter outside than this only in the shade. It was 468 for the heavy ship, whose hull settled 13 K above the outside (2026-12-19);
    /// without the factory Section the hull ran on to 72 K above it and the pilot was hurt (live 2026-12-20).</summary>
    public const double SunWorkBelowK = 440;
    /// <summary>In full sunlight at such a place (450 K or more outside) a beam starts only under this hull temperature, else from the shade: 10 s of two lasers add 9 K up to 35 s later, and the game client can hang that long (live 2026-12-19).</summary>
    public const double SunWorkHullK = 440;
    public const double HotOutsideK = 450;
    public const double MinShadeRockRadiusM = 75;
    public const double LookFromM = 30_000;
    public const double PilotClearanceM = 50_000;
    private static readonly TimeSpan CarefulStop = TimeSpan.FromSeconds(60);
    public const double FlyArriveToleranceM = 100;
    public const double HullClearM = 300;
    public const double ClearForLeapM = 500;
    private static readonly TimeSpan FlyPoll = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan LeapPoll = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan MaxFly = TimeSpan.FromMinutes(14);

    private readonly IGhostClient _client;
    private readonly ISnapshotBuilder _snapshots;
    private int _releases;
    private volatile Task _pendingRelease = Task.CompletedTask;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly IRunLog _log;
    private readonly IPlacesStore? _places;
    private readonly ISurroundingsScanner? _scanner;
    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;
    private readonly IStepReporter? _steps;   // spec 25: the way to go, at most once a second

    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly object _lock = new();
    private CancellationTokenSource? _moveCts;
    private string _interruptReason = "";
    private long _leapId;
    private volatile bool _leapOn;
    private volatile bool _stickMoved;
    private readonly List<(Vec3 At, DateTimeOffset When)> _visited = new();   // reached and safe; counts as known for one hour (23 B)

    public Pilot(IGhostClient client, ISnapshotBuilder snapshots, AutomationConfig config, TimeProvider time, IRunLog log, IPlacesStore? places = null, ISurroundingsScanner? scanner = null,
        ITribeRoster? tribe = null, INpcTypes? npcTypes = null, IStepReporter? steps = null)
    {
        _steps = steps;
        _client = client;
        _snapshots = snapshots;
        _config = config;
        _time = time;
        _log = log;
        _places = places;
        _scanner = scanner;
        _tribe = tribe;
        _npcTypes = npcTypes;
    }

    public string Name => "pilot";
    public IntentKind Kind => IntentKind.Travel;

    // ------------------------------------------------------------------ public

    public Task<TravelResult> GoAsync(Vec3 point, double gapM, CommandIntent intent, CancellationToken ct) =>
        RunAsync(intent, false, ct, t => GoCoreAsync(point, gapM, Tv(intent), t));

    public Task<TravelResult> GoToShadeAsync(long? ballId, CommandIntent intent, CancellationToken ct) =>
        RunAsync(intent, false, ct, t => ShadeCoreAsync(ballId, Tv(intent), t));

    public Task<TravelResult> ParkAsync(CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Safety, "park", null, CallPriority.Safety);
        return RunAsync(intent, false, ct, async t =>
        {
            var r = await ShadeCoreAsync(null, intent, t).ConfigureAwait(false);
            if (!r.Arrived) return r;
            await SendStopAsync(intent, t).ConfigureAwait(false);
            var w = await WorldAsync(t).ConfigureAwait(false);
            if (w?.Modules.FirstOrDefault(m => string.Equals(m.Name, "Displacement Shield", StringComparison.OrdinalIgnoreCase)) is { Online: false } shield)
            {
                var on = await _client.ActAsync("set_module_online", new JsonObject { ["module_id"] = GhostJson.WriteId(shield.ModuleId), ["online"] = true }, intent, t).ConfigureAwait(false);
                if (on.Outcome != GhostOutcome.Ok) return new TravelResult(true, "parked_without_shield", $"set_module_online: {Code(on)}");
            }
            return new TravelResult(true, "parked", "in the shade");
        });
    }

    public Task<TravelResult> EscapeAsync(CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Safety, "escape", null, CallPriority.Safety);
        return RunAsync(intent, true, ct, t => EscapeCoreAsync(intent, t));
    }

    public async Task<bool> LineUpAwayAsync(Vec3 danger, CancellationToken ct)
    {
        if (_busy.CurrentCount == 0) return false;
        if (await ShipAsync(ct).ConfigureAwait(false) is not { } me || ResourceLocator.Distance(me.Position, danger) < 1) return false;
        var away = Unit(Sub(me.Position, danger));
        // a Leap that starts against a hull is blocked, so the way out must be free: look in all directions
        var looks = await ReadAsync("look_around", new JsonObject { ["directions"] = "all", ["reach"] = 6000, ["width"] = 60 }, ct).ConfigureAwait(false);
        var rays = new List<(Vec3 Dir, bool Free)>();
        if (Get(looks, "looks") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var l in arr.EnumerateArray())
                if (Vec(l, "direction") is { } d) rays.Add((Unit(d), Get(l, "ball_id") is null && Get(l, "distance") is null && Bool(l, "clear") != false));
        bool Free(Vec3 dir) => rays.Count == 0 || rays.MaxBy(r => Dot(r.Dir, dir)).Free;
        var f = await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
        if (Bool(f, "suppressed") == true)      // someone is near: free the stick now, not when the Leap is needed
            await _client.ActAsync("cast_abort", null, new CommandIntent(IntentKind.Safety, "free the stick", null, CallPriority.Safety), ct).ConfigureAwait(false);
        if (Vec(f, "forward") is { } nose && Dot(Unit(nose), away) >= ReadyDot && Free(Unit(nose))) return true;
        var dirOut = away;
        if (!Free(away) && rays.Any(r => r.Free)) dirOut = rays.Where(r => r.Free).MaxBy(r => Dot(r.Dir, away)).Dir;
        var target = Add(me.Position, dirOut, 100_000);
        if (_busy.CurrentCount == 0) return false;
        var intent = new CommandIntent(IntentKind.Safety, "line up away from a player", null, CallPriority.Safety);
        // the escape pre-empts this like any other movement, and the clean-up stops the ship
        return (await RunAsync(intent, false, ct, async t => await AlignAsync(target, intent, t).ConfigureAwait(false) ? Ok("lined_up", "pointing away") : Fail("not_aligned", "the nose did not line up")).ConfigureAwait(false)).Arrived;
    }
    /// <summary>Within about 70 degrees of straight away, and nothing in front: ready to leave.</summary>
    private const double ReadyDot = 0.34;

    public Task<TravelResult> SlingshotAsync(CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Travel, "slingshot");
        return RunAsync(intent, false, ct, t => SlingshotCoreAsync(intent, t));
    }

    public Task<TravelResult> CastToSiteAsync(long siteId, CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Travel, $"cast to site {siteId}");
        return RunAsync(intent, false, ct, t => CastToSiteCoreAsync(siteId, intent, t));
    }

    /// <summary>At once, from any thread. The call is sent with Safety priority; `not_active` counts as released.</summary>
    /// <remarks>A movement that was leaping ends with "released"; it does not press the Leap again.</remarks>
    public void ReleaseLeap()
    {
        Interlocked.Increment(ref _releases);
        if (!_leapOn || _leapId == 0) return;
        _leapOn = false;
        _pendingRelease = Task.Run(() => DeactivateLeapAsync(CancellationToken.None));
    }

    /// <summary>A release still on its way would switch off the Leap pressed after it, so wait for it first.</summary>
    private async Task SettleReleaseAsync()
    {
        try { await _pendingRelease.ConfigureAwait(false); }
        catch (Exception ex) { _log.Write("note", new JsonObject { ["text"] = "releasing the Leap failed", ["error"] = ex.Message }); }
    }

    public async Task InterruptAsync(string reason)
    {
        CancellationTokenSource? cts;
        lock (_lock) { _interruptReason = reason; cts = _moveCts; }
        ReleaseLeap();
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        // the movement ends with its own clean-up; wait for it, well inside the 15 s the supervisor allows
        var since = _time.GetTimestamp();
        while (_time.GetElapsedTime(since) < TimeSpan.FromSeconds(10))
        {
            lock (_lock) if (_moveCts is null) return;
            await Task.Delay(TimeSpan.FromMilliseconds(50), _time).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ run wrapper

    private async Task<TravelResult> RunAsync(CommandIntent intent, bool preempt, CancellationToken ct, Func<CancellationToken, Task<TravelResult>> body)
    {
        if (preempt)
        {
            CancellationTokenSource? cur;
            lock (_lock) { _interruptReason = "preempted by " + intent.Reason; cur = _moveCts; }
            // the cancelled movement releases the Leap in its own clean-up, before _busy is free: no release can arrive after the new press
            try { cur?.Cancel(); } catch (ObjectDisposedException) { }
        }
        await _busy.WaitAsync(ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock) { _moveCts = cts; if (!preempt) _interruptReason = ""; }
        try
        {
            var result = await body(cts.Token).ConfigureAwait(false);
            _log.Write("travel", new JsonObject { ["intent"] = intent.Reason, ["arrived"] = result.Arrived, ["code"] = result.Code, ["message"] = result.Message });
            return result;
        }
        catch (OperationCanceledException)
        {
            string why;
            lock (_lock) why = _interruptReason;
            if (ct.IsCancellationRequested) return new TravelResult(false, "cancelled", "cancelled by the caller");
            return new TravelResult(false, "interrupted", why.Length == 0 ? "interrupted" : why);
        }
        finally
        {
            await CleanupAsync().ConfigureAwait(false);
            lock (_lock) _moveCts = null;
            _busy.Release();
        }
    }

    /// <summary>Every exit path: Leap off, stick released, throttle zero.</summary>
    private async Task CleanupAsync()
    {
        try
        {
            if (_leapOn || _leapId != 0) await DeactivateLeapAsync(CancellationToken.None).ConfigureAwait(false);
            var safety = new CommandIntent(IntentKind.Safety, "pilot clean-up", null, CallPriority.Safety);
            if (_stickMoved) await _client.ActAsync("set_flight_input", StickArgs(0, 0), safety, CancellationToken.None).ConfigureAwait(false);
            _stickMoved = false;
            await SendStopAsync(safety, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Write("note", new JsonObject { ["text"] = "pilot clean-up failed", ["error"] = ex.Message });
        }
    }

    private static JsonObject StickArgs(double horizontal, double vertical) => new() { ["horizontal_strafe"] = horizontal, ["vertical_strafe"] = vertical };

    private async Task DeactivateLeapAsync(CancellationToken ct)
    {
        _leapOn = false;
        if (_leapId == 0) return;
        var intent = new CommandIntent(IntentKind.Safety, "release the Leap", null, CallPriority.Safety);
        // deactivate_module on the Leap is always attempted by the client, whatever the safety gate says
        var r = await _client.ActAsync("deactivate_module", new JsonObject { ["module_id"] = GhostJson.WriteId(_leapId) }, intent, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok && !Code(r).Contains("not_active", StringComparison.OrdinalIgnoreCase))
            _log.Write("note", new JsonObject { ["text"] = "deactivate_module failed", ["code"] = Code(r) });
    }

    private Task SendStopAsync(CommandIntent intent, CancellationToken ct) => _client.ActAsync("stop", null, intent, ct);

    // ------------------------------------------------------------------ helpers

    /// <summary>Travel, with the caller's goal id; Safety stays Safety.</summary>
    private static CommandIntent Tv(CommandIntent i) =>
        i.Kind == IntentKind.Safety ? i : new CommandIntent(IntentKind.Travel, i.Reason, i.GoalId, i.Priority);

    private Task Wait(TimeSpan span, CancellationToken ct) => Task.Delay(span, _time, ct);

    private async Task<JsonElement?> ReadAsync(string command, JsonObject? args, CancellationToken ct)
    {
        var r = await _client.ReadAsync(command, args, ct, CallPriority.Safety).ConfigureAwait(false);
        return r is { Outcome: GhostOutcome.Ok, Result: { } result } ? result : null;
    }

    private async Task<WorldSnapshot?> WorldAsync(CancellationToken ct)
    {
        var r = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
        if (r.Snapshot is { } w && w.Modules.FirstOrDefault(m => string.Equals(m.Name, "Leap", StringComparison.OrdinalIgnoreCase)) is { } leap) _leapId = leap.ModuleId;
        return r.Snapshot;
    }

    private async Task<(Vec3 Position, double Speed)?> ShipAsync(CancellationToken ct)
    {
        var s = await ReadAsync("get_ship_state", null, ct).ConfigureAwait(false);
        return Vec(s, "position") is { } p ? (p, Num(s, "speed") ?? 0) : null;
    }

    private async Task<(double Internal, double External)?> HeatAsync(CancellationToken ct)
    {
        var t = await ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
        return Num(t, "internal") is { } i && Num(t, "external") is { } e ? (i, e) : null;
    }

    private IReadOnlyList<ThreatSpot> LiveThreats(WorldSnapshot w) =>
        w.Threats.Where(t => t.SolarSystemId == w.Ship.SolarSystemId && ThreatBlocking.IsLive(t, _time.GetUtcNow())).ToList();

    private void Visited(Vec3 point) => _visited.Add((point, _time.GetUtcNow()));

    private bool IsKnown(Vec3 point) =>
        _visited.Any(v => _time.GetUtcNow() - v.When <= TimeSpan.FromHours(1) && ResourceLocator.Distance(v.At, point) <= 50_000);   // a place only seen or remembered is not known to be safe now

    private static TravelResult Fail(string code, string message) => new(false, code, message);
    private static TravelResult Ok(string code, string message) => new(true, code, message);

    // ------------------------------------------------------------------ go

    /// <summary>The reason of a trip that is meant to take the base along.</summary>
    public const string TakeAlong = "bring the base back";
    private const double ClearOfOwnM = 2_000;

    /// <summary>A cast takes along what stands right beside the ship (live 2026-12-19: it carried the base off its hidden place). Own things are left well alone first; only an escape does not wait. Null = clear.</summary>
    private async Task<TravelResult?> KeepClearAsync(Vec3 here, CommandIntent intent, CancellationToken ct)
    {
        if (intent.Kind == IntentKind.Safety || intent.Reason == TakeAlong) return null;
        async Task<bool> BesideAsync()
        {
            var near = await ReadAsync("list_nearby", new JsonObject { ["distance"] = ClearOfOwnM, ["mine"] = true }, ct).ConfigureAwait(false);
            return JobJson.Arr(near, "objects").Any(o => JobJson.Str(o, "category_name") == "Ship" && JobJson.Str(o, "owner_name") is not null && JobJson.Num(o, "distance") is { } d && d < ClearOfOwnM);
        }
        if (!await BesideAsync().ConfigureAwait(false)) return null;
        await FlyAsync(new Vec3(here.X, here.Y, here.Z + ClearOfOwnM + 1_000), 200, intent, ct).ConfigureAwait(false);
        return await BesideAsync().ConfigureAwait(false) ? Fail("base_beside", "the base is right beside the ship: a cast would take it along") : null;
    }

    private async Task<TravelResult> GoCoreAsync(Vec3 point, double gap, CommandIntent intent, CancellationToken ct)
    {
        Vec3? via = null;
        var scanned = false;
        for (var step = 0; step < 14; step++)
        {
            ct.ThrowIfCancellationRequested();
            var w = await WorldAsync(ct).ConfigureAwait(false);
            if (w is null) return Fail("no_snapshot", "the world could not be read");
            if (w.Ship.Berthed || w.Vitals.Docked) return Fail("docked", "undock first");
            if (!w.Ship.InSpace || w.Ship.Position is not { } here) return Fail("not_in_space", "the ship is not in space");

            var threats = LiveThreats(w);
            var clearance = _config.Safety.ThreatClearanceM;
            if (ThreatBlocking.Nearest(threats.Where(t => !IsUnknownGroup(t)).ToList(), w.Ship.SolarSystemId, point, _time.GetUtcNow(), clearance) is { } blocker)
                return Fail("destination_blocked", $"a threat spot lies within {ThreatBlocking.RadiusOf(blocker, clearance) / 1000:0} km of the destination");

            var avoid = _config.Mining.Avoid;
            if (avoid.Any(a => a.Position is { } c && (a.SolarSystemId is not { } sys || sys == w.Ship.SolarSystemId) && ResourceLocator.Distance(c, point) <= a.RadiusM))
                return Fail("avoided", "the destination lies in a mining.avoid area");

            var target = via ?? point;
            var targetGap = via is null ? gap : 2_000;
            var d = ResourceLocator.Distance(here, target);
            if (via is null && d <= targetGap + FlyArriveToleranceM) { Visited(point); return Ok("arrived", "there"); }
            if (via is not null && d <= targetGap + 5_000) { via = null; continue; }

            bool Clear(Vec3 from, Vec3 to) => Route.IsClear(from, to, threats, clearance, avoid, w.Ship.SolarSystemId);
            // a destination never visited: stop 30 km short, look, then go in. When something lies on the way, the detour below comes first
            var stop = Add(point, Unit(Sub(here, point)), LookFromM + gap);
            if (via is null && !scanned && d > LookFromM + gap + 5_000 && !IsKnown(point) && Clear(here, stop))
            {
                var leg = await LegAsync(stop, 1_000, w, intent, ct).ConfigureAwait(false);
                if (!leg.Arrived && leg.Code != "look_again") return leg;
                var now = (await ShipAsync(ct).ConfigureAwait(false))?.Position ?? here;
                if (ResourceLocator.Distance(now, stop) > 60_000) continue;     // a leg ended early: go on from where we are
                var seen = await LookAsync(w, point, ct).ConfigureAwait(false);
                scanned = true;
                if (seen is not null) return seen;
                continue;
            }

            if (!Clear(here, target))
            {
                if (Route.Detour(here, target, threats, clearance, avoid, w.Ship.SolarSystemId) is { } detour) { via = detour; target = detour; targetGap = 2_000; }
                else if (_config.Travel.AllowHop && w.CanCast == true)
                {
                    var hop = await HopCoreAsync(point, intent, ct).ConfigureAwait(false);
                    if (!hop.Arrived) return hop;
                    continue;
                }
                else return Fail("route_blocked", "the straight line passes a threat and no detour or hop exists");
            }

            var r = await LegAsync(target, targetGap, w, intent, ct).ConfigureAwait(false);
            if (r.Code == "look_again") continue;
            if (r.Arrived && via is not null) { via = null; continue; }
            if (r.Arrived) Visited(point);
            return r;
        }
        return Fail("too_many_legs", "the destination was not reached in 14 legs");
    }

    private const double ShortCastM = 800_000;
    private double _castTooShortM;

    /// <summary>One leg by the way Route.Choose gives. "look_again" means a Leap or hop leg ended and the loop should look again.</summary>
    private async Task<TravelResult> LegAsync(Vec3 target, double gap, WorldSnapshot w, CommandIntent intent, CancellationToken ct)
    {
        // a cast can leave the stick locked: the ship neither turns nor leaps until it is freed (live 2026-12-19, for minutes)
        if (await IsSuppressedAsync(ct).ConfigureAwait(false))
            return await UnstickAsync(intent, ct).ConfigureAwait(false) ? new TravelResult(false, "look_again", "the stick was locked and is free again") : Fail("wedged", "the flight input is suppressed and the unstick routine did not free the ship");
        var here = w.Ship.Position!.Value;
        var d = ResourceLocator.Distance(here, target);
        var mode = Route.Choose(Math.Max(0, d - gap), w, _config, out var why);
        if (mode == TravelMode.Hop && d <= _castTooShortM && w.CanLeap == true) { mode = TravelMode.Leap; why = "too near for a cast, Leap in legs"; }
        _log.Write("note", new JsonObject { ["text"] = "pilot leg", ["mode"] = mode.ToString(), ["distance"] = d, ["why"] = why });
        switch (mode)
        {
            case TravelMode.Fly: return await FlyAsync(target, gap, intent, ct).ConfigureAwait(false);
            case TravelMode.Leap:
                var leap = await LeapLegAsync(target, w, intent, ct).ConfigureAwait(false);
                return leap.Arrived ? new TravelResult(false, "look_again", leap.Message) : leap;
            case TravelMode.Hop:
                var hop = await HopCoreAsync(target, intent, ct).ConfigureAwait(false);
                if (hop.Code == "arrival_low" && d <= ShortCastM && w.CanLeap == true)
                {
                    // a short cast often gets no chance to arrive (live 2026-12-19: 0 at 177 and 535 km; also near a rock): leap there in legs
                    _castTooShortM = Math.Max(_castTooShortM, d);
                    goto case TravelMode.Leap;
                }
                return hop.Arrived ? new TravelResult(false, "look_again", hop.Message) : hop;
            default: return Fail("no_way", why);
        }
    }

    /// <summary>Fly: fly_to, then poll get_flight_input every 2.5 s until guided.flight is null. Success only if guided.last_end starts with "arrived".</summary>
    private async Task<TravelResult> FlyAsync(Vec3 target, double gap, CommandIntent intent, CancellationToken ct)
    {
        var r = await FlyOnceAsync(target, gap, intent, ct).ConfigureAwait(false);
        if (r.Arrived || !await HemmedInAsync(ct).ConfigureAwait(false)) return r;
        // straight lines, without the autopilot looking for a way round: up worked at once where 24 detours had not (live 2026-12-20)
        for (int i = 0; i < 4; i++)
        {
            var f = await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
            if (f is null || Vec(f, i < 2 ? "up" : "forward") is not { } dir || await ShipAsync(ct).ConfigureAwait(false) is not { } ship) return r;
            double m = i % 2 == 0 ? StepAwayM : -StepAwayM;
            if ((await FlyOnceAsync(Add(ship.Position, dir, m), 100, intent, ct, false).ConfigureAwait(false)).Arrived) return await FlyOnceAsync(target, gap, intent, ct).ConfigureAwait(false);
        }
        return r;
    }

    /// <summary>The autopilot gave up at something the ship touches, as the base it just let go of.</summary>
    private async Task<bool> HemmedInAsync(CancellationToken ct)
    {
        var f = await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
        return f is not null && Get(f, "guided") is { } guided && Str(guided, "last_end")?.StartsWith("blocked", StringComparison.OrdinalIgnoreCase) == true
            && Get(guided, "blocked_by") is { ValueKind: JsonValueKind.Object } by && Str(by, "cause") == "no_way_round" && (Num(by, "distance") is not { } m || m < TouchingM);
    }

    private const double TouchingM = 100, StepAwayM = 800;

    private async Task<TravelResult> FlyOnceAsync(Vec3 target, double gap, CommandIntent intent, CancellationToken ct, bool goAround = true)
    {
        var start = await ShipAsync(ct).ConfigureAwait(false);
        var r = await _client.ActAsync("fly_to", Target(target, gap, goAround), intent, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok) return Fail("fly_" + Code(r), r.Error?.Message ?? "fly_to refused");
        var t0 = _time.GetTimestamp();
        var limit = TimeSpan.FromSeconds(Math.Min(MaxFly.TotalSeconds, (start is { } s ? ResourceLocator.Distance(s.Position, target) / 40 : 600) + 60));
        var lastReport = t0;
        if (_steps is not null && start is { } s0) _steps.Progress("fly", Math.Round(Math.Max(0, ResourceLocator.Distance(s0.Position, target) - gap) / 1000, 1), null, "km to go");
        while (_time.GetElapsedTime(t0) < limit)
        {
            await Wait(FlyPoll, ct).ConfigureAwait(false);
            if (_steps is not null && _time.GetElapsedTime(lastReport) >= TimeSpan.FromSeconds(1) && await ShipAsync(ct).ConfigureAwait(false) is { } here)
            {
                lastReport = _time.GetTimestamp();
                _steps.Progress("fly", Math.Round(Math.Max(0, ResourceLocator.Distance(here.Position, target) - gap) / 1000, 1), null, "km to go");
            }
            var f = await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
            if (f is null) continue;
            var guided = Get(f, "guided");
            if (guided is null || Get(guided, "flight") is null)
            {
                var end = guided is null ? null : Str(guided, "last_end");
                return end is not null && end.StartsWith("arrived", StringComparison.OrdinalIgnoreCase)
                    ? Ok("arrived", end) : Fail("fly_ended", end ?? "the flight ended without arriving");
            }
        }
        return Fail("fly_timeout", "the flight did not end in time");
    }

    // ------------------------------------------------------------------ leap

    private async Task<TravelResult> LeapLegAsync(Vec3 point, WorldSnapshot w, CommandIntent intent, CancellationToken ct)
    {
        if (_leapId == 0) return Fail("no_leap", "no Leap module is fitted");
        if (w.CanLeap != true) return Fail("cannot_leap", w.CanLeap is null ? "movement unknown: main power is off" : "needs a Leap and a Leap Booster, both online");
        if (w.Modules.Any(m => string.Equals(m.Name, "Anchor", StringComparison.OrdinalIgnoreCase) && m.Online)) return Fail("anchor_online", "switch the Anchor off first");

        var here = w.Ship.Position!.Value;
        var d = ResourceLocator.Distance(here, point);
        var heat = await HeatAsync(ct).ConfigureAwait(false);
        if (heat is { } h && h.Internal + LeapHeatKPerMetre * d > LeapHeatLimitK)
        {
            // a cast adds no heat: at a hot place it takes the ship there when the Leap would overheat it (live 2026-12-19)
            // a short hop lands within about 10 m (1,500 km away, quote of 2026-12-20), a long cast within 160 km: so it also goes right into the shade, as a way to cool down too
            if (h.External >= HotOutsideK && w.CanCast == true && _config.Travel.AllowHop
                && await HopCoreAsync(point, intent, ct).ConfigureAwait(false) is { Arrived: true } hop) return Ok("hopped", hop.Message);
            if (h.Internal > _config.Safety.HeatResumeK && !_shading)    // never a shade trip inside a shade trip: leap as far as the heat allows
            {
                var cool = await ShadeCoreAsync(null, intent, ct).ConfigureAwait(false);
                if (!cool.Arrived) return Fail("too_hot", "too hot to leap and no shade: " + cool.Message);
                if (!await CoolAsync(_config.Safety.HeatResumeK, ct).ConfigureAwait(false)) return Fail("too_hot", "the hull did not cool");
                return Ok("cooled", "cooled in the shade; look again");
            }
            // two legs: as far as the heat allows
            var reach = (LeapHeatLimitK - h.Internal) / LeapHeatKPerMetre * 0.9;
            if (reach < 20_000) return Fail("too_hot", "the leap would overheat the hull");
            point = Add(here, Unit(Sub(point, here)), reach);
        }

        // a leap that starts within 300 m of any hull is blocked: fly 500 m clear first
        if (await HullWithinAsync(HullClearM, ct).ConfigureAwait(false))
        {
            if (!await ClearAwayAsync(ClearForLeapM, intent, ct).ConfigureAwait(false) || await HullWithinAsync(HullClearM, ct).ConfigureAwait(false))
                return Fail("hull_near", "a hull is within 300 m and the ship could not fly clear of it");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!await AlignAsync(point, intent, ct).ConfigureAwait(false)) return Fail("not_aligned", "the nose did not line up in 30 s");
            var outcome = await LeapAsync(point, intent, ct).ConfigureAwait(false);
            if (outcome != "blocked") return outcome == "ok" ? Ok("leap_done", "leap leg done") : Fail(outcome, "the leap failed");
            if (!await ClearAwayAsync(1_500, intent, ct).ConfigureAwait(false)) break;
        }
        return Fail("leap_blocked", "the Leap did not move the ship");
    }

    /// <summary>Is any rock, wreck, ship or station closer than <paramref name="metres"/> (surface distance)?</summary>
    private async Task<bool> HullWithinAsync(double metres, CancellationToken ct)
    {
        if (await ReadAsync("list_nearby", new JsonObject { ["skip_category_ids"] = new JsonArray(2) }, ct).ConfigureAwait(false) is { } near
            && Get(near, "objects") is { ValueKind: JsonValueKind.Array } arr
            && arr.EnumerateArray().Any(o => Num(o, "distance") is { } d && d < metres)) return true;
        return await ShipsAsync(ct).ConfigureAwait(false) is { } ships && ships.Any(x => x.DistanceM < metres);
    }

    /// <summary>The one way the pilot reads list_ships: through <see cref="ShipReader"/>, which also feeds the NPC types. Null when it could not be read.</summary>
    private async Task<IReadOnlyList<SeenShip>?> ShipsAsync(CancellationToken ct)
    {
        if (_tribe is not null) await _tribe.RefreshAsync(ct).ConfigureAwait(false);
        return ShipReader.Read(await ReadAsync("list_ships", null, ct).ConfigureAwait(false), _tribe, _npcTypes);
    }

    private async Task<bool> CoolAsync(double belowK, CancellationToken ct)
    {
        var t0 = _time.GetTimestamp();
        while (_time.GetElapsedTime(t0) < TimeSpan.FromMinutes(6))
        {
            if (await HeatAsync(ct).ConfigureAwait(false) is { } h && h.Internal <= belowK) return true;
            await Wait(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>fly_to with distance 3000, then wait until the nose's dot product with the direction is at least 0.9998 (at most 30 s).</summary>
    private async Task<bool> AlignAsync(Vec3 point, CommandIntent caller, CancellationToken ct)
    {
        var intent = new CommandIntent(caller.Kind, "align for the leap", caller.GoalId, caller.Priority);
        var r = await _client.ActAsync("fly_to", Target(point, 3_000), intent, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok) return false;
        var t0 = _time.GetTimestamp();
        while (_time.GetElapsedTime(t0) < TimeSpan.FromSeconds(30))
        {
            await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            var f = await ReadAsync("get_flight_input", null, ct).ConfigureAwait(false);
            var ship = await ShipAsync(ct).ConfigureAwait(false);
            if (Vec(f, "forward") is not { } nose || ship is not { } s) continue;
            if (Dot(Unit(nose), Unit(Sub(point, s.Position))) >= AlignDot) return true;
        }
        return false;
    }

    /// <summary>
    /// Press the Leap and watch: "ok" when released at the release distance, when the distance grows by 3 km, at 490 K or at the time limit;
    /// "blocked" when the speed is still under 100 m/s at 4 s (after 3 s). Every exit releases the Leap and waits for the speed to drop.
    /// </summary>
    private async Task<string> LeapAsync(Vec3 point, CommandIntent intent, CancellationToken ct)
    {
        var releases = Volatile.Read(ref _releases);
        var press = await PressLeapAsync(intent, ct).ConfigureAwait(false);
        if (press.Outcome != GhostOutcome.Ok) return "leap_" + Code(press);
        var t0 = _time.GetTimestamp();
        var result = "ok";
        double? minD = null;
        var lastSeen = t0;
        try
        {
            while (true)
            {
                await Wait(LeapPoll, ct).ConfigureAwait(false);
                if (Volatile.Read(ref _releases) != releases) { result = "released"; break; }
                var elapsed = _time.GetElapsedTime(t0).TotalSeconds;
                if (elapsed > 110) break;                                        // the limit holds also when every read fails
                // one hanging read may last 15 s, which is 37 km: give it 3 s
                using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(3), _time);
                using var look = CancellationTokenSource.CreateLinkedTokenSource(ct, quick.Token);
                (Vec3 Position, double Speed)? seen = null;
                (double Internal, double External)? heat = null;
                try
                {
                    if (await ShipAsync(look.Token).ConfigureAwait(false) is { } got) { seen = (got.Position, got.Speed); heat = await HeatAsync(look.Token).ConfigureAwait(false) is { } hh ? (hh.Internal, hh.External) : null; }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                if (seen is not { } s)
                {
                    if (_time.GetElapsedTime(lastSeen).TotalSeconds >= 3) { result = "no_position"; break; }   // blind: release rather than leap on
                    continue;
                }
                lastSeen = _time.GetTimestamp();
                var d = ResourceLocator.Distance(s.Position, point);
                if (elapsed >= 4 && s.Speed < SlowSpeed) { result = "blocked"; break; }
                if (elapsed < 4 && elapsed >= 3 && s.Speed < SlowSpeed) continue;
                if (d <= LeapReleaseM || (minD is { } m && d > m + 3_000) || (heat is { } h && h.Internal >= LeapHeatLimitK) || elapsed > 110) break;
                minD = minD is { } mm ? Math.Min(mm, d) : d;
            }
        }
        finally
        {
            await DeactivateLeapAsync(CancellationToken.None).ConfigureAwait(false);
        }
        // it coasts 7-11 km: wait until the speed is below 100 m/s (25 s at most)
        var w0 = _time.GetTimestamp();
        while (_time.GetElapsedTime(w0) < TimeSpan.FromSeconds(25))
        {
            if (await ShipAsync(ct).ConfigureAwait(false) is { } s2 && s2.Speed < SlowSpeed) break;
            await Wait(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>Stop, look all round for a clear direction and fly <paramref name="metres"/> that way (a blocked leap, or a cast too close to a rock).</summary>
    private async Task<bool> ClearAwayAsync(double metres, CommandIntent intent, CancellationToken ct)
    {
        await SendStopAsync(intent, ct).ConfigureAwait(false);
        if (await ShipAsync(ct).ConfigureAwait(false) is not { } s) return false;
        var looks = await ReadAsync("look_around", new JsonObject { ["directions"] = "all", ["reach"] = 6000, ["width"] = 50 }, ct).ConfigureAwait(false);
        if (Get(looks, "looks") is not { ValueKind: JsonValueKind.Array } arr) return false;
        foreach (var l in arr.EnumerateArray())
        {
            if (Get(l, "ball_id") is not null || Get(l, "distance") is not null || Bool(l, "clear") == false || Vec(l, "direction") is not { } dir) continue;
            var f = await FlyAsync(Add(s.Position, dir, metres), 50, intent, ct).ConfigureAwait(false);
            return f.Arrived;
        }
        return false;
    }

    /// <summary>
    /// Presses the Leap first and reads afterwards: every second under fire costs hull. There is no heat limit here, unlike a
    /// travel leap: the hull is hot from the weapons already (633-1,078 K measured) and cools while leaping.
    /// Held for at least 20 s and until 70 km away, at most 60 s. "leap_blocked" = no speed after 4 s (pressed against a hull).
    /// </summary>
    private async Task<TravelResult> EscapeCoreAsync(CommandIntent intent, CancellationToken ct)
    {
        _visited.Clear();       // an attack: nothing visited is known to be safe any more, so the way back looks again
        var known = _leapId != 0;
        var releases = Volatile.Read(ref _releases);
        if (!known) await FindLeapAsync(ct).ConfigureAwait(false);
        if (_leapId == 0) return Fail("no_leap", "no Leap module known");
        // no alignment: leap in the direction the nose points now
        var press = await PressLeapAsync(intent, ct).ConfigureAwait(false);
        if (press.Outcome == GhostOutcome.GameRefused && known)
        {
            // the remembered Leap may belong to a ship we no longer fly
            var old = _leapId;
            await FindLeapAsync(ct).ConfigureAwait(false);
            if (_leapId != old && _leapId != 0) press = await PressLeapAsync(intent, ct).ConfigureAwait(false);
        }
        // an unknown outcome may well have started it: watch it, and let the speed decide
        if (press.Outcome is not (GhostOutcome.Ok or GhostOutcome.Unknown)) return Fail("escape_" + Code(press), "the Leap would not start");
        var t0 = _time.GetTimestamp();
        Vec3? start = null;
        var result = Ok("escaped", "left the area by Leap; shade next");
        try
        {
            while (true)
            {
                await Wait(LeapPoll, ct).ConfigureAwait(false);
                var elapsed = _time.GetElapsedTime(t0).TotalSeconds;
                if (Volatile.Read(ref _releases) != releases) { result = Fail("interrupted", "the Leap was released"); break; }
                if (elapsed >= EscapeMaxS) break;
                if (await ShipAsync(ct).ConfigureAwait(false) is not { } s) continue;
                start ??= s.Position;
                if (elapsed >= 4 && s.Speed < SlowSpeed) { result = Fail("leap_blocked", "the Leap is on but the ship does not move"); break; }
                if (elapsed >= EscapeMinS && ResourceLocator.Distance(s.Position, start.Value) >= EscapeDistanceM) break;
            }
        }
        finally { await DeactivateLeapAsync(CancellationToken.None).ConfigureAwait(false); }
        return result;
    }

    /// <summary>One read instead of a whole snapshot: this runs while the ship is being shot at.</summary>
    private async Task FindLeapAsync(CancellationToken ct)
    {
        if (Get(await ReadAsync("list_modules", null, ct).ConfigureAwait(false), "modules") is not { ValueKind: JsonValueKind.Array } rows) return;
        _leapId = 0;
        foreach (var m in rows.EnumerateArray())
            if (string.Equals(Str(m, "type_name"), "Leap", StringComparison.OrdinalIgnoreCase) && Get(m, "module_id") is { } id) { _leapId = GhostJson.ReadId(id); return; }
    }

    private async Task<GhostReply> PressLeapAsync(CommandIntent intent, CancellationToken ct)
    {
        await SettleReleaseAsync().ConfigureAwait(false);
        _leapOn = true;                                   // before the call: a release during it must not be lost
        return await _client.ActAsync("activate_module", new JsonObject { ["module_id"] = GhostJson.WriteId(_leapId) }, intent, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ shade

    private volatile bool _shading;

    private async Task<TravelResult> ShadeCoreAsync(long? ballId, CommandIntent intent, CancellationToken ct)
    {
        _shading = true;
        try { return await ShadeInnerAsync(ballId, intent, ct).ConfigureAwait(false); }
        finally { _shading = false; }
    }

    private async Task<TravelResult> ShadeInnerAsync(long? ballId, CommandIntent intent, CancellationToken ct)
    {
        // a cool site (under about 450 K) needs no shade at all
        if (await HeatAsync(ct).ConfigureAwait(false) is { } h0 && (h0.External < NoShadeNeededBelowK
            || (intent.Kind != IntentKind.Safety && h0.External < SunWorkBelowK)))
            return Ok("no_shade_needed", $"the outside is only {h0.External:0} K here");
        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (w?.Ship.Position is not { } me) return Fail("no_snapshot", "ship position unknown");

        var stars = await StarsAsync(me, ct).ConfigureAwait(false);
        if (stars.Count == 0) return Fail("no_star", "no star found in get_map_info");
        var rocks = await RocksAsync(ballId, me, w.Ship.RadiusM ?? 24, ct).ConfigureAwait(false);
        if (rocks.Count == 0) return Fail("no_shade", "no rock or wreck of at least 75 m radius in reach");

        var tries = 0;
        foreach (var rock in rocks.Take(3))
            foreach (var star in stars.Take(2))
            {
                if (tries++ >= 4) return Fail("no_shade", "the tried shade points were still hot");
                var go = await GoCoreAsync(Route.ShadePoint(rock.Centre, rock.Radius, star, ShadeGapM), 60, intent, ct).ConfigureAwait(false);
                if (!go.Arrived) { if (go.Code is "docked" or "not_in_space" or "no_snapshot") return go; break; }   // this rock cannot be reached: the next one
                await Wait(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                if (await HeatAsync(ct).ConfigureAwait(false) is { } h && h.External < ShadeCoolBelowK) return Ok("in_shade", $"{h.External:0} K outside");
            }
        return Fail("no_shade", "no shade found");
    }

    private async Task<List<Vec3>> StarsAsync(Vec3 me, CancellationToken ct)
    {
        var map = await ReadAsync("get_map_info", null, ct).ConfigureAwait(false);
        var found = new List<(double D, Vec3 At)>();
        if (Get(map, "celestials") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var c in arr.EnumerateArray())
            {
                if (Str(c, "kind") != "stellar_object" || Get(c, "item_id") is not { } id) continue;
                var dir = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = JsonNode.Parse(id.GetRawText()) }, ct).ConfigureAwait(false);
                if (Vec(dir, "direction") is { } u && Num(dir, "centre_distance") is { } cd) found.Add((cd, Add(me, u, cd)));
            }
        return found.OrderBy(f => f.D).Select(f => f.At).ToList();   // the nearest star counts; the next one is the fallback
    }

    private async Task<List<(Vec3 Centre, double Radius)>> RocksAsync(long? ballId, Vec3 me, double shipRadius, CancellationToken ct)
    {
        var ids = new List<long>();
        if (ballId is { } b) ids.Add(b);
        else if (await ReadAsync("list_nearby", new JsonObject { ["category_ids"] = new JsonArray(25) }, ct).ConfigureAwait(false) is { } near
                 && Get(near, "objects") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var o in arr.EnumerateArray().Where(o => Str(o, "group_name") is null or "Asteroid").OrderBy(o => Num(o, "distance") ?? double.MaxValue).Take(6))
                if (Get(o, "ball_id") is { } id) ids.Add(GhostJson.ReadId(id));
        if (ballId is null && await ShipsAsync(ct).ConfigureAwait(false) is { } seen)
            foreach (var x in seen.Where(x => x.Kind == ShipKind.Empty && x.BallId != 0 && x.TypeName.Contains("Wreck", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.DistanceM).Take(4))
                ids.Add(x.BallId);    // a wreck casts a shade as well as a rock does
        var result = new List<(Vec3, double)>();
        foreach (var id in ids)
        {
            var g = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(id) }, ct).ConfigureAwait(false);
            if (Vec(g, "direction") is not { } dir || Num(g, "centre_distance") is not { } cd || Num(g, "distance") is not { } sd) continue;
            var radius = cd - sd - shipRadius;
            if (radius >= MinShadeRockRadiusM || ballId is not null) result.Add((Add(me, dir, cd), radius));
        }
        return result.OrderBy(r => Distance3(r.Item1, me)).ToList();
    }

    private static double Distance3(Vec3 a, Vec3 b) => ResourceLocator.Distance(a, b);

    // ------------------------------------------------------------------ look at a new destination

    /// <summary>From 30 km short of a destination: NPC ships within 30 km of it are recorded and the way in is refused.</summary>
    private async Task<TravelResult?> LookAsync(WorldSnapshot w, Vec3 destination, CancellationToken ct)
    {
        if (_scanner is null) return null;
        var fresh = await WorldAsync(ct).ConfigureAwait(false) ?? w;
        var s = await _scanner.ScanAsync(fresh, ct).ConfigureAwait(false);
        foreach (var t in s.Threats) _places?.RecordThreatSpot(t);
        if (ThreatBlocking.Nearest(s.Threats.Where(t => !IsUnknownGroup(t)).ToList(), fresh.Ship.SolarSystemId, destination, _time.GetUtcNow(), _config.Safety.ThreatClearanceM) is { } b)
            return Fail("threat_at_destination", $"{b.Ships} NPC ship(s) too near the destination, recorded");
        // 23 B2: who is there. The ship stands 30 km short, so the distance from the ship is close enough
        if (await ShipsAsync(ct).ConfigureAwait(false) is not { } ships)
            return Fail("unsafe", "list_ships could not be read, so the place cannot be shown to be safe");
        var verdict = Judge(ships);
        if (verdict is { } v && v.Code != "unknown_group") return Fail(v.Code, v.Message);
        if (verdict is { Code: "unknown_group" })
        {
            var careful = await CarefulApproachAsync(fresh, destination, ct).ConfigureAwait(false);
            if (careful is not null) return careful;
        }
        var near = s.Threats.Where(t => !IsUnknownGroup(t) && ResourceLocator.Distance(t.Position, destination) <= LookFromM).ToList();
        return near.Count == 0 ? null : Fail("threat_at_destination", $"{near.Sum(t => t.Ships)} NPC ship(s) within 30 km of the destination, recorded");
    }

    /// <summary>A spot of two or more NPC ships of an unknown kind (dangerous kinds are marked Attacked): the careful approach judges it, the route check still keeps clear of it.</summary>
    public static bool IsUnknownGroup(ThreatSpot t) => t.Npc && !t.Attacked && t.Ships >= 2;

    /// <summary>
    /// The rules of "Who is dangerous" for one list_ships read. Null = nothing against going in. Friends, empty ships and peaceful NPC types are ignored.
    /// A lock or an attack: unsafe. A dangerous NPC type within 50 km: threat. A stranger within 50 km: busy. Two or more NPCs of unknown types: "unknown_group" (careful approach).
    /// </summary>
    private static (string Code, string Message)? Judge(IReadOnlyList<SeenShip> ships)
    {
        if (ships.Where(x => x.Hostile && x.Kind != ShipKind.Empty).Cast<SeenShip?>().FirstOrDefault() is { } hostile) return ("unsafe", $"{hostile.TypeName} is {(hostile.Attacking ? "attacking" : "locking")} the ship");
        if (ships.Any(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Dangerous && x.DistanceM <= PilotClearanceM)) return ("threat_at_destination", "a dangerous kind of NPC ship is near the destination");
        if (ships.Any(x => x.PlayerThreat && x.DistanceM <= PilotClearanceM)) return ("busy_at_destination", "a player who was aggressive before is near the destination");
        var unknown = ships.Where(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Unknown && !x.Tolerated && x.DistanceM <= PilotClearanceM).ToList();
        if (unknown.Any(x => x.DistanceM <= ThreatBlocking.SingleShipRadiusM)) return ("threat_at_destination", "an NPC ship of an unknown kind is within 5 km");
        return unknown.Count >= 2 ? ("unknown_group", $"{unknown.Count} NPC ships of an unknown kind") : null;
    }

    /// <summary>
    /// A group of an unknown type: hull at or above min_hull_fraction and the Leap ready; stop at 30, 20 and 12 km from the destination for 60 s each,
    /// reading list_ships every 2 s. An attack makes the type dangerous (the reader notes it); a lock without an attack ends the approach.
    /// Null = nothing happened: go in (the calm time counts on the way).
    /// </summary>
    private async Task<TravelResult?> CarefulApproachAsync(WorldSnapshot w, Vec3 destination, CancellationToken ct)
    {
        var hp = w.Vitals.HullHp;
        var fraction = hp is > 0 ? 1 - (w.Vitals.HullDamage ?? 0) / hp.Value : 1;
        if (fraction < _config.Safety.MinHullFraction) return Fail("threat_at_destination", "an unknown group of NPC ships is there and the hull is too weak for a careful approach");
        if (w.CanLeap != true) return Fail("threat_at_destination", "an unknown group of NPC ships is there and the Leap is not ready for a careful approach");
        var intent = new CommandIntent(IntentKind.Travel, "careful approach");
        foreach (var stopKm in new[] { 30.0, 20.0, 12.0 })
        {
            if (await ShipAsync(ct).ConfigureAwait(false) is not { } me) return Fail("unsafe", "ship position unknown");
            var spot = Add(destination, Unit(Sub(me.Position, destination)), stopKm * 1000);
            if (ResourceLocator.Distance(me.Position, destination) > stopKm * 1000 + 2_000)
            {
                var fly = await FlyAsync(spot, 500, intent, ct).ConfigureAwait(false);
                if (!fly.Arrived) return fly;
            }
            var t0 = _time.GetTimestamp();
            while (_time.GetElapsedTime(t0) < CarefulStop)
            {
                await Wait(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (await ShipsAsync(ct).ConfigureAwait(false) is not { } now) return Fail("unsafe", "list_ships could not be read during the careful approach");
                if (now.Any(x => x.Attacking)) return Fail("threat_at_destination", "an NPC ship attacked during the careful approach: its kind is dangerous now");
                if (now.Any(x => x.Hostile)) return Fail("threat_at_destination", "an NPC ship locked the ship: the approach ends and its kind stays unknown");
                if (now.Any(x => x.PlayerThreat && x.DistanceM <= PilotClearanceM)) return Fail("busy_at_destination", "a player who was aggressive before appeared");
                if (now.Any(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Dangerous && x.DistanceM <= PilotClearanceM)) return Fail("threat_at_destination", "a dangerous kind of NPC ship is near");
            }
        }
        // nothing happened at any stop: these kinds are tolerated nearby for an hour, until they lock or attack
        if (_npcTypes is not null && await ShipsAsync(ct).ConfigureAwait(false) is { } calm)
            foreach (var kind in calm.Where(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Unknown).Select(x => x.TypeName).Distinct(StringComparer.Ordinal)) _npcTypes.Tolerate(kind);
        return null;
    }
}
