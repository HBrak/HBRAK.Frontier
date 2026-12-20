using HBRAK.Frontier.Automation.Orchestration;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using static HBRAK.Frontier.Automation.Safety.SafetyJson;

namespace HBRAK.Frontier.Automation.Safety;

public sealed partial class SafetySupervisor
{
    private volatile bool _docked;
    private double? _maxSpeed;
    private double _speed;
    private double? _prevDamage;
    private bool _hullPending, _fuelPending;
    private DateTimeOffset _lastFlying = DateTimeOffset.MinValue;
    private DateTimeOffset _nextShips, _nextVitals, _nextTemp, _nextModules;
    private readonly Dictionary<string, int> _fails = new();
    private readonly HashSet<string> _got = new();
    private long? _shipItem;
    private int _watchBusy;

    /// <summary>A stranger inside this range is checked every second.</summary>
    public const double PlayerRangeM = 100_000;
    private volatile bool _playerNear;
    private DateTimeOffset _nextLineUp;
    private int _lining;
    private readonly Dictionary<long, DateTimeOffset> _playerSeen = new();
    public bool PlayerNear => _playerNear;

    /// <summary>The game shows every built ship as "Assembly" and nothing of its modules; the size follows from the two distances.</summary>
    private async Task<string> DescribeAsync(Ship s)
    {
        var parts = new List<string>();
        var list = await ReadAsync("list_ships", null).ConfigureAwait(false);
        var row = Arr(list, "ships").FirstOrDefault(x => Id(x, "ball_id") == s.Id);
        if (row.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (Str(row, "name") is { Length: > 0 } name) parts.Add("\"" + Clean(name, 40) + "\"");
            if ((Num(row, "speed") ?? 0) is var v) parts.Add(v < 1 ? "standing still" : $"{v:0} m/s");
        }
        var d = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(s.Id) }).ConfigureAwait(false);
        var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
        if (Num(d, "centre_distance") is { } cd && Num(d, "distance") is { } gap && Num(me, "radius") is { } own && own > 0 && cd - gap - own is var r && r > 0)
            parts.Add($"about {2 * r:0} m across, {(r > own * 1.3 ? "bigger than" : r < own * 0.7 ? "smaller than" : "about the size of")} yours");
        return string.Join(", ", parts);
    }

    private void WatchPlayers(IReadOnlyList<Ship> ships)
    {
        var now = _time.GetUtcNow();
        var near = ships.Where(s => s.Kind == ShipKind.Stranger && (s.Distance ?? 0) < PlayerRangeM).OrderBy(s => s.Distance ?? 0).ToList();
        _playerNear = near.Count > 0;
        foreach (var s in near)
        {
            long key = s.PilotId ?? s.Id;
            bool told = _playerSeen.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(30);
            _playerSeen[key] = now;
            if (!told) Fire(async () => Emit(new PlayerNear(s.PilotName, s.Distance ?? 0) { Ship = await DescribeAsync(s).ConfigureAwait(false), AggressiveBefore = _tribe?.IsAggressor(s.PilotId) == true }));
        }
        if (near.Count == 0 || _pilot is null || _takenOver || _docked || _powerOff || _speed > 5 || _phase != Phase.None || _status.Cooling || _status.Level == SafetyLevel.Stopped || now < _nextLineUp) return;
        if (Interlocked.CompareExchange(ref _lining, 1, 0) != 0) return;
        _nextLineUp = now + TimeSpan.FromSeconds(20);
        var id = near[0].Id;
        Fire(async () =>
        {
            try
            {
                var dir = await ReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(id) }).ConfigureAwait(false);
                var me = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
                if (Vec(dir, "direction") is not { } d || Num(dir, "centre_distance") is not { } cd || Vec(me, "position") is not { } p) return;
                await _pilot.LineUpAwayAsync(new Vec3(p.X + d.X * cd, p.Y + d.Y * cd, p.Z + d.Z * cd), FlightToken).ConfigureAwait(false);
            }
            finally { Interlocked.Exchange(ref _lining, 0); }
        });
    }

    private (TimeSpan Ships, TimeSpan Vitals, TimeSpan Temp) Cadence(DateTimeOffset now)
    {
        if (_docked) return (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
        if (now - _lastFlying < TimeSpan.FromSeconds(60)) return (TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        return (TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
    }

    private async Task PollBodyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            var tasks = new List<Task>();
            var c = Cadence(now);
            if (now >= _nextVitals) { _nextVitals = now + c.Vitals; tasks.Add(Safe(PollVitalsAsync)); }
            if (now >= _nextShips) { _nextShips = now + c.Ships; tasks.Add(Safe(PollShipsAsync)); if (_playerNear && !_docked) _nextShips = now + TimeSpan.FromSeconds(1); }
            if (now >= _nextTemp) { _nextTemp = now + c.Temp; tasks.Add(Safe(PollTempAsync)); }
            if (now >= _nextModules) { _nextModules = now + TimeSpan.FromSeconds(10); tasks.Add(Safe(RefreshModulesAsync)); if (!_docked && _leaving == 0) tasks.Add(Safe(PollShellAsync)); }
            if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>An effect that began before the run, or whose event was lost.</summary>
    private async Task PollShellAsync()
    {
        if (await PulledAsync().ConfigureAwait(false)) StartLeaving("Strain");
    }

    private async Task Safe(Func<Task> f)
    {
        try { await f().ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException) { OnError(ex); }
    }

    private void Good(string cmd)
    {
        lock (_fails) { _fails[cmd] = 0; _got.Add(cmd); }
        AfterPoll();
    }

    private void Bad(string cmd)
    {
        bool hold;
        lock (_fails) { _fails[cmd] = _fails.GetValueOrDefault(cmd) + 1; hold = _fails[cmd] >= 3; }
        if (hold && !Has("poll_failed")) Trip("poll_failed", Effect.Hold, "3 polls in a row failed: " + cmd);
    }

    private void AfterPoll()
    {
        bool clean, first;
        lock (_fails)
        {
            clean = _fails.Values.All(v => v == 0);
            first = _got.Contains("get_vitals") && _got.Contains("list_ships") && _got.Contains("get_temperature") && _got.Contains("get_ship_state");
        }
        if (clean) Remove("poll_failed");
        if (clean && _connected && _time.GetUtcNow() - _connectedAt >= TimeSpan.FromSeconds(10)) { Remove("no_events"); Remove("overflow"); }   // connected for a while, not just for a moment
        if (first && Remove("starting")) Fire(WarmAsync);
    }

    private async Task PollVitalsAsync()
    {
        var vt = ReadAsync("get_vitals", null);
        var st = ReadAsync("get_ship_state", null);
        var v = await vt.ConfigureAwait(false);
        var s = await st.ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (s is not null)
        {
            _maxSpeed = Num(s, "max_speed");
            _speed = Num(s, "speed") ?? 0;
            _shipItem = Id(s, "ship_item_id");
            if (_speed > 5) _lastFlying = now;
            if (Bool(s, "berthed") == true) _docked = true;
            Good("get_ship_state");
        }
        else Bad("get_ship_state");
        if (v is null)
        {
            Bad("get_vitals");
            await CheckRespawnAsync().ConfigureAwait(false);
            return;
        }
        _docked = Get(v, "docked_point_id") is not null || Get(v, "berth_host_id") is not null || Bool(s, "berthed") == true;
        if (Bool(v, "warping") == true) _lastFlying = now;
        Good("get_vitals");
        HandleHull(Num(v, "hull_hp"), Num(v, "hull_damage"), now);
        HandleFuel(Num(v, "fuel") is { } inUse ? inUse + (Num(v, "fuel_offline") ?? 0) : null, Num(v, "fuel_burn_per_minute"), now);      // bays switched off for a moment still hold their fuel
        if (_status.Level != SafetyLevel.Clear || _status.Cooling) WatchLaser();
    }

    private void HandleHull(double? hp, double? dmg, DateTimeOffset now)
    {
        if (hp is not > 0 || dmg is null) return;
        var prev = _prevDamage;
        _prevDamage = dmg;
        _hullPct = (int)Math.Round(100 * (1 - dmg.Value / hp.Value));
        if (prev is { } p && dmg - p >= 10 && now - _lastCollision > TimeSpan.FromSeconds(10)) OnAttack("hull damage", _phase != Phase.FollowUp);
        var frac = 1 - dmg.Value / hp.Value;
        if (frac >= _cfg.MinHullFraction) { _hullPending = false; return; }
        if (!_hullPending) { _hullPending = true; _nextVitals = now; return; }       // one bad reading: read again at once
        var growing = prev is { } q && dmg > q;
        Trip("hull_low", Effect.Hold, $"hull {frac:P0}", restart: true, escape: growing, strong: false);
        Alert("hull", $"Hull at {frac:P0}: holding.");
    }

    private void HandleFuel(double? fuel, double? burn, DateTimeOffset now)
    {
        if (fuel is null) return;
        var reserve = Math.Max(_cfg.FuelReserveKg, (burn ?? 0) * _cfg.FuelReserveMinutes);
        if (Has("fuel"))
        {
            if (fuel >= reserve * 1.2) { Remove("fuel"); _fuelPending = false; }
            return;
        }
        if (fuel >= reserve) { _fuelPending = false; return; }
        if (!_fuelPending) { _fuelPending = true; _nextVitals = now; return; }
        if (Set("fuel", Effect.Conserve, $"fuel {fuel:0} kg under reserve {reserve:0} kg") && !_powerOff) _ = RefuelOrTellAsync();
    }

    /// <summary>The tank is the app's own work: the user hears of it only when the hold has nothing to fill it with (user, 2026-12-19).</summary>
    private async Task RefuelOrTellAsync()
    {
        string why = "";
        if (_ship is not null)
            try
            {
                var r = await _ship.RefuelAsync(double.MaxValue, CancellationToken.None).ConfigureAwait(false);
                if (r.Outcome == Jobs.JobOutcome.Done) return;
                why = " Refuelling did not work: " + r.Message + ".";
            }
            catch (Exception e) when (e is not OutOfMemoryException) { why = " Refuelling did not work."; }
        Alert("fuel", "Fuel low: refuel or power down." + why);
    }

    private void WatchLaser()
    {
        if (Interlocked.CompareExchange(ref _watchBusy, 1, 0) != 0) return;
        Fire(async () =>
        {
            try
            {
                foreach (var m in _modules.Where(m => m.Group == "Extractor" && StopIdle(m.Id)))
                {
                    var b = await ReadAsync("get_beam_state", new JsonObject { ["module_id"] = GhostJson.WriteId(m.Id) }).ConfigureAwait(false);
                    if (Bool(b, "firing") == true) await StopModuleAsync(m.Id, "laser watchdog").ConfigureAwait(false);
                }
            }
            finally { Interlocked.Exchange(ref _watchBusy, 0); }
        });
    }

    private async Task PollTempAsync()
    {
        var t = await ReadAsync("get_temperature", null).ConfigureAwait(false);
        if (Num(t, "internal") is not { } k) { Bad("get_temperature"); return; }
        Good("get_temperature");
        if (Has("heat"))
        {
            if (k < _cfg.HeatResumeK) { Remove("heat"); _heatArmed = false; _noShade = false; }
            return;
        }
        if (k >= _cfg.HeatLimitK && !_docked && _speed < 500 && _phase == Phase.None && !await LeapActiveAsync().ConfigureAwait(false))
        {
            // without main power the hull only follows the outside: below the damage point it is safer left off than powered on
            if (Num(t, "external") is { } outside && outside < PowerOffSafeBelowK && k < PowerOffSafeBelowK && await UnpoweredAsync(CancellationToken.None).ConfigureAwait(false)) return;
            StartCooling($"internal {k:0} K");
        }
    }

    /// <summary>Leaping heats the hull on purpose (the hull cools down afterwards): read the Leap module fresh.</summary>
    private async Task<bool> LeapActiveAsync()
    {
        var st = await ReadAsync("get_ship_state", null).ConfigureAwait(false);
        if ((Str(st, "mode_name") ?? "").Contains("leap", StringComparison.OrdinalIgnoreCase) || (Num(st, "speed") ?? 0) >= 500) return true;
        var r = await ReadAsync("list_modules", null).ConfigureAwait(false);
        return Arr(r, "modules").Any(m => string.Equals(Str(m, "type_name"), "Leap", StringComparison.OrdinalIgnoreCase) && Bool(m, "active") == true);
    }

    private async Task PollShipsAsync()
    {
        var ships = await ShipsAsync().ConfigureAwait(false);
        if (ships is null) { Bad("list_ships"); return; }
        Good("list_ships");
        WatchPlayers(ships);
        var hostile = ships.Where(s => s.Hostile).ToList();
        if (hostile.Count == 0) return;
        foreach (var s in hostile) _attackers[s.Id] = 0;
        // during the follow-up only attackers close by, and not within 60 s of the escape, count as a new attack
        var strong = _phase != Phase.FollowUp || (hostile.Any(s => s.Distance is < 50_000) && _time.GetUtcNow() - _followSince > TimeSpan.FromSeconds(60));
        OnAttack(hostile.All(h => h.KnownOnly) ? "a player who was aggressive before is near" : "list_ships", strong);
    }

    // ------------------------------------------------------------------ housekeeping

    private DateTimeOffset _nextPrompt, _nextDead;

    private async Task HouseBodyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            Expire(now);
            if (!_connected && now - _disconnectedSince >= TimeSpan.FromSeconds(10)) { if (Trip("no_events", Effect.Hold, "no event connection")) Emit(new ConnectionLost("The event connection to the game is lost.")); }
            if (_shutdownAt is { } at) CloseForShutdown((at - now).TotalSeconds);
            if (_cfg.MaxSessionMinutes > 0 && now - _sessionStart >= TimeSpan.FromMinutes(_cfg.MaxSessionMinutes) && !Has("max_session") && !Has("max_session_park"))
            {
                Trip("max_session_park", Effect.Hold, "session time reached: parking", restart: true);
                FireFlight(async () =>
                {
                    await ParkRunAsync("max session").ConfigureAwait(false);
                    Trip("max_session", Effect.Stopped, "session time reached", restart: true);
                });
            }
            if (Has("prompt") && now >= _nextPrompt)
            {
                _nextPrompt = now + TimeSpan.FromSeconds(5);
                var p = await ReadAsync("list_prompts", null, ct).ConfigureAwait(false);
                if (p is not null && Arr(p, "prompts").Count == 0) Remove("prompt");
            }
            if (Has("dead") && now >= _nextDead)
            {
                _nextDead = now + TimeSpan.FromSeconds(3);
                await CheckDeadEndedAsync(ct).ConfigureAwait(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
        }
    }

    private void Expire(DateTimeOffset now)
    {
        List<string> gone;
        lock (_lock) gone = _reasons.Values.Where(r => r.ExpiresAt is { } e && e <= now).Select(r => r.Key).ToList();
        foreach (var k in gone)
        {
            if (k == "attack") _attackers.Clear();
            Remove(k);
        }
    }

    private async Task CheckRespawnAsync()
    {
        var r = await ReadAsync("get_respawn_state", null).ConfigureAwait(false);
        if (Str(r, "phase") is { Length: > 0 } ph && ph != "none" && !Has("dead")) MarkDead();
    }

    private async Task CheckDeadEndedAsync(CancellationToken ct)
    {
        var r = await ReadAsync("get_respawn_state", null, ct).ConfigureAwait(false);
        var phase = Str(r, "phase");
        if (phase is null) return;
        if (phase != "none") { _sawRespawn = true; return; }
        var s = await ReadAsync("get_ship_state", null, ct).ConfigureAwait(false);
        if (Bool(s, "in_space") != true) return;
        var id = Id(s, "ship_item_id");
        if (_lostShip is { } lost ? id is not null && id != lost : _sawRespawn)
        {
            _lostShip = null;
            _prevDamage = null;
            Remove("dead");
        }
    }
}
