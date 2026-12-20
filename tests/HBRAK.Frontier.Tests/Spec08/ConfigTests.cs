using System.Globalization;
using HBRAK.Frontier.Automation.Config;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.ConfigKit;

namespace HBRAK.Frontier.Tests.Spec08;

public class ConfigTests : IDisposable
{
    private readonly TempDir dir = new();
    public void Dispose() => dir.Dispose();

    private ConfigResult Load(string yaml, params (string File, string Content)[] tiers) => ConfigKit.Load(dir, yaml, tiers);

    private static List<ConfigIssue> Errors(ConfigResult r) => r.Issues.Where(i => i.IsError).ToList();
    private static List<ConfigIssue> Warnings(ConfigResult r) => r.Issues.Where(i => !i.IsError).ToList();

    private static void AssertRejected(ConfigResult r, string? mention = null)
    {
        Assert.Null(r.Config);
        var errors = Errors(r);
        Assert.NotEmpty(errors);
        if (mention != null) Assert.Contains(errors, e => (e.Path + " " + e.Message).Contains(mention, StringComparison.OrdinalIgnoreCase));
    }

    private static string Doc(string body, bool withUpkeep = true) => "version: 1\n" + (withUpkeep ? Upkeep : "") + body;

    // ------------------------------------------------------------------ criterion 1

    [Fact]
    public void C08_1_TheShippedExampleLoadsWithNoIssuesAndGivesTheValuesShown()
    {
        var r = Load(ShippedYaml, ShippedLikeTiers());
        Assert.Empty(r.Issues);
        var c = r.Config!;
        Assert.Equal("hbrak-frontier", c.Program);
        Assert.Equal(@"C:\CCP\EVE Frontier\stillness\bin64\ghostprotocol.exe", c.GhostExe);

        Assert.Equal(2, c.Upkeep.Count);
        var fuel = c.Upkeep[0];
        Assert.Equal(new GoalConfig("fuel", "D-Fuel", StockMeasure.TankAndCargo, 1000, 2500, 1), fuel.Goal);
        Assert.Null(fuel.FromTier);
        var lenses = c.Upkeep[1];
        Assert.Equal(new GoalConfig("lenses", "M-Lens", StockMeasure.Cargo, 1, 2, 5), lenses.Goal);
        Assert.Equal("ore-and-fuel", lenses.FromTier);
        Assert.Empty(c.Reserves);

        Assert.Equal(PlaceMode.Approved, c.Mining.Mode);                           // this example file says so explicitly
        Assert.Equal(120, c.Mining.MaxBeamSeconds);
        Assert.Equal(1.0, c.Mining.CargoMarginM3);
        Assert.Equal(0.1, c.Mining.MinLensHealth);
        Assert.Empty(c.Mining.Places);

        Assert.False(c.Travel.AllowCast);
        Assert.Equal(0.95, c.Travel.MinArrivalChance);
        Assert.Equal(1.25, c.Travel.FuelSafetyFactor);
        Assert.Equal(15000, c.Travel.MaxLocalFlightM);                 // C6
        Assert.Equal(200000, c.Travel.MaxLeapM);
        Assert.Equal(100000, c.Travel.HopAboveM);
        Assert.True(c.Travel.AllowHop);
        Assert.Null(c.Travel.HomeSiteId);
        Assert.Null(c.Travel.HomeSolarSystemId);
        Assert.Null(c.Travel.RetreatPosition);

        Assert.Equal(100, c.Safety.FuelReserveKg);
        Assert.Equal(60, c.Safety.FuelReserveMinutes);
        Assert.Equal(300, c.Safety.RefuelBelowKg);
        Assert.Equal(0.7, c.Safety.MinHullFraction);
        Assert.Equal(0.35, c.Safety.MinCapacitorFraction);
        Assert.Equal(240, c.Safety.MaxSessionMinutes);
        Assert.True(c.Safety.AutoRetreat);
        Assert.Equal(0, c.Safety.TakeOverSeconds);                     // C6
        Assert.Equal(470, c.Safety.HeatLimitK);
        Assert.Equal(400, c.Safety.HeatResumeK);
        Assert.Equal(50000, c.Safety.ThreatClearanceM);

        Assert.True(c.Approvals.SignedShipOperations);
        Assert.True(c.Approvals.PowerShip);
        Assert.True(c.Approvals.RespawnWilderness);
        Assert.Equal(0.5, c.MinYieldRatio);
        Assert.Equal(2, c.Tiers.Count);
        Assert.Equal(new[] { "power-up", "ore-and-fuel" }, c.Tiers.Select(t => t.Id));
    }

    [Fact]
    public void C08_1_TheShippedFileInTheRepositoryLoadsWithNoIssuesAndHasTheRestartComment()
    {
        var path = Path.Combine(HBRAK.Frontier.Testing.Samples.FindRepoRoot(), "config", "automation.yaml");
        Assert.True(File.Exists(path), "config/automation.yaml must be shipped");
        var text = File.ReadAllText(path);
        var head = string.Join("\n", text.Split('\n').Take(6));
        Assert.Contains("#", head);
        Assert.Contains("restart", head, StringComparison.OrdinalIgnoreCase);

        var r = ConfigLoader.Load(path);
        Assert.Empty(r.Issues);
        Assert.NotNull(r.Config);
        Assert.Equal("fuel", r.Config!.Upkeep[0].Goal.Id);
        Assert.Equal(StockMeasure.TankAndCargo, r.Config.Upkeep[0].Goal.Measure);
        Assert.Equal(1000, r.Config.Upkeep[0].Goal.Minimum);          // C6
        Assert.Equal(2500, r.Config.Upkeep[0].Goal.Target);
        Assert.Equal("lenses", r.Config.Upkeep[1].Goal.Id);
        Assert.Equal("ore-and-fuel", r.Config.Upkeep[1].FromTier);
        Assert.Contains(r.Config.Tiers, t => t.Id == "ore-and-fuel");
    }

    [Fact]
    public void C08_1_SixtyFourBitSiteIdsLoadQuotedOrNot()
    {
        var yaml = Doc(@"
mining:
  places:
    - id: quoted
      solar_system_id: 30000001
      site_id: '9223372036854752042'
      position: [0, 0, 0]
      radius_m: 50000
      ores: [Floe, Bitumen]
      max_units_per_trip: 10
    - id: bare
      solar_system_id: 30000001
      site_id: 9223372036854752042
      radius_m: 1000
      ores: [Floe]
      max_units_per_trip: 1.5
    - id: small
      solar_system_id: 30000001
      site_id: 901266817
      radius_m: 1000
      ores: [Floe]
      max_units_per_trip: 3
travel:
  allow_cast: true
  home: { solar_system_id: 30000001, site_id: ""9223372036854752042"" }
  retreat_position: [1.5, -2, 3]
");
        var r = Load(yaml);
        Assert.Empty(Errors(r));
        var places = r.Config!.Mining.Places;
        Assert.Equal(9223372036854752042L, places[0].SiteId);
        Assert.Equal(9223372036854752042L, places[1].SiteId);
        Assert.Equal(901266817L, places[2].SiteId);
        Assert.Equal(new Vec3(0, 0, 0), places[0].Position);
        Assert.Null(places[1].Position);
        Assert.Equal(30000001, places[0].SolarSystemId);
        Assert.Equal(50000, places[0].RadiusM);
        Assert.Equal(new[] { "Floe", "Bitumen" }, places[0].Ores);
        Assert.Equal(1.5, places[1].MaxUnitsPerTrip);
        Assert.Equal(9223372036854752042L, r.Config.Travel.HomeSiteId);
        Assert.Equal(30000001, r.Config.Travel.HomeSolarSystemId);
        Assert.Equal(new Vec3(1.5, -2, 3), r.Config.Travel.RetreatPosition);
        Assert.True(r.Config.Travel.AllowCast);
    }

    // ------------------------------------------------------------------ criteria 2-4

    [Fact]
    public void C08_2_ATypoedKeyIsAnErrorAtTheRightLineThatSuggestsTheRealKey()
    {
        const string yaml = "version: 1\nupkeep:\n  - id: fuel\n    item: D-Fuel\n    minimum: 200\n    targt: 1000\n    priority: 1\n";
        var r = Load(yaml);
        Assert.Null(r.Config);
        var typo = Errors(r).First(e => e.Message.Contains("targt"));
        Assert.Equal(6, typo.Line);
        Assert.Contains("target", typo.Message.Replace("targt", ""));
        Assert.Contains("upkeep", typo.Path);
    }

    [Fact]
    public void C08_3_MinimumAboveTargetGivesOneErrorNamingBothValues()
    {
        var r = Load("version: 1\nupkeep:\n  - id: fuel\n    item: D-Fuel\n    minimum: 1000\n    target: 200\n    priority: 1\n");
        Assert.Null(r.Config);
        var e = Assert.Single(Errors(r));
        Assert.Contains("1000", e.Message);
        Assert.Contains("200", e.Message);
        Assert.Contains("upkeep[0]", e.Path);
        Assert.True(e.Line >= 1);
    }

    [Fact]
    public void C08_4_ThreeIndependentMistakesAreReportedTogether()
    {
        var yaml = @"version: 1
upkeep:
  - id: fuel
    item: D-Fuel
    minimum: 200
    target: 1000
    priority: 100
mining:
  max_beam_seconds: 0
safety:
  fuel_reserve_kgs: 5
";
        var r = Load(yaml);
        Assert.Null(r.Config);
        var errors = Errors(r);
        Assert.True(errors.Count >= 3, string.Join("; ", errors.Select(e => e.Path + ": " + e.Message)));
        Assert.Contains(errors, e => (e.Path + e.Message).Contains("priority"));
        Assert.Contains(errors, e => (e.Path + e.Message).Contains("max_beam_seconds"));
        Assert.Contains(errors, e => (e.Path + e.Message).Contains("fuel_reserve_kgs"));
        Assert.Equal(3, errors.Select(e => e.Line).Distinct().Count());
        Assert.Contains(errors, e => e.Message.Contains("fuel_reserve_kg") && e.Line == 11);
    }

    // ------------------------------------------------------------------ criterion 5

    [Fact]
    public void C08_5_AMinimalFileWithOneGoalAndOneTierLoadsWithTheDefaults()
    {
        var r = Load("version: 1\n" + Upkeep);
        Assert.Empty(Errors(r));
        var c = r.Config!;
        Assert.Equal("hbrak-frontier", c.Program);
        Assert.Equal(@"C:\CCP\EVE Frontier\stillness\bin64\ghostprotocol.exe", c.GhostExe);
        Assert.Equal(StockMeasure.Cargo, c.Upkeep[0].Goal.Measure);                  // measure defaults to cargo
        Assert.Equal(PlaceMode.Rules, c.Mining.Mode);                              // 23 A: rules by default
        Assert.Equal(new PlaceRules(null, 400, true), c.Mining.Rules);
        Assert.Equal(120, c.Mining.MaxBeamSeconds);
        Assert.Equal(1.0, c.Mining.CargoMarginM3);
        Assert.Equal(0.1, c.Mining.MinLensHealth);
        Assert.Empty(c.Mining.Places);
        Assert.True(c.Travel.AllowCast);                                           // 23 A: on by default
        Assert.Equal(0.8, c.Travel.MinArrivalChance);
        Assert.Equal(1.25, c.Travel.FuelSafetyFactor);
        Assert.Equal(15000, c.Travel.MaxLocalFlightM);                 // C6 defaults
        Assert.Equal(200000, c.Travel.MaxLeapM);
        Assert.Equal(100000, c.Travel.HopAboveM);
        Assert.True(c.Travel.AllowHop);
        Assert.Equal(470, c.Safety.HeatLimitK);
        Assert.Equal(400, c.Safety.HeatResumeK);
        Assert.Equal(50000, c.Safety.ThreatClearanceM);
        Assert.True(c.Approvals.RespawnWilderness);
        Assert.Equal(100, c.Safety.FuelReserveKg);
        Assert.Equal(60, c.Safety.FuelReserveMinutes);
        Assert.Equal(300, c.Safety.RefuelBelowKg);
        Assert.Equal(0.7, c.Safety.MinHullFraction);
        Assert.Equal(0.35, c.Safety.MinCapacitorFraction);
        Assert.Equal(240, c.Safety.MaxSessionMinutes);
        Assert.True(c.Safety.AutoRetreat);
        Assert.Equal(0, c.Safety.TakeOverSeconds);                     // C6: was 10
        Assert.True(c.Approvals.SignedShipOperations);
        Assert.True(c.Approvals.PowerShip);
        Assert.Equal(0.5, c.MinYieldRatio);
        Assert.Empty(c.Reserves);
        Assert.Single(c.Tiers);
        Assert.Equal("first", c.Tiers[0].Id);
    }

    [Fact]
    public void C08_5_TierFilesAreReadInFileNameOrder()
    {
        var r = Load("version: 1\n" + Upkeep,
            ("02-second.yaml", Tier("second", last: true)),
            ("01-first.yaml", Tier("first", last: false)));
        Assert.Empty(Errors(r));
        Assert.Equal(new[] { "first", "second" }, r.Config!.Tiers.Select(t => t.Id));
    }

    [Fact]
    public void C08_5_TheShippedTierFilesLoadWithNoErrors()
    {
        var path = Path.Combine(HBRAK.Frontier.Testing.Samples.FindRepoRoot(), "config", "automation.yaml");
        var r = ConfigLoader.Load(path);
        Assert.Empty(Errors(r));
        var tiers = r.Config!.Tiers;
        Assert.Equal(21, tiers.Count);                                  // C6: eleven tier files (tiers-cycle8.md)
        Assert.Equal(new[] { "power-up", "get-moving", "leap", "leave-start", "ore-and-fuel", "more-room", "casting", "scout", "assembler", "base", "ship-expansion-1", "ship-expansion-2", "ship-expansion-3", "ship-expansion-4", "ship-expansion-5", "ship-expansion-6", "ship-expansion-7", "base-2", "base-3", "relay", "maintain" }, tiers.Select(t => t.Id));
        Assert.All(tiers, t => Assert.Contains(t.Keep, k => k.Check != "stock"));
        Assert.Empty(tiers[^1].Milestone);
    }

    // ------------------------------------------------------------------ criterion 6 (resolver)

    private static AutomationConfig ConfigFor(string upkeepItem, string? fromTier = null, string ore = "Floe", int place = TestWorld.SolarSystem)
    {
        var yaml = $@"version: 1
upkeep:
  - id: goal
    item: {upkeepItem}
    minimum: 1
    target: 2
    priority: 1
{(fromTier == null ? "" : "    from_tier: " + fromTier + "\n")}mining:
  places:
    - id: here
      solar_system_id: {place}
      position: [0, 0, 0]
      radius_m: 1000
      ores: [{ore}]
      max_units_per_trip: 5
";
        using var d = new TempDir();
        var r = ConfigKit.Load(d, yaml, ShippedLikeTiers());
        Assert.DoesNotContain(r.Issues, i => i.IsError);
        return r.Config!;
    }

    [Fact]
    public void C08_6_DFuelResolvesAgainstTheSamples()
    {
        var issues = ConfigResolver.Check(ConfigFor("D-Fuel"), TestWorld.Default().Build());
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    [Fact]
    public void C08_6_AMisspelledItemIsAnErrorThatSuggestsTheCloseName()
    {
        var issues = ConfigResolver.Check(ConfigFor("D-Feul"), TestWorld.Default().Build());
        var e = Assert.Single(issues, i => i.IsError);
        Assert.Contains("D-Fuel", e.Message);
        Assert.Contains("D-Feul", e.Message);
        Assert.Contains("upkeep[0]", e.Path);
    }

    [Fact]
    public void C08_6_ASuggestionListHasAtMostThreeNames()
    {
        var w = TestWorld.Default();
        foreach (var n in new[] { "D-Fuex", "D-Fueg", "D-Fueh", "D-Fuei", "D-Fuej" }) w.TypeNames[w.TypeNames.Keys.Max() + 1] = n;
        var e = Assert.Single(ConfigResolver.Check(ConfigFor("D-Fuep"), w.Build()), i => i.IsError);
        var suggestions = new[] { "D-Fuex", "D-Fueg", "D-Fueh", "D-Fuei", "D-Fuej", "D-Fuel" }.Count(n => e.Message.Contains(n));
        Assert.InRange(suggestions, 1, 3);
    }

    [Theory]
    [InlineData("d-fuel")]
    [InlineData("D-FUEL")]
    [InlineData("98667")]
    public void C08_6_MatchingIsExactThenCaseInsensitiveAndAllDigitsIsATypeId(string item)
    {
        var issues = ConfigResolver.Check(ConfigFor(item), TestWorld.Default().Build());
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    [Fact]
    public void C08_6_ANameThatMatchesSeveralIdsIsAnErrorAskingForTheId()
    {
        var w = TestWorld.Default();
        w.TypeNames[1234567] = "D-Fuel";                                  // a second type with the same name
        var e = Assert.Single(ConfigResolver.Check(ConfigFor("D-Fuel"), w.Build()), i => i.IsError);
        Assert.Contains("id", e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C08_6_AnExactMatchBeatsACaseInsensitiveOne()
    {
        var w = TestWorld.Default();
        w.TypeNames[1234567] = "d-fuel";
        Assert.DoesNotContain(ConfigResolver.Check(ConfigFor("D-Fuel"), w.Build()), i => i.IsError);
    }

    [Fact]
    public void C08_6_UpkeepWithFromTierFollowsTheNotKnownYetRule_NoError()
    {
        var issues = ConfigResolver.Check(ConfigFor("M-Lens", fromTier: "ore-and-fuel"), TestWorld.Default().Build());
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    [Fact]
    public void C08_6_AnUnknownItemWithoutFromTierIsAnError()
    {
        var e = Assert.Single(ConfigResolver.Check(ConfigFor("Unobtainium"), TestWorld.Default().Build()), i => i.IsError);
        Assert.Contains("Unobtainium", e.Message);
    }

    [Fact]
    public void C08_6_AnUnknownOreIsAWarningWithAHint_AKnownOneIsNot()
    {
        var w = TestWorld.Default().Build();
        Assert.DoesNotContain(ConfigResolver.Check(ConfigFor("D-Fuel", ore: "Bitumen"), w), i => i.IsError);
        var issues = ConfigResolver.Check(ConfigFor("D-Fuel", ore: "Bitumn"), w);
        Assert.DoesNotContain(issues, i => i.IsError);                               // an unknown ore is a warning with the same hint
        var warning = Assert.Single(issues, i => !i.IsError && i.Message.Contains("Bitumn"));
        Assert.Contains("Bitumen", warning.Message);
    }

    [Fact]
    public void C08_6_APlaceOutsideTheCurrentSolarSystemIsAWarningNotAnError()
    {
        var issues = ConfigResolver.Check(ConfigFor("D-Fuel", place: 30000099), TestWorld.Default().Build());
        Assert.DoesNotContain(issues, i => i.IsError);
        var w = Assert.Single(issues, i => !i.IsError);
        Assert.Contains("out of scope", w.Message);
    }

    [Fact]
    public void C08_6_ShippedConfigResolvesAgainstTheSampleWorld()
    {
        var path = Path.Combine(HBRAK.Frontier.Testing.Samples.FindRepoRoot(), "config", "automation.yaml");
        var r = ConfigLoader.Load(path);
        Assert.NotNull(r.Config);
        Assert.DoesNotContain(ConfigResolver.Check(r.Config!, TestWorld.Default().Build()), i => i.IsError);
    }

    // ------------------------------------------------------------------ criterion 7

    [Fact]
    public void C08_7_ADutchLikeCultureStillReadsPointDecimalsAsPointDecimals()
    {
        var nl = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        nl.NumberFormat.NumberDecimalSeparator = ",";
        nl.NumberFormat.NumberGroupSeparator = ".";
        try { nl = new CultureInfo("nl-NL"); } catch (CultureNotFoundException) { /* invariant globalisation: the cloned stand-in is used */ }
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = nl;
            CultureInfo.CurrentUICulture = nl;
            var r = ConfigLoader.Parse("version: 1\ntravel:\n  min_arrival_chance: 0.95\n  fuel_safety_factor: 1.25\nmining:\n  cargo_margin_m3: 1.5\n" + Upkeep, "culture-test");
            Assert.Empty(Errors(r));
            Assert.Equal(0.95, r.Config!.Travel.MinArrivalChance);
            Assert.Equal(1.25, r.Config.Travel.FuelSafetyFactor);
            Assert.Equal(1.5, r.Config.Mining.CargoMarginM3);
        }
        finally
        {
            CultureInfo.CurrentCulture = before.CurrentCulture;
            CultureInfo.CurrentUICulture = before.CurrentUICulture;
        }
    }

    // ------------------------------------------------------------------ validation: structure

    [Theory]
    [InlineData("key: [unclosed\n  - nope\n")]
    [InlineData("- a\n- b\n")]
    [InlineData("just a string\n")]
    [InlineData("")]
    [InlineData("version: 2\n")]
    [InlineData("version: one\n")]
    [InlineData("upkeep: []\n")]                                          // no version
    public void C08_Parse_NotYamlNotAMappingOrWrongVersionIsAnError(string yaml)
    {
        var r = ConfigLoader.Parse(yaml, "inline");
        Assert.Null(r.Config);
        Assert.Contains(r.Issues, i => i.IsError);
    }

    [Fact]
    public void C08_Load_MissingFileIsAnErrorNotAnException()
    {
        var r = ConfigLoader.Load(dir.File("does-not-exist.yaml"));
        Assert.Null(r.Config);
        Assert.Contains(r.Issues, i => i.IsError);
    }

    [Fact]
    public void C08_UnknownKeyAnywhereIsAnErrorWithASuggestion()
    {
        AssertRejected(Load(Doc("bogus: 1\n")), "bogus");
        var r = Load(Doc("safety:\n  fuel_reserve_kgs: 5\n"));
        AssertRejected(r, "fuel_reserve_kgs");
        Assert.Contains(Errors(r), e => e.Message.Contains("fuel_reserve_kg") && e.Message.Contains("fuel_reserve_kgs"));
        AssertRejected(Load(Doc("mining:\n  places: []\n  maxx_beam_seconds: 1\n")), "maxx_beam_seconds");
        AssertRejected(Load("version: 1\nupkeep:\n  - id: fuel\n    item: D-Fuel\n    minimum: 1\n    target: 2\n    priority: 1\n    colour: red\n"), "colour");
    }

    [Theory]
    [InlineData("mining:\n  max_beam_seconds: abc\n")]
    [InlineData("safety:\n  auto_retreat: maybe\n")]
    [InlineData("travel:\n  allow_cast: 5\n")]
    [InlineData("safety: 12\n")]
    [InlineData("mining:\n  places: nope\n")]
    [InlineData("reserves: 4\n")]
    [InlineData("approvals:\n  power_ship: 3\n")]
    public void C08_WrongTypesAreErrors(string body) => AssertRejected(Load(Doc(body)));

    [Theory]
    [InlineData("id")]
    [InlineData("item")]
    [InlineData("minimum")]
    [InlineData("target")]
    [InlineData("priority")]
    public void C08_EveryGoalKeyIsRequired(string missing)
    {
        var lines = new[] { ("id", "fuel"), ("item", "D-Fuel"), ("minimum", "200"), ("target", "1000"), ("priority", "1") }
            .Where(p => p.Item1 != missing).Select(p => $"    {p.Item1}: {p.Item2}\n");
        var yaml = "version: 1\nupkeep:\n  - " + string.Concat(lines).TrimStart();
        AssertRejected(Load(yaml), missing);
    }

    // ------------------------------------------------------------------ validation: goals

    private static string Goal(string id = "fuel", string item = "D-Fuel", string minimum = "200", string target = "1000", string priority = "1", string extra = "") =>
        $"  - id: {id}\n    item: {item}\n    minimum: {minimum}\n    target: {target}\n    priority: {priority}\n{extra}";

    private static string Goals(params string[] goals) => "version: 1\nupkeep:\n" + string.Concat(goals);

    [Theory]
    [InlineData("Fuel")]
    [InlineData("fuel_1")]
    [InlineData("fu el")]
    [InlineData("build-x")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("\"\"")]
    public void C08_2_GoalIdsMustBeLowercaseDigitsAndHyphensUpTo32AndNotReserved(string id) => AssertRejected(Load(Goals(Goal(id: id))));

    [Theory]
    [InlineData("a")]
    [InlineData("fuel-2")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void C08_2_ValidGoalIds(string id) => Assert.Empty(Errors(Load(Goals(Goal(id: id)))));

    [Fact]
    public void C08_2_GoalIdsMustBeUnique() =>
        AssertRejected(Load(Goals(Goal("fuel", "D-Fuel"), Goal("fuel", "M-Lens"))), "fuel");

    [Theory]
    [InlineData("-1", "10")]
    [InlineData("10", "10")]
    [InlineData("20", "10")]
    [InlineData("0", "0")]
    [InlineData(".nan", "10")]
    [InlineData("1", ".inf")]
    [InlineData("1", "-.inf")]
    [InlineData("\"abc\"", "10")]
    public void C08_3_MinimumAndTargetRules(string min, string target) => AssertRejected(Load(Goals(Goal(minimum: min, target: target))));

    [Theory]
    [InlineData("0", "1")]
    [InlineData("0", "0.5")]
    [InlineData("1", "1000000")]
    public void C08_3_ValidMinimumAndTarget(string min, string target) => Assert.Empty(Errors(Load(Goals(Goal(minimum: min, target: target)))));

    [Theory]
    [InlineData("0")]
    [InlineData("100")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("high")]
    public void C08_3_PriorityMustBeAnIntegerFromOneTo99(string priority) => AssertRejected(Load(Goals(Goal(priority: priority))));

    [Theory]
    [InlineData("1")]
    [InlineData("99")]
    public void C08_3_ValidPriorities(string priority) => Assert.Empty(Errors(Load(Goals(Goal(priority: priority)))));

    [Fact]
    public void C08_3_TwoGoalsForTheSameItemInUpkeepAreAnError() =>
        AssertRejected(Load(Goals(Goal("a", "D-Fuel"), Goal("b", "D-Fuel", "1", "5", "2"))), "D-Fuel");

    [Fact]
    public void C08_3_TwoGoalsForTheSameItemInOneTierAreAnError()
    {
        var stock = "stock:\n  - { id: a, item: Oxidiser, measure: cargo, minimum: 1, target: 5, priority: 3 }\n  - { id: b, item: Oxidiser, measure: cargo, minimum: 2, target: 6, priority: 4 }\n";
        var tier = Tier("first", true).Replace("stock: []\n", stock);
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-first.yaml", tier)), "Oxidiser");
    }

    [Fact]
    public void C08_3_AnUnknownFromTierIsAnError() =>
        AssertRejected(Load(Goals(Goal(extra: "    from_tier: no-such-tier\n"))), "no-such-tier");

    [Fact]
    public void C08_3_AKnownFromTierIsFine() =>
        Assert.Empty(Errors(Load(Goals(Goal(extra: "    from_tier: first\n")))));

    [Fact]
    public void C08_7_TankAndCargoIsOnlyAllowedForOneItem()
    {
        var one = Goal(extra: "    measure: tank_and_cargo\n");
        Assert.Empty(Errors(Load(Goals(one))));
        var two = Goals(Goal("a", "D-Fuel", extra: "    measure: tank_and_cargo\n"), Goal("b", "Oxidiser", "1", "5", "2", "    measure: tank_and_cargo\n"));
        AssertRejected(Load(two), "tank_and_cargo");
        AssertRejected(Load(Goals(Goal(extra: "    measure: everywhere\n"))), "measure");
    }

    // ------------------------------------------------------------------ validation: sections

    [Theory]
    [InlineData("travel:\n  min_arrival_chance: 1.5\n")]
    [InlineData("travel:\n  min_arrival_chance: -0.1\n")]
    [InlineData("safety:\n  min_hull_fraction: 1.2\n")]
    [InlineData("safety:\n  min_hull_fraction: -1\n")]
    [InlineData("safety:\n  min_capacitor_fraction: 1.01\n")]
    [InlineData("safety:\n  min_capacitor_fraction: 0.2\n")]               // a warp needs a quarter
    [InlineData("safety:\n  min_capacitor_fraction: 0.2499\n")]
    [InlineData("travel:\n  fuel_safety_factor: 0.99\n")]
    [InlineData("mining:\n  max_beam_seconds: 0\n")]
    [InlineData("mining:\n  max_beam_seconds: -5\n")]
    [InlineData("safety:\n  max_session_minutes: 0\n")]
    [InlineData("safety:\n  take_over_seconds: 121\n")]
    [InlineData("safety:\n  take_over_seconds: -1\n")]
    [InlineData("safety:\n  fuel_reserve_kg: -1\n")]
    [InlineData("reserves:\n  - { item: Oxidiser, keep: -1 }\n")]
    [InlineData("safety:\n  fuel_reserve_kg: .nan\n")]
    [InlineData("mining:\n  max_beam_seconds: .inf\n")]
    public void C08_4_RangesAreChecked(string body) => AssertRejected(Load(Doc(body)));

    [Theory]
    [InlineData("travel:\n  min_arrival_chance: 0\n")]
    [InlineData("travel:\n  min_arrival_chance: 1\n")]
    [InlineData("safety:\n  min_capacitor_fraction: 0.25\n")]
    [InlineData("travel:\n  fuel_safety_factor: 1\n")]
    [InlineData("safety:\n  take_over_seconds: 0\n")]
    [InlineData("safety:\n  take_over_seconds: 120\n")]
    [InlineData("safety:\n  fuel_reserve_kg: 0\n")]
    [InlineData("reserves:\n  - { item: Oxidiser, keep: 0 }\n")]
    [InlineData("reserves:\n  - { item: Oxidiser, keep: 20 }\n")]
    public void C08_4_BoundaryValuesAreAccepted(string body) => Assert.Empty(Errors(Load(Doc(body))));

    // ------------------------------------------------------------------ validation: places

    private static string Place(string id = "p1", string body = "      position: [0, 0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 5\n") =>
        $"mining:\n  places:\n    - id: {id}\n      solar_system_id: 30000001\n{body}";

    [Fact]
    public void C08_5_AValidPlaceLoads() => Assert.Empty(Errors(Load(Doc(Place()))));

    [Theory]
    [InlineData("      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 5\n")]                                                 // no position and no site_id
    [InlineData("      position: [0, 0, 0]\n      radius_m: 0\n      ores: [Floe]\n      max_units_per_trip: 5\n")]
    [InlineData("      position: [0, 0, 0]\n      radius_m: 0.5\n      ores: [Floe]\n      max_units_per_trip: 5\n")]
    [InlineData("      position: [0, 0, 0]\n      radius_m: 1000001\n      ores: [Floe]\n      max_units_per_trip: 5\n")]
    [InlineData("      position: [0, 0, 0]\n      ores: [Floe]\n      max_units_per_trip: 5\n")]                                           // no radius
    [InlineData("      position: [0, 0, 0]\n      radius_m: 1000\n      ores: []\n      max_units_per_trip: 5\n")]
    [InlineData("      position: [0, 0, 0]\n      radius_m: 1000\n      max_units_per_trip: 5\n")]                                       // no ores
    [InlineData("      position: [0, 0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 0\n")]
    [InlineData("      position: [0, 0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: -2\n")]
    [InlineData("      position: [0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 5\n")]                       // not x,y,z
    public void C08_5_PlaceRules(string body) => AssertRejected(Load(Doc(Place(body: body))));

    [Theory]
    [InlineData("1")]
    [InlineData("1000000")]
    public void C08_5_RadiusBoundsAreInclusive(string radius) =>
        Assert.Empty(Errors(Load(Doc(Place(body: $"      site_id: 5\n      radius_m: {radius}\n      ores: [Floe]\n      max_units_per_trip: 5\n")))));

    [Fact]
    public void C08_2_PlaceIdsMustBeUniqueAndWellFormed()
    {
        const string body = "      position: [0, 0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 5\n";
        var twice = Doc(Place("p1", body) + $"    - id: p1\n      solar_system_id: 30000001\n{body}");
        AssertRejected(Load(twice), "p1");
        AssertRejected(Load(Doc(Place("Bad_Id", body))));
    }

    // ------------------------------------------------------------------ validation: travel, mining mode

    [Fact]
    public void C08_6_AllowCastNeedsAHome()
    {
        Assert.Empty(Errors(Load(Doc("travel:\n  allow_cast: true\n"))));             // 23 A: no home needed
        Assert.Empty(Errors(Load(Doc("travel:\n  allow_cast: true\n  home: { solar_system_id: 30000001, site_id: \"901266817\" }\n"))));
        Assert.Empty(Errors(Load(Doc("travel:\n  allow_cast: false\n"))));
    }

    [Fact]
    public void C08_8_RulesModeIsAcceptedWithAllThreeRulesValues()
    {
        var r = Load(Doc("mining:\n  mode: rules\n  rules: { max_distance_m: 500000, max_trip_fuel_kg: 150, no_threats: true }\n"));
        Assert.Empty(Errors(r));
        var c = r.Config!;
        Assert.Equal(PlaceMode.Rules, c.Mining.Mode);
        Assert.Equal(new PlaceRules(500000, 150, true), c.Mining.Rules);
        Assert.Empty(Errors(Load(Doc("mining:\n  mode: approved\n"))));
        AssertRejected(Load(Doc("mining:\n  mode: sometimes\n")));
    }

    [Theory]
    [InlineData("mining:\n  mode: rules\n", null, 400.0)]                                                                          // 23 A: all defaults
    [InlineData("mining:\n  mode: rules\n  rules: { max_trip_fuel_kg: 150 }\n", null, 150.0)]                                      // max_distance_m is optional
    [InlineData("mining:\n  mode: rules\n  rules: { max_distance_m: 5000 }\n", 5000.0, 400.0)]
    public void C08_8_23_RulesModeNeedsNoValuesEveryOneHasADefault(string body, double? distance, double fuel)
    {
        var r = Load(Doc(body));
        Assert.Empty(Errors(r));
        Assert.Equal(new PlaceRules(distance, fuel, true), r.Config!.Mining.Rules);
    }

    [Theory]
    [InlineData("mining:\n  mode: rules\n  rules: { max_distance_m: 5000, max_trip_fuel_kg: 10, no_threats: false }\n")]            // no_threats false is refused
    public void C08_8_RulesModeRefusesNoThreatsFalse(string body) => AssertRejected(Load(Doc(body)));

    [Theory]
    [InlineData("safety:\n  heat_limit_k: 600\n")]
    [InlineData("safety:\n  heat_limit_k: 496\n")]
    [InlineData("safety:\n  heat_limit_k: 400\n  heat_resume_k: 400\n")]                 // resume must be below the limit
    [InlineData("safety:\n  heat_limit_k: 300\n")]                                       // below the default resume of 400
    [InlineData("safety:\n  heat_resume_k: 470\n")]
    [InlineData("safety:\n  threat_clearance_m: 9999\n")]
    [InlineData("safety:\n  threat_clearance_m: 200001\n")]
    [InlineData("travel:\n  hop_above_m: 300000\n")]                                      // above the default max_leap_m
    [InlineData("travel:\n  max_leap_m: 50000\n")]                                        // below the default hop_above_m
    [InlineData("travel:\n  max_leap_m: 200000\n  hop_above_m: 200001\n")]
    public void C08_8_C6_RangesAreChecked(string body) => AssertRejected(Load(Doc(body)));

    [Theory]
    [InlineData("safety:\n  heat_limit_k: 495\n")]
    [InlineData("safety:\n  heat_limit_k: 450\n  heat_resume_k: 449\n")]
    [InlineData("safety:\n  threat_clearance_m: 10000\n")]
    [InlineData("safety:\n  threat_clearance_m: 200000\n")]
    [InlineData("travel:\n  hop_above_m: 200000\n  max_leap_m: 200000\n")]
    [InlineData("travel:\n  allow_hop: false\n")]
    [InlineData("approvals:\n  respawn_wilderness: false\n")]
    [InlineData("travel:\n  retreat_position: [0, 0, 0]\n")]                              // no longer used, still accepted
    public void C08_8_C6_BoundaryValuesAreAccepted(string body) => Assert.Empty(Errors(Load(Doc(body))));

    [Fact]
    public void C08_AC8_AnOldFileWithoutTheNewKeysLoadsWithTheDefaults()
    {
        var r = Load("version: 1\nsafety:\n  fuel_reserve_kg: 100\n  take_over_seconds: 10\ntravel:\n  max_local_flight_m: 100000\n" + Upkeep);
        Assert.Empty(Errors(r));
        var c = r.Config!;
        Assert.Equal(470, c.Safety.HeatLimitK);
        Assert.Equal(400, c.Safety.HeatResumeK);
        Assert.Equal(50000, c.Safety.ThreatClearanceM);
        Assert.Equal(200000, c.Travel.MaxLeapM);
        Assert.Equal(100000, c.Travel.HopAboveM);
        Assert.True(c.Travel.AllowHop);
        Assert.True(c.Approvals.RespawnWilderness);
        Assert.Equal(10, c.Safety.TakeOverSeconds);                                  // what the old file says stays
    }

    [Fact]
    public void C08_AC8_HeatLimit600IsAnErrorWithALineNumber()
    {
        var r = Load("version: 1\n" + Upkeep + "safety:\n  fuel_reserve_kg: 100\n  heat_limit_k: 600\n");
        AssertRejected(r, "heat_limit_k");
        Assert.Contains(Errors(r), e => (e.Path + e.Message).Contains("heat_limit_k") && e.Line == 10);   // version line 1, upkeep 2-7, safety 8, reserve 9, limit 10
    }

    [Fact]
    public void C08_AC8_AnErrandWithTheUnknownNameDanceIsAnErrorWithALineNumber()
    {
        var tier = Tier("first", last: true, extra: "errands:\n  - { name: dance, optional: true, done_when: [ { check: powered } ] }\n");
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", tier));
        AssertRejected(r, "dance");
        var e = Errors(r).First(e => (e.Path + e.Message).Contains("dance"));
        Assert.True(e.Line > 0);
        Assert.Contains("01-first", e.Path + e.Message);
    }

    // ------------------------------------------------------------------ C6: errands in tier files

    private static string ErrandTier(string errands, string keep = "keep:\n  - { check: powered }\n") =>
        Tier("first", last: true, keep: keep, extra: "errands:\n" + errands);

    [Theory]
    [InlineData("dock_supply"), InlineData("loot_container"), InlineData("slingshot"), InlineData("scout"), InlineData("return_to_base")]
    public void C08_C6_KnownErrandNamesAreAccepted(string name)
    {
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", ErrandTier($"  - {{ name: {name}, optional: true, done_when: [ {{ check: left_start }} ] }}\n")));
        Assert.Empty(Errors(r));
        var errand = Assert.Single(r.Config!.Tiers[0].Errands);
        Assert.Equal(name, errand.Name);
        Assert.True(errand.Optional);
        Assert.Equal("left_start", Assert.Single(errand.DoneWhen).Check);
    }

    [Fact]
    public void C08_C6_CutDebrisTakesPiecesAndKeepsItAsAnArgument()
    {
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", ErrandTier("  - { name: cut_debris, pieces: 10, optional: false, done_when: [ { check: module_fitted, item: Torchlighter } ] }\n")));
        Assert.Empty(Errors(r));
        var errand = Assert.Single(r.Config!.Tiers[0].Errands);
        Assert.False(errand.Optional);
        Assert.Equal("10", errand.Args["pieces"]);
    }

    [Theory]
    [InlineData("  - { name: dock_supply, optional: true, done_when: [] }\n")]                                       // done_when needs a check
    [InlineData("  - { name: dock_supply, optional: true }\n")]
    [InlineData("  - { name: dock_supply, optional: true, done_when: [ { check: no_such_check } ] }\n")]
    [InlineData("  - { name: dock_supply, optional: true, done_when: [ { check: source_known } ] }\n")]               // source_known needs any_of
    [InlineData("  - { name: Dock_Supply, optional: true, done_when: [ { check: powered } ] }\n")]
    public void C08_C6_ErrandsNeedAKnownNameAndAKnownDoneWhenCheck(string errands) =>
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-first.yaml", ErrandTier(errands))));

    [Fact]
    public void C08_C6_SourceKnownWithAnyOfIsAccepted()
    {
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", ErrandTier("  - { name: scout, optional: false, done_when: [ { check: source_known, any_of: [Bitumen, Floe] } ] }\n")));
        Assert.Empty(Errors(r));
    }

    [Theory]
    [InlineData("keep:\n  - { check: stock, item: D-Fuel, at_least: 5 }\n")]
    [InlineData("keep:\n  - { check: source_known, any_of: [Floe] }\n")]
    [InlineData("keep:\n  - { check: quiet_site }\n")]
    public void C08_C6_StockSourceKnownAndQuietSiteAreNotAllowedInKeep(string keep) =>
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-first.yaml", Tier("first", last: true, keep: keep))));

    [Fact]
    public void C08_C6_QuietSiteAndSourceKnownAreAllowedInAMilestone()
    {
        var tier = Tier("first", last: false, milestone: "milestone:\n  - { check: quiet_site }\n  - { check: source_known, any_of: [Floe] }\n");
        var last = Tier("second", last: true);
        Assert.Empty(Errors(Load("version: 1\n" + Upkeep, ("01-first.yaml", tier), ("02-second.yaml", last))));
    }

    // ------------------------------------------------------------------ validation: tier files

    [Fact]
    public void C09_NoTierFileAtAllIsAnError()
    {
        Directory.CreateDirectory(dir.File("tiers"));
        var path = dir.File("automation.yaml");
        File.WriteAllText(path, "version: 1\n" + Upkeep);
        var r = ConfigLoader.Load(path);
        AssertRejected(r);
    }

    [Fact]
    public void C09_TierIdsMustBeUnique() =>
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-a.yaml", Tier("same", false)), ("02-b.yaml", Tier("same", true))), "same");

    [Fact]
    public void C09_LimitsPlacesMustNameKnownPlaces()
    {
        const string body = "      position: [0, 0, 0]\n      radius_m: 1000\n      ores: [Floe]\n      max_units_per_trip: 5\n";
        var tier = Tier("first", true).Replace("limits: { recipes: all, ores: all, places: all }", "limits: { recipes: all, ores: all, places: [p1, nowhere] }");
        AssertRejected(Load(Doc(Place("p1", body)), ("01-first.yaml", tier)), "nowhere");
        var ok = Tier("first", true).Replace("limits: { recipes: all, ores: all, places: all }", "limits: { recipes: all, ores: all, places: [p1] }");
        using var other = new TempDir();
        var good = ConfigKit.Load(other, Doc(Place("p1", body)), ("01-first.yaml", ok));
        Assert.Empty(Errors(good));
        Assert.Equal(new[] { "p1" }, good.Config!.Tiers[0].Limits.Places!.ToArray());
        Assert.Null(good.Config.Tiers[0].Limits.Recipes);                // all = null = no limit
        Assert.Null(good.Config.Tiers[0].Limits.Ores);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    [InlineData(-1, false)]
    public void C09_BlueprintCountIsOneToOneHundred(int count, bool valid)
    {
        var tier = Tier("first", true).Replace("blueprints: {}", $"blueprints:\n  ship:\n    modules:\n      - {{ item: Cargo Hold, count: {count} }}\n    sections: []");
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", tier));
        if (valid) Assert.Empty(Errors(r)); else AssertRejected(r);
    }

    [Fact]
    public void C09_GoalIdsStartingWithBuildAreReservedInTierStockToo()
    {
        var tier = Tier("first", true).Replace("stock: []\n", "stock:\n  - { id: build-plates, item: Structural Plate, measure: cargo, minimum: 1, target: 5, priority: 3 }\n");
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-first.yaml", tier)), "build-");
        AssertRejected(Load(Goals(Goal("build-fuel"))), "build-");
    }

    [Fact]
    public void C09_TierErrorsNameTheFileAndTheLine()
    {
        var onLast = Tier("first", last: true, milestone: "milestone:\n  - { check: powered }\n");     // a milestone on the last tier
        var r = Load("version: 1\n" + Upkeep, ("01-first.yaml", onLast));
        AssertRejected(r);
        Assert.Contains(Errors(r), e => e.Line > 0 && (e.Path + e.Message).Contains("01-first"));
    }

    [Theory]
    [InlineData("keep:\n  - { check: stock, item: Oxidiser, at_least: 5, measure: cargo }\n")]    // stock is not allowed in keep
    [InlineData("keep:\n  - { check: no_such_check }\n")]
    [InlineData("")]                                                                                 // a tier without keep
    public void C09_TierRulesFromSpec17(string keep)
    {
        var tier = Tier("first", true, keep: keep);
        AssertRejected(Load("version: 1\n" + Upkeep, ("01-first.yaml", tier)));
    }

    [Fact]
    public void C09_TierContentIsLoadedIntoTheTierConfig()
    {
        var tier = "version: 1\nid: bigger\ntitle: More room\nenter:\n  - { check: can_mine }\n" +
                   "stock:\n  - { id: plates, item: Structural Plate, measure: cargo, minimum: 100, target: 400, priority: 10 }\n" +
                   "blueprints:\n  ship:\n    modules:\n      - { item: Cargo Hold, count: 1 }\n      - { item: { name: Assembler, type_id: 99 }, count: 2, online: true, link_to: [], charge: null }\n    sections: []\n" +
                   "limits: { recipes: all, ores: all, places: all }\nkeep:\n  - { check: module_fitted, item: Cargo Hold }\nhelp: Make room in the hold.\n";
        var r = Load("version: 1\n" + Upkeep, ("01-bigger.yaml", tier));
        Assert.Empty(Errors(r));
        var t = r.Config!.Tiers.Single();
        Assert.Equal("bigger", t.Id);
        Assert.Equal("More room", t.Title);
        Assert.Equal("Make room in the hold.", t.Help);
        Assert.Equal("can_mine", t.Enter.Single().Check);
        Assert.Equal(new GoalConfig("plates", "Structural Plate", StockMeasure.Cargo, 100, 400, 10), t.Stock.Single());
        var bp = Assert.Single(t.Blueprints);
        Assert.Equal("ship", bp.Role);
        Assert.Equal(2, bp.Modules.Count);
        Assert.Equal("Cargo Hold", bp.Modules[0].Item.Name);
        Assert.Equal(1, bp.Modules[0].Count);
        Assert.Equal(new ItemRef("Assembler", 99), bp.Modules[1].Item);
        Assert.True(bp.Modules[1].Online);
        Assert.Equal("module_fitted", t.Keep.Single().Check);
        Assert.Equal("Cargo Hold", t.Keep[0].Args["item"]);
        Assert.Empty(t.Milestone);
    }

    // ------------------------------------------------------------------ warnings

    [Fact]
    public void C08_WarningWhenFuelReserveIsNotBelowTheRefuelThreshold()
    {
        var r = Load(Doc("safety:\n  fuel_reserve_kg: 400\n  refuel_below_kg: 300\n"));
        Assert.NotNull(r.Config);
        Assert.Empty(Errors(r));
        var w = Assert.Single(Warnings(r));
        Assert.Contains("fuel_reserve_kg", w.Path + w.Message);
        var equal = Load(Doc("safety:\n  fuel_reserve_kg: 300\n  refuel_below_kg: 300\n"));
        Assert.Single(Warnings(equal));
    }

    [Fact]
    public void C08_WarningWhenThereAreNoUpkeepGoals()
    {
        var r = Load("version: 1\nupkeep: []\n");
        Assert.NotNull(r.Config);
        Assert.Empty(Errors(r));
        Assert.Single(Warnings(r));
        var absent = Load("version: 1\n");
        Assert.NotNull(absent.Config);
        Assert.Single(Warnings(absent));
    }

    [Fact]
    public void C08_ConfigIsNullWheneverThereIsAnyError_AndWarningsAloneKeepIt()
    {
        var withBoth = Load(Doc("safety:\n  fuel_reserve_kg: 400\n  max_session_minutes: 0\n"));
        Assert.Null(withBoth.Config);
        Assert.NotEmpty(Warnings(withBoth).Concat(Errors(withBoth)));
        var clean = Load(Doc(""));
        Assert.NotNull(clean.Config);
    }
}
