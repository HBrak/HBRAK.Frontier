using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Flies to the dock of one object and clamps on; the last argument checks, beside it, that it is the right one.</summary>
public delegate Task<JobReport> DockAt(long ball, WorldSnapshot w, CommandIntent intent, Func<Task<bool>> isRight, (long Section, int Connector)? port, CancellationToken ct);

/// <summary>A visit to the base: dock, merge, fit what is meant for it, store goods, detach. The base's containers cannot be opened from outside (live 2026-12-19, not_a_storage),
/// and a part that leaves keeps its modules and their cargo. The user allowed merge and detach without a question for the own base at its place only: the job proves both before it marks them.
/// Interrupted half way, the next run goes on from what it finds.</summary>
public sealed class VisitBaseJob(IGhostClient client, IPilot pilot, ISnapshotBuilder snapshots, IAssetBook assets, TimeProvider time, SnapshotLiveFacts facts, INeedHandler fitting, DockAt dock) : INeedHandler
{
    private const double NearM = 60_000, ClearM = 3_000, BesideM = 40, BaseFuelKg = 80, AnchorFuelKg = 480, TripFuelKg = 260;
    private const int AnchorType = 99419;

    public bool CanHandle(BuildNeed need) => need.Kind == NeedKind.FoundAssembly && need.Id == TierEngine.VisitBaseId;
    /// <summary>See <see cref="CastField.BadPorts"/>.</summary>
    public string? BadPortsFile { get; init; }

    public bool IsFlyingJob(BuildNeed need) => true;

    private static JobReport No(string code, string text) => JobReport.Of(JobOutcome.Blocked, code, text);
    private async Task<WorldSnapshot?> LookAsync(CancellationToken ct)
    {
        snapshots.ForgetSections();      // they are remembered for a minute otherwise
        return (await snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot;
    }

    public async Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        if (await LookAsync(ct).ConfigureAwait(false) is not { } w || w.Ship.Position is not { } here) return No("no_snapshot", "the position is not known");
        if (assets.Base(w.Ship.SolarSystemId) is not { Position: { } at } b || b.Sections.Count == 0) return No("no_base", "no base is known in this system");
        var part = b.Sections.Select(s => s.SectionId).ToHashSet();
        bool Merged(WorldSnapshot s) => s.Sections.Any(x => part.Contains(x.SectionId));
        var build = new CommandIntent(IntentKind.Build, "visit the base", need.Id);

        if (b.StrayAt is { } stray && !Merged(w))
        {
            if (await BringBackAsync(b, stray, at, part, build, ct).ConfigureAwait(false) is { } lost) return lost;
            b = b with { StrayAt = null };
            assets.Record(b);
            if (await LookAsync(ct).ConfigureAwait(false) is not { Ship.Position: { } back } home) return No("no_snapshot", "the position is not known");
            (w, here) = (home, back);
        }

        double away = Math.Sqrt(Math.Pow(here.X - at.X, 2) + Math.Pow(here.Y - at.Y, 2) + Math.Pow(here.Z - at.Z, 2));
        if (away > NearM)
        {
            if ((w.Vitals.Fuel ?? 0) < TripFuelKg) return No("fuel", $"the way to the base and back needs {TripFuelKg} kg in the tank");
            var go = await pilot.GoAsync(at, 20_000, new CommandIntent(IntentKind.Travel, "to the base", need.Id), ct).ConfigureAwait(false);
            if (!go.Arrived) return No(go.Code, "the base was not reached: " + go.Message);
            if (await LookAsync(ct).ConfigureAwait(false) is not { } there) return No("no_snapshot", "the position is not known");
            w = there;
        }

        if (b.Join) return await JoinAsync(w, b, part, need, build, ct).ConfigureAwait(false);

        if (!Merged(w))
        {
            (long, int)? port = null;
            if (b.HandOver is { } target && w.Sections.Any(s => s.SectionId == target))
            {
                // the base goes onto a free port of the section it gets: then one joint lets both go
                var now = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
                var own = JobJson.Arr(now.Result, "sections").FirstOrDefault(s => JobJson.Id(s, "section_id") == target);
                var free = JobJson.Arr(own, "free_connectors").Select(c => c.ValueKind == JsonValueKind.Number ? c.GetInt32() : JobJson.Int(c, "connector") ?? JobJson.Int(c, "connector_id") ?? 0).Where(c => c > 0).ToList();
                if (free.Count == 0) return No("no_port", "the section meant for the base has no free port");
                port = (target, free[_portTry++ % free.Count]);
            }
            if (await MergeAsync(w, part, need, build, ct, port).ConfigureAwait(false) is { } problem) return problem;
            bool seen = false;
            for (int i = 0; i < 20 && !seen; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
                if (await LookAsync(ct).ConfigureAwait(false) is { } now) { w = now; seen = Merged(now); }
            }
            if (!seen) return JobReport.Of(JobOutcome.Unknown, "not_seen", "the merge was sent, but the base does not show on the ship");
            // the app goes on with what can be made and fitted here; the next run of this job finishes and lets go
            if (!b.TakeOver.Any() && b.HandOver is null && need.TypeId is null) return JobReport.Of(JobOutcome.Done, "merged", "docked with the base");
        }

        var noRoom = b.NoRoomFor.ToList();
        var done = new List<string>();
        // merged, the base's Anchor would hold the whole ship and burn 20 kg a minute
        await AnchorAsync(w, part, false, build, done, ct).ConfigureAwait(false);
        bool given = false;
        if (b.HandOver is { } give && w.Sections.Any(s => s.SectionId == give))
        {
            var joined = JobJson.Arr((await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false)).Result, "sections");
            if (Between(joined, give, part))
            {
                foreach (var a in w.Modules.Where(m => m.TypeId == AnchorType && m.Placement?.SectionId is { } s && s != give && !part.Contains(s)).ToList())
                    if (await MoveAsync(a.ModuleId, give, build, ct).ConfigureAwait(false)) done.Add("moved the Anchor into the section for the base");
                    else return No("anchor_stays", "the Anchor could not be moved into the section for the base");
                part.Add(give); given = true;
                done.Add("the " + w.Sections.First(s => s.SectionId == give).TypeName + " goes to the base with all that is in it");
                // what was in the base's tank disappears seconds after a merge: only then is there something to fill up
                await Task.Delay(TimeSpan.FromSeconds(20), time, ct).ConfigureAwait(false);
                if (await LookAsync(ct).ConfigureAwait(false) is not { } moved) return No("no_snapshot", "the ship could not be read");
                w = moved;
            }
        }
        await CollectAsync(w, part, b, need, done, ct).ConfigureAwait(false);
        if (need.MakeThere is { } product && !w.Cargo.Any(c => c.TypeId == product))
        {
            await MakeAsync(w, part, product, need, build, done, ct).ConfigureAwait(false);
            if (await LookAsync(ct).ConfigureAwait(false) is not { } after) return No("no_snapshot", "the ship could not be read");
            w = after;
        }
        foreach (var kind in w.Cargo.Where(c => Wanted(need, c.TypeId, b)).GroupBy(c => c.TypeId).Select(g => g.First()).ToList())
        {
            JobReport fit = No("no_spot", "");
            foreach (int section in b.Sections.Select(s => s.TypeId).Distinct())
            {
                fit = await fitting.RunAsync(new BuildNeed(need.Id, "base", NeedKind.InstallModule, kind.Name, kind.TypeId, (int)Math.Max(1, w.Cargo.Where(c => c.TypeId == kind.TypeId).Sum(c => c.Quantity)), null, null, "fit it in the base") { InSectionType = section }, ct).ConfigureAwait(false);
                if (fit.Code != "no_spot") break;
            }
            if (fit.Outcome is JobOutcome.Done or JobOutcome.Partial) done.Add("fitted " + kind.Name);
            else if (fit.Code == "no_spot") { noRoom.Add(kind.TypeId); done.Add("no room for " + kind.Name); }
        }
        await RelayAsync(part, build, done, ct).ConfigureAwait(false);

        if (await LookAsync(ct).ConfigureAwait(false) is not { } full) return No("no_snapshot", "the ship could not be read");
        w = full;
        var (stored, fetched) = await ExchangeAsync(w, part, need, build, ct).ConfigureAwait(false);
        if (stored > 0) done.Add($"stored {stored:0.#} m3");
        if (fetched > 0) done.Add($"took {fetched:0.#} m3 aboard");

        if (need.BuildSection is { } type)
        {
            var before = w.Sections.Select(s => s.SectionId).ToHashSet();
            string name = need.Explanation;
            var made = await new SectionJob(client, time, (_, _) => Task.FromResult<JobReport?>(null)) { OnlyOn = part }
                .RunAsync(new BuildNeed(need.Id, "ship", NeedKind.AddSection, "section for the base", type, 1, null, null, name), ct).ConfigureAwait(false);
            if (await LookAsync(ct).ConfigureAwait(false) is not { } grown) return No("no_snapshot", "the ship could not be read");
            w = grown;
            var fresh = w.Sections.Where(s => !before.Contains(s.SectionId)).ToList();
            if (fresh.Count == 0) return No("not_built", "the new section is not built: " + made.Message);
            {
                // at once: after a restart the app must know that this one belongs to the base
                foreach (var s in fresh) { part.Add(s.SectionId); done.Add("built " + s.TypeName); }
                b = b with { Sections = w.Sections.Where(s => part.Contains(s.SectionId)).ToList() };
                assets.Record(b);
                return JobReport.Of(JobOutcome.Done, "built", "at the base: " + string.Join(", ", done));      // still docked: what goes inside comes next
            }
        }

        await ClearAsync(w, part, b.TakeOver, build, done, ct).ConfigureAwait(false);
        await FuelAsync(w, part, build, done, ct).ConfigureAwait(false);
        var readyAt = await ProduceAsync(w, part, need, build, done, ct).ConfigureAwait(false);

        // off again, only where nobody is
        var ships = await client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        if (ships.Outcome != GhostOutcome.Ok || JobJson.Arr(ships.Result, "ships").Count > 0) return No("somebody_near", "somebody is near the place of the base: it stays on the ship for now");
        if (await LookAsync(ct).ConfigureAwait(false) is not { } last) return No("no_snapshot", "the ship could not be read");
        w = last;
        var list = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        // one try for what is aboard and empty; what is still to be built stays on the list
        var tried = w.Sections.Where(s => !s.Root && !part.Contains(s.SectionId) && w.Modules.Count(m => m.Placement?.SectionId == s.SectionId) <= 1).Select(s => s.TypeId).Where(b.TakeOver.Contains).ToHashSet();
        if (tried.Count > 0)
        {
            if (Handover(JobJson.Arr(list.Result, "sections"), part, b.TakeOver) is { } extra) { part.Add(extra); done.Add("left " + w.Sections.First(s => s.SectionId == extra).TypeName + " there"); }
            else done.Add("the section meant for the base stayed on the ship: it is not empty or does not stand between the two");
        }
        await AnchorAsync(w, part, true, build, done, ct).ConfigureAwait(false);
        bool sent = false;
        try
        {
            var problem = await BasePart.DetachAsync(client, JobJson.Arr(list.Result, "sections"), part, "detach the base at its hidden place again", need.Id, (s, c) => facts.MarkBaseJoint(s, c), ct).ConfigureAwait(false);
            if (problem is not null) return problem;
            sent = true;
        }
        finally
        {
            facts.MarkBaseJoint(null, 0);
            if (!sent) await AnchorAsync(w, part, false, build, done, CancellationToken.None, true).ConfigureAwait(false);
        }
        for (int i = 0; i < 20; i++)
        {
            if (await LookAsync(CancellationToken.None).ConfigureAwait(false) is { Sections.Count: > 0 } now && !Merged(now))
            {
                var modules = w.Modules.Where(m => m.Placement?.SectionId is { } s && part.Contains(s)).Select(m => m.TypeId == AnchorType ? m with { Online = _anchorOn } : m).ToList();
                var inside = modules.Select(m => m.ModuleId).ToHashSet();
                assets.Record(b with { HandOver = given ? null : b.HandOver, Position = now.Ship.Position ?? at, Modules = modules, Sections = w.Sections.Where(s => part.Contains(s.SectionId)).ToList(), Cargo = w.Cargo.Where(c => inside.Contains(c.ContainerId)).ToList(),
                    SeenAt = time.GetUtcNow(), Status = AssetStatus.Confirmed, NoRoomFor = noRoom.Distinct().ToList(), TakeOver = b.TakeOver.Where(t => !tried.Contains(t)).ToList(), WorkingSince = readyAt is null ? null : time.GetUtcNow(), ReadyAt = readyAt });
                // a cast takes along what stands right beside the ship: leave the base well alone before anything can cast
                if (now.Ship.Position is { } p && !(await pilot.GoAsync(new Vec3(p.X, p.Y, p.Z + ClearM), 300, new CommandIntent(IntentKind.Travel, "clear of the base", need.Id), ct).ConfigureAwait(false)).Arrived)
                    done.Add("the ship could not move clear of the base");
                return JobReport.Of(JobOutcome.Done, "visited", "at the base: " + (done.Count == 0 ? "nothing to do" : string.Join(", ", done)));
            }
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
        }
        return JobReport.Of(JobOutcome.Unknown, "not_seen", "the detach was sent, but the base still shows on the ship");
    }

    private int _portTry;
    private bool _anchorOn;

    /// <summary>The base's Anchor: on just before the base is let go, off as soon as it is part of the ship.</summary>
    private async Task AnchorAsync(WorldSnapshot w, IReadOnlySet<long> part, bool on, CommandIntent build, List<string> done, CancellationToken ct, bool force = false)
    {
        if (on) _anchorOn = false;
        foreach (var a in w.Modules.Where(m => m.TypeId == AnchorType && m.Placement?.SectionId is { } s && part.Contains(s) && (on || force || m.Online)).ToList())
        {
            // a call can time out while the game is busy (live 2026-12-20): what the module says counts, not the reply
            bool ok = false; string why = "it did not change";
            for (int i = 0; i < 4 && !ok; i++)
            {
                var r = await client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(a.ModuleId)), ("online", on)), on ? build : build with { Kind = IntentKind.Safety }, ct).ConfigureAwait(false);
                if (r.Outcome != GhostOutcome.Ok) why = JobJson.Message(r);
                await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
                var now = await client.ReadAsync("list_modules", null, ct).ConfigureAwait(false);
                ok = JobJson.Arr(now.Result, "modules").Any(m => JobJson.Id(m, "module_id") == a.ModuleId && JobJson.Bool(m, "online") == on);
            }
            if (on) { _anchorOn = ok; done.Add(ok ? "Anchor on" : "Anchor not switched on: " + why); }
            else if (!ok) done.Add("Anchor not switched off: " + why);
        }
    }

    private async Task<bool> MoveAsync(long module, long section, CommandIntent build, CancellationToken ct)
    {
        var spots = await client.ReadAsync("list_fit_spots", JobJson.Args(("item_id", JobJson.Id(module)), ("section_id", JobJson.Id(section))), ct).ConfigureAwait(false);
        foreach (var spot in JobJson.Arr(spots.Result, "spots").Take(5))
        {
            var r = await client.ActAsync("move_module", JobJson.Args(("module_id", JobJson.Id(module)), ("section_id", JobJson.Id(section)), ("x", JobJson.Int(spot, "x") ?? 0), ("y", JobJson.Int(spot, "y") ?? 0),
                ("level", JobJson.Int(spot, "level") ?? 0), ("rotation", JobJson.Int(spot, "rotation") ?? 0)), build, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok) continue;
            await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private async Task<List<JsonElement>> FacilitiesAsync(WorldSnapshot w, IReadOnlySet<long> part, CancellationToken ct)
    {
        var mine = w.Modules.Where(m => m.Placement?.SectionId is { } s && part.Contains(s)).Select(m => m.ModuleId).ToHashSet();
        var r = await client.ReadAsync("list_industry", null, ct).ConfigureAwait(false);
        return JobJson.Arr(r.Result, "modules").Where(f => JobJson.Id(f, "module_id") is { } id && mine.Contains(id)).ToList();
    }

    /// <summary>Says how far the base's own jobs came while the ship was away, and collects what is ready.</summary>
    private async Task CollectAsync(WorldSnapshot w, IReadOnlySet<long> part, RememberedAssembly b, BuildNeed need, List<string> done, CancellationToken ct)
    {
        foreach (var f in await FacilitiesAsync(w, part, ct).ConfigureAwait(false))
        {
            if (JobJson.Get(f, "job") is not { ValueKind: JsonValueKind.Object } job) continue;
            string state = JobJson.Str(job, "state") ?? "unknown";
            string since = b.WorkingSince is { } t ? $", {(time.GetUtcNow() - t).TotalMinutes:0} min after the start" : "";
            done.Add($"the base's {JobJson.Str(f, "name")}: {state}, {JobJson.Get(job, "runs_done")} of {JobJson.Get(job, "runs")} runs done, {JobJson.Get(job, "seconds_left")} s left{since}");
            if (state != "ready") continue;
            var r = await client.ActAsync("collect_output", JobJson.Args(("module_id", JobJson.Id(JobJson.Id(f, "module_id")!.Value))), new CommandIntent(IntentKind.Production, "collect what the base made", need.Id), ct).ConfigureAwait(false);
            done.Add(r.Outcome == GhostOutcome.Ok ? "collected it" : "not collected: " + JobJson.Message(r));
        }
    }

    /// <summary>A machine in the base makes one piece while the ship is docked, and it is collected. What goes wrong is told, never fatal: the visit must end with the base let go.</summary>
    private async Task MakeAsync(WorldSnapshot w, IReadOnlySet<long> part, int product, BuildNeed need, CommandIntent build, List<string> done, CancellationToken ct)
    {
        await SwitchOnAsync(w, part, build, done, ct).ConfigureAwait(false);
        var make = new CommandIntent(IntentKind.Production, "make a part in the base", need.Id);
        string why = "no machine in the base makes it";
        foreach (var f in await FacilitiesAsync(w, part, ct).ConfigureAwait(false))
        {
            if (JobJson.Id(f, "module_id") is not { } id) continue;
            var list = await client.ReadAsync("list_recipes", JobJson.Args(("module_id", JobJson.Id(id))), ct).ConfigureAwait(false);
            var recipe = JobJson.Arr(list.Result, "recipes").FirstOrDefault(x => JobJson.Arr(x, "outputs_per_run").Any(o => JobJson.Int(o, "type_id") == product));
            if (JobJson.Int(recipe, "recipe_id") is not { } rid) continue;
            if (JobJson.Get(f, "job") is { ValueKind: JsonValueKind.Object }) { why = "the machine is busy"; continue; }
            var start = await client.ActAsync("start_job", JobJson.Args(("module_id", JobJson.Id(id)), ("recipe_id", rid), ("runs", 1)), make, ct).ConfigureAwait(false);
            if (start.Outcome != GhostOutcome.Ok) { why = JobJson.Message(start); continue; }
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), time, ct).ConfigureAwait(false);
                var now = (await FacilitiesAsync(w, part, ct).ConfigureAwait(false)).FirstOrDefault(x => JobJson.Id(x, "module_id") == id);
                if (JobJson.Str(JobJson.Get(now, "job"), "state") != "ready") continue;
                var got = await client.ActAsync("collect_output", JobJson.Args(("module_id", JobJson.Id(id))), make, ct).ConfigureAwait(false);
                done.Add(got.Outcome == GhostOutcome.Ok ? "the base made " + JobJson.Str(recipe, "name") : "made but not collected: " + JobJson.Message(got));
                return;
            }
            why = "it was not finished in 5 minutes";
            break;
        }
        done.Add("not made: " + why);
    }

    private const int RelayType = 98848, TransmitterType = 98849;

    /// <summary>A Network Relay works only linked to a Transmitter: links the two in the base and switches them on. It never trades.</summary>
    private async Task RelayAsync(IReadOnlySet<long> part, CommandIntent build, List<string> done, CancellationToken ct)
    {
        if (await LookAsync(ct).ConfigureAwait(false) is not { } w) return;
        ModuleState? Find(int type) => w.Modules.FirstOrDefault(m => m.TypeId == type && m.Placement?.SectionId is { } s && part.Contains(s));
        if (Find(RelayType) is not { Online: false } relay || Find(TransmitterType) is not { } antenna) return;
        var link = await client.ActAsync("link_modules", JobJson.Args(("source_id", JobJson.Id(antenna.ModuleId)), ("target_id", JobJson.Id(relay.ModuleId))), build, ct).ConfigureAwait(false);
        if (link.Outcome != GhostOutcome.Ok && !JobJson.Message(link).Contains("already", StringComparison.OrdinalIgnoreCase) && JobJson.Code(link) != "already_linked") done.Add("Relay not linked: " + JobJson.Message(link));
        foreach (var m in new[] { antenna, relay }.Where(m => !m.Online))
        {
            var on = await client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(m.ModuleId)), ("online", true)), build, ct).ConfigureAwait(false);
            done.Add(on.Outcome == GhostOutcome.Ok ? m.Name + " switched on" : $"{m.Name} not switched on: {JobJson.Message(on)}");
            await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Moves the one module that stands in a section for the base into another section of the ship.</summary>
    private async Task ClearAsync(WorldSnapshot w, IReadOnlySet<long> part, IReadOnlyList<int> types, CommandIntent build, List<string> done, CancellationToken ct)
    {
        foreach (var s in w.Sections.Where(s => !s.Root && !part.Contains(s.SectionId) && types.Contains(s.TypeId)))
        {
            var inside = w.Modules.Where(m => m.Placement?.SectionId == s.SectionId).ToList();
            if (inside.Count != 1) continue;
            foreach (var other in w.Sections.Where(o => !part.Contains(o.SectionId) && o.SectionId != s.SectionId).Select(o => o.SectionId))
            {
                var spots = await client.ReadAsync("list_fit_spots", JobJson.Args(("item_id", JobJson.Id(inside[0].ModuleId)), ("section_id", JobJson.Id(other))), ct).ConfigureAwait(false);
                if (JobJson.Arr(spots.Result, "spots") is not { Count: > 0 } free) continue;
                var r = await client.ActAsync("move_module", JobJson.Args(("module_id", JobJson.Id(inside[0].ModuleId)), ("section_id", JobJson.Id(other)), ("x", JobJson.Int(free[0], "x") ?? 0), ("y", JobJson.Int(free[0], "y") ?? 0),
                    ("level", JobJson.Int(free[0], "level") ?? 0), ("rotation", JobJson.Int(free[0], "rotation") ?? 0)), build, ct).ConfigureAwait(false);
                if (r.Outcome != GhostOutcome.Ok) continue;
                done.Add("moved the " + inside[0].Name + " back into the ship");
                await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
                break;
            }
        }
    }

    /// <summary>Puts fuel from the hold into the base's own bay: without it the base has no power once it is alone (its tank was empty, 2026-12-19).
    /// Only what one job needs (0.6 kg a minute, live 2026-12-20): what is left in the bay is gone seconds after the next merge (214 and 488 kg lost that day).
    /// A load fills bay by bay, the base's last: the ship's bays are off for that moment, and only where nobody is.</summary>
    private async Task FuelAsync(WorldSnapshot w, IReadOnlySet<long> part, CommandIntent build, List<string> done, CancellationToken ct)
    {
        var bays = w.Modules.Where(m => m.Name == "Fuel Bay" && m.Placement?.SectionId is not null).ToList();
        var mine = bays.Where(m => m.Placement?.SectionId is { } at && part.Contains(at)).Select(m => m.ModuleId).ToHashSet();
        async Task<double?> TankAsync()
        {
            var v = await client.ReadAsync("get_vitals", null, ct).ConfigureAwait(false);
            var tanks = JobJson.Arr(v.Result, "fuel_tanks").Where(t => JobJson.Id(t, "module_id") is { } id && mine.Contains(id)).ToList();
            return tanks.Count == 0 ? null : tanks.Sum(t => JobJson.Num(t, "fuel") ?? 0);
        }
        if (await TankAsync().ConfigureAwait(false) is not { } before) return;
        double target = w.Modules.Any(m => m.TypeId == AnchorType && m.Placement?.SectionId is { } at && part.Contains(at)) ? AnchorFuelKg : BaseFuelKg;
        if (before >= target / 2) { done.Add($"base fuel {before:0} kg"); return; }
        var fuel = w.Cargo.Where(c => c.IsFuel && c.Name == "D-Fuel").ToList();
        double amount = Math.Floor(Math.Min(fuel.Sum(c => c.Quantity), target - before));
        if (amount < 20) { done.Add($"base fuel {before:0} kg, none in the hold to add"); return; }
        var ships = await client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        if (ships.Outcome != GhostOutcome.Ok || JobJson.Arr(ships.Result, "ships").Count > 0) return;

        // back on is a matter of safety: with the bays off the tank reads 0 and the fuel reserve refused to switch them on again (live 2026-12-20)
        Task<GhostReply> Switch(long id, bool on, CancellationToken t) => client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(id)), ("online", on)), on ? build with { Kind = IntentKind.Safety } : build, t);
        var off = new List<long>();
        try
        {
            foreach (var b in bays.Where(m => m.Online && !mine.Contains(m.ModuleId)))
            {
                off.Add(b.ModuleId);
                if ((await Switch(b.ModuleId, false, ct).ConfigureAwait(false)).Outcome != GhostOutcome.Ok) return;
            }
            await client.ActAsync("refuel", JobJson.Args(("type_id", fuel[0].TypeId), ("amount", amount)), build, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
        }
        finally
        {
            // whatever happened: the ship gets its own fuel back
            foreach (var id in off)
                for (int i = 0; i < 3 && (await Switch(id, true, CancellationToken.None).ConfigureAwait(false)).Outcome != GhostOutcome.Ok; i++)
                    await Task.Delay(TimeSpan.FromSeconds(1), time, CancellationToken.None).ConfigureAwait(false);
        }
        done.Add($"base fuel {before:0} -> {await TankAsync().ConfigureAwait(false) ?? before:0} kg");
    }

    private async Task SwitchOnAsync(WorldSnapshot w, IReadOnlySet<long> part, CommandIntent build, List<string> done, CancellationToken ct)
    {
        foreach (var m in w.Modules.Where(m => m.Placement?.SectionId is { } s && part.Contains(s) && !m.Online && (m.Name.Contains("Generator") || m.Name.Contains("Reactor") || m.Group == "Manufacturing")).OrderBy(m => m.Group == "Manufacturing").ToList())
        {
            var on = await client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(m.ModuleId)), ("online", true)), build, ct).ConfigureAwait(false);
            if (on.Outcome != GhostOutcome.Ok) done.Add($"{m.Name} not switched on: {JobJson.Message(on)}");
            await Task.Delay(TimeSpan.FromSeconds(4), time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Switches the base's generator and printer on and leaves Girders in the making, unless a longer job runs there already. Returns when the last job is done; null = none runs. A refusal never holds the visit up.</summary>
    private async Task<DateTimeOffset?> ProduceAsync(WorldSnapshot w, IReadOnlySet<long> part, BuildNeed need, CommandIntent build, List<string> done, CancellationToken ct)
    {
        await SwitchOnAsync(w, part, build, done, ct).ConfigureAwait(false);
        var all = await FacilitiesAsync(w, part, ct).ConfigureAwait(false);
        double longest = all.Select(x => JobJson.Get(x, "job") is { ValueKind: JsonValueKind.Object } j && JobJson.Str(j, "state") == "running" ? JobJson.Num(j, "seconds_left") ?? 1800 : 0).DefaultIfEmpty(0).Max();
        DateTimeOffset? Until(double seconds) => seconds > 0 ? time.GetUtcNow().AddSeconds(seconds) : null;
        var f = all.FirstOrDefault(x => (JobJson.Str(x, "name") ?? "").Contains("Printer", StringComparison.Ordinal));
        if (JobJson.Id(f, "module_id") is not { } printer) return Until(longest);
        if (JobJson.Get(f, "job") is { ValueKind: JsonValueKind.Object }) return Until(longest);
        var list = await client.ReadAsync("list_recipes", JobJson.Args(("module_id", JobJson.Id(printer))), ct).ConfigureAwait(false);
        var girder = JobJson.Arr(list.Result, "recipes").FirstOrDefault(x => JobJson.Arr(x, "outputs_per_run").Any(o => JobJson.Str(o, "name") == "Girder"));
        if (JobJson.Int(girder, "recipe_id") is not { } recipe) return Until(longest);
        // the stacks are only told when one recipe is asked for (live 2026-12-20)
        var one = await client.ReadAsync("list_recipes", JobJson.Args(("module_id", JobJson.Id(printer)), ("recipe_id", recipe)), ct).ConfigureAwait(false);
        girder = JobJson.Arr(one.Result, "recipes").FirstOrDefault(x => JobJson.Int(x, "recipe_id") == recipe);
        int runs = girder.ValueKind == JsonValueKind.Object ? (int)Math.Min(100, JobJson.Arr(girder, "inputs_per_run").Select(i => JobJson.Num(i, "per_run") is > 0 and var per
            ? Math.Floor(JobJson.Arr(i, "stacks").GroupBy(s => JobJson.Str(s, "type_name")).Select(g => g.Sum(s => JobJson.Num(s, "quantity") ?? 0)).DefaultIfEmpty(0).Max() / per) : 0).DefaultIfEmpty(0).Min()) : 0;
        if (runs < 10) { done.Add($"metal for only {runs} runs of Girders"); return Until(longest); }
        var r = await client.ActAsync("start_job", JobJson.Args(("module_id", JobJson.Id(printer)), ("recipe_id", JobJson.Int(girder, "recipe_id") ?? 0), ("runs", runs)), new CommandIntent(IntentKind.Production, "Girders in the base", need.Id), ct).ConfigureAwait(false);
        done.Add(r.Outcome == GhostOutcome.Ok ? $"the base makes Girders ({runs} runs)" : "the base's Printer did not start: " + JobJson.Message(r));
        return Until(r.Outcome == GhostOutcome.Ok ? Math.Max(longest, runs * (JobJson.Num(girder, "run_seconds") ?? 5)) : longest);
    }

    /// <summary>The ship's section that can stay behind with the base: of a wanted type, empty, not the root, and with one joint to the ship and all others to the base. Null = none.</summary>
    private static long? Handover(IReadOnlyList<JsonElement> sections, IReadOnlySet<long> part, IReadOnlyList<int> types)
    {
        foreach (var s in sections)
        {
            if (JobJson.Id(s, "section_id") is not { } id || part.Contains(id) || JobJson.Int(s, "type_id") is not { } type || !types.Contains((int)type)) continue;
            if (JobJson.Bool(s, "root") != false || JobJson.Int(s, "interior_modules") != 0 || JobJson.Int(s, "exterior_modules") != 0) continue;
            if (Between(sections, id, part)) return id;
        }
        return null;
    }

    /// <summary>The section has one neighbour in the base and one on the ship.</summary>
    private static bool Between(IReadOnlyList<JsonElement> sections, long id, IReadOnlySet<long> part)
    {
        // a joint may be listed on one side only
        var own = JobJson.Arr(sections.FirstOrDefault(s => JobJson.Id(s, "section_id") == id), "joints").Select(j => JobJson.Id(j, "section_id"));
        var others = sections.Where(o => JobJson.Arr(o, "joints").Any(j => JobJson.Id(j, "section_id") == id)).Select(o => JobJson.Id(o, "section_id"));
        var all = own.Concat(others).Distinct().ToList();
        return all.All(o => o is not null) && all.Count(o => part.Contains(o!.Value)) == 1 && all.Count(o => !part.Contains(o!.Value)) == 1;
    }

    /// <summary>Attaches the base for good, where the ship can still cast: the ports nearest the Torches first. If no place will do, it stays a base of its own.</summary>
    private async Task<JobReport> JoinAsync(WorldSnapshot w, RememberedAssembly b, HashSet<long> part, BuildNeed need, CommandIntent build, CancellationToken ct)
    {
        bool Merged(WorldSnapshot s) => s.Sections.Any(x => part.Contains(x.SectionId));
        async Task<bool> WaitAsync(bool merged)
        {
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
                if (await LookAsync(ct).ConfigureAwait(false) is { Sections.Count: > 0 } now && Merged(now) == merged) { w = now; return true; }
            }
            return false;
        }
        var list = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        var torches = w.Modules.Where(m => m.Name == "Cast Torch").Select(m => m.Placement?.SectionId).ToHashSet();
        var bad = CastField.BadPorts(BadPortsFile);
        var ports = new Queue<(long Section, int Connector)>(JobJson.Arr(list.Result, "sections")
            .Where(s => JobJson.Id(s, "section_id") is { } id && !part.Contains(id))
            .OrderByDescending(s => torches.Contains(JobJson.Id(s, "section_id")))
            .SelectMany(s => JobJson.Arr(s, "free_connectors").Select(c => (JobJson.Id(s, "section_id")!.Value, (c.ValueKind == JsonValueKind.Number ? c.GetInt32() : JobJson.Int(c, "connector") ?? JobJson.Int(c, "connector_id")) ?? 0)))
            .Where(p => p.Item2 > 0 && !bad.Contains($"{p.Value},{p.Item2}")));
        (long Section, int Connector)? last = null;
        var notes = new List<string>();
        while (true)
        {
            if (Merged(w))
            {
                var fits = await CastField.FitsAsync(client, ct).ConfigureAwait(false);
                if (fits is null) return No("no_quote", "the game did not say whether the ship can still cast");
                if (fits == true)
                {
                    await SwitchOnAsync(w, part, build, notes, ct).ConfigureAwait(false);
                    assets.Record(b with { Modules = [], Sections = [], Cargo = [], TakeOver = [], WorkingSince = null, Join = false, Aboard = true, SeenAt = time.GetUtcNow(), Status = AssetStatus.Confirmed });
                    return JobReport.Of(JobOutcome.Done, "joined", string.Join(", ", notes.Prepend("the base is part of the ship now, and the ship can cast")));
                }
                if (last is { } tried) CastField.AddBadPort(BadPortsFile, $"{tried.Section},{tried.Connector}");
                var ships = await client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
                if (ships.Outcome != GhostOutcome.Ok || JobJson.Arr(ships.Result, "ships").Count > 0) return No("somebody_near", "somebody is near: the base stays on the ship for now");
                var now = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
                try
                {
                    if (await BasePart.DetachAsync(client, JobJson.Arr(now.Result, "sections"), part, "put the base on another place of the ship", need.Id, (s, c) => facts.MarkBaseJoint(s, c), ct).ConfigureAwait(false) is { } problem) return problem;
                }
                finally { facts.MarkBaseJoint(null, 0); }
                if (!await WaitAsync(false).ConfigureAwait(false)) return JobReport.Of(JobOutcome.Unknown, "not_seen", "the detach was sent, but the base still shows on the ship");
            }
            if (ports.Count == 0)
            {
                assets.Record(b with { Join = false, SeenAt = time.GetUtcNow() });
                return JobReport.Of(JobOutcome.Refused, "no_place", "with the base on it the ship does not fit in its cast field anywhere: the base stays on its own");
            }
            var port = ports.Dequeue();
            last = port;
            if (await MergeAsync(w, part, need, build, ct, port).ConfigureAwait(false) is { } no)
            {
                if (no.Code is "somebody_near" or "base_gone" or "not_the_base") return no;
                notes.Add($"port {port.Connector}: {no.Code}");
                continue;
            }
            if (!await WaitAsync(true).ConfigureAwait(false)) return JobReport.Of(JobOutcome.Unknown, "not_seen", "the merge was sent, but the base does not show on the ship");
        }
    }

    /// <summary>Fetches the base without merging: dock, let go, and cast home from right beside it, the way it was carried off.</summary>
    private async Task<JobReport?> BringBackAsync(RememberedAssembly b, Vec3 stray, Vec3 home, IReadOnlySet<long> part, CommandIntent build, CancellationToken ct)
    {
        var travel = new CommandIntent(IntentKind.Travel, Pilot.TakeAlong, build.GoalId);
        async Task<long?> FindAsync()
        {
            var near = await client.ReadAsync("list_nearby", new JsonObject { ["distance"] = NearM, ["mine"] = true }, ct).ConfigureAwait(false);
            // the ports can only be read within 250 m: beside it the dock checks that it is the base
            var own = JobJson.Arr(near.Result, "objects").Where(o => JobJson.Str(o, "category_name") == "Ship").ToList();
            return own.Count == 1 ? JobJson.Id(own[0], "ball_id") : null;
        }
        if (await FindAsync().ConfigureAwait(false) is null)
        {
            var go = await pilot.GoAsync(stray, 2_000, travel, ct).ConfigureAwait(false);
            if (!go.Arrived) return No(go.Code, "the place where the base stands now was not reached: " + go.Message);
        }
        if (await FindAsync().ConfigureAwait(false) is not { } found) return No("base_gone", "the base is not where it was seen last");
        if (await LookAsync(ct).ConfigureAwait(false) is not { } w) return No("no_snapshot", "the position is not known");
        // beside it is enough, and the clamp does not always close (2026-12-19): docking is only the way to get there
        async Task<bool> BesideAsync()
        {
            var near = await client.ReadAsync("list_nearby", new JsonObject { ["distance"] = BesideM, ["mine"] = true }, ct).ConfigureAwait(false);
            return JobJson.Arr(near.Result, "objects").Any(o => JobJson.Id(o, "ball_id") == found) && await IsBaseAsync(found, part, ct).ConfigureAwait(false);
        }
        if (!await BesideAsync().ConfigureAwait(false))
        {
            var d = await dock(found, w, build, () => IsBaseAsync(found, part, ct), null, ct).ConfigureAwait(false);
            if (d.Outcome != JobOutcome.Done && !await BesideAsync().ConfigureAwait(false)) return d;
        }
        await client.ActAsync("cancel_docking", null, build, ct).ConfigureAwait(false);
        await client.ActAsync("undock", null, build, ct).ConfigureAwait(false);
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
            var s = await client.ReadAsync("get_dock_status", null, ct).ConfigureAwait(false);
            if (JobJson.Bool(s.Result, "docked") == false) break;
        }
        var cast = await pilot.GoAsync(home, 20_000, travel, ct).ConfigureAwait(false);
        if (!cast.Arrived) return No(cast.Code, "the way home was not finished: " + cast.Message);
        return await FindAsync().ConfigureAwait(false) is null ? No("left_behind", "the base did not come along") : null;
    }

    private async Task<bool> IsBaseAsync(long ball, IReadOnlySet<long> part, CancellationToken ct)
    {
        var ports = await client.ReadAsync("list_dock_ports", new JsonObject { ["ball_id"] = JobJson.Id(ball) }, ct).ConfigureAwait(false);
        var ids = JobJson.Arr(ports.Result, "lanes").SelectMany(l => JobJson.Arr(l, "target_ports")).Select(p => JobJson.Arr(p, "port")).Where(p => p.Count == 2).Select(p => long.TryParse(p[0].ToString(), out var n) ? n : 0).ToList();
        return ids.Count > 0 && ids.All(part.Contains);
    }

    /// <summary>The module this visit is for.</summary>
    private static bool Wanted(BuildNeed need, int type, RememberedAssembly b) => need.TypeId == type && !b.NoRoomFor.Contains(type);

    private async Task<JobReport?> MergeAsync(WorldSnapshot w, IReadOnlySet<long> part, BuildNeed need, CommandIntent build, CancellationToken ct, (long Section, int Connector)? port = null)
    {
        // the only own, empty ship beside the remembered place whose ports belong to the base's sections
        var near = await client.ReadAsync("list_nearby", new JsonObject { ["distance"] = NearM }, ct).ConfigureAwait(false);
        if (near.Outcome != GhostOutcome.Ok) return No("read_failed", "the surroundings could not be read");
        var balls = JobJson.Arr(near.Result, "objects").Where(o => JobJson.Str(o, "category_name") == "Ship").ToList();
        if (balls.Count == 0) return No("base_gone", "the base is not at its place");
        if (balls.Count > 1) return No("somebody_near", "something else stands near the base");
        if (JobJson.Id(balls[0], "ball_id") is not { } ball) return No("read_failed", "the base could not be read");
        Task<bool> IsBase() => IsBaseAsync(ball, part, ct);
        var docked = await client.ReadAsync("get_dock_status", null, ct).ConfigureAwait(false);
        if (JobJson.Bool(docked.Result, "docked") != true || JobJson.Id(docked.Result, "target_id") != ball)
        {
            var d = await dock(ball, w, build, IsBase, port, ct).ConfigureAwait(false);
            if (d.Outcome != JobOutcome.Done) return d;
        }
        else if (!await IsBase().ConfigureAwait(false)) return No("not_the_base", "what the ship is docked to is not the base the app knows");

        async Task<JobReport> Off(string code, string text) { await client.ActAsync("undock", null, build, CancellationToken.None).ConfigureAwait(false); return No(code, text); }
        var ask = await client.ReadAsync("get_merge_preview", new JsonObject { ["ball_id"] = JobJson.Id(ball) }, ct).ConfigureAwait(false);
        if (ask.Outcome != GhostOutcome.Ok || JobJson.Bool(ask.Result, "mergeable") != true)
            return await Off("not_mergeable", "the base cannot be merged now: " + (JobJson.Str(ask.Result, "refusal_text") ?? JobJson.Message(ask))).ConfigureAwait(false);
        if (JobJson.Arr(ask.Result, "shed_section_ids").Count > 0) return await Off("would_shed", "the merge would leave sections behind").ConfigureAwait(false);
        if (JobJson.Get(ask.Result, "root_changes") is { } root && (root.ValueKind == JsonValueKind.True || root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0))
            return await Off("root_changes", "the merge would change the ship's main section").ConfigureAwait(false);

        facts.MarkBase(ball);
        try
        {
            var r = await client.ActAsync("merge_section", new JsonObject { ["ball_id"] = JobJson.Id(ball) }, build, CancellationToken.None).ConfigureAwait(false);
            if (r.Outcome is GhostOutcome.Denied or GhostOutcome.GameRefused) return await Off(JobJson.Code(r), "merge: " + JobJson.Message(r)).ConfigureAwait(false);
        }
        finally { facts.MarkBase(null); }
        return null;
    }

    /// <summary>Carries goods both ways between the hold and the base's containers. Returns the m3 stored and fetched.</summary>
    private async Task<(double Stored, double Fetched)> ExchangeAsync(WorldSnapshot w, IReadOnlySet<long> part, BuildNeed need, CommandIntent build, CancellationToken ct)
    {
        var inBase = w.Modules.Where(m => m.Placement?.SectionId is { } s && part.Contains(s)).Select(m => m.ModuleId).ToHashSet();
        var room = w.Containers.Where(c => !c.Dedicated).ToDictionary(c => c.ContainerId, c => c.Free);
        double stored = 0, fetched = 0;
        var moves = Stores.Exchange(w.Cargo.Where(c => !inBase.Contains(c.ContainerId)).ToList(), w.Cargo.Where(c => inBase.Contains(c.ContainerId)).ToList(),
            room.Where(r => !inBase.Contains(r.Key)).Sum(r => Math.Max(0, r.Value)), need.Wanted ?? new Dictionary<int, double>(), true);
        foreach (var (s, want, toBase) in moves)
            foreach (var id in room.Keys.Where(k => inBase.Contains(k) == toBase).OrderByDescending(k => room[k]).ToList())
            {
                double each = s.Quantity > 0 ? s.Volume / s.Quantity : 0, quantity = each > 0 ? Math.Min(want, (room[id] - 0.05) / each) : want;
                if (quantity < s.Quantity) quantity = Math.Floor(quantity);
                if (quantity <= 0 || quantity < want && quantity * each < 0.5) continue;      // no crumbs
                var args = new JsonObject { ["container_id"] = JobJson.Id(id), ["item_id"] = JobJson.Id(s.ItemId) };
                if (quantity < s.Quantity) args["quantity"] = quantity;
                ct.ThrowIfCancellationRequested();
                var r = await client.ActAsync("move_to_container", args, build, CancellationToken.None).ConfigureAwait(false);
                if (r.Outcome != GhostOutcome.Ok) continue;
                double m3 = quantity * each; room[id] -= m3; room[s.ContainerId] = room.GetValueOrDefault(s.ContainerId) + m3;
                if (toBase) stored += m3; else fetched += m3;
                break;      // what is left of the stack waits for the next visit
            }
        return (stored, fetched);
    }
}
