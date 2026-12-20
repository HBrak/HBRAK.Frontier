using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Orchestration;

namespace HBRAK.Frontier.App.Ui;

/// <summary>
/// <c>ui --demo</c>: the real web host on a made-up ship with changing sample data, so the page can be tried without the game.
/// This class knows nothing of the game: no transport, no startup, no host context, no config. It only moves numbers.
/// </summary>
internal sealed class DemoSession : ISession
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(600);
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly ItemCatalog _catalog = new();
    private readonly JobQueue _queue;
    private readonly ActivityBoard _board;
    private readonly WebChoiceChannel _web;
    private readonly LogBook _log;
    private readonly UiModel _m;
    private readonly object _lock = new();
    private CancellationTokenSource? _life;
    private Task _loop = Task.CompletedTask;
    private bool _auto, _running, _skip;
    private double _fuel = 1620, _cargo = 41, _hull = 0.94, _temp = 301;
    private string? _jobId;
    private string[] _stepIds = [];
    private int _step, _tick;
    private int _autoRound;
    private bool _asked;

    public event Action? Changed;

    public DemoSession()
    {
        _catalog.Add(1001, "Iron", "material", "kg");
        _catalog.Add(1002, "Copper", "material", "kg");
        _catalog.Add(1003, "Bloom", "ore", "units");
        _catalog.Add(1004, "Floe", "ore", "units");
        _catalog.Add(1005, "Bitumen", "ore", "units");
        _catalog.Add(1006, "Printed Circuit", "item", "units");
        _queue = new JobQueue(null, _time, _catalog.Validate);
        _board = new ActivityBoard(_time);
        _web = new WebChoiceChannel(_time);
        _log = new LogBook(_time);
        _m = new UiModel(_time, _catalog, _queue, _board, _web, _log);
        _m.Changed += () => Changed?.Invoke();
        _m.Hook();
        _m.PlaceName = id => id switch { "demo-crossing" => "Crossing", "demo-belt" => "The Belt", _ => id };
        _m.Connection = new ConnectionInfo("connected", "Demo: this is made-up data, there is no game.", null);
        _m.Ship = Ship();
        _m.Tier = new TierInfo(5, 11, "Ore and fuel", [("A mining laser is fitted", true), ("The hold has room for 300 m³", true), ("1,000 kg of fuel in the tank", false), ("Bloom has been mined", false)]);
        _m.Goals = ["Fuel: keep at least 1,000, fill up to 2,500", "Bloom: keep at least 60, fill up to 120"];
        _log.Add("info", "This is the demo. Nothing here touches a game.");
        _queue.Add(ManualKind.Get, 1003, null, 60);
        _queue.Add(ManualKind.Get, 1001, null, 5000);
    }

    public JsonObject State() => _m.ToJson();

    public void Start(CancellationToken ct)
    {
        _life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => LoopAsync(_life.Token));
    }

    public async ValueTask DisposeAsync()
    {
        _life?.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
    }

    private ShipInfo Ship() => new(_fuel, 1997, _cargo, 349.8, _hull, _running || _auto, "Crossing", _temp);

    private async Task LoopAsync(CancellationToken ct)
    {
        var rnd = new Random(5317);
        try
        {
            while (true)
            {
                await Task.Delay(Tick, _time, ct).ConfigureAwait(false);
                lock (_lock) Step(rnd);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Step(Random rnd)
    {
        _tick++;
        _temp = Math.Clamp(_temp + (_running || _auto ? 0.6 : -0.4) + (rnd.NextDouble() - 0.5), 285, 330);
        if (_running || _auto) _fuel = Math.Max(400, _fuel - 0.4);
        if (!(_running || _auto)) { _m.Ship = Ship(); _m.Resting = true; return; }
        _m.Resting = false;

        var job = _queue.Running;
        if (job is null && _queue.NextWaiting is { } next)
        {
            _queue.SetState(next.Id, ManualState.Running);
            job = _queue.Get(next.Id);
            StartJob(job!);
        }
        if (job is null)
        {
            if (!_auto) { _running = false; _board.End(); _log.Add("info", "The queue is empty and auto mode is off: the ship switches off."); _m.Active = false; _m.Ship = Ship(); return; }
            AutoStep(rnd);
        }
        else Advance(job, rnd);
        _m.Ship = Ship();
        if (_auto && !_asked && _tick > 25)
        {
            _asked = true;
            _ = Task.Run(async () =>
            {
                var race = new ChoiceRace();
                race.Add(_web);
                var a = await race.ChooseAsync("Mine Bitumen at The Belt, 38 km away?", ["Yes", "No"], TimeSpan.FromMinutes(2), CancellationToken.None).ConfigureAwait(false);
                _log.Add("info", a == 0 ? "You said yes: Bitumen at The Belt is allowed." : "No answer was given; nothing was done.");
            });
        }
    }

    private static string[] StepsFor(ManualKind kind, bool material) => kind switch
    {
        ManualKind.Get => material ? ["fly", "mine", "pick", "refine", "collect", "haul"] : ["fly", "mine", "pick", "haul"],
        ManualKind.Go => ["fly"],
        ManualKind.Search => ["search"],
        ManualKind.Home => ["fly"],
        _ => ["rest"],
    };

    private void StartJob(ManualJob job)
    {
        var e = _catalog.Find(job.TypeId ?? 0);
        string name = e?.Name ?? "that";
        bool material = e?.Kind == "material";
        _jobId = job.Id;
        _stepIds = StepsFor(job.Kind, material);
        _step = 0; _tick = 0;
        var steps = new List<ActivityStep>();
        foreach (var s in _stepIds)
            steps.Add(new ActivityStep(s, s, s switch
            {
                "fly" => job.Kind == ManualKind.Get ? "Fly to the " + (material ? "Iron ore" : name) + " rock (12 km)" : "Fly to the place",
                "mine" => material ? "Mine until 6,200 Ferrite ore" : "Mine until " + job.Amount + " " + name,
                "pick" => "Pick up the chunks",
                "refine" => $"Refine {job.Amount:#,0} {name}",
                "collect" => "Collect",
                "haul" => "Haul to base",
                "search" => "Search for " + name,
                _ => "Park and switch off",
            }, StepStatus.Next));
        _board.Begin(job.Kind == ManualKind.Get ? "Getting " + name : _m.Title(job), true, job.Id, steps, job.Kind == ManualKind.Get ? job.Amount : null, e?.Unit);
        _board.Start(_stepIds[0], "");
        _log.Add("info", "Starting: " + _m.Title(job) + ".");
    }

    private void Advance(ManualJob job, Random rnd)
    {
        if (_skip) { _skip = false; _queue.MoveToEnd(job.Id, "Skipped"); _board.End(); _log.Add("warn", "Skipped: " + _m.Title(job) + "."); return; }
        if (_jobId != job.Id) StartJob(job);
        if (_step >= _stepIds.Length) { Finish(job); return; }
        string id = _stepIds[_step];
        int length = id switch { "fly" => 8, "mine" => 14, "pick" => 5, "refine" => 10, "haul" => 6, "search" => 12, _ => 4 };
        double part = Math.Min(1, (double)_tick / length);
        switch (id)
        {
            case "fly": _board.Progress("fly", Math.Round(12 * (1 - part), 1), null, "km to go"); break;
            case "mine":
                {
                    double total = job.Kind == ManualKind.Get ? (_catalog.Find(job.TypeId ?? 0)?.Kind == "material" ? 6200 : job.Amount) : 100;
                    _board.Progress("mine", Math.Round(total * part), total, "units");
                    _board.JobProgress(Math.Round(job.Amount * part * (_catalog.Find(job.TypeId ?? 0)?.Kind == "material" ? 0.5 : 1)), job.Amount, _catalog.Find(job.TypeId ?? 0)?.Unit);
                    _cargo = Math.Min(340, 41 + 200 * part);
                    break;
                }
            case "pick": _board.Progress("pick", Math.Round(8 * part), null, "chunks"); break;
            case "refine": _board.Progress("refine", Math.Round(40 * part), 40, "runs"); _board.JobProgress(Math.Round(job.Amount * (0.5 + 0.5 * part)), job.Amount, "kg"); break;
        }
        _board.SetAlongside(id is "fly" or "mine" && _catalog.Find(job.TypeId ?? 0)?.Kind == "material" ? [new AlongsideItem("Refining Ferrite ore", 12, 40, "runs", _time.GetUtcNow().AddMinutes(18))] : []);
        if (_tick >= length)
        {
            _board.End(id, StepStatus.Done, null);
            _step++; _tick = 0;
            if (_step < _stepIds.Length) _board.Start(_stepIds[_step], "");
            else Finish(job);
        }
        if (rnd.NextDouble() < 0.02) _log.Add("info", "Chunk of " + _catalog.NameOf(job.TypeId) + " picked up.");
    }

    private void Finish(ManualJob job)
    {
        _queue.SetState(job.Id, ManualState.Done);
        _board.End();
        _board.SetAlongside([]);
        _jobId = null;
        _cargo = 41;
        _log.Add("good", "Done: " + _m.Title(job) + ".");
    }

    private void AutoStep(Random rnd)
    {
        _autoRound++;
        if (_board.Now is not { Manual: false })
        {
            _board.Begin("Mining Floe", false, null, [new ActivityStep("fly", "fly", "Fly to the Floe rock (30 km)", StepStatus.Next), new ActivityStep("mine", "mine", "Mine until 90 Floe", StepStatus.Next),
                new ActivityStep("pick", "pick", "Pick up the chunks", StepStatus.Next)], null, null);
            _board.Start("fly", "");
            _tick = 0; _step = 0;
            _board.SetAutoNext([new AutoNextItem("Refine the Floe into Iron", "Stage 5: Ore and fuel")]);
        }
        string[] ids = ["fly", "mine", "pick"];
        int[] len = [8, 14, 5];
        if (_step < 3)
        {
            double part = Math.Min(1, (double)_tick / len[_step]);
            if (_step == 0) _board.Progress("fly", Math.Round(30 * (1 - part), 1), null, "km to go");
            if (_step == 1) _board.Progress("mine", Math.Round(90 * part), 90, "units");
            if (_step == 2) _board.Progress("pick", Math.Round(8 * part), null, "chunks");
            if (_tick >= len[_step]) { _board.End(ids[_step], StepStatus.Done, null); _step++; _tick = 0; if (_step < 3) _board.Start(ids[_step], ""); }
        }
        else { _board.End(); _log.Add("good", "Mined 90 Floe."); _autoRound = 0; }
        if (rnd.NextDouble() < 0.01) _log.Add("info", "All quiet around the ship.");
    }

    // ------------------------------------------------------------------ calls

    public Task<ApiResult> AutoAsync(bool on)
    {
        lock (_lock) { _auto = on; _m.Auto = on; if (on) { _running = true; _m.Active = true; _queue.Arm(); _log.Add("good", "Auto mode is on."); } else _log.Add("info", "Auto mode is off: only your jobs run now."); }
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> RunQueueAsync()
    {
        lock (_lock) { _running = true; _m.Active = true; _queue.Arm(); _log.Add("good", "The queue is running."); }
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> AddJobAsync(JsonElement body)
    {
        string? kindText = body.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        if (kindText is null || !Enum.TryParse<ManualKind>(kindText, true, out var kind) || !Enum.IsDefined(kind)) return Task.FromResult(ApiResult.Bad("That kind of job is not known."));
        int? type = body.TryGetProperty("typeId", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int ti) ? ti : null;
        string? place = body.TryGetProperty("placeId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        double amount = body.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDouble(out double ad) ? ad : 0;
        var (job, refused) = _queue.Add(kind, type, place, amount);
        return Task.FromResult(job is null ? ApiResult.Bad(refused ?? "That job was refused.") : ApiResult.Ok(new JsonObject { ["id"] = job.Id }));
    }

    public Task<ApiResult> RemoveAsync(string id) => Task.FromResult(_queue.Remove(id) ? ApiResult.Ok() : ApiResult.NotFound());
    public Task<ApiResult> MoveAsync(string id, int to) => Task.FromResult(_queue.Move(id, to) ? ApiResult.Ok() : ApiResult.Bad("That job cannot go there."));
    public Task<ApiResult> RetryAsync(string id) => Task.FromResult(_queue.Retry(id) ? ApiResult.Ok() : ApiResult.Bad("Only a failed job can be tried again."));
    public Task<ApiResult> SkipAsync() { _skip = true; return Task.FromResult(ApiResult.Ok()); }

    public Task<ApiResult> StopAsync()
    {
        lock (_lock)
        {
            _running = false; _auto = false; _m.Auto = false; _m.Active = false;
            _queue.Disarm(); _board.End(); _board.SetAlongside([]); _jobId = null;
            _log.Add("warn", "Stopped. The page stays open.");
        }
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> FleeAsync() { _log.Add("warn", "Flee: leaping away."); return Task.FromResult(ApiResult.Ok()); }
    public Task<ApiResult> ParkAsync() { _log.Add("info", "Parked in the shade and switched off."); return StopAsync(); }
    public Task<ApiResult> TakeOverAsync() { _m.TakeOver = true; _log.Add("info", "You are flying."); return Task.FromResult(ApiResult.Ok()); }
    public Task<ApiResult> ResumeAsync() { _m.TakeOver = false; _log.Add("info", "The app flies again."); return Task.FromResult(ApiResult.Ok()); }
    public Task<ApiResult> AnswerAsync(string id, int index) => Task.FromResult(_web.Answer(id, index) ? ApiResult.Ok() : ApiResult.Bad("That question is closed already."));
    public Task<ApiResult> ConnectAsync(string action) => Task.FromResult(ApiResult.Bad("The demo has no game to connect to."));

    public JsonArray Items(string query) =>
        new(_catalog.Search(query).Select(e => (JsonNode)new JsonObject { ["typeId"] = e.TypeId, ["name"] = e.Name, ["kind"] = e.Kind, ["unit"] = e.Unit }).ToArray());

    public JsonArray Places() => new(
        (JsonNode)new JsonObject { ["id"] = "demo-crossing", ["name"] = "Crossing", ["distanceKm"] = 0 },
        (JsonNode)new JsonObject { ["id"] = "demo-belt", ["name"] = "The Belt", ["distanceKm"] = 38.2 });
}
