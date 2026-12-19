using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.World;

/// <summary>Who counts as a friend: members of the user's tribe, until one attacks (user rule, 2026-12-17; spec 23).</summary>
public interface ITribeRoster
{
    /// <summary>Reads the member list again when it is older than 10 minutes. A failed read keeps the last list; without any list nobody is a friend.</summary>
    Task RefreshAsync(CancellationToken ct);
    bool IsFriend(long? pilotId);
    /// <summary>This pilot attacked: no friend any more, also after a restart, until the user clears data/tribe.json.</summary>
    void MarkHostile(long pilotId);
    /// <summary>This pilot attacked or locked the ship before (kept on disk).</summary>
    bool IsAggressor(long? pilotId) => false;
}

/// <summary>What one list_ships row means for safety. The single place that reads those fields.</summary>
public enum ShipKind { Npc, Empty, Friend, Stranger }

public readonly record struct SeenShip(ShipKind Kind, double DistanceM, bool Targeting, bool Attacking, long? PilotId)
{
    /// <summary>type_name of the row (for an NPC: its kind, which is what is judged).</summary>
    public string TypeName { get; init; } = "";
    public long BallId { get; init; }
    /// <summary>pilot_name of the row. Data for messages only: never logged or stored.</summary>
    public string PilotName { get; init; } = "";
    /// <summary>For an NPC: what is known of its type. Unknown for everything else.</summary>
    public NpcStanding Standing { get; init; }
    /// <summary>An unknown type that a careful approach found calm within the last hour.</summary>
    public bool Tolerated { get; init; }
    public bool KnownAggressor { get; init; }
    /// <summary>A player who makes a place unsafe (user, 2026-12-19): one who locks or attacks now, or did before. Others may be near.</summary>
    public bool PlayerThreat => Kind == ShipKind.Stranger && (Hostile || KnownAggressor);
    /// <summary>An NPC of a type that is not known as peaceful.</summary>
    public bool NpcThreat => Kind == ShipKind.Npc && Standing != NpcStanding.Peaceful;

    /// <summary>Someone who makes a place unsafe by acting: an attacker always, a lock only when it does not come from a friend.</summary>
    public bool Hostile => Attacking || (Targeting && Kind != ShipKind.Friend);
}

public static class ShipReader
{
    /// <summary>Null when the reply has no ship list. An unresolved object that has the ship locked counts as a stranger.</summary>
    public static IReadOnlyList<SeenShip>? Read(JsonElement? listShips, ITribeRoster? tribe, INpcTypes? npcTypes = null)
    {
        if (listShips is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("ships", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var result = new List<SeenShip>();
        foreach (var o in arr.EnumerateArray())
        {
            if (o.ValueKind != JsonValueKind.Object) continue;
            var attacking = True(o, "attacking_me");
            var targeting = True(o, "targeting_me");
            long? pilot = o.TryGetProperty("pilot_id", out var p) && p.ValueKind is JsonValueKind.Number or JsonValueKind.String ? GhostJson.ReadId(p) : null;
            if (pilot == 0) pilot = null;
            if (pilot is { } bad && (attacking || targeting && tribe?.IsFriend(bad) != true)) tribe?.MarkHostile(bad);
            var unresolved = o.TryGetProperty("resolved", out var r) && r.ValueKind == JsonValueKind.False;
            var kind = True(o, "npc") ? ShipKind.Npc
                : pilot is null ? (unresolved || targeting || attacking ? ShipKind.Stranger : ShipKind.Empty)
                : tribe?.IsFriend(pilot) == true ? ShipKind.Friend : ShipKind.Stranger;
            var d = o.TryGetProperty("distance", out var dist) && dist.ValueKind == JsonValueKind.Number ? dist.GetDouble() : 0;   // unknown distance: assume near
            var type = o.TryGetProperty("type_name", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
            long ball = o.TryGetProperty("ball_id", out var b) && b.ValueKind is JsonValueKind.Number or JsonValueKind.String ? GhostJson.ReadId(b) : 0;
            var standing = NpcStanding.Unknown;
            if (kind == ShipKind.Npc && npcTypes is not null)
            {
                npcTypes.Observe(type, d <= 10_000, targeting, attacking);     // the one place that feeds the types
                standing = npcTypes.StandingOf(type);
            }
            var pname = o.TryGetProperty("pilot_name", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() ?? "" : "";
            result.Add(new SeenShip(kind, d, targeting, attacking, pilot) { KnownAggressor = tribe?.IsAggressor(pilot) == true, PilotName = pname, TypeName = type, BallId = ball, Standing = standing, Tolerated = kind == ShipKind.Npc && npcTypes?.IsTolerated(type) == true });
        }
        return result;
    }

    private static bool True(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>The roster from list_tribe_members. An NPC tribe (the one every new pilot starts in) gives no list, so nobody in it is a friend.</summary>
public sealed class TribeRoster : ITribeRoster
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private readonly IGhostClient _client;
    private readonly TimeProvider _time;
    private readonly string? _file;
    private readonly object _lock = new();
    private HashSet<long> _members = [];
    private readonly HashSet<long> _hostile = [];
    private DateTimeOffset? _readAt;

    /// <param name="file">data/tribe.json: ids of tribe members who attacked. Null = keep them in memory only.</param>
    public TribeRoster(IGhostClient client, TimeProvider time, string? file = null)
    {
        _client = client; _time = time; _file = file;
        if (file is null || !File.Exists(file)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var e in doc.RootElement.GetProperty("hostile").EnumerateArray()) _hostile.Add(GhostJson.ReadId(e));
        }
        catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            // who attacked is unknown now: the safe side is to have no friends this session
            _unreadable = true;
        }
    }

    private readonly bool _unreadable;

    public async Task RefreshAsync(CancellationToken ct)
    {
        lock (_lock) if (_readAt is { } at && _time.GetUtcNow() - at < MaxAge) return;
        var r = await _client.ReadAsync("list_tribe_members", null, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _readAt = _time.GetUtcNow();
            if (r.Outcome == GhostOutcome.GameRefused && r.Error is { } e && (e.Code + " " + e.Message + " " + e.RawJson).Contains("npc_tribe", StringComparison.Ordinal)) { _members = []; return; }
            if (r.Outcome != GhostOutcome.Ok || r.Result is not { ValueKind: JsonValueKind.Object } root
                || !root.TryGetProperty("members", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            var ids = new HashSet<long>();
            foreach (var m in arr.EnumerateArray())
                if (m.ValueKind == JsonValueKind.Object && (m.TryGetProperty("character_id", out var id) || m.TryGetProperty("id", out id)) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    ids.Add(GhostJson.ReadId(id));
            _members = ids;
        }
    }

    public bool IsFriend(long? pilotId)
    {
        lock (_lock) return !_unreadable && pilotId is { } id && _members.Contains(id) && !_hostile.Contains(id);
    }

    public bool IsAggressor(long? pilotId) { lock (_lock) return pilotId is { } p && _hostile.Contains(p); }

    public void MarkHostile(long pilotId)
    {
        lock (_lock)
        {
            if (!_hostile.Add(pilotId) || _file is null || _unreadable) return;
            try { JsonFile.WriteAtomic(_file, new JsonObject { ["hostile"] = new JsonArray(_hostile.Select(i => (JsonNode)GhostJson.WriteId(i)).ToArray()) }.ToJsonString()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* stays hostile for this session */ }
        }
    }
}
