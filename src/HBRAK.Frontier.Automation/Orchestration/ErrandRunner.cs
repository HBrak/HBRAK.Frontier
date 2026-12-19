using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>The errands that only need the pilot: <c>slingshot</c>, <c>scout</c> and <c>return_to_base</c> (spec 15, 17, 22). The others belong to units 18.</summary>
public sealed class ErrandRunner : INeedHandler
{

    private readonly IPilot _pilot;
    private readonly IGhostClient _client;
    private readonly ISnapshotBuilder _snapshots;
    private readonly ISurroundingsScanner _scanner;
    private readonly IPlacesStore _places;
    private readonly IAssetBook _assets;
    private readonly IMiningJob? _mining;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private readonly IUserFeed _feed;
    private readonly SourceSearch _search;

    public ErrandRunner(IPilot pilot, IGhostClient client, ISnapshotBuilder snapshots, ISurroundingsScanner scanner, IPlacesStore places, IAssetBook assets, IMiningJob? mining,
        AutomationConfig config, TimeProvider time, IUserFeed feed, SourceSearch search)
    {
        _search = search;
        _pilot = pilot;
        _client = client;
        _snapshots = snapshots;
        _scanner = scanner;
        _places = places;
        _assets = assets;
        _mining = mining;
        _config = config;
        _time = time;
        _feed = feed;
    }

    public bool CanHandle(BuildNeed need) => need.Kind == NeedKind.Errand && need.Errand?.Name is "slingshot" or "scout" or "return_to_base";

    public bool IsFlyingJob(BuildNeed need) => true;

    public Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        var intent = new CommandIntent(IntentKind.Travel, "errand " + need.ItemName, need.Id);
        return need.Errand!.Name switch
        {
            "slingshot" => SlingshotAsync(ct),
            "return_to_base" => ReturnToBaseAsync(intent, ct),
            _ => ScoutAsync(need, ct),
        };
    }

    private static JobReport FromTravel(TravelResult r) =>
        r.Arrived ? JobReport.Of(JobOutcome.Done, r.Code, r.Message)
        : r.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase) ? JobReport.Of(JobOutcome.Interrupted, r.Code, r.Message)
        : JobReport.Of(JobOutcome.Blocked, r.Code, r.Message);

    // ------------------------------------------------------------------ slingshot, base

    private async Task<JobReport> SlingshotAsync(CancellationToken ct)
        => FromTravel(await _pilot.SlingshotAsync(ct).ConfigureAwait(false));

    private async Task<JobReport> ReturnToBaseAsync(CommandIntent intent, CancellationToken ct)
    {
        var snap = await _snapshots.BuildAsync(ct).ConfigureAwait(false);
        if (snap.Snapshot is not { } w) return JobReport.Of(JobOutcome.Blocked, "no_snapshot", snap.Failure?.Message ?? "no snapshot");
        var b = _assets.Base(w.Ship.SolarSystemId);
        if (b is null) return JobReport.Of(JobOutcome.Done, "no_base", "no base is known in this system, nothing to return to");
        if (b.Position is not { } pos) return JobReport.Of(JobOutcome.Blocked, "no_position", "the base has no recorded position");
        var far = await _pilot.GoAsync(pos, 30_000, intent, ct).ConfigureAwait(false);
        if (!far.Arrived) return FromTravel(far);
        var near = await _pilot.GoAsync(pos, 2_000, intent, ct).ConfigureAwait(false);
        return near.Arrived ? JobReport.Of(JobOutcome.Done, "at_base", "back at the base") : FromTravel(near);
    }

    // ------------------------------------------------------------------ scout

    /// <summary>The scout errand is the growing search of spec 23 with its <c>done_when</c> as the goal. Fuel, not a number of clusters, is the limit.</summary>
    private async Task<JobReport> ScoutAsync(BuildNeed need, CancellationToken ct)
    {
        var errand = need.Errand!;
        var ores = errand.DoneWhen.Where(c => c.Check == "source_known" && c.Args.TryGetValue("any_of", out _)).SelectMany(c => c.Args["any_of"].Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        bool quiet = errand.DoneWhen.Any(c => c.Check == "quiet_site");
        string what = ores.Count > 0 ? string.Join(", ", ores.Distinct(StringComparer.OrdinalIgnoreCase)) + (quiet ? " and a quiet site" : "") : "a quiet site";
        var goal = new SearchGoal(what, SourceSearch.WantedKeyOf(ores.Count > 0 ? ores : ["quiet site"]), w => DoneWhen(errand, w), quiet);
        return await _search.RunAsync(goal, ct).ConfigureAwait(false);
    }

    private bool DoneWhen(ErrandWish errand, WorldSnapshot w)
    {
        var ctx = new ConditionContext(_places.All, _places.QuietSites.Where(q => q.Quiet).Select(q => (q.SolarSystemId, q.Position)).ToList(), _config.Safety.ThreatClearanceM) { QuietRecords = _places.QuietSites };
        return errand.DoneWhen.Count > 0 && errand.DoneWhen.All(c => ConditionEvaluator.Evaluate(c, w, ctx).Truth == Truth.True);
    }
}
