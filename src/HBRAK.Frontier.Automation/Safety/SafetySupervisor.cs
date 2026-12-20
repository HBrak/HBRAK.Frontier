using HBRAK.Frontier.Automation.Orchestration;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Ghost.Transport;
using static HBRAK.Frontier.Automation.Safety.SafetyJson;

namespace HBRAK.Frontier.Automation.Safety;

/// <summary>
/// Watches for danger independently of all jobs (spec 13). The gate is always closed first (the status is published under the lock before any reaction starts);
/// then jobs are interrupted, the stop actions sent and, for an attack, the escape started, all in parallel. Nothing here fires a weapon or answers a prompt.
/// </summary>
public sealed partial class SafetySupervisor : ISafetySupervisor
{
    private enum Effect { Hold, Stopped, Conserve, Cooling }
    private enum Phase { None, Waiting, Leaping, FollowUp }
    private sealed record Reason(string Key, Effect Effect, string Text, DateTimeOffset? ExpiresAt, bool Restart);

    private readonly IGhostClient _client;
    private readonly Func<CancellationToken, IAsyncEnumerable<GhostEvent>> _events;
    private readonly AutomationConfig _config;
    private readonly SafetyConfig _cfg;
    private readonly TimeProvider _time;
    private readonly IRunLog _log;
    private readonly IPilot? _pilot;
    private readonly IPlacesStore? _places;
    /// <summary>Where the own base stands in a system, or null.</summary>
    public Func<int, Vec3?>? CoolPlace { get; set; }
    private readonly IShipServices? _ship;
    private readonly ISnapshotBuilder? _snapshots;
    private readonly IControlLease? _lease;
    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;
    private readonly HashSet<string> _fuelGoals = new(StringComparer.Ordinal);

    private readonly object _lock = new();
    private readonly Dictionary<string, Reason> _reasons = new();
    private readonly List<IInterruptible> _jobs = new();
    private volatile SafetyStatus _status;
    private volatile bool _noShade;
    private volatile bool _takenOver;
    private int _ownFlight;

    public event Action<SafetyStatus>? Changed;

    public SafetySupervisor(IGhostClient client, IGhostTransport transport, AutomationConfig config, TimeProvider time, IRunLog log,
        IPilot? pilot = null, IControlLease? lease = null, IPlacesStore? places = null, IShipServices? ship = null, ISnapshotBuilder? snapshots = null, ITribeRoster? tribe = null, INpcTypes? npcTypes = null)
        : this(client, transport.EventsAsync, config, time, log, pilot, lease, places, ship, snapshots, tribe, npcTypes) { }

    public SafetySupervisor(IGhostClient client, Func<CancellationToken, IAsyncEnumerable<GhostEvent>> events, AutomationConfig config, TimeProvider time, IRunLog log,
        IPilot? pilot = null, IControlLease? lease = null, IPlacesStore? places = null, IShipServices? ship = null, ISnapshotBuilder? snapshots = null, ITribeRoster? tribe = null, INpcTypes? npcTypes = null)
    {
        _tribe = tribe;
        _npcTypes = npcTypes;
        _ship = ship;
        _snapshots = snapshots;
        _client = client;
        _events = events;
        _config = config;
        _cfg = config.Safety;
        _time = time;
        _log = log;
        _pilot = pilot;
        _places = places;
        foreach (var u in config.Upkeep) if (u.Goal.Measure == StockMeasure.TankAndCargo) _fuelGoals.Add(u.Goal.Id);
        foreach (var t in config.Tiers) foreach (var g in t.Stock) if (g.Measure == StockMeasure.TankAndCargo) _fuelGoals.Add(g.Id);
        var now = time.GetUtcNow();
        _reasons["starting"] = new Reason("starting", Effect.Hold, "starting", null, false);
        _status = new SafetyStatus(SafetyLevel.Hold, false, false, ["starting"], now);
        _disconnectedSince = now;
        _lease = lease;
        if (lease is not null) lease.Lost += why =>
        {
            Trip("lease_lost", Effect.Hold, "control lease lost: " + Clean(why, 80), restart: true);
            Fire(KeepClaimingAsync);
        };
    }

    public SafetyStatus Status => _status;

    // ------------------------------------------------------------------ gate

    public bool Allows(CommandIntent intent, out string reason)
    {
        var s = _status;
        var k = intent.Kind;
        reason = "";
        if (k == IntentKind.Safety) return true;
        var fuel = (k is IntentKind.Production or IntentKind.Mining or IntentKind.Travel) && intent.GoalId is { } g && _fuelGoals.Contains(g);
        bool ok;
        if (s.Level == SafetyLevel.Stopped) ok = false;
        else if (s.Level == SafetyLevel.Hold)
        {
            ok = k is IntentKind.User or IntentKind.Recovery || (k == IntentKind.Production && (!s.Conserve || fuel));
        }
        else
        {
            ok = true;
            if (s.Conserve) ok &= k == IntentKind.User || fuel;
            if (s.Cooling) ok &= k is IntentKind.User or IntentKind.Production or IntentKind.Build;
            if (s.Cooling && _noShade) ok &= k == IntentKind.User;
        }
        if (!ok) reason = $"safety {s.Level}{(s.Conserve ? " + conserve" : "")}{(s.Cooling ? " + cooling" : "")}: {string.Join("; ", s.Reasons)}";
        return ok;
    }

    // ------------------------------------------------------------------ reasons

    private bool Set(string key, Effect effect, string text, TimeSpan? ttl = null, bool restart = false)
    {
        bool isNew;
        SafetyStatus? changed;
        lock (_lock)
        {
            isNew = !_reasons.ContainsKey(key);
            _reasons[key] = new Reason(key, effect, text, ttl is { } t ? _time.GetUtcNow() + t : null, restart);
            changed = Publish();
        }
        if (changed is not null) Raise(changed, (isNew ? "+" : "~") + key);
        return isNew;
    }

    private bool Remove(string key)
    {
        SafetyStatus? changed;
        lock (_lock)
        {
            if (!_reasons.Remove(key)) return false;
            changed = Publish();
        }
        if (changed is not null) Raise(changed, "-" + key);
        return true;
    }

    private bool Has(string key) { lock (_lock) return _reasons.ContainsKey(key); }

    /// <summary>Recomputes the status under the lock; returns it when something visible changed.</summary>
    private SafetyStatus? Publish()
    {
        var level = SafetyLevel.Clear;
        bool conserve = false, cooling = false;
        foreach (var r in _reasons.Values)
        {
            if (r.Effect == Effect.Stopped) level = SafetyLevel.Stopped;
            else if (r.Effect == Effect.Hold && level == SafetyLevel.Clear) level = SafetyLevel.Hold;
            else if (r.Effect == Effect.Conserve) conserve = true;
            else if (r.Effect == Effect.Cooling) cooling = true;
        }
        var texts = _reasons.Values.OrderByDescending(r => r.Effect == Effect.Stopped).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Text).ToList();
        var old = _status;
        var sameFlags = old.Level == level && old.Conserve == conserve && old.Cooling == cooling;
        if (sameFlags && old.Reasons.SequenceEqual(texts)) return null;
        _status = new SafetyStatus(level, conserve, cooling, texts, sameFlags ? old.Since : _time.GetUtcNow());
        return _status;
    }

    private void Raise(SafetyStatus s, string trigger)
    {
        try
        {
            _log.Write("safety", new JsonObject
            {
                ["trigger"] = trigger, ["level"] = s.Level.ToString(), ["conserve"] = s.Conserve, ["cooling"] = s.Cooling,
                ["reasons"] = new JsonArray(s.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray())
            });
        }
        catch { /* the log never throws, and neither do we */ }
        try { Changed?.Invoke(s); } catch { /* a listener must not break the supervisor */ }
    }

    /// <summary>Adds a reason; a new Hold or Stopped closes the gate first (done by Set), then the reaction runs.</summary>
    private bool Trip(string key, Effect effect, string text, TimeSpan? ttl = null, bool restart = false, bool escape = false, bool strong = true)
    {
        // Set wakes the orchestrator, which ends the run on Stopped: the flight that starts right after it must be visible in SafetyFlight already
        var coming = escape ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        if (coming is not null) lock (_flights) _flights.Add(coming.Task);
        bool isNew, started;
        try
        {
            isNew = Set(key, effect, text, ttl, restart);
            started = escape && RequestEscape(key, strong, effect == Effect.Stopped);
        }
        finally
        {
            if (coming is not null) { lock (_flights) _flights.Remove(coming.Task); coming.TrySetResult(); }
        }
        if (isNew && !started && effect is Effect.Hold or Effect.Stopped) Fire(() => CloseAsync(effect == Effect.Stopped, key));
        return isNew;
    }

    private void OnError(Exception ex)
    {
        try { _log.Write("note", new JsonObject { ["text"] = "safety supervisor exception", ["error"] = ex.GetType().Name + ": " + ex.Message }); } catch { }
        Trip("error", Effect.Hold, "internal error, holding", TimeSpan.FromSeconds(30));
    }

    // ---- background work: tied to the run, flights tracked so the orchestrator can wait for them
    private CancellationTokenSource _bg = new();
    private CancellationTokenSource _flightCts = new();
    private readonly List<Task> _flights = new();
    private CancellationToken BgToken => _bg.Token;
    /// <summary>Cancelled by TakeOver and when the run ends; a new one after R.</summary>
    private CancellationToken FlightToken => _flightCts.Token;

    public Task SafetyFlight
    {
        get
        {
            Task[] t;
            lock (_flights) t = _flights.ToArray();
            return t.Length == 0 ? Task.CompletedTask : Task.WhenAll(t);
        }
    }

    /// <summary>Like <see cref="Fire"/>, but the task counts as a safety flight until it ends.</summary>
    private void FireFlight(Func<Task> work)
    {
        lock (_flights)
        {
            var box = new Task?[1];
            var t = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { OnError(ex); }
                finally { lock (_flights) _flights.Remove(box[0]!); }
            });
            box[0] = t;
            _flights.Add(t);
        }
    }

    private void Fire(Func<Task> work) =>
        _ = Task.Run(async () =>
        {
            try { await work().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { OnError(ex); }
        });

    // ------------------------------------------------------------------ jobs

    public void Register(IInterruptible job) { lock (_lock) if (!_jobs.Contains(job)) _jobs.Add(job); }

    public void Unregister(IInterruptible job) { lock (_lock) _jobs.Remove(job); }

    private bool OwnFlight => _phase != Phase.None || Volatile.Read(ref _ownFlight) > 0;

    /// <summary>Gate is already closed. Interrupts jobs and sends the stop actions in parallel; neither waits for the other.</summary>
    private Task CloseAsync(bool all, string why)
    {
        var own = OwnFlight;
        lock (_stopLock) _stopFailed.Clear();
        var jobs = Task.Run(() => InterruptJobsAsync(all, why, own));
        var stops = Task.Run(() => StopActionsAsync(!own, why));
        return Task.WhenAll(Guard(jobs), Guard(stops));
    }

    private async Task Guard(Task t)
    {
        try { await t.ConfigureAwait(false); } catch (Exception ex) { OnError(ex); }
    }

    private async Task InterruptJobsAsync(bool all, string why, bool excludePilot)
    {
        IInterruptible[] jobs;
        lock (_lock) jobs = _jobs.ToArray();
        var tasks = new List<Task>();
        foreach (var j in jobs)
        {
            if (excludePilot && _pilot is not null && ReferenceEquals(j, _pilot)) continue;
            if (!all && j.Kind is not (IntentKind.Mining or IntentKind.Travel)) continue;
            tasks.Add(InterruptOneAsync(j, why));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>A job that ignores the interrupt is abandoned after 15 s; the gate is closed anyway.</summary>
    private async Task InterruptOneAsync(IInterruptible job, string why)
    {
        try
        {
            var work = Task.Run(() => job.InterruptAsync("safety: " + why));
            var timeout = Task.Delay(TimeSpan.FromSeconds(15), _time);
            if (await Task.WhenAny(work, timeout).ConfigureAwait(false) == work) await work.ConfigureAwait(false);
            else _log.Write("note", new JsonObject { ["text"] = "job ignored the interrupt", ["job"] = job.Name });
        }
        catch (Exception ex) { _log.Write("note", new JsonObject { ["text"] = "job interrupt failed", ["job"] = job.Name, ["error"] = ex.Message }); }
    }

    // ------------------------------------------------------------------ user keys

    public async Task StopByUserAsync()
    {
        Set("user_stop", Effect.Stopped, "stopped by the user", restart: true);
        var work = CloseAsync(true, "user stop");
        await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(15), _time)).ConfigureAwait(false);
    }

    public void TakeOver()
    {
        _takenOver = true;
        Set("takeover", Effect.Hold, "the user flies", restart: true);
        try { _pilot?.ReleaseLeap(); } catch (Exception ex) { OnError(ex); }
        try { _flightCts.Cancel(); } catch (ObjectDisposedException) { }     // escape, cool-down and park end; none starts again before R
        CancelEscape();
        // the pilot and every mining or travel job stop too (the pilot is interrupted although a safety flight just ended)
        Fire(async () => { await InterruptJobsAsync(false, "takeover", false).ConfigureAwait(false); await StopActionsAsync(false, "takeover").ConfigureAwait(false); });
    }

    public bool Flee()
    {
        if (_takenOver) Resume();          // the user asks the app to fly: it takes the controls back
        _noEscapeUntil = default;
        Set("attack", Effect.Hold, "the user pressed Flee", TimeSpan.FromSeconds(120));
        return RequestEscape(PanicSource, true, true);
    }

    public void Resume()
    {
        _takenOver = false;
        _attacks = 0;
        _sessionStart = _time.GetUtcNow();
        var old = _flightCts;
        _flightCts = CancellationTokenSource.CreateLinkedTokenSource(_bg.Token);
        try { old.Dispose(); } catch (ObjectDisposedException) { }
        SafetyStatus? changed;
        lock (_lock)
        {
            foreach (var k in _reasons.Values.Where(r => r.Restart && r.Key != "lease_lost").Select(r => r.Key).ToList()) _reasons.Remove(k);
            changed = Publish();
        }
        if (changed is not null) Raise(changed, "resume");
        if (Has("lease_lost")) Fire(ReclaimLeaseAsync);
    }

    /// <summary>After a hang of the game client the claim is gone and the ship could not flee (live 2026-12-19): claim again by itself. The game refuses while another program
    /// holds control, so nothing is taken from anybody; while the user flies it waits.</summary>
    private async Task KeepClaimingAsync()
    {
        while (_lease is not null && Has("lease_lost"))
        {
            await Task.Delay(TimeSpan.FromSeconds(5), _time, _bg.Token).ConfigureAwait(false);
            if (_takenOver) continue;
            try { if (_lease.IsHeld || await _lease.ClaimAsync(_bg.Token).ConfigureAwait(false)) { Remove("lease_lost"); return; } }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.Write("note", new JsonObject { ["text"] = "lease claim failed", ["error"] = ex.Message }); }
        }
    }

    /// <summary>R after a lost lease claims it again; the reason goes only when that worked.</summary>
    private async Task ReclaimLeaseAsync()
    {
        var ok = false;
        if (_lease is not null)
        {
            try { ok = _lease.IsHeld || await _lease.ClaimAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.Write("note", new JsonObject { ["text"] = "lease claim failed", ["error"] = ex.Message }); }
        }
        if (ok) Remove("lease_lost");
        else Alert("lease", "Control of the game could not be claimed again. Check that the game is running and the pairing is valid, then press R.");
    }

    // ------------------------------------------------------------------ helpers for commands

    private static CommandIntent SafetyIntent(string why) => new(IntentKind.Safety, why, null, CallPriority.Safety);

    private async Task<GhostReply?> ActAsync(string cmd, JsonObject? args, string why)
    {
        try { return await _client.ActAsync(cmd, args, SafetyIntent(why), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Write("note", new JsonObject { ["text"] = "act threw", ["command"] = cmd, ["error"] = ex.Message });
            return null;
        }
    }

    /// <summary>Result of a read: null when the read failed.</summary>
    private async Task<JsonElement?> ReadAsync(string cmd, JsonObject? args, CancellationToken ct = default)
    {
        try
        {
            var r = await _client.ReadAsync(cmd, args, ct, CallPriority.Safety).ConfigureAwait(false);
            return r is { Outcome: GhostOutcome.Ok, Result: { } res } ? res : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static readonly HashSet<string> StopSuccess = new() { "notfiring", "notactive", "notcasting" };

    /// <summary>Up to 5 tries 2 s apart; not_firing, not_active and NotCasting count as done. Then one alert.</summary>
    private async Task<bool> RetryAsync(string cmd, JsonObject? args, string why, string label)
    {
        for (var i = 0; i < 5; i++)
        {
            var r = await ActAsync(cmd, args, why).ConfigureAwait(false);
            if (r is { Outcome: GhostOutcome.Ok }) return true;
            if (r?.Error is not null && StopSuccess.Contains(Norm(Code(r)))) return true;
            if (i < 4) { try { await Task.Delay(TimeSpan.FromSeconds(2), _time, BgToken).ConfigureAwait(false); } catch (OperationCanceledException) { return false; } }
        }
        Alert("stop:" + label, $"Could not confirm: {label}. Please act by hand.");
        return false;
    }

    private async Task StopActionsAsync(bool flight, string why)
    {
        if (_modules.Count == 0) await RefreshModulesAsync().ConfigureAwait(false);
        var tasks = new List<Task>();
        foreach (var m in _modules.Where(m => m.Group == "Extractor"))
            tasks.Add(StopModuleAsync(m.Id, why));
        tasks.Add(CastAbortAsync(why));
        if (flight)
        {
            try { _pilot?.ReleaseLeap(); } catch (Exception ex) { OnError(ex); }
            if (_maxSpeed is null or > 0) tasks.Add(RetryAsync("stop", null, why, "stop the ship"));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private readonly object _stopLock = new();
    private readonly HashSet<long> _stopBusy = new(), _stopFailed = new();

    /// <summary>One retry chain per laser at a time; after five failures the watchdog leaves it alone until the next level change.</summary>
    private async Task StopModuleAsync(long id, string why)
    {
        lock (_stopLock) { if (!_stopBusy.Add(id)) return; }
        try
        {
            var ok = await RetryAsync("stop_mining", new JsonObject { ["module_id"] = GhostJson.WriteId(id) }, why, "stop mining").ConfigureAwait(false);
            lock (_stopLock) if (!ok) _stopFailed.Add(id);
        }
        finally { lock (_stopLock) _stopBusy.Remove(id); }
    }

    private bool StopIdle(long id) { lock (_stopLock) return !_stopBusy.Contains(id) && !_stopFailed.Contains(id); }

    private async Task CastAbortAsync(string why)
    {
        var cast = await ReadAsync("get_cast_status", null).ConfigureAwait(false);
        if (cast is not null && Bool(cast, "charging") != true) return;
        await RetryAsync("cast_abort", null, why, "abort the cast").ConfigureAwait(false);
    }

    private sealed record Module(long Id, string Type, string Group);
    private volatile IReadOnlyList<Module> _modules = [];
    private volatile bool _powerOff;

    private async Task RefreshModulesAsync()
    {
        var r = await ReadAsync("list_modules", null).ConfigureAwait(false);
        if (r is null) return;
        _powerOff = Arr(r, "modules").Any(m => (Str(m, "offline_reason") ?? "").Contains("Main power is off", StringComparison.OrdinalIgnoreCase));
        _modules = Arr(r, "modules").Select(m => (Id: Id(m, "module_id"), T: Str(m, "type_name") ?? "", G: Str(m, "group_name") ?? ""))
            .Where(m => m.Id is not null).Select(m => new Module(m.Id!.Value, m.T, m.G)).ToList();
    }

    /// <summary>Main power off (a resting ship, 15) is no fault. Before the first flight command of a safety action the ship is powered on; false = could not.</summary>
    /// <summary>True when the ship is known to be unpowered. Read fresh (list_modules says "Main power is off", list_abilities says ship_powered false).</summary>
    /// <summary>True when the ship is unpowered: one fresh list_modules ("Main power is off"). A failed read counts as powered, so the Leap is never held back by a read.</summary>
    private async Task<bool> UnpoweredAsync(CancellationToken ct)
    {
        var mods = await ReadAsync("list_modules", null, ct).ConfigureAwait(false);
        var off = mods is not null && Arr(mods, "modules").Any(m => (Str(m, "offline_reason") ?? "").Contains("Main power is off", StringComparison.OrdinalIgnoreCase));
        if (mods is not null) _powerOff = off;
        return off;
    }

    private async Task<bool> EnsurePoweredAsync(CancellationToken ct)
    {
        if (!await UnpoweredAsync(ct).ConfigureAwait(false)) return true;
        string? why = null;
        if (_ship is not null)
        {
            _ship.Resting = false;      // danger overrules the rest
            var r = await _ship.EnsurePowerAsync([], ct).ConfigureAwait(false);
            if (!await UnpoweredAsync(ct).ConfigureAwait(false)) return true;
            why = r.Message;
        }
        // IShipServices did not get it done (or there is none): the one command that matters, with Safety intent
        await ActAsync("set_ship_power", new JsonObject { ["on"] = true }, "power for escape").ConfigureAwait(false);
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), _time, ct).ConfigureAwait(false);
            if (!await UnpoweredAsync(ct).ConfigureAwait(false)) return true;
        }
        Alert("power", "Could not switch the ship's power on" + (why is null ? "." : ": " + why));
        return false;
    }

    /// <summary>The policy knows the Leap and the remedies only from the latest snapshot: keep it fresh. Reads only; it never moves or stops the ship.</summary>
    private async Task WarmAsync()
    {
        try
        {
            if (_snapshots is not null) await _snapshots.BuildAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { OnError(ex); }
    }

    private readonly Dictionary<string, DateTimeOffset> _alertAt = new();
    private readonly Queue<DateTimeOffset> _alertTimes = new();

    /// <summary>Logged, shown (Changed carries the reasons) and sent with notify_player; same key at most every 20 s, at most 10 a minute.</summary>
    private void Alert(string key, string text)
    {
        text = Clean(text, 480);
        var now = _time.GetUtcNow();
        lock (_alertAt)
        {
            if (_alertAt.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(20)) return;
            _alertAt[key] = now;
            while (_alertTimes.Count > 0 && now - _alertTimes.Peek() > TimeSpan.FromMinutes(1)) _alertTimes.Dequeue();
            if (_alertTimes.Count >= 10) return;
            _alertTimes.Enqueue(now);
        }
        try { _log.Write("safety", new JsonObject { ["trigger"] = "alert", ["text"] = text }); } catch { }
        if (key is "hotoff" or "coolcast" or "power" or "lease" or "fuel" or "slow" or "hull") Emit(new SafetyNote(text));
        Fire(async () => await ActAsync("notify_player", new JsonObject { ["text"] = text }, "alert").ConfigureAwait(false));
    }
}
