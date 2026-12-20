using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>Rest (spec 15, user rule 2026-12-17): an idle ship has main power off, because a ship that waits must not burn fuel.</summary>
public sealed partial class Orchestrator
{
    private static readonly TimeSpan IdleFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RestSpacing = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ThreatMemoryForRest = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerifyAfter = TimeSpan.FromSeconds(20);
    private const double RestHullK = 450;
    private const double WakeHullK = 480;
    private const double NpcNearM = 50_000;

    private bool _resting;
    private DateTimeOffset _idleSince = DateTimeOffset.MaxValue;
    private DateTimeOffset _lastRest = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTrouble = DateTimeOffset.MinValue;
    private DateTimeOffset _restSince;

    /// <summary>True while the ship is switched off by our own Rest.</summary>
    public bool IsResting => _resting;

    private static double HullK(WorldSnapshot w) => w.Heat is { } h ? Math.Max(h.InternalK, h.ExternalK) : 0;

    private static string CargoSignature(WorldSnapshot w)
        => string.Join(",", w.Cargo.OrderBy(c => c.TypeId).GroupBy(c => c.TypeId).Select(g => $"{g.Key.ToString(CultureInfo.InvariantCulture)}:{g.Sum(c => c.Quantity).ToString("0.###", CultureInfo.InvariantCulture)}"));

    private bool NpcNear(WorldSnapshot w, TimeSpan memory)
        => w.Ship.Position is { } me && w.Threats.Any(t => t.SolarSystemId == w.Ship.SolarSystemId && (t.Npc || t.Attacked) && w.TakenAt - t.LastSeen < memory
            && Math.Sqrt(Math.Pow(t.Position.X - me.X, 2) + Math.Pow(t.Position.Y - me.Y, 2) + Math.Pow(t.Position.Z - me.Z, 2)) <= NpcNearM);

    // ------------------------------------------------------------------ going to rest

    private async Task RestIfIdleAsync(WorldSnapshot w, SafetyStatus status, bool busy, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_dryRun || _client is null || _resting) return;
        if (busy || AnyRunning() || w.Facilities.Any(f => f.Job is { State: FacilityJobState.Running }))   // a paused job does not make progress: it must not keep the ship awake for ever
        {
            _idleSince = DateTimeOffset.MaxValue;
            return;
        }
        if (_idleSince == DateTimeOffset.MaxValue) _idleSince = now;
        if (now - _idleSince < IdleFor || now - _lastRest < RestSpacing) return;
        if (status.Level != SafetyLevel.Clear || status.Cooling) return;
        if (_safety.PlayerNear) { _feed.Status("Idle, but another player is near: the ship stays on, ready to leave."); return; }
        await RestNowAsync(force: false, ct, w).ConfigureAwait(false);
    }

    /// <summary>Outside temperature below which a ship without power cannot overheat (damage starts at 500 K).</summary>
    private const double OffIsSafeBelowK = 495;
    /// <summary>Above this hull temperature a stopped run does not leave the power on.</summary>
    private const double StopHotAboveK = 440;

    /// <summary>Stop must not leave a hot ship powered with nobody watching: the power alone took it from 471 to 500 K in 95 s.</summary>
    private async Task PowerOffWhenLeftHotAsync()
    {
        if (_client is null || _dryRun || !_config.Approvals.PowerShip) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var w = (await _snapshots.BuildAsync(limit.Token).ConfigureAwait(false)).Snapshot;
            if (w is null || !w.ShipPowered || w.Vitals.Docked || w.Heat is not { } h || h.InternalK < StopHotAboveK || h.ExternalK >= OffIsSafeBelowK) return;
            if (NpcNear(w, ThreatMemoryForRest) || _time.GetUtcNow() - _lastTrouble < ThreatMemoryForRest || (w.Ship.Speed ?? 0) > 500) return;   // a threat, a leap: the person at the keys decides
            var r = await _client.ActAsync("set_ship_power", new JsonObject { ["on"] = false }, new CommandIntent(IntentKind.Safety, "stopped in a hot place: main power off"), limit.Token).ConfigureAwait(false);
            _feed.Info(r.Outcome == GhostOutcome.Ok ? "It is hot here: the ship is switched off so it does not overheat." : "WARNING: it is hot here and the power could not be switched off.");
        }
        catch (Exception e) { _log.Write("note", new JsonObject { ["text"] = "power-off at the stop failed", ["error"] = e.Message }); }
    }

    /// <summary>Park if hot, then switch main power off and check that it really stopped burning. <paramref name="force"/>: key P or the end of the session.</summary>
    private async Task<bool> RestNowAsync(bool force, CancellationToken ct, WorldSnapshot? known = null)
    {
        if (_client is null || _dryRun) return false;
        var now = _time.GetUtcNow();
        _lastRest = now;
        var w = known;
        if (force) await InterruptFlyingAsync("resting").ConfigureAwait(false);     // key P or the end of the session: a flight or a beam ends first
        if (w is null || force)
        {
            var s = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
            w = s.Snapshot;
            if (w is null) return false;
        }
        if (!w.ShipPowered) { _resting = true; _restSince = now; _lastCargoSignature = CargoSignature(w); return true; }
        if (!_config.Approvals.PowerShip) { _feed.Info("Idle, but switching main power off is not approved (approvals.power_ship): the ship stays on."); return false; }
        if (!force && (NpcNear(w, ThreatMemoryForRest) || now - _lastTrouble < ThreatMemoryForRest))
        {
            _feed.Info("Idle, but a threat was near in the last 10 minutes: the ship stays on.");
            return false;
        }

        if (!force && await DangerousNpcNearAsync(ct).ConfigureAwait(false))
        {
            _feed.Info("Idle, but a dangerous NPC ship is near: the ship stays on.");
            return false;
        }

        // first collect every ready job that fits
        foreach (var fac in w.Facilities.Where(x => x.Job is { State: FacilityJobState.Ready }).OrderBy(x => x.ModuleId))
            await _production.CollectAsync(fac.ModuleId, ct).ConfigureAwait(false);

        if (HullK(w) > RestHullK && !w.Vitals.Docked && _pilot is not null)
        {
            _feed.Info($"Hull is {HullK(w).ToString("0", CultureInfo.InvariantCulture)} K: parking in the shade before resting.");
            await _pilot.ParkAsync(ct).ConfigureAwait(false);
            var again = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
            if (again.Snapshot is { } w3) w = w3;
        }
        // without power the hull settles at the outside temperature, so below the damage point off is cooler than on (live 2026-12-19: 471 off, 500 on)
        if (HullK(w) > RestHullK && !w.Vitals.Docked && !(w.Heat is { } heat && heat.ExternalK < OffIsSafeBelowK))
        {
            _feed.Info($"Hull is still above {RestHullK.ToString("0", CultureInfo.InvariantCulture)} K after parking: the ship stays on, parked with its shield.");
            return false;
        }
        if ((w.Ship.Speed ?? 0) > 0.5 && await StandStillAsync(ct).ConfigureAwait(false) is { } still) w = still;
        if ((w.Ship.Speed ?? 0) > 0.5) { _feed.Info("The ship is still moving: it stays on."); return false; }

        _ship.Resting = true;
        double? fuelBefore = w.Vitals.Fuel;
        var reply = await _client.ActAsync("set_ship_power", new JsonObject { ["on"] = false }, new CommandIntent(IntentKind.Safety, "rest: idle ship, main power off"), ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok) { _ship.Resting = false; _feed.Info("Main power could not be switched off: " + (reply.Error?.Message ?? reply.Outcome.ToString())); return false; }

        await Task.Delay(VerifyAfter, _time, ct).ConfigureAwait(false);
        var vitals = await _client.ReadAsync("get_vitals", null, ct).ConfigureAwait(false);
        bool verified = true;
        if (vitals.Outcome == GhostOutcome.Ok && vitals.Result is { ValueKind: JsonValueKind.Object } v)
        {
            if (v.TryGetProperty("power_output", out var po) && po.ValueKind == JsonValueKind.Number && po.GetDouble() != 0) verified = false;
            if (fuelBefore is double fb && v.TryGetProperty("fuel", out var fu) && fu.ValueKind == JsonValueKind.Number && Math.Abs(fu.GetDouble() - fb) > 0.05)
            {
                // burnt between the snapshot and the switch (1.6 kg a minute with the D-Reactor, live 2026-12-20)? Only a fall between two reads with the power off counts
                await Task.Delay(VerifyAfter, _time, ct).ConfigureAwait(false);
                var later = await _client.ReadAsync("get_vitals", null, ct).ConfigureAwait(false);
                verified &= later.Outcome == GhostOutcome.Ok && later.Result is { ValueKind: JsonValueKind.Object } l && l.TryGetProperty("fuel", out var f2) && f2.ValueKind == JsonValueKind.Number
                    && Math.Abs(f2.GetDouble() - fu.GetDouble()) <= 0.05;
            }
        }
        if (!verified) { _feed.Alert("rest-verify", "Main power was switched off, but the ship still burns fuel."); return false; }
        _resting = true;
        _restSince = _time.GetUtcNow();
        _lastCargoSignature = CargoSignature(w);
        _feed.Info("Resting: main power is off, no fuel is used.");
        Emit(new WentIdle(IdleReason()));
        return true;
    }

    /// <summary>A live look: the stored threats hold only what a flight has met. Peaceful NPC kinds do not count (spec 23), and no answer counts as near.</summary>
    private async Task<bool> DangerousNpcNearAsync(CancellationToken ct)
    {
        var r = await _client!.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || ShipReader.Read(r.Result, _tribe, _npcTypes) is not { } seen) return true;
        return seen.Any(s => (s.NpcThreat && !s.Tolerated || s.Kind == ShipKind.Npc && s.Hostile) && s.DistanceM <= NpcNearM);
    }

    /// <summary>Sends stop and waits until the ship stands still, 60 s at most. Returns the fresh snapshot.</summary>
    private async Task<WorldSnapshot?> StandStillAsync(CancellationToken ct)
    {
        await _client!.ActAsync("stop", null, new CommandIntent(IntentKind.Safety, "rest: stand still first"), ct).ConfigureAwait(false);
        WorldSnapshot? last = null;
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _time, ct).ConfigureAwait(false);
            if ((await _snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot is not { } now) continue;
            last = now;
            if ((now.Ship.Speed ?? 0) <= 0.5) break;
        }
        return last;
    }

    // ------------------------------------------------------------------ waking up

    private bool ShouldWake(WorldSnapshot w, SafetyStatus status)
    {
        if (w.ShipPowered) { _resting = false; _ship.Resting = false; return false; }   // the user switched it on: nothing to wake
        if (_userAnswered || _safety.PlayerNear) return true;
        if (status.Level != SafetyLevel.Clear || status.Cooling) return true;
        if (HullK(w) > WakeHullK) return true;
        if (NpcNear(w, ThreatMemoryForRest)) return true;
        if (CargoSignature(w) != _lastCargoSignature) return true;
        var now = _time.GetUtcNow();
        if (_backoff.Values.Any(b => b.Until != DateTimeOffset.MinValue && b.Until <= now && b.Until > _restSince)) return true;   // a back-off ended: work may be possible
        return false;
    }

    private async Task WakeUpAsync(WorldSnapshot w, CancellationToken ct)
    {
        _feed.Info("Waking up: main power on.");
        Emit(new WentActive("Working again: " + WakeReason(w) + (_tierId is null ? "." : " (tier " + _tierId + ").")));
        _ship.Resting = false;
        var ids = w.Facilities.Select(f => f.ModuleId).ToList();
        var rep = await _ship.EnsurePowerAsync(ids, ct).ConfigureAwait(false);
        if (rep.Outcome != JobOutcome.Done) _feed.Info("Power: " + rep.Message);
        _resting = false;
        _idleSince = DateTimeOffset.MaxValue;
        _lastRest = _time.GetUtcNow();
    }
}
