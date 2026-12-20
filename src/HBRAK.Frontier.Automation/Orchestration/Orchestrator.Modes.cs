using System.Globalization;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>Spec 25: who decides what to do. Auto = queued jobs first, then the tiers; QueueOnly = only queued jobs, then Rest; Nothing = no new work.</summary>
public enum RunMode { Auto, QueueOnly, Nothing }

/// <summary>
/// The mode switch and the manual jobs of spec 25. Without <see cref="Queue"/> and <see cref="Board"/> none of this runs and <c>run</c> behaves as before.
/// A <c>get</c> job is planned like a tier goal (<c>manual:&lt;id&gt;</c>): the planner, production, mining and search work unchanged. The other kinds run as one flying task.
/// </summary>
public sealed partial class Orchestrator
{
    private volatile RunMode _mode = RunMode.Auto;
    private ManualJob? _manualGet;
    private volatile bool _skip;
    private string? _manualGoalId;
    private DateTimeOffset? _stuckSince;
    private static readonly TimeSpan StuckFor = TimeSpan.FromSeconds(90);

    /// <summary>The jobs of the user. null = none: the orchestrator works as in spec 15.</summary>
    private JobQueue? _queue;
    /// <summary>A job added to the queue wakes a resting ship.</summary>
    public JobQueue? Queue
    {
        get => _queue;
        set
        {
            if (_queue is not null) _queue.Changed -= OnQueueChanged;
            _queue = value;
            if (value is not null) value.Changed += OnQueueChanged;
        }
    }

    // only a job that waits is a reason to wake: the end of a Rest job changes the queue too, and must not switch the power on again
    private void OnQueueChanged() { if (_queue?.NextWaiting is not null) _userAnswered = true; Wake(); }

    /// <summary>What the page shows. null = nothing is reported.</summary>
    public IActivityBoard? Board { get; set; }

    /// <summary>The tier chosen in the last pass (null before the first).</summary>
    public string? TierId => _tierId;

    public RunMode Mode
    {
        get => _mode;
        set
        {
            var old = _mode;
            _mode = value;
            if (value != RunMode.Nothing && value != old) _userAnswered = true;     // Auto pressed while resting wakes the ship
            // only the auto job is interrupted: when a queued job is running, the flying task is its own
            if (old == RunMode.Auto && value != RunMode.Auto && Queue?.Running is null) _ = InterruptFlyingAsync("auto mode is off");
            Wake();
        }
    }

    /// <summary>The running job is interrupted in a safe way (beam off, ship stopped) and waits at the end of the queue.</summary>
    public void Skip()
    {
        _skip = true;
        _ = InterruptFlyingAsync("the job is skipped");
        Wake();
    }

    /// <summary>Beam off and the movement stopped, within 15 s. Production in the facilities runs on.</summary>
    private async Task InterruptFlyingAsync(string reason)
    {
        if (_mining is not null) { try { await _mining.InterruptAsync(reason).ConfigureAwait(false); } catch (Exception e) { _log.Write("note", new System.Text.Json.Nodes.JsonObject { ["text"] = "mining interrupt failed", ["error"] = e.Message }); } }
        if (_pilot is not null) { try { await _pilot.InterruptAsync(reason).ConfigureAwait(false); } catch (Exception e) { _log.Write("note", new System.Text.Json.Nodes.JsonObject { ["text"] = "pilot interrupt failed", ["error"] = e.Message }); } }
    }

    private static string N(double v) => v.ToString("#,0.##", CultureInfo.InvariantCulture);
    private static string UnitText(MaterialUnit u) => u == MaterialUnit.Kg ? "kg" : "units";

    private void ShowSafety(SafetyStatus s)
    {
        if (Board is not { } b) return;
        if (s.Level == SafetyLevel.Clear && !s.Cooling) { b.Override(null); return; }
        if (b.OverrideText is not null) return;
        string text = s.Cooling ? "Cooling down"
            : s.Reasons.Count == 0 ? "Safety is holding the ship"
            : char.ToUpperInvariant(s.Reasons[0][0]) + s.Reasons[0][1..];
        b.Override(text);
    }

    // ------------------------------------------------------------------ the gate, before the normal pass

    /// <summary>True: the pass is over (a manual job or the mode decided). False: the normal pass goes on, with the goal of a <c>get</c> job in place of the tier goals.</summary>
    private async Task<bool> ManualGateAsync(WorldSnapshot w, SafetyStatus status, CancellationToken ct)
    {
        if (Queue is not { } q) return false;
        if (_skip) { _skip = false; SkipNow(q); }
        PublishBoard(w);
        if (_mode == RunMode.Nothing) return true;

        var running = q.Running;
        bool safe = status.Level == SafetyLevel.Clear && !status.Cooling;
        if (running is null)
        {
            _manualGet = null;
            var next = q.NextWaiting;
            if (next is null)
            {
                if (_mode == RunMode.Auto) return false;       // the tiers decide
                await IdleInQueueModeAsync(w, status, ct).ConfigureAwait(false);
                return true;
            }
            if (!safe) return true;
            if (IsFlying()) return true;                       // an auto job finishes (or is interrupted) first
            running = StartManual(q, next, w);
            if (running is null) return true;
        }
        if (running.Kind == ManualKind.Get)
        {
            if (_manualGet?.Id != running.Id) _manualGet = running;
            return false;
        }
        _manualGet = null;
        if (IsRunningKey("manual:" + running.Id) || !safe || IsFlying()) return true;
        LaunchManual(q, running, w);
        return true;
    }

    private async Task IdleInQueueModeAsync(WorldSnapshot w, SafetyStatus status, CancellationToken ct)
    {
        _feed.Status("Auto mode is off and no job is waiting.");
        Board?.End();
        await RestIfIdleAsync(w, status, false, ct).ConfigureAwait(false);
    }

    private void SkipNow(JobQueue q)
    {
        if (q.Running is { } r)
        {
            q.MoveToEnd(r.Id, "Skipped");
            _feed.Info("Skipped a job: it waits at the end of the queue.");
        }
        _manualGet = null;
        Board?.End();
    }

    // ------------------------------------------------------------------ start

    private static string Fail1(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, @"^Tier [\w-]+: ", "");
        int i = s.IndexOf(". ", StringComparison.Ordinal);
        s = (i > 0 ? s[..(i + 1)] : s).Trim();
        return s.Length == 0 ? "The job cannot go on." : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private ManualJob? StartManual(JobQueue q, ManualJob job, WorldSnapshot w)
    {
        if (job.Kind == ManualKind.Get)
        {
            if (job.TypeId is not int type) { FailManual(q, job, "No item was chosen."); return null; }
            if (!(job.Amount > 0)) { FailManual(q, job, "The amount must be more than zero."); return null; }
            double stock = job.GoalStock ?? w.Cargo.Where(c => c.TypeId == type).Sum(c => c.Quantity) + job.Amount;   // extra: stock now + amount, saved
            if (w.VolumePerUnit.TryGetValue(type, out double vol) && vol > 0)
            {
                double room = w.Containers.Where(c => !c.Dedicated).Sum(c => Math.Max(0, c.Capacity));
                if (job.Amount * vol > room && room > 0) { FailManual(q, job, $"{N(job.Amount)} {Name(w, type)} does not fit in the hold ({N(room)} m3)."); return null; }
            }
            q.Update(job.Id, j => j with { GoalStock = stock });
        }
        q.SetState(job.Id, ManualState.Running);
        var started = q.Get(job.Id)!;
        _feed.Info("Starting the job: " + Title(started, w) + ".");
        if (started.Kind != ManualKind.Get) Board?.Begin(Title(started, w), true, started.Id, StepsOf(started, w), null, null);   // a get job shows itself with the first plan, steps and all
        return started;
    }

    private static MaterialUnit UnitOf(WorldSnapshot w, int type)
    {
        var s = w.Cargo.FirstOrDefault(c => c.TypeId == type);
        if (s is not null) return s.Unit;
        foreach (var r in w.Recipes) foreach (var o in r.Outputs) if (o.TypeId == type) return o.Unit;
        return MaterialUnit.Units;
    }

    private string Title(ManualJob j, WorldSnapshot w) => j.Kind switch
    {
        ManualKind.Get => "Getting " + Name(w, j.TypeId ?? 0),
        ManualKind.Search => "Searching for " + Name(w, j.TypeId ?? 0),
        ManualKind.Go => "Flying to " + PlaceName(j.PlaceId),
        ManualKind.Home => "Going home",
        ManualKind.Dock => "Docking",
        ManualKind.Undock => "Undocking",
        _ => "Resting",
    };

    /// <summary>Readable names of places (the page knows them from the map); null = use the id.</summary>
    public Func<string, string?>? PlaceNames { get; set; }
    private string PlaceName(string? id) => id is null ? "the place" : PlaceNames?.Invoke(id) ?? id;

    private IReadOnlyList<ActivityStep> StepsOf(ManualJob j, WorldSnapshot w) => j.Kind switch
    {
        ManualKind.Go => [new ActivityStep("go", "go", "Fly to " + PlaceName(j.PlaceId), StepStatus.Next)],
        ManualKind.Dock => [new ActivityStep("dock", "dock", "Fly to the dock and clamp on", StepStatus.Next)],
        ManualKind.Undock => [new ActivityStep("undock", "undock", "Leave the dock", StepStatus.Next)],
        ManualKind.Home => [new ActivityStep("home", "home", "Fly back to the base", StepStatus.Next)],
        ManualKind.Search => [new ActivityStep("search", "search", "Search for " + Name(w, j.TypeId ?? 0), StepStatus.Next)],
        _ => [new ActivityStep("rest", "rest", "Park if hot and switch the ship off", StepStatus.Next)],
    };

    private void FailManual(JobQueue q, ManualJob job, string reason)
    {
        _feed.Alert("job-failed-" + job.Id, "A job failed: " + reason);
        q.SetState(job.Id, ManualState.Failed, reason);
        _manualGet = null;
        Board?.End();
        Wake();
    }

    private void CompleteManual(JobQueue q, ManualJob job)
    {
        q.SetState(job.Id, ManualState.Done);
        _feed.Info("The job is done.");
        _manualGet = null;
        Board?.Complete();
        Wake();
    }

    // ------------------------------------------------------------------ the other kinds: one flying task

    private void LaunchManual(JobQueue q, ManualJob job, WorldSnapshot w)
    {
        string key = "manual:" + job.Id;
        var intent = new CommandIntent(IntentKind.Travel, "queued job", key);
        _approvedIds?.Add([key]);
        string stepId = StepsOf(job, w)[0].Id;
        Board?.Start(stepId, StepsOf(job, w)[0].Text);
        Launch(key, true, null, async ct =>
        {
            JobReport rep;
            try { rep = await RunManualAsync(job, w, intent, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { rep = JobReport.Of(JobOutcome.Interrupted, "interrupted", "interrupted"); }
            if (rep.Outcome is JobOutcome.Done or JobOutcome.Partial)
            {
                Board?.End(stepId, StepStatus.Done, null);
                CompleteManual(q, job);
            }
            else if (rep.Outcome != JobOutcome.Interrupted)
            {
                Board?.End(stepId, StepStatus.Failed, rep.Message);
                FailManual(q, job, rep.Message);
            }
        });
    }

    private async Task<JobReport> RunManualAsync(ManualJob job, WorldSnapshot w, CommandIntent intent, CancellationToken ct)
    {
        switch (job.Kind)
        {
            case ManualKind.Rest:
                if (_client is null || _dryRun) return JobReport.Of(JobOutcome.Done, "rest", "nothing to rest in a dry run");
                bool ok = await RestNowAsync(true, ct).ConfigureAwait(false);
                return ok || _resting ? JobReport.Of(JobOutcome.Done, "rest", "resting") : JobReport.Of(JobOutcome.Blocked, "rest_failed", "The ship could not be switched off.");
            case ManualKind.Dock:
                return BallOf(job.PlaceId) is { } ball ? await DockAsync(ball, w, intent, ct).ConfigureAwait(false) : JobReport.Of(JobOutcome.Refused, "unknown_dock", "That dock is not known.");
            case ManualKind.Undock:
                return await UndockAsync(intent, ct).ConfigureAwait(false);
            case ManualKind.Go:
            {
                if (_pilot is null) return JobReport.Of(JobOutcome.Refused, "no_pilot", "Flying is not available in this version.");
                var rec = _places.All.FirstOrDefault(p => p.Id == job.PlaceId);
                if (rec is null || (rec.Position is null && rec.SiteId is null)) return JobReport.Of(JobOutcome.Refused, "unknown_place", "This place is not known (no position).");
                if (rec.SolarSystemId != w.Ship.SolarSystemId) return JobReport.Of(JobOutcome.Refused, "other_system", "This place is in another system.");
                if (!w.ShipPowered && await _ship.EnsurePowerAsync(w.Facilities.Select(x => x.ModuleId).ToList(), ct).ConfigureAwait(false) is { Outcome: not JobOutcome.Done } power) return power;
                if (rec.Position is not { } at)      // a site of the cast list has no position: cast to it
                    return _config.Travel.AllowCast ? Travel(await _pilot.CastToSiteAsync(rec.SiteId!.Value, ct).ConfigureAwait(false))
                        : JobReport.Of(JobOutcome.Refused, "cast_not_allowed", "Casting to sites is switched off in the settings.");
                return Travel(await _pilot.GoAsync(at, 2_000, intent, ct).ConfigureAwait(false));
            }
            case ManualKind.Home:
            {
                if (_pilot is null) return JobReport.Of(JobOutcome.Refused, "no_pilot", "Flying is not available in this version.");
                if (_assets.All.Any(x => x.Role == "base" && x.Home && x.SolarSystemId != w.Ship.SolarSystemId))
                    return JobReport.Of(JobOutcome.Refused, "other_system", "Home is in another system, and the app cannot fly between systems yet.");
                var b = _assets.Base(w.Ship.SolarSystemId);
                var target = b?.Position ?? (_places.LastSafeRest is { } r && r.SolarSystemId == w.Ship.SolarSystemId ? r.Position : (Vec3?)null);
                if (target is not { } p) return JobReport.Of(JobOutcome.Refused, "no_home", "There is no base and no safe place known to go back to.");
                return Travel(await _pilot.GoAsync(p, 2_000, intent, ct).ConfigureAwait(false));
            }
            case ManualKind.Search:
            {
                if (_search is null) return JobReport.Of(JobOutcome.Refused, "no_search", "Searching is not available in this version.");
                string ore = Name(w, job.TypeId ?? 0);
                if (w.CanLeap != true && !(w.CanCast == true && _config.Travel.AllowHop)) return JobReport.Of(JobOutcome.Refused, "cannot_search", $"The ship cannot search for {ore} yet: it needs the Leap or casting.");
                var cond = new TierCondition("source_known", new Dictionary<string, string> { ["any_of"] = ore });
                var goal = new SearchGoal(ore, SourceSearch.WantedKeyOf([ore]), snap =>
                {
                    var ctx = new ConditionContext(_places.All, [], _config.Safety.ThreatClearanceM);
                    return ConditionEvaluator.Evaluate(cond, snap, ctx).Truth == Truth.True;
                }, false);
                var rep = await _search.RunAsync(goal, ct).ConfigureAwait(false);
                if (rep.Code == "found") Emit(new SearchFinished(true, ore, null));
                return rep.Code == "found" ? JobReport.Of(JobOutcome.Done, "found", rep.Message) : rep;
            }
        }
        return JobReport.Of(JobOutcome.Refused, "unknown_kind", "This kind of job is not known.");
    }

    private static JobReport Travel(TravelResult r) =>
        r.Arrived ? JobReport.Of(JobOutcome.Done, r.Code, r.Message)
        : r.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase) || r.Message.Contains("interrupt", StringComparison.OrdinalIgnoreCase) || r.Code.EndsWith("_safety", StringComparison.Ordinal) /* held by safety: the job goes on afterwards */ ? JobReport.Of(JobOutcome.Interrupted, r.Code, r.Message)
        : JobReport.Of(JobOutcome.Blocked, r.Code, r.Message);

    // ------------------------------------------------------------------ the get job in the normal pass

    /// <summary>Called after the tier is chosen: the goal of the running <c>get</c> job replaces the goals of the tier, and no blueprint need starts.</summary>
    private TierResult ApplyManual(TierResult tier, WorldSnapshot w)
    {
        PublishAutoNext(tier, w);
        if (_manualGet is not { TypeId: int type, GoalStock: double stock } job) return tier;
        _manualGoalId = "manual:" + job.Id;
        var goal = new GoalConfig(_manualGoalId, type.ToString(CultureInfo.InvariantCulture), StockMeasure.Cargo, stock, stock, 0);
        _approvedIds?.Add([_manualGoalId]);
        // below the fuel reserve the fuel goal stays: it is the way out of Conserve, and a queued job must not hide it
        var reserve = Math.Max(_config.Safety.FuelReserveKg, (w.Vitals.FuelBurnPerMinute ?? 0) * _config.Safety.FuelReserveMinutes);
        var keep = w.Vitals.Fuel is double fuel && fuel < reserve ? tier.Goals.Where(g => g.Measure == StockMeasure.TankAndCargo).ToList() : [];
        return tier with { Goals = [goal, .. keep], Needs = [], Requests = [], Milestone = [] };
    }

    /// <summary>After the plan: refresh the lines of the board, and find out whether the job is done or can never work. True: the pass is over.</summary>
    private bool ManualPlanSeen(WorldSnapshot w, Plan plan)
    {
        if (_manualGet is not { GoalStock: double stock } job || Queue is not { } q) return false;
        var g = plan.Goals.FirstOrDefault(x => x.GoalId == _manualGoalId);
        if (g is null || g.State == GoalState.Blocked)
        {
            FailManual(q, job, g is null ? "The goal could not be planned." : Fail1(g.Explanation));
            return true;
        }
        double have = g.Have;
        double from = stock - job.Amount;
        Board?.MineDrivesJob(plan.Acquisitions.Any(a => a.GoalId == _manualGoalId && a.TypeId == job.TypeId));
        Board?.JobProgress(Math.Max(0, Math.Min(job.Amount, have - from)), job.Amount, UnitText(UnitOf(w, job.TypeId ?? 0)));
        var steps = StepsFrom(plan, w, job);
        if (Board is { } b)
        {
            if (b.Now is { JobId: string shown } && shown == job.Id) b.Plan(steps);
            else b.Begin(Title(job, w), true, job.Id, steps, job.Amount, UnitText(UnitOf(w, job.TypeId ?? 0)));
        }
        if (have >= stock - 1e-6)
        {
            CompleteManual(q, job);
            return true;
        }
        if (plan.Acquisitions.Count == 0 && plan.Steps.Count == 0 && g.InFlight <= 0 && !AnyRunning() && !w.Facilities.Any(f => f.Job != null))
        {
            FailManual(q, job, plan.Problems.Count > 0 ? Fail1(plan.Problems[0]) : $"There is no way to get {Name(w, job.TypeId ?? 0)}: no recipe and no ore for it is known.");
            return true;
        }
        return false;
    }

    private IReadOnlyList<ActivityStep> StepsFrom(Plan plan, WorldSnapshot w, ManualJob job)
    {
        var steps = new List<ActivityStep>();
        bool hasBase = _assets.Base(w.Ship.SolarSystemId) is not null;
        foreach (var a in plan.Acquisitions.Where(a => a.GoalId == _manualGoalId))
        {
            string ore = Name(w, a.TypeId), t = a.TypeId.ToString(CultureInfo.InvariantCulture);
            // in rules mode the rock is chosen on the way; a search step appears by itself when the ore is not known anywhere (see the board)
            steps.Add(a.SourceKnown || _config.Mining.Mode == PlaceMode.Rules ? new ActivityStep("fly:" + t, "fly", $"Fly to the {ore} rock", StepStatus.Next) : new ActivityStep("search:" + t, "search", "Search for " + ore, StepStatus.Next));
            steps.Add(new ActivityStep("mine:" + t, "mine", $"Mine until {N(a.Quantity)} {ore}", StepStatus.Next, null, a.Quantity, "units"));
            steps.Add(new ActivityStep("pick:" + t, "pick", "Pick up the chunks", StepStatus.Next));
            if (hasBase) steps.Add(new ActivityStep("haul:" + t, "haul", "Haul to base", StepStatus.Next));
        }
        foreach (var s in plan.Steps.Where(s => s.GoalId == _manualGoalId))
        {
            var kind = w.Recipes.FirstOrDefault(r => r.RecipeId == s.RecipeId)?.Kind ?? RecipeKind.Refine;
            var o = s.ExpectedOutputs.FirstOrDefault(x => x.TypeId == job.TypeId) ?? s.ExpectedOutputs.FirstOrDefault();
            string what = o is null ? s.RecipeName : $"{N(Math.Round(o.PerRun * s.Runs))} {Name(w, o.TypeId)}";
            string key = StepKey(s);
            steps.Add(new ActivityStep(key, "make", $"{(kind == RecipeKind.Refine ? "Refine" : "Make")} {what}", StepStatus.Next, null, s.Runs, "runs"));
            steps.Add(new ActivityStep("collect:" + key, "collect", "Collect", StepStatus.Next));
        }
        return steps;
    }

    /// <summary>Nothing is startable and a request for the user would be raised: for a manual job that is a failure with the reason, and the next job starts.</summary>
    private bool ManualStuck(bool busy, string? requestText)
    {
        if (_manualGet is not { } job || Queue is not { } q) return false;
        var st = _safety.Status;
        if (AnyRunning() || st.Level != SafetyLevel.Clear || st.Cooling) { _stuckSince = null; return true; }   // a task is on its way, or safety holds the ship: nothing is stuck and nothing is asked
        if (busy || requestText is null) { _stuckSince = null; return false; }
        var now = _time.GetUtcNow();
        _stuckSince ??= now;
        if (now - _stuckSince < StuckFor) return true;           // stuck for a while, not for one pass by chance
        _stuckSince = null;
        FailManual(q, job, Fail1(requestText.Replace('\n', ' ')));
        return true;
    }

    // ------------------------------------------------------------------ the board

    private void PublishBoard(WorldSnapshot w)
    {
        if (Board is not { } b) return;
        var now = _time.GetUtcNow();
        var along = w.Facilities.Where(f => f.Job is { State: FacilityJobState.Running or FacilityJobState.Paused or FacilityJobState.Completing })
            .Select(f =>
            {
                var j = f.Job!;
                string name = w.Recipes.FirstOrDefault(r => r.RecipeId == j.RecipeId)?.Name ?? "a job";
                return new AlongsideItem((w.Recipes.FirstOrDefault(r => r.RecipeId == j.RecipeId)?.Kind == RecipeKind.Print ? "Making " : "Refining ") + name, j.RunsDone, j.Runs, "runs",
                    j.State != FacilityJobState.Paused && j.SecondsLeft is double s ? now + TimeSpan.FromSeconds(s) : null);
            }).ToList();
        b.SetAlongside(along);
    }

    private void PublishAutoNext(TierResult tier, WorldSnapshot w)
    {
        if (Board is not { } b) return;
        try
        {
            var planned = Planner.Build(new PlannerInput(w, _config, tier.Goals, tier.Limits, _state.ActiveGoals, _state.YieldFactors) { KnownOres = ResourceLocator.KnownOres(_places.All, w.Ship.SolarSystemId) });
            var next = NextStepPicker.Pick(tier, planned.Plan, new List<SourceOption>());
            string title = _config.Tiers.FirstOrDefault(t => t.Id == tier.TierId)?.Title ?? tier.TierId;
            string head = $"Tier {tier.TierId}: ";
            string text = next.Text.StartsWith(head, StringComparison.Ordinal) ? next.Text[head.Length..] : next.Text;
            if (next.Kind == NextStepKind.AskUser && tier.Requests.Count == 0 && _config.Mining.Mode == PlaceMode.Rules && text.Contains("Please obtain it yourself", StringComparison.Ordinal))
                text = "find and mine " + string.Join(", ", planned.Plan.Acquisitions.Where(a => !a.SourceKnown).Select(a => Name(w, a.TypeId)).Distinct());     // the app's own work
            if (next.Kind is NextStepKind.Done or NextStepKind.Wait && text.Length == 0) { b.SetAutoNext([]); return; }
            b.SetAutoNext([new AutoNextItem(char.ToUpperInvariant(text[0]) + text[1..], title)]);
        }
        catch (Exception) { b.SetAutoNext([]); }
    }

    /// <summary>Auto mode starts its own flying job: show it as Now. A manual job or a Now that is already there stays.</summary>
    private void AutoBegin(string title, params ActivityStep[] steps)
    {
        if (Board is not { } b || _manualGet is not null || b.Now is { Manual: true, Finished: false }) return;
        b.Begin(title, false, null, steps, null, null);
    }

    /// <summary>A task ended: when nothing runs any more and no manual job is on, Now is empty.</summary>
    private void BoardIdleCheck()
    {
        if (Board is not { } b || _manualGet is not null) return;
        if (b.Now is { Manual: true, Finished: false } && Queue?.Running is not null) return;
        if (!AnyRunning()) b.End();
    }

    private readonly Dictionary<string, string> _stepUse = new(StringComparer.Ordinal);

    /// <summary>A production step: the line of the plan with this key, else the next free "make" line, else a new one.</summary>
    private void ReportStepStart(string key, string text)
    {
        if (Board is not { } b) return;
        bool planned = b.Now?.Steps.Any(s => s.Id == key) == true;
        lock (_stepUse) _stepUse[key] = planned ? key : "make";
        b.Start(planned ? key : "make", planned ? "" : text);
    }

    private void ReportStepEnd(string key, JobOutcome outcome, string message)
    {
        if (Board is not { } b) return;
        string use;
        lock (_stepUse) { use = _stepUse.GetValueOrDefault(key, key); _stepUse.Remove(key); }
        bool ok = outcome is JobOutcome.Done or JobOutcome.Partial;
        b.End(use, ok ? StepStatus.Done : outcome == JobOutcome.Interrupted ? StepStatus.Next : StepStatus.Failed, message);
        if (!ok) return;
        string collect = b.Now?.Steps.Any(s => s.Id == "collect:" + key) == true ? "collect:" + key : "collect";
        b.Start(collect, "Collect");
        b.End(collect, StepStatus.Done, null);
    }
}
