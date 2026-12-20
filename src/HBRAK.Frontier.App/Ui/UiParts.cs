using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.App.Ui;

/// <summary>What a call of the page gets back. The body is always JSON, <c>{error}</c> for a refusal.</summary>
internal sealed record ApiResult(int Status, JsonNode? Body)
{
    public static ApiResult Ok(JsonNode? body = null) => new(200, body ?? new JsonObject());
    public static ApiResult Bad(string error) => new(400, new JsonObject { ["error"] = error });
    public static ApiResult NotFound() => new(404, new JsonObject { ["error"] = "That does not exist (any more)." });
}

/// <summary>Everything the web host knows about the app. The host never touches the game or the orchestrator, only this.</summary>
internal interface ISession : IAsyncDisposable
{
    event Action? Changed;
    void Start(CancellationToken ct);
    JsonObject State();
    Task<ApiResult> AutoAsync(bool on);
    Task<ApiResult> AddJobAsync(JsonElement body);
    Task<ApiResult> RemoveAsync(string id);
    Task<ApiResult> MoveAsync(string id, int to);
    Task<ApiResult> RetryAsync(string id);
    Task<ApiResult> RunQueueAsync();
    Task<ApiResult> SkipAsync();
    Task<ApiResult> StopAsync();
    Task<ApiResult> ParkAsync();
    Task<ApiResult> FleeAsync();
    Task<ApiResult> TakeOverAsync();
    Task<ApiResult> ResumeAsync();
    Task<ApiResult> AnswerAsync(string id, int index);
    Task<ApiResult> ConnectAsync(string action);
    JsonArray Items(string query);
    JsonArray Places();
    /// <summary>The user's bases: number, system, home. Never the position: it is secret.</summary>
    JsonArray Bases() => [];
    Task<ApiResult> SetHomeAsync(int number) => Task.FromResult(ApiResult.Bad("There is no such base."));
}

/// <summary>The messages shown at the bottom of the page: the last 200, newest last.</summary>
internal sealed class LogBook(TimeProvider time)
{
    private readonly object _lock = new();
    private readonly List<(DateTimeOffset At, string Text, string Kind)> _items = new();
    public event Action? Changed;

    public void Add(string kind, string text)
    {
        text = Text.Clean(text, 400);
        if (text.Length == 0) return;
        lock (_lock)
        {
            if (_items.Count > 0 && _items[^1].Text == text && _items[^1].Kind == kind) return;
            _items.Add((time.GetUtcNow(), text, kind));
            if (_items.Count > 200) _items.RemoveRange(0, _items.Count - 200);
        }
        Changed?.Invoke();
    }

    public JsonArray ToJson()
    {
        lock (_lock)
            return new JsonArray(_items.TakeLast(60).Select(i => (JsonNode)new JsonObject { ["at"] = i.At.ToString("O", CultureInfo.InvariantCulture), ["text"] = i.Text, ["kind"] = i.Kind }).ToArray());
    }
}

/// <summary>The orchestrator's lines go to the log. The status line is not repeated there.</summary>
internal sealed class UiFeed(LogBook log, Func<string, string> names) : IUserFeed
{
    public void Info(string text) => log.Add("info", names(text));
    public void Alert(string key, string text) { _ = key; log.Add("warn", names(text)); }
    public void Status(string line) { }
}

/// <summary>The page as one place where a question can be answered (spec 24: the first answer counts; the others are closed).</summary>
internal sealed class WebChoiceChannel(TimeProvider time) : IChoiceChannel
{
    private sealed record Pending(string Id, string Text, IReadOnlyList<string> Options, DateTimeOffset? ExpiresAt, TaskCompletionSource<int?> Done);
    private readonly object _lock = new();
    private Pending? _cur;
    private int _serial;
    public event Action? Changed;
    public string Name => "the page";

    public async Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct)
    {
        var p = new Pending("q" + Interlocked.Increment(ref _serial).ToString(CultureInfo.InvariantCulture), Text.Clean(question, 600), options.Select(o => Text.Clean(o, 40)).ToList(),
            timeout == Timeout.InfiniteTimeSpan ? null : time.GetUtcNow() + timeout, new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_lock) _cur = p;
        Changed?.Invoke();
        using var reg = ct.Register(() => p.Done.TrySetResult(null));
        using var timer = timeout == Timeout.InfiniteTimeSpan ? null : time.CreateTimer(_ => p.Done.TrySetResult(null), null, timeout, Timeout.InfiniteTimeSpan);
        return await p.Done.Task.ConfigureAwait(false);
    }

    public Task ClosedAsync(string question, IReadOnlyList<string> options, string? winner, int? index)
    {
        bool had;
        lock (_lock) { had = _cur is not null; _cur = null; }
        if (had) Changed?.Invoke();
        return Task.CompletedTask;
    }

    public bool Answer(string id, int index)
    {
        Pending? p;
        lock (_lock) p = _cur;
        if (p is null || p.Id != id || index < 0 || index >= p.Options.Count) return false;
        return p.Done.TrySetResult(index);
    }

    public JsonObject? ToJson()
    {
        Pending? p;
        lock (_lock) p = _cur;
        if (p is null) return null;
        return new JsonObject
        {
            ["id"] = p.Id, ["text"] = p.Text, ["options"] = new JsonArray(p.Options.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray()),
            ["expiresAt"] = p.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>Names, kinds and units of what a job can ask for. Works without the game: names from data/type-names.json, kinds from the recipe tables in data/static.</summary>
internal sealed class ItemCatalog
{
    public sealed record Entry(int TypeId, string Name, string Kind, string Unit);
    private readonly object _lock = new();
    private readonly Dictionary<int, string> _names = new();
    private readonly Dictionary<int, Entry> _kinds = new();
    private WorldSnapshot? _world;

    public ItemCatalog(string dataDir)
    {
        try { LoadNames(Path.Combine(dataDir, "type-names.json")); } catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        try { LoadStatic(Path.Combine(dataDir, "static")); } catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    public ItemCatalog() { }

    public void Add(int typeId, string name, string kind, string unit) { lock (_lock) { _names[typeId] = name; _kinds[typeId] = new Entry(typeId, name, kind, unit); } }

    private void LoadNames(string path)
    {
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
        foreach (var p in doc.RootElement.EnumerateObject())
            if (int.TryParse(p.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && p.Value.ValueKind == JsonValueKind.String) _names[id] = p.Value.GetString() ?? "";
    }

    private static JsonElement? Read(string dir, string file)
    {
        string p = Path.Combine(dir, file);
        if (!File.Exists(p)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(p));
        return doc.RootElement.Clone();
    }

    private void LoadStatic(string dir)
    {
        if (Read(dir, "recipe.json") is not { ValueKind: JsonValueKind.Object } recipes || Read(dir, "recipeOutput.json") is not { ValueKind: JsonValueKind.Object } outs) return;
        var inputs = new HashSet<int>();
        var outputs = new HashSet<int>();
        if (Read(dir, "recipeInput.json") is { ValueKind: JsonValueKind.Object } ins)
            foreach (var r in ins.EnumerateObject())
                if (r.Value.TryGetProperty("inputs", out var arr)) foreach (var i in arr.EnumerateArray()) if (i.TryGetProperty("typeID", out var t) && t.TryGetInt32(out int id)) inputs.Add(id);
        foreach (var r in outs.EnumerateObject())
        {
            string kind = recipes.TryGetProperty(r.Name, out var rec) && rec.TryGetProperty("recipeType", out var rt) && rt.GetString() == "reprocessing" ? "material" : "item";
            if (r.Value.TryGetProperty("outputs", out var arr))
                foreach (var o in arr.EnumerateArray())
                    if (o.TryGetProperty("typeID", out var t) && t.TryGetInt32(out int id))
                    {
                        outputs.Add(id);
                        if (_names.TryGetValue(id, out var name) && (!_kinds.TryGetValue(id, out var old) || old.Kind != "material")) _kinds[id] = new Entry(id, name, kind, kind == "material" ? "kg" : "units");
                    }
        }
        foreach (int id in inputs) if (!outputs.Contains(id) && _names.TryGetValue(id, out var name)) _kinds[id] = new Entry(id, name, "ore", "units");
    }

    /// <summary>The live recipes add what the static tables do not know.</summary>
    public void Update(WorldSnapshot w)
    {
        lock (_lock)
        {
            _world = w;
            foreach (var (id, n) in w.TypeNames) _names[id] = n;
            var outputs = new HashSet<int>(w.Recipes.SelectMany(r => r.Outputs.Select(o => o.TypeId)));
            foreach (var r in w.Recipes)
                foreach (var o in r.Outputs)
                    if (_names.TryGetValue(o.TypeId, out var name)) _kinds[o.TypeId] = new Entry(o.TypeId, name, r.Kind == RecipeKind.Refine ? "material" : "item", o.Unit == MaterialUnit.Kg ? "kg" : "units");
            foreach (var r in w.Recipes)
                foreach (var i in r.Inputs)
                    foreach (int t in i.TypeId is int one ? [one] : i.QualifyingTypeIds)
                        if (!outputs.Contains(t) && _names.TryGetValue(t, out var name) && !_kinds.ContainsKey(t)) _kinds[t] = new Entry(t, name, "ore", "units");
        }
    }

    public WorldSnapshot? World { get { lock (_lock) return _world; } }

    public string NameOf(int? typeId)
    {
        if (typeId is not int id) return "?";
        lock (_lock) return _names.TryGetValue(id, out var n) && n.Length > 0 ? Text.Clean(n, 60) : "an unknown item";
    }

    public Entry? Find(int typeId) { lock (_lock) return _kinds.TryGetValue(typeId, out var e) ? e : null; }

    public IReadOnlyList<Entry> Search(string q, int max = 20)
    {
        q = (q ?? "").Trim();
        lock (_lock)
            return _kinds.Values.Where(e => e.Name.Length > 0 && (q.Length == 0 || e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => e.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(e => e.Kind == "item" ? 1 : 0).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    /// <summary>One sentence when a job can never work, else null (spec 25, jobs rule 4).</summary>
    public string? Validate(ManualKind kind, int? typeId, string? placeId, double amount)
    {
        _ = placeId;
        if (kind is ManualKind.Get or ManualKind.Search)
        {
            if (typeId is not int id) return "Choose what to get.";
            var e = Find(id);
            if (e is null) return $"{NameOf(id)} is not something the app can get.";
            if (kind == ManualKind.Search && e.Kind != "ore") return $"{e.Name} is not an ore, so there is nothing to search for.";
            if (kind == ManualKind.Get && World is { } w)
            {
                double room = w.Containers.Where(c => !c.Dedicated).Sum(c => Math.Max(0, c.Capacity));
                if (w.VolumePerUnit.TryGetValue(id, out double vol) && vol > 0 && room > 0 && amount * vol > room)
                    return $"{amount.ToString("#,0.##", CultureInfo.InvariantCulture)} {e.Name} does not fit in the hold ({room.ToString("#,0", CultureInfo.InvariantCulture)} m3).";
            }
        }
        return null;
    }
}
