using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Automation.Orchestration;

public sealed record RunEnd(string Reason, bool Ok);

public interface IUserFeed { void Info(string text); void Alert(string key, string text); void Status(string line); }

public interface ISessionState
{
    IReadOnlySet<string> ActiveGoals { get; set; }
    IReadOnlyDictionary<(int, int, int), double> YieldFactors { get; }
    void SetYield(int recipeId, int materialTypeId, int outputTypeId, double factor);
    void Save();
}

/// <summary>data/state.json: the hysteresis of the goals and the measured yields (entries expire after 24 h). Written atomically; a corrupt file is renamed to .bad and the state starts empty.</summary>
public sealed class FileSessionState : ISessionState
{
    private static readonly TimeSpan Expiry = TimeSpan.FromHours(24);
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<(int, int, int), (double Factor, DateTimeOffset At)> _yields = new();
    private IReadOnlySet<string> _active = new HashSet<string>(StringComparer.Ordinal);

    public FileSessionState(string path, TimeProvider time)
    {
        _path = path;
        _time = time;
        Load();
    }

    public IReadOnlySet<string> ActiveGoals
    {
        get { lock (_lock) return _active; }
        set { lock (_lock) _active = new HashSet<string>(value, StringComparer.Ordinal); }
    }

    public IReadOnlyDictionary<(int, int, int), double> YieldFactors
    {
        get
        {
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                foreach (var k in _yields.Where(y => now - y.Value.At > Expiry).Select(y => y.Key).ToList()) _yields.Remove(k);
                return _yields.ToDictionary(y => y.Key, y => y.Value.Factor);
            }
        }
    }

    public void SetYield(int recipeId, int materialTypeId, int outputTypeId, double factor)
    {
        lock (_lock) _yields[(recipeId, materialTypeId, outputTypeId)] = (factor, _time.GetUtcNow());
    }

    public void Save()
    {
        try
        {
            JsonObject root;
            lock (_lock)
            {
                root = new JsonObject
                {
                    ["active"] = new JsonArray(_active.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["yields"] = new JsonArray(_yields.OrderBy(y => y.Key).Select(y => (JsonNode)new JsonObject
                    {
                        ["recipe"] = y.Key.Item1, ["material"] = y.Key.Item2, ["output"] = y.Key.Item3, ["factor"] = y.Value.Factor,
                        ["at"] = y.Value.At.ToString("O", CultureInfo.InvariantCulture),
                    }).ToArray()),
                };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString());
            File.Move(tmp, _path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* best effort: the state is only a hint */ }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("not an object");
            var active = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var s in a.EnumerateArray()) if (s.ValueKind == JsonValueKind.String && s.GetString() is { } v) active.Add(v);
            _active = active;
            if (root.TryGetProperty("yields", out var ys) && ys.ValueKind == JsonValueKind.Array)
                foreach (var y in ys.EnumerateArray())
                    _yields[(y.GetProperty("recipe").GetInt32(), y.GetProperty("material").GetInt32(), y.GetProperty("output").GetInt32())] =
                        (y.GetProperty("factor").GetDouble(), DateTimeOffset.Parse(y.GetProperty("at").GetString()!, CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _active = new HashSet<string>(StringComparer.Ordinal);
            _yields.Clear();
            try { File.Move(_path, _path + ".bad", true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
