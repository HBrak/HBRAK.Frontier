using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.TestWorld;

namespace HBRAK.Frontier.Tests.Spec09;

/// <summary>M1 change C8 (spec 09): quality, yield per output, split runs, per_run 0 for volume inputs. Recipes are built by hand with synthetic type ids.</summary>
public class C8PlannerTests
{
    private const int Silica = 97201, Feldspar = 97202, Widget = 97210;
    private const int Carbon = 97301, Platinoids = 97302, SiliconCarbide = 97303, HeatingElement = 97310;
    private const int Bloom = 97701, NickelIron = 97710, IronSulfide = 97711, Tetrataenite = 97712, Schreibersite = 97713;
    private const int Resonant = 97401, Thing = 97410;

    private static GoalConfig Goal(string id, string item, double min, double target, int prio = 10) => new(id, item, StockMeasure.Cargo, min, target, prio);

    private static Plan Run(TestWorld w, IEnumerable<GoalConfig> goals, IReadOnlyDictionary<(int, int, int), double>? yields = null) =>
        Planner.Build(new PlannerInput(w.Build(), TestWorld.Config(), goals.ToList(), new TierLimits(null, null, null), new HashSet<string>(),
            yields ?? new Dictionary<(int, int, int), double>())).Plan;

    private static void Name(TestWorld w, int id, string name, MaterialUnit unit, double volume)
    {
        w.TypeNames[id] = name;
        w.Units[id] = unit;
        w.Volumes[id] = volume;
    }

    // ---------------------------------------------------------------- 1. quality

    private static TestWorld WidgetWorld(IReadOnlyList<FittingStack>? fitting, double silica = 6512, double feldspar = 576)
    {
        var w = Default();
        Name(w, Silica, "Test Silica", MaterialUnit.Kg, 0.001);
        Name(w, Feldspar, "Test Feldspar", MaterialUnit.Kg, 0.001);
        Name(w, Widget, "Test Widget", MaterialUnit.Units, 0.01);
        var input = new RecipeInput(0, null, new[] { Silica, Feldspar }, 576, null, MaterialUnit.Kg) { Fitting = fitting };
        w.Recipes.Add(new Recipe(9900, "Test Widget", RecipeKind.Print, 10, 10, new[] { PrinterId }, new[] { input }, new[] { new RecipeOutput(Widget, 1, MaterialUnit.Units) }));
        if (silica > 0) w.Add(Silica, silica);                      // cargo item id 5000
        if (feldspar > 0) w.Add(Feldspar, feldspar);                // cargo item id 5001
        return w;
    }

    private static PlanStep WidgetStep(Plan p) => Assert.Single(p.Steps, s => s.RecipeId == 9900);

    [Fact]
    public void C8_1_with_silica_not_fitting_and_feldspar_fitting_the_step_uses_feldspar()
    {
        var p = Run(WidgetWorld(new[] { new FittingStack(5001, Feldspar, 576) }), new[] { Goal("widget", "Test Widget", 1, 1) });
        var step = WidgetStep(p);
        var choice = Assert.Single(step.Inputs);
        Assert.Equal(Feldspar, choice.TypeId);
        Assert.True(step.StartableRuns >= 1);
        Assert.Empty(p.Acquisitions);
    }

    [Fact]
    public void C8_1_stock_is_the_sum_of_the_fitting_stacks_of_one_type_other_stacks_count_as_not_there()
    {
        // 6,512 kg Silica aboard, but only 100 kg of it fits: not enough for one run of 576 kg
        var p = Run(WidgetWorld(new[] { new FittingStack(5000, Silica, 100) }, feldspar: 0), new[] { Goal("widget", "Test Widget", 1, 1) });
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 9900 && s.StartableRuns >= 1);
    }

    [Fact]
    public void C8_1_two_fitting_stacks_of_one_type_are_added_up()
    {
        var w = Default();
        Name(w, Silica, "Test Silica", MaterialUnit.Kg, 0.001);
        Name(w, Feldspar, "Test Feldspar", MaterialUnit.Kg, 0.001);
        Name(w, Widget, "Test Widget", MaterialUnit.Units, 0.01);
        var input = new RecipeInput(0, null, new[] { Silica, Feldspar }, 576, null, MaterialUnit.Kg) { Fitting = new[] { new FittingStack(5000, Feldspar, 300), new FittingStack(5001, Feldspar, 300) } };
        w.Recipes.Add(new Recipe(9900, "Test Widget", RecipeKind.Print, 10, 10, new[] { PrinterId }, new[] { input }, new[] { new RecipeOutput(Widget, 1, MaterialUnit.Units) }));
        w.Add(Feldspar, 300).Add(Feldspar, 300);                  // two stacks: ids 5000 and 5001
        var step = WidgetStep(Run(w, new[] { Goal("widget", "Test Widget", 1, 1) }));
        Assert.Equal(Feldspar, Assert.Single(step.Inputs).TypeId);
        Assert.True(step.StartableRuns >= 1);
    }

    [Fact]
    public void C8_1_nothing_aboard_fits_gives_a_step_with_no_startable_run()
    {
        var p = Run(WidgetWorld(Array.Empty<FittingStack>()), new[] { Goal("widget", "Test Widget", 1, 1) });
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 9900 && s.StartableRuns >= 1);
    }

    [Fact]
    public void C8_1_fitting_null_means_not_read_so_the_type_decides_and_the_step_is_not_confirmed()
    {
        var p = Run(WidgetWorld(null), new[] { Goal("widget", "Test Widget", 1, 1) });
        var step = WidgetStep(p);
        Assert.False(step.Confirmed);
        Assert.True(step.StartableRuns >= 1);
        Assert.Contains(Assert.Single(step.Inputs).TypeId, new[] { Silica, Feldspar });
    }

    // ---------------------------------------------------------------- 2. yield per output

    private static TestWorld BloomWorld()
    {
        var w = Default();
        w.HoldCapacity = 349.8;
        Name(w, Bloom, "Test Bloom", MaterialUnit.Units, 0.1);
        Name(w, NickelIron, "Test Nickel-iron", MaterialUnit.Kg, 0.0001);
        Name(w, IronSulfide, "Test Iron sulfide", MaterialUnit.Kg, 0.0001);
        Name(w, Tetrataenite, "Test Tetrataenite", MaterialUnit.Kg, 0.0001);
        Name(w, Schreibersite, "Test Schreibersite", MaterialUnit.Kg, 0.0001);
        w.Recipes.Add(new Recipe(9022, "Test Bloom", RecipeKind.Refine, 1, 12, new[] { ProcessorId },
            new[] { new RecipeInput(0, Bloom, new List<int>(), 1, null, MaterialUnit.Units) },
            new[]
            {
                new RecipeOutput(NickelIron, 6664, MaterialUnit.Kg), new RecipeOutput(IronSulfide, 293, MaterialUnit.Kg),
                new RecipeOutput(Tetrataenite, 177, MaterialUnit.Kg), new RecipeOutput(Schreibersite, 94.1948, MaterialUnit.Kg)
            }));
        return w;
    }

    private static double RunsOf(Plan p, int recipe) => p.Steps.Where(s => s.RecipeId == recipe).Sum(s => s.Runs);

    [Fact]
    public void C8_2_a_factor_on_one_by_product_leaves_the_main_output_at_nominal()
    {
        // the last by-product, Schreibersite, came out at 33 %; Nickel-iron stays at 6,664 per Bloom: 13,328 kg are two runs
        var yields = new Dictionary<(int, int, int), double> { [(9022, Bloom, Schreibersite)] = 0.33 };
        var p = Run(BloomWorld(), new[] { Goal("ni", "Test Nickel-iron", 13328, 13328) }, yields);
        Assert.Equal(2, RunsOf(p, 9022));
        Assert.Equal(2, Assert.Single(p.Acquisitions, a => a.TypeId == Bloom).Quantity);
    }

    [Fact]
    public void C8_2_the_factor_applies_to_the_output_it_names()
    {
        var yields = new Dictionary<(int, int, int), double> { [(9022, Bloom, Schreibersite)] = 0.33 };
        var p = Run(BloomWorld(), new[] { Goal("sch", "Test Schreibersite", 62, 62) }, yields);
        Assert.Equal(2, RunsOf(p, 9022));                                    // 94.19 x 0.33 = 31.08 per run: two runs for 62 kg
        var nominal = Run(BloomWorld(), new[] { Goal("sch", "Test Schreibersite", 62, 62) });
        Assert.Equal(1, RunsOf(nominal, 9022));
    }

    [Fact]
    public void C8_2_a_factor_on_the_main_output_scales_the_runs()
    {
        var yields = new Dictionary<(int, int, int), double> { [(9022, Bloom, NickelIron)] = 0.5 };
        var p = Run(BloomWorld(), new[] { Goal("ni", "Test Nickel-iron", 13328, 13328) }, yields);
        Assert.Equal(4, RunsOf(p, 9022));
    }

    [Fact]
    public void C8_2_a_factor_for_another_recipe_or_material_changes_nothing()
    {
        var yields = new Dictionary<(int, int, int), double> { [(9023, Bloom, NickelIron)] = 0.1, [(22, Silica, NickelIron)] = 0.1 };
        Assert.Equal(2, RunsOf(Run(BloomWorld(), new[] { Goal("ni", "Test Nickel-iron", 13328, 13328) }, yields), 9022));
    }

    // ---------------------------------------------------------------- 3. split runs

    private static TestWorld HeatingWorld(double carbon, double platinoids, double silicon = 0)
    {
        var w = Default();
        w.HoldCapacity = 349.8;
        Name(w, Carbon, "Test Carbon", MaterialUnit.Kg, 0.0001);
        Name(w, Platinoids, "Test Platinoids", MaterialUnit.Kg, 0.0001);
        Name(w, SiliconCarbide, "Test Silicon carbide", MaterialUnit.Kg, 0.0001);
        Name(w, HeatingElement, "Test Heating Element", MaterialUnit.Units, 0.01);
        w.Recipes.Add(new Recipe(9068, "Test Heating Element", RecipeKind.Print, 10, 30, new[] { PrinterId },
            new[] { new RecipeInput(0, null, new[] { Carbon, Platinoids, SiliconCarbide }, 1053, null, MaterialUnit.Kg) },
            new[] { new RecipeOutput(HeatingElement, 1, MaterialUnit.Units) }));
        if (carbon > 0) w.Add(Carbon, carbon);
        if (platinoids > 0) w.Add(Platinoids, platinoids);
        if (silicon > 0) w.Add(SiliconCarbide, silicon);
        return w;
    }

    [Fact]
    public void C8_3_no_single_material_covers_all_runs_so_the_covered_runs_form_one_step_and_the_rest_another()
    {
        // 10,530 kg Carbon cover 10 runs, 21,060 kg Platinoids cover 20 runs
        var p = Run(HeatingWorld(10530, 21060), new[] { Goal("he", "Test Heating Element", 30, 30) });
        var steps = p.Steps.Where(s => s.RecipeId == 9068).OrderBy(s => s.Runs).ToList();
        Assert.Equal(2, steps.Count);
        Assert.Equal(new[] { 10.0, 20.0 }, steps.Select(s => s.Runs));
        Assert.Equal(Carbon, Assert.Single(steps[0].Inputs).TypeId);
        Assert.Equal(Platinoids, Assert.Single(steps[1].Inputs).TypeId);
        Assert.Empty(p.Acquisitions);
    }

    [Fact]
    public void C8_3_three_materials_may_make_three_steps_and_runs_are_never_mixed_inside_one_step()
    {
        var p = Run(HeatingWorld(10530, 10530, 10530), new[] { Goal("he", "Test Heating Element", 30, 30) });
        var steps = p.Steps.Where(s => s.RecipeId == 9068).ToList();
        Assert.Equal(30, steps.Sum(s => s.Runs));
        Assert.All(steps, s => Assert.Single(s.Inputs));                     // one material per step
        Assert.Equal(3, steps.Select(s => s.Inputs[0].TypeId).Distinct().Count());
    }

    [Fact]
    public void C8_3_one_material_that_covers_everything_stays_one_step()
    {
        var p = Run(HeatingWorld(31590, 0), new[] { Goal("he", "Test Heating Element", 30, 30) });
        var step = Assert.Single(p.Steps, s => s.RecipeId == 9068);
        Assert.Equal(30, step.Runs);
    }

    [Fact]
    public void C8_3_what_the_cargo_cannot_cover_is_obtained_as_a_material_for_the_rest()
    {
        var p = Run(HeatingWorld(10530, 0), new[] { Goal("he", "Test Heating Element", 30, 30) });
        Assert.Equal(30, p.Steps.Where(s => s.RecipeId == 9068).Sum(s => s.Runs));
        Assert.NotEmpty(p.Acquisitions);                                     // 20 more runs need raw material that is not aboard
    }

    // ---------------------------------------------------------------- 4. per_run 0 for volume inputs

    private static TestWorld ThingWorld(double resonantKg)
    {
        var w = Default();
        Name(w, Resonant, "Test Resonant Rock", MaterialUnit.Kg, 0.001);
        Name(w, Thing, "Test Thing", MaterialUnit.Units, 0.01);
        w.Recipes.Add(new Recipe(9316, "Test Thing", RecipeKind.Print, 10, 5, new[] { PrinterId },
            new[] { new RecipeInput(0, null, new[] { Resonant }, 0.0, 0.012, MaterialUnit.Kg) },        // per_run is 0, per_run_m3 is set
            new[] { new RecipeOutput(Thing, 1, MaterialUnit.Units) }));
        if (resonantKg > 0) w.Add(Resonant, resonantKg);
        return w;
    }

    [Fact]
    public void C8_4_an_input_with_per_run_zero_and_a_volume_is_never_treated_as_needing_nothing()
    {
        var p = Run(ThingWorld(0), new[] { Goal("thing", "Test Thing", 1, 1) });
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 9316 && s.State == StepState.Ready);
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 9316 && s.StartableRuns >= 1);
        var need = Assert.Single(p.Acquisitions, a => a.TypeId == Resonant);
        Assert.Equal(12, need.Quantity, 3);                                  // 0.012 m3 at 0.001 m3 per kg
    }

    [Fact]
    public void C8_4_with_enough_material_aboard_the_volume_input_is_covered()
    {
        var p = Run(ThingWorld(50), new[] { Goal("thing", "Test Thing", 1, 1) });
        var step = Assert.Single(p.Steps, s => s.RecipeId == 9316);
        Assert.True(step.StartableRuns >= 1);
        Assert.Empty(p.Acquisitions);
    }

    [Fact]
    public void C8_4_a_little_material_that_does_not_cover_one_run_does_not_start()
    {
        var p = Run(ThingWorld(5), new[] { Goal("thing", "Test Thing", 1, 1) });
        Assert.DoesNotContain(p.Steps, s => s.RecipeId == 9316 && s.StartableRuns >= 1);
    }
}
