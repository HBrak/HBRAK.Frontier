using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.TestWorld;

namespace HBRAK.Frontier.Tests.Spec10;

public class LocatorTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly TierLimits NoLimits = new(null, null, null);

    private static WorldSnapshot World(bool powered = true, bool withLaser = true)
    {
        var tw = Default();
        tw.TypeNames[Inkstone] = "Inkstone";
        var w = tw.Build();
        var modules = withLaser
            ? new List<ModuleState> { new(1000000480260, 95317, "Cutting Laser", "Extractor", true, false, true, new LoadedCharge(99294, null), null) }
            : new List<ModuleState>();
        return w with { ShipPowered = powered, Modules = modules };
    }

    private static Surroundings Around(IEnumerable<SeenObject>? nearby = null, IEnumerable<SeenObject>? sites = null, bool? canFly = true, double? beam = 10000, Vec3? ship = null, int system = SolarSystem) =>
        new(At, system, ship ?? new Vec3(0, 0, 0), (nearby ?? Array.Empty<SeenObject>()).ToList(), false, (sites ?? Array.Empty<SeenObject>()).ToList(), new List<SeenObject>(), 0,
            new Dictionary<string, double>(), beam, canFly);

    private const int Inkstone = 97920;

    /// <summary>A rock of a type the app knows from play: Pitch gives Bitumen, Bone gives Inkstone, Ingot gives Bloom.</summary>
    private static SeenObject Rock(string name, double distance, long ball = 1) => new(ball, 40001 + (name.Length * 7), name, "asteroid", distance);

    private static MiningPlace Place(string id, Vec3? pos, long? site = null, double radius = 50000, int system = SolarSystem, params string[] ores) =>
        new(id, system, site, pos, radius, ores.Length == 0 ? new[] { "Bitumen" } : ores, 10);

    private static PlaceRecord Record(string id, Vec3? pos, long? site = null, int system = SolarSystem, string[]? seen = null, string[]? mined = null, DateTimeOffset? depleted = null,
        int threats = 0, DateTimeOffset? lastThreat = null) =>
        new(id, system, site, "site", pos, (seen ?? Array.Empty<string>()).ToDictionary(x => x, _ => 1.0), (mined ?? Array.Empty<string>()).ToDictionary(x => x, _ => 10.0), mined == null ? 0 : 100,
            threats, lastThreat, At, depleted);

    private static IReadOnlyList<SourceOption> Find(AutomationConfig cfg, Surroundings s, IReadOnlyList<PlaceRecord>? places = null, WorldSnapshot? w = null, TierLimits? limits = null, int ore = Bitumen) =>
        ResourceLocator.Find(ore, w ?? World(), s, places ?? new List<PlaceRecord>(), cfg, limits ?? NoLimits);

    private static AutomationConfig Cfg(params MiningPlace[] places) => TestWorld.Config(places: places);

    // ------------------------------------------------------------------ criterion 2

    [Fact]
    public void C10_2_ARockAtFiveKmWithBeamRangeTenKmAndAnApprovedPlaceIsOneInRangeOptionWithoutBlockers()
    {
        var options = Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 5000) }));
        var o = Assert.Single(options);
        Assert.Equal("home", o.PlaceId);
        Assert.True(o.Approved);
        Assert.Equal("Bitumen", o.Ore);
        Assert.Equal(TravelTier.InRange, o.Tier);
        Assert.Empty(o.Blockers);
        Assert.Equal(5000, o.DistanceM!.Value, 1);
    }

    [Fact]
    public void C10_2_WithoutApprovalTheSameOptionHasTheNotApprovedBlocker()
    {
        var options = Find(Cfg(), Around(new[] { Rock("Pitch", 5000) }));
        var o = Assert.Single(options);
        Assert.False(o.Approved);
        Assert.Equal(TravelTier.InRange, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("not approved", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("auto-", o.PlaceId);
        Assert.Contains("here", o.PlaceId);
        Assert.Equal("seen", o.Evidence);
    }

    [Fact]
    public void C10_Locator_OnlyTheWantedOreIsListed()
    {
        var two = new[] { Rock("Pitch", 5000), Rock("Bone", 3000, 2) };               // C3: Pitch gives Bitumen, Bone gives Inkstone
        var options = Find(Cfg(Place("home", new Vec3(0, 0, 0), ores: "Bitumen")), Around(two));
        Assert.NotEmpty(options);
        Assert.All(options, o => Assert.Equal("Bitumen", o.Ore));
        var inkstone = Find(Cfg(Place("home", new Vec3(0, 0, 0), ores: "Inkstone")), Around(two), ore: Inkstone);
        Assert.NotEmpty(inkstone);
        Assert.All(inkstone, o => Assert.Equal("Inkstone", o.Ore));
    }

    [Fact]
    public void C10_Locator_NothingSeenAndNothingConfiguredGivesNoOptions() =>
        Assert.Empty(Find(Cfg(), Around()));

    [Theory]
    [InlineData("Pitch Cluster")]
    [InlineData("Rock")]
    [InlineData("Bitumen")]                       // the name of the ore is not the name of a rock
    public void C10_C3_OnlyAnExactKnownRockTypeNameGivesAnOreOption(string rockName) =>
        Assert.Empty(Find(Cfg(), Around(new[] { new SeenObject(1, 40001, rockName, "asteroid", 4000) })));

    [Theory]
    [InlineData("Pitch", "Bitumen", 97938)]
    [InlineData("Bone", "Inkstone", 97920)]
    public void C10_C3_AC2_TheRockTypeMapsToItsOre(string rock, string ore, int oreId)
    {
        var options = Find(Cfg(Place("home", new Vec3(0, 0, 0), ores: ore)), Around(new[] { Rock(rock, 5000) }), ore: oreId);
        var o = Assert.Single(options);
        Assert.Equal(ore, o.Ore);
        Assert.Equal(TravelTier.InRange, o.Tier);
        Assert.True(o.Approved);
        Assert.Empty(o.Blockers);
    }

    [Fact]
    public void C10_C3_AC2_AnUnapprovedRockOfAKnownTypeGivesTheSameOptionWithTheNotApprovedBlocker()
    {
        var o = Assert.Single(Find(Cfg(), Around(new[] { Rock("Bone", 5000) }), ore: Inkstone));
        Assert.Equal("Inkstone", o.Ore);
        Assert.False(o.Approved);
        Assert.Contains(o.Blockers, b => b.Contains("not approved", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_C3_AC2_AnUnknownRockTypeGivesNoOreOptionForAnyOre()
    {
        var around = Around(new[] { Rock("Mystery", 5000) });
        foreach (var ore in new[] { Bitumen, Inkstone, Floe })
            Assert.DoesNotContain(Find(Cfg(), around, ore: ore), o => o.Evidence == "seen");
    }

    [Fact]
    public void C10_C3_a_rock_beyond_the_local_flight_limit_without_a_leap_has_the_blocker()
    {
        var moving = World() with { Ship = World().Ship with { MaxSpeed = 78 } };
        var w = moving with { CanLeap = false };
        var cfg = Cfg(Place("home", new Vec3(0, 0, 0))) with { Travel = Cfg().Travel with { MaxLocalFlightM = 15000, MaxLeapM = 200000 } };
        var o = Assert.Single(Find(cfg, Around(new[] { Rock("Pitch", 60000) }), w: w));
        Assert.Equal(TravelTier.SameGrid, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("beyond 15000", StringComparison.OrdinalIgnoreCase) && b.Contains("no Leap", StringComparison.OrdinalIgnoreCase));
        var withLeap = Assert.Single(Find(cfg, Around(new[] { Rock("Pitch", 60000) }), w: moving with { CanLeap = true }));
        Assert.DoesNotContain(withLeap.Blockers, b => b.Contains("no Leap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_C3_a_place_beyond_max_leap_is_cast_in_system_and_one_within_it_is_same_grid()
    {
        var cfg = Cfg(Place("near", new Vec3(150000, 0, 0)), Place("far", new Vec3(500000, 0, 0)));
        var places = new[] { Record("near", new Vec3(150000, 0, 0), seen: new[] { "Bitumen" }), Record("far", new Vec3(500000, 0, 0), seen: new[] { "Bitumen" }) };
        var options = Find(cfg, Around(), places);
        Assert.Equal(TravelTier.SameGrid, options.Single(o => o.PlaceId == "near").Tier);
        Assert.Equal(TravelTier.CastInSystem, options.Single(o => o.PlaceId == "far").Tier);
    }

    // ------------------------------------------------------------------ criterion 3

    [Fact]
    public void C10_3_ASixtyKmRockWithPowerOnAndNoSpeedIsSameGridWithTheCannotMoveBlocker()
    {
        var options = Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 60000) }, canFly: false), w: World(powered: true));
        var o = Assert.Single(options);
        Assert.Equal(TravelTier.SameGrid, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("the ship cannot move (no thrust)"));
    }

    [Fact]
    public void C10_3_WithPowerOffTheBlockerIsMovementUnknown()
    {
        var options = Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 60000) }, canFly: null), w: World(powered: false));
        var o = Assert.Single(options);
        Assert.Equal(TravelTier.SameGrid, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("movement unknown: main power is off"));
        Assert.DoesNotContain(o.Blockers, b => b.Contains("cannot move"));
    }

    [Fact]
    public void C10_3_ARockInBeamRangeNeedsNoMovementEvenWithoutThrust()
    {
        var o = Assert.Single(Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 5000) }, canFly: false)));
        Assert.Equal(TravelTier.InRange, o.Tier);
        Assert.DoesNotContain(o.Blockers, b => b.Contains("move", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_1_WithoutAKnownBeamRangeInRangeIsImpossible()
    {
        var o = Assert.Single(Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 100) }, beam: null)));
        Assert.NotEqual(TravelTier.InRange, o.Tier);
    }

    [Fact]
    public void C10_5_TheTierBoundaryIsNinetyPercentOfTheBeamRange()
    {
        Assert.Equal(TravelTier.InRange, Assert.Single(Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 9000) }))).Tier);
        Assert.Equal(TravelTier.SameGrid, Assert.Single(Find(Cfg(Place("home", new Vec3(0, 0, 0))), Around(new[] { Rock("Pitch", 9100) }))).Tier);
    }

    [Theory]
    [InlineData(5000.0, true, false, 10000.0, InRangeValue)]
    [InlineData(9000.0, true, false, 10000.0, InRangeValue)]
    [InlineData(9001.0, true, false, 10000.0, SameGridValue)]
    [InlineData(100000.0, true, false, 10000.0, SameGridValue)]
    [InlineData(100001.0, true, true, 10000.0, CastValue)]
    [InlineData(100001.0, true, false, 10000.0, CastValue)]
    [InlineData(100.0, false, false, 10000.0, OtherValue)]
    [InlineData(100.0, true, false, null, SameGridValue)]
    [InlineData(null, true, false, 10000.0, UnknownValue)]
    public void C10_5_TierOfFollowsTheRules(double? distance, bool sameSystem, bool castTarget, double? beam, int expected) =>
        Assert.Equal((TravelTier)expected, ResourceLocator.TierOf(distance, sameSystem, castTarget, beam, 100000));

    private const int InRangeValue = 0, SameGridValue = 1, CastValue = 2, OtherValue = 3, UnknownValue = 4;

    [Fact]
    public void C10_Distance_IsEuclidean() =>
        Assert.Equal(5, ResourceLocator.Distance(new Vec3(0, 0, 0), new Vec3(3, 4, 0)), 9);

    // ------------------------------------------------------------------ criterion 4: order

    [Fact]
    public void C10_4_MinedBeatsSeenAtTheSameTierEvenWhenFarther()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)), Place("B", new Vec3(6000, 0, 0)));
        var places = new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }), Record("B", new Vec3(6000, 0, 0), mined: new[] { "Bitumen" }) };
        var options = Find(cfg, Around(), places);
        Assert.Equal(new[] { "B", "A" }, options.Select(o => o.PlaceId));
        Assert.Equal("mined", options[0].Evidence);
        Assert.Equal("seen", options[1].Evidence);
        Assert.All(options, o => Assert.Equal(TravelTier.InRange, o.Tier));
    }

    [Fact]
    public void C10_4_AnUnblockedOptionBeatsANearerBlockedOne()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)));                       // C is not approved
        var places = new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }), Record("C", new Vec3(2000, 0, 0), mined: new[] { "Bitumen" }) };
        var options = Find(cfg, Around(), places);
        Assert.Equal(new[] { "A", "C" }, options.Select(o => o.PlaceId));
        Assert.Empty(options[0].Blockers);
        Assert.NotEmpty(options[1].Blockers);
        Assert.True(options[1].DistanceM < options[0].DistanceM);
    }

    [Fact]
    public void C10_4_TierComesBeforeEvidenceAndDistanceBeforeId()
    {
        var cfg = Cfg(Place("far", new Vec3(60000, 0, 0)), Place("near", new Vec3(5000, 0, 0)), Place("b", new Vec3(7000, 0, 0)), Place("a", new Vec3(7000, 0, 0)));
        var places = new[]
        {
            Record("far", new Vec3(60000, 0, 0), mined: new[] { "Bitumen" }), Record("near", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }),
            Record("b", new Vec3(7000, 0, 0), seen: new[] { "Bitumen" }), Record("a", new Vec3(7000, 0, 0), seen: new[] { "Bitumen" })
        };
        var options = Find(cfg, Around(), places);
        Assert.Equal(new[] { "near", "a", "b", "far" }, options.Select(o => o.PlaceId));       // far is SameGrid, so last despite 'mined'
    }

    [Fact]
    public void C10_4_ConfiguredEvidenceCountsLastAndIsEnoughForAnOption()
    {
        var cfg = Cfg(Place("only-configured", new Vec3(5000, 0, 0)));
        var o = Assert.Single(Find(cfg, Around()));
        Assert.Equal("only-configured", o.PlaceId);
        Assert.Equal("configured", o.Evidence);
        Assert.True(o.Approved);
    }

    // ------------------------------------------------------------------ blockers

    [Fact]
    public void C10_6_DepletedInTheLast24HoursBlocks_OlderDoesNot()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)));
        var recent = Assert.Single(Find(cfg, Around(), new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }, depleted: At.AddHours(-1)) }));
        Assert.Contains(recent.Blockers, b => b.Contains("depleted", StringComparison.OrdinalIgnoreCase));
        var old = Assert.Single(Find(cfg, Around(), new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }, depleted: At.AddHours(-25)) }));
        Assert.Empty(old.Blockers);
    }

    [Fact]
    public void C10_6_AThreatInTheLast24HoursBlocks_OlderDoesNot()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)));
        var recent = Assert.Single(Find(cfg, Around(), new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }, threats: 2, lastThreat: At.AddHours(-2)) }));
        Assert.Contains(recent.Blockers, b => b.Contains("threat", StringComparison.OrdinalIgnoreCase));
        var old = Assert.Single(Find(cfg, Around(), new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }, threats: 2, lastThreat: At.AddHours(-30)) }));
        Assert.Empty(old.Blockers);
    }

    [Fact]
    public void C10_6_NoMiningModuleOrLensIsABlocker()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)));
        var noLaser = Assert.Single(Find(cfg, Around(), w: World(withLaser: false)));
        Assert.Contains(noLaser.Blockers, b => b.Contains("mining module", StringComparison.OrdinalIgnoreCase) || b.Contains("lens", StringComparison.OrdinalIgnoreCase));
        var w = World();
        var noLens = w with { Modules = new List<ModuleState> { w.Modules[0] with { Charge = null } } };
        var o = Assert.Single(Find(cfg, Around(), w: noLens));
        Assert.Contains(o.Blockers, b => b.Contains("lens", StringComparison.OrdinalIgnoreCase) || b.Contains("mining module", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_6_AnotherSolarSystemIsOtherSystemWithItsBlocker()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)), Place("elsewhere", new Vec3(0, 0, 0), system: 30000099));
        var places = new[] { Record("elsewhere", new Vec3(5, 5, 5), seen: new[] { "Bitumen" }, system: 30000099) };
        var o = Find(cfg, Around(), places).Single(x => x.PlaceId == "elsewhere");
        Assert.Equal(TravelTier.OtherSystem, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("other system", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_6_ACastTargetInThisSystemIsCastInSystemAndCastingBlockersAreNamed()
    {
        var cfg = Cfg(Place("far-site", new Vec3(500000, 0, 0), 901266817));
        var sites = new[] { new SeenObject(901266817, null, "Stone Cluster", "site", 500000) };
        var w = World() with { CanCast = false };
        var o = Assert.Single(Find(cfg, Around(sites: sites), new[] { Record("far-site", new Vec3(500000, 0, 0), 901266817, seen: new[] { "Bitumen" }) }, w));
        Assert.Equal(TravelTier.CastInSystem, o.Tier);
        Assert.Contains(o.Blockers, b => b.Contains("cast", StringComparison.OrdinalIgnoreCase));            // casting not allowed in config / needs a Cast Vector Controller
        Assert.Contains(o.Blockers, b => b.Contains("cannot cast: needs a Cast Vector Controller (recipe 316, Torchlighter) and emitters (recipe 315, Cast Torch)"));
    }

    [Fact]
    public void C10_C3_AFarPlaceThatIsNotACastTargetIsCastInSystemBecauseAHopNeedsNoSite()
    {
        var cfg = Cfg(Place("far", new Vec3(500000, 0, 0)));
        var o = Assert.Single(Find(cfg, Around(), new[] { Record("far", new Vec3(500000, 0, 0), seen: new[] { "Bitumen" }) }));
        Assert.Equal(TravelTier.CastInSystem, o.Tier);                           // C3: beyond MaxLeapM, a hop needs no site
    }

    // ------------------------------------------------------------------ approval and "here"

    [Fact]
    public void C10_4_ApprovalIsByPlaceIdInTheConfigOnly()
    {
        var cfg = Cfg(Place("home", new Vec3(0, 0, 0)));
        Assert.True(ResourceLocator.IsApproved("home", cfg));
        Assert.False(ResourceLocator.IsApproved("auto-30000001-266817", cfg));
        Assert.False(ResourceLocator.IsApproved("", cfg));
        Assert.False(ResourceLocator.IsApproved("HOME", cfg));
    }

    [Fact]
    public void C10_4_APlaceRecordNeverApprovesItself()
    {
        var places = new[] { Record("auto-30000001-266817", new Vec3(5000, 0, 0), 901266817, mined: new[] { "Bitumen" }) };
        var o = Assert.Single(Find(Cfg(), Around(), places));
        Assert.False(o.Approved);
        Assert.Contains(o.Blockers, b => b.Contains("not approved", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void C10_Here_APlaceWithNeitherPositionNorSiteIdNeverCountsAsHere()
    {
        var ghost = Place("ghost-place", null, null, radius: 50000);
        var options = Find(Cfg(ghost), Around(new[] { Rock("Pitch", 5000) }));
        // the rock is seen right here: it must not be filed under (or approved by) a place that has nowhere to be
        var rockOption = options.Where(o => o.Evidence == "seen").ToList();
        Assert.All(rockOption, o => { Assert.NotEqual("ghost-place", o.PlaceId); Assert.False(o.Approved); });
        // the place itself may only show up as a configured option that cannot be reached
        Assert.All(options.Where(o => o.PlaceId == "ghost-place"), o =>
        {
            Assert.Equal("configured", o.Evidence);
            Assert.NotEqual(TravelTier.InRange, o.Tier);
            Assert.NotEqual(TravelTier.SameGrid, o.Tier);
        });
    }

    [Fact]
    public void C10_Here_APlaceThatDoesNotContainTheShipIsNotHereEither()
    {
        var far = Place("far-away", new Vec3(900000, 0, 0), radius: 1000);
        var options = Find(Cfg(far), Around(new[] { Rock("Pitch", 5000) }));
        Assert.All(options.Where(x => x.Evidence == "seen"), o => { Assert.NotEqual("far-away", o.PlaceId); Assert.False(o.Approved); });
    }

    [Fact]
    public void C10_Here_APlaceWithASiteIdButNoPositionIsNotHereEitherAndHasNoDistance()
    {
        var site = Place("by-site", null, 901266817);
        var options = Find(Cfg(site), Around(new[] { Rock("Pitch", 5000) }));
        Assert.All(options.Where(o => o.Evidence == "seen"), o => Assert.NotEqual("by-site", o.PlaceId));
    }

    // ------------------------------------------------------------------ approval needs id AND location

    [Fact]
    public void C10_Approval_AnIdMatchWithoutALocationMatchIsNotApproved()
    {
        var cfg = Cfg(Place("home", new Vec3(0, 0, 0), radius: 1000));
        var elsewhere = new[] { Record("home", new Vec3(500000, 0, 0), mined: new[] { "Bitumen" }) };   // same id, recorded at another location
        var o = Assert.Single(Find(cfg, Around(), elsewhere));
        Assert.False(o.Approved);
        Assert.Contains(o.Blockers, b => b.Contains("not approved", StringComparison.OrdinalIgnoreCase));

        // approval does not depend on where the ship is, otherwise it could never travel to the place
        var there = new[] { Record("home", new Vec3(500, 0, 0), mined: new[] { "Bitumen" }) };
        Assert.True(Assert.Single(Find(cfg, Around(ship: new Vec3(500000, 0, 0)), there)).Approved);
    }

    [Fact]
    public void C10_Approval_ASpotMadeUpFromRocksInSightIsNeverApproved()
    {
        // a config entry that happens to carry the made-up id, but lies somewhere else
        var cfg = Cfg(Place($"auto-{SolarSystem}-here-0_0_0", new Vec3(9e9, 0, 0), radius: 1000));
        var seen = Find(cfg, Around(new[] { Rock("Pitch", 5000) })).Where(o => o.Evidence == "seen").ToList();
        Assert.NotEmpty(seen);
        Assert.All(seen, o => { Assert.False(o.Approved); Assert.NotEmpty(o.Blockers); });
    }

    [Fact]
    public void C10_Approval_ASiteIdMatchApprovesWhateverThePosition()
    {
        var cfg = Cfg(Place("site-place", null, 901266817));
        var places = new[] { Record("site-place", new Vec3(9e9, 0, 0), 901266817, mined: new[] { "Bitumen" }) };
        Assert.True(Assert.Single(Find(cfg, Around(), places)).Approved);
    }

    [Fact]
    public void C10_Approval_ADifferentSiteIdWithTheSameIdIsNotApproved()
    {
        var cfg = Cfg(Place("site-place", null, 901266817));
        var places = new[] { Record("site-place", new Vec3(0, 0, 0), 111111, mined: new[] { "Bitumen" }) };
        Assert.False(Assert.Single(Find(cfg, Around(), places)).Approved);
    }

    [Fact]
    public void C10_Here_AnUnknownShipPositionIsNeverHere()
    {
        var cfg = Cfg(Place("home", new Vec3(0, 0, 0)));
        var blind = new Surroundings(At, SolarSystem, null, new[] { Rock("Pitch", 5000) }, false, new List<SeenObject>(), new List<SeenObject>(), 0, new Dictionary<string, double>(), 10000, true);
        var options = Find(cfg, blind);
        Assert.All(options.Where(o => o.Evidence == "seen"), o => { Assert.NotEqual("home", o.PlaceId); Assert.False(o.Approved); });
        Assert.All(options.Where(o => o.PlaceId == "home"), o => Assert.Contains(o.Blockers, b => b.Contains("position unknown", StringComparison.OrdinalIgnoreCase)));
    }

    // ------------------------------------------------------------------ limits

    [Fact]
    public void C10_Limits_AnOreOutsideTheTierLimitGivesNoOptions()
    {
        var cfg = Cfg(Place("home", new Vec3(0, 0, 0)));
        Assert.Empty(Find(cfg, Around(new[] { Rock("Pitch", 5000) }), limits: new TierLimits(null, new HashSet<string> { "Inkstone" }, null)));
        Assert.NotEmpty(Find(cfg, Around(new[] { Rock("Pitch", 5000) }), limits: new TierLimits(null, new HashSet<string> { "Bitumen" }, null)));
    }

    [Fact]
    public void C10_Limits_APlaceOutsideTheTierLimitDoesNotCount()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)), Place("B", new Vec3(6000, 0, 0)));
        var places = new[] { Record("A", new Vec3(5000, 0, 0), seen: new[] { "Bitumen" }), Record("B", new Vec3(6000, 0, 0), seen: new[] { "Bitumen" }) };
        var options = Find(cfg, Around(), places, limits: new TierLimits(null, null, new HashSet<string> { "B" }));
        Assert.Equal(new[] { "B" }, options.Select(o => o.PlaceId));
    }

    [Fact]
    public void C10_Locator_IsDeterministicWhateverTheInputOrder()
    {
        var cfg = Cfg(Place("A", new Vec3(5000, 0, 0)), Place("B", new Vec3(5000, 0, 0)), Place("C", new Vec3(5000, 0, 0)));
        var records = new[] { "A", "B", "C" }.Select(id => Record(id, new Vec3(5000, 0, 0), seen: new[] { "Bitumen" })).ToList();
        var forward = Find(cfg, Around(), records).Select(o => o.PlaceId).ToList();
        var reversed = Find(cfg, Around(), records.AsEnumerable().Reverse().ToList()).Select(o => o.PlaceId).ToList();
        Assert.Equal(forward, reversed);
        Assert.Equal(new[] { "A", "B", "C" }, forward);
    }
}
