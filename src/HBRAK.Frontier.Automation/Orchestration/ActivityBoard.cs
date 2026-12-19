using System.Globalization;

namespace HBRAK.Frontier.Automation.Orchestration;

// Spec 25: what the app does now, in single steps, and what comes next. Jobs write, the UI reads. Writing never waits and never throws.

public enum StepStatus { Next, Doing, Done, Failed, Skipped }

/// <summary>One line of the plan of a job. <see cref="Role"/> is what jobs report to ("fly", "mine", "pick", ...); a role used again finds the next free line of that role.</summary>
public sealed record ActivityStep(string Id, string Role, string Text, StepStatus State, double? Done = null, double? Total = null, string? Unit = null, string? Detail = null);

/// <summary><see cref="Finished"/>: the job is over and its lines stay in view for a moment, all done.</summary>
public sealed record NowInfo(string Title, bool Manual, string? JobId, double? Done, double? Total, string? Unit, DateTimeOffset Since, IReadOnlyList<ActivityStep> Steps, bool Finished = false);
public sealed record AlongsideItem(string Title, double? Done, double? Total, string? Unit, DateTimeOffset? EndsAt);
public sealed record AutoNextItem(string Title, string Why);

/// <summary>Spec 25 rule 4: jobs report through this; every parameter that takes one is optional, so existing callers and tests keep working. Never waits, never throws.</summary>
public interface IStepReporter
{
    void Start(string id, string text);
    void Progress(string id, double done, double? total, string? unit);
    void End(string id, StepStatus state, string? text);
}

public sealed class NullStepReporter : IStepReporter
{
    public static readonly NullStepReporter Instance = new();
    public void Start(string id, string text) { }
    public void Progress(string id, double done, double? total, string? unit) { }
    public void End(string id, StepStatus state, string? text) { }
}

public interface IActivityBoard : IStepReporter
{
    NowInfo? Now { get; }
    IReadOnlyList<AlongsideItem> Alongside { get; }
    IReadOnlyList<AutoNextItem> AutoNext { get; }
    event Action Changed;

    /// <summary>A new Now: all steps known from the start.</summary>
    void Begin(string title, bool manual, string? jobId, IReadOnlyList<ActivityStep> steps, double? total, string? unit);
    /// <summary>A new plan: finished lines stay as they are, the lines still to do are replaced.</summary>
    void Plan(IReadOnlyList<ActivityStep> steps);
    /// <summary>The progress of the whole job (the Now line).</summary>
    void JobProgress(double done, double? total, string? unit);
    void Title(string title);
    /// <summary>For a job whose goal is an ore, the mined number is the progress of the whole job.</summary>
    void MineDrivesJob(bool on);
    void End();
    /// <summary>The job is done: every line is done (what was not needed is skipped) and the whole stays visible for a short while, then it goes. A new Begin replaces it at once.</summary>
    void Complete();
    /// <summary>While a safety event lasts it replaces Now ("Escaping from 6 Caird"). null ends it.</summary>
    void Override(string? text);
    string? OverrideText { get; }
    void SetAlongside(IReadOnlyList<AlongsideItem> items);
    void SetAutoNext(IReadOnlyList<AutoNextItem> items);
}

public sealed class ActivityBoard(TimeProvider time) : IActivityBoard
{
    private readonly object _lock = new();
    private string? _title, _jobId, _unit, _override;
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(10);
    private bool _manual, _active, _mineDrives, _finished;
    private DateTimeOffset _finishedAt;
    private ITimer? _lingerTimer;
    private double? _done, _total;
    private DateTimeOffset _since;
    private List<ActivityStep> _steps = new();
    private int _serial;
    private IReadOnlyList<AlongsideItem> _alongside = [];
    private IReadOnlyList<AutoNextItem> _autoNext = [];
    public event Action? Changed;

    public NowInfo? Now
    {
        get
        {
            lock (_lock)
                return !_active || _finished && time.GetUtcNow() - _finishedAt >= Linger ? null : new NowInfo(_title ?? "", _manual, _jobId, _done, _total, _unit, _since, _steps.ToList(), _finished);
        }
    }

    public IReadOnlyList<AlongsideItem> Alongside { get { lock (_lock) return _alongside; } }
    public IReadOnlyList<AutoNextItem> AutoNext { get { lock (_lock) return _autoNext; } }
    public string? OverrideText { get { lock (_lock) return _override; } }

    private void Edit(Action a)
    {
        try { lock (_lock) a(); } catch (Exception) { return; }
        try { Changed?.Invoke(); } catch (Exception) { }
    }

    public void Begin(string title, bool manual, string? jobId, IReadOnlyList<ActivityStep> steps, double? total, string? unit) => Edit(() =>
    {
        _active = true; _finished = false; _mineDrives = false; _title = title; _manual = manual; _jobId = jobId; _total = total; _unit = unit; _done = total is null ? null : 0; _since = time.GetUtcNow();
        _steps = steps.Select(s => s with { Id = NewId(s.Id) }).ToList();
    });

    private string NewId(string id) => id.Length > 0 ? id : "s" + (++_serial).ToString(CultureInfo.InvariantCulture);

    public void Plan(IReadOnlyList<ActivityStep> steps) => Edit(() =>
    {
        if (!_active || _finished) return;
        var finished = _steps.Where(s => s.State is StepStatus.Done or StepStatus.Failed or StepStatus.Skipped).ToList();
        var doing = _steps.Where(s => s.State == StepStatus.Doing).ToList();
        var merged = new List<ActivityStep>(finished);
        // a line that is doing stays; a planned line with the same id as a finished or running one is not added again
        var known = new HashSet<string>(finished.Concat(doing).Select(s => s.Id), StringComparer.Ordinal);
        var fresh = steps.Where(s => !known.Contains(s.Id)).Select(s => s with { State = StepStatus.Next }).ToList();
        // keep the order of the new plan, with running lines at the place they had in it
        var order = steps.Select(s => s.Id).ToList();
        var all = merged.Concat(doing).Concat(fresh).ToList();
        _steps = all.Select((s, i) => (s, i, k: order.IndexOf(s.Id)))
            .OrderBy(x => x.s.State is StepStatus.Done or StepStatus.Failed or StepStatus.Skipped ? 0 : 1)
            .ThenBy(x => x.k < 0 ? (x.s.State == StepStatus.Doing ? -1 : int.MaxValue) : x.k).ThenBy(x => x.i).Select(x => x.s).ToList();
    });

    public void JobProgress(double done, double? total, string? unit) => Edit(() => { if (!_active) return; _done = done; if (total is not null) _total = total; if (unit is not null) _unit = unit; });
    public void Title(string title) => Edit(() => { if (_active) _title = title; });
    public void MineDrivesJob(bool on) => Edit(() => _mineDrives = on);
    public void End() => Edit(() => { if (_finished && time.GetUtcNow() - _finishedAt < Linger) return; Clear(); });

    private void Clear() { _active = false; _finished = false; _steps = new(); _title = null; _jobId = null; _done = _total = null; }

    public void Complete() => Edit(() =>
    {
        if (!_active || _finished) return;
        _steps = _steps.Select(s => s.State == StepStatus.Doing ? s with { State = StepStatus.Done } : s.State == StepStatus.Next ? s with { State = StepStatus.Skipped, Detail = "not needed" } : s).ToList();
        if (_total is double t) _done = t;
        _finished = true;
        _finishedAt = time.GetUtcNow();
        _lingerTimer?.Dispose();
        _lingerTimer = time.CreateTimer(_ => Edit(() => { if (_finished && time.GetUtcNow() - _finishedAt >= Linger) Clear(); }), null, Linger + TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
    });
    public void Override(string? text) => Edit(() => _override = string.IsNullOrWhiteSpace(text) ? null : text);
    public void SetAlongside(IReadOnlyList<AlongsideItem> items) => Edit(() => _alongside = items);
    public void SetAutoNext(IReadOnlyList<AutoNextItem> items) => Edit(() => _autoNext = items);

    // ------------------------------------------------------------------ the reporter

    private int Find(string id, params StepStatus[] states)
    {
        int i = _steps.FindIndex(s => s.Id == id && states.Contains(s.State));
        return i >= 0 ? i : _steps.FindIndex(s => s.Role == id && states.Contains(s.State));
    }

    public void Start(string id, string text) => Edit(() =>
    {
        if (_finished) Clear();   // a new report after a finished job starts a new Now
        if (!_active) { _active = true; _title ??= text; _since = time.GetUtcNow(); _steps = new(); }
        int i = Find(id, StepStatus.Doing);
        if (i < 0) i = Find(id, StepStatus.Next);
        if (i >= 0) { _steps[i] = _steps[i] with { State = StepStatus.Doing, Text = text.Length > 0 ? text : _steps[i].Text }; return; }
        var s = new ActivityStep("a" + (++_serial).ToString(CultureInfo.InvariantCulture), id, text, StepStatus.Doing);
        int at = id switch   // "Wait in the shade" comes before mining, a search before the flight
        {
            "shade" => _steps.FindIndex(x => x.Role == "mine" && x.State == StepStatus.Next),
            "search" => _steps.FindIndex(x => x.Role == "fly" && x.State == StepStatus.Next),
            _ => -1,
        };
        if (at >= 0) _steps.Insert(at, s); else _steps.Add(s);
    });

    public void Progress(string id, double done, double? total, string? unit) => Edit(() =>
    {
        if (_finished) return;
        int i = Find(id, StepStatus.Doing);
        if (i < 0) return;
        _steps[i] = _steps[i] with { Done = done, Total = total ?? _steps[i].Total, Unit = unit ?? _steps[i].Unit };
        if (_mineDrives && _steps[i].Role == "mine" && _active) _done = Math.Max(_done ?? 0, done);
    });

    public void End(string id, StepStatus state, string? text) => Edit(() =>
    {
        if (_finished) return;
        int i = Find(id, StepStatus.Doing);
        if (i < 0) i = Find(id, StepStatus.Next);
        if (i < 0)
        {
            if (!_active || state == StepStatus.Skipped) return;
            _steps.Add(new ActivityStep("a" + (++_serial).ToString(CultureInfo.InvariantCulture), id, text ?? id, state));
            return;
        }
        var s = _steps[i];
        _steps[i] = s with { State = state, Detail = state is StepStatus.Failed or StepStatus.Skipped ? text ?? s.Detail : s.Detail };
        if (state == StepStatus.Done && s.Unit == "km to go") _steps[i] = _steps[i] with { Done = null, Total = null, Unit = null };   // arrived: nothing left to go
    });
}
