using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Automation.Places;

/// <summary>data/places.json. A corrupt file is renamed to .bad and a new one started.</summary>
public sealed class FilePlacesStore : IPlacesStore
{
    public const double MatchRadiusM = 50_000;
    public const double ThreatMergeRadiusM = 10_000;
    public const double QuietMergeRadiusM = 10_000;

    private static readonly IReadOnlyDictionary<int, string> StartingOreNames = new Dictionary<int, string> { [97947] = "Bloom", [97937] = "Inkstone", [97938] = "Bitumen" };

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<MiningPlace> _configured;
    private readonly object _lock = new();
    private readonly List<PlaceRecord> _places = new();
    private readonly List<ThreatSpot> _threats = new();
    private readonly Dictionary<int, (int OreTypeId, double Units)> _rocks = new();
    private readonly List<QuietSite> _quiet = new();
    private readonly ITypeNameBook? _typeNames;
    public static readonly TimeSpan BusyFor = TimeSpan.FromHours(1);
    public const double LeadMergeRadiusM = 50_000;
    private readonly List<Lead> _leads = new();
    private readonly List<LeadVisit> _visits = new();
    private readonly Dictionary<string, DateTimeOffset> _busy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _rings = new(StringComparer.Ordinal);
    private RestSpot? _rest;

    public IReadOnlyList<Lead> Leads { get { lock (_lock) return _leads.ToList(); } }
    public IReadOnlyList<LeadVisit> Visits { get { lock (_lock) return _visits.ToList(); } }
    public RestSpot? LastSafeRest { get { lock (_lock) return _rest; } }

    public void RecordLead(Lead l)
    {
        lock (_lock)
        {
            var i = _leads.FindIndex(x => x.Id == l.Id || (x.SolarSystemId == l.SolarSystemId && x.Kind == l.Kind && ResourceLocator.Distance(x.Position, l.Position) <= LeadMergeRadiusM));
            if (i < 0) _leads.Add(l);
            else
            {
                var o = _leads[i];
                _leads[i] = l with { Id = o.Id, FirstSeen = o.FirstSeen, TemperatureK = l.TemperatureK ?? o.TemperatureK, Count = Math.Max(o.Count, l.Count) };
            }
            Save();
        }
    }

    public void RecordVisit(string leadId, bool safe, bool attacked)
    {
        lock (_lock) { _visits.Add(new LeadVisit(leadId, _time.GetUtcNow(), safe, attacked)); Save(); }
    }

    public DateTimeOffset? LastVisit(string leadId)
    {
        lock (_lock) return _visits.Where(v => v.LeadId == leadId).Select(v => (DateTimeOffset?)v.At).DefaultIfEmpty().Max();
    }

    public void MarkBusy(string placeId)
    {
        lock (_lock) { _busy[placeId] = _time.GetUtcNow() + BusyFor; Save(); }
    }

    // kept with the busy marks, as "hot|system|x|y|z": same life, same file
    public void MarkHot(int solarSystemId, Vec3 at)
    {
        lock (_lock)
        {
            _busy[string.Create(System.Globalization.CultureInfo.InvariantCulture, $"hot|{solarSystemId}|{at.X:0}|{at.Y:0}|{at.Z:0}")] = _time.GetUtcNow() + TimeSpan.FromHours(12);
            Save();
        }
    }

    public bool IsHot(int solarSystemId, Vec3 at, DateTimeOffset now)
    {
        lock (_lock)
            return _busy.Any(b => now < b.Value && b.Key.Split('|') is ["hot", var sys, var x, var y, var z]
                && int.Parse(sys, System.Globalization.CultureInfo.InvariantCulture) == solarSystemId
                && Domain.Locating.ResourceLocator.Distance(at, new Vec3(double.Parse(x, System.Globalization.CultureInfo.InvariantCulture), double.Parse(y, System.Globalization.CultureInfo.InvariantCulture), double.Parse(z, System.Globalization.CultureInfo.InvariantCulture))) <= IPlacesStore.HotSpotM);
    }

    public bool IsBusy(string placeId, DateTimeOffset now)
    {
        lock (_lock) return _busy.TryGetValue(placeId, out var until) && now < until;
    }

    public int Ring(string wantedKey)
    {
        lock (_lock) return _rings.TryGetValue(wantedKey, out var r) ? Math.Clamp(r, 0, Rings.Count - 1) : 0;
    }

    public void SetRing(string wantedKey, int ring)
    {
        lock (_lock) { _rings[wantedKey] = Math.Clamp(ring, 0, Rings.Count - 1); Save(); }
    }

    public void RecordSafeRest(int solarSystemId, Vec3 position)
    {
        lock (_lock) { _rest = new RestSpot(solarSystemId, position, _time.GetUtcNow()); Save(); }
    }

    public FilePlacesStore(string path, TimeProvider time, IReadOnlyList<MiningPlace>? configured = null, ITypeNameBook? typeNames = null)
    {
        _path = path;
        _time = time;
        _configured = configured ?? Array.Empty<MiningPlace>();
        _typeNames = typeNames;
        Load();
    }

    public IReadOnlyList<ThreatSpot> Threats
    {
        get { lock (_lock) return _threats.ToList(); }
    }

    public IReadOnlyDictionary<int, int> RockOres
    {
        get { lock (_lock) return _rocks.ToDictionary(kv => kv.Key, kv => kv.Value.OreTypeId); }
    }

    public IReadOnlyList<QuietSite> QuietSites
    {
        get { lock (_lock) return _quiet.ToList(); }
    }

    public int? OreOfRock(int rockTypeId)
    {
        lock (_lock) return _rocks.TryGetValue(rockTypeId, out var r) ? r.OreTypeId : null;
    }

    public double? ChunkUnits(int rockTypeId)
    {
        lock (_lock) return _rocks.TryGetValue(rockTypeId, out var r) && r.Units > 0 ? r.Units : null;
    }

    public void RecordRock(int rockTypeId, int oreTypeId, double units)
    {
        lock (_lock)
        {
            var prev = _rocks.TryGetValue(rockTypeId, out var r) && r.OreTypeId == oreTypeId ? r.Units : 0;
            _rocks[rockTypeId] = (oreTypeId, Math.Max(prev, units));
            Save();
        }
    }

    public void RecordThreatSpot(ThreatSpot t)
    {
        lock (_lock)
        {
            MergeThreat(t);
            Save();
        }
    }

    public void RecordQuiet(int system, Vec3 at, bool quiet)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var idx = _quiet.FindIndex(q => q.SolarSystemId == system && ResourceLocator.Distance(q.Position, at) <= QuietMergeRadiusM);
            var entry = new QuietSite(system, at, quiet, now);
            if (idx >= 0) _quiet[idx] = entry; else _quiet.Add(entry);
            Save();
        }
    }

    private void MergeThreat(ThreatSpot t)
    {
        var idx = _threats.FindIndex(x => x.SolarSystemId == t.SolarSystemId && ResourceLocator.Distance(x.Position, t.Position) <= ThreatMergeRadiusM);
        if (idx < 0) { _threats.Add(t); return; }
        var o = _threats[idx];
        var newer = t.LastSeen >= o.LastSeen ? t : o;
        _threats[idx] = new ThreatSpot(o.SolarSystemId, newer.Position, Math.Max(o.Ships, t.Ships), o.Npc || t.Npc, o.Attacked || t.Attacked, newer.LastSeen);
    }

    private string? OreName(int oreTypeId)
    {
        if (_typeNames?.Names.TryGetValue(oreTypeId, out var n) == true && n.Length > 0) return n;
        return StartingOreNames.TryGetValue(oreTypeId, out var s) ? s : null;
    }

    /// <summary>The ore of a rock in sight: the learned map by type id, else the measured names.</summary>
    private string? OreNameOfRock(SeenObject o)
    {
        if (o.TypeId is { } t && _rocks.TryGetValue(t, out var r)) return OreName(r.OreTypeId);
        return ResourceLocator.StartingRockOres.TryGetValue(o.TypeName, out var name) ? name : null;
    }

    public IReadOnlyList<PlaceRecord> All
    {
        get { lock (_lock) return _places.ToList(); }
    }

    public void RecordScan(Surroundings s)
    {
        lock (_lock)
        {
            foreach (var site in s.Sites)
            {
                if (site.DistanceM is null || string.Equals(site.Kind, "system", StringComparison.OrdinalIgnoreCase)) continue;
                var idx = _places.FindIndex(p => p.SolarSystemId == s.SolarSystemId && p.SiteId == site.BallId);
                if (idx >= 0)
                {
                    _places[idx] = _places[idx] with { LastSeen = s.At };
                    continue;
                }
                var cfg = _configured.FirstOrDefault(c => c.SolarSystemId == s.SolarSystemId && c.SiteId == site.BallId);
                var id = cfg?.Id ?? AutoSiteId(s.SolarSystemId, site.BallId);
                var byId = _places.FindIndex(p => p.Id == id);
                if (cfg is not null && byId >= 0) _places[byId] = _places[byId] with { SiteId = site.BallId, LastSeen = s.At };   // a configured place seen for the first time
                else
                {
                    // the last six digits of two site ids can collide: keep the ids apart
                    var unique = id;
                    for (var k = 2; _places.Any(p => p.Id == unique); k++) unique = id + "-" + k.ToString(CultureInfo.InvariantCulture);
                    _places.Add(New(unique, s.SolarSystemId, site.BallId, site.Kind, cfg?.Position, s.At));
                }
            }

            foreach (var t in s.Threats) MergeThreat(t);

            var rocks = s.Nearby.Where(o => string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase) && ResourceLocator.IsRockObject(o) && o.TypeName.Length > 0).ToList();
            if (s.ShipPosition is { } me)
            {
                var idx = FindContaining(s.SolarSystemId, me);
                if (idx < 0 && _configured.FirstOrDefault(c => c.SolarSystemId == s.SolarSystemId && c.Position is { } cp && ResourceLocator.Distance(cp, me) <= c.RadiusM) is { } home)
                {
                    var byId = _places.FindIndex(p => p.Id == home.Id);
                    if (byId < 0) { _places.Add(New(home.Id, home.SolarSystemId, home.SiteId, "configured", home.Position, s.At)); byId = _places.Count - 1; }
                    idx = byId;
                }
                if (idx < 0 && rocks.Count > 0)
                {
                    var id = ResourceLocator.HerePlaceId(s.SolarSystemId, me);
                    _places.Add(New(id, s.SolarSystemId, null, "here", me, s.At));
                    idx = _places.Count - 1;
                }
                if (idx >= 0)
                {
                    var seen = new Dictionary<string, double>(_places[idx].OresSeen, StringComparer.OrdinalIgnoreCase);
                    var oreCounts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    var rockCounts = new Dictionary<string, double>(_places[idx].RocksSeen, StringComparer.OrdinalIgnoreCase);
                    foreach (var g in rocks.GroupBy(r => r.TypeName, StringComparer.OrdinalIgnoreCase))
                    {
                        rockCounts[g.Key] = g.Count();
                        if (OreNameOfRock(g.First()) is { } ore) oreCounts[ore] = oreCounts.GetValueOrDefault(ore) + g.Count();
                    }
                    foreach (var kv in oreCounts) seen[kv.Key] = kv.Value;
                    _places[idx] = _places[idx] with { OresSeen = seen, RocksSeen = rockCounts, LastSeen = s.At };
                }
            }
            Save();
        }
    }

    public void RecordMined(string placeId, string ore, double units, double beamSeconds) => Update(placeId, p =>
    {
        var mined = new Dictionary<string, double>(p.OresMined, StringComparer.OrdinalIgnoreCase);
        mined[ore] = mined.GetValueOrDefault(ore) + units;
        return p with { OresMined = mined, BeamSeconds = p.BeamSeconds + beamSeconds };
    });

    public void RecordThreat(string placeId) => Update(placeId, p => p with { ThreatCount = p.ThreatCount + 1, LastThreat = _time.GetUtcNow() });

    public void RecordDepleted(string placeId) => Update(placeId, p => p with { DepletedAt = _time.GetUtcNow() });

    private void Update(string placeId, Func<PlaceRecord, PlaceRecord> change)
    {
        lock (_lock)
        {
            var idx = _places.FindIndex(p => p.Id == placeId);
            if (idx < 0)
            {
                var cfg = _configured.FirstOrDefault(c => c.Id == placeId);
                _places.Add(New(placeId, cfg?.SolarSystemId ?? 0, cfg?.SiteId, "configured", cfg?.Position, _time.GetUtcNow()));
                idx = _places.Count - 1;
            }
            _places[idx] = change(_places[idx]);
            Save();
        }
    }

    private int FindContaining(int systemId, Vec3 ship)
    {
        for (var i = 0; i < _places.Count; i++)
        {
            var p = _places[i];
            if (p.SolarSystemId != systemId || p.Position is not { } pos) continue;
            var radius = _configured.FirstOrDefault(c => c.Id == p.Id)?.RadiusM ?? MatchRadiusM;
            if (ResourceLocator.Distance(pos, ship) <= radius) return i;
        }
        return -1;
    }

    private static PlaceRecord New(string id, int system, long? site, string kind, Vec3? pos, DateTimeOffset at) =>
        new(id, system, site, kind, pos, new Dictionary<string, double>(), new Dictionary<string, double>(), 0, 0, null, at, null);

    public static string AutoSiteId(int systemId, long siteId)
    {
        var digits = Math.Abs(siteId % 1_000_000).ToString("000000", CultureInfo.InvariantCulture);
        return $"auto-{systemId.ToString(CultureInfo.InvariantCulture)}-{digits}";
    }

    // ---- file ----

    private void SeedRocks()
    {
        foreach (var kv in ResourceLocator.StartingRockOreIds) _rocks[kv.Key] = (kv.Value, 0);
    }

    private void Load()
    {
        SeedRocks();
        try
        {
            if (!File.Exists(_path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("places", out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new JsonException("no places array");
            foreach (var e in arr.EnumerateArray()) _places.Add(Read(e));
            if (doc.RootElement.TryGetProperty("threats", out var th) && th.ValueKind == JsonValueKind.Array)
                foreach (var e in th.EnumerateArray()) _threats.Add(ReadThreat(e));
            if (doc.RootElement.TryGetProperty("rocks", out var rk) && rk.ValueKind == JsonValueKind.Array)
                foreach (var e in rk.EnumerateArray())
                    _rocks[e.GetProperty("rockTypeId").GetInt32()] = (e.GetProperty("oreTypeId").GetInt32(), e.TryGetProperty("units", out var u) ? u.GetDouble() : 0);
            if (doc.RootElement.TryGetProperty("leads", out var ld) && ld.ValueKind == JsonValueKind.Array)
                foreach (var e in ld.EnumerateArray())
                    _leads.Add(new Lead(e.GetProperty("id").GetString() ?? throw new JsonException("id"), e.GetProperty("solarSystemId").GetInt32(), ReadVec(e.GetProperty("position")),
                        e.GetProperty("kind").GetString() ?? "", e.GetProperty("count").GetInt32(),
                        e.TryGetProperty("temperatureK", out var tk) && tk.ValueKind == JsonValueKind.Number ? tk.GetDouble() : null, ReadTime(e, "firstSeen"), ReadTime(e, "lastSeen")));
            if (doc.RootElement.TryGetProperty("visits", out var vs) && vs.ValueKind == JsonValueKind.Array)
                foreach (var e in vs.EnumerateArray())
                    _visits.Add(new LeadVisit(e.GetProperty("leadId").GetString() ?? "", ReadTime(e, "at"), e.GetProperty("safe").GetBoolean(), e.GetProperty("attacked").GetBoolean()));
            if (doc.RootElement.TryGetProperty("busy", out var bz) && bz.ValueKind == JsonValueKind.Object)
                foreach (var p in bz.EnumerateObject()) _busy[p.Name] = DateTimeOffset.Parse(p.Value.GetString() ?? throw new JsonException("busy"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (doc.RootElement.TryGetProperty("rings", out var rg) && rg.ValueKind == JsonValueKind.Object)
                foreach (var p in rg.EnumerateObject()) _rings[p.Name] = p.Value.GetInt32();
            if (doc.RootElement.TryGetProperty("rest", out var rs) && rs.ValueKind == JsonValueKind.Object)
                _rest = new RestSpot(rs.GetProperty("solarSystemId").GetInt32(), ReadVec(rs.GetProperty("position")), ReadTime(rs, "at"));
            if (doc.RootElement.TryGetProperty("quiet", out var qt) && qt.ValueKind == JsonValueKind.Array)
                foreach (var e in qt.EnumerateArray()) _quiet.Add(ReadQuiet(e));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            _places.Clear();
            _threats.Clear();
            _rocks.Clear();
            _quiet.Clear();
            _leads.Clear(); _visits.Clear(); _busy.Clear(); _rings.Clear(); _rest = null;
            SeedRocks();
            JsonFile.QuarantineBad(_path);
        }
    }

    private void Save()
    {
        try
        {
            var arr = new JsonArray();
            foreach (var p in _places) arr.Add(Write(p));
            var threats = new JsonArray();
            foreach (var t in _threats) threats.Add(new JsonObject
            {
                ["solarSystemId"] = t.SolarSystemId, ["position"] = Vec(t.Position), ["ships"] = t.Ships, ["npc"] = t.Npc, ["attacked"] = t.Attacked,
                ["lastSeen"] = t.LastSeen.ToString("O", CultureInfo.InvariantCulture),
            });
            var rocks = new JsonArray();
            foreach (var kv in _rocks.OrderBy(k => k.Key)) rocks.Add(new JsonObject { ["rockTypeId"] = kv.Key, ["oreTypeId"] = kv.Value.OreTypeId, ["units"] = kv.Value.Units });
            var quiet = new JsonArray();
            foreach (var q in _quiet) quiet.Add(new JsonObject
            {
                ["solarSystemId"] = q.SolarSystemId, ["position"] = Vec(q.Position), ["quiet"] = q.Quiet, ["at"] = q.At.ToString("O", CultureInfo.InvariantCulture),
            });
            var leads = new JsonArray();
            foreach (var l in _leads) leads.Add(new JsonObject
            {
                ["id"] = l.Id, ["solarSystemId"] = l.SolarSystemId, ["position"] = Vec(l.Position), ["kind"] = l.Kind, ["count"] = l.Count, ["temperatureK"] = l.TemperatureK,
                ["firstSeen"] = l.FirstSeen.ToString("O", CultureInfo.InvariantCulture), ["lastSeen"] = l.LastSeen.ToString("O", CultureInfo.InvariantCulture),
            });
            var visits = new JsonArray();
            foreach (var v in _visits) visits.Add(new JsonObject { ["leadId"] = v.LeadId, ["at"] = v.At.ToString("O", CultureInfo.InvariantCulture), ["safe"] = v.Safe, ["attacked"] = v.Attacked });
            var busy = new JsonObject();
            foreach (var kv in _busy.OrderBy(k => k.Key, StringComparer.Ordinal)) busy[kv.Key] = kv.Value.ToString("O", CultureInfo.InvariantCulture);
            var rings = new JsonObject();
            foreach (var kv in _rings.OrderBy(k => k.Key, StringComparer.Ordinal)) rings[kv.Key] = kv.Value;
            JsonObject? rest = _rest is { } rr ? new JsonObject { ["solarSystemId"] = rr.SolarSystemId, ["position"] = Vec(rr.Position), ["at"] = rr.At.ToString("O", CultureInfo.InvariantCulture) } : null;
            JsonFile.WriteAtomic(_path, new JsonObject { ["places"] = arr, ["threats"] = threats, ["rocks"] = rocks, ["quiet"] = quiet, ["leads"] = leads, ["visits"] = visits, ["busy"] = busy, ["rings"] = rings, ["rest"] = rest }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort: the store is a cache of what was seen
        }
    }

    private static JsonArray Vec(Vec3 v) => new(v.X, v.Y, v.Z);

    private static Vec3 ReadVec(JsonElement e)
    {
        var a = e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
        if (a.Length != 3) throw new JsonException("position");
        return new Vec3(a[0], a[1], a[2]);
    }

    private static DateTimeOffset ReadTime(JsonElement e, string name) =>
        DateTimeOffset.Parse(e.GetProperty(name).GetString() ?? throw new JsonException(name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static ThreatSpot ReadThreat(JsonElement e) =>
        new(e.GetProperty("solarSystemId").GetInt32(), ReadVec(e.GetProperty("position")), e.GetProperty("ships").GetInt32(), e.GetProperty("npc").GetBoolean(),
            e.GetProperty("attacked").GetBoolean(), ReadTime(e, "lastSeen"));

    private static QuietSite ReadQuiet(JsonElement e) =>
        new(e.GetProperty("solarSystemId").GetInt32(), ReadVec(e.GetProperty("position")), e.GetProperty("quiet").GetBoolean(), ReadTime(e, "at"));

    private static JsonObject Write(PlaceRecord p) => new()
    {
        ["id"] = p.Id, ["solarSystemId"] = p.SolarSystemId, ["siteId"] = p.SiteId?.ToString(CultureInfo.InvariantCulture), ["kind"] = p.Kind,
        ["position"] = p.Position is { } v ? new JsonArray(v.X, v.Y, v.Z) : null,
        ["oresSeen"] = Map(p.OresSeen), ["rocksSeen"] = Map(p.RocksSeen), ["oresMined"] = Map(p.OresMined), ["beamSeconds"] = p.BeamSeconds, ["threatCount"] = p.ThreatCount,
        ["lastThreat"] = p.LastThreat?.ToString("O", CultureInfo.InvariantCulture), ["lastSeen"] = p.LastSeen.ToString("O", CultureInfo.InvariantCulture),
        ["depletedAt"] = p.DepletedAt?.ToString("O", CultureInfo.InvariantCulture),
    };

    private static JsonObject Map(IReadOnlyDictionary<string, double> m)
    {
        var o = new JsonObject();
        foreach (var kv in m.OrderBy(k => k.Key, StringComparer.Ordinal)) o[kv.Key] = kv.Value;
        return o;
    }

    private static PlaceRecord Read(JsonElement e)
    {
        string S(string n) => e.GetProperty(n).GetString() ?? throw new JsonException(n);
        DateTimeOffset? D(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? DateTimeOffset.Parse(v.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
        long? site = e.TryGetProperty("siteId", out var sv) && sv.ValueKind == JsonValueKind.String ? long.Parse(sv.GetString()!, CultureInfo.InvariantCulture) : null;
        Vec3? pos = null;
        if (e.TryGetProperty("position", out var pv) && pv.ValueKind == JsonValueKind.Array)
        {
            var a = pv.EnumerateArray().Select(x => x.GetDouble()).ToArray();
            pos = new Vec3(a[0], a[1], a[2]);
        }
        Dictionary<string, double> M(string n)
        {
            var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (e.TryGetProperty(n, out var m) && m.ValueKind == JsonValueKind.Object)
                foreach (var kv in m.EnumerateObject()) d[kv.Name] = kv.Value.GetDouble();
            return d;
        }
        return new PlaceRecord(S("id"), e.GetProperty("solarSystemId").GetInt32(), site, e.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "", pos, M("oresSeen"), M("oresMined"),
            e.TryGetProperty("beamSeconds", out var b) ? b.GetDouble() : 0, e.TryGetProperty("threatCount", out var t) ? t.GetInt32() : 0, D("lastThreat"),
            D("lastSeen") ?? DateTimeOffset.MinValue, D("depletedAt")) { RocksSeen = M("rocksSeen") };
    }
}
