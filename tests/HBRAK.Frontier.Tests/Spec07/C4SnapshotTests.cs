using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec07;

/// <summary>M1 change C4 (spec 07, steps 5-9): all optional reads. A refused read gives null and a warning, never a failed snapshot. Replies are live-shaped; the fake supplies them.</summary>
public class C4SnapshotTests : IDisposable
{
    private readonly WorldRig rig = new();
    public void Dispose() => rig.Dispose();

    private static readonly TimeSpan Sec = TimeSpan.FromSeconds(1);

    private SnapshotBuilder Builder(IPlacesStore? store = null, Func<IReadOnlyList<RememberedAssembly>>? assets = null, SnapshotLiveFacts? facts = null) =>
        new(rig.Client, rig.Volumes, rig.Time, rig.Log, new NullTypeNames(), store!, assets ?? (() => new List<RememberedAssembly>()), facts ?? new SnapshotLiveFacts());

    private static GhostReply Reply(JsonNode n) => new(GhostOutcome.Ok, JsonSerializer.SerializeToElement(n), null, TimeSpan.Zero);

    private void CastModuleOnline()
    {
        rig.Ghost.PowerUp();
        rig.Ghost.Override("list_abilities", _ =>
        {
            var o = JsonNode.Parse(Samples.Load("list_abilities").GetRawText())!.AsObject();
            o["ship_powered"] = true;
            o["modules"]![0]!["online"] = true;
            o["modules"]![0]!["slot_mode"] = "cast";
            return Reply(o);
        });
    }

    private int QuoteCalls => rig.Ghost.Calls.Count(c => c.Command == "get_cast_quote");

    // ---------------------------------------------------------------- 5: heat and radius

    [Fact]
    public async Task C4_heat_comes_from_get_temperature()
    {
        rig.Ghost.World.InternalK = 350.4;
        var s = await rig.Snapshot();
        Assert.NotNull(s.Heat);
        Assert.Equal(350.4, s.Heat!.InternalK, 1);
        Assert.Equal(3, s.Heat.ExternalK);                               // shade
        Assert.Equal(500, s.Heat.OverheatAtK);
    }

    [Fact]
    public async Task C4_AC9_a_refused_get_temperature_gives_heat_null_and_a_complete_snapshot_with_a_warning()
    {
        rig.Ghost.FailNext("get_temperature", GhostOutcome.GameRefused, "refused_for_test");
        var s = await rig.Snapshot();
        Assert.Null(s.Heat);
        Assert.Equal(499.4584, s.Vitals.Fuel!.Value, 4);                  // the rest is complete
        Assert.Equal(14, s.Modules.Count);
        Assert.NotEmpty(s.Warnings);
        Assert.Contains(s.Warnings, w => w.Contains("get_temperature"));
    }

    [Fact]
    public async Task C4_the_ship_radius_comes_from_get_ship_state()
    {
        rig.Ghost.World.ShipRadius = 24.0592;
        var s = await rig.Snapshot();
        Assert.Equal(24.0592, s.Ship.RadiusM!.Value, 4);
    }

    // ---------------------------------------------------------------- 6: CanLeap

    private void AddLeap(bool leapOnline, params bool[] boosters)
    {
        rig.Ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999001, TypeId = 95500, Name = "Leap", Group = "Propulsion", Online = leapOnline });
        long id = 1000000999002;
        foreach (var on in boosters) rig.Ghost.World.Modules.Add(new FakeModule { ModuleId = id++, TypeId = 95501, Name = "Leap Booster", Group = "Propulsion", Online = on });
    }

    [Fact]
    public async Task C4_can_leap_is_null_while_power_is_off()
    {
        AddLeap(false, false);
        Assert.Null((await rig.Snapshot()).CanLeap);
    }

    [Fact]
    public async Task C4_can_leap_is_true_with_a_leap_and_a_leap_booster_online()
    {
        rig.Ghost.PowerUp();
        AddLeap(true, true);
        Assert.True((await rig.Snapshot()).CanLeap);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task C4_can_leap_is_false_when_the_leap_or_its_booster_is_offline(bool leapOnline, bool boosterOnline)
    {
        rig.Ghost.PowerUp();
        AddLeap(leapOnline, boosterOnline);
        Assert.False((await rig.Snapshot()).CanLeap);
    }

    [Fact]
    public async Task C4_can_leap_is_false_without_any_leap_and_without_a_booster()
    {
        rig.Ghost.PowerUp();
        Assert.False((await rig.Snapshot()).CanLeap);
        AddLeap(true);
        Assert.False((await rig.Snapshot()).CanLeap);
    }

    // ---------------------------------------------------------------- 7: CanCast by quote

    private static JsonObject Quote(bool castable, string? whyNot = null, double settleLeft = 0, bool fuelShort = false)
    {
        var o = new JsonObject
        {
            ["arrival"] = null, ["castable"] = castable, ["charge_s"] = 2.3, ["cooldown_s"] = 0.0, ["distance"] = 1500000.0, ["fuel_held_kg"] = 1930.0, ["fuel_kg"] = 60.0,
            ["fuel_short"] = fuelShort, ["heat_limit_k"] = 800.0, ["reaches"] = new JsonObject { ["fathom"] = 321287732.45 }, ["settle_left_s"] = settleLeft, ["temperature_k"] = 12.0, ["transit_s"] = 3.0
        };
        if (whyNot != null) o["why_not"] = whyNot;
        return o;
    }

    [Fact]
    public async Task C4_can_cast_is_true_when_the_quote_says_castable()
    {
        CastModuleOnline();
        Assert.True((await rig.Snapshot()).CanCast);
        var call = rig.Ghost.Calls.Last(c => c.Command == "get_cast_quote");
        Assert.Equal(0, (int)call.Arguments["target_id"]!);
        Assert.Equal(1500000, (double)call.Arguments["distance"]!, 0);
    }

    [Fact]
    public async Task C4_AC9_castable_false_with_why_not_about_the_own_field_gives_can_cast_false()
    {
        CastModuleOnline();
        rig.Ghost.Override("get_cast_quote", _ => Reply(Quote(false, "Your ship is inside the cast field of its own Cast Torch")));
        Assert.False((await rig.Snapshot()).CanCast);
    }

    [Fact]
    public async Task C4_AC9_castable_false_only_because_of_the_settle_time_keeps_can_cast_true()
    {
        CastModuleOnline();
        rig.Ghost.Override("get_cast_quote", _ => Reply(Quote(false, "The caster is still settling", settleLeft: 12)));
        Assert.True((await rig.Snapshot()).CanCast);
    }

    [Fact]
    public async Task C4_castable_false_only_because_of_a_short_fuel_load_keeps_can_cast_true()
    {
        CastModuleOnline();
        rig.Ghost.Override("get_cast_quote", _ => Reply(Quote(false, "Not enough fuel", fuelShort: true)));
        Assert.True((await rig.Snapshot()).CanCast);
    }

    [Fact]
    public async Task C4_without_an_online_cast_module_can_cast_is_false_and_no_quote_is_asked()
    {
        rig.Ghost.PowerUp();
        Assert.False((await rig.Snapshot()).CanCast);
        Assert.Equal(0, QuoteCalls);
    }

    [Fact]
    public async Task C4_can_cast_is_null_while_power_is_off_and_no_quote_is_asked()
    {
        Assert.Null((await rig.Snapshot()).CanCast);
        Assert.Equal(0, QuoteCalls);
    }

    [Fact]
    public async Task C4_a_refused_quote_gives_can_cast_null_and_a_warning_not_a_failed_snapshot()
    {
        CastModuleOnline();
        rig.Ghost.FailNext("get_cast_quote", GhostOutcome.GameRefused, "refused_for_test");
        var s = await rig.Snapshot();
        Assert.Null(s.CanCast);
        Assert.Contains(s.Warnings, w => w.Contains("get_cast_quote"));
    }

    [Fact]
    public async Task C4_the_quote_is_reread_after_10_minutes_not_before()
    {
        CastModuleOnline();
        var builder = Builder();
        await rig.Snapshot(builder);
        Assert.Equal(1, QuoteCalls);
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        await rig.Snapshot(builder);
        Assert.Equal(1, QuoteCalls);
        rig.Time.Advance(TimeSpan.FromMinutes(6));
        await rig.Snapshot(builder);
        Assert.Equal(2, QuoteCalls);
    }

    [Fact]
    public async Task C4_the_quote_is_reread_when_the_modules_change()
    {
        CastModuleOnline();
        var builder = Builder();
        await rig.Snapshot(builder);
        rig.Ghost.World.Modules.Add(new FakeModule { ModuleId = 1000000999050, TypeId = 95600, Name = "Cast Torch", Group = "Caster", Online = true });
        await rig.Snapshot(builder);
        Assert.Equal(2, QuoteCalls);
    }

    // ---------------------------------------------------------------- 8: you_have and Fitting

    private static FakeRecipe OxidiserRecipe(FakeGhost g) => g.World.Recipe(73)!;

    private async Task<WorldSnapshot> WithPlan(SnapshotBuilder builder, params int[] recipes)
    {
        builder.SetPlanRecipes(recipes);
        return await rig.Snapshot(builder);
    }

    [Fact]
    public async Task C4_you_have_of_each_input_is_kept()
    {
        rig.Ghost.World.AddCargo(97938, "Bitumen", 5, MaterialUnit.Units);
        var s = await rig.Snapshot();
        var bitumen = s.Recipes.First(r => r.RecipeId == 13).Inputs[0];
        Assert.Equal(5, bitumen.YouHave);
    }

    [Fact]
    public async Task C4_AC10_a_recipe_of_the_plan_with_no_fitting_stack_has_an_empty_fitting_not_null()
    {
        rig.Ghost.PowerUp();
        rig.Ghost.World.AddCargo(96717, "Water", 600, MaterialUnit.Kg);
        foreach (var i in OxidiserRecipe(rig.Ghost).Inputs) i.Fits = _ => false;
        var s = await WithPlan(Builder(), 73);
        var input = s.Recipes.First(r => r.RecipeId == 73).Inputs.Single(i => i.TypeId == null);
        Assert.NotNull(input.Fitting);
        Assert.Empty(input.Fitting!);
    }

    [Fact]
    public async Task C4_AC10_a_recipe_outside_the_plan_has_fitting_null()
    {
        rig.Ghost.PowerUp();
        rig.Ghost.World.AddCargo(96717, "Water", 600, MaterialUnit.Kg);
        var s = await WithPlan(Builder(), 73);
        Assert.All(s.Recipes.Where(r => r.RecipeId != 73).SelectMany(r => r.Inputs), i => Assert.Null(i.Fitting));
        var without = await rig.Snapshot();
        Assert.All(without.Recipes.SelectMany(r => r.Inputs), i => Assert.Null(i.Fitting));
    }

    [Fact]
    public async Task C4_the_fitting_stacks_become_fitting_stacks_with_their_quantity()
    {
        rig.Ghost.PowerUp();
        var good = rig.Ghost.World.AddCargo(96717, "Water", 600, MaterialUnit.Kg);
        var poor = rig.Ghost.World.AddCargo(97999, "Salts", 700, MaterialUnit.Kg);
        foreach (var i in OxidiserRecipe(rig.Ghost).Inputs) i.Fits = st => st.ItemId == good.ItemId;
        var s = await WithPlan(Builder(), 73);
        var fitting = s.Recipes.First(r => r.RecipeId == 73).Inputs.Single(i => i.TypeId == null).Fitting!;
        var stack = Assert.Single(fitting);
        Assert.Equal(good.ItemId, stack.ItemId);
        Assert.Equal(96717, stack.TypeId);
        Assert.Equal(600, stack.Quantity);
        Assert.NotEqual(poor.ItemId, stack.ItemId);
    }

    [Fact]
    public async Task C4_the_fitting_is_cached_until_the_set_of_cargo_item_ids_changes()
    {
        rig.Ghost.PowerUp();
        rig.Ghost.World.AddCargo(96717, "Water", 600, MaterialUnit.Kg);
        var builder = Builder();
        int Asked() => rig.Ghost.Calls.Count(c => c.Command == "list_recipes" && c.Arguments.ContainsKey("recipe_id"));
        await WithPlan(builder, 73);
        var first = Asked();
        Assert.True(first >= 1);
        await WithPlan(builder, 73);
        Assert.Equal(first, Asked());
        rig.Ghost.World.AddCargo(97999, "Salts", 10, MaterialUnit.Kg);                    // a new stack: a new item id
        await WithPlan(builder, 73);
        Assert.True(Asked() > first);
    }

    // ---------------------------------------------------------------- 9: threats and other assemblies

    [Fact]
    public async Task C4_threats_come_from_the_places_store()
    {
        var store = new FilePlacesStore(rig.Dir.File("places.json"), rig.Time, new List<MiningPlace>());
        var spot = new ThreatSpot(30000001, new Vec3(5, 6, 7), 3, true, true, rig.Time.GetUtcNow());
        store.RecordThreatSpot(spot);
        var s = await rig.Snapshot(Builder(store));
        var t = Assert.Single(s.Threats);
        Assert.Equal(spot.Position, t.Position);
        Assert.True(t.Attacked);
        Assert.True(t.Npc);
    }

    [Fact]
    public async Task C4_other_assemblies_come_from_the_asset_book()
    {
        var seen = new RememberedAssembly("base", 4242, 30000001, new Vec3(1, 2, 3), new List<ModuleState>(), new List<SectionState>(), new List<CargoStack>(), rig.Time.GetUtcNow());
        var s = await rig.Snapshot(Builder(assets: () => new[] { seen }));
        Assert.Equal("ship", s.AssemblyRole);
        Assert.Equal("base", Assert.Single(s.OtherAssemblies).Role);
        Assert.Empty((await rig.Snapshot()).OtherAssemblies);
    }

    // ---------------------------------------------------------------- C2: live facts for the policy come from the latest snapshot

    [Fact]
    public async Task C4_C2_live_facts_know_the_leap_and_the_remedies_of_the_latest_snapshot_and_unknown_ids_are_false()
    {
        rig.Ghost.PowerUp();
        AddLeap(true, true);
        var salve = rig.Ghost.World.AddCargo(98700, "Thermal Salve", 2, MaterialUnit.Units);
        var junk = rig.Ghost.World.AddCargo(98701, "Junk Metal", 5, MaterialUnit.Units);
        var facts = new SnapshotLiveFacts();
        var s = await rig.Snapshot(Builder(facts: facts));
        facts.Update(s);
        Assert.True(facts.IsLeap(1000000999001));
        Assert.False(facts.IsLeap(1000000999002));                         // a booster is not the Leap
        Assert.False(facts.IsLeap(123));
        Assert.True(facts.IsRemedy(salve.ItemId));
        Assert.False(facts.IsRemedy(junk.ItemId));
        Assert.False(facts.IsRemedy(124));
        Assert.False(facts.InstalledByApp(1000000999001));
        facts.MarkInstalledByApp(1000000999001);
        Assert.True(facts.InstalledByApp(1000000999001));
        facts.ForgetInstalledByApp(1000000999001);
        Assert.False(facts.InstalledByApp(1000000999001));
    }

    // ---------------------------------------------------------------- all new reads are reads

    [Fact]
    public async Task C4_every_call_the_builder_makes_is_a_read()
    {
        CastModuleOnline();
        await rig.Snapshot();
        rig.AssertOnlyReads();
    }
}
