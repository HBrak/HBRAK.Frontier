using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static HBRAK.Frontier.Tests.Support.GhostTestKit;

namespace HBRAK.Frontier.Tests.Spec06;

public class FakeGhostTests
{
    private const int Bitumen = 97938, Organics = 96697, Water = 96717, Salts = 97999, Floe = 97948;

    // ------------------------------------------------------------------ acceptance criteria

    [Fact]
    public async Task C06_1_FromSamplesVitalsHaveFuelAndCargoCapacity()
    {
        var (g, _) = Fake();
        var v = await g.Ok("get_vitals");
        Assert.Equal(499.4584, v.GetProperty("fuel").GetDouble(), 4);
        Assert.Equal(12.3, v.GetProperty("cargo_capacity").GetDouble(), 4);
    }

    [Fact]
    public async Task C06_2_BitumenRefineTakesOreAtOnceAndGivesOrganicsAndWaterAfterTwoSeconds()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);

        var started = await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        Assert.Equal(0, g.World.Total(Bitumen));                      // removed at once
        Assert.Equal(2, started.GetProperty("runs").GetInt32());

        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));

        Assert.Equal(996, g.World.Total(Organics), 6);
        Assert.Equal(192, g.World.Total(Water), 6);
    }

    [Fact]
    public async Task C06_3_OxidiserWithTwoMaterialsThatDoNotAddUpIsRefused()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Water, "Water", 600, MaterialUnit.Kg);
        g.World.AddCargo(Salts, "Salts", 600, MaterialUnit.Kg);

        var e = await g.Refused("start_job", ("recipe_id", 73), ("runs", 1));
        Assert.Equal("missing_input", e.Code);
        var p = await g.Refused("preview_recipe", ("recipe_id", 73), ("runs", 1));
        Assert.Equal("missing_input", p.Code);
        Assert.Empty(g.World.Jobs);
        Assert.Equal(600, g.World.Total(Water));                      // nothing was taken
    }

    [Fact]
    public async Task C06_3b_OxidiserWithOneMaterialThatCoversIsAccepted()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Water, "Water", 1125, MaterialUnit.Kg);
        await g.Ok("start_job", ("recipe_id", 73), ("runs", 1));
        Assert.Equal(0, g.World.Total(Water), 6);
    }

    [Fact]
    public async Task C06_4_CollectIntoTooFullHoldIsRefusedAndJobStaysReady()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        time.Advance(TimeSpan.FromSeconds(2));

        var junk = (g.World.TotalFree() - 0.5) / g.World.DefaultKgVolume;
        g.World.AddCargo(1, "Junk", junk, MaterialUnit.Kg);

        var e = await g.Refused("collect_output", ("module_id", FakeWorld.ProcessorId));
        Assert.Equal("refused", e.Code);
        Assert.Contains("DestinationFull", e.Message);

        var industry = await g.Ok("list_industry");
        var job = industry.GetProperty("modules").EnumerateArray().First(m => m.GetProperty("module_id").GetInt64() == FakeWorld.ProcessorId).GetProperty("job");
        Assert.Equal("ready", job.GetProperty("state").GetString());

        g.World.TakeCargo(1, junk);                                   // make room, now it works
        await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
    }

    [Fact]
    public async Task C06_5_StopMiningWithThreeSecondDelayLetsThirtyMoreOreArrive()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.StoppingDelay = TimeSpan.FromSeconds(3);
        var rock = g.World.AddRock(Bitumen, "Bitumen", 10);
        g.World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);

        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        time.Advance(TimeSpan.FromSeconds(5));
        await g.Ok("stop_mining", ("module_id", FakeWorld.LaserId));
        var atStop = (await g.Ok("list_cargo")).CargoOf(Bitumen);
        Assert.Equal(50, atStop, 6);

        var beam = await g.Ok("get_beam_state");
        Assert.True(beam.GetProperty("stopping").GetBoolean());

        time.Advance(TimeSpan.FromSeconds(3));
        var after = (await g.Ok("list_cargo")).CargoOf(Bitumen);
        Assert.Equal(30, after - atStop, 6);

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(after, (await g.Ok("list_cargo")).CargoOf(Bitumen), 6);   // nothing more once stopped
        Assert.False((await g.Ok("get_beam_state")).GetProperty("stopping").GetBoolean());
        Assert.False((await g.Ok("get_beam_state")).GetProperty("firing").GetBoolean());
    }

    [Fact]
    public async Task C06_6_FailNextWithEffectLeavesRunningJobAndReturnsTheFailure()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        g.FailNext("start_job", GhostOutcome.Unknown, "timeout", effectHappens: true);

        var r = await g.Call("start_job", ("recipe_id", 13), ("runs", 2));
        Assert.Equal(GhostOutcome.Unknown, r.Outcome);
        Assert.Equal("timeout", r.Error!.Code);
        Assert.Single(g.World.Jobs);

        var industry = await g.Ok("list_industry");
        var job = industry.GetProperty("modules").EnumerateArray().First(m => m.GetProperty("module_id").GetInt64() == FakeWorld.ProcessorId).GetProperty("job");
        Assert.Equal("running", job.GetProperty("state").GetString());
    }

    [Fact]
    public async Task C06_6b_FailNextWithoutEffectChangesNothingAndIsOneShot()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        g.FailNext("start_job", GhostOutcome.NoClient, "no_client");

        var r = await g.Call("start_job", ("recipe_id", 13), ("runs", 2));
        Assert.Equal(GhostOutcome.NoClient, r.Outcome);
        Assert.Empty(g.World.Jobs);
        Assert.Equal(2, g.World.Total(Bitumen));
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));      // the failure was used up
    }

    [Fact]
    public async Task C06_7_NothingHappensWhileTheClockStandsStill()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        g.DrainEvents();
        for (var i = 0; i < 5; i++) await g.Ok("list_industry");
        Assert.Empty(g.DrainEvents());
        var job = g.World.Jobs.Values.Single();
        Assert.False(job.Ready);
    }

    [Fact]
    public async Task C06_7b_TheSameScriptGivesTheSameCallsAndEvents()
    {
        async Task<(string Calls, string Events)> Script()
        {
            var (g, time) = Fake();
            g.PowerUp();
            g.World.AddCargo(Bitumen, "Bitumen", 4, MaterialUnit.Units);
            var rock = g.World.AddRock(Floe, "Floe", 3, ballId: 9223372036800000042L);
            g.World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
            await g.Call("start_job", ("recipe_id", 13), ("runs", 2));
            await g.Call("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
            time.Advance(TimeSpan.FromSeconds(2));
            await g.Call("stop_mining", ("module_id", FakeWorld.LaserId));
            time.Advance(TimeSpan.FromSeconds(3));
            var collected = await g.Call("collect_output", ("module_id", FakeWorld.ProcessorId));
            var cargo = await g.Call("list_cargo");
            var events = g.DrainEvents();
            var calls = string.Join("|", g.Calls.Select(c => c.Command + c.Arguments.ToJsonString())) + collected.Result + cargo.Result;
            return (calls, string.Join("|", events.Select(e => e.Name + e.ReceivedAt.ToString("O") + e.Payload.GetRawText())));
        }

        var a = await Script();
        var b = await Script();
        Assert.Equal(a, b);
        Assert.Contains("industry_job_ready", a.Events);
    }

    // ------------------------------------------------------------------ simulated behaviour

    [Fact]
    public async Task Power_OffTakesEveryModuleWithASwitchOffline_AndModuleOnlineNeedsPower()
    {
        var (g, _) = Fake();
        var e = await g.Refused("set_module_online", ("module_id", FakeWorld.ProcessorId), ("online", true));
        Assert.Equal("ship_powered_off", e.Code);

        await g.Ok("set_ship_power", ("on", true));
        await g.Ok("set_module_online", ("module_id", FakeWorld.ProcessorId), ("online", true));
        Assert.True((await g.Ok("list_abilities")).GetProperty("ship_powered").GetBoolean());
        Assert.True(g.World.Module(FakeWorld.ProcessorId)!.Online);

        await g.Ok("set_ship_power", ("on", false));
        Assert.All(g.World.Modules.Where(m => m.HasPowerSwitch), m => Assert.False(m.Online));
        var modules = await g.Ok("list_modules");
        Assert.All(modules.GetProperty("modules").EnumerateArray().Where(m => m.GetProperty("power_switch").GetBoolean()), m => Assert.False(m.GetProperty("online").GetBoolean()));
        Assert.False((await g.Ok("list_abilities")).GetProperty("ship_powered").GetBoolean());
    }

    [Fact]
    public async Task Preview_RefusesOfflineUnknownRecipeAndMissingInput_AndHasTheDocumentedShape()
    {
        var (g, _) = Fake();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        Assert.Equal("offline", (await g.Refused("preview_recipe", ("recipe_id", 13), ("runs", 1))).Code);   // power off
        g.World.Power = true;
        Assert.Equal("offline", (await g.Refused("preview_recipe", ("recipe_id", 13), ("runs", 1))).Code);   // facility off
        g.PowerUp();
        Assert.Equal("unknown_recipe", (await g.Refused("preview_recipe", ("recipe_id", 999999), ("runs", 1))).Code);
        Assert.Equal("missing_input", (await g.Refused("preview_recipe", ("recipe_id", 13), ("runs", 3))).Code);

        var p = await g.Ok("preview_recipe", ("recipe_id", 13), ("runs", 2));
        Assert.Equal(2, p.GetProperty("runs").GetInt32());
        Assert.Equal(25, p.GetProperty("max_runs").GetInt32());
        Assert.Equal(2, p.GetProperty("seconds").GetDouble(), 6);
        var input = p.GetProperty("inputs").EnumerateArray().Single();
        var draw = input.GetProperty("draws").EnumerateArray().Single();
        Assert.Equal(2, draw.GetProperty("takes").GetDouble());
        Assert.Equal(2, draw.GetProperty("holds").GetDouble());
        Assert.True(draw.TryGetProperty("item_id", out _));
        var organics = p.GetProperty("outputs").EnumerateArray().First(o => o.GetProperty("type_id").GetInt32() == Organics);
        Assert.Equal(996, organics.GetProperty("quantity").GetDouble(), 6);
        Assert.Equal(1, organics.GetProperty("yield").GetDouble(), 6);
        Assert.Equal(JsonValueKind.Array, p.GetProperty("skipped_outputs").ValueKind);
        Assert.Equal(2, g.World.Total(Bitumen));                      // preview writes nothing
    }

    [Fact]
    public async Task StartJob_IsBusyWhileRunning_RunsZeroMeansAllCoveredForRefineAndOneForPrint()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 5, MaterialUnit.Units);
        var started = await g.Ok("start_job", ("recipe_id", 13), ("runs", 0));
        Assert.Equal(5, started.GetProperty("runs").GetInt32());
        g.World.AddCargo(Bitumen, null, 1, MaterialUnit.Units);
        Assert.Equal("busy", (await g.Refused("start_job", ("recipe_id", 13), ("runs", 1))).Code);

        g.World.AddCargo(Water, "Water", 5000, MaterialUnit.Kg);
        var printed = await g.Ok("start_job", ("recipe_id", 73), ("runs", 0));
        Assert.Equal(1, printed.GetProperty("runs").GetInt32());
    }

    [Fact]
    public async Task JobReadyRaisesIndustryJobReadyExactlyOnceWithTheDocumentedPayload()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(g.DrainEvents(), e => e.Name == "industry_job_ready");
        time.Advance(TimeSpan.FromSeconds(1));
        await g.Ok("list_industry");
        await g.Ok("list_industry");
        time.Advance(TimeSpan.FromSeconds(10));
        var ready = g.DrainEvents().Where(e => e.Name == "industry_job_ready").ToList();
        var e = Assert.Single(ready);
        foreach (var field in new[] { "job_id", "module_id", "runs", "runs_made", "ended_early" }) Assert.True(e.Payload.TryGetProperty(field, out _), field);
        Assert.Equal(2, e.Payload.GetProperty("runs_made").GetInt32());
        Assert.False(e.Payload.GetProperty("ended_early").GetBoolean());
    }

    [Fact]
    public async Task CollectOutput_RefusesNotFinishedAndNothingMade()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        Assert.Equal("not_finished", (await g.Refused("collect_output", ("module_id", FakeWorld.ProcessorId))).Code);

        time.Advance(TimeSpan.FromSeconds(0.5));
        await g.Ok("stop_job", ("module_id", FakeWorld.ProcessorId), ("now", true));   // nothing completed yet
        time.Advance(TimeSpan.FromSeconds(0.001));
        Assert.Equal("nothing_made", (await g.Refused("collect_output", ("module_id", FakeWorld.ProcessorId))).Code);
    }

    [Fact]
    public async Task StopJob_EndsAfterCurrentRunAndCollectReturnsTheUnusedInputs()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 4, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 4));
        time.Advance(TimeSpan.FromSeconds(1.5));                     // run 1 done, run 2 in progress
        await g.Ok("stop_job", ("module_id", FakeWorld.ProcessorId));
        Assert.Equal("not_finished", (await g.Refused("collect_output", ("module_id", FakeWorld.ProcessorId))).Code);
        time.Advance(TimeSpan.FromSeconds(0.5));                     // run 2 completes at t=2

        var collected = await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
        Assert.True(collected.GetProperty("collected").GetBoolean());                   // live shape: no runs_made here (the industry_job_ready event has it)
        Assert.Equal(2 * 498, collected.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("type_id").GetInt32() == Organics).Sum(i => i.GetProperty("quantity").GetDouble()), 6);
        var returned = collected.GetProperty("returned").EnumerateArray().Single();
        Assert.Equal(Bitumen, returned.GetProperty("type_id").GetInt32());
        Assert.Equal(2, returned.GetProperty("quantity").GetDouble(), 6);
        Assert.Equal(2, g.World.Total(Bitumen), 6);
        Assert.Equal(996, g.World.Total(Organics), 6);
    }

    [Fact]
    public async Task StopJobNow_EndedEarlyIsSetOnTheReadyEvent()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 4, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 4));
        time.Advance(TimeSpan.FromSeconds(2.5));
        await g.Ok("stop_job", ("module_id", FakeWorld.ProcessorId), ("now", true));
        var e = g.DrainEvents().Single(x => x.Name == "industry_job_ready");
        Assert.True(e.Payload.GetProperty("ended_early").GetBoolean());
        Assert.Equal(2, e.Payload.GetProperty("runs_made").GetInt32());
    }

    [Fact]
    public async Task Refuel_MovesFuelUpToTankRoom_AndRefusesFullNotFuelAndOtherFuel()
    {
        var (g, _) = Fake();
        Assert.Equal("tank_full", (await g.Refused("refuel")).Code);

        g.World.Fuel = 100;
        g.World.AddCargo(FakeWorld.DFuelTypeId, "D-Fuel", 1000, MaterialUnit.Kg);
        await g.Ok("refuel");
        Assert.Equal(g.World.TankCapacity, g.World.Fuel, 6);
        Assert.Equal(1000 - (g.World.TankCapacity - 100), g.World.Total(FakeWorld.DFuelTypeId), 6);

        g.World.Fuel = 400;
        await g.Ok("refuel", ("quantity", 10.0));
        Assert.Equal(410, g.World.Fuel, 6);

        var lens = g.World.Cargo.First(s => s.TypeId == FakeWorld.ChippedLensTypeId);
        Assert.Equal("not_fuel", (await g.Refused("refuel", ("item_id", lens.ItemId))).Code);

        g.World.TankFuelTypeId = 12345;                                // the tank runs on something else
        Assert.Equal("other_fuel", (await g.Refused("refuel")).Code);
    }

    [Fact]
    public async Task Refuel_WithoutAnyFuelInCargoIsNotFuel()
    {
        var (g, _) = Fake();
        g.World.Fuel = 100;
        Assert.Equal("not_fuel", (await g.Refused("refuel")).Code);
    }

    [Fact]
    public async Task StartMining_RefusesOfflineUnknownObjectNotMineableAndNotFiring()
    {
        var (g, _) = Fake();
        var rock = g.World.AddRock(Bitumen, "Bitumen", 1);
        g.World.Ships.Add(new FakeShipObject { BallId = 9223372036800000999L });
        Assert.Equal("offline", (await g.Refused("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()))).Code);
        g.PowerUp();
        Assert.Equal("unknown_object", (await g.Refused("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", "9223372036800000777"))).Code);
        Assert.Equal("not_mineable", (await g.Refused("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", "9223372036800000999"))).Code);
        Assert.Equal("not_firing", (await g.Refused("stop_mining", ("module_id", FakeWorld.LaserId))).Code);
    }

    [Fact]
    public async Task StartMining_WithoutChargeRaisesBeamFailedNoChargesAndGivesNoOre()
    {
        var (g, time) = Fake();
        g.PowerUp();
        var rock = g.World.AddRock(Bitumen, "Bitumen", 10);
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        time.Advance(TimeSpan.FromSeconds(10));
        var failed = g.DrainEvents().Single(e => e.Name == "beam_failed");
        Assert.Equal("NoCharges", failed.Payload.GetProperty("reason").GetString());
        Assert.Equal(0, (await g.Ok("list_cargo")).CargoOf(Bitumen));
        var beam = await g.Ok("get_beam_state");
        Assert.False(beam.GetProperty("firing").GetBoolean());
        Assert.Single(beam.GetProperty("failures").EnumerateArray());
    }

    [Fact]
    public async Task GetBeamState_HasTheDocumentedFieldsAndTracksTheTarget()
    {
        var (g, _) = Fake();
        g.PowerUp();
        var rock = g.World.AddRock(Bitumen, "Bitumen", 1);
        g.World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        var b = await g.Ok("get_beam_state");
        foreach (var f in new[] { "firing", "range", "hitting", "hit_ball_id", "stopping", "failures", "last_seq" }) Assert.True(b.TryGetProperty(f, out _), f);
        Assert.True(b.GetProperty("firing").GetBoolean());
        Assert.Equal(rock.BallId.ToString(), b.GetProperty("hit_ball_id").GetString());   // ids above 2^53 are strings
    }

    [Fact]
    public async Task ListChargesAndLoadChargeWorkFromCargo()
    {
        var (g, _) = Fake();
        var before = await g.Ok("list_charges", ("module_id", FakeWorld.LaserId));
        Assert.Equal(JsonValueKind.Null, before.GetProperty("charge").ValueKind);
        Assert.Single(before.GetProperty("available").EnumerateArray());   // the Chipped Lens in cargo

        await g.Ok("load_charge", ("module_id", FakeWorld.LaserId), ("type_id", FakeWorld.ChippedLensTypeId));
        Assert.Equal(0, g.World.Total(FakeWorld.ChippedLensTypeId));
        var after = await g.Ok("list_charges", ("module_id", FakeWorld.LaserId));
        Assert.Equal(FakeWorld.ChippedLensTypeId, after.GetProperty("charge").GetProperty("type_id").GetInt32());
        Assert.Equal("missing_item", (await g.Refused("load_charge", ("module_id", FakeWorld.LaserId), ("type_id", FakeWorld.ChippedLensTypeId))).Code);
        Assert.Equal("unknown_module", (await g.Refused("load_charge", ("module_id", 5), ("type_id", FakeWorld.ChippedLensTypeId))).Code);
    }

    [Fact]
    public async Task ListNearbyListsRocksAndShipsWithTheDocumentedFields()
    {
        var (g, _) = Fake();
        g.World.AddRock(Bitumen, "Bitumen", 1);
        g.World.Ships.Add(new FakeShipObject { BallId = 9223372036800000999L });
        var nearby = await g.Ok("list_nearby");
        var objects = nearby.GetProperty("objects").EnumerateArray().ToList();
        Assert.Equal(2, objects.Count);
        foreach (var o in objects)
            foreach (var f in new[] { "ball_id", "type_id", "type_name", "category_id", "distance" }) Assert.True(o.TryGetProperty(f, out _), f);
    }

    [Fact]
    public async Task ListCargoReflectsTheWorld_AndStackVolumeIsTheStackTotal()
    {
        var (g, _) = Fake();
        g.World.AddCargo(Organics, "Organics", 1000, MaterialUnit.Kg);
        var cargo = await g.Ok("list_cargo");
        var item = cargo.GetProperty("items").EnumerateArray().First(i => i.GetProperty("type_id").GetInt32() == Organics);
        Assert.Equal("kg", item.GetProperty("unit").GetString());
        Assert.Equal(1.0, item.GetProperty("volume").GetDouble(), 6);   // 1000 kg x 0.001
        var container = cargo.GetProperty("containers").EnumerateArray().Single();
        Assert.Equal(12.3, container.GetProperty("capacity").GetDouble(), 6);
        Assert.Equal(3.0, container.GetProperty("used").GetDouble(), 6);   // lens 2.0 + organics 1.0
        Assert.Equal(9.3, container.GetProperty("free").GetDouble(), 6);
    }

    [Fact]
    public async Task ListIndustryAndRecipesReflectTheSamplesAndTheFacilities()
    {
        var (g, _) = Fake();
        var industry = await g.Ok("list_industry");
        Assert.Equal(2, industry.GetProperty("modules").GetArrayLength());
        var processor = await g.Ok("list_recipes", ("module_id", FakeWorld.ProcessorId));
        var printer = await g.Ok("list_recipes", ("module_id", FakeWorld.PrinterId));
        Assert.Equal(24, processor.GetProperty("recipes").GetArrayLength());
        Assert.Equal(75, printer.GetProperty("recipes").GetArrayLength());
    }

    [Fact]
    public async Task ShowInfoReturnsTheSampleOrRefusesUnknownTypes()
    {
        var (g, _) = Fake();
        var bitumen = await g.Ok("show_info", ("type_id", Bitumen));
        Assert.Equal("Bitumen", bitumen.GetProperty("title").GetString());
        Assert.Equal("unknown_type", (await g.Refused("show_info", ("type_id", 1))).Code);
    }

    [Fact]
    public async Task Control_GrantsOneHolder_AndTestsCanRevoke()
    {
        var (g, _) = Fake();
        Assert.Equal(GhostOutcome.Ok, (await g.ControlAsync(ControlVerb.Claim, "a", default)).Outcome);
        Assert.Equal(GhostOutcome.GameRefused, (await g.ControlAsync(ControlVerb.Claim, "b", default)).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await g.ControlAsync(ControlVerb.Renew, "a", default)).Outcome);
        Assert.Equal("a", g.ControlHolder);

        g.RevokeControl();
        Assert.Equal(GhostOutcome.GameRefused, (await g.ControlAsync(ControlVerb.Renew, "a", default)).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await g.ControlAsync(ControlVerb.Claim, "b", default)).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await g.ControlAsync(ControlVerb.Release, "b", default)).Outcome);
        Assert.Null(g.ControlHolder);
        Assert.Equal(6, g.ControlCalls.Count);
    }

    [Fact]
    public async Task Catalog_IsGeneratedFromTheTableAndContainsEveryCommandTheFakeSimulates()
    {
        var (g, _) = Fake();
        g.CatalogCommands.Add(new CatalogEntry("extra_command", "ship", "act"));
        var reply = await g.CatalogAsync(default);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var commands = reply.Result!.Value.GetProperty("commands").EnumerateArray().ToList();
        var names = commands.Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("extra_command", names);
        Assert.Contains("start_job", names);
        foreach (var c in commands)
            foreach (var f in new[] { "name", "scope", "effect", "input_schema" }) Assert.True(c.TryGetProperty(f, out _), f);
    }

    [Fact]
    public async Task UnknownCommandIsBadRequestFakeUnsupported_AndOverrideCanAddIt()
    {
        var (g, _) = Fake();
        var r = await g.Call("warp_to");
        Assert.Equal(GhostOutcome.BadRequest, r.Outcome);
        Assert.Equal("fake_unsupported", r.Error!.Code);

        g.Override("warp_to", req => new GhostReply(GhostOutcome.Ok, JsonSerializer.SerializeToElement(new { done = true }), null, TimeSpan.Zero));
        Assert.Equal(GhostOutcome.Ok, (await g.Call("warp_to")).Outcome);
        g.Override("get_vitals", _ => null);                           // null = default behaviour
        Assert.Equal(GhostOutcome.Ok, (await g.Call("get_vitals")).Outcome);
        Assert.Equal(3, g.Calls.Count);
    }

    [Fact]
    public async Task RaiseDeliversEventsToTheConsumer()
    {
        var (g, _) = Fake();
        g.Raise("fuel_low", new { fuel = 10 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seen = new List<GhostEvent>();
        await foreach (var e in g.EventsAsync(cts.Token))
        {
            seen.Add(e);
            if (e.Name == "fuel_low") break;
        }
        Assert.Equal("$connected", seen[0].Name);
        Assert.Equal(10, seen[^1].Payload.GetProperty("fuel").GetInt32());
    }

    [Fact]
    public async Task YieldFactorScalesJobOutputsAndZeroSkipsThem()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.YieldFactor[Organics] = 0.5;
        g.World.YieldFactor[Water] = 0;
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        var started = await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        var skipped = started.GetProperty("skipped_outputs").EnumerateArray().Select(s => s.GetProperty("type_id").GetInt32()).ToList();
        Assert.Contains(Water, skipped);
        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
        Assert.Equal(498, g.World.Total(Organics), 6);
        Assert.Equal(0, g.World.Total(Water));
    }

    [Fact]
    public async Task CargoMayBeSplitOverStacks()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.MaxStackSize = 500;
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
        var cargo = await g.Ok("list_cargo");
        var organicsStacks = cargo.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("type_id").GetInt32() == Organics).ToList();
        Assert.Equal(2, organicsStacks.Count);
        Assert.Equal(996, cargo.CargoOf(Organics), 6);
    }

    [Fact]
    public async Task EveryCallIsRecordedInOrder()
    {
        var (g, _) = Fake();
        await g.Ok("get_vitals");
        await g.Call("nope");
        Assert.Equal(new[] { "get_vitals", "nope" }, g.Calls.Select(c => c.Command));
    }
}
