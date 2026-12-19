using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Automation.Orchestration;

// Spec 25: the jobs a person puts in a queue. No game, no clock of its own beyond the time provider: a plain, separately testable class.

public enum ManualKind { Get, Go, Home, Search, Rest, Dock, Undock }
public enum ManualState { Waiting, Running, Paused, Done, Failed }

public sealed record ManualJob(string Id, ManualKind Kind, int? TypeId, string? PlaceId, double Amount, double? GoalStock, ManualState State, string? Text, DateTimeOffset AddedAt);

public interface IJobQueue
{
    IReadOnlyList<ManualJob> All { get; }
    (ManualJob? Job, string? Refused) Add(ManualKind kind, int? typeId, string? placeId, double amount);
    bool Remove(string id);
    bool Move(string id, int to);
    bool Retry(string id);
    event Action Changed;
}

/// <summary>
/// <c>data/queue.json</c>: atomic writes, a corrupt file goes to <c>.bad</c>, at most 50 entries. A job that was waiting or running when the app ended comes back <see cref="ManualState.Paused"/>:
/// nothing starts before the user says so (<see cref="Arm"/>). Done jobs stay in <see cref="All"/> for this session only.
/// </summary>
public sealed class JobQueue : IJobQueue
{
    public const int MaxEntries = 50;
    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Func<ManualKind, int?, string?, double, string?>? _validate;
    private List<ManualJob> _jobs = new();
    private int _counter;
    private bool _armed;

    /// <param name="path">null = memory only.</param>
    /// <param name="validate">Returns one sentence when the job can never work (unknown ore, amount too large for the hold, ...), else null.</param>
    public JobQueue(string? path, TimeProvider time, Func<ManualKind, int?, string?, double, string?>? validate = null)
    {
        _path = path;
        _time = time;
        _validate = validate;
        Load();
    }

    public event Action? Changed;

    public IReadOnlyList<ManualJob> All { get { lock (_lock) return _jobs.ToList(); } }

    /// <summary>The jobs the user still has to see: not done.</summary>
    public IReadOnlyList<ManualJob> Open { get { lock (_lock) return _jobs.Where(j => j.State != ManualState.Done).ToList(); } }

    /// <summary>True after the user pressed Auto or Run queue: new jobs wait to be taken, they are not paused.</summary>
    public bool Armed { get { lock (_lock) return _armed; } }

    public ManualJob? Get(string id) { lock (_lock) return _jobs.FirstOrDefault(j => j.Id == id); }

    public (ManualJob? Job, string? Refused) Add(ManualKind kind, int? typeId, string? placeId, double amount)
    {
        string? refused = Check(kind, typeId, placeId, amount);
        if (refused is null && _validate is not null)
        {
            try { refused = _validate(kind, typeId, placeId, amount); }
            catch (Exception) { refused = null; }
        }
        if (refused is not null) return (null, refused);
        ManualJob job;
        lock (_lock)
        {
            if (_jobs.Count(j => j.State != ManualState.Done) >= MaxEntries) return (null, $"The queue is full ({MaxEntries} jobs). Remove one first.");
            job = new ManualJob("j" + (++_counter).ToString(CultureInfo.InvariantCulture), kind, typeId, placeId, kind == ManualKind.Get ? amount : 0, null,
                _armed ? ManualState.Waiting : ManualState.Paused, null, _time.GetUtcNow());
            _jobs.Add(job);
            Save();
        }
        Changed?.Invoke();
        return (job, null);
    }

    private static string? Check(ManualKind kind, int? typeId, string? placeId, double amount)
    {
        switch (kind)
        {
            case ManualKind.Get:
                if (typeId is null) return "Choose what to get.";
                if (double.IsNaN(amount) || double.IsInfinity(amount) || amount <= 0) return "The amount must be more than zero.";
                if (amount > 1_000_000_000) return "That amount is too large.";
                break;
            case ManualKind.Search:
                if (typeId is null) return "Choose the ore to search for.";
                break;
            case ManualKind.Go:
                if (string.IsNullOrWhiteSpace(placeId)) return "Choose a place first.";
                break;
            case ManualKind.Dock:
                if (!long.TryParse(placeId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long ball) || ball <= 0) return "Choose a dock first.";
                break;
        }
        return null;
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            int i = _jobs.FindIndex(j => j.Id == id);
            if (i < 0 || _jobs[i].State == ManualState.Running) return false;
            _jobs.RemoveAt(i);
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary><paramref name="to"/> is a place in the list the user sees (every job that is not done).</summary>
    public bool Move(string id, int to)
    {
        lock (_lock)
        {
            var open = _jobs.Where(j => j.State != ManualState.Done).ToList();
            int from = open.FindIndex(j => j.Id == id);
            if (from < 0 || to < 0 || to >= open.Count) return false;
            if (open[from].State == ManualState.Running || open[to].State == ManualState.Running) return false;   // the running job keeps its place
            var job = open[from];
            open.RemoveAt(from);
            open.Insert(to, job);
            _jobs = _jobs.Where(j => j.State == ManualState.Done).Concat(open).ToList();
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    public bool Retry(string id)
    {
        bool armed = Armed;
        return Update(id, j => j with { State = armed ? ManualState.Waiting : ManualState.Paused, Text = null }, only: ManualState.Failed);
    }

    // ------------------------------------------------------------------ for the orchestrator and the host

    /// <summary>The user pressed Auto or Run queue: paused jobs wait to be taken.</summary>
    public void Arm()
    {
        lock (_lock)
        {
            _armed = true;
            _jobs = _jobs.Select(j => j.State == ManualState.Paused ? j with { State = ManualState.Waiting } : j).ToList();
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Stop: whatever waits or runs is paused. Nothing starts until <see cref="Arm"/>.</summary>
    public void Disarm()
    {
        lock (_lock)
        {
            _armed = false;
            _jobs = _jobs.Select(j => j.State is ManualState.Waiting or ManualState.Running ? j with { State = ManualState.Paused } : j).ToList();
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Replaces a job in place. <paramref name="only"/>: the change counts only for a job in that state.</summary>
    public bool Update(string id, Func<ManualJob, ManualJob> change, ManualState? only = null)
    {
        lock (_lock)
        {
            int i = _jobs.FindIndex(j => j.Id == id);
            if (i < 0 || only is { } o && _jobs[i].State != o) return false;
            var next = change(_jobs[i]);
            if (next == _jobs[i]) return true;
            _jobs[i] = next;
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    public bool SetState(string id, ManualState state, string? text = null) => Update(id, j => j with { State = state, Text = text });

    /// <summary>The job moves to the end of the queue and waits again (skip).</summary>
    public bool MoveToEnd(string id, string? text = null)
    {
        lock (_lock)
        {
            int i = _jobs.FindIndex(j => j.Id == id);
            if (i < 0) return false;
            var j = _jobs[i] with { State = _armed ? ManualState.Waiting : ManualState.Paused, Text = text };
            _jobs.RemoveAt(i);
            _jobs.Add(j);
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    public ManualJob? Running { get { lock (_lock) return _jobs.FirstOrDefault(j => j.State == ManualState.Running); } }

    public ManualJob? NextWaiting { get { lock (_lock) return _jobs.FirstOrDefault(j => j.State == ManualState.Waiting); } }

    // ------------------------------------------------------------------ file

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("not an object");
            var list = new List<ManualJob>();
            if (doc.RootElement.TryGetProperty("counter", out var c) && c.TryGetInt32(out int cnt)) _counter = cnt;
            foreach (var e in doc.RootElement.GetProperty("jobs").EnumerateArray())
            {
                var state = Enum.Parse<ManualState>(e.GetProperty("state").GetString()!, true);
                if (state == ManualState.Done) continue;
                if (state is ManualState.Waiting or ManualState.Running) state = ManualState.Paused;
                var kind = Enum.Parse<ManualKind>(e.GetProperty("kind").GetString()!, true);
                string id = e.GetProperty("id").GetString()!;
                if (id.Length == 0 || id == "run") throw new JsonException("bad id");
                list.Add(new ManualJob(id, kind,
                    e.TryGetProperty("typeId", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : null,
                    e.TryGetProperty("placeId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
                    e.GetProperty("amount").GetDouble(),
                    e.TryGetProperty("goalStock", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetDouble() : null,
                    state,
                    e.TryGetProperty("text", out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null,
                    DateTimeOffset.Parse(e.GetProperty("addedAt").GetString()!, CultureInfo.InvariantCulture)));
            }
            _jobs = list.Take(MaxEntries).ToList();
            foreach (var j in _jobs) if (j.Id.Length > 1 && int.TryParse(j.Id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)) _counter = Math.Max(_counter, n);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {
            _jobs = new List<ManualJob>();
            try { File.Move(_path, _path + ".bad", true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            var root = new JsonObject
            {
                ["counter"] = _counter,
                ["jobs"] = new JsonArray(_jobs.Where(j => j.State != ManualState.Done).Select(j => (JsonNode)new JsonObject
                {
                    ["id"] = j.Id, ["kind"] = j.Kind.ToString(), ["typeId"] = j.TypeId, ["placeId"] = j.PlaceId, ["amount"] = j.Amount, ["goalStock"] = j.GoalStock,
                    ["state"] = j.State.ToString(), ["text"] = j.Text, ["addedAt"] = j.AddedAt.ToString("O", CultureInfo.InvariantCulture),
                }).ToArray()),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString());
            File.Move(tmp, _path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the queue still works in memory */ }
    }
}
