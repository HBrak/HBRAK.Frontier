using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>What a search is for: a description for the user, the key the ring is saved under, and the test that says it is over.</summary>
public sealed record SearchGoal(string Description, string WantedKey, Func<WorldSnapshot, bool> IsDone, bool QuietCheck);

/// <summary>The growing search of spec 23, part C: leads, rings around home, a look before going in, fuel as the only limit.</summary>
public sealed partial class SourceSearch
{
    private static readonly HashSet<string> NotSafeCodes = new(StringComparer.Ordinal) { "busy_at_destination", "unsafe", "threat_at_destination", "avoided", "route_blocked", "destination_blocked" };
    private static readonly HashSet<string> CannotReachCodes = new(StringComparer.Ordinal) { "arrival_low", "cast_missed", "no_way", "hull_near", "leap_blocked", "not_aligned", "fly_timeout", "fly_ended", "too_many_legs", "no_shade", "align_timeout" };
    private const double LookDistanceM = 30_000;
    private const double NearM = 50_000;
    private const double HotK = 450;
    private const double FuelFloorKg = 500;
    private static readonly TimeSpan Reusable = TimeSpan.FromHours(24);
    private static readonly TimeSpan AttackPause = TimeSpan.FromMinutes(30);

    private readonly IPilot _pilot;
    private readonly IGhostClient _client;
    private readonly ISnapshotBuilder _snapshots;
    private readonly ISurroundingsScanner _scanner;
    private readonly IPlacesStore _places;
    private readonly IAssetBook _assets;
    private readonly IMiningJob? _mining;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly IUserFeed _feed;
    private readonly IRunLog _log;
    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private int _unsafeAttacks;
    private bool _exhaustedTold;

    public SourceSearch(IPilot pilot, IGhostClient client, ISnapshotBuilder snapshots, ISurroundingsScanner scanner, IPlacesStore places, IAssetBook assets, IMiningJob? mining,
        AutomationConfig config, TimeProvider time, IUserFeed feed, IRunLog log, ITribeRoster? tribe = null, INpcTypes? npcTypes = null)
    {
        _tribe = tribe;
        _npcTypes = npcTypes;
        _pilot = pilot;
        _client = client;
        _snapshots = snapshots;
        _scanner = scanner;
        _places = places;
        _assets = assets;
        _mining = mining;
        _config = config;
        _time = time;
        _feed = feed;
        _log = log;
    }

    /// <summary>True = end between two places, so that work that needs a standing ship gets its turn.</summary>
    public Func<bool>? Yield { get; set; }

    /// <summary>Places looked at since the program started.</summary>
    public int Looked { get; private set; }

    /// <summary>True while the search rests after two unsafe leads with an attack (30 minutes in a safe place).</summary>
    public bool Paused => _time.GetUtcNow() < _pausedUntil;

    public static string WantedKeyOf(IEnumerable<string> ores) => string.Join('|', ores.Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(o => o, StringComparer.OrdinalIgnoreCase));

    private static string Km(double m) => (m / 1000).ToString("#,0", CultureInfo.InvariantCulture);
    private static double Dist(Vec3 a, Vec3 b) => ResourceLocator.Distance(a, b);

    // ------------------------------------------------------------------ home

    /// <summary>The base, else the last place where the ship rested safely. Never an attacked place.</summary>
    public Vec3? Home(WorldSnapshot w)
    {
        if (_assets.Base(w.Ship.SolarSystemId)?.Position is { } b) return b;
        if (_places.LastSafeRest is { } r && r.SolarSystemId == w.Ship.SolarSystemId) return r.Position;
        return null;
    }

    private bool HasBase(WorldSnapshot w) => _assets.Base(w.Ship.SolarSystemId) is not null;

    // ------------------------------------------------------------------ fuel

    private double FuelOnHand(WorldSnapshot w) => (w.Vitals.Fuel ?? 0) + w.Vitals.FuelOffline + w.Cargo.Where(c => c.IsFuel).Sum(c => c.Quantity);

    /// <summary>Kilograms for one leg: a hop costs 60 kg whatever the distance, a leap about 5 kg a minute at 2.3 km/s.</summary>
    private double LegKg(WorldSnapshot w, double metres)
        => metres > _config.Travel.HopAboveM && w.CanCast == true && _config.Travel.AllowHop ? 60 : metres / 2300.0 / 60.0 * 5.0 * _config.Travel.FuelSafetyFactor;

    private double Reserve => Math.Max(FuelFloorKg, _config.Safety.FuelReserveKg);

    // ------------------------------------------------------------------ leads

    private void CollectLeads(WorldSnapshot w, Surroundings s)
    {
        var now = _time.GetUtcNow();
        foreach (var c in s.Signals)
            _places.RecordLead(new Lead($"cluster-{w.Ship.SolarSystemId.ToString(CultureInfo.InvariantCulture)}-{Km(c.Centre.X)}_{Km(c.Centre.Y)}_{Km(c.Centre.Z)}", w.Ship.SolarSystemId, c.Centre, "cluster", c.Count, null, now, now));
    }

    private bool Usable(Lead l, WorldSnapshot w, DateTimeOffset now)
    {
        if (l.SolarSystemId != w.Ship.SolarSystemId) return false;
        if (_places.LastVisit(l.Id) is { } v && now - v < Reusable) return false;
        if (_places.IsBusy(l.Id, now) || _places.IsHot(l.SolarSystemId, l.Position, now)) return false;
        if (Avoided(l.SolarSystemId, l.Position)) return false;
        double clearance = _config.Safety.ThreatClearanceM;
        return !_places.Threats.Any(t => !Pilot.IsUnknownGroup(t) && t.SolarSystemId == l.SolarSystemId && now - t.LastSeen < Reusable && Dist(t.Position, l.Position) <= clearance);
    }

    private bool Avoided(int system, Vec3 at) => ResourceLocator.IsAvoided(_config.Mining.Avoid, system, null, at);

    // ------------------------------------------------------------------ the search

    public async Task<JobReport> RunAsync(SearchGoal goal, CancellationToken ct)
    {
        int looked = 0, unsafeCount = 0;
        bool announced = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            if (Yield?.Invoke() == true) return JobReport.Of(JobOutcome.Interrupted, "yield", "a module waits to be fitted first");
            if (now < _pausedUntil) return JobReport.Of(JobOutcome.Blocked, "search_paused", "searching is paused for 30 minutes after attacks");
            var snap = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
            if (snap.Snapshot is not { } w) return JobReport.Of(JobOutcome.Blocked, "no_snapshot", snap.Failure?.Message ?? "no snapshot");
            if (goal.IsDone(w)) { _feed.Info($"Found: {goal.Description} is now known. {looked} places looked at, {unsafeCount} unsafe."); return JobReport.Of(JobOutcome.Done, "found", "found"); }
            if (w.CanLeap != true && !(w.CanCast == true && _config.Travel.AllowHop))
                return JobReport.Of(JobOutcome.Blocked, "cannot_travel", "the ship can neither leap nor cast yet");

            var surr = await _scanner.ScanAsync(w, ct).ConfigureAwait(false);
            _places.RecordScan(surr);
            CollectLeads(w, surr);

            var home = Home(w) ?? surr.ShipPosition;
            if (home is not { } homePos) return JobReport.Of(JobOutcome.Blocked, "no_home", "the position of the ship is not known");
            int ring = _places.Ring(goal.WantedKey);
            var candidates = _places.Leads.Where(l => Usable(l, w, now)).ToList();
            var inRing = candidates.Where(l => Rings.RingOf(Dist(homePos, l.Position)) <= ring).ToList();
            if (!announced)
            {
                announced = true;
                _feed.Info($"Searching for {goal.Description} within {RingText(ring)} of home. {looked} places looked at, {unsafeCount} unsafe.");
            }
            if (inRing.Count == 0)
            {
                if (ring + 1 < Rings.Count)
                {
                    _places.SetRing(goal.WantedKey, ring + 1);
                    _feed.Info($"Nothing left in the ring of {RingText(ring)}: searching for {goal.Description} within {RingText(ring + 1)} of home. {looked} places looked at, {unsafeCount} unsafe.");
                    continue;
                }
                // nothing left around here: go on at another place of the map
                var moved = await NextSiteAsync(w, goal, ct).ConfigureAwait(false);
                if (moved is { } stop) return stop;
                if (_movedOn) { _movedOn = false; continue; }
                if (!_exhaustedTold)
                {
                    _exhaustedTold = true;
                    _feed.Alert("search-exhausted", $"All leads are used and {goal.Description} was not found ({looked} places looked at, {unsafeCount} unsafe). The search starts again after 24 hours; the ship rests meanwhile.");
                }
                return JobReport.Of(JobOutcome.Blocked, "leads_used", "all leads are used");
            }

            var me = surr.ShipPosition ?? homePos;
            var lead = inRing
                .OrderBy(l => _places.Threats.Any(t => Pilot.IsUnknownGroup(t) && Dist(t.Position, l.Position) <= NearM) ? 1 : 0)     // a group of unknown kind goes last in its ring (23)
                .ThenBy(l => _places.Threats.Any(t => !Pilot.IsUnknownGroup(t) && Dist(t.Position, l.Position) <= NearM) ? 1 : 0)
                .ThenBy(l => l.TemperatureK is double k ? (k < HotK ? 0 : 2) : 1)
                .ThenBy(l => l.Count >= 10 ? 0 : 1)
                .ThenBy(l => Dist(me, l.Position)).ThenBy(l => l.Id, StringComparer.Ordinal).First();

            // fuel: this leg, the way back and the reserve; if it is not there, go home and make fuel first
            double need = LegKg(w, Dist(me, lead.Position)) + LegKg(w, Dist(lead.Position, homePos)) + Reserve;
            if (FuelOnHand(w) < need)
            {
                _feed.Info($"Not enough fuel for the next lead ({FuelOnHand(w).ToString("0", CultureInfo.InvariantCulture)} kg, {need.ToString("0", CultureInfo.InvariantCulture)} kg needed with the way back and the reserve): going home first.");
                if (HasBase(w)) await _pilot.GoAsync(homePos, 2_000, new CommandIntent(IntentKind.Travel, "search: home for fuel"), ct).ConfigureAwait(false);
                return JobReport.Of(JobOutcome.Blocked, "fuel", "not enough fuel for the way there and back; the fuel goal comes first");
            }

            var intent = new CommandIntent(IntentKind.Travel, "search for " + goal.Description, null);
            var go = await _pilot.GoAsync(lead.Position, LookDistanceM, intent, ct).ConfigureAwait(false);
            if (!go.Arrived && NotSafeCodes.Contains(go.Code))
            {
                // not safe at 30 km: the next lead
                looked++; Looked++;
                unsafeCount++;
                var hit = go.Code == "unsafe" || go.Message.Contains("attack", StringComparison.OrdinalIgnoreCase) || go.Message.Contains("lock", StringComparison.OrdinalIgnoreCase);
                if (go.Code == "busy_at_destination") _places.MarkBusy(lead.Id);
                _places.RecordVisit(lead.Id, false, hit);
                _unsafeAttacks = hit ? _unsafeAttacks + 1 : 0;
                _feed.Info($"{lead.Kind} {lead.Id} is not safe ({go.Message}): not going in. {looked} places looked at, {unsafeCount} unsafe.");
                if (_unsafeAttacks >= 2)
                {
                    _pausedUntil = _time.GetUtcNow() + AttackPause;
                    _unsafeAttacks = 0;
                    _feed.Alert("search-attacked", "Two unsafe places in a row involved an attack: the search pauses for 30 minutes in a safe place.");
                    return JobReport.Of(JobOutcome.Blocked, "search_paused", "paused after attacks");
                }
                continue;
            }
            if (!go.Arrived)
            {
                if (go.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase)) return JobReport.Of(JobOutcome.Interrupted, go.Code, go.Message);
                if (!CannotReachCodes.Contains(go.Code)) return JobReport.Of(JobOutcome.Blocked, go.Code, go.Message);
                // this one lead cannot be reached from here: the next one, never the same again and again (live 2026-12-19)
                looked++; Looked++;
                _places.RecordVisit(lead.Id, false, false);
                _feed.Info($"A signal {Km(Dist(me, lead.Position))} km away cannot be reached ({go.Message}): trying the next one.");
                continue;
            }
            looked++; Looked++;

            var verdict = await LookAsync(w, lead, ct).ConfigureAwait(false);
            if (!verdict.Safe)
            {
                unsafeCount++;
                _places.RecordVisit(lead.Id, false, verdict.Attacked);
                _unsafeAttacks = verdict.Attacked ? _unsafeAttacks + 1 : 0;
                _feed.Info($"{lead.Kind} {lead.Id} is not safe ({verdict.Why}): not going in. {looked} places looked at, {unsafeCount} unsafe.");
                if (_unsafeAttacks >= 2)
                {
                    _pausedUntil = _time.GetUtcNow() + AttackPause;
                    _unsafeAttacks = 0;
                    _feed.Alert("search-attacked", "Two unsafe places in a row involved an attack: the search pauses for 30 minutes in a safe place.");
                    return JobReport.Of(JobOutcome.Blocked, "search_paused", "paused after attacks");
                }
                continue;
            }
            _unsafeAttacks = 0;

            // safe: in to the nearest rock, look again from inside, note the rock types, sample the unknown ones
            var near = verdict.Surroundings;
            var rock = near.Nearby.Where(o => string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase) && ResourceLocator.IsRockObject(o) /* a rift is listed as an asteroid too */ && o.DistanceM != null).OrderBy(o => o.DistanceM).FirstOrDefault();
            if (rock is not null)
            {
                var shade = await _pilot.GoToShadeAsync(rock.BallId, intent, ct).ConfigureAwait(false);
                if (!shade.Arrived && CannotReachCodes.Contains(shade.Code))
                {
                    _places.RecordVisit(lead.Id, true, false);
                    _feed.Info($"The rock here cannot be reached ({shade.Message}): going on.");
                    continue;
                }
                if (!shade.Arrived)
                    return shade.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase) ? JobReport.Of(JobOutcome.Interrupted, shade.Code, shade.Message) : JobReport.Of(JobOutcome.Blocked, shade.Code, shade.Message);
                var inside = await LookAsync(w, lead, ct).ConfigureAwait(false);
                if (!inside.Safe)
                {
                    unsafeCount++;
                    _places.RecordVisit(lead.Id, false, inside.Attacked);
                    _feed.Info($"{lead.Id} turned out unsafe from inside ({inside.Why}): leaving. {looked} places looked at, {unsafeCount} unsafe.");
                    continue;
                }
                if (inside.Surroundings.ShipPosition is { } here) _places.RecordSafeRest(w.Ship.SolarSystemId, here);
                await SampleUnknownRocksAsync(inside.Surroundings, ct).ConfigureAwait(false);
                if (goal.QuietCheck && !_places.QuietSites.Any(q => q.Quiet && q.SolarSystemId == w.Ship.SolarSystemId && _time.GetUtcNow() - q.At < QuietLasts) && inside.Surroundings.ShipPosition is { } qp)
                    _places.RecordQuiet(w.Ship.SolarSystemId, qp, await QuietAsync(ct).ConfigureAwait(false));
            }
            await LootWrecksAsync(ct).ConfigureAwait(false);
            _places.RecordVisit(lead.Id, true, false);
        }
    }

    private static readonly TimeSpan QuietLasts = TimeSpan.FromHours(48);
    private const double SiteCastKg = 130;       // a site often needs two casts
    private bool _movedOn;

    /// <summary>Casts to the nearest natural site not tried within 24 hours. Null with <see cref="_movedOn"/>: there. Null without: no such site in reach. A report: stop.</summary>
    private async Task<JobReport?> NextSiteAsync(WorldSnapshot w, SearchGoal goal, CancellationToken ct)
    {
        _movedOn = false;
        if (w.CanCast != true || !_config.Travel.AllowCast) return null;
        foreach (var site in await _pilot.FindScoutSitesAsync(ct).ConfigureAwait(false))
        {
            string id = "site-" + site.Id.ToString(CultureInfo.InvariantCulture);
            var now = _time.GetUtcNow();
            if (_places.LastVisit(id) is { } v && now - v < Reusable || _places.IsBusy(id, now)) continue;
            if (ResourceLocator.IsAvoided(_config.Mining.Avoid, w.Ship.SolarSystemId, site.Id)) continue;
            if (FuelOnHand(w) < SiteCastKg + Reserve) return JobReport.Of(JobOutcome.Blocked, "fuel", "not enough fuel to search at another place; the fuel goal comes first");
            _feed.Info($"Nothing left to look at here: casting to {site.Name} ({site.Kelvin.ToString("0", CultureInfo.InvariantCulture)} K, {Km(site.DistanceM / 1_000_000)} million km) to look for {goal.Description}.");
            var go = await _pilot.CastToSiteAsync(site.Id, ct).ConfigureAwait(false);
            if (go.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase) || go.Code.EndsWith("_safety", StringComparison.Ordinal)) return JobReport.Of(JobOutcome.Interrupted, go.Code, go.Message);
            if (go.Code == "cast_unknown") return JobReport.Of(JobOutcome.Blocked, go.Code, go.Message);
            _places.RecordVisit(id, go.Arrived, false);
            if (go.Arrived) { _movedOn = true; return null; }
            _feed.Info($"{site.Name} cannot be reached from here: {go.Message}.");
        }
        return null;
    }

    private static string RingText(int ring) => ring >= Rings.Count - 1 ? "the whole system" : Km(Rings.Limits[ring]) + " km";

    // ------------------------------------------------------------------ looking

    private sealed record Verdict(bool Safe, bool Attacked, string Why, Surroundings Surroundings);

    /// <summary>Spec 23, B: not safe with an NPC ship within 50 km, a pilot within 50 km, anyone targeting us, or too hot with no shade. NPCs are recorded as threats, pilots mark the lead busy.</summary>
    private async Task<Verdict> LookAsync(WorldSnapshot before, Lead lead, CancellationToken ct)
    {
        var snap = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
        var w = snap.Snapshot ?? before;
        var surr = await _scanner.ScanAsync(w, ct).ConfigureAwait(false);
        _places.RecordScan(surr);
        foreach (var t in surr.Threats) _places.RecordThreatSpot(t);
        if (surr.Nearby.Any(o => string.Equals(o.Group, "Rift", StringComparison.OrdinalIgnoreCase))) return new Verdict(false, false, "a rift is here; it injures the pilot", surr);
        // one reader: friends, empty ships and wrecks and peaceful NPC kinds are ignored
        if (_tribe is not null) await _tribe.RefreshAsync(ct).ConfigureAwait(false);
        var reply = await _client.ReadAsync("list_ships", new JsonObject(), ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || ShipReader.Read(reply.Result, _tribe, _npcTypes) is not { } seen)
            return new Verdict(false, false, "the ships here could not be read", surr);   // unknown is not safe
        if (seen.Where(x => x.Hostile && x.Kind != ShipKind.Empty).Cast<SeenShip?>().FirstOrDefault() is { } hostile) return new Verdict(false, true, $"{hostile.TypeName} is {(hostile.Attacking ? "attacking" : "locking")} the ship", surr);
        var dangerous = seen.Count(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Dangerous && x.DistanceM <= NearM);
        var tooClose = seen.Count(x => x.Kind == ShipKind.Npc && x.Standing == NpcStanding.Unknown && x.DistanceM <= ThreatBlocking.SingleShipRadiusM);
        if (dangerous + tooClose > 0) return new Verdict(false, false, $"{dangerous + tooClose} NPC ship(s) of a dangerous or unknown kind near", surr);
        if (seen.Any(x => x.PlayerThreat && x.DistanceM <= NearM)) { _places.MarkBusy(lead.Id); return new Verdict(false, false, "a player who was aggressive before is within 50 km; marked busy for 1 hour", surr); }
        if (w.Heat is { } h && Math.Max(h.InternalK, h.ExternalK) > HotK && w.Vitals.Docked == false && lead.TemperatureK is > HotK) return new Verdict(false, false, "too hot and no shade", surr);
        return new Verdict(true, false, "", surr);
    }

    private async Task SampleUnknownRocksAsync(Surroundings s, CancellationToken ct)
    {
        if (_mining is null) return;
        var unknown = s.Nearby.Where(o => string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase) && ResourceLocator.IsRockObject(o) && o.TypeId is int t && _places.OreOfRock(t) is null && o.DistanceM != null)
            .GroupBy(o => o.TypeId).Select(g => g.OrderBy(o => o.DistanceM).First()).Take(2).ToList();
        foreach (var rock in unknown)
        {
            var place = _places.All.Where(p => p.SolarSystemId == s.SolarSystemId && p.Position != null && s.ShipPosition != null).OrderBy(p => Dist(p.Position!.Value, s.ShipPosition!.Value)).FirstOrDefault();
            if (place is null) continue;
            await _mining.RunAsync(new MiningOrder("search", place.Id, rock.BallId, null, 1), ct).ConfigureAwait(false);   // one sample chunk (16)
        }
    }

    /// <summary>Fit for a base: no aggressive player and no dangerous NPC ship within 50 km.</summary>
    private async Task<bool> QuietAsync(CancellationToken ct)
    {
        // user, 2026-12-19: others may be near, only aggressive players and dangerous NPC ships count
        var r = await _client.ReadAsync("list_ships", new JsonObject(), ct).ConfigureAwait(false);
        return r.Outcome == GhostOutcome.Ok && ShipReader.Read(r.Result, _tribe, _npcTypes) is { } seen
            && !seen.Any(x => (x.PlayerThreat || x.Kind == ShipKind.Npc && (x.Hostile || x.Standing == NpcStanding.Dangerous)) && x.DistanceM <= NearM);
    }
}
