using HBRAK.Frontier.Automation.Orchestration;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using static HBRAK.Frontier.Automation.Safety.SafetyJson;

namespace HBRAK.Frontier.Automation.Safety;

public sealed partial class SafetySupervisor
{
    private volatile bool _connected;
    private DateTimeOffset _connectedAt;
    private DateTimeOffset _disconnectedSince;
    private DateTimeOffset _sessionStart;
    private DateTimeOffset? _shutdownAt;
    private readonly List<DateTimeOffset> _collisions = new();
    private DateTimeOffset _lastCollision = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<long, byte> _attackers = new();
    private volatile bool _heatArmed;
    private DateTimeOffset _lastSalve = DateTimeOffset.MinValue;
    private long? _lostShip;
    private bool _sawRespawn;

    public async Task RunAsync(CancellationToken ct)
    {
        _sessionStart = _time.GetUtcNow();
        _bg = new CancellationTokenSource();
        _flightCts = CancellationTokenSource.CreateLinkedTokenSource(_bg.Token);
        try
        {
            await Task.WhenAll(Loop(EventsBodyAsync, ct), Loop(PollBodyAsync, ct), Loop(HouseBodyAsync, ct)).ConfigureAwait(false);
        }
        finally
        {
            // nothing of ours may send anything after this run: cancel the background work and wait for it (the orchestrator has already waited for a flight that must finish)
            _bg.Cancel();
            await Task.WhenAny(SafetyFlight, Task.Delay(TimeSpan.FromSeconds(15), _time)).ConfigureAwait(false);
            // nobody is watching any more: the gate stays closed
            Set("supervisor_ended", Effect.Stopped, "supervisor not running", restart: false);
        }
    }

    /// <summary>An exception is logged, sets Hold and the loop goes on.</summary>
    private async Task Loop(Func<CancellationToken, Task> body, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await body(ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                OnError(ex);
                try { await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // ------------------------------------------------------------------ events

    private async Task EventsBodyAsync(CancellationToken ct)
    {
        await foreach (var ev in _events(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            try { HandleEvent(ev); }
            catch (Exception ex) { OnError(ex); }
        }
        _connected = false;
        _disconnectedSince = _time.GetUtcNow();
    }

    private void HandleEvent(GhostEvent ev)
    {
        var p = (JsonElement?)ev.Payload;
        var now = _time.GetUtcNow();
        switch (ev.Name)
        {
            case "$connected": _connected = true; _connectedAt = now; break;
            case "$disconnected": _connected = false; _disconnectedSince = now; break;
            case "$overflow": Trip("overflow", Effect.Hold, "events lost (overflow)"); break;
            case "attacked_by":
            case "locked_by":
                {
                    // the list already in memory decides; nothing is read here, so the reaction is not delayed
                    var seen = Id(p, "ball_id") is { } b ? _lastShips.FirstOrDefault(x => x.Id == b) : null;
                    if (seen is not null && ev.Name == "attacked_by" && seen.PilotId is { } pilot) _tribe?.MarkHostile(pilot);   // a member who attacks is a stranger from now on
                    if (seen is { Kind: ShipKind.Friend, PilotId: not null } && ev.Name == "attacked_by") Emit(new TribeMemberHostile(seen.PilotName));
                    if (seen is { Kind: ShipKind.Friend } && ev.Name == "locked_by") break;                                      // a lock from a tribe member is no threat
                    if (Id(p, "ball_id") is { } id) _attackers[id] = 0;
                    OnAttack(ev.Name, true);
                    break;
                }
            case "game_message":
                if (Str(p, "kind") == "combat" && (Str(p, "text") ?? "").Contains("from", StringComparison.Ordinal)) OnAttack("combat message", true);
                break;
            case "hull_low":
                Trip("hull_low", Effect.Hold, "hull low", restart: true);
                Alert("hull", "Hull low: holding.");
                Fire(HullGrowingCheckAsync);
                break;
            case "hull_critical":
                Trip("hull_critical", Effect.Stopped, "hull critical", restart: true, escape: true);
                Alert("hull", "Hull critical: stopped, escaping.");
                break;
            case "shell_injured": Trip("shell", Effect.Hold, "shell injured", TimeSpan.FromSeconds(120)); break;
            case "status_effect_armed":
            case "status_effect_triggered":
                if ((Str(p, "key") ?? Str(p, "effect") ?? Str(p, "name"))?.Equals("heat", StringComparison.OrdinalIgnoreCase) == true) { _heatArmed = true; StartCooling("heat effect"); Fire(UseSalveAsync); }
                else if (IsPull(Str(p, "key"))) StartLeaving(Clean(Str(p, "name"), 40));
                else Trip("effect", Effect.Hold, "status effect " + Clean(Str(p, "name"), 40), TimeSpan.FromSeconds(120));
                break;
            case "ship_lost":
                _lostShip = Id(p, "ship_item_id");
                MarkDead();
                break;
            case "death_screen": MarkDead(); break;
            case "collision":
                {
                    _lastCollision = now;
                    _collisions.RemoveAll(t => now - t > TimeSpan.FromSeconds(60));
                    _collisions.Add(now);
                    if ((Num(p, "intensity") ?? 0) >= 1 || _collisions.Count >= 3) Trip("collision", Effect.Hold, "collision", TimeSpan.FromSeconds(60));
                    break;
                }
            case "prompt_opened": Trip("prompt", Effect.Hold, "prompt open: " + Clean(Str(p, "title"), 60) + " " + Clean(Str(p, "text"), 120)); break;
            case "server_shutdown": OnShutdown(p, now); break;
            case "fuel_low":
                _fuelPending = true;                 // the event only asks for a second look: conserve when that read agrees
                _nextVitals = _time.GetUtcNow();
                break;
        }
    }

    // ---- an effect that only ends by going away: Strain near a rift ("move further out"), Corruption ("break contact")
    private static bool IsPull(string? key) => key is "temporal_drift" or "feralization";
    private int _leaving;

    private void StartLeaving(string name)
    {
        if (_docked || _takenOver) return;
        if (Set("effect", Effect.Hold, "status effect " + name, TimeSpan.FromSeconds(120)))
        {
            Alert("strain", $"{name} injures the pilot here: leaving at once.");
            Emit(new SafetyNote($"{name} injures the pilot here: leaving at once."));
        }
        if (_pilot is null || _phase != Phase.None || Interlocked.CompareExchange(ref _leaving, 1, 0) != 0) return;
        FireFlight(LeaveAsync);
    }

    private async Task<bool> PulledAsync()
    {
        var st = await ReadAsync("get_shell_status", null).ConfigureAwait(false);
        return Arr(st, "effects").Any(e => IsPull(Str(e, "key")) && (Bool(e, "armed") == true || Bool(e, "triggered") == true));
    }

    private async Task LeaveAsync()
    {
        var ft = FlightToken;
        Interlocked.Increment(ref _ownFlight);
        try
        {
            await InterruptJobsAsync(false, "strain", false).ConfigureAwait(false);
            if (!await EnsurePoweredAsync(ft).ConfigureAwait(false)) return;
            for (var leg = 0; leg < 4 && !_takenOver && _phase == Phase.None && !ft.IsCancellationRequested; leg++)
            {
                // the mass itself: away from it, and never back within a day
                var near = await ReadAsync("list_nearby", new JsonObject { ["category_ids"] = new JsonArray(25) }).ConfigureAwait(false);
                var rift = Arr(near, "objects").Where(o => Str(o, "group_name") == "Rift").OrderBy(o => Num(o, "distance") ?? double.MaxValue).FirstOrDefault();
                var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
                if (rift.ValueKind == JsonValueKind.Object && Id(rift, "ball_id") is { } ball && Vec(me, "position") is { } pos)
                {
                    var g = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(ball) }).ConfigureAwait(false);
                    if (Vec(g, "direction") is { } d && Num(g, "centre_distance") is { } cd)
                    {
                        var at = new Vec3(pos.X + d.X * cd, pos.Y + d.Y * cd, pos.Z + d.Z * cd);
                        _places?.RecordThreatSpot(new ThreatSpot((int?)Num(me, "solar_system_id") ?? 0, at, 1, true, true, _time.GetUtcNow()));
                        await _pilot!.LineUpAwayAsync(at, ft).ConfigureAwait(false);
                    }
                }
                var r = await _pilot!.EscapeAsync(ft).ConfigureAwait(false);
                _log.Write("safety", new JsonObject { ["trigger"] = "leave", ["code"] = r.Code, ["arrived"] = r.Arrived });
                await Task.Delay(TimeSpan.FromSeconds(3), _time, ft).ConfigureAwait(false);
                if (!await PulledAsync().ConfigureAwait(false)) { Remove("effect"); Remove("shell"); return; }
            }
            Alert("strain2", "The effect goes on after leaving: please look at the ship.");
        }
        finally { Interlocked.Decrement(ref _ownFlight); Interlocked.Exchange(ref _leaving, 0); }
    }

    private void MarkDead()
    {
        _sawRespawn = false;
        if (Trip("dead", Effect.Hold, "dead", restart: false)) Emit(new ShipLost("The ship is lost."));
        Alert("dead", "The ship is lost.");
    }

    private void OnShutdown(JsonElement? p, DateTimeOffset now)
    {
        var at = Num(p, "at") ?? 0;
        if (at <= 0)
        {
            _shutdownAt = null;
            _shutdownTold = false;
            Remove("shutdown");
            Remove("shutdown_stop");
            return;
        }
        var left = Num(p, "seconds_left") ?? Math.Max(0, at - now.ToUnixTimeSeconds());
        _shutdownAt = now + TimeSpan.FromSeconds(left);
        if (!_shutdownTold) { _shutdownTold = true; Emit(new ServerShutdown((int)left)); }
        CloseForShutdown(left);
    }

    /// <summary>User, 2026-12-19: be at a safe and cool place when the server goes down, and say how the ship stands there.</summary>
    private async Task CloseDownAsync(double left)
    {
        var ft = FlightToken;
        var until = _time.GetUtcNow() + TimeSpan.FromSeconds(left);
        bool moved = false;
        Interlocked.Increment(ref _ownFlight);
        try
        {
            await InterruptJobsAsync(false, "shutdown", false).ConfigureAwait(false);
            var (warm, near) = await PlaceNowAsync().ConfigureAwait(false);
            if (!_docked && !_takenOver && _pilot is not null && (warm is null or > 400 || near.Count > 0) && left > 120 && await EnsurePoweredAsync(ft).ConfigureAwait(false))
                moved = await CoolByCastAsync(ft, toBase: true).ConfigureAwait(false);
            if (!_docked && !_takenOver)
            {
                await ActAsync("stop", null, "shutdown: stand still").ConfigureAwait(false);
                for (var i = 0; i < 15; i++)
                {
                    if ((Num(await ReadAsync("get_ship_state", null).ConfigureAwait(false), "speed") ?? 0) < 1) break;
                    await Task.Delay(TimeSpan.FromSeconds(2), _time, ft).ConfigureAwait(false);
                }
            }
            (warm, near) = await PlaceNowAsync().ConfigureAwait(false);
            // with somebody near the Leap stays ready until the very end
            while (near.Count > 0 && !_docked && until - _time.GetUtcNow() > TimeSpan.FromSeconds(45) && !ft.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _time, ft).ConfigureAwait(false);
                (warm, near) = await PlaceNowAsync().ConfigureAwait(false);
            }
            if (!_docked && !_takenOver && warm is < PowerOffSafeBelowK && _ship is not null) _ship.Resting = true;
            if (!_docked && !_takenOver && warm is < PowerOffSafeBelowK) await ActAsync("set_ship_power", new JsonObject { ["on"] = false }, "shutdown: power off").ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), _time, ft).ConfigureAwait(false);
            bool off = await UnpoweredAsync(ft).ConfigureAwait(false);
            var v = await ReadAsync("get_vitals", null).ConfigureAwait(false);
            bool good = _docked || near.Count == 0 && warm is <= 400;
            var lines = new List<string>
            {
                good ? "Safe and ready for the server shutdown" : "Ready for the server shutdown, but the place is not ideal",
                "Place: " + (_docked ? "docked" : moved ? "moved to a cooler place" : "stayed where it was"),
            };
            if (warm is { } k) lines.Add($"Outside: {k:0} K");
            lines.Add("Others: " + (near.Count == 0 ? "nobody within 100 km" : $"{near.Count} ship(s), the closest at {near.Min(s => s.Distance ?? 0) / 1000:0} km"));
            lines.Add(off ? "Power: off" : "Power: still on");
            if (HullPercent is { } h) lines.Add($"Hull: {h} %");
            if (Num(v, "fuel") is { } fuel) lines.Add($"Fuel: {fuel:0} kg in the tank");
            var text = string.Join("\n", lines);
            _log.Write("safety", new JsonObject { ["trigger"] = "shutdown ready", ["text"] = text });
            Emit(new SafetyNote(text));
        }
        finally { Interlocked.Decrement(ref _ownFlight); }
    }

    private async Task<(double? OutsideK, List<Ship> Near)> PlaceNowAsync()
    {
        var t = await ReadAsync("get_temperature", null).ConfigureAwait(false);
        var ships = await ShipsAsync().ConfigureAwait(false) ?? [];
        return (Num(t, "external"), ships.Where(s => (s.Kind == ShipKind.Stranger || s.Hostile) && (s.Distance ?? 0) < PlayerRangeM).ToList());
    }

    /// <summary>A shutdown known from before this run (the game announces it only once), or the daily downtime.</summary>
    public void NoteShutdown(DateTimeOffset at)
    {
        if (_shutdownAt is not null || at <= _time.GetUtcNow()) return;
        _shutdownAt = at;
        _shutdownTold = true;
    }

    /// <summary>The game says it about 40 minutes before (live 2026-12-19): work goes on until the last 5 minutes.</summary>
    private const double ShutdownHoldS = 300;
    private bool _shutdownTold;

    private void CloseForShutdown(double left)
    {
        if (left <= ShutdownHoldS && !Has("shutdown") && Trip("shutdown", Effect.Hold, $"server shutdown in {left:0} s")) FireFlight(() => CloseDownAsync(left));
        if (left <= 120) Trip("shutdown_stop", Effect.Stopped, "server shutdown imminent");
    }

    // ------------------------------------------------------------------ attack

    private int _attacks;
    private volatile Phase _phase;
    private readonly object _esc = new();
    private sealed class EscapeRun { public bool Panic { get; init; }  public CancellationTokenSource Cts { get; } = new(); public int Number; public int Recorded; }

    private async Task RecordOnceAsync(EscapeRun run)
    {
        if (Interlocked.Exchange(ref run.Recorded, 1) == 0) await RecordThreatsAsync().ConfigureAwait(false);
    }

    /// <summary>Step 2, while the Leap runs. After 5 s a Leap that moves is not blocked (the pilot calls it blocked at 4 s), so the spots can no longer stop a side step.</summary>
    private async Task RecordWhileLeapingAsync(EscapeRun run)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), _time, run.Cts.Token).ConfigureAwait(false);
        if (_phase == Phase.Leaping && !Cancelled(run)) await RecordOnceAsync(run).ConfigureAwait(false);
    }
    private const string PanicSource = "panic button";
    private EscapeRun? _run;
    private DateTimeOffset _followSince;
    private DateTimeOffset _noEscapeUntil;

    /// <summary>The attack reason ends 120 s after the last signal. Signals also start an escape when none is running.</summary>
    private void OnAttack(string source, bool strong)
    {
        var isNew = Set("attack", Effect.Hold, "under attack (" + source + ")", TimeSpan.FromSeconds(120));
        if (isNew) Alert("attack", "Under attack (" + source + "): " + (_cfg.AutoRetreat ? "leaping away." : "auto-retreat is off, only stopping."));
        if (!RequestEscape(source, strong, false) && isNew) Fire(() => CloseAsync(false, "attack"));
        EmitAttack();   // spec 24: only after the escape was started, and only in memory
    }

    /// <summary>True when an escape was started (and the close fired with it).</summary>
    private bool RequestEscape(string source, bool strong, bool all)
    {
        bool panic = source == PanicSource;
        if (!_cfg.AutoRetreat && !panic || _takenOver || _time.GetUtcNow() < _noEscapeUntil) return false;
        if (_pilot is null) { Alert("nopilot", "Attacked, but there is no pilot to escape with."); return false; }
        EscapeRun run;
        lock (_esc)
        {
            if (_phase is Phase.Waiting or Phase.Leaping) return false;
            if (_phase == Phase.FollowUp && !strong) return false;
            _run?.Cts.Cancel();
            run = new EscapeRun { Number = panic ? _attacks : ++_attacks, Panic = panic };
            _run = run;
            _phase = _cfg.TakeOverSeconds > 0 && !panic ? Phase.Waiting : Phase.Leaping;
        }
        FlightToken.Register(() => { try { run.Cts.Cancel(); } catch (ObjectDisposedException) { } });
        FireFlight(() => EscapeRunAsync(run, source));
        Fire(() => CloseAsync(all, source));
        return true;
    }

    private void CancelEscape()
    {
        EscapeRun? r;
        lock (_esc) r = _run;
        try { r?.Cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool Cancelled(EscapeRun run) => _takenOver || run.Cts.IsCancellationRequested;

    private async Task EscapeRunAsync(EscapeRun run, string source)
    {
        var ct = run.Cts.Token;
        Interlocked.Increment(ref _ownFlight);
        try
        {
            if (_docked) { Alert("docked", "Attacked while docked: staying docked."); return; }
            var watcher = Task.Run(() => KeyWatchAsync(run));
            if (_cfg.TakeOverSeconds > 0 && !run.Panic)
            {
                var until = _time.GetUtcNow() + TimeSpan.FromSeconds(_cfg.TakeOverSeconds);
                while (_time.GetUtcNow() < until && !Cancelled(run)) await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct).ConfigureAwait(false);
                if (Cancelled(run)) return;
                lock (_esc) if (_run == run) _phase = Phase.Leaping;
            }
            if (Cancelled(run)) return;

            if (!await EnsurePoweredAsync(ct).ConfigureAwait(false)) return;
            Fire(() => RecordWhileLeapingAsync(run));
            var r = await _pilot!.EscapeAsync(ct).ConfigureAwait(false);
            if (r.Code == "escape_policy") { await WarmAsync().ConfigureAwait(false); if (!Cancelled(run)) r = await _pilot.EscapeAsync(ct).ConfigureAwait(false); }
            _log.Write("safety", new JsonObject { ["trigger"] = "escape", ["code"] = r.Code, ["arrived"] = r.Arrived });
            // blocked (spec 10, Leap rule 4): side step 1.5 km, leap again; three presses at most
            for (var presses = 1; presses < 3 && r.Code == "leap_blocked" && !Cancelled(run); presses++)
            {
                if (await ClearSideAsync().ConfigureAwait(false) is { } side)
                {
                    // 1.5 km at 78 m/s is about 20 s; do not wait longer than 12 s for it
                    using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _ = Task.Delay(TimeSpan.FromSeconds(12), _time, step.Token).ContinueWith(t => { if (t.IsCompletedSuccessfully) try { step.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
                    await _pilot.GoAsync(side, 50, SafetyIntent("clear side"), step.Token).ConfigureAwait(false);
                    step.Cancel();
                }
                if (Cancelled(run)) return;
                r = await _pilot.EscapeAsync(ct).ConfigureAwait(false);
                _log.Write("safety", new JsonObject { ["trigger"] = "escape", ["code"] = r.Code, ["arrived"] = r.Arrived });
            }
            if (r.Code is "interrupted" or "cancelled" or "released") return;
            lock (_esc) if (_run == run) _phase = Phase.FollowUp;
            if (Cancelled(run)) return;
            EmitFollowUp(r.Arrived);
            _followSince = _time.GetUtcNow();
            if (!r.Arrived) _noEscapeUntil = _followSince + TimeSpan.FromSeconds(60);   // nothing worked: do not press the Leap again and again
            if (!r.Arrived) await FlyAwayAsync(run).ConfigureAwait(false);          // step 6
            if (Cancelled(run)) return;
            await RecordOnceAsync(run).ConfigureAwait(false);   // step 2, if the Leap ran less than 5 s (blocked): after the side step and fly-away, which the threat check would refuse near them
            if (_heatArmed) await UseSalveAsync().ConfigureAwait(false);
            if (run.Panic)
            {
                // the user wants to be gone: no search for shade 70 km from the one they fear
                bool gone = await CoolByCastAsync(ct).ConfigureAwait(false);
                _log.Write("safety", new JsonObject { ["trigger"] = "panic", ["code"] = gone ? "cast_away" : "stayed", ["arrived"] = gone });
                if (!Cancelled(run)) Alert("panic", gone ? "Got away: the ship leapt and then cast to another place." : r.Arrived ? "The ship leapt away, but could not cast further." : "The ship could not leap; it flew away as far as it could.");
                return;
            }
            // live 2026-12-20: two attackers kept firing at 80 km, and at a cool place nothing moved the ship on for 100 s
            if (r.Arrived && await ShipsAsync().ConfigureAwait(false) is { } seen && seen.Any(x => x.Hostile && !x.KnownOnly) && !Cancelled(run))
            {
                bool gone = await CoolByCastAsync(ct).ConfigureAwait(false);
                _log.Write("safety", new JsonObject { ["trigger"] = "escape", ["code"] = gone ? "cast_away" : "still_attacked", ["arrived"] = gone });
                if (gone || Cancelled(run)) return;
            }
            var shade = await _pilot.GoToShadeAsync(null, SafetyIntent("shade after escape"), ct).ConfigureAwait(false);
            if (Cancelled(run)) return;
            if (!shade.Arrived)
            {
                // the attackers are 70 km away and nothing hides the ship: on to another place at once (live 2026-12-19)
                if (await CoolByCastAsync(ct).ConfigureAwait(false)) _log.Write("safety", new JsonObject { ["trigger"] = "escape", ["code"] = "cast_away", ["arrived"] = true });
                else if (!Cancelled(run)) Alert("noshade", "No safe shade found after the escape: " + shade.Message);
            }
            else await _pilot.ParkAsync(ct).ConfigureAwait(false);
            if (run.Number >= 3 && !Cancelled(run))
                Trip("attack_limit", Effect.Stopped, "attacked 3 times this session", restart: true);
            await watcher.ConfigureAwait(false);
        }
        finally
        {
            lock (_esc) if (_run == run) { _phase = Phase.None; _run = null; }
            Interlocked.Decrement(ref _ownFlight);
        }
    }

    /// <summary>Held flight keys count as T.</summary>
    private async Task KeyWatchAsync(EscapeRun run)
    {
        try
        {
            while (_phase is Phase.Waiting or Phase.Leaping && !run.Cts.IsCancellationRequested)
            {
                var f = await ReadAsync("get_flight_input", null).ConfigureAwait(false);
                var appFlies = Get(Get(f, "guided"), "flight") is not null;      // the app's own fly_to moves the stick: not the user's keys
                if (f is not null && !appFlies && new[] { "pitch", "yaw", "roll", "horizontal_strafe", "vertical_strafe" }.Any(k => Math.Abs(Num(f, k) ?? 0) > 0.01))
                {
                    TakeOver();
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), _time, run.Cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private sealed record Ship(long Id, bool Hostile, double? Distance, string Type, ShipKind Kind, long? PilotId, string PilotName = "")
    {
        /// <summary>Counts as hostile only because of what this pilot did before.</summary>
        public bool KnownOnly { get; init; }
    }
    private volatile IReadOnlyList<Ship> _lastShips = [];

    /// <summary>list_ships through the one reader (tribe members are friends until they attack; NPC types are judged by type).</summary>
    private async Task<List<Ship>?> ShipsAsync()
    {
        var r = await ReadAsync("list_ships", null).ConfigureAwait(false);
        if (r is null) return null;
        if (_tribe is not null) { try { await _tribe.RefreshAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception) { } }
        var seen = ShipReader.Read(r, _tribe, _npcTypes);
        if (seen is null) return null;
        var list = seen.Where(x => x.BallId != 0).Select(x => new Ship(x.BallId, x.Hostile || Known(x), x.DistanceM, x.TypeName, x.Kind, x.PilotId, x.PilotName) { KnownOnly = !x.Hostile && Known(x) }).ToList();
        _lastShips = list;
        return list;
    }

    /// <summary>User, 2026-12-19: leave at once when a player who locked or attacked before comes within range.</summary>
    private static bool Known(SeenShip x) => x.PlayerThreat && x.KnownAggressor && x.DistanceM < PlayerRangeM;

    private async Task<bool> StillThreatenedAsync()
    {
        var ships = await ShipsAsync().ConfigureAwait(false);
        return ships is not null && ships.Any(s => s.Hostile || (_attackers.ContainsKey(s.Id) && s.Distance is < 20_000));
    }

    private async Task<Vec3?> ClearSideAsync()
    {
        var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
        var looks = await ReadAsync("look_around", new JsonObject { ["directions"] = "all", ["reach"] = 6000, ["width"] = 50 }).ConfigureAwait(false);
        if (Vec(me, "position") is not { } pos) return null;
        foreach (var l in Arr(looks, "looks"))
            if (Get(l, "ball_id") is null && Get(l, "distance") is null && Bool(l, "clear") != false && Vec(l, "direction") is { } d)
                return new Vec3(pos.X + d.X * 1500, pos.Y + d.Y * 1500, pos.Z + d.Z * 1500);
        return null;
    }

    /// <summary>Step 6: no usable Leap, so fly straight away from the nearest attacker, 15 km at a time.</summary>
    private async Task FlyAwayAsync(EscapeRun run)
    {
        Alert("slow", "The ship is too slow to escape: flying away from the attackers.");
        for (var leg = 0; leg < 6 && !Cancelled(run); leg++)
        {
            var ships = await ShipsAsync().ConfigureAwait(false);
            var near = ships?.Where(s => s.Hostile || run.Panic && s.Kind != ShipKind.Npc || _attackers.ContainsKey(s.Id)).Where(s => s.Distance is < 70_000).OrderBy(s => s.Distance).FirstOrDefault();
            if (near is null) return;
            var dir = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(near.Id) }).ConfigureAwait(false);
            var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
            if (Vec(dir, "direction") is not { } d || Vec(me, "position") is not { } pos) return;
            var res = await _pilot!.GoAsync(new Vec3(pos.X - d.X * 15_000, pos.Y - d.Y * 15_000, pos.Z - d.Z * 15_000), 100, SafetyIntent("fly away"), run.Cts.Token).ConfigureAwait(false);
            if (!res.Arrived) return;
        }
    }

    /// <summary>Stores where the attackers are (no names, no ids) so routes keep 50 km away.</summary>
    private async Task RecordThreatsAsync()
    {
        if (_places is null) return;
        var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
        var ships = await ShipsAsync().ConfigureAwait(false);
        if (Vec(me, "position") is not { } pos || ships is null) return;
        var system = (int?)Num(me, "solar_system_id") ?? 0;
        var spots = new List<(Vec3 At, int N, bool Npc)>();
        foreach (var s in ships.Where(s => s.Hostile || _attackers.ContainsKey(s.Id)))
        {
            var g = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(s.Id) }).ConfigureAwait(false);
            if (Vec(g, "direction") is not { } d || Num(g, "centre_distance") is not { } cd) continue;
            var at = new Vec3(pos.X + d.X * cd, pos.Y + d.Y * cd, pos.Z + d.Z * cd);
            var i = spots.FindIndex(x => Dist(x.At, at) < 5_000);
            if (i >= 0) spots[i] = (spots[i].At, spots[i].N + 1, spots[i].Npc && s.Kind == ShipKind.Npc); else spots.Add((at, 1, s.Kind == ShipKind.Npc));
        }
        foreach (var (at, n, npc) in spots) _places.RecordThreatSpot(new ThreatSpot(system, at, n, npc, true, _time.GetUtcNow()));
        if (spots.Count > 0) Alert("threats", $"Recorded {spots.Sum(x => x.N)} attacker(s) in {spots.Count} place(s).");
    }

    private async Task HullGrowingCheckAsync()
    {
        var before = _prevDamage;
        await Task.Delay(TimeSpan.FromSeconds(1), _time).ConfigureAwait(false);
        var v = await ReadAsync("get_vitals", null).ConfigureAwait(false);
        if (Num(v, "hull_damage") is { } now && before is { } b && now > b) RequestEscape("hull still falling", false, false);
    }

    // ------------------------------------------------------------------ heat

    private void StartCooling(string text)
    {
        if (_docked || _phase != Phase.None) return;
        if (Set("heat", Effect.Cooling, text)) Alert("heat", "Hull heat: " + text + "; going to shade.");
        if (!_takenOver && Interlocked.CompareExchange(ref _coolRunning, 1, 0) == 0) FireFlight(CoolRunAsync);
    }

    private int _coolRunning;

    private async Task CoolRunAsync()
    {
        var ft = FlightToken;
        try
        {
            await InterruptJobsAsync(false, "cooling", false).ConfigureAwait(false);
            await Task.Run(() => StopActionsAsync(false, "cooling")).ConfigureAwait(false);
            while (Has("heat") && !_takenOver)
            {
                if (_pilot is null) { Alert("noshade", "Hull is hot and there is no pilot to reach shade."); _noShade = true; return; }
                if (!await EnsurePoweredAsync(ft).ConfigureAwait(false)) { _noShade = true; return; }
                Interlocked.Increment(ref _ownFlight);
                TravelResult res;
                try
                {
                    // shade when possible, but not when it endangers the ship (user, 2026-12-20): the search cost the minute the way out needs (487 to 537 K, the pilot was hurt)
                    var t = await ReadAsync("get_temperature", null).ConfigureAwait(false);
                    if (Num(t, "external") is >= Pilot.HotOutsideK && Num(t, "internal") is >= ShadeSearchBelowK && await CoolAtBaseAsync(ft).ConfigureAwait(false))
                        res = new TravelResult(true, "base", "at the base");
                    else res = await _pilot.GoToShadeAsync(null, SafetyIntent("cool down"), ft).ConfigureAwait(false);
                }
                finally { Interlocked.Decrement(ref _ownFlight); }
                _noShade = !res.Arrived;
                if (_noShade && !ft.IsCancellationRequested)
                {
                    // never come back here soon: hot, no shade, 140 kg of fuel for nothing (live 2026-12-19, twice)
                    var hot = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
                    if (_places is not null && Vec(hot, "position") is { } spot && Num(hot, "solar_system_id") is { } sys) _places.MarkHot((int)sys, spot);
                    if (await CoolByCastAsync(ft, toBase: true).ConfigureAwait(false)) _noShade = false;
                    else if (await PowerDownWhenHotAsync(ft).ConfigureAwait(false)) return;
                }
                if (_noShade) Alert("noshade", "No shade found; laser and new print jobs are off. Retrying in 60 s.");
                if (_heatArmed) await UseSalveAsync().ConfigureAwait(false);
                for (var i = 0; i < 60 && Has("heat") && !_takenOver; i++) await Task.Delay(TimeSpan.FromSeconds(1), _time, ft).ConfigureAwait(false);
            }
        }
        finally { Interlocked.Exchange(ref _coolRunning, 0); }
    }

    /// <summary>With main power off the hull settles at the outside temperature; damage starts at 500 K.</summary>
    private const double PowerOffSafeBelowK = 495;
    /// <summary>From here on no time is left to look for shade.</summary>
    private const double ShadeSearchBelowK = 478;
    /// <summary>Hotter than this before the cast has started: give it up and switch the power off.</summary>
    private const double CastGiveUpK = 510;

    /// <summary>Nothing here gives shade: cast to the nearest cool site.</summary>
    private async Task<bool> CoolByCastAsync(CancellationToken ft, bool toBase = false)
    {
        if (toBase && await CoolAtBaseAsync(ft).ConfigureAwait(false)) return true;
        var sites = await _pilot!.FindCoolSitesAsync(ft).ConfigureAwait(false);
        if (sites.Count == 0) return false;
        Alert("coolcast", "No shade here: casting to another, cooler place.");
        foreach (var site in sites)      // a site's arrival chance is its own (live: 0.78 every time): the next one may be reachable
        {
            if (await CastToCoolAsync(site, ft).ConfigureAwait(false) is { } done) return done;
        }
        return false;
    }

    /// <summary>The own base stands at a very cool place: the first choice when the ship is hot (user, 2026-12-19). Never on an escape, and never while a pilot is in sight: that would show where it is.</summary>
    private async Task<bool> CoolAtBaseAsync(CancellationToken ft)
    {
        if (CoolPlace is null) return false;
        var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
        if (Num(me, "solar_system_id") is not { } system || CoolPlace((int)system) is not { } at) return false;
        if (await ShipsAsync().ConfigureAwait(false) is not { } ships || ships.Any(s => s.Hostile || s.PilotId is not null)) return false;
        Alert("coolcast", "No shade here: going to the base to cool down.");
        var r = await _pilot!.GoAsync(at, 2_000, SafetyIntent("cool down at the base"), ft).ConfigureAwait(false);
        _log.Write("safety", new JsonObject { ["trigger"] = "cool at base", ["code"] = r.Code, ["arrived"] = r.Arrived });
        return r.Arrived;
    }

    /// <summary>True = there, false = give up, null = nothing was committed, so the next site may be tried.</summary>
    private async Task<bool?> CastToCoolAsync(long site, CancellationToken ft)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ft);
        Interlocked.Increment(ref _ownFlight);
        try
        {
            var cast = _pilot!.CastToCoolSiteAsync(site, cts.Token);
            while (!cast.IsCompleted)
            {
                await Task.WhenAny(cast, Task.Delay(TimeSpan.FromSeconds(2), _time, ft)).ConfigureAwait(false);
                if (cast.IsCompleted) break;
                ft.ThrowIfCancellationRequested();
                var t = await ReadAsync("get_temperature", null).ConfigureAwait(false);
                if (Num(t, "internal") is not { } k || k < CastGiveUpK) continue;
                var st = await ReadAsync("get_cast_status", null).ConfigureAwait(false);
                if (CastUnderWay(st) == false) cts.Cancel();   // a cast under way is never broken off
            }
            var r = await cast.ConfigureAwait(false);
            _log.Write("safety", new JsonObject { ["trigger"] = "cool cast", ["code"] = r.Code, ["arrived"] = r.Arrived, ["message"] = Clean(r.Message, 300) });
            return r.Arrived ? true : r.Code == "arrival_low" ? null : false;
        }
        finally { Interlocked.Decrement(ref _ownFlight); }
    }

    /// <summary>Null = unknown. A landing with no time left is the previous cast, which stays visible.</summary>
    private static bool? CastUnderWay(JsonElement? status)
    {
        if (status is not { } st) return null;
        if (Bool(st, "charging") == true) return true;
        return Get(st, "phase") is { } phase && !(Str(phase, "name") == "landing" && (Num(phase, "left_s") ?? 0) <= 0.5);
    }

    /// <summary>No shade and no cast: main power off, when that keeps the hull below the damage point. Work stays held; a person decides.</summary>
    private async Task<bool> PowerDownWhenHotAsync(CancellationToken ft)
    {
        var t = await ReadAsync("get_temperature", null).ConfigureAwait(false);
        if (Num(t, "external") is not { } outside || outside >= PowerOffSafeBelowK || ft.IsCancellationRequested) return false;
        var st = await ReadAsync("get_cast_status", null).ConfigureAwait(false);
        if (CastUnderWay(st) != false) return false;
        await ActAsync("set_ship_power", new JsonObject { ["on"] = false }, "hot, no shade and no cast").ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(1), _time, ft).ConfigureAwait(false);
        if (!await UnpoweredAsync(ft).ConfigureAwait(false)) return false;
        Alert("hotoff", "Too hot here, with no shade and no way to a cooler place: the ship is switched off and waits for you.");
        return true;
    }

    /// <summary>One Thermal Salve, again after 60 s at the earliest.</summary>
    private async Task UseSalveAsync()
    {
        var now = _time.GetUtcNow();
        lock (_alertAt)
        {
            if (now - _lastSalve < TimeSpan.FromSeconds(60)) return;
            _lastSalve = now;
        }
        var cargo = await ReadAsync("list_cargo", null).ConfigureAwait(false);
        var salve = Arr(cargo, "items").FirstOrDefault(i => Str(i, "type_name") == "Thermal Salve" && (Num(i, "quantity") ?? 0) > 0);
        if (Id(salve.ValueKind == JsonValueKind.Undefined ? null : salve, "item_id") is not { } id) { Alert("salve", "No Thermal Salve aboard."); return; }
        var r = await ActAsync("use_item", new JsonObject { ["item_id"] = GhostJson.WriteId(id) }, "thermal salve").ConfigureAwait(false);
        if (r is { Outcome: GhostOutcome.Denied })
        {
            await WarmAsync().ConfigureAwait(false);        // the remedy list comes from the latest snapshot
            await ActAsync("use_item", new JsonObject { ["item_id"] = GhostJson.WriteId(id) }, "thermal salve").ConfigureAwait(false);
        }
    }

    private async Task ParkRunAsync(string why)
    {
        if (_pilot is null || _takenOver || _docked) return;
        var ft = FlightToken;
        if (!await EnsurePoweredAsync(ft).ConfigureAwait(false)) return;
        Interlocked.Increment(ref _ownFlight);
        try { await _pilot.ParkAsync(ft).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _ownFlight); }
        _log.Write("safety", new JsonObject { ["trigger"] = "park", ["why"] = why });
    }
}
