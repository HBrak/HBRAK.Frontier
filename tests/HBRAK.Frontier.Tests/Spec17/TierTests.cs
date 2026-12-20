using HBRAK.Frontier.Automation.Config;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec17;

public class TierTests
{
    private static readonly string ConfigPath = Path.Combine(Samples.FindRepoRoot(), "config", "automation.yaml");
    private static readonly Lazy<AutomationConfig> Shipped = new(() =>
    {
        var r = ConfigLoader.Load(ConfigPath);
        Assert.True(r.Config != null, string.Join("; ", r.Issues.Select(i => i.Message)));
        return r.Config!;
    });
    private static readonly Lazy<WorldSnapshot> SampleWorld = new(() =>
    {
        using var rig = new WorldRig();
        return rig.Snapshot().GetAwaiter().GetResult();
    });

    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NoLoss = new Dictionary<string, DateTimeOffset>();

    // ------------------------------------------------------------------ worlds

    private static WorldSnapshot Starter() => SampleWorld.Value with { TakenAt = T0 };

    /// <summary>Everything of tiers 1-5 fitted and switched on, can fly, outside the start cloud.</summary>
    private static WorldSnapshot Good(double fuel = 499.4584, double speed = 100)
    {
        var w = SampleWorld.Value;
        var modules = w.Modules.Select(m => m.HasPowerSwitch ? m with { Online = true, OfflineReason = null } : m).ToList();
        for (var i = 0; i < modules.Count; i++)
            if (modules[i].Name == "Cutting Laser") modules[i] = modules[i] with { Charge = new LoadedCharge(99294, null) };
        modules.Add(new ModuleState(2001, 95317, "Cutting Laser", "Extractor", true, false, true, new LoadedCharge(99294, null), null));
        modules.Add(new ModuleState(2002, 95400, "Cargo Hold", "Storage", true, false, false, null, null));
        modules.Add(new ModuleState(2003, 95401, "Cargo Container", "Storage", true, false, false, null, null));
        modules.Add(new ModuleState(2004, 95402, "Assembler", "Manufacturing", true, false, true, null, null));
        modules.Add(new ModuleState(2005, 95500, "Leap", "Propulsion", true, false, true, null, null));
        modules.Add(new ModuleState(2006, 95501, "Leap Booster", "Propulsion", true, false, true, null, null));
        modules.Add(new ModuleState(2007, 95501, "Leap Booster", "Propulsion", true, false, true, null, null));
        var facilities = w.Facilities.Select(f => f with { Online = true }).ToList();   // the Assembler is fitted but not yet a facility: tier 5 is not finished
        var names = new Dictionary<int, string>(w.TypeNames) { [95400] = "Cargo Hold", [95401] = "Cargo Container", [95402] = "Assembler", [95500] = "Leap", [95501] = "Leap Booster" };
        return w with
        {
            TakenAt = T0, ShipPowered = true, Modules = modules, Facilities = facilities, TypeNames = names, CanLeap = true,
            Ship = w.Ship with { MaxSpeed = speed, Speed = 0 },
            Vitals = w.Vitals with { Fuel = fuel, InStartCloud = false, WarpScrambled = false }
        };
    }

    private static WorldSnapshot PowerOff(WorldSnapshot w) =>
        w with { ShipPowered = false, Modules = w.Modules.Select(m => m.HasPowerSwitch ? m with { Online = false } : m).ToList(), Facilities = w.Facilities.Select(f => f with { Online = false }).ToList() };

    private static TierResult Eval(WorldSnapshot w, string? current = null, string? returnTo = null, IReadOnlyDictionary<string, DateTimeOffset>? loss = null, AutomationConfig? cfg = null) =>
        TierEngine.Evaluate(new TierInput(w, cfg ?? Shipped.Value, current, returnTo, loss ?? NoLoss));

    private static TierResult EvalWith(WorldSnapshot w, string? current, AutomationConfig cfg, IReadOnlyList<PlaceRecord>? places = null, IReadOnlyList<(int System, Vec3 At)>? quiet = null,
        IReadOnlySet<string>? errandsDone = null, string? returnTo = null, IReadOnlyDictionary<string, DateTimeOffset>? loss = null) =>
        TierEngine.Evaluate(new TierInput(w, cfg, current, returnTo, loss ?? NoLoss)
        {
            Places = places ?? [], QuietSites = quiet ?? [], ErrandsDone = errandsDone ?? new HashSet<string>()
        });

    private static PlaceRecord Place(string id, string ore, double seen = 1, double mined = 0, int threats = 0, DateTimeOffset? lastThreat = null, DateTimeOffset? depleted = null, int? system = null) =>
        new(id, system ?? SampleWorld.Value.Ship.SolarSystemId, 9001, "rock", new Vec3(0, 0, 0),
            seen > 0 ? new Dictionary<string, double> { [ore] = seen } : new Dictionary<string, double>(),
            mined > 0 ? new Dictionary<string, double> { [ore] = mined } : new Dictionary<string, double>(), mined > 0 ? 10 : 0, threats, lastThreat, T0, depleted);

    /// <summary>User, 2026-12-19, on "Needs you: the base section is not fitted out yet": "Ok... but what does it need from me". Nothing.</summary>
    [Fact]
    public void A_base_section_that_is_not_fitted_out_yet_is_no_question_for_the_user()
    {
        var need = new BuildNeed(TierEngine.FoundBaseId, "base", NeedKind.FoundAssembly, "Root 04", 99225, 1, null, TierEngine.BaseNotFittedOut, "");
        var tier = new TierResult("base", null, null, "", [], [], [], null!, [need], [], new Dictionary<string, DateTimeOffset>());
        var plan = new Plan([], [], [], 0, [], []);
        Assert.NotEqual(NextStepKind.AskUser, NextStepPicker.Pick(tier, plan, []).Kind);
        Assert.Equal(NextStepKind.AskUser, NextStepPicker.Pick(tier with { Needs = [need with { Blocker = "something only a person can do" }] }, plan, []).Kind);
    }

    private static NextStep Next(TierResult t, WorldSnapshot w, AutomationConfig? cfg = null)
    {
        var plan = Planner.Build(new PlannerInput(w, cfg ?? Shipped.Value, t.Goals, t.Limits, new HashSet<string>(), new Dictionary<(int, int, int), double>())).Plan;
        return NextStepPicker.Pick(t, plan, new List<SourceOption>());
    }

    private static TierConfig Tier(string id, IEnumerable<Blueprint>? blueprints = null, IEnumerable<TierCondition>? milestone = null, IEnumerable<TierCondition>? keep = null) =>
        new(id, "Title " + id, new List<TierCondition>(), new List<GoalConfig>(), (blueprints ?? Array.Empty<Blueprint>()).ToList(), new TierLimits(null, null, null),
            (milestone ?? Array.Empty<TierCondition>()).ToList(), (keep ?? new[] { Cond("powered") }).ToList(), "Help of " + id);

    private static TierCondition Cond(string check, params (string K, string V)[] args) => new(check, args.ToDictionary(a => a.K, a => a.V));
    private static Blueprint Ship(params (string Item, int Count)[] modules) =>
        new("ship", modules.Select(m => new ModuleWish(new ItemRef(m.Item, null), m.Count, new List<ItemRef>(), false, null)).ToList(), new List<SectionWish>());

    private static AutomationConfig Custom(params TierConfig[] tiers) => TestWorld.Config() with { Tiers = tiers.ToList() };

    // ------------------------------------------------------------------ the real config folder

    private static readonly string[] TierIds = { "power-up", "get-moving", "leap", "leave-start", "ore-and-fuel", "more-room", "casting", "scout", "assembler", "base", "ship-expansion-1", "ship-expansion-2", "ship-expansion-3", "ship-expansion-4", "ship-expansion-5", "ship-expansion-6", "ship-expansion-7", "base-2", "base-3", "relay", "maintain" };

    [Fact]
    public void C17_TierFilesLoadFromTheRealConfigFolder_NamesMatchIds_AndOrderIsByFileName()
    {
        var files = Directory.GetFiles(Path.Combine(Samples.FindRepoRoot(), "config", "tiers"), "*.yaml").Select(Path.GetFileNameWithoutExtension).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(21, files.Count);                                                    // C6: eleven tiers
        Assert.Matches(@"^\d\d-", files[0]);
        var tiers = Shipped.Value.Tiers;
        Assert.Equal(files.Select(f => f![3..]), tiers.Select(t => t.Id));                  // <nn>-<id>.yaml
        Assert.Equal(TierIds, tiers.Select(t => t.Id));
        Assert.All(tiers, t => Assert.False(string.IsNullOrWhiteSpace(t.Help)));
        Assert.Empty(tiers[^1].Milestone);
        Assert.All(tiers.Take(10), t => Assert.NotEmpty(t.Milestone));
    }

    [Fact]
    public void C17_TheDefaultTiersHaveTheDocumentedContent()
    {
        var t = Shipped.Value.Tiers.ToDictionary(x => x.Id);
        Assert.Contains("top speed", t["get-moving"].Help);
        Assert.Contains(t["power-up"].Milestone, c => c.Check == "powered");
        Assert.Equal(2, t["power-up"].Milestone.Count(c => c.Check == "facility"));
        Assert.DoesNotContain(Shipped.Value.Tiers.SelectMany(x => x.Keep), c => c.Check is "stock" or "source_known" or "quiet_site");

        // 03-leap
        var leap = t["leap"].Blueprints.Single(b => b.Role == "ship");
        Assert.Contains(leap.Modules, m => m.Item.Name == "Leap" && m.Count == 1 && m.Online);
        Assert.Contains(leap.Modules, m => m.Item.Name == "Leap Booster" && m.Count == 2 && m.Online);
        Assert.Equal("can_leap", Assert.Single(t["leap"].Milestone).Check);
        Assert.Contains(t["leap"].Keep, c => c.Check == "module_fitted" && c.Args["item"] == "Leap Booster");
        Assert.Contains(t["leap"].Errands, e => e.Name == "dock_supply" && e.Optional);
        // 04-leave-start
        var slingshot = Assert.Single(t["leave-start"].Errands);
        Assert.Equal("slingshot", slingshot.Name);
        Assert.False(slingshot.Optional);
        Assert.Equal("left_start", Assert.Single(slingshot.DoneWhen).Check);
        // 05-ore-and-fuel
        var ore = t["ore-and-fuel"];
        Assert.Equal(new GoalConfig("oxidiser", "Oxidiser", StockMeasure.Cargo, 20, 100, 10), ore.Stock.Single(g => g.Id == "oxidiser"));
        Assert.Equal(new GoalConfig("salve", "Thermal Salve", StockMeasure.Cargo, 2, 5, 20), ore.Stock.Single(g => g.Id == "salve"));
        var oreShip = ore.Blueprints.Single(b => b.Role == "ship");
        Assert.Contains(oreShip.Modules, m => m.Item.Name == "Displacement Shield" && m.Count == 1);
        Assert.Contains(oreShip.Modules, m => m.Item.Name == "Anchor" && m.Item.TypeId == 99419 && m.Count == 1);
        Assert.Equal(new[] { "dock_supply", "slingshot", "scout" }, ore.Errands.Select(e => e.Name));
        Assert.Equal(new[] { true, true, false }, ore.Errands.Select(e => e.Optional));
        Assert.Contains(ore.Milestone, c => c.Check == "stock" && c.Args["item"] == "D-Fuel" && c.Args["at_least"] == "1000");
        Assert.Contains(ore.Milestone, c => c.Check == "can_mine");
        Assert.Contains(ore.Milestone, c => c.Check == "source_known");
        // 06-more-room
        Assert.Equal("300", t["more-room"].Milestone.Single().Args["at_least"]);
        Assert.Equal("cargo_capacity", t["more-room"].Keep.Single().Check);
        // 07-casting
        var cast = t["casting"];
        Assert.Equal(new GoalConfig("inoculation", "Homeostatic Inoculation", StockMeasure.Cargo, 1, 2, 60), Assert.Single(cast.Stock));
        Assert.Contains(cast.Blueprints.Single(b => b.Role == "ship").Modules, m => m.Item.Name == "Torchlighter" && m.Online);
        Assert.Contains(cast.Blueprints.Single(b => b.Role == "ship").Modules, m => m.Item.Name == "Cast Torch" && m.Online);
        Assert.Equal(new[] { "loot_container", "cut_debris" }, cast.Errands.Select(e => e.Name));
        Assert.Equal("10", cast.Errands.Single(e => e.Name == "cut_debris").Args["pieces"]);
        Assert.Equal("can_cast", Assert.Single(cast.Milestone).Check);
        Assert.Contains(cast.Keep, c => c.Check == "module_fitted" && c.Args["item"] == "Torchlighter" && c.Args["role"] == "any");
        // 08-scout
        var scout = t["scout"];
        Assert.Equal(4, scout.Milestone.Count);
        Assert.Contains(scout.Milestone, c => c.Check == "module_fitted" && c.Args["item"] == "Cast Torch" && c.Args["count"] == "2");
        Assert.Contains(scout.Blueprints.Single().Modules, m => m.Item.TypeId == 95316);
        Assert.Contains(scout.Milestone, c => c.Check == "quiet_site");
        Assert.Equal(2, scout.Milestone.Count(c => c.Check == "source_known"));
        Assert.Contains(scout.Errands, e => e.Name == "scout" && !e.Optional);
        Assert.Contains(scout.Keep, c => c.Check == "module_fitted" && c.Args["item"] == "Cast Torch" && c.Args["role"] == "any");
        // 09-assembler
        var asm = t["assembler"].Blueprints.Single(b => b.Role == "ship");
        Assert.Contains(asm.Modules, m => m.Item.Name == "Emergency Assembler" && m.Count == 1 && m.Online);
        Assert.Contains(asm.Modules, m => m.Item.Name == "Cutting Laser" && m.Count == 2 && m.Online);
        Assert.Contains(t["assembler"].Milestone, c => c.Check == "facility" && c.Args["item"] == "Emergency Assembler");
        Assert.Contains(t["assembler"].Keep, c => c.Check == "module_fitted" && c.Args["item"] == "Emergency Assembler" && c.Args["role"] == "any");
        // 10, 11
        Assert.Contains(t["base"].Blueprints, b => b.Role == "base");
        foreach (var tier in new[] { "scout", "assembler", "base", "ship-expansion-1", "ship-expansion-2", "ship-expansion-3", "ship-expansion-4", "ship-expansion-5", "ship-expansion-6", "ship-expansion-7", "base-2", "base-3", "relay", "maintain" }) Assert.NotEmpty(t[tier].Blueprints.Single(b => b.Role == "ship").Modules);      // every late tier has a fitting goal
        Assert.Empty(t["maintain"].Milestone);
    }

    // ------------------------------------------------------------------ criterion 1

    [Fact]
    public void C17_1_FromTheSamplesTheTierIsPowerUpWithItsMilestoneAndNeeds()
    {
        var r = Eval(Starter());
        Assert.Equal("power-up", r.TierId);
        Assert.False(string.IsNullOrWhiteSpace(r.Reason));
        Assert.Equal(Truth.False, r.Milestone.Single(m => m.Condition.Check == "powered").Truth);
        var facilities = r.Milestone.Where(m => m.Condition.Check == "facility").ToList();
        Assert.Equal(2, facilities.Count);
        Assert.All(facilities, f => Assert.Equal(Truth.False, f.Truth));

        foreach (var item in new[] { "Emergency Generator", "Cutting Laser", "Emergency Processor", "Emergency Printer" })
            Assert.Contains(r.Needs, n => n.Kind == NeedKind.BringOnline && n.ItemName == item);
        Assert.Contains(r.Needs, n => n.Kind == NeedKind.LoadCharge && (n.ItemName + n.Explanation).Contains("Cutting Laser"));
        Assert.All(r.Needs.Where(n => n.Kind == NeedKind.BringOnline && n.ItemName != "Emergency Generator"),
            n => Assert.Contains("main power is off", n.Blocker ?? "", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(r.Goals, g => g.Id.StartsWith("build-"));                    // modules are fitted: nothing to obtain
    }

    [Fact]
    public void C17_1_TheNextStepIsAboutMainPowerAndNamesTheTier()
    {
        var w = Starter();
        var step = Next(Eval(w), w);
        Assert.Contains("power", step.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(step.Text.Contains("power-up", StringComparison.OrdinalIgnoreCase) || step.Text.Contains("Power up the starter ship"), step.Text);
        Assert.NotEqual(NextStepKind.Done, step.Kind);
    }

    [Fact]
    public void C17_1_TheUpkeepFuelGoalIsInTheGoalsFromTheStart()
    {
        var r = Eval(Starter());
        Assert.Contains(r.Goals, g => g.Id == "fuel" && g.Measure == StockMeasure.TankAndCargo);
        Assert.DoesNotContain(r.Goals, g => g.Id == "lenses");                          // from_tier ore-and-fuel: not yet
    }

    // ------------------------------------------------------------------ criterion 2

    private static WorldSnapshot PoweredStarter(double speed)
    {
        var w = Good(speed: speed);
        return w with
        {
            Modules = w.Modules.Where(m => m.Name is not ("Cargo Hold" or "Cargo Container" or "Assembler" or "Leap" or "Leap Booster") && m.ModuleId != 2001).ToList(),
            Facilities = w.Facilities.Where(f => f.Name != "Assembler").ToList(),
            CanLeap = false,
            Vitals = w.Vitals with { InStartCloud = true }
        };
    }

    [Fact]
    public void C17_2_PowerOnFacilitiesOnLensLoadedAndNoSpeedGivesGetMovingAndAnAskUserWithTheHelp()
    {
        var w = PoweredStarter(0);
        var r = Eval(w);
        Assert.Equal("get-moving", r.TierId);
        var step = Next(r, w);
        Assert.Equal(NextStepKind.AskUser, step.Kind);
        Assert.Contains("Switch on main power and see if the ship gets a top speed", step.Text);
        Assert.Contains("get-moving", step.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C17_2_WithASpeedTheNextEvaluationMovesOnToLeap()
    {
        var w = PoweredStarter(100);
        var r = Eval(w, current: "get-moving");
        Assert.Equal("leap", r.TierId);                                                  // C6: the new third tier
        Assert.Equal("get-moving", r.PreviousTierId);
        var step = Next(r, w);
        Assert.NotEqual(NextStepKind.Done, step.Kind);
        Assert.Contains("leap", step.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C17_2_AdvancingIsOneTierPerEvaluation()
    {
        var w = Good();
        var r = Eval(w, current: "power-up");
        Assert.Equal("get-moving", r.TierId);                                           // not straight to the end
    }

    // ------------------------------------------------------------------ criterion 3 and the stock dip rule

    [Fact]
    public void C17_3_FuelDroppingToZeroInTierSixKeepsTierSixAndTheFuelUpkeepGoalIsActive()
    {
        var r = Eval(Good(fuel: 0), current: "more-room");
        Assert.Equal("more-room", r.TierId);
        Assert.Null(r.ReturnTo);
        Assert.Contains(r.Goals, g => g.Id == "fuel");
        Assert.DoesNotContain(r.LossSince.Keys, k => !k.StartsWith("$"));          // no tier is marked as lost (the engine keeps its own "$ship" note here)
    }

    [Fact]
    public void C17_3_NoTierFallsBackBecauseOfAStockDip_ExaminedOverSeveralEvaluations()
    {
        var current = "more-room";
        string? returnTo = null;
        IReadOnlyDictionary<string, DateTimeOffset> loss = NoLoss;
        foreach (var fuel in new[] { 800.0, 0, 0, 5, 0 })
            for (var i = 0; i < 3; i++)
            {
                var w = Good(fuel) with { TakenAt = T0.AddSeconds(30 * i) };
                var r = Eval(w, current, returnTo, loss);
                Assert.Equal("more-room", r.TierId);
                (current, returnTo, loss) = (r.TierId, r.ReturnTo, r.LossSince);
            }
    }

    [Fact]
    public void C17_3_ADroppedStockInTierFourKeepsTierFourBecauseItsMilestoneIsOpenAgain()
    {
        var r = Eval(Good(fuel: 0), current: "ore-and-fuel");
        Assert.Equal("ore-and-fuel", r.TierId);
        Assert.Contains(r.Milestone, m => m.Condition.Check == "stock" && m.Truth == Truth.False);
    }

    [Fact]
    public void C17_3_AMilestoneThatWasMetHandsOverOnceAndAFallingStockDoesNotMoveBack()
    {
        // custom tiers: the milestone of t1 is a stock check, t2 only keeps power
        var cfg = Custom(Tier("t1", milestone: new[] { Cond("stock", ("item", "D-Fuel"), ("at_least", "600"), ("measure", "tank_and_cargo")) }), Tier("t2"));
        var up = Eval(Good(fuel: 800), current: "t1", cfg: cfg);
        Assert.Equal("t2", up.TierId);
        var after = Eval(Good(fuel: 0), current: up.TierId, cfg: cfg);
        Assert.Equal("t2", after.TierId);
    }

    // ------------------------------------------------------------------ criterion 4 and 5: fall back

    [Fact]
    public void C17_4_PowerGoingOffInTierSixFallsBackOnlyAfterASecondEvaluationTenSecondsLater_AndGoesStraightBack()
    {
        var good = Good();
        Assert.Equal("more-room", Eval(good, "more-room").TierId);

        var off = PowerOff(good);
        var first = Eval(off, "more-room");
        Assert.Equal("more-room", first.TierId);                                       // one evaluation keeps the tier
        Assert.NotEmpty(first.LossSince);

        var tooSoon = Eval(off with { TakenAt = T0.AddSeconds(5) }, first.TierId, first.ReturnTo, first.LossSince);
        Assert.Equal("more-room", tooSoon.TierId);

        var second = Eval(off with { TakenAt = T0.AddSeconds(11) }, first.TierId, first.ReturnTo, first.LossSince);
        Assert.Equal("power-up", second.TierId);
        Assert.Equal("more-room", second.ReturnTo);

        var back = Eval(good with { TakenAt = T0.AddSeconds(20) }, second.TierId, second.ReturnTo, second.LossSince);
        Assert.Equal("more-room", back.TierId);                                        // straight back, no milestone is redone
        Assert.Null(back.ReturnTo);
    }

    [Fact]
    public void C17_4_AnUnknownCheckIsNeverCountedAsLost()
    {
        var off = PowerOff(Good());                                                      // can_fly is Unknown while power is off
        var r = Eval(off, "leave-start");
        var later = Eval(off with { TakenAt = T0.AddMinutes(5) }, "leave-start", r.ReturnTo, r.LossSince);
        Assert.NotEqual("get-moving", later.TierId);
        Assert.Contains(later.TierId, new[] { "leave-start", "power-up" });
    }

    [Fact]
    public void C17_5_ANewStarterShipInTierSevenLeadsToTheEarliestTierWhoseKeepFails()
    {
        var starter = Starter();
        var first = Eval(starter, "base");
        var second = Eval(starter with { TakenAt = T0.AddSeconds(11) }, first.TierId, first.ReturnTo, first.LossSince);
        Assert.Equal("power-up", second.TierId);
        Assert.Equal("base", second.ReturnTo);
    }

    [Fact]
    public void C17_5_AChangedShipIdClearsTheReturnTo()
    {
        var starter = Starter();
        var first = Eval(starter, "base");
        var second = Eval(starter with { TakenAt = T0.AddSeconds(11) }, first.TierId, first.ReturnTo, first.LossSince);
        var otherShip = starter with { TakenAt = T0.AddSeconds(30), Ship = starter.Ship with { ShipItemId = 42 } };
        var third = Eval(otherShip, second.TierId, second.ReturnTo, second.LossSince);
        Assert.NotEqual("base", third.ReturnTo);
    }

    // ------------------------------------------------------------------ criterion 6

    [Fact]
    public void C17_6_StartingWithEverythingOfTiersOneToFiveGivesTierFiveOrLaterWithNothingOnDisk()
    {
        var order = Shipped.Value.Tiers.Select(t => t.Id).ToList();
        var r = Eval(Good(), current: null);
        Assert.True(order.IndexOf(r.TierId) >= order.IndexOf("ore-and-fuel"), r.TierId);            // more-room needs 300 m3, so the run of keeps ends at tier 5
        Assert.Equal(r.TierId, Eval(Good(), current: null).TierId);                      // deterministic, nothing remembered
    }

    [Fact]
    public void C17_6_StartingFromTheStarterShipStartsAtTheFirstTier()
    {
        Assert.Equal("power-up", Eval(Starter(), null).TierId);
    }

    [Fact]
    public void C17_6_AtStartOnlyTheUnbrokenRunOfKeepsCounts()
    {
        // leave-start's keep (left the start cloud) is false, so the run ends at tier 3 (leap) even though the keeps of tier 5 are true; its milestone holds: the next tier
        var w = Good();
        var inCloud = w with { Vitals = w.Vitals with { InStartCloud = true } };
        var r = Eval(inCloud, null);
        Assert.Equal("leave-start", r.TierId);
    }

    [Fact]
    public void C17_AC6_C5_TheWildernessShipWithPowerOnStartsInLeapBecauseItCanFlyButHasNoLeapBooster()
    {
        var w = PoweredStarter(78) with { Vitals = PoweredStarter(78).Vitals with { InStartCloud = false } };
        Assert.Equal("leap", Eval(w, null).TierId);
        Assert.Equal("leap", Eval(w, null).TierId);                                        // nothing remembered, same answer
    }

    // ------------------------------------------------------------------ criterion 7: blueprint

    private static WorldSnapshot WithThrusters(int fitted, int inCargo)
    {
        var w = Good();
        var modules = w.Modules.ToList();
        for (var i = 0; i < fitted; i++) modules.Add(new ModuleState(3000 + i, 95326, "Thruster", "Propulsion", true, false, true, null, null));
        var cargo = w.Cargo.ToList();
        if (inCargo > 0) cargo.Add(new CargoStack(4000, 95326, "Thruster", inCargo, MaterialUnit.Units, 1, false, 1000000480266));
        return w with { Modules = modules, Cargo = cargo };
    }

    private static AutomationConfig ThrusterConfig() => Custom(Tier("t", new[] { Ship(("Thruster", 2)) }));

    [Fact]
    public void C17_7_TwoWantedOneFittedOneInCargo_OneInstallModuleAndNoGoal()
    {
        var r = Eval(WithThrusters(1, 1), "t", cfg: ThrusterConfig());
        var need = Assert.Single(r.Needs, n => n.ItemName == "Thruster");
        Assert.Equal(NeedKind.InstallModule, need.Kind);
        Assert.DoesNotContain(r.Goals, g => g.Id.StartsWith("build-"));
        Assert.Equal("ship", need.Role);
    }

    [Fact]
    public void C17_7_TwoWantedOneFittedNoneInCargo_ObtainOneAndAGoalWithMinimumEqualTarget()
    {
        var r = Eval(WithThrusters(1, 0), "t", cfg: ThrusterConfig());
        var need = Assert.Single(r.Needs, n => n.ItemName == "Thruster");
        Assert.Equal(NeedKind.ObtainItem, need.Kind);
        Assert.Equal(1, need.Count);
        var goal = Assert.Single(r.Goals, g => g.Id.StartsWith("build-"));
        Assert.Equal("build-thruster", goal.Id);
        Assert.Equal(1, goal.Minimum);
        Assert.Equal(1, goal.Target);
        Assert.Equal(StockMeasure.Cargo, goal.Measure);
        Assert.Equal(50, goal.Priority);
    }

    [Fact]
    public void C17_7_NothingFittedNothingInCargo_ObtainTwo()
    {
        var r = Eval(WithThrusters(0, 0), "t", cfg: ThrusterConfig());
        var goal = Assert.Single(r.Goals, g => g.Id == "build-thruster");
        Assert.Equal(2, goal.Target);
        Assert.Equal(2, r.Needs.Single(n => n.Kind == NeedKind.ObtainItem).Count);
    }

    [Fact]
    public void C17_7_EnoughFittedMeansNoNeedAtAll_MoreThanWantedIsFine()
    {
        foreach (var fitted in new[] { 2, 3 })
        {
            var r = Eval(WithThrusters(fitted, 0), "t", cfg: ThrusterConfig());
            Assert.DoesNotContain(r.Needs, n => n.ItemName == "Thruster");
            Assert.DoesNotContain(r.Goals, g => g.Id.StartsWith("build-"));
        }
    }

    [Fact]
    public void C17_7_BlueprintGoalsFollowTheListOrderInPriority()
    {
        var cfg = Custom(Tier("t", new[] { Ship(("Thruster", 1), ("Hatch", 3)) }));
        var w = Good();
        var r = Eval(w with { Modules = w.Modules.Where(m => m.Name != "Hatch").ToList() }, "t", cfg: cfg);
        var thruster = r.Goals.Single(g => g.Id == "build-thruster");
        var hatch = r.Goals.Single(g => g.Id == "build-hatch");
        Assert.Equal(50, thruster.Priority);
        Assert.Equal(51, hatch.Priority);
    }

    [Fact]
    public void C17_7_AFittedButOfflineModuleThatShouldBeOnlineNeedsBringingOnline()
    {
        var cfg = Custom(Tier("t", new[] { new Blueprint("ship", new[] { new ModuleWish(new ItemRef("Cutting Laser", null), 1, new List<ItemRef>(), true, null) }, new List<SectionWish>()) }));
        var w = Good();
        var offline = w with { Modules = w.Modules.Select(m => m.Name == "Cutting Laser" ? m with { Online = false, OfflineReason = "No energy" } : m).ToList() };
        var r = Eval(offline, "t", cfg: cfg);
        var need = r.Needs.First(n => n.ItemName == "Cutting Laser");
        Assert.Equal(NeedKind.BringOnline, need.Kind);
        Assert.Contains("No energy", need.Explanation);
    }

    [Fact]
    public void C17_7_WhileMainPowerIsOffEveryBringOnlineNeedIsBlockedByIt()
    {
        var r = Eval(PowerOff(Good()), "power-up");
        Assert.All(r.Needs.Where(n => n.Kind == NeedKind.BringOnline && n.ItemName != "Emergency Generator"), n => Assert.Contains("main power is off", n.Blocker ?? "", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C17_TypeIdBeatsName_AnotherTypeWithTheSameNameNeverSatisfiesIt()
    {
        var wanted = new Blueprint("ship", new[] { new ModuleWish(new ItemRef("Anchor", 99419), 1, new List<ItemRef>(), false, null) }, new List<SectionWish>());
        var cfg = Custom(Tier("t", new[] { wanted }));
        var w = Good();
        var names = new Dictionary<int, string>(w.TypeNames) { [99419] = "Anchor", [99000] = "Anchor" };

        var wrong = w with { TypeNames = names, Modules = w.Modules.Append(new ModuleState(5000, 99000, "Anchor", "Anchor", true, false, false, null, null)).ToList() };
        var r = Eval(wrong, "t", cfg: cfg);
        Assert.Contains(r.Needs, n => n.ItemName == "Anchor" && n.Kind == NeedKind.ObtainItem);

        var right = w with { TypeNames = names, Modules = w.Modules.Append(new ModuleState(5001, 99419, "Anchor", "Anchor", true, false, false, null, null)).ToList() };
        Assert.DoesNotContain(Eval(right, "t", cfg: cfg).Needs, n => n.ItemName == "Anchor");
    }

    // ------------------------------------------------------------------ criterion 8: unknown names

    private static AutomationConfig Unknown() => Custom(
        Tier("t1", new[] { Ship(("Thruster", 1)) }, new[] { Cond("powered") }),
        Tier("t2", new[] { Ship(("Unobtainium", 1)) }));

    [Fact]
    public void C17_8_AnUnknownNameInTheCurrentTierIsBlockedWithTheDocumentedTextAndTheUserIsAsked()
    {
        var cfg = Custom(Tier("t", new[] { Ship(("Unobtainium", 1)) }));
        var r = Eval(Good(), "t", cfg: cfg);
        var need = Assert.Single(r.Needs, n => n.ItemName == "Unobtainium");
        Assert.Contains("no fitted facility shows Unobtainium; check the spelling or fit the facility that makes it", need.Blocker);
        Assert.NotEmpty(r.Requests);
        Assert.DoesNotContain(r.Goals, g => g.Id.StartsWith("build-"));
    }

    [Fact]
    public void C17_8_AnUnknownNameInALaterTierIsInformationOnly()
    {
        var w = PowerOff(Good());
        var r = Eval(w, "t1", cfg: Unknown());
        Assert.Equal("t1", r.TierId);
        Assert.DoesNotContain(r.Needs, n => n.ItemName == "Unobtainium");
        Assert.DoesNotContain(r.Goals, g => g.Id.Contains("unobtainium"));
    }

    // ------------------------------------------------------------------ criterion 10: other assemblies

    [Fact]
    public void C17_10_ABaseBlueprintWhileAboardTheShipIsListedAsBlockedAndCreatesNoGoal()
    {
        var baseBlueprint = new Blueprint("base", new[] { new ModuleWish(new ItemRef("Hatch", null), 1, new List<ItemRef>(), false, null) }, new List<SectionWish>());
        var cfg = Custom(Tier("t", new[] { Ship(("Thruster", 1)), baseBlueprint }));
        var r = Eval(WithThrusters(1, 0), "t", cfg: cfg);
        var need = Assert.Single(r.Needs, n => n.Role == "base");
        Assert.Contains("M7", need.Blocker ?? "");
        Assert.Contains("handled after milestone M7", need.Blocker ?? "");
        Assert.DoesNotContain(r.Goals, g => g.Id.StartsWith("build-"));
    }

    [Fact]
    public void C17_10_TheShippedBaseTierCreatesNoGoalsFromItsBlueprint()
    {
        var r = Eval(Good(), "base");
        Assert.All(r.Goals.Where(g => g.Id.StartsWith("build-")), g => Assert.Contains(r.Needs, n => n.Role == "ship" && g.Id.EndsWith(n.Id["ship-".Length..^"-obtain".Length])));   // only the ship's own fit
        Assert.All(r.Needs.Where(n => n.Role == "base"), n => Assert.NotNull(n.Blocker));
    }

    // ------------------------------------------------------------------ criterion 11: next step

    public static IEnumerable<object[]> Scenarios() => new[]
    {
        new object[] { "starter" }, new object[] { "powered-no-speed" }, new object[] { "speed" }, new object[] { "good" }, new object[] { "dip" }, new object[] { "fallen" },
        new object[] { "unknown-item" }, new object[] { "install" }, new object[] { "obtain" }, new object[] { "base-role" }, new object[] { "done" }
    };

    private static (TierResult R, WorldSnapshot W, AutomationConfig C) Build(string name)
    {
        var cfg = Shipped.Value;
        switch (name)
        {
            case "starter": { var w = Starter(); return (Eval(w), w, cfg); }
            case "powered-no-speed": { var w = PoweredStarter(0); return (Eval(w), w, cfg); }
            case "speed": { var w = PoweredStarter(100); return (Eval(w, "get-moving"), w, cfg); }
            case "good": { var w = Good(); return (Eval(w), w, cfg); }
            case "dip": { var w = Good(0); return (Eval(w, "more-room"), w, cfg); }
            case "fallen": { var w = Starter(); var a = Eval(w, "base"); return (Eval(w with { TakenAt = T0.AddSeconds(11) }, a.TierId, a.ReturnTo, a.LossSince), w, cfg); }
            case "unknown-item": { var c = Custom(Tier("t", new[] { Ship(("Unobtainium", 1)) })); var w = Good(); return (Eval(w, "t", cfg: c), w, c); }
            case "install": { var w = WithThrusters(1, 1); return (Eval(w, "t", cfg: ThrusterConfig()), w, ThrusterConfig()); }
            case "obtain": { var w = WithThrusters(1, 0); return (Eval(w, "t", cfg: ThrusterConfig()), w, ThrusterConfig()); }
            case "base-role":
                {
                    var c = Custom(Tier("t", new[] { new Blueprint("base", new[] { new ModuleWish(new ItemRef("Hatch", null), 1, new List<ItemRef>(), false, null) }, new List<SectionWish>()) }));
                    var w = Good();
                    return (Eval(w, "t", cfg: c), w, c);
                }
            default: { var c = Custom(Tier("t")); var w = Good(); return (Eval(w, "t", cfg: c), w, c); }
        }
    }

    [Theory, MemberData(nameof(Scenarios))]
    public void C17_11_NextStepPickerAlwaysGivesAStepThatNamesTheTier(string scenario)
    {
        var (r, w, cfg) = Build(scenario);
        var step = Next(r, w, cfg);
        Assert.NotNull(step);
        Assert.False(string.IsNullOrWhiteSpace(step.Text));
        Assert.True(Enum.IsDefined(step.Kind));
        Assert.True(step.Text.Contains(r.TierId, StringComparison.OrdinalIgnoreCase) || step.Text.Contains("Title " + r.TierId) || cfg.Tiers.Any(t => t.Id == r.TierId && step.Text.Contains(t.Title)),
            $"{scenario}: the text should name tier {r.TierId}: {step.Text}");
    }

    [Fact]
    public void C17_11_WhenEverythingIsMetTheStepIsDone()
    {
        var (r, w, cfg) = Build("done");
        Assert.Equal(NextStepKind.Done, Next(r, w, cfg).Kind);
    }

    [Fact]
    public void C17_11_ABlockedUnknownItemAsksTheUser()
    {
        var (r, w, cfg) = Build("unknown-item");
        Assert.Equal(NextStepKind.AskUser, Next(r, w, cfg).Kind);
    }

    [Fact]
    public void C17_11_AnItemToObtainWithNoSourceKnownIsSomethingTheUserIsToldAbout()
    {
        var (r, w, cfg) = Build("obtain");
        var step = Next(r, w, cfg);
        Assert.Contains(step.Kind, new[] { NextStepKind.Obtain, NextStepKind.AskUser });
        Assert.Contains("Thruster", step.Text);
    }

    [Fact]
    public void C17_11_AnItemInCargoIsInstalled_WordedAsWhatTheAppWouldDo()
    {
        var (r, w, cfg) = Build("install");
        var step = Next(r, w, cfg);
        Assert.Contains(step.Kind, new[] { NextStepKind.AppAction, NextStepKind.AskUser });
        Assert.Contains("Thruster", step.Text);
    }

    // ------------------------------------------------------------------ C5: errands, places, role any

    private static ErrandWish Errand(string name, bool optional, params TierCondition[] doneWhen) =>
        new(name, new Dictionary<string, string>(), doneWhen.ToList(), optional);

    private static AutomationConfig ErrandConfig(params ErrandWish[] errands) => Custom(Tier("t") with { Errands = errands.ToList() });

    [Fact]
    public void C17_AC12_C5_two_open_errands_give_two_needs_and_the_second_is_blocked_by_the_first()
    {
        var cfg = ErrandConfig(Errand("dock_supply", false, Cond("module_fitted", ("item", "Displacement Shield"))), Errand("loot_container", false, Cond("module_fitted", ("item", "Cast Torch"))));
        var r = EvalWith(Good(), "t", cfg);
        var errands = r.Needs.Where(n => n.Kind == NeedKind.Errand).ToList();
        Assert.Equal(2, errands.Count);
        Assert.Equal(new[] { "errand-t-dock_supply", "errand-t-loot_container" }, errands.Select(n => n.Id));
        Assert.Null(errands[0].Blocker);
        Assert.NotNull(errands[1].Blocker);
        Assert.Equal("dock_supply", errands[0].Errand!.Name);
    }

    [Fact]
    public void C17_AC12_C5_an_optional_errand_that_is_in_errands_done_gives_no_need()
    {
        var cfg = ErrandConfig(Errand("dock_supply", true, Cond("module_fitted", ("item", "Displacement Shield"))));
        Assert.Single(EvalWith(Good(), "t", cfg).Needs, n => n.Kind == NeedKind.Errand);
        var done = EvalWith(Good(), "t", cfg, errandsDone: new HashSet<string> { "errand-t-dock_supply" });
        Assert.DoesNotContain(done.Needs, n => n.Kind == NeedKind.Errand);
    }

    [Fact]
    public void C17_AC12_C5_an_errand_whose_done_when_holds_gives_no_need()
    {
        var cfg = ErrandConfig(Errand("slingshot", false, Cond("left_start")));
        Assert.DoesNotContain(EvalWith(Good(), "t", cfg).Needs, n => n.Kind == NeedKind.Errand);
        var inCloud = Good() with { Vitals = Good().Vitals with { InStartCloud = true } };
        Assert.Contains(EvalWith(inCloud, "t", cfg).Needs, n => n.Kind == NeedKind.Errand && n.Id == "errand-t-slingshot");
    }

    [Fact]
    public void C17_C5_a_tier_with_an_open_errand_is_not_left_although_its_milestone_holds()
    {
        var tier = Tier("t1", milestone: new[] { Cond("powered") }) with { Errands = new[] { Errand("slingshot", false, Cond("left_start")) } };
        var cfg = Custom(tier, Tier("t2"));
        var inCloud = Good() with { Vitals = Good().Vitals with { InStartCloud = true } };
        Assert.Equal("t1", EvalWith(inCloud, "t1", cfg).TierId);
        Assert.Equal("t2", EvalWith(Good(), "t1", cfg).TierId);                           // the errand is done
        Assert.Equal("t2", EvalWith(inCloud, "t1", cfg, errandsDone: new HashSet<string> { "errand-t1-slingshot" }).TierId);
    }

    [Fact]
    public void C17_AC13_C5_an_assembler_only_on_the_known_base_satisfies_module_fitted_with_role_any_and_not_with_the_default_role()
    {
        var w = Good();
        w = w with { Modules = w.Modules.Where(m => m.Name != "Assembler").ToList() };
        var baseSeen = new RememberedAssembly("base", 777, w.Ship.SolarSystemId, new Vec3(1, 2, 3),
            new[] { new ModuleState(8001, 95402, "Assembler", "Manufacturing", true, false, true, null, null) }, new List<SectionState>(), new List<CargoStack>(), T0);
        var withBase = w with { OtherAssemblies = new[] { baseSeen } };
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Assembler"), ("role", "any")), withBase).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Assembler")), withBase).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Assembler"), ("role", "ship")), withBase).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Assembler"), ("role", "any")), w).Truth);   // no base known
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Assembler"), ("role", "base")), withBase).Truth);
    }

    [Fact]
    public void C17_AC13_C5_a_machine_that_moved_to_the_base_is_not_a_loss_for_a_keep_with_role_any()
    {
        var keep = new[] { Cond("module_fitted", ("item", "Assembler"), ("role", "any")) };
        var cfg = Custom(Tier("t1", milestone: new[] { Cond("powered") }, keep: keep), Tier("t2", keep: keep));
        var w = Good();
        w = w with { Modules = w.Modules.Where(m => m.Name != "Assembler").ToList() };
        var baseSeen = new RememberedAssembly("base", 777, w.Ship.SolarSystemId, null,
            new[] { new ModuleState(8001, 95402, "Assembler", "Manufacturing", true, false, true, null, null) }, new List<SectionState>(), new List<CargoStack>(), T0);
        var later = w with { OtherAssemblies = new[] { baseSeen } };
        var first = EvalWith(later, "t2", cfg);
        var second = EvalWith(later with { TakenAt = T0.AddSeconds(30) }, first.TierId, cfg, returnTo: first.ReturnTo, loss: first.LossSince);
        Assert.Equal("t2", second.TierId);
        Assert.DoesNotContain(second.LossSince.Keys, k => !k.StartsWith("$"));
    }

    private static AutomationConfig SourceConfig(params string[] ores) =>
        Custom(Tier("t1", milestone: new[] { Cond("source_known", ("any_of", string.Join(",", ores))) }), Tier("t2"));

    private static string SourceTier(IReadOnlyList<PlaceRecord> places, params string[] ores) =>
        EvalWith(Good(), "t1", SourceConfig(ores), places).TierId;

    [Fact]
    public void C17_AC14_C5_source_known_is_true_for_a_place_with_the_ore_seen_or_mined()
    {
        Assert.Equal("t2", SourceTier(new[] { Place("p", "Floe", seen: 1) }, "Floe"));
        Assert.Equal("t2", SourceTier(new[] { Place("p", "Floe", seen: 0, mined: 30) }, "Floe"));
        Assert.Equal("t2", SourceTier(new[] { Place("p", "Bitumen") }, "Floe", "Bitumen"));                   // any_of
        Assert.Equal("t1", SourceTier(new[] { Place("p", "Bitumen") }, "Floe"));
        Assert.Equal("t1", SourceTier(Array.Empty<PlaceRecord>(), "Floe"));
    }

    [Fact]
    public void C17_AC14_C5_source_known_is_false_when_the_only_place_is_blocked_by_a_threat_or_depleted()
    {
        var threat = Place("p", "Floe", threats: 2, lastThreat: T0.AddHours(-1));
        Assert.Equal("t1", SourceTier(new[] { threat }, "Floe"));
        Assert.Equal("t1", SourceTier(new[] { Place("p", "Floe", depleted: T0.AddHours(-1)) }, "Floe"));
        Assert.Equal("t2", SourceTier(new[] { threat, Place("q", "Floe") }, "Floe"));                          // another, quiet place is enough
        Assert.Equal("t2", SourceTier(new[] { Place("p", "Floe", threats: 2, lastThreat: T0.AddHours(-30)) }, "Floe"));   // a threat older than 24 h no longer blocks
    }

    [Fact]
    public void C17_AC14_C5_a_place_in_another_system_does_not_count()
    {
        Assert.Equal("t1", SourceTier(new[] { Place("p", "Floe", system: 1) }, "Floe"));
    }

    [Fact]
    public void C17_AC14_C5_losing_the_source_later_never_moves_back_a_tier()
    {
        var cfg = SourceConfig("Floe");
        var up = EvalWith(Good(), "t1", cfg, new[] { Place("p", "Floe") });
        Assert.Equal("t2", up.TierId);
        var threatened = new[] { Place("p", "Floe", threats: 3, lastThreat: T0.AddMinutes(-5)) };
        var after = EvalWith(Good() with { TakenAt = T0.AddMinutes(1) }, up.TierId, cfg, threatened);
        Assert.Equal("t2", after.TierId);
        var again = EvalWith(Good() with { TakenAt = T0.AddMinutes(5) }, after.TierId, cfg, threatened, returnTo: after.ReturnTo, loss: after.LossSince);
        Assert.Equal("t2", again.TierId);
    }

    [Fact]
    public void C17_C5_quiet_site_is_true_only_with_a_quiet_site_in_this_system()
    {
        var cfg = Custom(Tier("t1", milestone: new[] { Cond("quiet_site") }), Tier("t2"));
        var w = Good();
        Assert.Equal("t1", EvalWith(w, "t1", cfg).TierId);
        Assert.Equal("t1", EvalWith(w, "t1", cfg, quiet: new[] { (w.Ship.SolarSystemId + 1, new Vec3(1, 1, 1)) }).TierId);
        Assert.Equal("t2", EvalWith(w, "t1", cfg, quiet: new[] { (w.Ship.SolarSystemId, new Vec3(1, 1, 1)) }).TierId);
    }

    [Theory]
    [InlineData(true, Truth.True)]
    [InlineData(false, Truth.False)]
    public void C17_C5_can_leap_follows_the_snapshots_CanLeap(bool canLeap, Truth expected) =>
        Assert.Equal(expected, ConditionEvaluator.Evaluate(Cond("can_leap"), Good() with { CanLeap = canLeap }).Truth);

    [Fact]
    public void C17_C5_can_leap_is_unknown_while_power_is_off()
    {
        var off = PowerOff(Good()) with { CanLeap = null };
        Assert.Equal(Truth.Unknown, ConditionEvaluator.Evaluate(Cond("can_leap"), off).Truth);
    }

    // ------------------------------------------------------------------ conditions

    [Theory]
    [InlineData("powered", "", Truth.False)]
    [InlineData("left_start", "", Truth.False)]
    [InlineData("can_fly", "", Truth.Unknown)]
    [InlineData("can_cast", "", Truth.Unknown)]
    [InlineData("can_mine", "", Truth.False)]
    public void C17_Checks_OnTheStarterShip(string check, string unused, Truth expected)
    {
        var r = ConditionEvaluator.Evaluate(Cond(check), Starter());
        Assert.Equal(expected, r.Truth);
        _ = unused;
    }

    [Fact]
    public void C17_Checks_ModuleAndFacilityAndCargoChecks()
    {
        var w = Good();
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("powered"), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("can_fly"), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("left_start"), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("can_mine"), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Cargo Hold")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Torchlighter")), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("module_fitted", ("group", "Extractor"), ("count", "2")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("group", "Extractor"), ("count", "3")), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("module_online", ("item", "Cargo Hold")), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("facility", ("item", "Emergency Processor")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("facility", ("item", "Assembler")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("facility", ("item", "Torchlighter")), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("cargo_capacity", ("at_least", "12")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("cargo_capacity", ("at_least", "13")), w).Truth);
        Assert.Equal(Truth.True, ConditionEvaluator.Evaluate(Cond("stock", ("item", "D-Fuel"), ("at_least", "400"), ("measure", "tank_and_cargo")), w).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("stock", ("item", "D-Fuel"), ("at_least", "600"), ("measure", "tank_and_cargo")), w).Truth);
    }

    [Fact]
    public void C17_Checks_MissingDataIsUnknownAndAMissingAssemblyIsFalse()
    {
        var w = Good();
        Assert.Equal(Truth.Unknown, ConditionEvaluator.Evaluate(Cond("can_fly"), PowerOff(w)).Truth);
        Assert.Equal(Truth.Unknown, ConditionEvaluator.Evaluate(Cond("can_fly"), w with { Ship = w.Ship with { MaxSpeed = null } }).Truth);
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("module_fitted", ("item", "Cargo Hold"), ("role", "base")), w).Truth);       // never seen: False
        Assert.Equal(Truth.False, ConditionEvaluator.Evaluate(Cond("assembly", ("role", "base")), w).Truth);
    }

    // live 2026-12-19: the finished section lay in the Assembler while the app gathered parts for a second one
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_section_waits_for_its_parts_but_not_when_one_is_already_made(bool made)
    {
        var recipe = new Recipe(292, "Root 04", RecipeKind.Print, 9, 1, [4], [new RecipeInput(0, 98214, [98214], 1200, null, MaterialUnit.Units)], [new RecipeOutput(99225, 1, MaterialUnit.Units)]);
        var start = Good();
        var w = start with
        {
            Sections = [],
            Recipes = [.. start.Recipes, recipe],
            Facilities = [.. start.Facilities, new Facility(4, "Emergency Assembler", true, made ? new FacilityJob(1, 292, FacilityJobState.Ready, 1, 1, 0) : null)],
        };
        var t = Tier("s", [new Blueprint("ship", [], [new SectionWish(new ItemRef("Root 04", 99225), 1)])]);
        var r = Eval(w, "s", cfg: Custom(t));
        var need = r.Needs.SingleOrDefault(n => n.Kind == NeedKind.AddSection);
        Assert.True(need is not null, r.TierId + " / " + r.Reason + " / " + string.Join("; ", r.Needs.Select(n => n.Explanation)));
        Assert.Equal(made, need!.Blocker is null);
        Assert.Equal(made, r.Goals.All(g => !g.Id.StartsWith("section-", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(1L, true)]       // one in another section does not count
    [InlineData(2L, false)]
    public void A_module_wished_for_a_section_counts_only_there(long fittedIn, bool wanted)
    {
        var start = Good();
        var w = start with
        {
            Sections = [new SectionState(1, 98357, "Root 02", true, 1, 1, 9), new SectionState(2, 99225, "Root 04", false, 1, 1, 9)],
            Modules = [.. start.Modules.Where(m => m.Name != "Hatch"), new ModuleState(77, 98838, "Hatch", "Utility", true, false, true, null, null) { Placement = new ModulePlacement(null, 0, 0, 0, fittedIn) }],
            Cargo = [.. start.Cargo, start.Cargo[0] with { TypeId = 98838, Name = "Hatch", Quantity = 1 }],
        };
        var wish = new ModuleWish(new ItemRef("Hatch", 98838), 1, [], false, null) { In = new ItemRef("Root 04", 99225) };
        var r = Eval(w, "s", cfg: Custom(Tier("s", [new Blueprint("ship", [wish], [])])));
        var need = r.Needs.SingleOrDefault(n => n.Kind == NeedKind.InstallModule);
        Assert.Equal(wanted, need is not null);
        if (wanted) Assert.Equal(99225, need!.InSectionType);
    }

    [Fact]
    public void Modules_for_a_section_are_wanted_one_after_the_other()
    {
        var start = Good();
        var w = start with
        {
            Sections = [new SectionState(2, 99225, "Root 04", false, 1, 1, 9)],
            Cargo = [.. start.Cargo, start.Cargo[0] with { TypeId = 98838, Name = "Hatch", Quantity = 1 }, start.Cargo[0] with { TypeId = 99029, Name = "Cargo Container", Quantity = 1 }],
        };
        ModuleWish In(string name, int type) => new(new ItemRef(name, type), 1, [], false, null) { In = new ItemRef("Root 04", 99225) };
        var r = Eval(w, "s", cfg: Custom(Tier("s", [new Blueprint("ship", [In("Hatch", 98838), In("Cargo Container", 99029)], [])])));
        Assert.Equal("Hatch", Assert.Single(r.Needs, n => n.Kind == NeedKind.InstallModule).ItemName);
    }
}
