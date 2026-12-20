namespace HBRAK.Frontier.Domain.Locating;

/// <summary>Where can this ore be had, and what stands in the way? Pure: positions and names in, ranked options out.</summary>
public static class ResourceLocator
{
    public const double InRangeFraction = 0.9;
    public const double DefaultPlaceRadiusM = 50_000;
    private static readonly TimeSpan Recent = TimeSpan.FromHours(24);

    public const string BlockerNotApproved = "not approved";
    public const string BlockerNoThrust = "the ship cannot move (no thrust)";
    public const string BlockerNoCast = "cannot cast: needs a Cast Vector Controller (recipe 316, Torchlighter) and emitters (recipe 315, Cast Torch)";
    public const string BlockerMovementUnknown = "movement unknown: main power is off";
    public const string BlockerCastNotAllowed = "casting not allowed in config";
    public const string BlockerOtherSystem = "other system (out of scope)";
    public const string BlockerDepleted = "depleted in the last 24 h";
    public const string BlockerThreat = "threat in the last 24 h";
    public const string BlockerNoMiningModule = "no mining module or lens";
    public const string BlockerNoLocation = "place has neither position nor site id, so it cannot be located";
    public const string BlockerLocationMismatch = "the place record does not match the configured location (site id or position), so the approval does not apply";
    public const string BlockerShipPositionUnknown = "ship position unknown";
    public const string BlockerUnreachable = "no known way to get there: too far for local flight and not a cast target";
    public const string BlockerOreNotListed = "the approved place does not list this ore";

    public const long NpcOwnerId = 500021;   // owner of every natural rock

    /// <summary>C3: measured rock type name -> ore name. The store adds what is mined.</summary>
    public static readonly IReadOnlyDictionary<string, string> StartingRockOres = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Ingot"] = "Bloom", ["Bone"] = "Inkstone", ["Pitch"] = "Bitumen",
    };

    /// <summary>C3: the same, by type id (rock type id -> ore type id; Ingot, Bone, Pitch -> Bloom, Inkstone, Bitumen).</summary>
    public static readonly IReadOnlyDictionary<int, int> StartingRockOreIds = new Dictionary<int, int> { [98859] = 97947, [98858] = 97937, [98853] = 97938 };

    private const double LeapMetresPerSecond = 2300;     // spec 10 B: the heat formula uses 2300
    private const double LeapKgPerMinute = 5;            // 3-5 measured, the high end
    private const double HopKg = 60;
    private const double IdleKgPerMinute = 0.6;
    private const double FlySpeed = 78;

    public static IReadOnlyList<SourceOption> Find(int oreTypeId, WorldSnapshot w, Surroundings s, IReadOnlyList<PlaceRecord> places, AutomationConfig c, TierLimits limits, LocatorContext? ctx = null)
    {
        if (!w.TypeNames.TryGetValue(oreTypeId, out var ore) || ore.Length == 0) return Array.Empty<SourceOption>();
        if (limits.Ores is { } ores && !ores.Contains(ore, StringComparer.OrdinalIgnoreCase)) return Array.Empty<SourceOption>();

        var configured = c.Mining.Places.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var records = places.GroupBy(p => p.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ids = configured.Keys.Concat(records.Keys).Distinct(StringComparer.Ordinal).ToList();

        var rocks = s.Nearby.Where(o => o.DistanceM is not null && RockGivesOre(o, oreTypeId, ore, ctx)).OrderBy(o => o.DistanceM).ToList();
        var result = new List<(SourceOption O, bool Safe, double? HomeD)>();
        var rulesMode = c.Mining.Mode == PlaceMode.Rules;
        var rockAccounted = false;
        foreach (var id in ids)
        {
            if (limits.Places is { } allowed && !allowed.Contains(id)) continue;
            configured.TryGetValue(id, out var cfg);
            records.TryGetValue(id, out var rec);

            var systemId = cfg?.SolarSystemId ?? rec!.SolarSystemId;
            var siteId = cfg?.SiteId ?? rec?.SiteId;
            var position = cfg?.Position ?? rec?.Position;
            var radius = cfg?.RadiusM ?? DefaultPlaceRadiusM;
            var sameSystem = systemId == s.SolarSystemId;

            var here = sameSystem && IsHere(position, radius, s);
            var rock = here ? rocks.FirstOrDefault() : null;

            var mined = rec is not null && rec.OresMined.Any(kv => SameName(kv.Key, ore) && kv.Value > 0);
            var seen = rock is not null || (rec is not null && rec.OresSeen.Any(kv => string.Equals(kv.Key, ore, StringComparison.Ordinal)));
            var listed = cfg is not null && cfg.Ores.Any(o => SameName(o, ore));
            string? evidence = mined ? "mined" : seen ? "seen" : listed ? "configured" : null;
            if (evidence is null) continue;

            double? distance = null;
            if (sameSystem)
            {
                if (rock is not null) distance = rock.DistanceM;
                else if (position is { } pos && s.ShipPosition is { } me) distance = Distance(pos, me);
                else if (siteId is { } sid && s.Sites.FirstOrDefault(x => x.BallId == sid) is { DistanceM: { } sd }) distance = sd;
            }

            var inCastList = siteId is { } site && s.Sites.Any(x => x.BallId == site);
            var tier = TierFor(distance, sameSystem, inCastList, s.BeamRangeM, c.Travel.MaxLeapM);
            var locatable = position is not null || siteId is not null;
            var idApproved = IsApproved(id, c);
            var locationOk = cfg is not null && LocationMatches(cfg, rec);
            var configApproved = idApproved && locationOk;
            var extra = new List<string>();
            if (!locatable) extra.Add(BlockerNoLocation);
            else if (idApproved && !locationOk) extra.Add(BlockerLocationMismatch);
            if (sameSystem && position is not null && s.ShipPosition is null) extra.Add(BlockerShipPositionUnknown);
            if (cfg is not null && !listed) extra.Add(BlockerOreNotListed);
            var at = position ?? (here ? s.ShipPosition : null);
            var approved = rulesMode || configApproved || SessionApproved(id, ctx);
            if (rulesMode) RulesChecks(id, siteId, systemId, distance, at, w, s, c, ctx, extra);
            var blockers = BlockersOf(approved, tier, distance, at, (inCastList && c.Travel.AllowCast) || (position is not null && c.Travel.AllowHop), w, s, rec, c, extra);
            result.Add((new SourceOption(id, approved, ore, tier, distance, evidence, blockers), (ctx?.SafePlaces?.Contains(id) ?? false) || cfg is not null, HomeDistance(ctx, at)));
            if (rock is not null) rockAccounted = true;
        }

        // rocks in sight that no known place contains belong to a place made up on the spot (the store files them under the same kind of id)
        if (rocks.Count > 0 && !rockAccounted && s.ShipPosition is { } shipAt)
        {
            var id = HerePlaceId(s.SolarSystemId, shipAt);
            if (limits.Places is not { } allowedHere || allowedHere.Contains(id))
            {
                var d = rocks[0].DistanceM;
                var tier = TierFor(d, true, false, s.BeamRangeM, c.Travel.MaxLeapM);
                // a spot made up from rocks in sight is never approved by the config (a configured place containing the ship was handled above);
                // only a yes this session or the rules of mining.mode: rules can approve it
                var extra = new List<string>();
                var approvedHere = rulesMode || SessionApproved(id, ctx);
                if (rulesMode) RulesChecks(id, null, s.SolarSystemId, d, shipAt, w, s, c, ctx, extra);
                result.Add((new SourceOption(id, approvedHere, ore, tier, d, "seen", BlockersOf(approvedHere, tier, d, shipAt, c.Travel.AllowHop, w, s, null, c, extra)),
                    ctx?.SafePlaces?.Contains(id) ?? false, HomeDistance(ctx, shipAt)));
            }
        }

        // approved mode: as before. rules mode (spec 23 A5): no blockers, remembered safe places, nearest to home, evidence, distance to the ship
        var ordered = rulesMode
            ? result.OrderBy(r => r.O.Blockers.Count == 0 ? 0 : 1)
                .ThenBy(r => r.Safe ? 0 : 1)
                .ThenBy(r => r.O.DistanceM ?? double.MaxValue)      // the nearest safe one wins (user, 2026-12-19)
                .ThenBy(r => EvidenceRank(r.O.Evidence))
                .ThenBy(r => r.HomeD ?? double.MaxValue)
                .ThenBy(r => r.O.PlaceId, StringComparer.Ordinal)
            : result.OrderBy(r => r.O.Blockers.Count == 0 ? 0 : 1)
                .ThenBy(r => (int)r.O.Tier)
                .ThenBy(r => EvidenceRank(r.O.Evidence))
                .ThenBy(r => r.O.DistanceM ?? double.MaxValue)
                .ThenBy(r => r.O.PlaceId, StringComparer.Ordinal);
        return ordered.Select(r => r.O).ToList();
    }

    private static double? HomeDistance(LocatorContext? ctx, Vec3? at) => ctx?.Home is { } h && at is { } p ? Distance(h, p) : null;

    public const string BlockerAvoided = "in the avoid list";
    public const string BlockerBusy = "a piloted ship was seen there in the last hour";
    public const string BlockerNoFuelBack = "not enough fuel for the way back";

    /// <summary>Spec 23 A4: the checks of a source in rules mode. "not approved" is never a blocker there.</summary>
    private static void RulesChecks(string id, long? siteId, int systemId, double? distanceM, Vec3? at, WorldSnapshot w, Surroundings s, AutomationConfig c, LocatorContext? ctx, IList<string> extra)
    {
        if (IsAvoided(c.Mining.Avoid, systemId, siteId, at, s.ShipPosition)) extra.Add(BlockerAvoided);
        if (ctx?.Busy?.Contains(id) == true) extra.Add(BlockerBusy);
        var rules = c.Mining.Rules;
        var home = ctx?.Home;
        if (rules?.MaxDistanceM is { } max && (home ?? s.ShipPosition) is { } from && at is { } where && Distance(from, where) > max)
            extra.Add($"rules: farther than {max:0} m from home");
        if (distanceM is not { } there || w.Vitals.Fuel is not { } tank) return;
        var back = home is { } hp && at is { } ap ? Distance(hp, ap) : there;
        var need = EstimateOneWayFuelKg(there, w, c) + EstimateOneWayFuelKg(back, w, c);
        if (rules is { } r && need > r.MaxTripFuelKg) extra.Add($"rules: the trip needs about {need:0} kg of fuel, more than {r.MaxTripFuelKg:0} kg");
        var held = tank + w.Cargo.Where(x => x.IsFuel).Sum(x => x.Quantity);
        if (held < need + c.Safety.FuelReserveKg) extra.Add(BlockerNoFuelBack);
    }

    /// <summary>Is the point (or the ship) inside a mining.avoid entry?</summary>
    public static bool IsAvoided(IReadOnlyList<AvoidArea> avoid, int systemId, long? siteId, params Vec3?[] points)
    {
        foreach (var a in avoid)
        {
            if (a.SiteId is { } sid && siteId == sid) return true;
            if (a.Position is not { } centre || (a.SolarSystemId is { } sys && sys != systemId)) continue;
            foreach (var p in points) if (p is { } pt && Distance(centre, pt) <= a.RadiusM) return true;
        }
        return false;
    }

    /// <summary>Id of a place made up where the ship is. Derived from system and position (whole km), so an id is never reused for another location.</summary>
    public static string HerePlaceId(int systemId, Vec3 position)
    {
        static string Km(double v) => ((long)Math.Round(v / 1000)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"auto-{systemId.ToString(System.Globalization.CultureInfo.InvariantCulture)}-here-{Km(position.X)}_{Km(position.Y)}_{Km(position.Z)}";
    }

    /// <summary>An approval holds only where the configured location is: the record, if there is one, must be at the configured site id or within its radius of the configured position.</summary>
    public static bool LocationMatches(MiningPlace cfg, PlaceRecord? rec)
    {
        if (cfg.SiteId is null && cfg.Position is null) return false;
        if (rec is null) return true;
        if (rec.SolarSystemId != cfg.SolarSystemId) return false;
        if (cfg.SiteId is { } cs && rec.SiteId == cs) return true;
        return cfg.Position is { } cp && rec.Position is { } rp && Distance(cp, rp) <= cfg.RadiusM;
    }

    /// <summary>Rule (a) of the approval function: the user-written config lists the place. Holds in both modes.</summary>
    public static bool IsApproved(string placeId, AutomationConfig c) => c.Mining.Places.Any(p => p.Id == placeId);

    /// <summary>Rule (b): the user said yes to this place in this session.</summary>
    public static bool SessionApproved(string placeId, LocatorContext? ctx) => ctx?.SessionApproved is { } set && set.Contains(placeId);

    /// <summary>Round trip, in kg, as the pilot would fly it (10 B, Route.Choose). An estimate for the rules only, not a quote.</summary>
    public static double EstimateTripFuelKg(double distanceM, WorldSnapshot w, AutomationConfig c) => 2 * EstimateOneWayFuelKg(distanceM, w, c);

    public static double EstimateOneWayFuelKg(double distanceM, WorldSnapshot w, AutomationConfig c)
    {
        double oneWay;
        if (distanceM <= c.Travel.MaxLocalFlightM)
            oneWay = distanceM / Math.Max(w.Ship.MaxSpeed ?? FlySpeed, 1) / 60 * (w.Vitals.FuelBurnPerMinute ?? IdleKgPerMinute);
        else if (distanceM <= c.Travel.HopAboveM || !(c.Travel.AllowHop && w.CanCast == true))
            oneWay = distanceM / LeapMetresPerSecond / 60 * LeapKgPerMinute;
        else
            oneWay = HopKg;
        return oneWay;
    }

    /// <summary>The ores seen or mined at the places of a system that are not worked out (live 2026-12-19: the plan waited for Noble, which no place has, with Inkstone for Carbon next door).</summary>
    public static IReadOnlySet<string> KnownOres(IEnumerable<PlaceRecord> places, int solarSystemId) =>
        places.Where(p => p.SolarSystemId == solarSystemId && p.DepletedAt is null)
            .SelectMany(p => p.OresSeen.Concat(p.OresMined)).Where(o => o.Value > 0).Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Is this rock of the ore? What the store learned (by type id) wins; otherwise the measured names.</summary>
    public static bool RockGivesOre(SeenObject o, int oreTypeId, string oreName, LocatorContext? ctx)
    {
        if (!IsRockObject(o)) return false;
        if (o.TypeId is { } t && ctx?.RockOres is { } map && map.TryGetValue(t, out var learned)) return learned == oreTypeId;
        return StartingRockOres.TryGetValue(o.TypeName, out var n) && SameName(n, oreName);
    }

    /// <summary>A rock proper: not salvage debris or another object that shares the category.</summary>
    public static bool IsRockObject(SeenObject o) => o.Group.Length == 0 || string.Equals(o.Group, "Asteroid", StringComparison.OrdinalIgnoreCase);

    /// <summary>"unknown rock &lt;name&gt;: one sample chunk needed" for each rock type in sight that maps to no ore.</summary>
    public static IReadOnlyList<string> UnknownRocks(Surroundings s, LocatorContext? ctx)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var o in s.Nearby)
        {
            if (!string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase) || !IsRockObject(o) || o.TypeName.Length == 0) continue;
            var known = (o.TypeId is { } t && ctx?.RockOres is { } m && m.ContainsKey(t)) || StartingRockOres.ContainsKey(o.TypeName);
            if (!known) names.Add(o.TypeName);
        }
        return names.Select(n => $"unknown rock {n}: one sample chunk needed").ToList();
    }

    /// <summary>
    /// Signal clusters for scouting (rule 10): not near a threat first, then in reach (leap range, or a hop when casting is possible),
    /// then 10 signals or more, then nearest.
    /// </summary>
    public static IReadOnlyList<SignalCluster> RankSignals(Surroundings s, WorldSnapshot w, AutomationConfig c)
    {
        var hop = c.Travel.AllowHop && w.CanCast == true;
        bool Near(SignalCluster k) => w.Threats.Any(t => t.SolarSystemId == s.SolarSystemId && ThreatBlocking.IsLive(t, s.At)
            && Distance(t.Position, k.Centre) <= ThreatBlocking.RadiusOf(t, c.Safety.ThreatClearanceM) + k.RadiusM);
        return s.Signals
            .OrderBy(k => Near(k) ? 1 : 0)
            .ThenBy(k => k.DistanceM <= c.Travel.MaxLeapM || hop ? 0 : 1)
            .ThenBy(k => k.Count >= 10 ? 0 : 1)
            .ThenBy(k => k.DistanceM)
            .ToList();
    }

    /// <summary>The tier rule Find uses; the last argument is MaxLeapM. Kept under its old name for callers.</summary>
    public static TravelTier TierOf(double? distanceM, bool sameSystem, bool isCastTarget, double? beamRangeM, double maxLeapM) =>
        TierFor(distanceM, sameSystem, isCastTarget, beamRangeM, maxLeapM);

    /// <summary>C3 tier rule: within the beam -> InRange; same system and known position: up to MaxLeapM SameGrid, farther CastInSystem (a hop needs no site); other system; else Unknown.</summary>
    public static TravelTier TierFor(double? distanceM, bool sameSystem, bool isCastTarget, double? beamRangeM, double maxLeapM)
    {
        if (!sameSystem) return TravelTier.OtherSystem;
        if (distanceM is { } d)
        {
            if (beamRangeM is { } beam && d <= InRangeFraction * beam) return TravelTier.InRange;
            return d <= maxLeapM ? TravelTier.SameGrid : TravelTier.CastInSystem;
        }
        return isCastTarget ? TravelTier.CastInSystem : TravelTier.Unknown;
    }

    private static IReadOnlyList<string> BlockersOf(bool approved, TravelTier tier, double? distanceM, Vec3? at, bool castAllowed, WorldSnapshot w, Surroundings s, PlaceRecord? rec, AutomationConfig c, IReadOnlyList<string> extra)
    {
        var b = new List<string>();
        if (!approved) b.Add(BlockerNotApproved);
        b.AddRange(extra);
        var hop = c.Travel.AllowHop && w.CanCast == true;
        switch (tier)
        {
            case TravelTier.SameGrid:
                if (!w.ShipPowered) b.Add(BlockerMovementUnknown);
                else if (!(w.Ship.MaxSpeed > 0)) b.Add(BlockerNoThrust);
                else if (distanceM is { } d && d > c.Travel.MaxLocalFlightM && w.CanLeap != true && !(d > c.Travel.HopAboveM && hop))
                    b.Add($"beyond {c.Travel.MaxLocalFlightM:0} m and no Leap");
                break;
            case TravelTier.CastInSystem:
                if (!w.ShipPowered || w.CanCast is null) b.Add(BlockerMovementUnknown);
                else if (w.CanCast == false) b.Add(BlockerNoCast);
                if (!castAllowed) b.Add(BlockerCastNotAllowed);
                break;
            case TravelTier.OtherSystem:
                b.Add(BlockerOtherSystem);
                break;
            case TravelTier.Unknown:
                b.Add(BlockerUnreachable);
                break;
        }
        if (at is { } where && ThreatBlocking.Nearest(w.Threats, s.SolarSystemId, where, s.At, c.Safety.ThreatClearanceM) is { } threat)
            b.Add($"threat within {ThreatBlocking.RadiusOf(threat, c.Safety.ThreatClearanceM) / 1000:0} km, seen {threat.LastSeen.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        if (rec?.DepletedAt is { } dep && s.At - dep < Recent) b.Add(BlockerDepleted);
        if (rec?.LastThreat is { } thr && s.At - thr < Recent) b.Add(BlockerThreat);
        var lasers = w.Modules.Where(m => string.Equals(m.Group, "Extractor", StringComparison.OrdinalIgnoreCase)).ToList();
        if (lasers.Count == 0 || lasers.All(m => m.Charge is null)) b.Add(BlockerNoMiningModule);
        return b;
    }

    private static bool IsHere(Vec3? position, double radiusM, Surroundings s)
    {
        if (position is { } p && s.ShipPosition is { } me) return Distance(p, me) <= radiusM;
        return false;
    }

    private static int EvidenceRank(string e) => e switch { "mined" => 0, "seen" => 1, _ => 2 };

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static double Distance(Vec3 a, Vec3 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        var dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
