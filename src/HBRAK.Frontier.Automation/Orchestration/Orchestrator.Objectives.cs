using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>The game's objectives as part of the tier work, and healing the pilot.</summary>
public sealed partial class Orchestrator
{
    private static readonly TimeSpan ObjectivesEvery = TimeSpan.FromSeconds(60), TickTime = TimeSpan.FromSeconds(90), HealEvery = TimeSpan.FromMinutes(5);
    private const double HealBelow = 96;
    private GameObjectives _objectives = GameObjectives.None;
    private DateTimeOffset _nextObjectives, _nextHeal;
    private readonly Dictionary<string, DateTimeOffset> _doneSince = new(StringComparer.Ordinal);
    private readonly HashSet<string> _objectiveTold = new(StringComparer.Ordinal);

    private async Task RefreshObjectivesAsync(CancellationToken ct)
    {
        if (_client is null || _time.GetUtcNow() < _nextObjectives) return;
        _nextObjectives = _time.GetUtcNow() + ObjectivesEvery;
        if (await ObjectiveReader.ReadAsync(_client, ct).ConfigureAwait(false) is not { } now) return;
        if (_objectives.Total > 0 && now.Done > _objectives.Done) _feed.Info($"Game objectives: {now.Done} of {now.Total} done.");
        _objectives = now;
    }

    /// <summary>The tier with the objectives in it; a queue without auto mode works for the user's jobs only.</summary>
    private TierResult EvaluateTier(TierInput input) => ObjectiveGuide.Evaluate(input, Mode == RunMode.Auto || Queue is null ? _objectives : GameObjectives.None);

    private void WorkOnObjectives(WorldSnapshot w, SafetyStatus status)
    {
        if (_client is null || _dryRun || _manualGet is not null || !(Mode == RunMode.Auto || Queue is null) || status.Level != SafetyLevel.Clear) return;
        foreach (var o in _objectives.Open)
        {
            string key = "objective:" + o.Key;
            if (IsRunningKey(key) || InBackoff(key)) continue;
            switch (ObjectiveGuide.ActOf(o))
            {
                case ObjectiveAct.Refuel:
                    var fuel = w.Cargo.Where(c => c.IsFuel).OrderByDescending(c => c.Quantity).FirstOrDefault();
                    if (fuel is not null && w.Vitals.Fuel is { } have && w.Vitals.FuelCapacity is { } room && room - have >= 1)
                        LaunchPlain(key, () => ActOnObjectiveAsync(o, "refuel", new JsonObject { ["type_id"] = fuel.TypeId, ["amount"] = (long)Math.Floor(Math.Min(room - have, fuel.Quantity)) }, "refuelled from the hold"));
                    break;
                case ObjectiveAct.Acknowledge:
                    LaunchPlain(key, () => ActOnObjectiveAsync(o, "skip_objective", new JsonObject { ["key"] = o.Key }, "read and continued"));
                    break;
                case ObjectiveAct.Hop when _pilot is { HopsLanded: > 0 }:
                case ObjectiveAct.SiteCast when _pilot is { SiteCastsLanded: > 0 }:
                    // really done, but the game does not tick a cast that an app plotted (live 2026-12-19): after a while it is ticked by hand
                    if (!_doneSince.TryGetValue(o.Key, out var since)) _doneSince[o.Key] = _time.GetUtcNow();
                    else if (_time.GetUtcNow() - since >= TickTime)
                        LaunchPlain(key, () => ActOnObjectiveAsync(o, "skip_objective", new JsonObject { ["key"] = o.Key }, "the cast was made; the game did not tick it by itself"));
                    break;
                case ObjectiveAct.Hop or ObjectiveAct.SiteCast when !IsFlying() && !_fittingWaits && !status.Cooling && w.CanCast == true && _config.Travel.AllowCast && _pilot is not null
                    && (w.Vitals.Fuel ?? 0) >= _config.Safety.FuelReserveKg + 200:
                    var site = ObjectiveGuide.ActOf(o) == ObjectiveAct.SiteCast;
                    _feed.Info($"Objective \"{o.Title}\": making the cast.");
                    Launch(key, true, null, async ct =>
                    {
                        TravelResult r;
                        if (site)
                        {
                            var to = (await _pilot.FindScoutSitesAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.Kelvin < 400);
                            r = to is null ? new TravelResult(false, "no_site", "no cool site is known") : await _pilot.CastToSiteAsync(to.Id, ct).ConfigureAwait(false);
                        }
                        else if (w.Ship.Position is { } here) r = await _pilot.GoAsync(new Vec3(here.X, here.Y, here.Z + 2 * _config.Travel.HopAboveM), 2_000, new CommandIntent(IntentKind.Travel, "objective hop"), ct).ConfigureAwait(false);
                        else r = new TravelResult(false, "no_position", "the position is not known");
                        if (!r.Arrived) { _feed.Info($"Objective \"{o.Title}\" did not work: {r.Message}."); _backoff[key] = new Backoff(0, _time.GetUtcNow() + TimeSpan.FromMinutes(10), false); }
                        _nextObjectives = _time.GetUtcNow();
                    });
                    break;
                case ObjectiveAct.None when !ObjectiveGuide.Understood(o, w) && _objectiveTold.Add(o.Key):
                    _feed.Alert("objective-" + o.Key, $"The game objective \"{o.Title}\" needs you: {string.Join("; ", o.Tasks.Where(t => !t.Done).Select(t => t.Title).Take(4))}.");
                    break;
            }
        }
    }

    private async Task ActOnObjectiveAsync(OpenObjective o, string command, JsonObject args, string what)
    {
        var r = await _client!.ActAsync(command, args, new CommandIntent(IntentKind.Safety, "objective " + o.Key), _jobsCts.Token).ConfigureAwait(false);
        if (r.Outcome == GhostOutcome.Ok) _feed.Info($"Objective \"{o.Title}\": {what}.");
        else { _feed.Info($"Objective \"{o.Title}\" did not work: {r.Error?.Message ?? r.Outcome.ToString()}"); _backoff["objective:" + o.Key] = new Backoff(0, _time.GetUtcNow() + TimeSpan.FromMinutes(10), false); }
        _nextObjectives = _time.GetUtcNow() + TimeSpan.FromSeconds(5);
        Wake();
    }

    private const double RepairBelow = 0.97, RepairDone = 0.995, RepairStartCharge = 0.6, RepairStopCharge = 0.3;
    private long? _repairing;

    /// <summary>Runs the Section Repair Unit while the hull is damaged, nobody attacks and the capacitor allows it (30 MJ per 300 HP; the Leap must stay ready).</summary>
    private async Task RepairAsync(WorldSnapshot w, SafetyStatus status, CancellationToken ct)
    {
        if (_client is null || _dryRun || w.Vitals.HullHp is not > 0) return;
        double hull = 1 - (w.Vitals.HullDamage ?? 0) / w.Vitals.HullHp.Value;
        double charge = w.Vitals.Capacitor is { } c && w.Vitals.CapacitorCapacity is > 0 ? c / w.Vitals.CapacitorCapacity.Value : 0;
        if (_repairing is { } on)
        {
            if (hull < RepairDone && charge >= RepairStopCharge && status.Level == SafetyLevel.Clear && w.ShipPowered) return;
            await _client.ActAsync("deactivate_module", new JsonObject { ["module_id"] = GhostJson.WriteId(on) }, new CommandIntent(IntentKind.Safety, "repair unit off"), ct).ConfigureAwait(false);
            _repairing = null;
            if (hull >= RepairDone) _feed.Info("The hull is repaired.");
            return;
        }
        if (hull >= RepairBelow || charge < RepairStartCharge || status.Level != SafetyLevel.Clear || _safety.PlayerNear || !w.ShipPowered) return;
        if (w.Modules.FirstOrDefault(m => m.TypeId == SnapshotLiveFacts.RepairUnitTypeId && m.Online) is not { } unit) return;
        var r = await _client.ActAsync("activate_module", new JsonObject { ["module_id"] = GhostJson.WriteId(unit.ModuleId) }, new CommandIntent(IntentKind.Safety, "mend the hull"), ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok) return;
        _repairing = unit.ModuleId;
        _feed.Info($"Repairing the hull ({hull:P0}).");
    }

    /// <summary>One Homeostatic Inoculation when the pilot was injured and nothing injures them now.</summary>
    private async Task HealAsync(WorldSnapshot w, CancellationToken ct)
    {
        if (_client is null || _dryRun || _time.GetUtcNow() < _nextHeal) return;
        _nextHeal = _time.GetUtcNow() + HealEvery;
        var dose = w.Cargo.FirstOrDefault(c => c.Name == "Homeostatic Inoculation" && c.Quantity >= 1);
        if (dose is null) return;
        var r = await _client.ReadAsync("get_shell_status", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || r.Result is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("vitality", out var v) || v.ValueKind != JsonValueKind.Number || v.GetDouble() >= HealBelow) return;
        if (s.TryGetProperty("effects", out var effects) && effects.ValueKind == JsonValueKind.Array
            && effects.EnumerateArray().Any(e => e.TryGetProperty("triggered", out var t) && t.ValueKind == JsonValueKind.True)) return;
        var used = await _client.ActAsync("use_item", new JsonObject { ["item_id"] = GhostJson.WriteId(dose.ItemId) }, new CommandIntent(IntentKind.Safety, "heal the pilot"), ct).ConfigureAwait(false);
        _feed.Info(used.Outcome == GhostOutcome.Ok ? $"The pilot was at {v.GetDouble():0} of 100: used a Homeostatic Inoculation." : "The inoculation could not be used: " + (used.Error?.Message ?? used.Outcome.ToString()));
    }
}
