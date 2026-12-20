using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec14;

/// <summary>Spec 14 acceptance criteria 1, 2, 4, 5, 6, 12 over FakeGhost.</summary>
public class ProductionJobTests
{
    private const int Floe = 97948, Organics = 96697, Water = 96717;

    private static (PilotRig Rig, ProductionJob Job) Make()
    {
        var rig = new PilotRig(null, null, "fuel");
        rig.Ghost.PowerUp();
        rig.Ghost.World.AddCargo(Floe, "Floe", 4, MaterialUnit.Units);
        var job = new ProductionJob(rig.Client, rig.Config, rig.Time, new ShipServices(rig.Client, rig.Config, rig.Time));
        return (rig, job);
    }

    private static PlanStep FloeStep() => new("fuel", 23, "Floe", 4, 4, FakeWorld.ProcessorId, new[] { new InputChoice(0, Floe, 4) },
        new[] { new RecipeOutput(Organics, 540, MaterialUnit.Kg), new RecipeOutput(Water, 1500, MaterialUnit.Kg) }, StepState.Ready, false, "test");

    [Fact]
    public async Task P14_AC1_happy_path_gives_done_with_the_produced_amounts_in_the_documented_order()
    {
        var (rig, job) = Make();
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(540, report.Produced[Organics], 3);
        Assert.Equal(1500, report.Produced[Water], 3);
        var order = rig.Ghost.Calls.Select(c => c.Command).Where(c => c is "list_recipes" or "preview_recipe" or "start_job" or "list_industry" or "collect_output").ToList();
        Assert.True(order.IndexOf("preview_recipe") < order.IndexOf("start_job"));
        Assert.True(order.IndexOf("start_job") < order.IndexOf("collect_output"));
        Assert.Equal(1, rig.Count("start_job"));
    }

    [Fact]
    public async Task P14_AC2_a_low_yield_on_the_planned_output_starts_nothing()
    {
        var (rig, job) = Make();
        rig.Ghost.World.YieldFactor[Organics] = 0.3;
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(JobOutcome.Refused, report.Outcome);
        Assert.Equal("low_yield", report.Code);
        Assert.Equal(0, rig.Count("start_job"));
    }

    [Fact]
    public async Task P14_AC2_a_low_yield_on_a_by_product_only_still_runs_and_is_reported()
    {
        var (rig, job) = Make();
        rig.Ghost.World.YieldFactor[Water] = 0.3;
        var step = FloeStep() with { ExpectedOutputs = new[] { new RecipeOutput(Organics, 540, MaterialUnit.Kg) } };
        var report = await rig.Drive(job.RunAsync(step, default), 1);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(0.3, report.OutputYields[Water], 3);
    }

    [Fact]
    public async Task P14_AC4_a_start_that_times_out_but_took_effect_is_verified_and_never_repeated()
    {
        var (rig, job) = Make();
        rig.Ghost.FailNext("start_job", GhostOutcome.Unknown, "timeout", effectHappens: true);
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(1, rig.Count("start_job"));
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.True(rig.Count("list_industry") >= 1);
    }

    [Fact]
    public async Task P14_AC5_a_start_that_times_out_without_effect_is_refused_not_started_after_one_call()
    {
        var (rig, job) = Make();
        rig.Ghost.FailNext("start_job", GhostOutcome.Unknown, "timeout", effectHappens: false);
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(1, rig.Count("start_job"));
        Assert.Equal(JobOutcome.Refused, report.Outcome);
        Assert.Equal("not_started", report.Code);
    }

    // live 2026-12-19: the game did it but answered too late, and the app stood still for two minutes after nearly every batch
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]      // still in the facility: asked once more
    public async Task A_collect_without_an_answer_is_settled_from_the_facility_and_the_cargo(bool happened, int asked)
    {
        var (rig, job) = Make();
        rig.Ghost.FailNext("collect_output", GhostOutcome.Unknown, "timeout", effectHappens: happened);
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(540, report.Produced[Organics], 3);
        Assert.Equal(asked, rig.Count("collect_output"));
    }

    [Fact]
    public async Task P14_AC12_empty_stacks_for_the_input_is_refused_quality_without_start_job()
    {
        var (rig, job) = Make();
        foreach (var i in rig.Ghost.World.Recipe(23)!.Inputs) i.Fits = _ => false;
        var report = await rig.Drive(job.RunAsync(FloeStep(), default), 1);
        Assert.Equal(JobOutcome.Refused, report.Outcome);
        Assert.Equal("quality", report.Code);
        Assert.Equal(0, rig.Count("start_job"));
    }

    [Fact]
    public async Task P14_AC6_a_full_hold_is_blocked_cargo_full_and_the_job_stays_ready_without_jettison()
    {
        var (rig, job) = Make();
        var started = job.RunAsync(FloeStep(), default);
        for (var i = 0; i < 300 && rig.Count("start_job") == 0; i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.2)); }
        var junk = (rig.Ghost.World.TotalFree() - 0.5) / rig.Ghost.World.DefaultKgVolume;
        rig.Ghost.World.AddCargo(1, "Junk", junk, MaterialUnit.Kg);
        var report = await rig.Drive(started, 1);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal("cargo_full", report.Code);
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "jettison_industry_items");
        var asked = rig.Count("collect_output");                                     // still full: not asked again, the game hangs on it
        Assert.Equal("cargo_full", (await rig.Drive(job.CollectAsync(FakeWorld.ProcessorId, default), 1)).Code);
        Assert.Equal(asked, rig.Count("collect_output"));
        rig.Ghost.World.TakeCargo(1, junk);
        var collected = await rig.Drive(job.CollectAsync(FakeWorld.ProcessorId, default), 1);
        Assert.Equal(JobOutcome.Done, collected.Outcome);
    }

    // live 2026-12-19: Girder took 625.7 kg Olivine where the plan had 557.4; the input is set by volume, so Auto never started the job
    [Theory]
    [InlineData(true, 625.7, 1, "")]
    [InlineData(true, 900.0, 0, "overdraw")]
    [InlineData(false, 625.7, 0, "overdraw")]
    public async Task A_volume_input_may_weigh_somewhat_more_than_planned(bool byVolume, double takes, int starts, string code)
    {
        var (rig, job) = Make();
        const int olivine = 96711, girder = 99446;
        rig.Ghost.World.AddCargo(olivine, "Olivine", 5000, MaterialUnit.Kg);
        string t = takes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        static GhostReply Reply(string json) => new(GhostOutcome.Ok, System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        rig.Ghost.Override("list_recipes", _ => Reply("{\"recipes\":[{\"recipe_id\":301,\"name\":\"Girder\",\"inputs_per_run\":[{\"index\":0,\"name\":\"rock\",\"per_run\":185.8," + (byVolume ? "\"per_run_m3\":0.06," : "")
            + "\"stacks\":[{\"item_id\":77,\"type_id\":96711,\"quantity\":5000}]}],\"outputs_per_run\":[{\"type_id\":99446,\"per_run\":3}]}]}"));
        rig.Ghost.Override("preview_recipe", _ => Reply("{\"runs\":3,\"inputs\":[{\"index\":0,\"name\":\"rock\",\"draws\":[{\"item_id\":77,\"takes\":" + t + "}]}],\"outputs\":[{\"type_id\":99446,\"quantity\":9,\"yield\":1.0}]}"));
        rig.Ghost.Override("start_job", _ => new(GhostOutcome.GameRefused, null, new GhostError("stop_here", "stop_here", ""), TimeSpan.Zero));
        var step = new PlanStep("fuel", 301, "Girder", 3, 3, FakeWorld.ProcessorId, new[] { new InputChoice(0, olivine, 557.4) },
            new[] { new RecipeOutput(girder, 9, MaterialUnit.Units) }, StepState.Ready, false, "test");
        var report = await rig.Drive(job.RunAsync(step, default), 1);
        Assert.Equal(starts, rig.Count("start_job"));
        if (code.Length > 0) Assert.Equal(code, report.Code);
    }
}
