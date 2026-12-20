using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Automation.World;

namespace HBRAK.Frontier.App.Host;

/// <summary>The parts of one run, new for every run. The one place that puts them together, for <c>run</c> and for the page alike. Nothing is started here and the gate is not attached.</summary>
internal sealed record RunGraph(SafetySupervisor Supervisor, Orchestrator Orchestrator)
{
    public static async Task<RunGraph> BuildAsync(HostContext ctx, TimeProvider time, IUserFeed feed, bool dry, ActivityBoard? board, CancellationToken ct)
    {
        var cfg = ctx.Config;
        var snaps = ctx.Snapshots!;
        var places = ctx.Places!;
        var approvals = new SessionApprovals();
        var ship = new ShipServices(ctx.Client, cfg, time);
        // who is dangerous (spec 23): the tribe list (data/tribe.json holds the members who attacked) and the NPC kinds (data/npc-types.json)
        var tribe = new TribeRoster(ctx.Client, time, Path.Combine(ctx.Paths.DataDir, "tribe.json"));
        var npcTypes = new NpcTypes(Path.Combine(ctx.Paths.DataDir, "npc-types.json"), time);
        await tribe.RefreshAsync(ct).ConfigureAwait(false);
        var scanner = new SurroundingsScanner(ctx.Client, time, ctx.Log, tribe, npcTypes);
        var pilot = new Pilot(ctx.Client, snaps, cfg, time, ctx.Log, places, scanner, tribe, npcTypes, board);
        var production = new ProductionJob(ctx.Client, cfg, time, ship) { DoesNotFitFile = Path.Combine(ctx.Paths.DataDir, "does-not-fit.json") };
        var assets = HBRAK.Frontier.Automation.Recovery.FileAssetBook.At(Path.Combine(ctx.Paths.DataDir, "assets.json"));
        var mining = new MiningJob(ctx.Client, snaps, pilot, cfg, places, time, ship, ctx.Log, approvals.Contains, null, tribe, npcTypes, board) { Waste = new WasteDump(ctx.Client, ctx.Facts, assets, feed.Info) };
        var supervisor = new SafetySupervisor(ctx.Client, ctx.Transport, cfg, time, ctx.Log, pilot, ctx.Lease, places, ship, snapshots: snaps, tribe: tribe, npcTypes: npcTypes) { Events = ctx.Events };
        var state = new FileSessionState(Path.Combine(ctx.Paths.DataDir, "state.json"), time);
        supervisor.CoolPlace = system => assets.Base(system)?.Position;
        var found = new FoundBaseJob(ctx.Client, pilot, snaps, assets, time, Path.Combine(ctx.Paths.DataDir, "base-place.json"));
        var orchestrator = new Orchestrator(snaps, production, ship, supervisor, mining, pilot, null, [found], scanner, places, assets, state, cfg, feed, time, ctx.Log,
            ctx.Client, ctx.Broker, approvals, ctx.ApprovedIds, dry, tribe, npcTypes, ctx.Facts) { Events = ctx.Events };
        return new RunGraph(supervisor, orchestrator);
    }
}
