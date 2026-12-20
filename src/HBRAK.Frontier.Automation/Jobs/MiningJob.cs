using System.Globalization;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Trees;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>
/// Mines a limited amount of one ore from one rock in the shade, picks the chunks up and cuts debris (spec 16).
/// The sequence is read from behaviours/mining.yaml. The beam is off after every exit; only a place approved by the user's config (or this session) is mined,
/// and only objects of group Asteroid (rocks) or Cuttable Container Debris are ever targeted.
/// </summary>
public sealed partial class MiningJob : IMiningJob
{
    /// <summary>Same tree as behaviours/mining.yaml; used when that file cannot be found.</summary>
    public const string DefaultYaml = """
        version: 1
        id: mining
        root:
          id: main
          type: always_after
          children:
            - id: work
              type: guarded_sequence
              children:
                - { id: at-place, type: condition, name: at_place }
                - { id: safe, type: condition, name: safe }
                - { id: shade, type: action, name: go_to_shade }
                - { id: laser, type: action, name: prepare_laser }
                - id: mine-loop
                  type: repeat_until
                  params: { condition: enough }
                  children:
                    - id: beam-and-pick
                      type: sequence
                      children:
                        - { id: beam, type: action, name: beam }
                        - { id: pick-up, type: action, name: pick_up }
            - { id: beam-off, type: action, name: beam_off }
        """;

    private const string RunKey = "mining.run";
    private const double ChunkReachM = 2500;       // reach of take
    private const double MaxSurfaceGapM = 2000;    // the ship stays within this of the rock
    private const double ShadeBelowK = 468;    // up to here the hull settles under 482 K in full sunlight, 18 K below the damage (measured 2026-12-19)
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(10);
    public const long NpcOwnerId = 500021;
    private const double RockGapM = 350;            // surface distance; chunks then float within reach of take
    private const double PlaceReachM = 50_000;      // nearer than this the rocks are in sight
    private const double DefaultChunkUnits = 12;
    private const double BeamSecondsMax = 20;
    private const double HotBeamSecondsMax = 10;
    private const int MaxBeams = 40;
    private static readonly TimeSpan TickEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TwoSeconds = TimeSpan.FromSeconds(2);

    private readonly IGhostClient _client;
    private readonly ISnapshotBuilder _snapshots;
    private readonly IPilot _pilot;
    private readonly IPlacesStore? _places;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly IShipServices? _ship;
    private readonly IRunLog? _log;
    private readonly Func<string, bool>? _sessionApproved;
    private readonly ITribeRoster? _tribe;
    private readonly INpcTypes? _npcTypes;
    private readonly IStepReporter? _steps;   // spec 25
    private readonly TreeDefinition _tree;
    private readonly object _gate = new();
    private readonly List<Run> _active = new();

    /// <param name="sessionApproved">True for a place id the user said yes to this session (10, rule 4b). The config is the other way to approve a place.</param>
    public MiningJob(IGhostClient client, ISnapshotBuilder snapshots, IPilot pilot, AutomationConfig config, IPlacesStore? places = null, TimeProvider? time = null,
        IShipServices? ship = null, IRunLog? log = null, Func<string, bool>? sessionApproved = null, string? behaviourPath = null, ITribeRoster? tribe = null, INpcTypes? npcTypes = null, IStepReporter? steps = null)
    {
        _steps = steps;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _pilot = pilot ?? throw new ArgumentNullException(nameof(pilot));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _places = places;
        _time = time ?? TimeProvider.System;
        _ship = ship;
        _log = log;
        _sessionApproved = sessionApproved;
        _tribe = tribe;
        _npcTypes = npcTypes;
        var blocks = new TreeBlocks();
        Register(blocks);
        var file = behaviourPath != null && File.Exists(behaviourPath);
        var load = TreeLoader.Load(file ? File.ReadAllText(behaviourPath!) : DefaultYaml, file ? behaviourPath! : "mining.yaml (built in)", blocks);
        _tree = load.Tree ?? throw new InvalidOperationException("mining tree: " + string.Join("; ", load.Errors));
    }

    public string Name => "mining job";
    public IntentKind Kind => IntentKind.Mining;

    /// <summary>Safety stops the job: the beam is switched off at once (Safety priority) and the run ends. The job never flies away; the escape belongs to 13.</summary>
    public async Task InterruptAsync(string reason)
    {
        Run[] runs;
        lock (_gate) runs = _active.ToArray();
        foreach (var r in runs)
        {
            r.Interrupted = true;
            try { r.Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        var stops = runs.Select(r => StopBeamAsync(r, "interrupted: " + reason)).ToArray();
        if (stops.Length == 0) return;
        await Task.WhenAny(Task.WhenAll(stops), Task.Delay(TimeSpan.FromSeconds(13), _time)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ run

    public async Task<MiningReport> RunAsync(MiningOrder order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = new Run(order, cts, new CommandIntent(IntentKind.Mining, $"mining at {order.PlaceId}", order.GoalId),
            new CommandIntent(IntentKind.Travel, $"to the shade of a rock at {order.PlaceId}", order.GoalId));
        run.Sample = order.OreTypeId is null;
        run.Ore = order.OreTypeId;
        lock (_gate) _active.Add(run);
        TreeRunner? runner = null;
        var normal = false;
        try
        {
            if (!(order.Units > 0) && !run.Sample) return Finish(run, JobOutcome.Refused, "no_amount", "the order asks for no units");
            var w = await WorldAsync(cts.Token).ConfigureAwait(false);
            if (w is null) return Finish(run, JobOutcome.Blocked, "no_snapshot", "the world could not be read");
            if (!Resolve(run, w) || PlaceProblem(run, w) is { } problem && !Fail(run, JobOutcome.Refused, problem.Code, problem.Message))
                return Finish(run);
            run.AtPlace = true;

            var ctx = new TreeContext { Time = _time };
            ctx.Blackboard[RunKey] = run;
            runner = new TreeRunner(_tree, ctx);
            NodeStatus s;
            while ((s = runner.Tick()) == NodeStatus.Running)
            {
                ReportMined(run);
                await Task.Delay(TickEvery, _time, cts.Token).ConfigureAwait(false);
            }
            ReportMined(run);
            if (run.Result is null && s == NodeStatus.Failure && !run.Enough) Fail(run, JobOutcome.Unknown, "tree_failed", "the mining tree failed without a reason");
            normal = true;
            return Finish(run);
        }
        catch (OperationCanceledException)
        {
            if (runner is not null) await runner.HaltAsync().ConfigureAwait(false);
            if (run.Interrupted && !ct.IsCancellationRequested)
            {
                run.Result = null;
                return Finish(run, JobOutcome.Interrupted, "interrupted", "the job was interrupted; the beam is off");
            }
            throw;
        }
        finally
        {
            await StopBeamAsync(run, "run ended", force: !normal).ConfigureAwait(false);   // whatever happened above, the beam is off; an abnormal exit ends with a stop_mining
            ReportEnd(run);
            Record(run);
            lock (_gate) _active.Remove(run);
        }
    }

    private MiningReport Finish(Run r, JobOutcome? outcome = null, string? code = null, string? message = null)
    {
        if (outcome is { } o && r.Result is null) r.Result = (o, code ?? o.ToString(), message ?? "");
        var (oc, cd, msg) = r.Result ?? (r.Enough
            ? (JobOutcome.Done, "mined", r.Sample ? $"sampled {Fmt(r.Mined)} units" : $"mined {Fmt(r.Mined)} of {Fmt(r.Target)} units")
            : r.Mined > 0 ? (JobOutcome.Partial, "partial", $"mined {Fmt(r.Mined)} of {Fmt(r.Target)} units")
            : (JobOutcome.Blocked, "nothing_mined", "no ore arrived"));
        if (oc is JobOutcome.Blocked or JobOutcome.Partial) oc = r.Mined > 0 ? JobOutcome.Partial : JobOutcome.Blocked;
        return new MiningReport(oc, cd, msg, r.Ore, r.Mined, r.Chunks, r.Other, r.BeamSeconds);
    }

    private void Record(Run r)
    {
        if (_places is null || r.Order.PlaceId.Length == 0) return;
        try
        {
            if (r.Mined > 0 || r.BeamSeconds > 0) _places.RecordMined(r.Order.PlaceId, r.OreName ?? r.Ore?.ToString(CultureInfo.InvariantCulture) ?? "unknown", r.Mined, r.BeamSeconds);
            if (r.Ore is { } ore && r.RockType is { } rt && r.Mined > 0) _places.RecordRock(rt, ore, r.Learned > 0 ? r.Learned : r.Mined / Math.Max(1, r.Chunks));
        }
        catch (Exception e) { _log?.Write("alert", new JsonObject { ["unit"] = "mining", ["message"] = "the places store failed: " + e.Message }); }
    }

    // ------------------------------------------------------------------ blocks

    private static Run RunOf(TreeContext c) => (Run)c.Blackboard[RunKey]!;

    private void Register(TreeBlocks b)
    {
        b.Condition("at_place", "The place is approved and the ship was at it when the run began.", (c, _) => { var r = RunOf(c); return r.AtPlace && !r.Interrupted; });
        b.Condition("safe", "Safety has not interrupted the job.", (c, _) => !RunOf(c).Interrupted);
        b.Condition("enough", "The ordered amount is mined, or the run ended.", (c, _) => RunOf(c).Enough);
        Act(b, "go_to_shade", "Choose the rock and stand in its shade within 2 km of the surface.", GoToShadeStep);
        Act(b, "prepare_laser", "Laser online, capacitor charged, lens loaded.", PrepareLaserStep);
        Act(b, "beam", "One beam: start, count the chunks, stop. The beam is off when the step ends.", BeamStep);
        Act(b, "pick_up", "Take the new chunks, then count what arrived.", PickUpStep);
        Act(b, "beam_off", "Clean-up: stop_mining until the beam is off (does nothing when it already is).", async (r, _) => await StopBeamAsync(r, "clean-up").ConfigureAwait(false) || Fail(r, JobOutcome.Unknown, "beam_not_off", "the beam could not be confirmed off"));
    }

    private static void Act(TreeBlocks b, string name, string description, Func<Run, CancellationToken, Task<bool>> body) =>
        b.Action(name, description, async (ctx, _, ct) =>
        {
            var run = RunOf(ctx);
            try
            {
                var ok = await body(run, ct).ConfigureAwait(false);
                return new ActionResult(ok, run.Result?.Code);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Fail(run, JobOutcome.Unknown, "exception", e.GetType().Name + ": " + e.Message);
                return new ActionResult(false, e.Message);
            }
        });

    // ------------------------------------------------------------------ place, rock, shade

    /// <summary>Spec 23: mode rules. The gate is the look (B), the avoid list and the NPC owner, not an approval. Mode approved works as before.</summary>
    private bool RulesMode => _config.Mining.Mode == PlaceMode.Rules;

    /// <summary>
    /// Spec 23 B2 and B4: read list_ships and the hull temperature. Not safe: two NPC ships within the clearance (a single one that never attacked only within 5 km),
    /// anyone targeting or attacking the ship, any ship with a pilot within 50 km, or no shade above 450 K. NPCs are recorded as threats, pilots as Busy for 1 h;
    /// the result is Blocked/unsafe. During the beam (<paramref name="record"/>) the caller stops the beam; the chunks stay.
    /// </summary>
    private async Task<bool> LookAsync(Run r, string when, CancellationToken ct, bool record = true)
    {
        if (_tribe is not null) await _tribe.RefreshAsync(ct).ConfigureAwait(false);
        var reply = await _client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || ShipReader.Read(reply.Result, _tribe, _npcTypes) is not { } seen)
            return Fail(r, JobOutcome.Blocked, "unsafe", $"list_ships could not be read {when}: the place cannot be shown to be safe");
        var clearance = _config.Safety.ThreatClearanceM;
        // friends, empty ships and peaceful NPC types are ignored; a dangerous type counts at the clearance, one of unknown type alone at 5 km, two or more at the clearance
        // (a group of unknown type was approached with care by the pilot; from inside, only 5 km and nearer is too close, and the calm time counts)
        var npcs = seen.Where(x => x.Kind == ShipKind.Npc && x.Standing != NpcStanding.Peaceful && (!x.Tolerated || x.Hostile) && (x.DistanceM <= clearance || x.Hostile)).ToList();
        var attacked = seen.Any(x => x.Hostile);
        var npcUnsafe = attacked || npcs.Any(x => x.Standing == NpcStanding.Dangerous) || npcs.Any(x => x.DistanceM <= ThreatBlocking.SingleShipRadiusM);
        var pilots = seen.Count(x => x.PlayerThreat && x.DistanceM <= clearance);
        var t = await _client.ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
        var hot = t.Outcome == GhostOutcome.Ok && JobJson.Num(t.Result, "external") is { } ext && ext >= ShadeBelowK;
        if (!npcUnsafe && pilots == 0 && !hot) return true;

        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (npcs.Count > 0 && w?.Ship.Position is { } here)
            _places?.RecordThreatSpot(new ThreatSpot(w.Ship.SolarSystemId, here, npcs.Count, true, attacked || npcs.Any(x => x.Standing == NpcStanding.Dangerous), _time.GetUtcNow()));
        if (pilots > 0 && r.Order.PlaceId.Length > 0) _places?.MarkBusy(r.Order.PlaceId);
        var why = npcUnsafe ? $"{npcs.Count} NPC ship(s) near" : pilots > 0 ? "a player who was aggressive before is near" : $"no shade and the place is {ShadeBelowK:0} K or hotter";
        return Fail(r, JobOutcome.Blocked, "unsafe", $"unsafe {when}: {why}");
    }

    private async Task<WorldSnapshot?> WorldAsync(CancellationToken ct) => (await _snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot;

    /// <summary>Finds the configured place and the ore name. False (and a result) when the place cannot be mined at all.</summary>
    private bool Resolve(Run r, WorldSnapshot w)
    {
        r.Cfg = _config.Mining.Places.FirstOrDefault(p => p.Id == r.Order.PlaceId);
        r.SessionOk = _sessionApproved?.Invoke(r.Order.PlaceId) == true;
        if (r.Cfg is null && !r.SessionOk && !RulesMode) return Fail(r, JobOutcome.Refused, "not_at_place", $"place '{r.Order.PlaceId}' is not approved: only the user's config or a yes this session approves a place");
        if (r.Ore is { } ore)
        {
            r.OreName = w.TypeNames.GetValueOrDefault(ore);
            if (r.OreName is { } on && r.Cfg is { Ores.Count: > 0 } c && !c.Ores.Any(o => string.Equals(o, on, StringComparison.OrdinalIgnoreCase)))
                return Fail(r, JobOutcome.Refused, "ore_not_listed", $"{on} is not listed for place '{r.Order.PlaceId}'");
        }
        return true;
    }

    private (string Code, string Message)? PlaceProblem(Run r, WorldSnapshot w)
    {
        var cfg = r.Cfg;
        PlaceRecord? rec = null;
        if (cfg is not null)
        {
            rec = _places?.All.FirstOrDefault(p => p.Id == cfg.Id);
            if (!RulesMode && !ResourceLocator.LocationMatches(cfg, rec)) return ("not_at_place", $"the stored place '{cfg.Id}' does not lie where the config puts it");
        }
        else if (!RulesMode && !r.SessionOk && _sessionApproved?.Invoke(r.Order.PlaceId) != true) return ("not_at_place", $"place '{r.Order.PlaceId}' is not approved");
        if (!w.Ship.InSpace || w.Ship.Berthed || w.Vitals.Docked) return ("not_at_place", "the ship is not in space");
        if (cfg is not null && !RulesMode && w.Ship.SolarSystemId != cfg.SolarSystemId) return ("not_at_place", $"the ship is in system {w.Ship.SolarSystemId}, the place is in system {cfg.SolarSystemId}");
        var centre = cfg?.Position ?? rec?.Position;
        if (RulesMode && ResourceLocator.IsAvoided(_config.Mining.Avoid, w.Ship.SolarSystemId, null, w.Ship.Position)) return ("avoided", "the ship is inside a mining.avoid area");
        if (cfg is not null && centre is { } c && !RulesMode)
        {
            if (w.Ship.Position is not { } here) return ("not_at_place", "the ship position is unknown");
            var d = ResourceLocator.Distance(here, c);
            if (d > cfg.RadiusM) return ("not_at_place", $"the ship is {d:0} m from place '{cfg.Id}' (radius {cfg.RadiusM:0} m)");
        }
        return null;
    }

    private async Task<bool> GoToShadeStep(Run r, CancellationToken ct)
    {
        _steps?.Start("fly", "Fly to the " + (r.OreName ?? "ore") + " rock");
        bool ok = await GoToShadeCoreAsync(r, ct).ConfigureAwait(false);
        _steps?.End("fly", ok ? StepStatus.Done : r.Interrupted ? StepStatus.Next : StepStatus.Failed, ok ? null : r.Result?.Message);
        return ok;
    }

    private async Task<bool> GoToShadeCoreAsync(Run r, CancellationToken ct)
    {
        if (!await GoToPlaceAsync(r, ct).ConfigureAwait(false)) return false;
        if (!await ChooseRockAsync(r, ct).ConfigureAwait(false)) return false;
        return await EnsureShadeAsync(r, ct).ConfigureAwait(false);
    }

    // spec 25: one line per kind of step, with a number that grows; never a line per beam
    private void ReportMined(Run r)
    {
        if (_steps is null || r.Sample) return;
        if (!r.MineShown) return;
        // the chunks of the beam that is on count as mined while they float; the number never goes down and never above the order
        r.ShownMined = Math.Min(r.Target, Math.Max(r.ShownMined, r.Mined + (r.BeamRan ? r.BeamChunks.Count * r.Upc : 0)));
        _steps.Progress("mine", Math.Round(r.ShownMined, 1), r.Target, "units");
    }

    private void ReportEnd(Run r)
    {
        if (_steps is null) return;
        if (r.MineShown) _steps.End("mine", r.Enough ? StepStatus.Done : r.Result is { Outcome: JobOutcome.Blocked or JobOutcome.Refused or JobOutcome.Unknown } ? StepStatus.Failed : StepStatus.Next, r.Result?.Message);
        if (r.PickShown) _steps.End("pick", r.Enough || r.Mined > 0 && r.Result is null ? StepStatus.Done : StepStatus.Next, null);
    }

    /// <summary>A remembered place may be far out of sight (list_nearby ends at 100 km): fly there first, with the pilot's look from 30 km.</summary>
    private async Task<bool> GoToPlaceAsync(Run r, CancellationToken ct)
    {
        if (!RulesMode || r.PlaceReached) return true;
        r.PlaceReached = true;
        if ((r.Cfg?.Position ?? _places?.All.FirstOrDefault(p => p.Id == r.Order.PlaceId)?.Position) is not { } at) return true;   // a spot made up from rocks in sight
        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (w?.Ship.Position is not { } here) return Fail(r, JobOutcome.Blocked, "read_failed", "the ship position is unknown");
        if (ResourceLocator.Distance(here, at) <= PlaceReachM) return true;
        var go = await _pilot.GoAsync(at, 5_000, r.TravelIntent, ct).ConfigureAwait(false);
        if (go.Arrived && Waste is not null && await WorldAsync(ct).ConfigureAwait(false) is { } there) await Waste.RunAsync(there, r.Order.GoalId, ct).ConfigureAwait(false);
        return go.Arrived || Fail(r, JobOutcome.Blocked, go.Code, go.Message);
    }

    /// <summary>Makes room before mining: by-products above the user's limits go overboard here.</summary>
    public WasteDump? Waste { get; init; }

    /// <summary>
    /// Brings the ship to the rock when it is out of beam range. The shade step alone does not do that: at a cool site it answers "no shade needed" from anywhere.
    /// </summary>
    private async Task<bool> ApproachRockAsync(Run r, long rock, CancellationToken ct)
    {
        var dir = await _client.ReadAsync("get_direction", JobJson.Args(("ball_id", JobJson.Id(rock))), ct).ConfigureAwait(false);
        var ship = await _client.ReadAsync("get_ship_state", null, ct).ConfigureAwait(false);
        if (dir.Outcome != GhostOutcome.Ok || ship.Outcome != GhostOutcome.Ok || Vec(dir.Result, "direction") is not { } d || Vec(ship.Result, "position") is not { } p
            || JobJson.Num(dir.Result, "centre_distance") is not { } centre || JobJson.Num(dir.Result, "distance") is not { } surface)
            return Fail(r, JobOutcome.Blocked, "read_failed", "the position of the rock could not be read");
        if (surface <= MaxSurfaceGapM) return true;
        var target = new Vec3(p.X + d.X * centre, p.Y + d.Y * centre, p.Z + d.Z * centre);
        var go = await _pilot.GoAsync(target, Math.Max(0, centre - surface) + RockGapM, r.TravelIntent, ct).ConfigureAwait(false);
        return go.Arrived || Fail(r, JobOutcome.Blocked, go.Code, go.Message);
    }

    /// <summary>The given rock first, else the nearest rock of group Asteroid whose type maps to the ore (a sample: the nearest rock of unknown type). Never anything else.</summary>
    private async Task<bool> ChooseRockAsync(Run r, CancellationToken ct)
    {
        var list = await NearbyAsync(r, JobJson.Args(("category_ids", Ints(25)), ("distance", 100000)), ct).ConfigureAwait(false);
        if (list is null) return Fail(r, JobOutcome.Blocked, "read_failed", "list_nearby could not be read");
        var rocks = list.Where(IsRock).Where(o => !RulesMode || o.Owner == NpcOwnerId).Where(o => !r.Tried.Contains(o.Ball)).OrderBy(o => o.Distance).ToList();
        Obj? pick = null;
        if (r.Order.RockId is { } given && !r.Tried.Contains(given) && !r.GivenUsed)
        {
            r.GivenUsed = true;
            pick = rocks.FirstOrDefault(o => o.Ball == given);
            if (pick is not null && r.Ore is { } want && _places?.OreOfRock(pick.Type) is { } other && other != want)
                return Fail(r, JobOutcome.Refused, "wrong_ore", $"rock {given} is of type {pick.TypeName}, which gives another ore");
        }
        if (pick is null)
        {
            pick = r.Sample
                ? rocks.FirstOrDefault(o => _places?.OreOfRock(o.Type) is null) ?? rocks.FirstOrDefault()
                : rocks.FirstOrDefault(o => _places?.OreOfRock(o.Type) == r.Ore);
        }
        if (pick is null)
        {
            if (_places?.All.FirstOrDefault(p => p.Id == r.Order.PlaceId) is { } rec && (rec.OresSeen.Count > 0 || rec.OresMined.Count > 0)) _places.RecordDepleted(r.Order.PlaceId);
            return Fail(r, JobOutcome.Blocked, "no_rock", r.Sample ? "no rock to sample is in sight" : "no rock that gives this ore is in sight");
        }
        r.Rock = pick.Ball;
        r.RockType = pick.Type;
        r.AimStep = 0;
        var oreForUnits = r.Ore ?? _places?.OreOfRock(pick.Type);
        r.Upc = r.Learned > 0 ? r.Learned : _places?.ChunkUnits(pick.Type) ?? KnownUnits(oreForUnits is { } o ? NameOf(r, o) : r.OreName);
        return true;
    }

    private static double KnownUnits(string? ore) => ore?.ToLowerInvariant() switch { "bitumen" => 7, "inkstone" => 7, _ => DefaultChunkUnits };

    private static string? NameOf(Run r, int type) => r.Names.GetValueOrDefault(type) ?? (type == r.Ore ? r.OreName : null);

    /// <summary>Stands in the shade of the rock, within 2 km of its surface. No shade: Blocked/no_shade.</summary>
    private async Task<bool> EnsureShadeAsync(Run r, CancellationToken ct)
    {
        var rock = r.Rock!.Value;
        if (!await ApproachRockAsync(r, rock, ct).ConfigureAwait(false)) return false;
        var go = await _pilot.GoToShadeAsync(rock, r.TravelIntent, ct).ConfigureAwait(false);
        if (!go.Arrived) return Fail(r, JobOutcome.Blocked, go.Code.Contains("shade", StringComparison.OrdinalIgnoreCase) ? "no_shade" : go.Code, go.Message);
        var t = await _client.ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
        if (t.Outcome != GhostOutcome.Ok || JobJson.Num(t.Result, "external") is not { } ext) return Fail(r, JobOutcome.Blocked, "read_failed", "get_temperature could not be read");
        if (ext >= ShadeBelowK) return Fail(r, JobOutcome.Blocked, "no_shade", $"the ship stands in the light ({ext:0} K outside)");
        var list = await NearbyAsync(r, JobJson.Args(("category_ids", Ints(25)), ("distance", 100000)), ct).ConfigureAwait(false);
        var obj = list?.FirstOrDefault(o => o.Ball == rock && IsRock(o));
        if (obj is null) return Fail(r, JobOutcome.Blocked, "no_rock", "the rock is not in sight after flying");
        if (obj.Distance > MaxSurfaceGapM) return Fail(r, JobOutcome.Blocked, "out_of_range", $"the ship stands {obj.Distance:0} m from the rock (limit {MaxSurfaceGapM:0} m)");
        var dir = await _client.ReadAsync("get_direction", JobJson.Args(("ball_id", JobJson.Id(rock))), ct).ConfigureAwait(false);
        r.RockRadius = dir.Outcome == GhostOutcome.Ok && JobJson.Num(dir.Result, "centre_distance") is { } cd ? Math.Max(0, cd - obj.Distance) : 0;
        return true;
    }

    // ------------------------------------------------------------------ laser

    private async Task<bool> PrepareLaserStep(Run r, CancellationToken ct)
    {
        var w = await WorldAsync(ct).ConfigureAwait(false);
        if (w is null) return Fail(r, JobOutcome.Blocked, "no_snapshot", "the world could not be read");
        return await PrepareLaserAsync(r, w, ct).ConfigureAwait(false);
    }

    /// <summary>Extractor online, capacitor at the minimum (wait up to 5 minutes), lens loaded with enough health (else load_charge; none: no_lens).</summary>
    private async Task<bool> PrepareLaserAsync(Run r, WorldSnapshot w, CancellationToken ct)
    {
        var lasers = w.Modules.Where(m => string.Equals(m.Group, "Extractor", StringComparison.OrdinalIgnoreCase)).ToList();
        if (lasers.Count == 0) return Fail(r, JobOutcome.Blocked, "no_laser", "no mining laser (group Extractor) is fitted");
        var laser = lasers.FirstOrDefault(m => m.Online);
        if (laser is null) return Fail(r, JobOutcome.Blocked, "laser_offline", $"{lasers[0].Name} is offline: {lasers[0].OfflineReason ?? "no reason given"}");
        r.ModuleId = laser.ModuleId;
        if (!await WaitCapacitorAsync(r, ct).ConfigureAwait(false)) return false;

        var min = _config.Mining.MinLensHealth;
        if (r.LensSpent || laser.Charge is null || laser.Charge.Health is { } h && h < min)
        {
            if (_ship is null) return Fail(r, JobOutcome.Blocked, "no_lens", "no lens is loaded and no way to load one");
            var need = new BuildNeed($"{r.Order.GoalId}-lens", "ship", NeedKind.LoadCharge, "any", null, 1, laser.ModuleId, null, "load a lens for the mining laser");
            var load = await _ship.LoadLensAsync(need, r.Intent, ct).ConfigureAwait(false);
            var w2 = await WorldAsync(ct).ConfigureAwait(false);
            var again = w2?.Modules.FirstOrDefault(m => m.ModuleId == laser.ModuleId);
            if (r.LensSpent && load.Outcome != JobOutcome.Done || again?.Charge is null || again.Charge.Health is { } h2 && h2 < min)
                return Fail(r, JobOutcome.Blocked, "no_lens", $"no usable lens ({load.Code}: {load.Message})");
            r.LensSpent = false;
        }
        r.Helpers.Clear();
        if (!r.Sample)
            foreach (var extra in lasers.Where(m => m.Online && m.ModuleId != laser.ModuleId))
            {
                if (extra.Charge is null || extra.Charge.Health is { } eh && eh < min)
                {
                    if (_ship is null) continue;
                    var need = new BuildNeed($"{r.Order.GoalId}-lens", "ship", NeedKind.LoadCharge, "any", null, 1, extra.ModuleId, null, "load a lens for another mining laser");
                    if ((await _ship.LoadLensAsync(need, r.Intent, ct).ConfigureAwait(false)).Outcome != JobOutcome.Done) continue;    // no lens for it: the first laser works alone
                }
                r.Helpers.Add(extra.ModuleId);
            }
        return true;
    }

    private async Task<bool> WaitCapacitorAsync(Run r, CancellationToken ct)
    {
        var start = _time.GetUtcNow();
        while (true)
        {
            var v = await _client.ReadAsync("get_vitals", null, ct).ConfigureAwait(false);
            var frac = CapacitorFraction(v);
            if (frac is null || frac >= _config.Safety.MinCapacitorFraction) return true;
            if (_time.GetUtcNow() - start >= TimeSpan.FromMinutes(5))
                return Fail(r, JobOutcome.Blocked, "low_capacitor", $"the capacitor stays at {frac:P0}, below the minimum {_config.Safety.MinCapacitorFraction:P0}");
            await Task.Delay(TimeSpan.FromSeconds(5), _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Null = not known (read failed or no capacitor reported).</summary>
    private static double? CapacitorFraction(GhostReply v) =>
        v.Outcome == GhostOutcome.Ok && JobJson.Num(v.Result, "capacitor") is { } c && JobJson.Num(v.Result, "capacitor_capacity") is { } cap && cap > 0 ? c / cap : null;

    // ------------------------------------------------------------------ reads

    private sealed record Obj(long Ball, int Type, string TypeName, string Group, int Category, double Distance, long Owner = 0);

    private static bool IsRock(Obj o) => o.Category == 25 && string.Equals(o.Group, "Asteroid", StringComparison.Ordinal);
    private static bool IsDebris(Obj o) => string.Equals(o.Group, "Cuttable Container Debris", StringComparison.Ordinal);
    private static bool IsChunk(Obj o) => o.Category == 25 && o.Group.EndsWith("Regoliths", StringComparison.Ordinal);
    private static bool IsPiece(Obj o) => o.Category == 17 && string.Equals(o.Group, "Salvage", StringComparison.Ordinal);

    private static JsonArray Ints(params int[] v) => new(v.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    private async Task<List<Obj>?> NearbyAsync(Run r, JsonObject args, CancellationToken ct)
    {
        var reply = await _client.ReadAsync("list_nearby", args, ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || reply.Result is not { } res) return null;
        var list = new List<Obj>();
        foreach (var o in JobJson.Arr(res, "objects"))
            if (JobJson.Id(o, "ball_id") is { } ball)
                list.Add(new Obj(ball, JobJson.Int(o, "type_id") ?? 0, JobJson.Str(o, "type_name") ?? "", JobJson.Str(o, "group_name") ?? "", JobJson.Int(o, "category_id") ?? 0,
                    JobJson.Num(o, "distance") ?? double.MaxValue, (long)(JobJson.Num(o, "owner_id") ?? 0)));
        return list;
    }

    private static string Fmt(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool Fail(Run r, JobOutcome outcome, string code, string message)
    {
        r.Result ??= (outcome, code, message);
        return false;
    }

    // ------------------------------------------------------------------ run state

    private sealed class Run(MiningOrder order, CancellationTokenSource cts, CommandIntent intent, CommandIntent travel)
    {
        public MiningOrder Order { get; } = order;
        public CancellationTokenSource Cts { get; } = cts;
        public CommandIntent Intent { get; } = intent;
        public bool LensSpent { get; set; }
        public bool PlaceReached { get; set; }
        public CommandIntent TravelIntent { get; } = travel;
        public volatile bool Interrupted;
        public volatile bool AtPlace;
        public bool SessionOk;
        public MiningPlace? Cfg;
        public bool Sample;
        public int? Ore;
        public string? OreName;
        public Dictionary<int, string> Names { get; } = new();
        public long? Rock;
        public int? RockType;
        public double RockRadius;
        public bool GivenUsed;
        public HashSet<long> Tried { get; } = new();
        public int AimStep;
        public long ModuleId;
        /// <summary>More online lasers with a lens: they help the first one on the same rock.</summary>
        public List<long> Helpers { get; } = [];
        public HashSet<long> HelpersOn { get; } = [];
        public double Upc = DefaultChunkUnits;
        public double Learned;
        // numbers
        public double Mined, Other, BeamSeconds;
        public bool MineShown, PickShown;
        public double ShownMined;
        public int Chunks, Beams;
        public Dictionary<int, double>? TotalsBase;
        // per beam
        public HashSet<long> Baseline { get; } = new();
        public HashSet<long> Handled { get; } = new();
        public Dictionary<long, int> BeamChunks { get; } = new();
        public HashSet<int> ChunkTypes { get; } = new();
        public bool BeamRan;
        public bool HotOutside;
        public long SeenSeq = -1;
        public Dictionary<string, int> Failures { get; } = new();
        public int OtherRefusals;
        // beam state
        public volatile bool BeamTouched;
        public volatile bool BeamMaybeOn;
        public SemaphoreSlim StopLock { get; } = new(1, 1);
        public volatile bool Finished;
        public (JobOutcome Outcome, string Code, string Message)? Result;
        public bool Promoted;
        public double Target => Promoted && Order.WantedUnits > 0 ? Order.WantedUnits : Order.Units;
        public bool Enough => Finished || (Sample ? Mined > 0 : Mined >= Target - 1e-9);
    }
}
