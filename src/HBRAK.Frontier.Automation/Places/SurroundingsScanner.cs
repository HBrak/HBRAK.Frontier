using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Places;

/// <summary>Reads what the ship can see (reads only). A refused read gives an empty part and a note in the run log, never a failure.</summary>
public sealed class SurroundingsScanner : ISurroundingsScanner
{
    private const int CastPageSize = 60;
    private const int MaxCastPages = 20;
    private const int RangeAttributeId = 54;
    private const int MaxDirectionReads = 12;
    private const double SpotMergeRadiusM = 10_000;

    private readonly IGhostClient _client;
    private readonly TimeProvider _time;
    private readonly IRunLog _log;

    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;

    public SurroundingsScanner(IGhostClient client, TimeProvider time, IRunLog log, ITribeRoster? tribe = null, INpcTypes? npcTypes = null)
    {
        _tribe = tribe;
        _npcTypes = npcTypes;
        _client = client;
        _time = time;
        _log = log;
    }

    public async Task<Surroundings> ScanAsync(WorldSnapshot w, CancellationToken ct)
    {
        var warnings = new List<string>();
        var nearby = new List<SeenObject>();
        var cut = false;
        foreach (var args in new[]
        {
            new JsonObject { ["category_ids"] = new JsonArray(25) },
            new JsonObject { ["skip_category_ids"] = new JsonArray(2, 25) },
        })
        {
            if (await TryReadAsync("list_nearby", args, warnings, ct).ConfigureAwait(false) is { } e)
            {
                AddObjects(nearby, e, "objects", categoryAsKind: true);
                if (e.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True) cut = true;
            }
        }
        if (await TryReadAsync("list_overview", null, warnings, ct).ConfigureAwait(false) is { } ov) AddObjects(nearby, ov, "objects", categoryAsKind: false);

        var markers = new List<SeenObject>();
        if (await TryReadAsync("list_markers", null, warnings, ct).ConfigureAwait(false) is { } mk) AddObjects(markers, mk, "markers", categoryAsKind: false);

        var signatures = 0;
        var clusters = new List<SignalCluster>();
        if (await TryReadAsync("list_signatures", null, warnings, ct).ConfigureAwait(false) is { } sg && sg.TryGetProperty("signatures", out var sa) && sa.ValueKind == JsonValueKind.Array)
        {
            signatures = sa.GetArrayLength();
            ReadClusters(sa, w.Ship.Position, clusters);
        }

        var threats = await ReadThreatsAsync(w, warnings, ct).ConfigureAwait(false);

        var sites = await ReadCastTargetsAsync(warnings, ct).ConfigureAwait(false);

        // kinds only: the site_id of list_sites is a ball id, not the target_id of list_cast_targets, so the lists are never joined
        if (await TryReadAsync("list_sites", null, warnings, ct).ConfigureAwait(false) is { } ls && ls.TryGetProperty("sites", out var lsa) && lsa.ValueKind == JsonValueKind.Array)
        {
            var kinds = new JsonObject();
            foreach (var g in lsa.EnumerateArray().Select(x => x.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "").GroupBy(x => x))
                kinds[g.Key] = g.Count();
            _log.Write("note", new JsonObject { ["text"] = "site kinds", ["kinds"] = kinds });
        }

        var composition = new Dictionary<string, double>();
        if (await TryReadAsync("get_system_map", new JsonObject { ["solar_system_id"] = 0 }, warnings, ct).ConfigureAwait(false) is { } map) ReadComposition(map, composition);

        var beam = await ReadBeamRangeAsync(w, warnings, ct).ConfigureAwait(false);
        bool? canFly = w.ShipPowered ? w.Ship.MaxSpeed > 0 : null;
        return new Surroundings(_time.GetUtcNow(), w.Ship.SolarSystemId, w.Ship.Position, nearby, cut, sites, markers, signatures, composition, beam, canFly, warnings) { Signals = clusters, Threats = threats };
    }

    // list_signatures: { signatures: [ { count, direction [x,y,z] (unit), distance, radius, ... } ] }. Centre = ship position + direction x distance.
    private static void ReadClusters(JsonElement array, Vec3? ship, List<SignalCluster> into)
    {
        if (ship is not { } me) return;
        foreach (var e in array.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Num(e, "distance") is not { } distance || !TryVec(e, "direction", out var dir)) continue;
            var count = e.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 0;
            into.Add(new SignalCluster(new Vec3(me.X + dir.X * distance, me.Y + dir.Y * distance, me.Z + dir.Z * distance), count, Num(e, "radius") ?? 0, distance));
        }
    }

    // list_ships through ShipReader (the one reader). A ThreatSpot is made only for NPC ships of a dangerous type and for NPC ships of an unknown type;
    // peaceful types, friends, strangers and empty ships make none. The position comes from get_direction {ball_id}.
    private async Task<IReadOnlyList<ThreatSpot>> ReadThreatsAsync(WorldSnapshot w, List<string> warnings, CancellationToken ct)
    {
        if (_tribe is not null) await _tribe.RefreshAsync(ct).ConfigureAwait(false);
        if (await TryReadAsync("list_ships", null, warnings, ct).ConfigureAwait(false) is not { } ships || ShipReader.Read(ships, _tribe, _npcTypes) is not { } seen) return Array.Empty<ThreatSpot>();
        if (w.Ship.Position is not { } me) return Array.Empty<ThreatSpot>();

        var spots = new List<(Vec3 At, int Ships, bool Attacked)>();
        var reads = 0;
        foreach (var x in seen.Where(x => x.Kind == ShipKind.Npc && x.Standing != NpcStanding.Peaceful && x.BallId != 0))
        {
            if (reads++ >= MaxDirectionReads) { warnings.Add("list_ships:too_many_npc_ships"); break; }
            if (await TryReadAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(x.BallId) }, warnings, ct).ConfigureAwait(false) is not { } d
                || !TryVec(d, "direction", out var dir) || (Num(d, "centre_distance") ?? Num(d, "distance")) is not { } dist) continue;
            var at = new Vec3(me.X + dir.X * dist, me.Y + dir.Y * dist, me.Z + dir.Z * dist);
            var attacked = x.Hostile || x.Standing == NpcStanding.Dangerous;     // a dangerous type blocks at the full clearance, also a single ship
            var i = spots.FindIndex(y => ResourceLocator.Distance(y.At, at) <= SpotMergeRadiusM);
            if (i < 0) spots.Add((at, 1, attacked));
            else spots[i] = (spots[i].At, spots[i].Ships + 1, spots[i].Attacked || attacked);
        }
        var now = _time.GetUtcNow();
        return spots.Select(x => new ThreatSpot(w.Ship.SolarSystemId, x.At, x.Ships, true, x.Attacked, now)).ToList();
    }

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool TryVec(JsonElement e, string name, out Vec3 v)
    {
        v = default;
        if (!e.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 3) return false;
        var n = a.EnumerateArray().ToArray();
        if (n.Any(x => x.ValueKind != JsonValueKind.Number)) return false;
        v = new Vec3(n[0].GetDouble(), n[1].GetDouble(), n[2].GetDouble());
        return true;
    }

    private async Task<JsonElement?> TryReadAsync(string command, JsonObject? args, List<string> warnings, CancellationToken ct)
    {
        var reply = await _client.ReadAsync(command, args, ct).ConfigureAwait(false);
        for (int i = 0; i < 2 && reply.Outcome == GhostOutcome.NoClient; i++)      // the game does not answer for some seconds at times
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _time, ct).ConfigureAwait(false);
            reply = await _client.ReadAsync(command, args, ct).ConfigureAwait(false);
        }
        if (reply is { Outcome: GhostOutcome.Ok, Result: { ValueKind: JsonValueKind.Object } r }) return r;
        if (reply.Outcome is GhostOutcome.NoClient or GhostOutcome.AmbiguousClient)
            throw new ScanAbortedException(reply.Outcome.ToString(), $"scan aborted: {command}: {reply.Outcome}");
        warnings.Add($"{command}:{reply.Error?.Code ?? reply.Outcome.ToString()}");
        _log.Write("note", new JsonObject { ["text"] = $"scan: {command} gave no usable answer", ["outcome"] = reply.Outcome.ToString(), ["code"] = reply.Error?.Code });
        return null;
    }

    private async Task<IReadOnlyList<SeenObject>> ReadCastTargetsAsync(List<string> warnings, CancellationToken ct)
    {
        var sites = new List<SeenObject>();
        var offset = 0;
        for (var page = 0; page < MaxCastPages; page++)
        {
            var args = new JsonObject();
            if (offset > 0) args["offset"] = offset;
            if (await TryReadAsync("list_cast_targets", args, warnings, ct).ConfigureAwait(false) is not { } e) break;
            if (!e.TryGetProperty("targets", out var arr) || arr.ValueKind != JsonValueKind.Array) break;
            var got = 0;
            foreach (var t in arr.EnumerateArray())
            {
                got++;
                if (!t.TryGetProperty("target_id", out var idEl) || !TryId(idEl, out var id)) continue;
                sites.Add(new SeenObject(id, null, Str(t, "name"), Str(t, "kind"), Num(t, "distance")));
            }
            offset += got;
            var count = e.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : offset;
            if (got == 0 || offset >= count) break;
        }
        return sites;
    }

    private async Task<double?> ReadBeamRangeAsync(WorldSnapshot w, List<string> warnings, CancellationToken ct)
    {
        var laser = w.Modules.FirstOrDefault(m => string.Equals(m.Group, "Extractor", StringComparison.OrdinalIgnoreCase));
        if (laser is null) return null;
        if (await TryReadAsync("show_info", new JsonObject { ["item_id"] = GhostJson.WriteId(laser.ModuleId) }, warnings, ct).ConfigureAwait(false) is { } info
            && info.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attrs.EnumerateArray())
                if (a.TryGetProperty("attribute_id", out var id) && id.TryGetInt32(out var i) && i == RangeAttributeId && a.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.Number)
                    return raw.GetDouble();
        }
        if (await TryReadAsync("get_beam_state", new JsonObject { ["module_id"] = GhostJson.WriteId(laser.ModuleId) }, warnings, ct).ConfigureAwait(false) is { } beam
            && beam.TryGetProperty("range", out var range) && range.ValueKind == JsonValueKind.Number)
            return range.GetDouble();
        return null;
    }

    private static void AddObjects(List<SeenObject> into, JsonElement root, string property, bool categoryAsKind)
    {
        if (!root.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var o in arr.EnumerateArray())
        {
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("ball_id", out var b) || !TryId(b, out var id)) continue;
            if (into.Any(x => x.BallId == id)) continue;
            int? typeId = o.TryGetProperty("type_id", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var ti) ? ti : null;
            var kind = categoryAsKind ? Str(o, "category_name") : Str(o, "group_name");
            long? owner = o.TryGetProperty("owner_id", out var ow) && ow.ValueKind == JsonValueKind.Number && ow.TryGetInt64(out var oi) ? oi : null;
            into.Add(new SeenObject(id, typeId, Str(o, "type_name"), kind, Num(o, "distance")) { Group = Str(o, "group_name"), OwnerId = owner });
        }
    }

    // The map's composition shape is unverified: accept an object name -> fraction, or a list of { name|category, fraction|share|value }.
    private static void ReadComposition(JsonElement map, Dictionary<string, double> into)
    {
        if (!map.TryGetProperty("composition", out var c)) return;
        if (c.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in c.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number) into[p.Name] = p.Value.GetDouble();
        }
        else if (c.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in c.EnumerateArray())
            {
                var name = Str(item, "name");
                if (name.Length == 0) name = Str(item, "category");
                var value = Num(item, "fraction") ?? Num(item, "share") ?? Num(item, "value") ?? Num(item, "percent");
                if (name.Length > 0 && value is { } v) into[name] = v;
            }
        }
    }

    private static bool TryId(JsonElement e, out long id)
    {
        try { id = GhostJson.ReadId(e); return true; }
        catch (FormatException) { id = 0; return false; }
    }

    private static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double? Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
