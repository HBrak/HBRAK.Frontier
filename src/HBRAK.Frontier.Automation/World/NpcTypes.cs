using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Automation.World;

public enum NpcStanding { Unknown, Dangerous, Peaceful }

/// <summary>What the app knows about kinds of NPC ship (user rule, 2026-12-17; spec 23). The type is judged, never the single ship.</summary>
public interface INpcTypes
{
    NpcStanding StandingOf(string typeName);
    /// <summary>
    /// One NPC row of one list_ships read. An attack makes the type dangerous for good. A lock without an attack keeps it unknown.
    /// Time within 10 km without a lock or an attack adds up; 3 minutes in all make it peaceful.
    /// </summary>
    void Observe(string typeName, bool within10Km, bool targeting, bool attacking);
    /// <summary>A careful approach went well: this unknown type may stand near for an hour, until it locks or attacks (23, careful approach).</summary>
    void Tolerate(string typeName) { }
    bool IsTolerated(string typeName) => false;
}

/// <summary>data/npc-types.json: { "dangerous": [...], "peaceful": [...], "seconds": { type: n } }. A corrupt file is renamed to .bad and the built-in list is used.</summary>
public sealed class NpcTypes : INpcTypes
{
    public const double PeacefulAfterSeconds = 180;
    public const double MaxStepSeconds = 12;    // one observation counts at most this long, so a gap between reads is never counted as calm time
    private static readonly string[] BuiltInDangerous = ["Caird"];

    private readonly string? _file;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly HashSet<string> _dangerous = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _peaceful = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _seconds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _last = new(StringComparer.OrdinalIgnoreCase);

    public NpcTypes(string? file, TimeProvider time)
    {
        _file = file;
        _time = time;
        foreach (var t in BuiltInDangerous) _dangerous.Add(t);
        if (file is null || !File.Exists(file)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.TryGetProperty("dangerous", out var d)) foreach (var e in d.EnumerateArray()) _dangerous.Add(e.GetString() ?? throw new JsonException("dangerous"));
            if (root.TryGetProperty("peaceful", out var p)) foreach (var e in p.EnumerateArray()) _peaceful.Add(e.GetString() ?? throw new JsonException("peaceful"));
            if (root.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Object) foreach (var kv in s.EnumerateObject()) _seconds[kv.Name] = kv.Value.GetDouble();
            _peaceful.ExceptWith(_dangerous);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            _dangerous.Clear(); _peaceful.Clear(); _seconds.Clear();
            foreach (var t in BuiltInDangerous) _dangerous.Add(t);
            JsonFile.QuarantineBad(file);
        }
    }

    public NpcStanding StandingOf(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return NpcStanding.Unknown;
        lock (_lock) return _dangerous.Contains(typeName) ? NpcStanding.Dangerous : _peaceful.Contains(typeName) ? NpcStanding.Peaceful : NpcStanding.Unknown;
    }

    private readonly Dictionary<string, DateTimeOffset> _toleratedUntil = new(StringComparer.Ordinal);

    public void Tolerate(string typeName) { lock (_lock) if (!_dangerous.Contains(typeName)) _toleratedUntil[typeName] = _time.GetUtcNow() + TimeSpan.FromHours(1); }
    public bool IsTolerated(string typeName) { lock (_lock) return _toleratedUntil.TryGetValue(typeName, out var until) && _time.GetUtcNow() < until; }

    public void Observe(string typeName, bool within10Km, bool targeting, bool attacking)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return;
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (targeting || attacking) _toleratedUntil.Remove(typeName);
            var changed = false;
            _last.TryGetValue(typeName, out var before);
            _last[typeName] = now;
            if (attacking)
            {
                changed = _dangerous.Add(typeName) | _peaceful.Remove(typeName);
                _seconds.Remove(typeName);
            }
            else if (within10Km && !targeting && !_dangerous.Contains(typeName) && !_peaceful.Contains(typeName) && before != default)
            {
                var step = Math.Min(MaxStepSeconds, Math.Max(0, (now - before).TotalSeconds));
                var total = _seconds.GetValueOrDefault(typeName) + step;
                _seconds[typeName] = total;
                if (total >= PeacefulAfterSeconds) { _peaceful.Add(typeName); changed = true; }
            }
            else if (targeting) _seconds.Remove(typeName);     // a lock ends the approach: the time starts again
            if (changed || attacking || within10Km) Save();
        }
    }

    private void Save()
    {
        if (_file is null) return;
        try
        {
            var seconds = new JsonObject();
            foreach (var kv in _seconds.OrderBy(k => k.Key, StringComparer.Ordinal)) seconds[kv.Key] = Math.Round(kv.Value, 1);
            JsonFile.WriteAtomic(_file, new JsonObject
            {
                ["dangerous"] = new JsonArray(_dangerous.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)x).ToArray()),
                ["peaceful"] = new JsonArray(_peaceful.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)x).ToArray()),
                ["seconds"] = seconds,
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a cache of what was seen */ }
    }
}
