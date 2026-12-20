using System.Globalization;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>The main loop of <c>run</c> (spec 15): snapshot, tier, plan, start work, learn, repeat; and Rest when idle.</summary>
public sealed partial class Orchestrator
{
    private static readonly TimeSpan PassEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RequestRepeat = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SkipFailed = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SkipUnknown = TimeSpan.FromMinutes(2);
    private static readonly int[] SnapshotBackoffSeconds = [5, 10, 20, 30];
    private const string PowerOff = "main power is off";

    private sealed record Running(string Key, bool Flying, long? Facility, Task Task);
    private sealed record Backoff(int Failures, DateTimeOffset Until, bool Long = true);   // Long = a failure back-off (10 or 2 minutes); a short one only spaces the repeats of a need
    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(20);

    private readonly ISnapshotBuilder _snapshots;
    private readonly IProductionJob _production;
    private readonly IShipServices _ship;
    private readonly ISafetySupervisor _safety;
    private readonly IMiningJob? _mining;
    private readonly IPilot? _pilot;
    private readonly IRecovery? _recovery;
    private readonly List<INeedHandler> _handlers = new();
    private readonly ISurroundingsScanner _scanner;
    private readonly IPlacesStore _places;
    private readonly IAssetBook _assets;
    private readonly ISessionState _state;
    private readonly AutomationConfig _config;
    private readonly IUserFeed _feed;
    private readonly TimeProvider _time;
    private readonly IRunLog _log;
    private readonly IGhostClient? _client;
    private readonly IApprovalBroker? _approvals;
    private readonly SessionApprovals _sessionApproved;
    private readonly ApprovedIdSet? _approvedIds;
    private volatile bool _fittingWaits;
    private readonly bool _dryRun;
    private readonly SourceSearch? _search;

    private readonly object _lock = new();
    private readonly List<Running> _running = new();
    private readonly LockedMap<Backoff> _backoff = new();      // written by job tasks and the pass loop alike
    private readonly object _errandLock = new();
    private readonly HashSet<string> _errandsDone = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _errandFails = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
    private CancellationTokenSource _jobsCts = new();
    private TaskCompletionSource _signal = NewSignal();
    private string? _tierId;
    private bool _startPowerTried;
    private string? _returnTo;
    private long? _shipId;
    private IReadOnlyDictionary<string, DateTimeOffset> _loss = new Dictionary<string, DateTimeOffset>();
    private int _snapshotFailures;
    private bool _snapshotTold;
    private DateTimeOffset _startedAt;
    private string? _requestKey;
    private DateTimeOffset _requestShown;
    private bool _doneTold;
    private volatile bool _parkAndStop;
    private volatile bool _userAnswered;
    private string _lastCargoSignature = "";
    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;
    private readonly HashSet<string> _collectTold = new(StringComparer.Ordinal);

    public Orchestrator(ISnapshotBuilder snapshots, IProductionJob production, IShipServices ship, ISafetySupervisor safety, IMiningJob? mining, IPilot? pilot, IRecovery? recovery,
        IReadOnlyList<INeedHandler> needHandlers, ISurroundingsScanner scanner, IPlacesStore places, IAssetBook assets, ISessionState state, AutomationConfig config, IUserFeed feed,
        TimeProvider time, IRunLog log,
        IGhostClient? client = null, IApprovalBroker? approvals = null, SessionApprovals? sessionApproved = null, ApprovedIdSet? approvedIds = null, bool dryRun = false,
        ITribeRoster? tribe = null, INpcTypes? npcTypes = null, SnapshotLiveFacts? liveFacts = null)
    {
        _snapshots = snapshots;
        _production = production;
        _ship = ship;
        _safety = safety;
        _mining = mining;
        _pilot = pilot;
        _recovery = recovery;
        _scanner = scanner;
        _places = places;
        _assets = assets;
        _state = state;
        _config = config;
        _feed = feed;
        _time = time;
        _log = log;
        _client = client;
        _approvals = approvals;
        _sessionApproved = sessionApproved ?? new SessionApprovals();
        _approvedIds = approvedIds;
        _dryRun = dryRun;
        _tribe = tribe;
        _npcTypes = npcTypes;
        _handlers.Add(ship);
        if (client is not null && pilot is not null) _tidy = new TidyJob(client, new HomeSpot(client, pilot, snapshots, assets).ReachAsync, Path.Combine("data", "stacks-left.txt"), time);
        if (client is not null && liveFacts is not null) _room = new MakeRoomJob(client, production, snapshots, new WasteDump(client, liveFacts, assets, feed.Info), liveFacts,
            new HomeSpot(client, pilot, snapshots, assets).ReachAsync, feed.Info, time) { ExtraFile = Path.Combine("data", "room-extra.txt") };
        if (client is not null) { _handlers.Add(new FittingJob(client, time)); _handlers.Add(new SectionJob(client, time, new HomeSpot(client, pilot, snapshots, assets).ReachAsync, feed.Info) { BadPortsFile = Path.Combine("data", "bad-cast-ports.txt") });
            if (pilot is not null && liveFacts is not null) _handlers.Add(new VisitBaseJob(client, pilot, snapshots, assets, time, liveFacts, new FittingJob(client, time), (ball, w, intent, right, port, ct) => DockAsync(ball, w, intent, ct, right, port)) { BadPortsFile = Path.Combine("data", "bad-cast-ports.txt") }); }
        if (pilot is not null && client is not null)
        {
            _search = new SourceSearch(pilot, client, snapshots, scanner, places, assets, mining, config, time, feed, log, tribe, npcTypes) { Approve = id => _approvedIds?.Add([id]), Yield = () => _fittingWaits };
            _handlers.Add(new ErrandRunner(pilot, client, snapshots, scanner, places, assets, mining, config, time, feed, _search));
        }
        _handlers.AddRange(needHandlers);
    }

    private IReadOnlySet<string> ErrandCopy() { lock (_errandLock) return new HashSet<string>(_errandsDone, StringComparer.Ordinal); }
    private IReadOnlyDictionary<string, int> FailCopy() { lock (_errandLock) return new Dictionary<string, int>(_errandFails, StringComparer.Ordinal); }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ------------------------------------------------------------------ keys and answers

    /// <summary>Key P: rest first (park if hot, power off), then end.</summary>
    public void ParkAndStop() { _parkAndStop = true; Wake(); }

    /// <summary>The user answered, approved something or changed the config: a resting ship wakes up and a new pass starts.</summary>
    public void NotifyUserAnswer() { _userAnswered = true; Wake(); }

    private void Wake()
    {
        TaskCompletionSource s;
        lock (_lock) s = _signal;
        s.TrySetResult();
    }

    private void OnSafetyChanged(SafetyStatus s) { ShowSafety(s); Wake(); }

    // ------------------------------------------------------------------ run

    public async Task<RunEnd> RunAsync(CancellationToken ct)
    {
        _startedAt = _time.GetUtcNow();
        _safety.Changed += OnSafetyChanged;
        if (_pilot is not null) _safety.Register(_pilot);
        _safety.Register(_production);
        if (_mining is not null) _safety.Register(_mining);
        RunEnd end;
        try
        {
            end = await LoopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            end = new RunEnd("stopped", true);
        }
        catch (Exception e)
        {
            // any other exception ends the run honestly, and the shut-down below still runs
            _log.Write("note", new JsonObject { ["text"] = "the run failed", ["error"] = e.GetType().Name + ": " + e.Message });
            end = new RunEnd("the run failed: " + e.Message, false);
        }
        finally
        {
            _safety.Changed -= OnSafetyChanged;
        }
        await ShutDownAsync(end, userStop: ct.IsCancellationRequested).ConfigureAwait(false);
        return end;
    }

    private async Task<RunEnd> LoopAsync(CancellationToken ct)
    {
        TimeSpan wait = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            if (_parkAndStop)
            {
                _feed.Info("Park and stop: parking if hot, then switching main power off.");
                await SafetyFlightEndsAsync(ct).ConfigureAwait(false);
                await RestNowAsync(force: true, ct).ConfigureAwait(false);
                return new RunEnd("parked and stopped by the user", true);
            }
            if (SessionOver())
            {
                _feed.Info("Session time is over: resting.");
                await SafetyFlightEndsAsync(ct).ConfigureAwait(false);
                await RestNowAsync(force: true, ct).ConfigureAwait(false);
                return new RunEnd("session time is over", true);
            }
            RunEnd? end;
            try { end = await PassAsync(ct).ConfigureAwait(false); }
            catch (ScanAbortedException e)
            {
                // a scan that lost its reads is a failed snapshot: wait and look again, never end the run
                int i = Math.Min(_snapshotFailures, SnapshotBackoffSeconds.Length - 1);
                _nextDelay = TimeSpan.FromSeconds(SnapshotBackoffSeconds[i]);
                _snapshotFailures++;
                _log.Write("note", new JsonObject { ["text"] = "scan aborted", ["code"] = e.Code, ["error"] = e.Message });
                end = null;
            }
            if (end is not null) return end;
            if (_dryRun)
            {
                Task[] tasks;
                lock (_lock) tasks = _running.Select(r => r.Task).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return new RunEnd("dry run: one pass shown, nothing was sent", true);
            }
            wait = _nextDelay ?? PassEvery;
            _nextDelay = null;
            TaskCompletionSource s;
            lock (_lock) { s = _signal; }
            var timer = Task.Delay(wait, _time, ct);
            await Task.WhenAny(s.Task, timer).ConfigureAwait(false);
            lock (_lock) { if (_signal.Task.IsCompleted) _signal = NewSignal(); }
        }
        return new RunEnd("stopped", true);
    }

    private static readonly TimeSpan SafetyFlightWait = TimeSpan.FromMinutes(3);
    private TimeSpan? _nextDelay;

    /// <summary>Waits until no safety flight is under way, 3 minutes at most. Asked again after each one: an escape may be followed by a cool-down.</summary>
    private async Task SafetyFlightEndsAsync(CancellationToken ct)
    {
        var limit = Task.Delay(SafetyFlightWait, _time, ct);
        while (!limit.IsCompleted && _safety.SafetyFlight is { IsCompleted: false } flight)
            await Task.WhenAny(flight, limit).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private bool SessionOver()
    {
        double minutes = _config.Safety.MaxSessionMinutes;
        return minutes > 1 && _time.GetUtcNow() - _startedAt >= TimeSpan.FromMinutes(minutes - 1);   // one minute before the supervisor's own limit
    }

    private async Task ShutDownAsync(RunEnd end, bool userStop)
    {
        Emit(new RunEnded(end.Reason, end.Ok));
        // a safety flight (escape, cool-down, park) that is under way finishes first, up to about 3 minutes: only the user's own Stop may cut it short
        if (!userStop)
            await SafetyFlightEndsAsync(CancellationToken.None).ConfigureAwait(false);
        _jobsCts.Cancel();
        Task[] tasks;
        lock (_lock) tasks = _running.Select(r => r.Task).ToArray();
        if (_pilot is not null) { try { await _pilot.InterruptAsync("run ended").ConfigureAwait(false); } catch (Exception e) { _log.Write("note", new JsonObject { ["text"] = "pilot interrupt failed", ["error"] = e.Message }); } }
        if (_mining is not null) { try { await _mining.InterruptAsync("run ended").ConfigureAwait(false); } catch (Exception e) { _log.Write("note", new JsonObject { ["text"] = "mining interrupt failed", ["error"] = e.Message }); } }
        if (tasks.Length > 0)
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(15), _time)).ConfigureAwait(false);
        await PowerOffWhenLeftHotAsync().ConfigureAwait(false);
        _state.Save();
        var still = Describe();
        if (still.Length > 0) _feed.Info("Still running in the game: " + still);
    }

    private string Describe()
    {
        lock (_lock) return string.Join(", ", _running.Select(r => r.Key));
    }

    // ------------------------------------------------------------------ one pass

    private async Task<RunEnd?> PassAsync(CancellationToken ct)
    {
        var status = _safety.Status;
        if (status.Level != SafetyLevel.Clear || status.Cooling) _lastTrouble = _time.GetUtcNow();
        if (status.Level == SafetyLevel.Stopped)
            return new RunEnd("safety stopped the run: " + string.Join("; ", status.Reasons), false);
        if (status.Level == SafetyLevel.Hold && status.Reasons.Contains("dead"))
        {
            if (_recovery is null)
            {
                OpenRequest("dead", "The ship is lost. Recovery after a death is not part of this version: respawn in the Wilderness yourself, then press R to resume.");
                return null;
            }
            var r = await _recovery.RecoverAsync(ct).ConfigureAwait(false);
            _feed.Info("Recovery ended: " + r + ".");
            Emit(new ShipRecovered("Recovery ended: " + r + "."));
            _tierId = null;
            _returnTo = null;
            lock (_errandLock) { _errandsDone.Clear(); _errandFails.Clear(); }
            if (r != RecoveryEnd.NeedsUser) Wake();
            return null;
        }

        var snap = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
        if (snap.Snapshot is not { } w)
        {
            var f = snap.Failure;
            if (f is { IsDrift: true }) return new RunEnd("the game's data changed; update the app (" + f.Message + ")", false);
            int i = Math.Min(_snapshotFailures, SnapshotBackoffSeconds.Length - 1);
            _nextDelay = TimeSpan.FromSeconds(SnapshotBackoffSeconds[i]);
            _snapshotFailures++;
            if (!_snapshotTold) { _snapshotTold = true; _feed.Alert("snapshot", "The game cannot be read right now (" + (f?.Message ?? "no answer") + "). Trying again."); }
            return null;
        }
        _snapshotFailures = 0;
        _snapshotTold = false;

        if (_shipId is long old && old != w.Ship.ShipItemId) { _feed.Info("A new ship: the tier is chosen again from the live state."); _tierId = null; _returnTo = null; lock (_errandLock) { _errandsDone.Clear(); _errandFails.Clear(); } }
        _shipId = w.Ship.ShipItemId;

        if (_resting)
        {
            if (!ShouldWake(w, status)) { _feed.Status("Resting, power off, no fuel used."); return null; }
            await WakeUpAsync(w, ct).ConfigureAwait(false);
            snap = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
            if (snap.Snapshot is not { } w2) return null;
            w = w2;
        }
        _userAnswered = false;
        if (await ManualGateAsync(w, status, ct).ConfigureAwait(false)) return null;   // spec 25: queued jobs and the mode

        // 3. finished jobs nobody is collecting
        foreach (var fac in w.Facilities.Where(x => x.Job is { State: FacilityJobState.Ready }).OrderBy(x => x.ModuleId))
        {
            if (IsRunningFacility(fac.ModuleId)) continue;
            string ckey = "collect:" + fac.ModuleId.ToString(CultureInfo.InvariantCulture);
            if (InBackoff(ckey)) continue;
            var rep = await _production.CollectAsync(fac.ModuleId, ct).ConfigureAwait(false);
            if (rep.Outcome is JobOutcome.Done or JobOutcome.Partial) { _backoff.Remove(ckey); _feed.Info($"Collected the finished job of {fac.Name}: {rep.Message}"); }
            else
            {
                _backoff[ckey] = new Backoff(0, _time.GetUtcNow() + SkipUnknown, true);   // e.g. the hold is full: look again in 2 minutes, say it once
                if (!rep.Message.Contains("DeliverOnly", StringComparison.Ordinal) && _collectTold.Add(ckey)) _feed.Info($"The finished job of {fac.Name} cannot be collected yet: {rep.Message}");
            }
        }

        // 4. refuel
        if (w.Vitals.Fuel is double fuel && fuel < _config.Safety.RefuelBelowKg && w.Cargo.Any(c => c.IsFuel && c.Quantity > 0) && !_dryRun)
        {
            double room = w.Vitals.FuelCapacity is double cap ? Math.Max(0, cap - fuel) : double.MaxValue;
            var rep = await _ship.RefuelAsync(room, ct).ConfigureAwait(false);
            _feed.Info("Refuel: " + rep.Message);
        }

        // a finished ship that was switched off to rest is not a starter ship: power first, then choose the tier (live 2026-12-19: tier 1 to 5 were walked through again)
        if (_tierId is null && !_startPowerTried && !_dryRun && !w.ShipPowered && status.Level == SafetyLevel.Clear && !status.Cooling && w.Modules.Any(m => m.Name == "Leap"))
        {
            _startPowerTried = true;
            var rep = await _ship.EnsurePowerAsync(w.Facilities.Select(f => f.ModuleId).ToList(), ct).ConfigureAwait(false);
            _feed.Info("The ship was switched off; power first: " + rep.Message);
            return null;
        }

        // 5. tier and plan
        if (_assets.All is { Count: > 0 } own) w = w with { OtherAssemblies = own };
        await RefreshObjectivesAsync(ct).ConfigureAwait(false);
        await HealAsync(w, ct).ConfigureAwait(false);
        await RepairAsync(w, status, ct).ConfigureAwait(false);
        WorkOnObjectives(w, status);
        var tier = EvaluateTier(new TierInput(w, _config, _tierId, _returnTo, _loss)
        {
            Places = _places.All,
            QuietSites = _places.QuietSites.Where(q => q.Quiet).Select(q => (q.SolarSystemId, q.Position)).ToList(),
            QuietRecords = _places.QuietSites,
            ErrandsDone = ErrandCopy(),
            ErrandFailures = FailCopy(),
        });
        if (tier.TierId != _tierId) { _feed.Info($"Tier {tier.TierId}: {tier.Reason}"); EmitTier(tier.TierId, tier.Reason); }
        _tierId = tier.TierId;
        _returnTo = tier.ReturnTo;
        _loss = tier.LossSince;
        tier = ApplyManual(tier, w);   // spec 25: a get job plans its own goal alone
        _approvedIds?.Add(tier.Goals.Select(g => g.Id).Concat(tier.Needs.Select(n => n.Id)).Concat(_config.Upkeep.Select(u => u.Goal.Id)));

        var planned = Planner.Build(new PlannerInput(w, _config, tier.Goals, tier.Limits, _state.ActiveGoals, _state.YieldFactors) { KnownOres = ResourceLocator.KnownOres(_places.All, w.Ship.SolarSystemId) });
        if (_manualGet is null) { _state.ActiveGoals = planned.ActiveGoals; _state.Save(); }
        var plan = planned.Plan;
        // which stacks are good enough is read per recipe, and only for the recipes of a plan. A recipe that is new in the plan: read first, then plan again
        // (live 2026-12-19: Chromite-spinel was chosen again and again, too poor for the container, with 80 t of good Olivine aboard)
        var fresh = plan.Steps.Select(s => s.RecipeId).Where(id => !_qualityRead.Contains(id)).ToList();
        if (fresh.Count > 0)
        {
            if (_qualityRead.Count > 25) _qualityRead.Clear();
            _qualityRead.UnionWith(plan.Steps.Select(s => s.RecipeId));
            _snapshots.SetPlanRecipes(_qualityRead);
            if (await _snapshots.BuildAsync(ct).ConfigureAwait(false) is { Snapshot: { } better })
            {
                w = _assets.All is { Count: > 0 } mine ? better with { OtherAssemblies = mine } : better;
                plan = Planner.Build(new PlannerInput(w, _config, tier.Goals, tier.Limits, _state.ActiveGoals, _state.YieldFactors) { KnownOres = ResourceLocator.KnownOres(_places.All, w.Ship.SolarSystemId) }).Plan;
            }
        }
        if (ManualPlanSeen(w, plan)) return null;

        bool busy = false;
        bool flying = IsFlying();
        var unhandled = new List<BuildNeed>();
        var failedNeeds = new List<BuildNeed>();

        // a module in the cargo is fitted before the next flight starts (live 2026-12-19: a long search kept a printed Cast Torch waiting)
        _fittingWaits = !_dryRun && _manualGet is null && tier.Needs.Any(n => n.Kind is NeedKind.InstallModule or NeedKind.AddSection && n.Blocker is null && !InBackoff(n.Id) && _handlers.Any(h => h.CanHandle(n)));

        // docked with the base: make and fit here what can be, and let go when the ship has to fly or nothing is left. A job in the base's own machines runs on without the ship (live 2026-12-20)
        bool atWork = false;
        if (!_dryRun && _manualGet is null && _assets.Base(w.Ship.SolarSystemId) is { Aboard: false, Join: false } home && home.Sections.Select(s => s.SectionId).ToHashSet() is { Count: > 0 } part && w.Sections.Any(s => part.Contains(s.SectionId)))
        {
            var there = w.Modules.Where(m => m.Placement?.SectionId is { } s && part.Contains(s)).Select(m => m.ModuleId).ToHashSet();
            // jobs run on while the ship flies, aboard and at the base (user, 2026-12-20): start what can be started, then go out for more
            bool baseBusy = w.Facilities.Any(f => there.Contains(f.ModuleId) && f.Job is { State: FacilityJobState.Running or FacilityJobState.Ready });
            atWork = _fittingWaits || plan.Steps.Any(s => s.State == StepState.Ready && s.FacilityId is not null && !InBackoff(StepKey(s))) || baseBusy && plan.Acquisitions.Count == 0;
        }

        // needs: one at a time, flying ones count as the flying job
        foreach (var need in tier.Needs)
        {
            bool powerNeed = need.Kind is NeedKind.BringOnline or NeedKind.LoadCharge && need.Blocker == PowerOff;
            if (need.Blocker != null && !powerNeed) continue;
            var handler = _handlers.FirstOrDefault(h => h.CanHandle(need));
            if (handler is null) { if (need.Kind != NeedKind.ObtainItem) unhandled.Add(need); continue; }
            if (IsRunningKey(need.Id)) { busy = true; continue; }
            if (atWork && need.Id == TierEngine.VisitBaseId && need.BuildSection is null) { busy = true; continue; }
            bool fly = handler.IsFlyingJob(need);
            if (fly && (flying || _fittingWaits && need.Kind != NeedKind.AddSection)) { busy = true; continue; }
            if (!fly && need.Kind is NeedKind.InstallModule or NeedKind.LinkModule or NeedKind.AddSection && flying) { busy = true; continue; }
            if (InBackoff(need.Id)) { if (_backoff[need.Id].Long) failedNeeds.Add(need); else busy = true; continue; }
            StartNeed(handler, need, fly);
            busy = true;
            flying |= fly;
            if (fly) break;
        }

        // a finished product that does not fit: room first, nothing else is started that would fill the hold again
        if (!_dryRun && !flying && _room is { } makeRoom && status.Level == SafetyLevel.Clear && !status.Cooling && !InBackoff("make-room") && !AnyRunning()
            && w.Facilities.Select(f => (f.ModuleId, Needs: f.Job is { State: FacilityJobState.Ready } j ? _production.NeedsRoom(j.JobId) : null)).FirstOrDefault(x => x.Needs > 0) is { Needs: { } needM3 } waiting)
        {
            _feed.Info($"A finished product needs {needM3:0} m3 in the hold: making room.");
            Emit(new Activity("Making room in the hold for a finished product."));
            var goal = tier.Goals.Select(g => g.Id).FirstOrDefault() ?? "";
            Launch("make-room", true, null, async token =>
            {
                var rep = await makeRoom.RunAsync(waiting.ModuleId, needM3, goal, token).ConfigureAwait(false);
                _feed.Info($"Making room: {rep.Outcome} - {rep.Message}");
                NoteResult("make-room", rep.Outcome, "making room in the hold");
            });
        }
        if (IsRunningKey("make-room")) return null;

        // production: every Ready step in a free facility, before any flying job
        var offline = plan.Steps.Where(s => s.State == StepState.FacilityOffline).ToList();
        foreach (var step in plan.Steps.Where(s => s.State == StepState.Ready && s.FacilityId is not null))
        {
            long fid = step.FacilityId!.Value;
            string key = StepKey(step);
            if (IsRunningFacility(fid)) { busy = true; continue; }
            if (InBackoff(key)) continue;
            StartStep(step, key, fid);
            busy = true;
        }
        busy |= w.Facilities.Any(f => f.Job is { State: FacilityJobState.Running or FacilityJobState.Paused });
        if (offline.Count > 0 && plan.Steps.All(s => s.State is StepState.FacilityOffline or StepState.WaitingForInput) && !_dryRun && !IsRunningKey("ensure-power"))
        {
            var ids = offline.SelectMany(s => w.Recipes.Where(r => r.RecipeId == s.RecipeId).SelectMany(r => r.FacilityIds)).Distinct().ToList();
            LaunchPlain("ensure-power", () => EnsurePowerAsync(ids));
            busy = true;
        }

        // 6. one flying job
        string? miningRequest = null;
        if (!flying && !_fittingWaits && !_dryRun && _tidy is { } tidy && status.Level == SafetyLevel.Clear && !status.Cooling && !InBackoff("tidy") && _manualGet is null && tidy.Due(w))
        {
            flying = true;
            _feed.Info($"The hold has {w.Cargo.Count} stacks, which makes the game stand still: tidying it at the base place.");
            var seen = w;
            Launch("tidy", true, null, async token =>
            {
                var rep = await tidy.RunAsync(seen, token).ConfigureAwait(false);
                _feed.Info($"Tidy: {rep.Outcome} - {rep.Message}");
                NoteResult("tidy", rep.Outcome, "merging the stacks");
            });
        }
        busy |= flying;      // on its way or mining: nothing to ask (live 2026-12-19: "needs you" for the whole trip)
        if (!flying && !atWork && !_fittingWaits && status.Level == SafetyLevel.Clear && !status.Cooling && plan.Acquisitions.Count > 0)
        {
            var (started, request) = await TryMiningAsync(w, tier, plan, ct).ConfigureAwait(false);
            busy |= started;
            miningRequest = request;

        }

        // 7. requests
        var requestText = miningRequest;
        if (!busy)
        {
            var sources = new List<SourceOption>();
            var next = NextStepPicker.Pick(tier, plan, sources);
            if (failedNeeds.Count > 0 && unhandled.Count == 0)
                requestText ??= "This failed repeatedly and is paused for 10 minutes; please fix it by hand if you can: " + string.Join("; ", failedNeeds.Take(3).Select(n => n.Explanation.TrimEnd('.')));
            else if (unhandled.Count > 0)
                requestText ??= "This version cannot do the following by itself; please do it by hand and the app goes on: " + string.Join("; ", unhandled.Take(3).Select(n => n.Explanation.TrimEnd('.')));
            else if (miningRequest is null && plan.Acquisitions.Count > 0 && tier.Requests.Count == 0 && (_config.Mining.Mode == PlaceMode.Rules || plan.Acquisitions.All(a => !a.SourceKnown))) { }      // the search for ore pauses between two tries, or the ship cools down first: its own work, nothing for the user
            else if (next.Kind == NextStepKind.AskUser) requestText ??= next.Text;
            else if (next.Kind == NextStepKind.Done) { if (!_doneTold) { _doneTold = true; _feed.Info(next.Text); } }
            else if (plan.Goals.All(g => g.State == GoalState.Idle) && tier.Milestone.Count == 0) { }          // last tier, all goals idle: keep watching
            else if (next.Kind == NextStepKind.Wait && w.Facilities.Any(f => f.Job != null)) { }
            else if (next.Kind == NextStepKind.Wait && plan.Goals.Any(g => g.State == GoalState.Completing)) { }
            else if (next.Kind == NextStepKind.Wait && tier.Needs.Count == 0 && plan.Steps.Count == 0 && plan.Goals.All(g => g.State != GoalState.Active)) { }
            else
            {
                _log.Write("error", new JsonObject { ["text"] = "a pass neither started, waited for nor asked for anything", ["next"] = next.Text });
                requestText ??= tier.Requests.Count > 0 ? tier.Requests[0].Action : ConfigHelp(tier.TierId, next.Text);
            }
        }
        if (requestText is null && tier.Requests.Count > 0 && !busy) requestText = tier.Requests[0].Action;
        if (ManualStuck(busy, requestText)) return null;
        if (requestText is not null) OpenRequest(Slug(requestText), requestText); else CloseRequest();

        _feed.Status($"Tier {tier.TierId}: {(busy ? "working" : requestText is not null ? "waiting for you" : "idle")}");
        await RestIfIdleAsync(w, status, busy, ct).ConfigureAwait(false);
        return null;
    }

    private string ConfigHelp(string tierId, string fallback)
    {
        var t = _config.Tiers.FirstOrDefault(x => x.Id == tierId);
        return t is { Help.Length: > 0 } ? t.Help : fallback;
    }

    private static string Slug(string text) => text.Length > 60 ? text[..60] : text;

    // ------------------------------------------------------------------ running tasks

    private bool IsFlying() { lock (_lock) return _running.Any(r => r.Flying); }
    private bool IsRunningKey(string key) { lock (_lock) return _running.Any(r => r.Key == key); }
    private bool IsRunningFacility(long id) { lock (_lock) return _running.Any(r => r.Facility == id); }
    private bool AnyRunning() { lock (_lock) return _running.Count > 0; }

    private bool InBackoff(string key)
        => _backoff.TryGetValue(key, out var b) && b.Until > _time.GetUtcNow();

    private static string StepKey(PlanStep s) => $"step:{s.RecipeId.ToString(CultureInfo.InvariantCulture)}:{string.Join(",", s.Inputs.Select(i => i.TypeId.ToString(CultureInfo.InvariantCulture)))}";

    private void NoteResult(string key, JobOutcome outcome, string what, bool space = false)
    {
        var now = _time.GetUtcNow();
        if (outcome is JobOutcome.Done or JobOutcome.Partial)
        {
            if (space) _backoff[key] = new Backoff(0, now + Spacing, false); else _backoff.Remove(key);
            return;
        }
        if (outcome == JobOutcome.Interrupted) return;
        if (outcome == JobOutcome.Unknown) { _backoff[key] = new Backoff(0, now + SkipUnknown); _feed.Info($"{what}: the outcome is not known; looking again in 2 minutes."); return; }
        int n = (_backoff.TryGetValue(key, out var b) ? b.Failures : 0) + 1;
        if (n >= 3)
        {
            _backoff[key] = new Backoff(0, now + SkipFailed);
            _feed.Alert("fail-" + key, $"{what} failed 3 times in a row; skipping it for 10 minutes.");
        }
        else _backoff[key] = new Backoff(n, DateTimeOffset.MinValue);
    }

    private readonly TidyJob? _tidy;
    private readonly MakeRoomJob? _room;

    private void Launch(string key, bool flying, long? facility, Func<CancellationToken, Task> work)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_jobsCts.Token);
        // registered before the task starts: a job that ends at once must find its entry to remove
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _running.Add(new Running(key, flying, facility, done.Task));
        _ = Task.Run(async () =>
        {
            try { await work(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                _log.Write("error", new JsonObject { ["text"] = "job crashed", ["job"] = key, ["error"] = e.Message });
                _feed.Alert("crash-" + key, $"{key} stopped with an error: {e.Message}");
                NoteResult(key, JobOutcome.Refused, key);
            }
            finally
            {
                lock (_lock) _running.RemoveAll(r => r.Key == key);
                BoardIdleCheck();
                cts.Dispose();
                done.TrySetResult();
                Wake();
            }
        });
    }

    private void LaunchPlain(string key, Func<Task> work) => Launch(key, false, null, _ => work());

    private async Task EnsurePowerAsync(IReadOnlyList<long> ids)
    {
        var rep = await _ship.EnsurePowerAsync(ids, _jobsCts.Token).ConfigureAwait(false);
        if (rep.Outcome != JobOutcome.Done) _feed.Info("Power: " + rep.Message);
    }

    private void StartStep(PlanStep step, string key, long facility)
    {
        _feed.Info($"Starting {step.StartableRuns} of {step.Runs.ToString("0.##", CultureInfo.InvariantCulture)} runs of {step.RecipeName}.");
        ReportStepStart(key, $"Refining {step.RecipeName}");
        Launch(key, false, facility, async ct =>
        {
            var work = _production.RunAsync(step, ct);
            // told only when it really runs: a refused start ends within seconds
            if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10), _time, ct)).ConfigureAwait(false) != work && !ct.IsCancellationRequested)
            {
                var job = _client is null ? null : (await JobReads.JobAsync(_client, facility, ct).ConfigureAwait(false)).Job;
                DateTimeOffset? ends = job is { SecondsLeft: > 0 } && job.RecipeId == step.RecipeId && !string.Equals(job.State, "paused", StringComparison.OrdinalIgnoreCase) ? _time.GetUtcNow().AddSeconds(job.SecondsLeft) : null;
                double runs = ends is not null && job!.Runs > 0 ? job.Runs : step.Runs;      // the time belongs to the runs of this job
                Emit(new Activity($"Crafting {step.RecipeName}" + (runs > 1 ? $" ({runs.ToString("0", CultureInfo.InvariantCulture)} runs)." : ".")) { EndsAt = ends });
            }
            var rep = await work.ConfigureAwait(false);
            ReportStepEnd(key, rep.Outcome, rep.Message);
            _feed.Info($"{step.RecipeName}: {rep.Outcome} - {rep.Message}");
            NoteResult(key, rep.Outcome, step.RecipeName);
            foreach (var (output, share) in rep.OutputYields)
            {
                if (share >= 0.95) continue;
                double factor = rep.Code == "low_yield" && share < _config.MinYieldRatio ? 0 : share;
                foreach (var input in step.Inputs) _state.SetYield(step.RecipeId, input.TypeId, output, factor);
            }
            _state.Save();
        });
    }

    private void StartNeed(INeedHandler handler, BuildNeed need, bool flying)
    {
        _feed.Info(need.Explanation);
        if (need.Id == TierEngine.VisitBaseId) Emit(new Activity("Going to the base: " + need.Explanation));
        else if (need.Kind == NeedKind.FoundAssembly) Emit(new Activity("Taking the base section to its hidden place."));      // never where
        Board?.Start("need", need.Explanation.Length > 90 ? need.Explanation[..90] : need.Explanation);
        Launch(need.Id, flying, null, async ct =>
        {
            var rep = await handler.RunAsync(need, ct).ConfigureAwait(false);
            Board?.End("need", rep.Outcome is JobOutcome.Done or JobOutcome.Partial ? StepStatus.Done : StepStatus.Failed, rep.Message);
            _feed.Info($"{need.ItemName}: {rep.Outcome} - {rep.Message}");
            if (need.Kind == NeedKind.Errand)
            {
                lock (_errandLock)
                {
                    if (rep.Outcome == JobOutcome.Done) _errandsDone.Add(need.Id);
                    else if (rep.Outcome is not JobOutcome.Interrupted) _errandFails[need.Id] = _errandFails.GetValueOrDefault(need.Id) + 1;
                }
            }
            if (rep.Outcome == JobOutcome.Done && need.Kind is (NeedKind.InstallModule or NeedKind.AddSection)) Emit(new Activity($"Fitted: {need.ItemName}."));
            NoteResult(need.Id, rep.Outcome, need.ItemName, space: true);
        });
    }

    // ------------------------------------------------------------------ mining

    private async Task<(bool Started, string? Request)> TryMiningAsync(WorldSnapshot w, TierResult tier, Plan plan, CancellationToken ct)
    {
        var ordered = plan.Acquisitions
            .OrderBy(a => tier.Goals.FirstOrDefault(g => g.Id == a.GoalId)?.Priority ?? 99).ThenBy(a => a.GoalId, StringComparer.Ordinal).ThenBy(a => a.TypeId).ToList();
        if (_mining is null || _pilot is null)
            return (false, "Mining is not available in this version: please get " + string.Join(", ", ordered.Select(a => $"{a.Quantity.ToString("0.##", CultureInfo.InvariantCulture)} x {Name(w, a.TypeId)}")) + " yourself.");

        double free = w.Containers.Where(c => !c.Dedicated).Sum(c => Math.Max(0, c.Free));
        if (free < _config.Mining.CargoMarginM3)
            return (false, HoldFullText(w, plan, free));

        var surr = await _scanner.ScanAsync(w, ct).ConfigureAwait(false);
        _places.RecordScan(surr);
        var locCtx = MiningContext(w);
        string? firstProblem = null;
        bool rulesMode = _config.Mining.Mode == PlaceMode.Rules;   // spec 23: no approval per rock
        var lacking = new List<Acquisition>();
        foreach (var a in ordered.Where(a => a.SourceKnown || rulesMode && !a.Explanation.Contains("looted or traded", StringComparison.Ordinal)))
        {
            var options = ResourceLocator.Find(a.TypeId, w, surr, _places.All, _config, tier.Limits, locCtx);
            var open = options.FirstOrDefault(o => o.Approved && o.Blockers.Count == 0);
            string ore = Name(w, a.TypeId);
            if (open is null)
            {
                var ask = options.FirstOrDefault(o => !o.Approved && o.Blockers.All(b => b == ResourceLocator.BlockerNotApproved));
                if (ask is not null && !rulesMode)
                {
                    string q = $"Mine {ore} at {ask.PlaceId}, {Dist(ask.DistanceM)}?";
                    if (_approvals is not null && !_dryRun && _asked.Add(ask.PlaceId))
                    {
                        if (await _approvals.AskAsync(q, ct).ConfigureAwait(false)) { _sessionApproved.Add(ask.PlaceId); _userAnswered = true; Wake(); return (false, null); }
                    }
                    firstProblem ??= $"To mine {ore} the app needs an approved place. {q} Say yes, or add it to mining.places in config/automation.yaml:\n{PlaceEntry(ask, w, ore)}";
                }
                else if (options.Count > 0) firstProblem ??= $"{ore} is known at {options[0].PlaceId} but: {string.Join("; ", options[0].Blockers)}.";
                if (options.Count == 0 || options.All(o => o.Blockers.Count > 0)) lacking.Add(a);
                continue;
            }
            double units = a.Quantity;
            var cfg = _config.Mining.Places.FirstOrDefault(p => p.Id == open.PlaceId);
            if (cfg is not null) units = Math.Min(units, cfg.MaxUnitsPerTrip);
            if (w.VolumePerUnit.TryGetValue(a.TypeId, out double vol) && vol > 0) units = Math.Min(units, Math.Floor((free - _config.Mining.CargoMarginM3) / vol));
            if (units < 1) return (false, HoldFullText(w, plan, free));
            string key = $"mine:{open.PlaceId}:{a.TypeId.ToString(CultureInfo.InvariantCulture)}";
            if (InBackoff(key)) { firstProblem ??= $"Mining {ore} at {open.PlaceId} failed repeatedly; waiting 10 minutes before trying again."; continue; }
            var order = new MiningOrder(a.GoalId, open.PlaceId, null, a.TypeId, units);
            _feed.Info($"Mining {units.ToString("0.##", CultureInfo.InvariantCulture)} {ore} at {open.PlaceId}.");
            AutoBegin("Mining " + ore, new ActivityStep("fly", "fly", "Fly to the " + ore + " rock", StepStatus.Next), new ActivityStep("mine", "mine", $"Mine until {units.ToString("0.##", CultureInfo.InvariantCulture)} {ore}", StepStatus.Next, null, units, "units"),
                new ActivityStep("pick", "pick", "Pick up the chunks", StepStatus.Next));
            Emit(new Activity($"Mining {units.ToString("0.##", CultureInfo.InvariantCulture)} {ore}, {Dist(open.DistanceM)} away."));
            Launch(key, true, null, async token =>
            {
                var rep = await _mining.RunAsync(order, token).ConfigureAwait(false);
                _feed.Info($"Mining {ore}: {rep.Outcome} - {rep.Message}");
                NoteResult(key, rep.Outcome, "mining " + ore);
                if (rep.Mined > 0) Emit(new Activity($"Mined {rep.Mined.ToString("0.##", CultureInfo.InvariantCulture)} {ore}."));
                if (rep.Mined > 0 && rep.BeamSeconds > 0) _places.RecordMined(open.PlaceId, ore, rep.Mined, rep.BeamSeconds);
            });
            return (true, null);
        }
        if (rulesMode && lacking.Count > 0 && _search is not null)
        {
            var started = StartSearch(w, lacking, surr, tier.Limits);
            if (started.Started || started.Request is not null) return started;
        }
        return (false, firstProblem);
    }

    private LocatorContext MiningContext(WorldSnapshot w)
    {
        var nowUtc = _time.GetUtcNow();
        var busy = _places.All.Where(p => _places.IsBusy(p.Id, nowUtc) || p.Position is { } at && _places.IsHot(p.SolarSystemId, at, nowUtc)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var safe = _places.Visits.Where(v => v.Safe && !v.Attacked && nowUtc - v.At <= TimeSpan.FromHours(1)).Select(v => v.LeadId).ToHashSet(StringComparer.Ordinal);
        return new LocatorContext(_places.RockOres, _sessionApproved.Snapshot(), _search?.Home(w), busy, safe);
    }

    private string? _searchFor;
    private DateTimeOffset _searchSince;
    private int _searchLooked;

    private (bool Started, string? Request) StartSearch(WorldSnapshot w, List<Acquisition> lacking, Surroundings surr, TierLimits limits)
    {
        var ores = lacking.Select(a => Name(w, a.TypeId)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string wanted = SourceSearch.WantedKeyOf(ores);
        string key = "search:" + wanted;
        if (_search!.Paused) return (false, null);
        if (InBackoff(key)) return (false, null);
        if (w.CanLeap != true && !(w.CanCast == true && _config.Travel.AllowHop))
            return (false, $"No known source of {string.Join(", ", ores)} and the ship cannot search yet: it needs the Leap or casting.");
        // found = a place the mining job would really go to. A place that is known but empty, busy or too hot ended the search before it began (live 2026-12-19)
        var goal = new SearchGoal(string.Join(", ", ores), wanted, snap =>
        {
            var ctx = MiningContext(snap);
            var here = surr with { ShipPosition = snap.Ship.Position };
            return lacking.Any(a => ResourceLocator.Find(a.TypeId, snap, here, _places.All, _config, limits, ctx).Any(o => o.Approved && o.Blockers.Count == 0));
        }, false);
        AutoBegin("Searching for " + string.Join(", ", ores), new ActivityStep("search", "search", "Search for " + string.Join(", ", ores), StepStatus.Next));
        // one search goes on over breaks (heat, fitting): told once, and the time counts from its first start
        if (_searchFor != wanted) { _searchFor = wanted; _searchSince = _time.GetUtcNow(); _searchLooked = _search.Looked; Emit(new Activity($"Searching for {goal.Description}.")); }
        Launch(key, true, null, async token =>
        {
            Board?.Start("search", "Search for " + string.Join(", ", ores));
            var rep = await _search.RunAsync(goal, token).ConfigureAwait(false);
            Board?.End("search", rep.Code == "found" ? StepStatus.Done : rep.Outcome == JobOutcome.Interrupted ? StepStatus.Next : StepStatus.Failed, rep.Message);
            _feed.Info($"Search: {rep.Outcome} - {rep.Message}");
            if (rep.Code == "found") { Emit(new SearchFinished(true, goal.Description, $"after {Math.Max(1, (_time.GetUtcNow() - _searchSince).TotalMinutes).ToString("0", CultureInfo.InvariantCulture)} min, {_search.Looked - _searchLooked} places looked at")); _searchFor = null; }
            else if (rep.Code == "leads_used") Emit(new SearchFinished(false, goal.Description, "all leads are used; the search starts again after 24 hours"));
            var now = _time.GetUtcNow();
            if (rep.Code is "leads_used" or "search_paused") _backoff[key] = new Backoff(0, now + SkipFailed, true);
            else if (rep.Code is "fuel" or "found") _backoff[key] = new Backoff(0, now + Spacing, false);
            else NoteResult(key, rep.Outcome, "the search for " + goal.Description);
        });
        return (true, null);
    }

    private static string PlaceEntry(SourceOption o, WorldSnapshot w, string ore)
        => $"  - id: {o.PlaceId}\n    solar_system_id: {w.Ship.SolarSystemId.ToString(CultureInfo.InvariantCulture)}\n    radius_m: 50000\n    ores: [{ore}]\n    max_units_per_trip: 10   (add site_id or position from the 'places' command)";

    private string HoldFullText(WorldSnapshot w, Plan plan, double free)
    {
        var top = plan.Surplus.OrderByDescending(s => s.Volume ?? 0).Take(5).Select(s => $"{s.Quantity.ToString("0.##", CultureInfo.InvariantCulture)} {Name(w, s.TypeId)}{(s.Volume is double v ? $" ({v.ToString("0.##", CultureInfo.InvariantCulture)} m3)" : "")}").ToList();
        string need = _config.Mining.CargoMarginM3.ToString("0.##", CultureInfo.InvariantCulture);
        string have = free.ToString("0.##", CultureInfo.InvariantCulture);
        return top.Count > 0
            ? $"The hold is full ({have} m3 free, {need} m3 needed to mine). Throw away by hand if you agree, largest first: {string.Join(", ", top)}."
            : $"The hold is full ({have} m3 free, {need} m3 needed to mine) and nothing in it is surplus. Make room by hand.";
    }

    private static string Name(WorldSnapshot w, int id) => w.TypeNames.TryGetValue(id, out var n) ? n : "type " + id.ToString(CultureInfo.InvariantCulture);
    private static string Dist(double? m) => m is null ? "distance unknown" : m < 10_000 ? $"{m.Value.ToString("0", CultureInfo.InvariantCulture)} m" : $"{(m.Value / 1000).ToString("0", CultureInfo.InvariantCulture)} km";

    // ------------------------------------------------------------------ requests

    private readonly HashSet<int> _qualityRead = [];

    private void OpenRequest(string key, string text)
    {
        var now = _time.GetUtcNow();
        if (_requestKey == key && now - _requestShown < RequestRepeat) return;
        bool repeat = _requestKey == key;
        _requestKey = key;
        _requestShown = now;
        _feed.Alert(key, (repeat ? "(still open) " : "") + text);
        _lastRequestText = text;
        Emit(new ProblemOpened(key, text));
        if (_client is not null && !_dryRun)
            _ = NotifyAsync(text);
    }

    private async Task NotifyAsync(string text)
    {
        try
        {
            await _client!.ActAsync("notify_player", new JsonObject { ["text"] = text.Length > 300 ? text[..300] : text }, new CommandIntent(IntentKind.User, "request"), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) { _log.Write("note", new JsonObject { ["text"] = "notify_player failed", ["error"] = e.Message }); }
    }

    private void CloseRequest()
    {
        if (_requestKey is null) return;
        _feed.Info("Request closed: it is no longer needed.");
        Emit(new ProblemClosed(_requestKey));
        _requestKey = null;
    }
}

/// <summary>A dictionary with one lock; enumeration works on a copy.</summary>
internal sealed class LockedMap<TValue> : IEnumerable<KeyValuePair<string, TValue>>
{
    private readonly Dictionary<string, TValue> _map = new(StringComparer.Ordinal);
    private readonly object _l = new();
    public TValue this[string key] { get { lock (_l) return _map[key]; } set { lock (_l) _map[key] = value; } }
    public bool TryGetValue(string key, out TValue value) { lock (_l) return _map.TryGetValue(key, out value!); }
    public bool Remove(string key) { lock (_l) return _map.Remove(key); }
    public bool ContainsKey(string key) { lock (_l) return _map.ContainsKey(key); }
    public IReadOnlyList<TValue> Values { get { lock (_l) return _map.Values.ToList(); } }
    public IEnumerator<KeyValuePair<string, TValue>> GetEnumerator() { List<KeyValuePair<string, TValue>> c; lock (_l) c = _map.ToList(); return c.GetEnumerator(); }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
