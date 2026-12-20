using System.Text.Json;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>The game's objectives inside the tiers, and the installer they need (user, 2026-12-19). Texts are the live ones.</summary>
public class ObjectiveTests
{
    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
    private static GhostReply No(string reason) => new(GhostOutcome.GameRefused, null, new GhostError(reason, reason, reason), TimeSpan.Zero);

    private static async Task<WorldSnapshot> World(PilotRig rig)
    {
        var w = (await rig.Builder.BuildAsync(default)).Snapshot!;
        return w with { TypeNames = new Dictionary<int, string> { [99221] = "Cast Torch", [99222] = "Torchlighter", [95318] = "Leap Booster", [97947] = "Bloom", [1] = "Nickel-iron" } };
    }
    private static OpenObjective O(params (string Title, bool Done, string Value)[] t) => new("k", "T", t.Select(x => new ObjectiveTask(x.Title, x.Done, x.Value)).ToList());

    [Fact]
    public async Task Texts_become_modules_goals_and_acts()
    {
        using var rig = new PilotRig().Ready();
        var w = await World(rig);
        var m = ObjectiveGuide.ModuleOf(new ObjectiveTask("Install the Cast Torch 1/2", false, ""), w);
        Assert.Equal(("Cast Torch", 2), (m!.Item.Name, m.Count));
        Assert.Equal(1, ObjectiveGuide.ModuleOf(new ObjectiveTask("Craft and install the Torchlighter", false, ""), w)!.Count);
        Assert.Null(ObjectiveGuide.ModuleOf(new ObjectiveTask("Install Exterior Modules", false, ""), w));
        Assert.Equal(2, ObjectiveGuide.GoalOf(O(), new ObjectiveTask("Print 2 Leap Boosters", false, ""), w)!.Target);
        Assert.Equal(375, ObjectiveGuide.GoalOf(O(), new ObjectiveTask("Refine Nickel-iron", false, "75/375"), w)!.Target);
        Assert.Null(ObjectiveGuide.GoalOf(O(), new ObjectiveTask("Get to the beacon", false, ""), w));
        Assert.Equal(ObjectiveAct.Refuel, ObjectiveGuide.ActOf(O(("Open radial menu", false, ""), ("Refuel", false, ""))));
        Assert.Equal(ObjectiveAct.Acknowledge, ObjectiveGuide.ActOf(O(("Continue", false, ""))));
        Assert.Equal(ObjectiveAct.Hop, ObjectiveGuide.ActOf(O(("Craft and install the Cast Torch", true, ""), ("Lock a hop and cast", false, ""))));
        Assert.Equal(ObjectiveAct.None, ObjectiveGuide.ActOf(O(("Install the Cast Torch 1/2", false, ""), ("Select a site on the map and cast", false, ""))));
        Assert.Equal(ObjectiveAct.SiteCast, ObjectiveGuide.ActOf(O(("Install the Cast Torch 2/2", true, ""), ("Select a site on the map and cast", false, ""))));
    }

    [Fact]
    public async Task An_open_objective_adds_its_module_to_the_tier_and_shows_in_the_milestone_but_never_holds_the_tier_back()
    {
        using var rig = new PilotRig().Ready();
        var w = await World(rig);
        var tier = new TierConfig("t1", "One", [], [], [], new TierLimits(null, null, null), [new TierCondition("powered", new Dictionary<string, string>())], [], "");
        var next = tier with { Id = "t2", Title = "Two", Milestone = [new TierCondition("cargo_capacity", new Dictionary<string, string> { ["at_least"] = "999999" })] };
        var input = new TierInput(w with { ShipPowered = true }, rig.Config with { Tiers = [tier, next] }, null, null, new Dictionary<string, DateTimeOffset>());
        var plain = TierEngine.Evaluate(input);
        var with = ObjectiveGuide.Evaluate(input, new GameObjectives(17, 46, [O(("Install the Cast Torch 1/2", false, ""))]));
        Assert.Equal(plain.TierId, with.TierId);
        Assert.Contains(with.Goals, g => g.Item == "99221");
        Assert.Contains(with.Milestone, c => c.Condition.Check == "objective" && c.Truth == Truth.False && c.Detail.Contains("Cast Torch"));
    }

    private const string TorchSpots = """{"count":5,"spots":[{"section_id":7,"x":0,"y":-6,"level":1,"facing":"y-","quarter_turns":0},{"section_id":7,"x":-1,"y":0,"level":3,"facing":"up","quarter_turns":0},{"section_id":7,"x":3,"y":-1,"level":3,"facing":"up","quarter_turns":0},{"section_id":7,"x":3,"y":-1,"level":3,"facing":"up","quarter_turns":1},{"section_id":8,"x":3,"y":3,"level":3,"facing":"up","quarter_turns":0}]}""";

    private static (PilotRig Rig, FittingJob Job, BuildNeed Need) Torch(Func<int, GhostReply> install)
    {
        var rig = new PilotRig(null, null, "need").Ready();
        bool fitted = false;
        int calls = 0;
        rig.Ghost.Override("list_cargo", _ => Reply("""{"items":[{"item_id":55,"type_id":99221,"type_name":"Cast Torch","quantity":1}]}"""));
        rig.Ghost.Override("list_modules", _ => Reply("""{"modules":[{"module_id":1,"type_id":99221,"type_name":"Cast Torch","group_name":"Cast Torch","online":true,"placement":{"section_id":7,"x":-1,"y":-1,"level":3,"facing":"up","quarter_turns":0}}"""
            + (fitted ? """,{"module_id":2,"type_id":99221,"type_name":"Cast Torch","group_name":"Cast Torch","online":false}""" : "") + "]}"));
        rig.Ghost.Override("list_sections", _ => Reply("""{"sections":[{"section_id":7,"root":true}]}"""));
        rig.Ghost.Override("list_fit_spots", _ => No("not_an_interior_module"));
        rig.Ghost.Override("list_exterior_spots", _ => Reply(TorchSpots));
        rig.Ghost.Override("install_exterior_module", _ => { var r = install(calls++); if (r.Outcome != GhostOutcome.GameRefused) fitted = true; return r; });
        return (rig, new FittingJob(rig.Client, rig.Time), new BuildNeed("need", "ship", NeedKind.InstallModule, "Cast Torch", 99221, 1, null, null, ""));
    }

    [Fact]
    public async Task The_second_torch_goes_on_the_same_side_well_apart_and_a_pending_answer_is_not_repeated()
    {
        var (rig, job, need) = Torch(_ => Reply("""{"fitted":false,"pending":true}"""));
        using var _ = rig;
        var r = await rig.Drive(job.RunAsync(need, default), 0.5);
        Assert.Equal(JobOutcome.Done, r.Outcome);
        var call = Assert.Single(rig.Ghost.Calls, c => c.Command == "install_exterior_module").Arguments;
        Assert.Equal(("up", 3, -1, 0), ((string)call["facing"]!, (int)call["x"]!, (int)call["y"]!, (int)call["quarter_turns"]!));
    }

    [Theory]
    [InlineData("no_fit")]
    [InlineData("Blocked by another Section")]
    public async Task A_taken_spot_leads_to_the_next_one_and_the_job_ends(string reason)
    {
        var (rig, job, need) = Torch(i => i == 0 ? No(reason) : Reply("""{"fitted":true}"""));
        using var _ = rig;
        Assert.Equal(JobOutcome.Done, (await rig.Drive(job.RunAsync(need, default), 0.5)).Outcome);
        Assert.Equal(2, rig.Ghost.Calls.Count(c => c.Command == "install_exterior_module"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_hull_asks_the_user_once_and_takes_nothing_off_without_a_yes(bool yes)
    {
        var (rig, _, need) = Torch(_ => Reply("{}"));
        using var __ = rig;
        int asked = 0; bool off = false, fitted = false;
        const string Torch1 = """{"module_id":1,"type_id":99221,"type_name":"Cast Torch","online":true,"placement":{"section_id":7,"x":-1,"y":-1,"level":0,"facing":"up","quarter_turns":0}}""";
        const string Light = """,{"module_id":9,"type_id":5,"type_name":"Headlight","online":false,"placement":{"section_id":7,"x":5,"y":5,"level":0,"facing":"up","quarter_turns":0}}""";
        rig.Ghost.Override("list_modules", _ => Reply("{\"modules\":[" + Torch1 + (off ? "" : Light) + (fitted ? """,{"module_id":2,"type_id":99221,"type_name":"Cast Torch","online":false}""" : "") + "]}"));
        rig.Ghost.Override("uninstall_module", _ => { off = true; return Reply("""{"fitted":true,"pending":true}"""); });
        rig.Ghost.Override("install_exterior_module", _ => { if (!off) return No("Too many exterior Modules: at most 15"); fitted = true; return Reply("{}"); });
        var job = new FittingJob(rig.ClientWith(new StubBroker { Handler = _ => { asked++; return Task.FromResult(yes); } }), rig.Time);
        var r = await rig.Drive(job.RunAsync(need, default), 0.5);
        Assert.Equal(yes ? "installed" : "hull_full", r.Code);
        Assert.Equal(yes, off);
        if (!yes) await rig.Drive(job.RunAsync(need, default), 0.5);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void The_live_reply_is_read()
    {
        var o = ObjectiveReader.Parse(JsonDocument.Parse("""{"completed":17,"total":46,"objectives":[{"completed":false,"key":"cast_onboard_in_system","title":"Cast to a site in this system","tasks":[{"completed":true,"kind":"required","title":"Install the Torchlighter","value":""},{"completed":false,"kind":"info","title":"hint","value":""}]}]}""").RootElement);
        Assert.Equal((17, 46), (o.Done, o.Total));
        Assert.Single(Assert.Single(o.Open).Tasks);
    }
}
