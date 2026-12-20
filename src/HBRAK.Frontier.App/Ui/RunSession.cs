using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.App.Ui;

/// <summary>A gate that lets nothing through: between runs, no act can reach the game.</summary>
internal sealed class ClosedGate : ISafetyGate
{
    public bool Allows(CommandIntent intent, out string reason) { reason = "auto mode and the queue are not started"; return false; }
}

/// <summary>
/// The page's view of the real app (spec 25). It connects to the game by itself (every 10 s), reads the ship, and starts nothing until the user presses Auto or Run queue:
/// before that no supervisor runs, the gate is closed, the lease is not claimed and no orchestrator exists. A press builds what <c>run</c> builds (new instances each time),
/// Stop ends it again and the page stays open.
/// </summary>
internal sealed class RunSession : ISession, Discord.IChatShip
{
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(10);
    private static readonly System.Text.RegularExpressions.Regex TypeNumber = new(@"of type (\d{3,9})\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(5);

    private sealed class Run(Orchestrator orch, SafetySupervisor sup, CancellationTokenSource cts)
    {
        public Orchestrator Orch { get; } = orch;
        public SafetySupervisor Sup { get; } = sup;
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
        public IDisposable? Events { get; set; }
    }

    private readonly CliEnvironment _env;
    private readonly Options _o;
    private readonly Paths _paths;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly ItemCatalog _catalog;
    private readonly JobQueue _queue;
    private readonly ActivityBoard _board;
    private readonly WebChoiceChannel _web;
    private readonly LogBook _log;
    private readonly UiModel _m;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _starting = new(1, 1);
    private HostContext? _ctx;
    private IDisposable? _ctxEvents;
    private IAsyncDisposable? _discord;   // spec 24: the same messages and buttons as in run
    private volatile Run? _run;
    private CancellationTokenSource? _life;
    private Task _loop = Task.CompletedTask;
    private volatile TaskCompletionSource _kick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorldSnapshot? _lastWorld;
    private GameObjectives _objectives = GameObjectives.None;
    private DateTimeOffset _nextObjectives;
    private string? _problem, _pollProblem;
    private int _pollFailures;
    private int _stops;
    private int _pairing;

    public event Action? Changed;

    public RunSession(CliEnvironment env, Options o)
    {
        _env = env;
        _o = o;
        _time = env.Time;
        _paths = Startup.ResolvePaths(env, o.ConfigPath);
        _config = Startup.LoadConfig(env, _paths);   // a bad config ends here with exit 2, as for every command
        _catalog = new ItemCatalog(_paths.DataDir);
        _queue = new JobQueue(Path.Combine(_paths.DataDir, "queue.json"), _time, _catalog.Validate);
        _board = new ActivityBoard(_time);
        _web = new WebChoiceChannel(_time);
        _log = new LogBook(_time);
        _m = new UiModel(_time, _catalog, _queue, _board, _web, _log);
        _m.PlaceName = id => _sites.TryGetValue(id, out var s) ? s.Name : _ctx?.Places?.All.FirstOrDefault(p => p.Id == id)?.Id;
        _m.Changed += () => Changed?.Invoke();
        _m.Hook();
        _m.Goals = GoalLines(_config.Upkeep.Select(u => u.Goal).ToList());
        if (_queue.Open.Count > 0) _log.Add("info", $"{_queue.Open.Count} job(s) from last time are paused. Press Run queue or Auto to start.");
    }

    // ------------------------------------------------------------------ ISession

    public JsonObject State() => _m.ToJson();

    public void Start(CancellationToken ct)
    {
        _life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => MainLoopAsync(_life.Token));
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); } catch (Exception) { }
        _life?.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        await DropContextAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ connect and read

    /// <summary>The process ends; this stop is not the user's.</summary>
    internal bool Leaving { get; set; }
    private string AutoFile => Path.Combine(_paths.DataDir, "auto.txt");
    /// <summary>The user's last word about auto mode; it outlives the process, so that a crash or an update does not end the work (--guard only).</summary>
    private bool AutoWanted
    {
        get { try { return File.Exists(AutoFile) && File.ReadAllText(AutoFile).Trim() == "on"; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }
        set { if (!_o.Guard) return; try { File.WriteAllText(AutoFile, value ? "on" : "off"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private DateTimeOffset? _shutdownAt;
    private DateTimeOffset _nextPairing;
    private string ShutdownFile => Path.Combine(_paths.DataDir, "shutdown.txt");
    /// <summary>The daily downtime, seen live at 11:00 UTC on 2026-12-19. Only used when nothing was announced.</summary>
    private static readonly TimeSpan DailyDowntimeUtc = new(11, 0, 0);

    private void SaveShutdown(DateTimeOffset at)
    {
        try { File.WriteAllText(ShutdownFile, at.ToString("O", CultureInfo.InvariantCulture)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The announced shutdown from before this start, else the next daily downtime.</summary>
    internal DateTimeOffset? NextShutdown()
    {
        var now = _time.GetUtcNow();
        try
        {
            if (File.Exists(ShutdownFile) && DateTimeOffset.TryParse(File.ReadAllText(ShutdownFile), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) && at > now && at - now < TimeSpan.FromHours(2)) return at;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var daily = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero) + DailyDowntimeUtc;
        return daily > now ? daily : daily.AddDays(1);
    }

    /// <summary>How the ship was left when the connection ended.</summary>
    private string GoneText()
    {
        bool planned = _shutdownAt is { } at && Math.Abs((_time.GetUtcNow() - at).TotalMinutes) < 15;
        string how = planned ? "Logged out by the server shutdown." : "The connection to the game ended unexpectedly: nobody can watch the ship now.";
        if (_lastWorld is not { } w) return how;
        double? hull = w.Vitals.HullHp is > 0 ? 1 - (w.Vitals.HullDamage ?? 0) / w.Vitals.HullHp.Value : null;
        var lines = new List<string> { how, "Last seen: " + (w.Vitals.Docked ? "docked" : "in space"), "Power: " + (w.ShipPowered ? "on" : "off") };
        if (w.Heat is { } h) lines.Add($"Outside: {h.ExternalK:0} K");
        if (hull is { } p) lines.Add($"Hull: {p * 100:0} %");
        if (w.Vitals.Fuel is { } f) lines.Add($"Fuel: {f:0} kg in the tank");
        lines.Add(planned ? "Next: log in again after the downtime, and click Allow if the game asks. I go on by myself then." : "Next: please log in again.");
        return string.Join("\n", lines);
    }

    // ---- the guard (--guard): while the game is there, the ship is watched, whatever else happens
    private static readonly TimeSpan GuardPause = TimeSpan.FromSeconds(10);
    private volatile bool _userStopped;
    private DateTimeOffset _nextGuard = DateTimeOffset.MinValue;

    private async Task GuardAsync()
    {
        if (_shutdownAt is { } down && _time.GetUtcNow() - down is var past && past > TimeSpan.FromMinutes(-2) && past < TimeSpan.FromMinutes(3)) return;   // the server goes down right now
        if (!_o.Guard || _userStopped || _run is not null || _pollFailures > 0 || _ctx is null || _lastWorld is null || _time.GetUtcNow() < _nextGuard) return;
        _nextGuard = _time.GetUtcNow() + GuardPause;
        bool auto = AutoWanted;      // auto mode was on when the app or the last run ended
        var r = await StartRunAsync(auto, guard: !auto).ConfigureAwait(false);
        if (r.Status != 200) { _log.Add("warn", "The ship is not being watched: " + ((string?)r.Body?["error"] ?? "unknown reason") + " Trying again."); _nextGuard = _time.GetUtcNow() + TimeSpan.FromSeconds(30); }
    }

    private async Task MainLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait;
                if (_ctx is null && Volatile.Read(ref _pairing) == 1) wait = Reconnect;   // the popup is open: leave the text and the game alone
                else if (_ctx is null) { await TryConnectAsync(ct).ConfigureAwait(false); wait = Reconnect; }
                else { await PollAsync(ct).ConfigureAwait(false); await GuardAsync().ConfigureAwait(false); wait = PollEvery; }
                var kick = _kick;
                await Task.WhenAny(Task.Delay(wait, _time, ct), kick.Task).ConfigureAwait(false);
                if (kick.Task.IsCompleted) _kick = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Kick() => _kick.TrySetResult();

    private async Task TryConnectAsync(CancellationToken ct)
    {
        HostContext? ctx = null;
        var logsBefore = LogFiles();
        try
        {
            ctx = await Startup.StartLiveAsync(_env, _o, ct, Startup.Mode.Run).ConfigureAwait(false);
        }
        catch (HostException e)
        {
            PruneLogs(logsBefore);
            SetConnectionFailure(e);
            // the guard asks for the access again after a new login; the click on Allow stays with the user
            if (_o.Guard && _m.Connection.State == "not_paired" && _time.GetUtcNow() >= _nextPairing) { _nextPairing = _time.GetUtcNow() + TimeSpan.FromMinutes(10); StartPairing(); }
            return;
        }
        catch (OperationCanceledException) { PruneLogs(logsBefore); throw; }
        catch (Exception) { PruneLogs(logsBefore); _m.Connection = new ConnectionInfo("no_game", "The game could not be reached. Start EVE Frontier and log in; the app tries again every 10 seconds.", null); return; }
        ctx.Choices.Add(_web);
        _ctxEvents = ctx.Events.Subscribe(OnEvent);
        _discord = Discord.DiscordHost.Start(_env, ctx, false,
            new Discord.DiscordCommands(() => _ = TakeOverAsync(), async () => { await StopAsync().ConfigureAwait(false); }, () => _ = ParkAsync(), () => _ = ResumeAsync()) { Flee = () => _ = FleeAsync() }, ctx.Events, ctx.Choices);
        (_discord as Discord.DiscordService)?.Listen(new Discord.ChatCommands(this, _time));
        _ctx = ctx;
        _ = Task.Run(() => LearnSitesAsync(ct), CancellationToken.None);
        _pollFailures = 0;
        _m.Connection = new ConnectionInfo("connected", "Connected to the game.", null);
        _log.Add("good", "Connected to the game. Nothing starts until you press Auto or Run queue.");
        foreach (var w in ctx.Warnings) _log.Add("warn", w);
    }

    // every try to connect opens a run log; a try that failed must not leave a file behind every 10 seconds
    private HashSet<string> LogFiles()
    {
        try { return Directory.Exists(_paths.LogDir) ? new HashSet<string>(Directory.GetFiles(_paths.LogDir, "*", SearchOption.AllDirectories), StringComparer.OrdinalIgnoreCase) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private void PruneLogs(HashSet<string> before)
    {
        foreach (var f in LogFiles().Where(f => !before.Contains(f)))
            try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SetConnectionFailure(HostException e)
    {
        string t = e.Message;
        string low = t.ToLowerInvariant();
        if (low.Contains("baseline", StringComparison.Ordinal))
            _m.Connection = new ConnectionInfo("baseline", "The game's list of commands has not been approved yet, or it changed. The app only acts on an approved list. Check what changed and approve it.", "accept_baseline");
        else if (low.Contains("not paired", StringComparison.Ordinal) || low.Contains("pairing", StringComparison.Ordinal) || low.Contains("scope", StringComparison.Ordinal))
            _m.Connection = new ConnectionInfo("not_paired", Text.Clean(t, 300), "pair");
        else _m.Connection = new ConnectionInfo("no_game", Text.Clean(t, 300) + " The app tries again every 10 seconds.", null);
    }

    private async Task DropContextAsync()
    {
        HostContext? ctx;
        lock (_gate) { ctx = _ctx; _ctx = null; }
        _ctxEvents?.Dispose();
        _ctxEvents = null;
        if (_discord is not null) { try { await _discord.DisposeAsync().ConfigureAwait(false); } catch (Exception) { } _discord = null; }
        if (ctx is not null) { try { await ctx.DisposeAsync().ConfigureAwait(false); } catch (Exception) { } }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var ctx = _ctx;
        if (ctx?.Snapshots is null) return;
        SnapshotResult r;
        try { r = await ctx.Snapshots.BuildAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { r = new SnapshotResult(null, new SnapshotFailure("error", "the game did not answer", false)); }
        if (r.Snapshot is not { } w)
        {
            _pollFailures++;
            var f = r.Failure;
            _pollProblem = f is { Code: "no_ship" or "ship_not_loaded" or "no_character" } ? Failures.FromSnapshot(f).Message : null;
            _m.Ship = null;
            UpdateNotice();
            // the game is gone while a run is on (live 2026-12-19: after the shutdown the run waited for ever): end the run, then look for the game again
            bool noPilot = f is { Code: "no_ship" or "ship_not_loaded" or "no_character" };
            if (_run is { } dead && _pollFailures >= (noPilot ? 40 : 8))
            {
                try { dead.Cts.Cancel(); } catch (ObjectDisposedException) { }
                try { await dead.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); } catch (TimeoutException) { }
            }
            if (_pollFailures >= 3 && _run is null && f is { Code: not ("no_ship" or "ship_not_loaded" or "no_character") })
            {
                ctx.Events.Raise(new SafetyNote(GoneText()));
                await DropContextAsync().ConfigureAwait(false);
                _m.Connection = new ConnectionInfo("no_game", "The game does not answer any more. Start EVE Frontier and log in; the app tries again every 10 seconds.", null);
                _log.Add("warn", "The game does not answer.");
            }
            return;
        }
        _pollFailures = 0;
        _pollProblem = null;
        UpdateNotice();
        _lastWorld = w;
        _catalog.Update(w);
        double cap = w.Containers.Where(c => !c.Dedicated).Sum(c => c.Capacity), used = w.Containers.Where(c => !c.Dedicated).Sum(c => c.Used);
        double? hull = w.Vitals.HullHp is > 0 ? Math.Clamp(1 - (w.Vitals.HullDamage ?? 0) / w.Vitals.HullHp.Value, 0, 1) : null;
        double? temp = w.Heat is { } h ? Math.Max(h.InternalK, h.ExternalK) : null;
        _m.Ship = new ShipInfo(w.Vitals.Fuel, w.Vitals.FuelCapacity, cap > 0 ? used : null, cap > 0 ? cap : null, hull, w.ShipPowered, w.Vitals.Docked ? "Docked" : w.Ship.InSpace ? "In space" : null, temp);
        try
        {
            if (_ctx is not { Places: not null } known) return;
            if (_time.GetUtcNow() >= _nextObjectives)
            {
                _nextObjectives = _time.GetUtcNow() + TimeSpan.FromSeconds(60);
                _objectives = await ObjectiveReader.ReadAsync(known.Client, ct).ConfigureAwait(false) ?? _objectives;
            }
            var tier = ObjectiveGuide.Evaluate(HBRAK.Frontier.App.Commands.PlanService.MakeInput(known, w, _run?.Orch.TierId, null, new Dictionary<string, DateTimeOffset>()), _objectives);
            int at = _config.Tiers.ToList().FindIndex(t => t.Id == tier.TierId);
            var title = at >= 0 ? _config.Tiers[at].Title : tier.TierId;
            _m.Tier = new TierInfo(at + 1, _config.Tiers.Count, title, tier.Milestone.Select(c => (Text.Clean(c.Detail.Length > 0 ? c.Detail : c.Condition.Check, 160), c.Truth == Truth.True)).ToList());
            _m.Goals = GoalLines(_config.Upkeep.Select(u => u.Goal).Concat(tier.Goals).ToList());
            _roadmap = new Discord.Roadmap(at + 1, _config.Tiers.Count, title,
                tier.Milestone.Where(c => c.Truth == Truth.True).Select(c => Text.Clean(c.Detail.Length > 0 ? c.Detail : c.Condition.Check, 160)).ToList(),
                tier.Milestone.Where(c => c.Truth != Truth.True).Select(c => ActionFor(c.Condition, Text.Clean(c.Detail, 160))).ToList(),
                _config.Tiers.Skip(at + 1).Take(3).Select(t => t.Title + (t.Help is { Length: > 0 } help ? ": " + Text.Clean(help, 260) : "")).ToList(), !w.ShipPowered);
        }
        catch (Exception) { /* the tier card is a nice to have */ }
        _m.Resting = _run?.Orch.IsResting ?? !w.ShipPowered;
    }

    private string GoalText(GoalConfig g) => $"{(int.TryParse(g.Item, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? _catalog.NameOf(id) : Text.Clean(g.Item, 40))}: keep at least {g.Minimum.ToString("#,0.##", CultureInfo.InvariantCulture)}, fill up to {g.Target.ToString("#,0.##", CultureInfo.InvariantCulture)}";
    private IReadOnlyList<string> GoalLines(IReadOnlyList<GoalConfig> goals) => goals.GroupBy(g => g.Id).Select(g => GoalText(g.First())).ToList();

    private void UpdateNotice() => _m.Notice = _problem ?? _pollProblem;

    // ------------------------------------------------------------------ events and the log

    private void OnEvent(UserEvent e)
    {
        switch (e)
        {
            case UnderAttack a:
                var names = a.Attackers.Select(x => Text.Clean(x.Name, 30)).Where(x => x.Length > 0).Take(3).ToList();
                string who = a.Attackers.Count == 0 ? "something" : a.Attackers.Count + " " + (names.Count > 0 ? string.Join(", ", names) : "ship(s)");
                _log.Add("danger", "Under attack by " + who + ".");
                _board.Override("Escaping from " + who);
                break;
            case AttackFollowUp f: _log.Add(f.Escaped ? "good" : "warn", f.Escaped ? "Escaped from the attackers." : "The attackers are still near."); break;
            case ShipLost l: _log.Add("danger", l.Text); break;
            case ShipRecovered r: _log.Add("good", r.Text); break;
            case TribeMemberHostile t: _log.Add("warn", Text.Clean(t.Name, 60) + " attacked you."); break;
            case SearchFinished s: _log.Add(s.Found ? "good" : "warn", s.Found ? "Found " + Text.Clean(s.What, 60) + "." : "The search for " + Text.Clean(s.What, 60) + " ended" + (s.Detail is null ? "." : ": " + Text.Clean(s.Detail, 120))); break;
            case Activity a: _log.Add("info", a.Text); break;
            case BaseEvent b: _log.Add("info", b.Text); break;
            case ProblemOpened p: _problem = p.Text; UpdateNotice(); break;
            case ProblemClosed: _problem = null; UpdateNotice(); break;
            case PlayerNear n: _log.Add("warn", $"Another player is near: {Text.Clean(n.Name.Length > 0 ? n.Name : "unknown pilot", 60)}, {n.DistanceM / 1000:0} km away{(n.Ship.Length > 0 ? " (ship " + Text.Clean(n.Ship, 140) + ")" : "")}."); break;
            case SafetyNote sn: _log.Add("warn", Text.Clean(sn.Text.Replace("\n", " | "), 400)); break;
            case ConnectionLost c: _log.Add("warn", c.Text); break;
            case ServerShutdown sd: _shutdownAt = _time.GetUtcNow() + TimeSpan.FromSeconds(sd.SecondsLeft); SaveShutdown(_shutdownAt.Value); _log.Add("danger", $"The server shuts down in {sd.SecondsLeft} seconds."); break;
            case BaselineChanged bc: _log.Add("warn", bc.Text); break;
            case RunEnded re: _log.Add(re.Ok ? "info" : "warn", "The run ended: " + Text.Clean(re.Reason, 200)); break;
            case WentIdle wi: _log.Add("info", "Nothing to do: " + Text.Clean(wi.Reason, 200)); break;
            case WentActive wa: _log.Add("info", wa.Text); break;
        }
    }

    // ------------------------------------------------------------------ the run

    private async Task<ApiResult> StartRunAsync(bool auto, bool guard = false)
    {
        int stops = Volatile.Read(ref _stops);
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_run is not null) return ApiResult.Ok();
            var ctx = _ctx;
            if (ctx is null) return ApiResult.Bad("The game is not connected. Jobs wait until it is.");
            var ct = _life?.Token ?? CancellationToken.None;
            try { await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false); }
            catch (HostException e) { return ApiResult.Bad(e.Message); }
            if (!await ctx.Lease!.ClaimAsync(ct).ConfigureAwait(false))
                return ApiResult.Bad("The control of the ship was not granted (another controller may hold it, or the scope 'control' is missing in the in-game GHOST PROTOCOL window).");

            var (supervisor, orch) = await RunGraph.BuildAsync(ctx, _time, new UiFeed(_log, t => TypeNumber.Replace(t, m => int.TryParse(m.Groups[1].Value, out int id) && _catalog.NameOf(id) is var n && n != "an unknown item" ? n : m.Value)), false, _board, ct).ConfigureAwait(false);
            orch.Queue = _queue;
            orch.Board = _board;
            orch.PlaceNames = id => _sites.TryGetValue(id, out var s) ? s.Name : null;
            orch.Mode = auto ? RunMode.Auto : RunMode.QueueOnly;
            if (stops != Volatile.Read(ref _stops) || ct.IsCancellationRequested)   // Stop was pressed while the run was being built
            {
                await ctx.Lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                return ApiResult.Bad("Stopped before it started.");
            }
            if (NextShutdown() is { } down) { _shutdownAt = down; supervisor.NoteShutdown(down); }
            ctx.Gate.Attach(supervisor);
            supervisor.Changed += OnSafety;

            // not linked to the life of the app: a run ends only through StopAsync, which switches the beam and the engines off first
            var cts = new CancellationTokenSource();
            var run = new Run(orch, supervisor, cts);
            _run = run;
            if (stops != Volatile.Read(ref _stops)) cts.Cancel();   // Stop came in the last moment: the run ends before its first act
            if (!guard || _queue.Open.Count == 0) _queue.Arm();     // the guard never starts jobs left from before
            _m.Auto = auto;
            _m.Active = true;
            _log.Add("good", guard ? "Watching the ship. No job was started." : auto ? "Auto mode is on." : "The queue is running; auto mode is off.");
            run.Task = Task.Run(() => RunLoopAsync(run, ctx, supervisor, orch, cts));
            return ApiResult.Ok();
        }
        finally { _starting.Release(); }
    }

    private void OnSafety(SafetyStatus s)
    {
        _m.SetSafety(s.Level switch { SafetyLevel.Stopped => "stopped", SafetyLevel.Hold => "hold", _ => "clear" }, s.Cooling, string.Join("; ", s.Reasons.Select(r => Text.Clean(r, 100))));
    }

    private async Task RunLoopAsync(Run run, HostContext ctx, SafetySupervisor supervisor, Orchestrator orch, CancellationTokenSource cts)
    {
        RunEnd end = new("stopped", true);
        var supTask = supervisor.RunAsync(cts.Token);
        try { end = await orch.RunAsync(cts.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { end = new RunEnd("the run stopped with an error: " + e.Message, false); }
        finally { cts.Cancel(); }
        try { await supTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception e) { end = new RunEnd("the safety supervisor stopped with an error: " + e.Message, false); }
        supervisor.Changed -= OnSafety;
        try { if (ctx.Lease is not null) await ctx.Lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
        ctx.Gate.Attach(new ClosedGate());
        _queue.Disarm();
        _board.End();
        _board.Override(null);
        _m.SetSafety("clear", false, "");
        _m.TakeOver = false;
        _m.Auto = false;
        _m.Resting = true;
        _run = null;
        _m.Active = false;
        _log.Add(end.Ok ? "info" : "warn", "Stopped: " + Text.Clean(end.Reason, 300) + ". The page stays open; press Auto or Run queue to start again.");
        cts.Dispose();
    }

    // ------------------------------------------------------------------ calls

    public async Task<ApiResult> AutoAsync(bool on)
    {
        AutoWanted = on;
        if (_run is { } r)
        {
            r.Orch.Mode = on ? RunMode.Auto : RunMode.QueueOnly;
            if (on) { _queue.Arm(); r.Orch.NotifyUserAnswer(); }
            _m.Auto = on;
            _log.Add("info", on ? "Auto mode is on." : "Auto mode is off: only your jobs run now.");
            return ApiResult.Ok();
        }
        if (!on) { _m.Auto = false; return ApiResult.Ok(); }
        _userStopped = false;
        return await StartRunAsync(true).ConfigureAwait(false);
    }

    public async Task<ApiResult> RunQueueAsync()
    {
        if (_run is { } r) { _queue.Arm(); r.Orch.NotifyUserAnswer(); return ApiResult.Ok(); }
        _userStopped = false;
        return await StartRunAsync(false).ConfigureAwait(false);
    }

    public Task<ApiResult> AddJobAsync(JsonElement body)
    {
        string? kindText = body.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        if (kindText is null || !Enum.TryParse<ManualKind>(kindText, true, out var kind) || !Enum.IsDefined(kind)) return Task.FromResult(ApiResult.Bad("That kind of job is not known."));
        int? type = body.TryGetProperty("typeId", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int ti) ? ti : null;
        string? place = body.TryGetProperty("placeId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        double amount = body.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDouble(out double ad) ? ad : 0;
        var (job, refused) = _queue.Add(kind, type, place is { Length: <= 120 } ? place : null, amount);
        if (job is null) return Task.FromResult(ApiResult.Bad(refused ?? "That job was refused."));
        _run?.Orch.NotifyUserAnswer();
        return Task.FromResult(ApiResult.Ok(new JsonObject { ["id"] = job.Id }));
    }

    public Task<ApiResult> RemoveAsync(string id) => Task.FromResult(_queue.Remove(id) ? ApiResult.Ok() : _queue.Get(id) is null ? ApiResult.NotFound() : ApiResult.Bad("A job that is running cannot be removed. Skip it first."));
    public Task<ApiResult> MoveAsync(string id, int to) => Task.FromResult(_queue.Move(id, to) ? ApiResult.Ok() : ApiResult.Bad("That job cannot go there."));
    public Task<ApiResult> RetryAsync(string id)
    {
        bool ok = _queue.Retry(id);
        if (ok) _run?.Orch.NotifyUserAnswer();
        return Task.FromResult(ok ? ApiResult.Ok() : ApiResult.Bad("Only a failed job can be tried again."));
    }

    public Task<ApiResult> SkipAsync()
    {
        if (_run is not { } r) return Task.FromResult(ApiResult.Bad("No job is running."));
        r.Orch.Skip();
        return Task.FromResult(ApiResult.Ok());
    }

    public async Task<ApiResult> StopAsync()
    {
        _userStopped = true;
        if (!Leaving) AutoWanted = false;
        if (_o.Guard && _ctx is not null && _life?.IsCancellationRequested == false) _log.Add("warn", "Stopped: nobody watches the ship until you press Auto or Run queue.");
        Interlocked.Increment(ref _stops);   // a start that is still being built sees this and gives up
        if (_run is not { } r) return ApiResult.Ok();
        try { await r.Sup.StopByUserAsync().ConfigureAwait(false); } catch (Exception) { }
        try { r.Cts.Cancel(); } catch (ObjectDisposedException) { }   // it ended by itself in the meantime
        try { await r.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false); } catch (Exception) { }
        return ApiResult.Ok();
    }

    private HBRAK.Frontier.Automation.Recovery.FileAssetBook Assets => HBRAK.Frontier.Automation.Recovery.FileAssetBook.At(Path.Combine(_paths.DataDir, "assets.json"));

    public JsonArray Bases() => new(Assets.Bases.Select((b, i) => (JsonNode)new JsonObject { ["number"] = i + 1, ["system"] = b.SolarSystemId, ["home"] = b.Home, ["missing"] = b.Status == AssetStatus.Missing }).ToArray());

    public Task<ApiResult> SetHomeAsync(int number)
    {
        var all = Assets.Bases;
        if (number < 1 || number > all.Count || !Assets.SetHome(all[number - 1].ShipItemId)) return Task.FromResult(ApiResult.Bad("There is no such base."));
        _log.Add("info", $"Base {number} is home now.");
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> FleeAsync()
    {
        if (_run is not { } r) return Task.FromResult(ApiResult.Bad("Nothing is running."));
        if (!r.Sup.Flee()) return Task.FromResult(ApiResult.Bad("The ship is already fleeing, or it has no pilot."));
        _log.Add("warn", "Flee: leaping away at once, then casting to another place.");
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> ParkAsync()
    {
        if (_run is not { } r) return Task.FromResult(ApiResult.Bad("Nothing is running."));
        AutoWanted = false;
        r.Orch.ParkAndStop();
        _log.Add("info", "Park and stop: the ship parks if it is hot, switches off, and the run ends.");
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> TakeOverAsync()
    {
        if (_run is not { } r) return Task.FromResult(ApiResult.Bad("Nothing is running."));
        r.Sup.TakeOver();
        _m.TakeOver = true;
        _log.Add("info", "You are flying. The app sends no flight commands until you give control back.");
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> ResumeAsync()
    {
        if (_run is not { } r) return Task.FromResult(ApiResult.Bad("Nothing is running."));
        r.Sup.Resume();
        r.Orch.NotifyUserAnswer();
        _m.TakeOver = false;
        _log.Add("info", "The app flies again.");
        return Task.FromResult(ApiResult.Ok());
    }

    public Task<ApiResult> AnswerAsync(string id, int index) => Task.FromResult(_web.Answer(id, index) ? ApiResult.Ok() : ApiResult.Bad("That question is closed already."));

    public async Task<ApiResult> ConnectAsync(string action)
    {
        switch (action)
        {
            case "pair":
                return StartPairing();
            case "accept_baseline":
                return await AcceptBaselineAsync().ConfigureAwait(false);
            default:
                return ApiResult.Bad("That is not something the app can do.");
        }
    }

    /// <summary>Sends one pairing request. The answer is the user's click in the game; a refused or missed request closes the popups for 3 minutes, so there is never a second one at the same time.</summary>
    private ApiResult StartPairing()
    {
        if (_ctx is not null) return ApiResult.Bad("The app is connected already.");
        if (_env.PairRunner is not { } runner) return ApiResult.Bad("Pairing is not available here.");
        if (Interlocked.Exchange(ref _pairing, 1) == 1) return ApiResult.Bad("The request is open already. Click Allow in the game.");
        _m.Connection = new ConnectionInfo("not_paired", "Click Allow in the game's popup.", null);
        var ct = _life?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            string? problem = null;
            try
            {
                var r = await runner.RunAsync(_config.GhostExe, GhostCli.Pair(new GhostTransportOptions(_config.GhostExe, _config.Program)), null, TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
                if (r.TimedOut) problem = "Nobody answered the popup in the game.";
                else if (r.ExitCode != 0) problem = "The game did not allow the connection: " + Text.Clean(r.StdErr.Length > 0 ? r.StdErr : r.StdOut, 200);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { problem = "The request could not be sent: " + Text.Clean(e.Message, 200); }
            finally { Interlocked.Exchange(ref _pairing, 0); }
            if (problem is null) _log.Add("good", "The game allowed the connection.");
            else
            {
                _log.Add("warn", problem);
                _m.Connection = new ConnectionInfo("not_paired", problem + " The game shows a new popup only after 3 minutes.", "pair");
            }
            Kick();
        }, CancellationToken.None);
        return ApiResult.Ok(new JsonObject { ["text"] = "Click Allow in the game." });
    }

    private async Task<ApiResult> AcceptBaselineAsync()
    {
        var ct = _life?.Token ?? CancellationToken.None;
        try
        {
            await using var ro = await Startup.StartLiveAsync(_env, _o, ct, Startup.Mode.ReadOnly).ConfigureAwait(false);
            var diffs = ro.Guard.Differences.Where(d => !d.StartsWith("no readable baseline", StringComparison.Ordinal)).ToList();
            if (ro.Guard.Differences.Contains("live catalog is unreadable")) return ApiResult.Bad("The game's list of commands could not be read.");
            string text = diffs.Count == 0 ? "There is no approved list of the game's commands yet. Approve the current one?"
                : "The game's commands changed: " + string.Join("; ", diffs.Take(5).Select(d => Text.Clean(d, 120))) + (diffs.Count > 5 ? $" and {diffs.Count - 5} more" : "") + ". Approve the current list?";
            using var web = ro.Choices.Add(_web);   // the console asks the same question: the first answer counts
            int? answer = await ro.Choices.ChooseAsync(text, ["Yes, approve", "No"], TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
            if (answer != 0) { _log.Add("info", "The list of commands was not approved."); return ApiResult.Ok(); }
            string json = CatalogGuard.CreateBaseline(ro.CatalogJson, UsedCommands.Commands, UsedCommands.Events);
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.BaselineFile)!);
            string tmp = _paths.BaselineFile + ".tmp";
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, _paths.BaselineFile, true);
            _log.Add("good", "The game's list of commands is approved.");
            Kick();
            return ApiResult.Ok();
        }
        catch (HostException e) { return ApiResult.Bad(e.Message); }
    }

    // ------------------------------------------------------------------ lists

    public JsonArray Items(string query) =>
        new(_catalog.Search(query).Select(e => (JsonNode)new JsonObject { ["typeId"] = e.TypeId, ["name"] = Text.Clean(e.Name, 60), ["kind"] = e.Kind, ["unit"] = e.Unit }).ToArray());

    private sealed record Site(string Name, double DistanceM, double? Kelvin, bool Built);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Site> _sites = new();   // place id -> what the map says
    private readonly SemaphoreSlim _learning = new(1, 1);

    private static string SiteLabel(Site s) => s.Name + (s.Kelvin is { } k ? $", {k:0} K" : "") + ", " + (s.DistanceM >= 1e9 ? $"{s.DistanceM / 1e9:0.#} million km" : $"{s.DistanceM / 1e3:#,0} km");

    /// <summary>Names, distances and temperatures of the sites. Reads only.</summary>
    private async Task LearnSitesAsync(CancellationToken ct)
    {
        if (_ctx is not { } ctx) return;
        await _learning.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var r = await ctx.Client.ReadAsync("list_cast_targets", null, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok || r.Result is not { } list || !list.TryGetProperty("targets", out var targets)) return;
            foreach (var t in targets.EnumerateArray().Where(t => t.TryGetProperty("distance", out var d) && d.ValueKind == JsonValueKind.Number).OrderBy(t => t.GetProperty("distance").GetDouble()).Take(40))
            {
                long id = GhostJson.ReadId(t.GetProperty("target_id"));
                if (ctx.Places?.All.FirstOrDefault(p => p.SiteId == id) is not { } place) continue;
                string name = Text.Clean(t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "", 40);
                double dist = t.GetProperty("distance").GetDouble();
                if (_sites.TryGetValue(place.Id, out var known) && known.Kelvin is not null) { _sites[place.Id] = known with { DistanceM = dist }; continue; }
                double? kelvin = null;
                bool built = false;
                var info = await ctx.Client.ReadAsync("get_map_info", new JsonObject { ["item_id"] = GhostJson.WriteId(id) }, ct).ConfigureAwait(false);
                if (info.Outcome == GhostOutcome.Ok && info.Result is { } ir && ir.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Array)
                    foreach (var line in body.EnumerateArray())
                    {
                        string cap = line.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "", text = line.TryGetProperty("text", out var x) ? x.GetString() ?? "" : "";
                        if (cap == "Local Temperature" && double.TryParse(text.Replace("K", "").Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double k)) kelvin = k;
                        if (cap == "Classification") built = text.Contains("INSTALLATION", StringComparison.OrdinalIgnoreCase);
                    }
                _sites[place.Id] = new Site(name, dist, kelvin, built);
            }
            Changed?.Invoke();
        }
        catch (Exception e) when (e is OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        finally { _learning.Release(); }
    }

    private async Task<IReadOnlyList<Discord.PlaceChoice>> KnownSitesAsync(Func<Site, bool> wanted, Func<Site, double> order, CancellationToken ct)
    {
        await LearnSitesAsync(ct).ConfigureAwait(false);
        return _sites.Where(x => wanted(x.Value)).OrderBy(x => order(x.Value)).Take(10).Select(x => new Discord.PlaceChoice("go", x.Key, SiteLabel(x.Value))).ToList();
    }

    public async Task<Discord.Objectives?> ObjectivesAsync(CancellationToken ct)
    {
        if (_ctx is not { } ctx) return null;
        var r = await ctx.Client.ReadAsync("list_objectives", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || r.Result is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("objectives", out var list)) return null;
        int N(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        static string T(JsonElement e) => Text.Clean(e.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "", 120);
        static bool Done(JsonElement e) => e.TryGetProperty("completed", out var c) && c.ValueKind == JsonValueKind.True;
        return new Discord.Objectives(N("completed"), N("total"), list.EnumerateArray().Where(o => !Done(o)).Select(o => (T(o),
            (IReadOnlyList<(string, bool)>)(o.TryGetProperty("tasks", out var ts) ? ts.EnumerateArray().Select(t => (T(t), Done(t))).ToList() : []))).ToList());
    }

    private volatile Discord.Roadmap? _roadmap;
    public Discord.Roadmap? Next() => _roadmap;

    /// <summary>One check of a tier file as something to do.</summary>
    private static string ActionFor(TierCondition c, string detail)
    {
        string A(string k) => c.Args.TryGetValue(k, out var v) ? Text.Clean(v, 120).Trim('[', ']') : "";
        return c.Check switch
        {
            "source_known" => "Scout until a rock with one of these is found: " + (A("any_of").Length > 0 ? A("any_of") : A("item")),
            "quiet_site" => "Find a quiet place for the base, without other players",
            "module_fitted" => "Build and fit: " + A("item"),
            _ => detail.Length > 0 ? char.ToUpperInvariant(detail[0]) + detail[1..] : c.Check.Replace('_', ' '),
        };
    }

    public IReadOnlyList<(string Name, double Amount, string Unit)>? Inventory() => _lastWorld is not { } w ? null
        : w.Cargo.GroupBy(c => c.TypeId).Select(g => (Name: Text.Clean(_catalog.NameOf(g.Key), 60), Amount: g.Sum(c => c.Quantity), Unit: g.First().Unit == MaterialUnit.Units ? "" : "kg"))
            .Where(x => x.Amount > 0).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The coolest places first: that is where a ship can wait.</summary>
    public Task<IReadOnlyList<Discord.PlaceChoice>> SitesAsync(CancellationToken ct) => KnownSitesAsync(s => s.Kelvin is not null, s => s.Kelvin!.Value, ct);

    /// <summary>What the ship can dock at within 100 km; when there is nothing, the places with buildings.</summary>
    public async Task<IReadOnlyList<Discord.PlaceChoice>> DocksAsync(CancellationToken ct)
    {
        if (_ctx is not { } ctx) return [];
        var r = await ctx.Client.ReadAsync("list_nearby", new JsonObject { ["skip_category_ids"] = new JsonArray(2, 25) }, ct).ConfigureAwait(false);
        var manned = new HashSet<long>();      // a ship with a pilot or an NPC is no dock
        var ships = await ctx.Client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        foreach (var s in ShipReader.Read(ships.Outcome == GhostOutcome.Ok ? ships.Result : null, null, null) ?? [])
            if (s.Kind != ShipKind.Empty) manned.Add(s.BallId);
        var found = new List<Discord.PlaceChoice>();
        if (r.Outcome == GhostOutcome.Ok && r.Result is { } near && near.TryGetProperty("objects", out var objects))
            foreach (var o in objects.EnumerateArray())
            {
                string S(string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                int cat = o.TryGetProperty("category_id", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                if (cat is 11 or 17 or 0 || S("type_name").Contains("Wreck", StringComparison.OrdinalIgnoreCase)) continue;   // containers, loose items, wrecks
                long ball = GhostJson.ReadId(o.GetProperty("ball_id"));
                if (manned.Contains(ball)) continue;
                double d = o.TryGetProperty("distance", out var dv) && dv.ValueKind == JsonValueKind.Number ? dv.GetDouble() : 0;
                found.Add(new Discord.PlaceChoice("dock", ball.ToString(System.Globalization.CultureInfo.InvariantCulture), Text.Clean(S("name").Length > 0 ? S("name") : S("type_name"), 45) + $", {d / 1000:0.#} km"));
            }
        return found.Count > 0 ? found.Take(10).ToList() : await KnownSitesAsync(s => s.Built, s => s.DistanceM, ct).ConfigureAwait(false);
    }

    public JsonArray Places()
    {
        var all = _ctx?.Places?.All ?? [];
        var here = _lastWorld?.Ship;
        return new JsonArray(all.OrderBy(p => _sites.TryGetValue(p.Id, out var o) ? o.DistanceM : double.MaxValue).Select(p => (JsonNode)new JsonObject
        {
            ["id"] = p.Id, ["name"] = _sites.TryGetValue(p.Id, out var s) ? SiteLabel(s) : Text.Clean(p.Id, 60),
            ["distanceKm"] = here?.Position is { } me && p.Position is { } at && p.SolarSystemId == here.SolarSystemId
                ? Math.Round(Math.Sqrt(Math.Pow(me.X - at.X, 2) + Math.Pow(me.Y - at.Y, 2) + Math.Pow(me.Z - at.Z, 2)) / 1000, 1) : null,
        }).Take(100).ToArray());
    }
}
