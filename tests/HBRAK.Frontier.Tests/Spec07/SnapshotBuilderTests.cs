using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec07;

public class SnapshotBuilderTests : IDisposable
{
    private readonly WorldRig rig = new();
    public void Dispose() => rig.Dispose();

    private static GhostReply Reply(JsonNode n) => new(GhostOutcome.Ok, JsonSerializer.SerializeToElement(n), null, TimeSpan.Zero);
    private static JsonObject Sample(string name) => JsonNode.Parse(Samples.Load(name).GetRawText())!.AsObject();

    // ------------------------------------------------------------------ criterion 1: from the samples

    [Fact]
    public async Task C07_1_SamplesGiveTheDocumentedSnapshot()
    {
        var s = await rig.Snapshot();
        Assert.Equal(499.4584, s.Vitals.Fuel!.Value, 4);
        Assert.Equal(499.4584, s.Vitals.FuelCapacity!.Value, 4);
        Assert.Equal(0, s.Vitals.FuelOffline);
        var c = Assert.Single(s.Containers);
        Assert.Equal(10.3, c.Free, 3);
        Assert.Equal(12.3, c.Capacity, 3);
        Assert.False(c.Dedicated);
        Assert.Equal(14, s.Modules.Count);
        Assert.Equal(2, s.Facilities.Count);
        Assert.All(s.Facilities, f => Assert.False(f.Online));
        Assert.All(s.Facilities, f => Assert.Null(f.Job));
        Assert.False(s.ShipPowered);
        Assert.True(s.Vitals.InStartCloud);
        Assert.True(s.Vitals.WarpScrambled);
        Assert.False(s.Vitals.Docked);
        Assert.Null(s.CanCast);
        var sec = Assert.Single(s.Sections);
        Assert.Equal(4, sec.FreeConnectors);
        Assert.True(sec.Root);
        Assert.Equal("Exclave General Root 04", sec.TypeName);
        Assert.Equal(99, s.Recipes.Count);
        Assert.Equal(4, s.Recipes.Single(r => r.RecipeId == 73).Inputs.Single().QualifyingTypeIds.Count);
        Assert.Equal("ship", s.AssemblyRole);
        Assert.Empty(s.OtherAssemblies);
    }

    [Fact]
    public async Task C07_Mapping_ShipStateModulesCargoAndNames()
    {
        var s = await rig.Snapshot();
        Assert.Equal(1000000480253L, s.Ship.ShipItemId);
        Assert.Equal(30000001, s.Ship.SolarSystemId);
        Assert.True(s.Ship.InSpace);
        Assert.False(s.Ship.Berthed);
        Assert.Equal(new Vec3(1000, 2000, 3000), s.Ship.Position);
        Assert.Equal(0, s.Ship.MaxSpeed);
        var laser = s.Modules.Single(m => m.Name == "Cutting Laser");
        Assert.Equal("Extractor", laser.Group);
        Assert.False(laser.Online);
        Assert.True(laser.HasPowerSwitch);
        Assert.Null(laser.Charge);
        Assert.False(s.Modules.Single(m => m.Name == "Cargo Blister").HasPowerSwitch);
        var lens = Assert.Single(s.Cargo);
        Assert.Equal("Chipped Lens", lens.Name);
        Assert.Equal(MaterialUnit.Units, lens.Unit);
        Assert.Equal(1, lens.Quantity);
        Assert.Equal(2.0, lens.Volume);
        Assert.Equal(1000000480270L, lens.ItemId);
        Assert.Equal("Bitumen", s.TypeNames[Bitumen]);
        Assert.Equal("Chipped Lens", s.TypeNames[99294]);
        Assert.Equal("Cutting Laser", s.TypeNames[95317]);
        Assert.Equal(2.0, s.VolumePerUnit[99294]);
    }

    private const int Bitumen = 97938;

    [Fact]
    public async Task C07_Mapping_RecipesCarryInputsOutputsAndUnits()
    {
        var s = await rig.Snapshot();
        var bitumen = s.Recipes.Single(r => r.RecipeId == 13);
        Assert.Equal(RecipeKind.Refine, bitumen.Kind);
        Assert.Equal(25, bitumen.MaxRuns);
        Assert.Equal(1.0, bitumen.RunSeconds);
        Assert.Equal(new[] { TestWorld.ProcessorId }, bitumen.FacilityIds);
        var input = Assert.Single(bitumen.Inputs);
        Assert.Equal(Bitumen, input.TypeId);
        Assert.Equal(MaterialUnit.Units, input.Unit);
        Assert.Equal(7, bitumen.Outputs.Count);
        Assert.Equal(498, bitumen.Outputs.Single(o => o.TypeId == 96697).PerRun);
        Assert.Equal(MaterialUnit.Kg, bitumen.Outputs[0].Unit);
        var oxidiser = s.Recipes.Single(r => r.RecipeId == 73);
        Assert.Equal(RecipeKind.Print, oxidiser.Kind);
        Assert.Null(oxidiser.Inputs[0].TypeId);
        Assert.Equal(MaterialUnit.Kg, oxidiser.Inputs[0].Unit);
        Assert.Equal(1125, oxidiser.Inputs[0].PerRun);
    }

    // ------------------------------------------------------------------ 2: per-run m3

    [Fact]
    public async Task C07_2_Recipe69KeepsItsPerRunM3()
    {
        var s = await rig.Snapshot();
        var input = s.Recipes.Single(r => r.RecipeId == 69).Inputs.First(i => i.PerRunM3 != null);
        Assert.Equal(0.17047, input.PerRunM3!.Value, 6);
    }

    [Fact]
    public async Task C07_2_RecipesWithoutPerRunM3GiveNull()
    {
        var s = await rig.Snapshot();
        Assert.Null(s.Recipes.Single(r => r.RecipeId == 13).Inputs[0].PerRunM3);
    }

    // ------------------------------------------------------------------ 3: drift

    [Fact]
    public async Task C07_3_RemovingFuelFromVitalsIsADriftFailureNamingCommandAndField()
    {
        rig.Ghost.Override("get_vitals", _ => { var o = Sample("get_vitals"); o.Remove("fuel"); return Reply(o); });
        var r = await rig.Drive(rig.NewBuilder().BuildAsync(default));
        Assert.Null(r.Snapshot);
        Assert.NotNull(r.Failure);
        Assert.True(r.Failure!.IsDrift);
        Assert.Contains("get_vitals", r.Failure.Message);
        Assert.Contains("fuel", r.Failure.Message);
    }

    [Fact]
    public async Task C07_3_AWrongTypeIsDriftToo()
    {
        rig.Ghost.Override("get_vitals", _ => { var o = Sample("get_vitals"); o["fuel"] = "plenty"; return Reply(o); });
        var r = await rig.Drive(rig.NewBuilder().BuildAsync(default));
        Assert.Null(r.Snapshot);
        Assert.True(r.Failure!.IsDrift);
    }

    [Fact]
    public async Task C07_3_AnUnknownExtraFieldChangesNothing()
    {
        var plain = await rig.Snapshot();
        rig.Ghost.Override("get_vitals", _ => { var o = Sample("get_vitals"); o["brand_new_field"] = new JsonObject { ["x"] = 1 }; return Reply(o); });
        rig.Ghost.Override("list_cargo", _ =>
        {
            var o = Sample("list_cargo");
            o["extra"] = 5;
            o["items"]![0]!["extra_item_field"] = true;
            return Reply(o);
        });
        var withExtra = await rig.Snapshot();
        Assert.Equal(plain.Vitals, withExtra.Vitals);
        Assert.Equal(plain.Modules.Count, withExtra.Modules.Count);
        Assert.Equal(plain.Recipes.Count, withExtra.Recipes.Count);
        Assert.Equal(plain.Warnings, withExtra.Warnings);
    }

    // ------------------------------------------------------------------ 4: unstable jobs

    [Fact]
    public async Task C07_4_AJobFinishingBetweenTheTwoIndustryReadsCausesASecondRound()
    {
        var g = rig.Ghost;
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        var cargoReads = 0;
        g.Override("list_cargo", _ =>
        {
            if (Interlocked.Increment(ref cargoReads) == 1) rig.Time.Advance(TimeSpan.FromSeconds(5));   // the job ends between the two list_industry reads
            return null;
        });
        var before = g.Calls.Count;
        var s = await rig.Snapshot();
        var industryReads = g.Calls.Skip(before).Count(c => c.Command == "list_industry");
        Assert.Equal(4, industryReads);
        var facility = s.Facilities.Single(f => f.ModuleId == TestWorld.ProcessorId);
        Assert.Equal(FacilityJobState.Ready, facility.Job!.State);
        Assert.Equal(13, facility.Job.RecipeId);
        Assert.DoesNotContain("unstable_jobs", s.Warnings);
    }

    [Fact]
    public async Task C07_4_JobsThatNeverSettleGiveTheUnstableJobsWarningAfterThreeRounds()
    {
        var flip = 0;
        rig.Ghost.Override("list_industry", _ =>
        {
            var o = Sample("list_industry");
            if (Interlocked.Increment(ref flip) % 2 == 0)
                o["modules"]![0]!["job"] = new JsonObject { ["job_id"] = flip, ["recipe_id"] = 13, ["state"] = "running", ["runs"] = 2, ["runs_done"] = 0, ["seconds_left"] = 5.0 };
            return Reply(o);
        });
        var s = await rig.Snapshot();
        Assert.Contains("unstable_jobs", s.Warnings);
        Assert.InRange(rig.Ghost.Calls.Count(c => c.Command == "list_industry"), 6, 8);   // at most three repeats of the two-read round
    }

    [Theory]
    [InlineData("Running", FacilityJobState.Running)]
    [InlineData("READY", FacilityJobState.Ready)]
    [InlineData("completing", FacilityJobState.Completing)]
    [InlineData("paused", FacilityJobState.Paused)]
    [InlineData("discontinuing", FacilityJobState.Discontinuing)]
    [InlineData("something odd", FacilityJobState.Unknown)]
    public async Task C07_Mapping_JobStatesMapCaseInsensitively(string text, FacilityJobState expected)
    {
        rig.Ghost.Override("list_industry", _ =>
        {
            var o = Sample("list_industry");
            o["modules"]![0]!["job"] = new JsonObject { ["job_id"] = 5, ["recipe"] = 13, ["state"] = text, ["runs"] = 2, ["runs_done"] = 1, ["seconds_left"] = 1.5 };
            return Reply(o);
        });
        var job = (await rig.Snapshot()).Facilities.Single(f => f.ModuleId == TestWorld.ProcessorId).Job!;
        Assert.Equal(expected, job.State);
        Assert.Equal(5, job.JobId);
        Assert.Equal(13, job.RecipeId);
        Assert.Equal(2, job.Runs);
        Assert.Equal(1, job.RunsDone);
        Assert.Equal(1.5, job.SecondsLeft);
    }

    [Fact]
    public async Task C07_Mapping_AJobRecipeMayBeAnObjectAndAnUnknownRecipeGivesNullAndAWarning()
    {
        rig.Ghost.Override("list_industry", _ =>
        {
            var o = Sample("list_industry");
            o["modules"]![0]!["job"] = new JsonObject { ["recipe"] = new JsonObject { ["recipe_id"] = 13 }, ["state"] = "running" };
            o["modules"]![1]!["job"] = new JsonObject { ["recipe_id"] = 424242, ["state"] = "running" };
            return Reply(o);
        });
        var s = await rig.Snapshot();
        var a = s.Facilities.Single(f => f.ModuleId == TestWorld.ProcessorId).Job!;
        var b = s.Facilities.Single(f => f.ModuleId == TestWorld.PrinterId).Job!;
        Assert.Equal(13, a.RecipeId);
        Assert.Null(a.JobId);
        Assert.Null(a.Runs);
        Assert.Null(b.RecipeId);
        Assert.NotEmpty(s.Warnings);
    }

    // ------------------------------------------------------------------ 5: volumes

    private void Cargo100Kg(double stackVolume, double used)
    {
        rig.Ghost.Override("list_cargo", _ => Reply(new JsonObject
        {
            ["containers"] = new JsonArray(new JsonObject { ["capacity"] = 12.3, ["container_id"] = 1000000480266L, ["dedicated"] = false, ["free"] = 12.3 - used, ["name"] = "Hold", ["used"] = used }),
            ["items"] = new JsonArray(new JsonObject
            {
                ["container_id"] = 1000000480266L, ["is_fuel"] = false, ["item_id"] = 77L, ["quantity"] = 100, ["type_id"] = 96697, ["type_name"] = "Organics", ["unit"] = "kg", ["volume"] = stackVolume
            })
        }));
    }

    [Fact]
    public async Task C07_5_HundredKgWithVolumePointTwoAndUsedPointTwoTeachesPointZeroZeroTwo()
    {
        Cargo100Kg(0.2, 0.2);
        var s = await rig.Snapshot();
        Assert.Equal(0.002, rig.Volumes.PerUnit[96697], 9);
        Assert.Equal(0.002, s.VolumePerUnit[96697], 9);
        Assert.Equal(0.2, s.Cargo.Single().Volume, 9);
    }

    [Fact]
    public async Task C07_5_VolumePointZeroZeroTwoWithUsedPointTwoIsPerUnitAndTheStackVolumeIsConverted()
    {
        Cargo100Kg(0.002, 0.2);
        var s = await rig.Snapshot();
        Assert.Equal(0.002, rig.Volumes.PerUnit[96697], 9);
        Assert.Equal(0.2, s.Cargo.Single().Volume, 9);
    }

    [Fact]
    public async Task C07_5_NeitherMatchingLearnsNothingAndWarnsVolumeMismatch()
    {
        Cargo100Kg(5.0, 0.2);
        var s = await rig.Snapshot();
        Assert.False(rig.Volumes.PerUnit.ContainsKey(96697));
        Assert.Contains("volume_mismatch", s.Warnings);
    }

    [Fact]
    public async Task C07_5_LearnedVolumesAreSavedAndReusedByANewBook()
    {
        Cargo100Kg(0.2, 0.2);
        await rig.Snapshot();
        var reopened = new FileVolumeBook(rig.Dir.File("volumes.json"));
        Assert.Equal(0.002, reopened.PerUnit[96697], 9);
    }

    [Fact]
    public async Task C07_5_APerUnitValueMoreThanFivePercentDifferentReplacesTheOldOneWithAWarning()
    {
        Cargo100Kg(0.2, 0.2);
        await rig.Snapshot();
        Cargo100Kg(0.3, 0.3);
        var s = await rig.Snapshot();
        Assert.Equal(0.003, rig.Volumes.PerUnit[96697], 9);
        Assert.NotEmpty(s.Warnings);
    }

    // ------------------------------------------------------------------ 6: plausibility

    private void FuelSequence(params double[] values)
    {
        var i = 0;
        rig.Ghost.Override("get_vitals", _ =>
        {
            var o = Sample("get_vitals");
            o["fuel"] = values[Math.Min(Interlocked.Increment(ref i) - 1, values.Length - 1)];
            return Reply(o);
        });
    }

    [Fact]
    public async Task C07_6_FuelFourNinetyNineToTwelveAndBackIsReadAgainAndTheSecondValueWins()
    {
        FuelSequence(499, 12, 499);
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);                                        // 499 (the sample world has capacity 499.4584)
        var second = await rig.Snapshot(builder);                           // reads 12, re-reads 499
        Assert.Equal(499, second.Vitals.Fuel);
        Assert.Contains("reread:get_vitals", second.Warnings);
    }

    [Fact]
    public async Task C07_6_FuelFourNinetyNineToTwelveAndStayingTwelveGivesTwelve()
    {
        FuelSequence(499, 12, 12);
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);
        var second = await rig.Snapshot(builder);
        Assert.Equal(12, second.Vitals.Fuel);
    }

    [Fact]
    public async Task C07_6_FuelAboveCapacityTimesOnePointZeroOneIsReadAgain()
    {
        FuelSequence(900, 499);
        var s = await rig.Snapshot();
        Assert.Equal(499, s.Vitals.Fuel);
        Assert.Contains("reread:get_vitals", s.Warnings);
    }

    [Fact]
    public async Task C07_6_ASmallFuelChangeIsNotReread()
    {
        FuelSequence(499, 480, 1);
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);
        var second = await rig.Snapshot(builder);
        Assert.Equal(480, second.Vitals.Fuel);
        Assert.DoesNotContain("reread:get_vitals", second.Warnings);
    }

    // ------------------------------------------------------------------ 7, 8

    [Fact]
    public async Task C07_7_ANullFuelBurnStaysNull()
    {
        var s = await rig.Snapshot();
        Assert.Null(s.Vitals.FuelBurnPerMinute);
    }

    [Fact]
    public async Task C07_Mapping_NullIsNeverZero()
    {
        rig.Ghost.Override("get_ship_state", _ => { var o = Sample("get_ship_state"); o["max_speed"] = null; o["speed"] = null; return Reply(o); });
        var s = await rig.Snapshot();
        Assert.Null(s.Ship.MaxSpeed);
        Assert.Null(s.Ship.Speed);
    }

    [Fact]
    public async Task C07_8_ListRecipesIsCalledOncePerFacilityForTwoSnapshotsAMinuteApart()
    {
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Snapshot(builder);
        var reads = rig.Ghost.Calls.Where(c => c.Command == "list_recipes").ToList();
        Assert.Equal(2, reads.Count);
        Assert.Equal(new[] { TestWorld.ProcessorId, TestWorld.PrinterId }.OrderBy(x => x), reads.Select(c => (long)GhostJson(c.Arguments["module_id"]!)).OrderBy(x => x));
    }

    private static long GhostJson(JsonNode n) => long.Parse(n.ToJsonString().Trim('"'));

    [Fact]
    public async Task C07_8_TheRecipeCacheExpiresAfterTenMinutes()
    {
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);
        rig.Time.Advance(TimeSpan.FromMinutes(11));
        await rig.Snapshot(builder);
        Assert.Equal(4, rig.Ghost.Calls.Count(c => c.Command == "list_recipes"));
    }

    [Fact]
    public async Task C07_8_ASectionsReadIsReusedForSixtySeconds()
    {
        var builder = rig.NewBuilder();
        await rig.Snapshot(builder);
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.Snapshot(builder);
        Assert.Equal(1, rig.Ghost.Calls.Count(c => c.Command == "list_sections"));
        rig.Time.Advance(TimeSpan.FromSeconds(40));
        await rig.Snapshot(builder);
        Assert.Equal(2, rig.Ghost.Calls.Count(c => c.Command == "list_sections"));
    }

    // ------------------------------------------------------------------ mapping of power and cast

    [Fact]
    public async Task C07_Mapping_PowerComesFromListAbilitiesAndCanCastIsNullWhilePowerIsOff()
    {
        rig.Ghost.PowerUp();
        var on = await rig.Snapshot();
        Assert.True(on.ShipPowered);
        Assert.NotNull(on.CanCast);                                         // known now: no cast module is online
        Assert.False(on.CanCast);
        Assert.All(on.Facilities, f => Assert.True(f.Online));
    }

    [Fact]
    public async Task C07_Mapping_CanCastIsTrueWhenAnOnlineModuleHasSlotModeCast()
    {
        rig.Ghost.PowerUp();
        rig.Ghost.Override("list_abilities", _ =>
        {
            var o = Sample("list_abilities");
            o["ship_powered"] = true;
            o["modules"]![0]!["online"] = true;
            o["modules"]![0]!["slot_mode"] = "cast";
            return Reply(o);
        });
        Assert.True((await rig.Snapshot()).CanCast);
    }

    [Fact]
    public async Task C07_Mapping_DockedFollowsDockedPointId()
    {
        rig.Ghost.Override("get_vitals", _ => { var o = Sample("get_vitals"); o["docked_point_id"] = 1234L; o["scrambler"] = null; return Reply(o); });
        var s = await rig.Snapshot();
        Assert.True(s.Vitals.Docked);
        Assert.False(s.Vitals.InStartCloud);
    }

    [Fact]
    public async Task C07_Mapping_IdsMayBeNumbersOrDecimalStrings()
    {
        rig.Ghost.Override("list_cargo", _ => Reply(new JsonObject
        {
            ["containers"] = new JsonArray(new JsonObject { ["capacity"] = 12.3, ["container_id"] = "9223372036849496846", ["dedicated"] = false, ["free"] = 12.3, ["name"] = "Hold", ["used"] = 0.0 }),
            ["items"] = new JsonArray()
        }));
        var s = await rig.Snapshot();
        Assert.Equal(9223372036849496846L, s.Containers.Single().ContainerId);
    }

    // ------------------------------------------------------------------ failures

    [Theory]
    [InlineData(GhostOutcome.NoClient, "no_client")]
    [InlineData(GhostOutcome.AmbiguousClient, "ambiguous_client")]
    public async Task C07_Failures_GameNotAvailableIsAFailureWithThatCodeAndNotDrift(GhostOutcome outcome, string code)
    {
        rig.Ghost.Override("get_ship_state", _ => new GhostReply(outcome, null, new GhostError(code, "x", "{}"), TimeSpan.Zero));
        var r = await rig.Drive(rig.NewBuilder().BuildAsync(default));
        Assert.Null(r.Snapshot);
        Assert.False(r.Failure!.IsDrift);
        Assert.Equal(code.Replace("_", ""), r.Failure.Code.Replace("_", ""), ignoreCase: true);
    }

    [Theory]
    [InlineData("no_ship")]
    [InlineData("ship_not_loaded")]
    [InlineData("no_character")]
    public async Task C07_Failures_GameErrorCodesAreReportedAsTheyAre(string code)
    {
        rig.Ghost.Override("get_vitals", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError(code, "x", "{}"), TimeSpan.Zero));
        var r = await rig.Drive(rig.NewBuilder().BuildAsync(default));
        Assert.Null(r.Snapshot);
        Assert.Equal(code, r.Failure!.Code);
        Assert.False(r.Failure.IsDrift);
    }

    [Fact]
    public async Task C07_Failures_OneFailedReadIsRetriedOnceAfterOneSecond()
    {
        rig.Ghost.FailNext("get_vitals", GhostOutcome.Unknown, "timeout");
        var s = await rig.Snapshot();
        Assert.Equal(2, rig.Ghost.Calls.Count(c => c.Command == "get_vitals"));
        Assert.Equal(499.4584, s.Vitals.Fuel!.Value, 4);
    }

    [Fact]
    public async Task C07_Failures_ASecondFailureFailsTheWholeSnapshotAndNothingPartialIsReturned()
    {
        rig.Ghost.FailNext("list_modules", GhostOutcome.Unknown, "timeout");
        rig.Ghost.FailNext("list_modules", GhostOutcome.Unknown, "timeout");
        var r = await rig.Drive(rig.NewBuilder().BuildAsync(default));
        Assert.Null(r.Snapshot);
        Assert.NotNull(r.Failure);
        Assert.Equal(2, rig.Ghost.Calls.Count(c => c.Command == "list_modules"));
    }

    // ------------------------------------------------------------------ log and reads only

    [Fact]
    public async Task C07_SuccessWritesASnapshotLogLineWithFuelFreeVolumeJobsAndWarnings()
    {
        await rig.Snapshot();
        var line = rig.Log.Lines.Last(l => l.Kind == "snapshot").Data.ToJsonString();
        Assert.Contains("499", line);
        Assert.Contains("10.3", line);
    }

    [Fact]
    public async Task C07_TheBuilderOnlyEverSendsReadCommandsAndNeverClaimsControl()
    {
        await rig.Snapshot();
        rig.Ghost.PowerUp();
        await rig.Snapshot();
        rig.AssertOnlyReads();
        Assert.Contains(rig.Ghost.Calls, c => c.Command == "get_ship_state");
        foreach (var name in new[] { "get_vitals", "list_modules", "list_abilities", "list_industry", "list_cargo", "list_recipes", "list_sections" })
            Assert.Contains(rig.Ghost.Calls, c => c.Command == name);
    }
}
