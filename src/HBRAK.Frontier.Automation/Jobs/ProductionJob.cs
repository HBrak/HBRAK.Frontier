using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Trees;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Carries out one Ready PlanStep in one facility (spec 14). The sequence of actions is read from behaviours/production.yaml.</summary>
public sealed class ProductionJob : IProductionJob
{
    /// <summary>Same tree as behaviours/production.yaml; used when that file cannot be found.</summary>
    public const string DefaultYaml = """
        version: 1
        id: production
        root:
          id: main
          type: sequence
          children:
            - { id: preview, type: action, name: preview }
            - { id: check-preview, type: action, name: check_preview }
            - { id: start-job, type: action, name: start_job }
            - { id: verify-started, type: action, name: verify_started }
            - { id: wait-ready, type: action, name: wait_ready }
            - { id: collect, type: action, name: collect }
            - { id: verify-collected, type: action, name: verify_collected }
        """;

    private static readonly TimeSpan TickEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private const string RunKey = "production.run";

    private readonly IGhostClient _client;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly IShipServices? _ship;
    private readonly TreeDefinition _tree;
    private readonly object _gate = new();
    private readonly List<Run> _active = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource> _ready = new();
    /// <summary>Finished jobs whose product did not fit (job id -> m3 it needs). Asked again only when that much is free: the game client often hangs 10 to 35 s after such a collect (live 2026-12-19).</summary>
    private readonly ConcurrentDictionary<long, double> _doesNotFit = new();

    public ProductionJob(IGhostClient client, AutomationConfig config, TimeProvider? time = null, IShipServices? ship = null, string? behaviourPath = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _time = time ?? TimeProvider.System;
        _ship = ship;
        var blocks = new TreeBlocks();
        Register(blocks);
        var source = behaviourPath != null && File.Exists(behaviourPath) ? behaviourPath : "production.yaml (built in)";
        var yaml = behaviourPath != null && File.Exists(behaviourPath) ? File.ReadAllText(behaviourPath) : DefaultYaml;
        var load = TreeLoader.Load(yaml, source, blocks);
        _tree = load.Tree ?? throw new InvalidOperationException("production tree: " + string.Join("; ", load.Errors));
    }

    public string Name => "production job";
    public IntentKind Kind => IntentKind.Production;

    /// <summary>The host calls this for every <c>industry_job_ready</c> event. Missing it only costs polling time.</summary>
    public void NotifyJobReady(long moduleId)
    {
        if (_ready.TryGetValue(moduleId, out var tcs)) tcs.TrySetResult();
    }

    public Task InterruptAsync(string reason)
    {
        lock (_gate)
            foreach (var r in _active)
            {
                r.Interrupted = true;
                try { r.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ public entry points

    public async Task<JobReport> RunAsync(PlanStep step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = new Run(step, cts);
        var ctx = new TreeContext { Time = _time };
        ctx.Blackboard[RunKey] = run;
        var runner = new TreeRunner(_tree, ctx);
        lock (_gate) _active.Add(run);
        try
        {
            NodeStatus s;
            while ((s = runner.Tick()) == NodeStatus.Running)
                await Task.Delay(TickEvery, _time, cts.Token).ConfigureAwait(false);
            if (s == NodeStatus.Success && run.Report is null) return run.Final ?? JobReport.Of(JobOutcome.Unknown, "no_result", "the job tree ended without a result");
            return run.Report ?? JobReport.Of(JobOutcome.Unknown, "no_result", run.Note ?? "the job tree failed without a reason");
        }
        catch (OperationCanceledException)
        {
            await runner.HaltAsync().ConfigureAwait(false);
            if (run.Interrupted && !ct.IsCancellationRequested) return JobReport.Of(JobOutcome.Interrupted, "interrupted", "the job was interrupted; the game job goes on and is found again at the next start");
            throw;
        }
        finally
        {
            lock (_gate) _active.Remove(run);
        }
    }

    public async Task<JobReport> CollectAsync(long facilityId, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = new Run(null, cts) { Facility = facilityId };
        lock (_gate) _active.Add(run);
        try
        {
            if (await CollectStep(run, cts.Token).ConfigureAwait(false) && await VerifyCollectedStep(run, cts.Token).ConfigureAwait(false)) return run.Final!;
            return run.Report ?? JobReport.Of(JobOutcome.Unknown, "no_result", "collecting gave no result");
        }
        catch (OperationCanceledException) when (run.Interrupted && !ct.IsCancellationRequested)
        {
            return JobReport.Of(JobOutcome.Interrupted, "interrupted", "collecting was interrupted; the job stays in the facility");
        }
        finally
        {
            lock (_gate) _active.Remove(run);
        }
    }

    // ------------------------------------------------------------------ blocks

    private void Register(TreeBlocks b)
    {
        Reg(b, "preview", "Choose the stacks from list_recipes and ask the game what the job would do.", PreviewStep);
        Reg(b, "check_preview", "Check the draws against the plan, the reserve and the yields.", CheckPreviewStep);
        Reg(b, "start_job", "Start the job with exactly the previewed arguments.", StartStep);
        Reg(b, "verify_started", "Confirm the job in list_industry.", VerifyStartedStep);
        Reg(b, "wait_ready", "Wait for industry_job_ready or poll list_industry.", WaitStep);
        Reg(b, "collect", "Collect the output.", CollectStep);
        Reg(b, "verify_collected", "Check that the cargo grew.", VerifyCollectedStep);
    }

    private static void Reg(TreeBlocks b, string name, string description, Func<Run, CancellationToken, Task<bool>> body) =>
        b.Action(name, description, async (ctx, _, ct) =>
        {
            var run = (Run)ctx.Blackboard[RunKey]!;
            bool ok = await body(run, ct).ConfigureAwait(false);
            return new ActionResult(ok, run.Report?.Code);
        });

    // ------------------------------------------------------------------ 1-3 preview and check

    private async Task<bool> PreviewStep(Run r, CancellationToken ct)
    {
        var step = r.Step!;
        if (step.FacilityId is not { } facility) return r.Fail(JobOutcome.Refused, "no_facility", $"the step '{step.RecipeName}' has no facility");
        if (step.StartableRuns < 1) return r.Fail(JobOutcome.Refused, "no_runs", $"the step '{step.RecipeName}' has no startable run");
        if (step.RecipeName.StartsWith("Assembler - ", StringComparison.OrdinalIgnoreCase))
            return r.Fail(JobOutcome.Refused, "section_recipe", $"'{step.RecipeName}' makes a ship section: its output cannot be collected (unit 20 builds it)");
        r.Facility = facility;

        var lr = await _client.ReadAsync("list_recipes", JobJson.Args(("module_id", JobJson.Id(facility)), ("recipe_id", step.RecipeId)), ct).ConfigureAwait(false);
        if (lr.Outcome != GhostOutcome.Ok || lr.Result is not { } lres) return ReadFailed(r, "list_recipes", lr);
        JsonElement? recipe = null;
        foreach (var x in JobJson.Arr(lres, "recipes"))
            if (JobJson.Int(x, "recipe_id") == step.RecipeId) { recipe = x; break; }
        if (recipe is null) return r.Fail(JobOutcome.Refused, "unknown_recipe", $"facility {facility} does not list recipe {step.RecipeId}");
        if ((JobJson.Str(recipe, "name") ?? "").StartsWith("Assembler - ", StringComparison.OrdinalIgnoreCase))
            return r.Fail(JobOutcome.Refused, "section_recipe", $"'{JobJson.Str(recipe, "name")}' makes a ship section: its output cannot be collected (unit 20 builds it)");
        r.MaxRuns = JobJson.Num(recipe, "max_runs");

        var cargo = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        if (cargo is null) return r.Fail(JobOutcome.Blocked, "read_failed", "list_cargo could not be read");
        r.Cargo = cargo;

        // 1. stacks
        var scale = step.Runs > 0 ? Math.Min(1.0, step.StartableRuns / step.Runs) : 1.0;
        var itemIds = new List<long>();
        foreach (var input in JobJson.Arr(recipe, "inputs_per_run"))
        {
            var index = JobJson.Int(input, "index") ?? -1;
            var choice = step.Inputs.FirstOrDefault(c => c.InputIndex == index);
            var stacks = JobJson.Arr(input, "stacks");
            foreach (var s in stacks)
                if (JobJson.Id(s, "item_id") is { } sid && JobJson.Int(s, "type_id") is { } stype) r.ItemType[sid] = stype;
            if (choice is null) continue;
            var inputName = JobJson.Str(input, "name") ?? $"input {index}";
            var need = choice.Quantity * scale;
            if (JobJson.Num(input, "per_run_m3") is > 0) r.ByVolume.Add(choice.TypeId);
            var fitting = stacks.Where(s => JobJson.Int(s, "type_id") == choice.TypeId && JobJson.Id(s, "item_id") is not null)
                .OrderByDescending(s => JobJson.Num(s, "quantity") ?? 0).ToList();
            if (fitting.Count == 0)
                return QualityOrStock(r, cargo, step, inputName, choice.TypeId);
            // the game gives every stack to the first input it fits, so a material an earlier input uses never reaches this one (live 2026-12-19: Girder, twice Nickel-iron):
            // the game then takes another material that fits; the reserves are still checked
            if (fitting.Any(s => itemIds.Contains(JobJson.Id(s, "item_id")!.Value))) { r.FreeInputs.Add(index); continue; }
            double have = 0;
            foreach (var s in fitting)
            {
                if (have >= need - 1e-9) break;
                itemIds.Add(JobJson.Id(s, "item_id")!.Value);
                have += JobJson.Num(s, "quantity") ?? 0;
            }
            if (have < need - 1e-6)
                return r.Fail(JobOutcome.Refused, "stock_changed", $"recipe {step.RecipeName}, input {inputName}: the fitting stacks hold {Fmt(have)} but the plan needs {Fmt(need)} of type {choice.TypeId}");
        }

        // 2. preview
        var runs = step.StartableRuns;
        var args = JobJson.Args(("module_id", JobJson.Id(facility)), ("recipe_id", step.RecipeId), ("runs", runs));
        if (itemIds.Count > 0) args["item_ids"] = new JsonArray(itemIds.Distinct().Select(i => JobJson.Id(i)).ToArray());
        var reply = await _client.ReadAsync("preview_recipe", args, ct).ConfigureAwait(false);
        if (reply.Outcome == GhostOutcome.GameRefused && JobJson.Code(reply) == "too_many_runs")
        {
            var max = JobJson.Num(JobJson.Detail(reply), "max_runs") ?? r.MaxRuns;
            if (max is { } m && m >= 1 && m < runs)
            {
                runs = (int)Math.Floor(m);
                args["runs"] = runs;
                reply = await _client.ReadAsync("preview_recipe", args, ct).ConfigureAwait(false);
            }
        }
        if (reply.Outcome != GhostOutcome.Ok || reply.Result is not { } pres)
        {
            if (reply.Outcome == GhostOutcome.GameRefused && JobJson.Code(reply) == "missing_input")
            {
                var missing = JobJson.Arr(JobJson.Detail(reply), "missing");
                var first = missing.Count > 0 ? missing[0] : (JsonElement?)null;
                var idx = JobJson.Int(first, "index");
                var choice = step.Inputs.FirstOrDefault(c => c.InputIndex == idx);
                var named = JobJson.Str(first, "name") ?? "an input";
                if (choice is not null && JobJson.Get(first, "type_id") is null) return QualityOrStock(r, cargo, step, named, choice.TypeId);
                return r.Fail(JobOutcome.Refused, "stock_changed", $"recipe {step.RecipeName}: {JobJson.Message(reply)}");
            }
            if (reply.Outcome == GhostOutcome.GameRefused && JobJson.Code(reply) == "offline")
                return r.Fail(JobOutcome.Blocked, "offline", $"facility {facility} is offline: {JobJson.Message(reply)}");
            return ReadFailed(r, "preview_recipe", reply);
        }
        r.PreviewArgs = args;
        r.Preview = pres.Clone();
        r.Planned = Math.Max(1, runs);
        r.Scale = step.Runs > 0 ? r.Planned / step.Runs : 1.0;
        return true;
    }

    private bool QualityOrStock(Run r, CargoRead cargo, PlanStep step, string inputName, int typeId)
    {
        if (cargo.Totals.GetValueOrDefault(typeId) > 0)
            return r.Fail(JobOutcome.Refused, "quality", $"recipe {step.RecipeName} ({step.RecipeId}), input {inputName}: the {cargo.Names.GetValueOrDefault(typeId, "type " + typeId)} (type {typeId}) in cargo does not fit by quality");
        return r.Fail(JobOutcome.Refused, "stock_changed", $"recipe {step.RecipeName}, input {inputName}: no stack of type {typeId} is aboard any more");
    }

    private bool ReadFailed(Run r, string command, GhostReply reply) =>
        r.Fail(reply.Outcome is GhostOutcome.GameRefused or GhostOutcome.BadRequest ? JobOutcome.Refused : JobOutcome.Blocked, JobJson.Code(reply), $"{command}: {JobJson.Message(reply)}");

    private Task<bool> CheckPreviewStep(Run r, CancellationToken ct)
    {
        var step = r.Step!;
        var p = r.Preview;
        var planned = new Dictionary<int, double>();
        var drawn = new Dictionary<int, double>();
        var checkedTypes = new HashSet<int>();
        foreach (var input in JobJson.Arr(p, "inputs"))
        {
            var index = JobJson.Int(input, "index") ?? -1;
            var choice = step.Inputs.FirstOrDefault(c => c.InputIndex == index);
            if (choice is null) continue;                                   // not a planned input: nothing to compare with
            if (r.FreeInputs.Contains(index))
            {
                foreach (var d in JobJson.Arr(input, "draws"))
                {
                    if (JobJson.Id(d, "item_id") is not { } any || !r.ItemType.TryGetValue(any, out var other))
                        return Task.FromResult(r.Fail(JobOutcome.Refused, "other_material", $"input {JobJson.Str(input, "name")} would draw an unknown stack"));
                    var amount = JobJson.Num(d, "takes") ?? 0;
                    planned[other] = planned.GetValueOrDefault(other) + amount;
                    drawn[other] = drawn.GetValueOrDefault(other) + amount;
                }
                continue;
            }
            planned[choice.TypeId] = planned.GetValueOrDefault(choice.TypeId) + choice.Quantity * r.Scale;
            checkedTypes.Add(choice.TypeId);
            foreach (var d in JobJson.Arr(input, "draws"))
            {
                var item = JobJson.Id(d, "item_id");
                var takes = JobJson.Num(d, "takes") ?? 0;
                if (item is null || !r.ItemType.TryGetValue(item.Value, out var type) || type != choice.TypeId)
                    return Task.FromResult(r.Fail(JobOutcome.Refused, "other_material", $"input {JobJson.Str(input, "name")} would draw {(item is { } i && r.ItemType.TryGetValue(i, out var t) ? "type " + t : "an unknown stack")} instead of the planned type {choice.TypeId}"));
                drawn[type] = drawn.GetValueOrDefault(type) + takes;
            }
        }
        foreach (var (type, take) in drawn)
        {
            // an input set by volume weighs what its stack weighs, and stacks of one type differ in density (live 2026-12-19: Girder, Olivine +12 %); the reserves below still hold
            if (take > planned[type] * (r.ByVolume.Contains(type) ? 1.25 : 1.01) + 1e-9)
                return Task.FromResult(r.Fail(JobOutcome.Refused, "overdraw", $"the job would take {Fmt(take)} of type {type}, the plan allows {Fmt(planned[type])}"));
            foreach (var reserve in _config.Reserves)
                if (Matches(reserve.Item, type, r.Cargo!.Names.GetValueOrDefault(type)) && r.Cargo.Totals.GetValueOrDefault(type) - take < reserve.Keep - 1e-9)
                    return Task.FromResult(r.Fail(JobOutcome.Refused, "reserve", $"the job would take type {type} below its reserve of {Fmt(reserve.Keep)}"));
        }

        var skipped = new HashSet<int>();
        foreach (var s in JobJson.Arr(p, "skipped_outputs"))
            if (JobJson.Int(s, "type_id") is { } st) skipped.Add(st);
        foreach (var o in JobJson.Arr(p, "outputs"))
        {
            if (JobJson.Int(o, "type_id") is not { } ot) continue;
            if (JobJson.Bool(o, "skipped") == true) skipped.Add(ot);
            r.Yields[ot] = skipped.Contains(ot) ? 0 : JobJson.Num(o, "yield") ?? 1.0;
        }
        foreach (var s in skipped) r.Yields[s] = 0;
        // a poor small by-product (Bloom: 4 % Schreibersite) is no reason to leave the metal (live 2026-12-19)
        var allOut = step.ExpectedOutputs.Sum(o => o.PerRun);
        foreach (var expected in step.ExpectedOutputs.Where(o => o.PerRun >= 0.15 * allOut))
        {
            var y = r.Yields.TryGetValue(expected.TypeId, out var yy) ? yy : 0;
            if (skipped.Contains(expected.TypeId) || y < _config.MinYieldRatio)
                return Task.FromResult(r.Fail(JobOutcome.Refused, "low_yield", $"output type {expected.TypeId} would give {Fmt(y * 100)} % of nominal (minimum {Fmt(_config.MinYieldRatio * 100)} %)", yields: true));
        }
        return Task.FromResult(true);
    }

    private static bool Matches(string item, int typeId, string? name) =>
        string.Equals(item, name, StringComparison.OrdinalIgnoreCase) || (int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id == typeId);

    // ------------------------------------------------------------------ 4 start

    private async Task<bool> StartStep(Run r, CancellationToken ct)
    {
        var step = r.Step!;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ready[r.Facility] = tcs;
        r.ReadyEvent = tcs;
        var intent = new CommandIntent(IntentKind.Production, $"production: {step.RecipeName} x{r.Planned}", step.GoalId);
        GhostReply reply = null!;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            reply = await _client.ActAsync("start_job", (JsonObject)r.PreviewArgs!.DeepClone(), intent, ct).ConfigureAwait(false);
            if (reply.Outcome == GhostOutcome.GameRefused && JobJson.Code(reply) == "not_started" && attempt == 0) continue;   // nothing was taken
            break;
        }
        switch (JobJson.Classify(reply))
        {
            case Reply.Ok:
                r.JobId = JobJson.Id(reply.Result, "job_id");
                r.Runs = JobJson.Num(reply.Result, "runs") ?? r.Planned;
                r.ExpectedSeconds = JobJson.Num(reply.Result, "seconds") ?? 0;
                return true;
            case Reply.Refused:
                if (JobJson.Code(reply) == "busy") return r.Fail(JobOutcome.Blocked, "busy", $"facility {r.Facility} already has a job");
                return r.Fail(JobOutcome.Refused, JobJson.Code(reply), $"start_job: {JobJson.Message(reply)}");
            case Reply.Denied:
                return r.Fail(JobJson.Code(reply) == "policy" ? JobOutcome.Refused : JobOutcome.Blocked, JobJson.Code(reply), $"start_job was not sent: {JobJson.Message(reply)}");
            case Reply.NotSent:
                return r.Fail(JobOutcome.Blocked, JobJson.Code(reply), $"start_job was not sent: {JobJson.Message(reply)}");
            default:
                return await UnknownStart(r, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The outcome of start_job is not known. Read, never repeat.</summary>
    private async Task<bool> UnknownStart(Run r, CancellationToken ct)
    {
        var step = r.Step!;
        for (var i = 0; i < 5; i++)
        {
            if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
            var (ok, job) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
            if (ok && job is not null && job.RecipeId == step.RecipeId)
            {
                r.JobId = job.JobId;
                r.Runs = job.Runs > 0 ? job.Runs : r.Planned;
                r.ExpectedSeconds = job.SecondsLeft;
                return true;
            }
        }
        var now = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        if (now is not null && r.Cargo is { } before)
        {
            var unchanged = r.PreviewArgs is not null && step.Inputs.All(c => Math.Abs(now.Totals.GetValueOrDefault(c.TypeId) - before.Totals.GetValueOrDefault(c.TypeId)) < 1e-6);
            if (unchanged) return r.Fail(JobOutcome.Refused, "not_started", "start_job had no answer and neither a job nor a change in cargo shows: nothing was started");
        }
        return r.Fail(JobOutcome.Unknown, "start_unknown", "start_job had no answer; the cargo changed or could not be read, so a job may be running: read the facility before doing anything else");
    }

    // ------------------------------------------------------------------ 5 verify

    private async Task<bool> VerifyStartedStep(Run r, CancellationToken ct)
    {
        var step = r.Step!;
        for (var i = 0; i <= 5; i++)
        {
            if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
            var (ok, job) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
            if (!ok || job is null || job.RecipeId != step.RecipeId) continue;
            if (job.Runs > 0) r.Runs = job.Runs;                          // fewer runs than asked is fine: use the actual number
            r.ExpectedSeconds = Math.Max(r.ExpectedSeconds, job.SecondsLeft);
            r.StartedAt = _time.GetTimestamp();
            return true;
        }
        return r.Fail(JobOutcome.Unknown, "not_seen", $"start_job answered but list_industry shows no job in facility {r.Facility} within 5 s");
    }

    // ------------------------------------------------------------------ 6 wait

    private async Task<bool> WaitStep(Run r, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(3 * r.ExpectedSeconds + 60);
        var from = r.StartedAt != 0 ? r.StartedAt : _time.GetTimestamp();
        var powerTried = false;
        while (true)
        {
            var (ok, job) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
            var left = 2.0;
            if (ok)
            {
                if (job is null) return r.Fail(JobOutcome.Unknown, "job_gone", $"facility {r.Facility} shows no job any more");
                if (string.Equals(job.State, "ready", StringComparison.OrdinalIgnoreCase)) return true;
                left = job.SecondsLeft;
                if (string.Equals(job.State, "paused", StringComparison.OrdinalIgnoreCase))
                {
                    if (powerTried || _ship is null) return r.Fail(JobOutcome.Blocked, "paused", $"the job in facility {r.Facility} is paused");
                    powerTried = true;
                    var p = await _ship.EnsurePowerAsync([r.Facility], ct).ConfigureAwait(false);
                    if (p.Outcome != JobOutcome.Done) return r.Fail(JobOutcome.Blocked, "paused", $"the job is paused and power could not be restored: {p.Message}");
                    continue;
                }
            }
            if (_time.GetElapsedTime(from) > limit) return r.Fail(JobOutcome.Unknown, "timeout", $"the job in facility {r.Facility} did not finish within {Fmt(limit.TotalSeconds)} s");
            var wait = TimeSpan.FromSeconds(Math.Min(30, Math.Max(3, left * 0.9)));
            var delay = Task.Delay(wait, _time, ct);
            var ev = r.ReadyEvent?.Task ?? Task.Delay(Timeout.Infinite, ct);
            await Task.WhenAny(ev, delay).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (ev.IsCompleted)                                    // the event is only a hint: read again, and wait for the next one
            {
                var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                r.ReadyEvent = next;
                _ready[r.Facility] = next;
            }
        }
    }

    // ------------------------------------------------------------------ 7 collect

    /// <summary>Where <see cref="_doesNotFit"/> is kept over a restart; null: only in memory.</summary>
    public string? DoesNotFitFile { get; init; }
    private bool _fitLoaded;

    private void LoadDoesNotFit()
    {
        if (_fitLoaded || DoesNotFitFile is not { } file) return;
        _fitLoaded = true;
        try { if (File.Exists(file)) foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<long, double>>(File.ReadAllText(file)) ?? []) _doesNotFit.TryAdd(k, v); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }       // then the game is asked once more
    }

    private void SaveDoesNotFit()
    {
        if (DoesNotFitFile is not { } file) return;
        try { File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<long, double>(_doesNotFit))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public double? NeedsRoom(long? jobId) { LoadDoesNotFit(); return jobId is { } id && _doesNotFit.TryGetValue(id, out var m3) ? m3 : null; }

    private async Task<bool> CollectStep(Run r, CancellationToken ct)
    {
        r.CargoBeforeCollect = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        var intent = new CommandIntent(IntentKind.Production, "collect finished job", r.Step?.GoalId);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            // runs_done is only the final count once the job is ready
            var (jobOk, job) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
            r.JobBefore = jobOk && job is not null && string.Equals(job.State, "ready", StringComparison.OrdinalIgnoreCase) ? job : null;
            var jobId = r.JobBefore?.JobId ?? 0;
            LoadDoesNotFit();
            if (jobId != 0 && _doesNotFit.TryGetValue(jobId, out var needs) && r.CargoBeforeCollect is { } hold && hold.Free < needs)
                return r.Fail(JobOutcome.Blocked, "cargo_full", $"the product needs {Fmt(needs)} m3 and only {Fmt(hold.Free)} m3 are free; the job stays in the facility until room is made");
            var reply = await _client.ActAsync("collect_output", JobJson.Args(("module_id", JobJson.Id(r.Facility))), intent, ct).ConfigureAwait(false);
            switch (JobJson.Classify(reply))
            {
                case Reply.Ok:
                    ReadCollected(r, reply.Result);
                    return true;
                case Reply.Refused:
                    var code = JobJson.Code(reply);
                    if (code == "not_finished")
                    {
                        var secs = JobJson.Num(JobJson.Detail(reply), "seconds_left") ?? 2;
                        await Task.Delay(TimeSpan.FromSeconds(secs + 0.5), _time, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (code == "nothing_made") { r.Items.Clear(); return true; }
                    if (JobJson.Mentions(reply, "DestinationFull") || JobJson.Mentions(reply, "destination_full"))
                    {
                        var said = System.Text.RegularExpressions.Regex.Match(JobJson.Message(reply) ?? "", @"required\s+([0-9]+(?:\.[0-9]+)?)");
                        if (jobId != 0 && said.Success) { _doesNotFit[jobId] = double.Parse(said.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture); SaveDoesNotFit(); }
                        var cargo = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
                        var free = cargo is null ? "unknown" : Fmt(cargo.Free) + " m3";
                        return r.Fail(JobOutcome.Blocked, "cargo_full", $"the hold is full ({JobJson.Message(reply)}; free now: {free}); the job stays in the facility until room is made");
                    }
                    return r.Fail(JobOutcome.Refused, code, $"collect_output: {JobJson.Message(reply)}");
                case Reply.Denied:
                case Reply.NotSent:
                    return r.Fail(JobOutcome.Blocked, JobJson.Code(reply), $"collect_output was not sent: {JobJson.Message(reply)}");
                default:
                    // a slow game often did it all the same (live 2026-12-19, nearly every batch): look at the facility and the cargo
                    var (ok, left) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
                    for (var i = 0; i < 5 && !(ok && left is null && await SeenInCargoAsync(r, ct).ConfigureAwait(false)); i++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), _time, ct).ConfigureAwait(false);
                        (ok, left) = await JobReads.JobAsync(_client, r.Facility, ct).ConfigureAwait(false);
                    }
                    if (r.Items.Count > 0) return true;
                    if (ok && left is not null && jobId != 0 && left.JobId == jobId && attempt < 2) continue;      // still waiting there: nothing was collected
                    return r.Fail(JobOutcome.Unknown, ok && left is null ? "collected_unverified" : "collect_unknown",
                        ok && left is null ? "collect_output had no answer and the facility holds no job any more: check the cargo" : "collect_output had no answer; the job may still wait in the facility");
            }
        }
        return r.Fail(JobOutcome.Unknown, "not_finished", "the game kept saying the job is not finished");
    }

    /// <summary>After a collect without an answer: what the job makes and the cargo now has more of.</summary>
    private async Task<bool> SeenInCargoAsync(Run r, CancellationToken ct)
    {
        if (r.Step is not { } step || r.CargoBeforeCollect is not { } before || await JobReads.CargoAsync(_client, ct).ConfigureAwait(false) is not { } now) return false;
        r.Items.Clear();
        foreach (var type in step.ExpectedOutputs.Select(o => o.TypeId).Distinct())
            if (now.Totals.GetValueOrDefault(type) - before.Totals.GetValueOrDefault(type) is > 1e-6 and var more) r.Items[type] = more;
        r.Early = r.JobBefore is { } j && j.Runs > 0 && j.RunsDone < j.Runs - 1e-9;
        return r.Items.Count > 0;
    }

    private static void ReadCollected(Run r, JsonElement? res)
    {
        r.Items.Clear();
        foreach (var i in JobJson.Arr(res, "items"))
            if (JobJson.Int(i, "type_id") is { } t) r.Items[t] = r.Items.GetValueOrDefault(t) + (JobJson.Num(i, "quantity") ?? 0);
        // "returned" holds the inputs of runs never made: they are not production.
        r.Early = JobJson.Bool(res, "ended_early") == true || JobJson.Arr(res, "returned").Count > 0
                  || (r.JobBefore is { } j && j.Runs > 0 && j.RunsDone < j.Runs - 1e-9);
    }

    // ------------------------------------------------------------------ 8 verify

    private async Task<bool> VerifyCollectedStep(Run r, CancellationToken ct)
    {
        var produced = r.Items.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        var yields = new Dictionary<int, double>(r.Yields);
        var outcome = r.Early ? JobOutcome.Partial : JobOutcome.Done;
        if (produced.Count > 0 && r.CargoBeforeCollect is { } before)
        {
            var grown = false;
            for (var i = 0; i <= 10 && !grown; i++)
            {
                if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
                var now = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
                grown = now is not null && produced.All(kv => now.Totals.GetValueOrDefault(kv.Key) - before.Totals.GetValueOrDefault(kv.Key) >= kv.Value * 0.99 - 1e-9);
            }
            if (!grown)
            {
                r.Report = new JobReport(JobOutcome.Unknown, "cargo_unverified", "the output was collected but the cargo did not grow by the returned amounts within 10 s", produced, yields);
                return false;
            }
        }
        var text = produced.Count == 0 ? "nothing was made" : string.Join(", ", produced.Select(kv => $"{Fmt(kv.Value)} of type {kv.Key}"));
        r.Final = new JobReport(outcome, outcome == JobOutcome.Done ? "done" : "ended_early",
            outcome == JobOutcome.Done ? $"collected {text}" : $"the job ended early; collected {text}", produced, yields);
        return true;
    }

    private static string Fmt(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ state of one run

    private sealed class Run(PlanStep? step, CancellationTokenSource cts)
    {
        public PlanStep? Step { get; } = step;
        public CancellationTokenSource Cts { get; } = cts;
        public bool Interrupted { get; set; }
        public long Facility { get; set; }
        public double? MaxRuns { get; set; }
        public CargoRead? Cargo { get; set; }
        public Dictionary<long, int> ItemType { get; } = new();
        public HashSet<int> FreeInputs { get; } = [];
        public HashSet<int> ByVolume { get; } = [];
        public JsonObject? PreviewArgs { get; set; }
        public JsonElement? Preview { get; set; }
        public int Planned { get; set; }
        public double Scale { get; set; } = 1;
        public Dictionary<int, double> Yields { get; } = new();
        public TaskCompletionSource? ReadyEvent { get; set; }
        public long? JobId { get; set; }
        public double Runs { get; set; }
        public double ExpectedSeconds { get; set; }
        public long StartedAt { get; set; }
        public IndustryJob? JobBefore { get; set; }
        public CargoRead? CargoBeforeCollect { get; set; }
        public Dictionary<int, double> Items { get; } = new();
        public bool Early { get; set; }
        public JobReport? Report { get; set; }
        public JobReport? Final { get; set; }
        public string? Note => Report?.Message;

        public bool Fail(JobOutcome outcome, string code, string message, bool yields = false)
        {
            Report = new JobReport(outcome, code, message, new Dictionary<int, double>(), yields ? new Dictionary<int, double>(Yields) : new Dictionary<int, double>());
            return false;
        }
    }
}
