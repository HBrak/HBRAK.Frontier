using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.TestWorld;

namespace HBRAK.Frontier.Tests.Spec09;

public class PlannerTests
{
    private static readonly string[] AllOres = { "Bitumen", "Lampblack", "Floe" };

    private static GoalConfig Fuel(double min = 200, double target = 1000, StockMeasure m = StockMeasure.TankAndCargo, int prio = 1, string id = "fuel", string item = "D-Fuel") =>
        new(id, item, m, min, target, prio);

    private static PlannerResult Plan(TestWorld w, AutomationConfig? cfg = null, IEnumerable<GoalConfig>? goals = null, TierLimits? limits = null, IEnumerable<string>? active = null,
        IReadOnlyDictionary<(int, int, int), double>? yields = null, PlannerLimits? pl = null) =>
        Planner.Build(new PlannerInput(w.Build(), cfg ?? TestWorld.Config(), (goals ?? new[] { Fuel() }).ToList(), limits ?? new TierLimits(null, null, null),
            new HashSet<string>(active ?? Array.Empty<string>()), yields ?? new Dictionary<(int, int, int), double>()), pl);

    private static PlannerResult Case(IEnumerable<string>? ores, Action<TestWorld>? setup = null, IEnumerable<ReserveConfig>? reserves = null, double? fuel = null,
        IEnumerable<GoalConfig>? goals = null, TierLimits? limits = null, IEnumerable<string>? active = null)
    {
        var w = Default();
        if (fuel != null) w.Fuel = fuel;
        setup?.Invoke(w);
        return Plan(w, TestWorld.Config(ores, reserves), goals, limits, active);
    }

    private static Dictionary<int, double> Runs(Plan p) => p.Steps.GroupBy(s => s.RecipeId).ToDictionary(g => g.Key, g => g.Sum(s => s.Runs));
    private static Acquisition? Acq(Plan p, int type) => p.Acquisitions.FirstOrDefault(a => a.TypeId == type);
    private static GoalStatus Goal(Plan p, string id = "fuel") => p.Goals.Single(g => g.GoalId == id);
    private static string AllText(Plan p) => string.Join("\n", p.Problems.Concat(p.Goals.Select(g => g.Explanation)).Concat(p.Steps.Select(s => s.Explanation)));

    private static void AssertRuns(Plan p, params (int Recipe, double Runs)[] expected) =>
        Assert.Equal(expected.OrderBy(e => e.Recipe).ToDictionary(e => e.Recipe, e => e.Runs), Runs(p).OrderBy(e => e.Key).ToDictionary(e => e.Key, e => e.Value));

    /// <summary>Live 2026-12-19: ores the app found itself count as a source, as configured ones do.</summary>
    [Fact]
    public void OresTheAppFoundItself_CountAsASource()
    {
        var input = new PlannerInput(Default().Build(), TestWorld.Config(), new[] { Fuel() }.ToList(), new TierLimits(null, null, null), new HashSet<string>(), new Dictionary<(int, int, int), double>());
        var without = Planner.Build(input).Plan;
        var found = Planner.Build(input with { KnownOres = new HashSet<string>(AllOres) }).Plan;
        Assert.Contains(without.Acquisitions, a => !a.SourceKnown);
        Assert.NotEmpty(found.Acquisitions);
        Assert.All(found.Acquisitions, a => Assert.True(a.SourceKnown));
        Assert.Equal(Runs(Case(AllOres).Plan), Runs(found));
    }

    // ------------------------------------------------------------------ the numbered cases

    [Fact]
    public void C09_1_NoApprovedOres_HoarfrostTwiceAndEvaporiteOnce_WithNoKnownSource()
    {
        var p = Case(null).Plan;
        AssertRuns(p, (300, 5), (73, 1), (28, 2), (27, 1));
        Assert.Equal(1630, p.WasteKg, 0.5);
        Assert.Equal(2, Acq(p, Hoarfrost)!.Quantity);
        Assert.Equal(1, Acq(p, Evaporite)!.Quantity);
        Assert.All(p.Acquisitions, a => Assert.False(a.SourceKnown));
        Assert.DoesNotContain(p.Steps, s => s.RecipeId is 13 or 25);                 // Bitumen x2 + Ochre x1 costs the same ore but wastes more
        Assert.Equal(GoalState.Active, Goal(p).State);
    }

    [Fact]
    public void C09_2_BitumenLampblackFloe_FloeFourTimesOnly()
    {
        var p = Case(AllOres).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
        Assert.Equal(1763, p.WasteKg, 0.5);
        var floe = Acq(p, Floe)!;
        Assert.Equal(4, floe.Quantity);
        Assert.True(floe.SourceKnown);
        Assert.Single(p.Acquisitions);
    }

    [Fact]
    public void C09_3_BitumenOnly_BitumenTwelveTimes_CarbonDioxideDoesNotCountTowardsTheSameInput()
    {
        var p = Case(new[] { "Bitumen" }).Plan;
        AssertRuns(p, (300, 5), (73, 1), (13, 12));
        Assert.Equal(12, Acq(p, Bitumen)!.Quantity);
        Assert.True(Acq(p, Bitumen)!.SourceKnown);
    }

    [Fact]
    public void C09_4_BitumenAndEvaporite_BitumenTwiceEvaporiteOnce()
    {
        var p = Case(new[] { "Bitumen", "Evaporite" }).Plan;
        AssertRuns(p, (300, 5), (73, 1), (13, 2), (27, 1));
        Assert.Equal(1986, p.WasteKg, 0.5);
        Assert.True(Acq(p, Bitumen)!.SourceKnown);
        Assert.True(Acq(p, Evaporite)!.SourceKnown);
    }

    [Fact]
    public void C09_5_ThreeFloeInCargo_RefineFourAcquireOne_ThreeRunsStartable()
    {
        var p = Case(AllOres, w => w.Add(Floe, 3)).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
        var floe = p.Steps.Single(s => s.RecipeId == 23);
        Assert.Equal(3, floe.StartableRuns);
        Assert.Equal(StepState.Ready, floe.State);
        Assert.Equal(1, Acq(p, Floe)!.Quantity);
    }

    [Fact]
    public void C09_6_OxidiserInCargoAboveItsReserve_NoOxidiserStep_AndTheReserveStays()
    {
        var p = Case(new[] { "Bitumen", "Floe" }, w => w.Add(Oxidiser, 98), new[] { new ReserveConfig("Oxidiser", 50) }).Plan;
        AssertRuns(p, (300, 5), (13, 2));
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 73);
        Assert.Equal(1268, p.WasteKg, 0.5);
        // 98 in cargo, 50 kept back: the five Field Fuel runs use 45 of the 48 free ones
        var oxidiserUsed = p.Steps.Where(s => s.RecipeId == 300).SelectMany(s => s.Inputs).Where(i => i.TypeId == Oxidiser).Sum(i => i.Quantity);
        Assert.InRange(oxidiserUsed, 0, 48);
    }

    [Fact]
    public void C09_6b_WithOxidiserBelowTheReserveTheReserveIsNotTouchedAndOxidiserIsMade()
    {
        var p = Case(new[] { "Bitumen", "Floe" }, w => w.Add(Oxidiser, 40), new[] { new ReserveConfig("Oxidiser", 50) }).Plan;
        Assert.Contains(p.Steps, s => s.RecipeId == 73);                               // all 40 in cargo are reserved
        var fieldFuel = p.Steps.Single(s => s.RecipeId == 300);
        Assert.Equal(0, fieldFuel.StartableRuns);
    }

    [Fact]
    public void C09_7_LampblackOnly_LampblackThreeTimesAndEvaporiteWithoutSource()
    {
        var p = Case(new[] { "Lampblack" }).Plan;
        AssertRuns(p, (300, 5), (73, 1), (21, 3), (27, 1));
        Assert.Equal(5447, p.WasteKg, 0.5);
        Assert.True(Acq(p, Lampblack)!.SourceKnown);
        Assert.False(Acq(p, Evaporite)!.SourceKnown);
    }

    [Fact]
    public void C09_7b_AllFourOresApproved_HoarfrostTwiceEvaporiteOnce()
    {
        var p = Case(new[] { "Bitumen", "Evaporite", "Hoarfrost", "Ochre" }).Plan;
        AssertRuns(p, (300, 5), (73, 1), (28, 2), (27, 1));
        Assert.Equal(1630, p.WasteKg, 0.5);
        Assert.All(p.Acquisitions, a => Assert.True(a.SourceKnown));
    }

    [Fact]
    public void C09_7c_OrganicsAndOxidiserInCargo_OnlyFieldFuel_NegativeWaste_AndSurplusOrganics()
    {
        var p = Case(null, w => w.Add(Organics, 600).Add(Oxidiser, 45)).Plan;
        AssertRuns(p, (300, 5));
        Assert.Empty(p.Acquisitions);
        Assert.Equal(-500, p.WasteKg, 0.5);
        var surplus = Assert.Single(p.Surplus, s => s.TypeId == Organics);
        Assert.Equal(100, surplus.Quantity, 0.01);
        Assert.Equal(MaterialUnit.Kg, surplus.Unit);
        Assert.DoesNotContain(p.Surplus, s => s.TypeId is Oxidiser or DFuel);
    }

    [Fact]
    public void C09_8_FuelAtFourNinetyNineNotActive_IsIdleWithNoSteps()
    {
        var r = Case(null, fuel: 499.4584);
        Assert.Equal(GoalState.Idle, Goal(r.Plan).State);
        Assert.Empty(r.Plan.Steps);
        Assert.Empty(r.Plan.Acquisitions);
        Assert.DoesNotContain("fuel", r.ActiveGoals);
        Assert.Equal(499.4584, Goal(r.Plan).Have, 6);
    }

    [Fact]
    public void C09_8_FuelAtFourNinetyNinePreviouslyActive_KeepsGoingTowardsTheTarget()
    {
        var r = Case(null, fuel: 499.4584, active: new[] { "fuel" });
        AssertRuns(r.Plan, (300, 3), (73, 1), (28, 1), (27, 1));
        Assert.Equal(GoalState.Active, Goal(r.Plan).State);
        Assert.Contains("fuel", r.ActiveGoals);
    }

    [Fact]
    public void C09_8_FuelAtTheTarget_IsIdleAndLeavesTheActiveSet()
    {
        var r = Case(null, fuel: 1000, active: new[] { "fuel" });
        Assert.Equal(GoalState.Idle, Goal(r.Plan).State);
        Assert.Empty(r.Plan.Steps);
        Assert.DoesNotContain("fuel", r.ActiveGoals);
    }

    [Fact]
    public void C09_8_HysteresisBetweenMinimumAndTarget()
    {
        Assert.Equal(GoalState.Idle, Goal(Case(null, fuel: 300).Plan).State);
        Assert.Equal(GoalState.Active, Goal(Case(null, fuel: 300, active: new[] { "fuel" }).Plan).State);
        Assert.Equal(GoalState.Active, Goal(Case(null, fuel: 199.9).Plan).State);                 // below the minimum: active either way
        Assert.Contains("fuel", Case(null, fuel: 199.9).ActiveGoals);
        Assert.DoesNotContain("fuel", Case(null, fuel: 200).ActiveGoals);                           // minimum itself is not below it
    }

    [Fact]
    public void C09_9_AFieldFuelJobInFlightCoversTheDeficit_Completing_NoSteps()
    {
        var p = Case(AllOres, w => w.FacilitiesOverride = new List<Facility>
        {
            new(ProcessorId, "Emergency Processor", true, null),
            new(PrinterId, "Emergency Printer", true, new FacilityJob(7, 300, FacilityJobState.Running, 5, 0, 60))
        }).Plan;
        var g = Goal(p);
        Assert.Equal(GoalState.Completing, g.State);
        Assert.Equal(5 * 188.58, g.InFlight, 0.01);
        Assert.Empty(p.Steps);
        Assert.Empty(p.Acquisitions);
    }

    [Fact]
    public void C09_9_AJobWithAnUnknownRecipeCountsForNothing()
    {
        var p = Case(AllOres, w => w.FacilitiesOverride = new List<Facility>
        {
            new(ProcessorId, "Emergency Processor", true, null),
            new(PrinterId, "Emergency Printer", true, new FacilityJob(7, 424242, FacilityJobState.Running, 5, 0, 60))
        }).Plan;
        Assert.Equal(0, Goal(p).InFlight);
        Assert.NotEmpty(p.Steps);
    }

    [Fact]
    public void C09_10_StepOrder_FloeThenOxidiserThenFieldFuel_AllWaitingForInput()
    {
        var p = Case(AllOres).Plan;
        Assert.Equal(new[] { 23, 73, 300 }, p.Steps.Select(s => s.RecipeId));
        Assert.All(p.Steps, s => Assert.Equal(StepState.WaitingForInput, s.State));
        Assert.All(p.Steps, s => Assert.Equal(0, s.StartableRuns));
        Assert.All(p.Steps, s => Assert.False(s.Confirmed));
    }

    [Fact]
    public void C09_10_WithFourFloeInCargoAndRoom_OnlyTheFloeStepIsReady()
    {
        var p = Case(AllOres, w => w.Add(Floe, 4)).Plan;
        Assert.Equal(new[] { 23, 73, 300 }, p.Steps.Select(s => s.RecipeId));
        Assert.Equal(StepState.Ready, p.Steps[0].State);
        Assert.Equal(4, p.Steps[0].StartableRuns);
        Assert.Equal(StepState.WaitingForInput, p.Steps[1].State);
        Assert.Equal(StepState.WaitingForInput, p.Steps[2].State);
        Assert.Empty(p.Acquisitions);
        Assert.Equal(ProcessorId, p.Steps[0].FacilityId);
    }

    [Fact]
    public void C09_11_ACycleAToBAndBToAEndsAsARawNeedNotAnEndlessLoop()
    {
        var w = Default();
        const int alpha = 91001, beta = 91002;
        w.TypeNames[alpha] = "Alpha"; w.TypeNames[beta] = "Beta";
        w.Units[alpha] = w.Units[beta] = MaterialUnit.Units;
        w.Volumes[alpha] = w.Volumes[beta] = 0.5;
        w.Recipes = new List<Recipe>
        {
            new(9001, "Make Alpha", RecipeKind.Refine, 1, 25, new[] { ProcessorId }, new[] { new RecipeInput(0, beta, new List<int>(), 1, null, MaterialUnit.Units) }, new[] { new RecipeOutput(alpha, 1, MaterialUnit.Units) }),
            new(9002, "Make Beta", RecipeKind.Refine, 1, 25, new[] { ProcessorId }, new[] { new RecipeInput(0, alpha, new List<int>(), 1, null, MaterialUnit.Units) }, new[] { new RecipeOutput(beta, 1, MaterialUnit.Units) })
        };
        var sw = Stopwatch.StartNew();
        var p = Plan(w, goals: new[] { new GoalConfig("alpha", "Alpha", StockMeasure.Cargo, 1, 1, 1) }).Plan;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.NotEqual(GoalState.Blocked, Goal(p, "alpha").State);
        AssertRuns(p, (9001, 1));
        Assert.Equal(1, Acq(p, beta)!.Quantity);
        Assert.False(Acq(p, beta)!.SourceKnown);
    }

    private static TestWorld UnitWorld(bool volumesKnown, double free, int maxRuns = 25)
    {
        var w = Default();
        const int x = 91010, y = 91011;
        w.TypeNames[x] = "Xray"; w.TypeNames[y] = "Yankee";
        w.Units[x] = w.Units[y] = MaterialUnit.Units;
        if (volumesKnown) { w.Volumes[x] = 0.5; w.Volumes[y] = 0.9; } else { w.Volumes.Remove(x); w.Volumes.Remove(y); }
        w.Recipes = new List<Recipe>
        {
            new(9100, "Make Yankee", RecipeKind.Refine, 1, maxRuns, new[] { ProcessorId }, new[] { new RecipeInput(0, x, new List<int>(), 1, null, MaterialUnit.Units) }, new[] { new RecipeOutput(y, 1, MaterialUnit.Units) })
        };
        w.Add(x, 10);
        w.HoldFreeOverride = free;
        return w;
    }

    private static PlanStep YankeeStep(TestWorld w) =>
        Plan(w, goals: new[] { new GoalConfig("yankee", "Yankee", StockMeasure.Cargo, 10, 10, 1) }).Plan.Steps.Single(s => s.RecipeId == 9100);

    [Fact]
    public void C09_12_OutLargerThanIn_LimitsTheRunsToWhatTheFreeRoomHolds()
    {
        var step = YankeeStep(UnitWorld(volumesKnown: true, free: 1.0));            // out 0.9, in 0.5, free 1.0: floor(1.0 / 0.4) = 2
        Assert.Equal(10, step.Runs);
        Assert.Equal(2, step.StartableRuns);
        Assert.Equal(StepState.Ready, step.State);
    }

    [Fact]
    public void C09_12_UnknownVolumeAllowsOneRunAndSaysSo()
    {
        var step = YankeeStep(UnitWorld(volumesKnown: false, free: 1.0));
        Assert.Equal(1, step.StartableRuns);
        Assert.Contains("volume", step.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C09_12_NoFreeRoomWithOutLargerThanInIsCargoFull()
    {
        var step = YankeeStep(UnitWorld(volumesKnown: true, free: 0));
        Assert.Equal(StepState.CargoFull, step.State);
        Assert.Equal(0, step.StartableRuns);
    }

    [Fact]
    public void C09_12_OutNotLargerThanInNeverLimitsTheRuns()
    {
        var w = UnitWorld(volumesKnown: true, free: 0);
        w.Volumes[91011] = 0.4;                                                       // out 0.4 < in 0.5
        var step = YankeeStep(w);
        Assert.Equal(10, step.StartableRuns);
        Assert.Equal(StepState.Ready, step.State);
    }

    [Fact]
    public void C09_4_StartableRunsNeverExceedMaxRuns()
    {
        var w = UnitWorld(true, 12.3, maxRuns: 5);
        w.Volumes[91011] = 0.4;                                                       // out < in: the room never limits
        var step = YankeeStep(w);
        Assert.Equal(10, step.Runs);
        Assert.Equal(5, step.StartableRuns);                                          // ten runs are covered by cargo, the recipe takes five at a time
    }

    [Fact]
    public void C09_13_YieldFactorZeroForFloeInRecipe23GivesBitumenTwelveTimes()
    {
        var w = Default();
        // C8: the key has the output type; Floe gives nothing of any output in recipe 23, so Floe is not used
        var yields = new[] { 96717, 96711, 96697, 96709, 97996, 96701, 96707 }.ToDictionary(o => (23, Floe, o), _ => 0.0);
        var p = Plan(w, TestWorld.Config(AllOres), yields: yields).Plan;
        AssertRuns(p, (300, 5), (73, 1), (13, 12));
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 23);
    }

    [Fact]
    public void C09_13_HalfYieldForOrganicsInFieldFuelDoublesTheFieldFuelRuns()
    {
        var w = Default();
        var yields = new Dictionary<(int, int, int), double> { [(300, Organics, DFuel)] = 0.5 };
        var p = Plan(w, TestWorld.Config(AllOres), yields: yields).Plan;
        AssertRuns(p, (300, 10), (13, 3), (23, 3), (73, 1));
        Assert.All(p.Steps.Where(s => s.RecipeId == 300), s => Assert.True(s.StartableRuns <= 5));
    }

    [Fact]
    public void C09_14_TargetThatCannotFitTheHoldIsBlocked_AtLowerVolumeItIsNot()
    {
        var w = Default();
        w.Volumes[DFuel] = 0.03;                                                      // (1000 - 499) x 0.03 = 15.03 m3 > 12.3 m3
        var p = Plan(w, TestWorld.Config(AllOres)).Plan;
        Assert.Equal(GoalState.Blocked, Goal(p).State);
        Assert.Contains("15.03", AllText(p));
        Assert.Empty(p.Steps);

        var ok = Default();
        ok.Volumes[DFuel] = 0.001;
        Assert.NotEqual(GoalState.Blocked, Goal(Plan(ok, TestWorld.Config(AllOres)).Plan).State);
    }

    [Fact]
    public void C09_14_ATargetThatOnlyExceedsTheRoomLeftKeepsPlanningWithAProblem()
    {
        var w = Default();
        w.Volumes[DFuel] = 0.02;                                                      // 501 x 0.02 = 10.02 m3 fits the 12.3 m3 hold ...
        w.Add(Organics, 5000);                                                        // ... but not what is left after 5 m3 of other cargo
        var p = Plan(w, TestWorld.Config(AllOres)).Plan;
        Assert.NotEqual(GoalState.Blocked, Goal(p).State);
        Assert.NotEmpty(p.Problems);
    }

    [Fact]
    public void C09_14_AnUnknownVolumeIsAProblemNotABlock()
    {
        var w = Default();
        w.Volumes.Remove(DFuel);
        var p = Plan(w, TestWorld.Config(AllOres)).Plan;
        Assert.NotEqual(GoalState.Blocked, Goal(p).State);
        Assert.Contains(p.Problems, x => x.Contains("storage need unknown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C09_14_TheLowerPriorityGoalMayNotUseTheOtherGoalsItemBelowItsFloor()
    {
        var w = Default().Add(Organics, 150).Add(Oxidiser, 100);
        var goals = new[]
        {
            new GoalConfig("organics", "Organics", StockMeasure.Cargo, 100, 200, 1),     // idle: 150 >= its minimum 100, but 100 of it are the floor
            Fuel(prio: 2)
        };
        var p = Plan(w, TestWorld.Config(new[] { "Bitumen" }), goals).Plan;
        Assert.Equal(GoalState.Idle, Goal(p, "organics").State);
        var fieldFuel = p.Steps.First(s => s.RecipeId == 300);
        Assert.Equal(0, fieldFuel.StartableRuns);                                        // only 50 Organics are free, a run needs 100
        Assert.Equal(StepState.WaitingForInput, fieldFuel.State);
    }

    [Fact]
    public void C09_14_WithoutTheOtherGoalTheSameOrganicsAreUsable()
    {
        var w = Default().Add(Organics, 150).Add(Oxidiser, 100);
        var p = Plan(w, TestWorld.Config(new[] { "Bitumen" })).Plan;
        Assert.True(p.Steps.First(s => s.RecipeId == 300).StartableRuns >= 1);
    }

    [Fact]
    public void C09_16_MinimumEqualsTarget_ActiveWhenNotInCargo_IdleWhenThere()
    {
        var goal = new[] { new GoalConfig("ox", "Oxidiser", StockMeasure.Cargo, 1, 1, 1) };
        var empty = Plan(Default(), TestWorld.Config(AllOres), goal);
        Assert.Equal(GoalState.Active, Goal(empty.Plan, "ox").State);
        Assert.Contains("ox", empty.ActiveGoals);
        var stocked = Plan(Default().Add(Oxidiser, 1), TestWorld.Config(AllOres), goal);
        Assert.Equal(GoalState.Idle, Goal(stocked.Plan, "ox").State);
        Assert.DoesNotContain("ox", stocked.ActiveGoals);
    }

    [Fact]
    public void C09_17_CargoMeasureWithAnOreLimit_BitumenTwelveTimes()
    {
        var goal = new[] { Fuel(200, 850, StockMeasure.Cargo) };
        var p = Plan(Default(), TestWorld.Config(AllOres), goal, new TierLimits(null, new HashSet<string> { "Bitumen" }, null)).Plan;
        AssertRuns(p, (300, 5), (73, 1), (13, 12));
    }

    [Fact]
    public void C09_17_TankAndCargoIgnoresTheLimitsEvenForOres()
    {
        var p = Plan(Default(), TestWorld.Config(AllOres), new[] { Fuel() }, new TierLimits(null, new HashSet<string> { "Bitumen" }, null)).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
    }

    [Fact]
    public void C09_17_AnUnknownItemBlocksOnlyItsOwnGoal()
    {
        var goals = new[] { Fuel(), new GoalConfig("mystery", "Unobtainium", StockMeasure.Cargo, 1, 5, 2) };
        var p = Plan(Default(), TestWorld.Config(AllOres), goals).Plan;
        var mystery = Goal(p, "mystery");
        Assert.Equal(GoalState.Blocked, mystery.State);
        Assert.Equal(0, mystery.TypeId);
        Assert.Contains("unknown item Unobtainium", AllText(p));
        Assert.Contains("no fitted facility shows it", AllText(p));
        Assert.Equal(GoalState.Active, Goal(p).State);
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
    }

    [Fact]
    public void C09_18_AChamberThatNeedsMoreThanTheWholeHoldAtOnceIsBlocked()
    {
        var w = Default();
        foreach (var t in new[] { 96700, 96702, 96711, 96713, 96715 }) w.Volumes[t] = 0.0003;
        var p = Plan(w, TestWorld.Config(AllOres), new[] { new GoalConfig("chamber", "R10 Chamber", StockMeasure.Cargo, 1, 1, 1) }).Plan;
        var g = Goal(p, "chamber");
        Assert.Equal(GoalState.Blocked, g.State);
        Assert.Contains("16.04", AllText(p));
        Assert.Contains("12.3", AllText(p));
        Assert.Empty(p.Steps);
        Assert.Empty(p.Acquisitions);                                                   // blocked, not treated as raw
    }

    // ------------------------------------------------------------------ goal state rules

    [Fact]
    public void C09_Goals_HaveIncludesTankAndOfflineFuelAndCargo()
    {
        var w = Default();
        w.Fuel = 150; w.FuelOffline = 100;
        w.Add(DFuel, 20);
        var g = Goal(Plan(w, TestWorld.Config(AllOres)).Plan);
        Assert.Equal(270, g.Have, 0.001);
        Assert.Equal(200, g.Minimum);
        Assert.Equal(1000, g.Target);
        Assert.Equal(DFuel, g.TypeId);
    }

    [Fact]
    public void C09_Goals_CargoMeasureDoesNotCountTheTank()
    {
        var w = Default();
        w.Fuel = 400;
        w.Add(DFuel, 20);
        var g = Goal(Plan(w, TestWorld.Config(AllOres), new[] { Fuel(200, 850, StockMeasure.Cargo) }).Plan);
        Assert.Equal(20, g.Have, 0.001);
        Assert.Equal(GoalState.Active, g.State);
    }

    [Fact]
    public void C09_Goals_UnknownFuelBlocksTheTankAndCargoGoal()
    {
        var w = Default();
        w.Fuel = null;
        var p = Plan(w, TestWorld.Config(AllOres)).Plan;
        Assert.Equal(GoalState.Blocked, Goal(p).State);
        Assert.Contains("fuel unknown", AllText(p));
        Assert.Empty(p.Steps);
    }

    [Fact]
    public void C09_Goals_ItemsMayBeGivenAsTypeIds()
    {
        var p = Plan(Default(), TestWorld.Config(AllOres), new[] { Fuel(item: DFuel.ToString()) }).Plan;
        Assert.Equal(DFuel, Goal(p).TypeId);
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
    }

    [Fact]
    public void C09_Goals_ABlueprintStyleGoalWithMinimumEqualTargetFollowsTheSameRules()
    {
        var goal = new[] { new GoalConfig("build-oxidiser", "Oxidiser", StockMeasure.Cargo, 20, 20, 50) };
        var p = Plan(Default().Add(Oxidiser, 5), TestWorld.Config(AllOres), goal).Plan;
        var g = Goal(p, "build-oxidiser");
        Assert.Equal(GoalState.Active, g.State);
        Assert.Contains(p.Steps, s => s.RecipeId == 73);
        Assert.Equal(5, g.Have);
    }

    [Fact]
    public void C09_Goals_OnlyTheGoalsInTheInputAreUsed_NotTheConfigUpkeepOrTiers()
    {
        var cfg = TestWorld.Config(AllOres) with { Upkeep = new[] { new UpkeepConfig(Fuel(), null) } };
        var none = Plan(Default(), cfg, goals: Array.Empty<GoalConfig>()).Plan;
        Assert.Empty(none.Goals);
        Assert.Empty(none.Steps);
        Assert.Empty(none.Acquisitions);
    }

    [Fact]
    public void C09_Goals_NoGoalsGiveAnEmptyPlan()
    {
        var p = Plan(Default(), goals: Array.Empty<GoalConfig>()).Plan;
        Assert.Empty(p.Goals);
        Assert.Empty(p.Steps);
        Assert.Equal(0, p.WasteKg);
    }

    private static GoalConfig[] CargoFuel() => new[] { Fuel(200, 850, StockMeasure.Cargo) };

    [Fact]
    public void C09_Limits_PlacesNotListedDoNotCountAsASource()
    {
        var p = Plan(Default(), TestWorld.Config(AllOres), CargoFuel(), new TierLimits(null, null, new HashSet<string> { "somewhere-else" })).Plan;
        AssertRuns(p, (300, 5), (73, 1), (28, 2), (27, 1));                              // as if no ore were approved
        Assert.All(p.Acquisitions, a => Assert.False(a.SourceKnown));
    }

    [Fact]
    public void C09_Limits_AListedPlaceStillCounts()
    {
        var p = Plan(Default(), TestWorld.Config(AllOres), CargoFuel(), new TierLimits(null, null, new HashSet<string> { "home" })).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
    }

    [Fact]
    public void C09_Limits_RecipesNotListedAreIgnored()
    {
        var w = Default();
        // names or ids (spec does not say): list both spellings of everything except the Floe recipe
        var allowed = w.Recipes.Select(r => r.Name).Concat(w.Recipes.Select(r => r.RecipeId.ToString())).Where(n => n != "Floe" && n != "23").ToHashSet();
        var p = Plan(w, TestWorld.Config(AllOres), CargoFuel(), new TierLimits(allowed, null, null)).Plan;
        AssertRuns(p, (300, 5), (73, 1), (13, 12));
    }

    [Fact]
    public void C09_Limits_NeverApplyToTankAndCargoFuel()
    {
        var w = Default();
        var allowed = w.Recipes.Select(r => r.Name).Concat(w.Recipes.Select(r => r.RecipeId.ToString())).Where(n => n != "Floe" && n != "23").ToHashSet();
        var limits = new TierLimits(allowed, new HashSet<string> { "Bitumen" }, new HashSet<string> { "somewhere-else" });
        var p = Plan(Default(), TestWorld.Config(AllOres), new[] { Fuel() }, limits).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
        Assert.True(Acq(p, Floe)!.SourceKnown);
    }

    [Fact]
    public void C09_Limits_NullMeansNoLimit()
    {
        var p = Plan(Default(), TestWorld.Config(AllOres), limits: new TierLimits(null, null, null)).Plan;
        AssertRuns(p, (300, 5), (73, 1), (23, 4));
    }

    // ------------------------------------------------------------------ steps

    [Fact]
    public void C09_Steps_FacilityStatesFollowTheOrderOfTheRules()
    {
        // offline printer: Field Fuel has its material (we hold Organics and Oxidiser) but no online facility
        var offline = Case(new[] { "Bitumen" }, w => { w.Add(Organics, 600).Add(Oxidiser, 45); w.PrinterOnline = false; }).Plan;
        var ff = offline.Steps.Single(s => s.RecipeId == 300);
        Assert.Equal(StepState.FacilityOffline, ff.State);

        // a facility that is busy with another job
        var busy = Case(new[] { "Bitumen" }, w =>
        {
            w.Add(Organics, 600).Add(Oxidiser, 45);
            w.FacilitiesOverride = new List<Facility>
            {
                new(ProcessorId, "Emergency Processor", true, null),
                new(PrinterId, "Emergency Printer", true, new FacilityJob(1, 73, FacilityJobState.Running, 1, 0, 5))
            };
        }, fuel: 150).Plan;
        Assert.Equal(StepState.FacilityBusy, busy.Steps.Single(s => s.RecipeId == 300).State);

        // no material beats everything: WaitingForInput comes first even with the facility offline
        var nothing = Case(new[] { "Bitumen" }, w => w.PrinterOnline = false).Plan;
        Assert.Equal(StepState.WaitingForInput, nothing.Steps.Single(s => s.RecipeId == 300).State);
    }

    [Fact]
    public void C09_Steps_AFacilityGoesToOneStepOnly()
    {
        var p = Case(AllOres, w => w.Add(Floe, 4).Add(Organics, 600).Add(Oxidiser, 45)).Plan;
        var withFacility = p.Steps.Where(s => s.State == StepState.Ready && s.FacilityId != null).Select(s => s.FacilityId!.Value).ToList();
        Assert.Equal(withFacility.Count, withFacility.Distinct().Count());
    }

    [Fact]
    public void C09_Steps_StartableRunsAreWholeRunsCoveredByCargoNow()
    {
        var p = Case(AllOres, w => w.Add(Floe, 2)).Plan;
        var floe = p.Steps.Single(s => s.RecipeId == 23);
        Assert.Equal(4, floe.Runs);
        Assert.Equal(2, floe.StartableRuns);
    }

    [Fact]
    public void C09_Steps_ExpectedOutputsAreTotalsForTheRuns()
    {
        var p = Case(AllOres).Plan;
        var floe = p.Steps.Single(s => s.RecipeId == 23);
        Assert.Equal(540, floe.ExpectedOutputs.Single(o => o.TypeId == Organics).PerRun, 0.01);
        Assert.Equal(1500, floe.ExpectedOutputs.Single(o => o.TypeId == Water).PerRun, 0.01);
        var ff = p.Steps.Single(s => s.RecipeId == 300);
        Assert.Equal(5 * 188.58, ff.ExpectedOutputs.Single(o => o.TypeId == DFuel).PerRun, 0.01);
        Assert.Equal("fuel", ff.GoalId);
        Assert.Equal("Field Fuel", ff.RecipeName);
    }

    [Fact]
    public void C09_Steps_ATraitInputUsesOneMaterial()
    {
        var p = Case(AllOres).Plan;
        var oxidiser = p.Steps.Single(s => s.RecipeId == 73);
        var choice = Assert.Single(oxidiser.Inputs);
        Assert.Equal(Water, choice.TypeId);                                              // Floe gives 1500 kg Water for the 1125 kg needed
        Assert.Equal(1125, choice.Quantity, 0.01);                                       // one run, so total and per run agree
        var fuel = p.Steps.Single(s => s.RecipeId == 300);
        Assert.Contains(fuel.Inputs, i => i.InputIndex == 0 && i.TypeId == Organics && (Math.Abs(i.Quantity - 500) < 0.01 || Math.Abs(i.Quantity - 100) < 0.01));   // total or per run
    }

    // ------------------------------------------------------------------ explanations

    [Fact]
    public void C09_5_ExplanationsAreSentencesWithNamesAndNumbers()
    {
        var p = Case(AllOres).Plan;
        var floe = p.Steps.Single(s => s.RecipeId == 23);
        Assert.Contains("Refine 4 x Floe", floe.Explanation);
        Assert.Contains("Organics 540 kg", floe.Explanation);
        Assert.Contains("Water 1500 kg", floe.Explanation);
        var g = Goal(p);
        Assert.False(string.IsNullOrWhiteSpace(g.Explanation));
        Assert.Contains("850", g.Explanation);                                           // the deficit
        Assert.All(p.Acquisitions, a => Assert.False(string.IsNullOrWhiteSpace(a.Explanation)));
    }

    [Fact]
    public void C09_5_ExplanationsUseInvariantFormatWithAtMostTwoDecimals()
    {
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        comma.NumberFormat.NumberGroupSeparator = ".";
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = comma;
            CultureInfo.CurrentUICulture = comma;
            var w = Default();
            w.Fuel = 150.3333333;
            var p = Plan(w, TestWorld.Config(AllOres)).Plan;
            var text = AllText(p);
            Assert.DoesNotMatch(new Regex(@"\d,\d"), text);
            Assert.DoesNotMatch(new Regex(@"\d\.\d{3,}"), text);
            Assert.Matches(new Regex(@"\d\.\d"), text);                                  // 188.58 style numbers are there
        }
        finally
        {
            CultureInfo.CurrentCulture = before.CurrentCulture;
            CultureInfo.CurrentUICulture = before.CurrentUICulture;
        }
    }

    // ------------------------------------------------------------------ search limits

    [Fact]
    public void C09_Limits_ReachingMaxExpansionsNeverThrowsAndReportsAProblem()
    {
        var r = Plan(Default(), TestWorld.Config(AllOres), pl: new PlannerLimits(MaxExpansions: 1));
        Assert.True(r.Plan.Problems.Count > 0 || Goal(r.Plan).State == GoalState.Blocked);
    }

    [Fact]
    public void C09_Limits_ATinyMaxDepthDropsStatesAndEndsBlockedWithAProblem()
    {
        var r = Plan(Default(), TestWorld.Config(AllOres), pl: new PlannerLimits(MaxDepth: 1));
        Assert.Equal(GoalState.Blocked, Goal(r.Plan).State);
        Assert.NotEmpty(r.Plan.Problems);
        Assert.Empty(r.Plan.Steps);
    }

    [Fact]
    public void C09_Limits_DefaultsAreFiftyThousandAndTwelve()
    {
        var l = new PlannerLimits();
        Assert.Equal(50_000, l.MaxExpansions);
        Assert.Equal(12, l.MaxDepth);
    }

    // ------------------------------------------------------------------ criterion 15

    private static readonly (string Name, Func<TestWorld, PlannerResult> Run)[] Determinism =
    {
        ("case1", w => Plan(w, TestWorld.Config(null))),
        ("case2", w => Plan(w, TestWorld.Config(AllOres))),
        ("case3", w => Plan(w, TestWorld.Config(new[] { "Bitumen" }))),
        ("case6", w => { w.Add(Oxidiser, 98); return Plan(w, TestWorld.Config(new[] { "Bitumen", "Floe" }, new[] { new ReserveConfig("Oxidiser", 50) })); }),
        ("case7c", w => { w.Add(Organics, 600).Add(Oxidiser, 45); return Plan(w, TestWorld.Config(null)); }),
    };

    private static string Serialize(PlannerResult r) => JsonSerializer.Serialize(new { r.Plan, Active = r.ActiveGoals.OrderBy(x => x).ToList() });

    public static IEnumerable<object[]> DeterminismCases() => Determinism.Select(d => new object[] { d.Name });

    [Theory, MemberData(nameof(DeterminismCases))]
    public void C09_15_ShuffledInputsGiveAnEqualResultAndEachCaseIsFast(string name)
    {
        var run = Determinism.First(d => d.Name == name).Run;
        var baseline = Serialize(run(Default()));
        var rng = new Random(12345);
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 100; i++)
        {
            var w = Default();
            w.Recipes = w.Recipes.OrderBy(_ => rng.Next()).ToList();
            w.FacilitiesOverride = new[] { new Facility(PrinterId, "Emergency Printer", true, null), new Facility(ProcessorId, "Emergency Processor", true, null) }.OrderBy(_ => rng.Next()).ToList();
            var sw = Stopwatch.StartNew();
            var text = Serialize(run(w));
            if (sw.Elapsed < best) best = sw.Elapsed;
            Assert.Equal(baseline, text);
        }
        Assert.True(best < TimeSpan.FromMilliseconds(200), $"{name}: fastest of 100 runs took {best.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void C09_15_ShuffledCargoAndGoalOrderGiveAnEqualResult()
    {
        string Run(Random? rng)
        {
            var w = Default();
            var items = new List<(int, double)> { (Organics, 100), (Oxidiser, 10), (Salts, 50), (Floe, 1) };
            if (rng != null) items = items.OrderBy(_ => rng.Next()).ToList();
            foreach (var (t, q) in items) w.Add(t, q);
            var goals = new List<GoalConfig> { Fuel(), new("ox", "Oxidiser", StockMeasure.Cargo, 20, 20, 3), new("org", "Organics", StockMeasure.Cargo, 50, 100, 2) };
            if (rng != null) goals = goals.OrderBy(_ => rng.Next()).ToList();
            return Serialize(Plan(w, TestWorld.Config(AllOres), goals));
        }
        var baseline = Run(null);
        var random = new Random(99);
        for (var i = 0; i < 30; i++) Assert.Equal(baseline, Run(random));
    }

    [Fact]
    public void C09_15_ThePlannerDoesNotChangeItsInput()
    {
        var w = Default().Add(Floe, 2).Build();
        var cfg = TestWorld.Config(AllOres);
        var goals = new List<GoalConfig> { Fuel() };
        var active = new HashSet<string>();
        var before = JsonSerializer.Serialize(new { w.Cargo, w.Recipes, w.Facilities }) + JsonSerializer.Serialize(goals);
        Planner.Build(new PlannerInput(w, cfg, goals, new TierLimits(null, null, null), active, new Dictionary<(int, int, int), double>()));
        Assert.Equal(before, JsonSerializer.Serialize(new { w.Cargo, w.Recipes, w.Facilities }) + JsonSerializer.Serialize(goals));
        Assert.Empty(active);                                                            // the caller's set is not edited, the result carries the new one
    }

    // ------------------------------------------------------------------ surplus

    private static PlannerResult WithLaser(TestWorld w, LoadedCharge? charge, bool fitted = true)
    {
        var snapshot = w.Build();
        var modules = fitted ? new List<ModuleState> { new(1000000480260, 95317, "Cutting Laser", "Extractor", true, false, true, charge, null) } : new List<ModuleState>();
        return Planner.Build(new PlannerInput(snapshot with { Modules = modules }, TestWorld.Config(AllOres), new[] { Fuel() }, new TierLimits(null, null, null),
            new HashSet<string>(), new Dictionary<(int, int, int), double>()));
    }

    [Fact]
    public void C09_Surplus_NeverContainsAChargeAFittedModuleCanUse()
    {
        const int lens = 99294;
        var w = Default().Add(Salts, 300);
        w.TypeNames[lens] = "Chipped Lens"; w.Units[lens] = MaterialUnit.Units; w.Volumes[lens] = 2.0;
        w.Add(lens, 1);
        foreach (var charge in new LoadedCharge?[] { null, new LoadedCharge(lens, 0.9) })
        {
            var p = WithLaser(w, charge).Plan;
            Assert.DoesNotContain(p.Surplus, s => s.TypeId == lens);              // usable (or undeterminable): never surplus
            Assert.Contains(p.Surplus, s => s.TypeId == Salts);                   // ordinary leftovers still are
        }
    }

    [Fact]
    public void C09_Surplus_AModuleTypeTheBlueprintNamesInCargoIsNeverSurplus()
    {
        var w = Default().Add(95317, 1);                                         // a Cutting Laser lying in the hold
        w.TypeNames[95317] = "Cutting Laser"; w.Units[95317] = MaterialUnit.Units; w.Volumes[95317] = 1.0;
        var goal = new[] { Fuel(), new GoalConfig("build-cutting-laser", "Cutting Laser", StockMeasure.Cargo, 2, 2, 50) };
        var p = Plan(w, TestWorld.Config(AllOres), goal).Plan;
        Assert.DoesNotContain(p.Surplus, s => s.TypeId == 95317);
    }
}
