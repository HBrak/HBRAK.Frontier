using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Spec25;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec15;

/// <summary>Spec 15 acceptance criteria (and the Rest part) on the real orchestrator behind the page (auto mode), the fake game and the fake clock.</summary>
[Collection("ui")]
public class OrchestratorTests
{
    private static string Lower(string y) => y.Replace("minimum: 1000 ", "minimum: 200 ").Replace("refuel_below_kg: 1000", "refuel_below_kg: 300").Replace("target: 2500 ", "target: 1000 ");   // the numbers of spec 09, case 2

    private static async Task<UiRig> AutoAsync(Action<UiRig>? world = null, bool lower = false, bool go = true)
    {
        var rig = new UiRig(true, lower ? Lower : null);
        rig.PrepareWorld();
        world?.Invoke(rig);
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        if (go) { var r = await rig.Post("/api/auto", """{"on":true}"""); Assert.True(r.Status == 200, r.Body?.ToJsonString()); }
        return rig;
    }

    private static async Task<string> LogOf(UiRig r) => string.Join(" / ", (await r.StateAsync())["log"]!.AsArray().Select(l => l!["text"]!.ToString()));
    private static string Acts(UiRig r) => string.Join(",", r.Acts().GroupBy(a => a).Select(g => g.Key + "x" + g.Count()));

    // ---------------------------------------------------------------- AC2

    [Fact]
    public async Task P15_AC2_fuel_499_with_a_minimum_of_200_nothing_is_done_about_fuel_in_10_minutes_only_the_rest_switches_the_power_off()
    {
        // The criterion says "no act". Since Rest (2026-12-17) an idle ship is switched off after 60 s, which is one act: that is the only act allowed.
        using var rig = await AutoAsync(r => r.Ghost.World.Fuel = 499, lower: true);
        await rig.PassAsync(TimeSpan.FromMinutes(10), 5);
        var acts = rig.Acts();
        Assert.True(acts.All(a => a is "set_ship_power" or "notify_player"), "acts in 10 minutes: " + Acts(rig));
        Assert.True(acts.Count(a => a == "set_ship_power") <= 1, "acts in 10 minutes: " + Acts(rig));
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command is "start_mining" or "refuel" or "start_industry_job" or "start_job" or "activate_module");
    }

    // ---------------------------------------------------------------- AC5

    [Fact]
    public async Task P15_AC5_Hold_no_mining_starts_Stopped_the_run_ends_the_lease_is_released_and_state_is_saved()
    {
        using var rig = await AutoAsync(go: false);
        // an attack puts the supervisor on Hold (Cooling/Hold: no flying job starts); a dead ship would be Hold with reason dead
        rig.Ghost.World.HullDamage = rig.Ghost.World.HullHp * 0.0;
        await rig.Post("/api/auto", """{"on":true}""");
        await rig.WaitWorldAsync(() => rig.Ghost.ControlHolder is not null, "the run holds the lease", 60);
        var held = await rig.Post("/api/takeover");   // take over = Hold: the app sends no flight commands
        Assert.Equal(200, held.Status);
        int mining = rig.Ghost.Calls.Count(c => c.Command == "start_mining");
        await rig.PassAsync(TimeSpan.FromMinutes(3), 5);
        Assert.Equal(mining, rig.Ghost.Calls.Count(c => c.Command == "start_mining"));
        var stop = await rig.Post("/api/stop");
        Assert.Equal(200, stop.Status);
        var s = await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run ended");
        Assert.Null(rig.Ghost.ControlHolder);
        Assert.True(File.Exists(Path.Combine(rig.DataDir, "state.json")), "state.json is saved");
    }

    // ---------------------------------------------------------------- AC8

    [Fact]
    public async Task P15_AC8_a_foreign_running_job_is_never_stopped_or_collected_before_it_is_ready()
    {
        using var rig = await AutoAsync(r =>
        {
            var w = r.Ghost.World;
            var recipe = w.Recipes.First(x => !x.Print && x.FacilityIds.Contains(FakeWorld.ProcessorId));
            var now = r.Time.GetUtcNow();
            w.Jobs[FakeWorld.ProcessorId] = new FakeJob { JobId = w.NewJobId(), ModuleId = FakeWorld.ProcessorId, Recipe = recipe, Runs = 40, RunsMade = 0, StartedAt = now, EndsAt = now.AddHours(3) };
        });
        await rig.PassAsync(TimeSpan.FromMinutes(20), 5);
        Assert.True(rig.Ghost.World.Jobs.ContainsKey(FakeWorld.ProcessorId), "the foreign job is still there");
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command is "stop_industry_job" or "cancel_industry_job" or "collect_industry_job" or "collect_job" or "stop_job");
        Assert.Equal(40, rig.Ghost.World.Jobs[FakeWorld.ProcessorId].Runs);
    }

    // ---------------------------------------------------------------- Rest (AC14, AC16, AC17)

    [Fact]
    public async Task P15_AC14_idle_for_60_seconds_at_290_K_the_power_goes_off_without_a_flight()
    {
        using var rig = await AutoAsync(r => r.Ghost.World.InternalK = 290, go: false);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => !rig.Ghost.World.Power, "power off", 120);
        Assert.Equal(0, rig.Ghost.Calls.Count(c => c.Command is "activate_module" or "start_flight" or "set_destination"));
        Assert.True(rig.Ghost.World.Speed < 0.5);
    }

    [Fact]
    public async Task P15_AC14_Stop_key_S_ends_the_run_within_15_seconds_with_no_flight_and_leaves_the_power_as_it_is()
    {
        using var rig = await AutoAsync(r => r.Ghost.World.InternalK = 290);
        await rig.PassAsync(TimeSpan.FromSeconds(20), 1);
        bool power = rig.Ghost.World.Power;
        int flights = rig.Ghost.Calls.Count(c => c.Command is "activate_module");
        var t0 = rig.Time.GetUtcNow();
        await rig.Post("/api/stop");
        await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run has ended", 30);
        Assert.True((rig.Time.GetUtcNow() - t0).TotalSeconds <= 15, "ended within 15 s");
        Assert.Equal(flights, rig.Ghost.Calls.Count(c => c.Command is "activate_module"));
        Assert.Equal(power, rig.Ghost.World.Power);
        Assert.Null(rig.Ghost.ControlHolder);
    }

    [Fact]
    public async Task P15_AC14_Park_key_P_on_an_idle_ship_rests_first_power_off_and_then_the_run_ends()
    {
        using var rig = await AutoAsync(r => { r.Ghost.World.InternalK = 290; r.Ghost.World.Rocks.Clear(); });
        await rig.PassAsync(TimeSpan.FromSeconds(20), 1);
        await rig.Post("/api/park");
        await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run ended after the rest", 300);
        Assert.False(rig.Ghost.World.Power, "main power is off; acts " + Acts(rig) + "; log: " + await LogOf(rig));
        Assert.Null(rig.Ghost.ControlHolder);
    }

    [Fact]
    public async Task P15_AC14_Park_key_P_while_the_ship_flies_to_a_rock_the_flight_ends_then_the_rest_switches_the_power_off_and_the_run_ends()
    {
        using var rig = await AutoAsync(r => r.Ghost.World.InternalK = 290);
        await rig.WaitWorldAsync(() => rig.Ghost.World.Speed > 5, "the ship flies to the rock", 120);
        await rig.Post("/api/park");
        await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run ended after the rest", 300);
        Assert.False(rig.Ghost.World.Power, "main power is off; acts " + Acts(rig) + "; log: " + await LogOf(rig));
        Assert.Null(rig.Ghost.ControlHolder);
    }

    [Fact]
    public async Task P15_AC16_resting_30_minutes_without_any_act_the_tier_is_unchanged_and_no_request_about_power()
    {
        using var rig = await AutoAsync(r => r.Ghost.World.InternalK = 290, go: false);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => !rig.Ghost.World.Power, "resting", 120);
        var s = await rig.WaitStateAsync(x => x["mode"]!["resting"]!.GetValue<bool>(), "the page says resting");
        string tier = s["tier"]?["title"]?.ToString() ?? "";
        int acts = rig.Ghost.Calls.Count;
        int actsOnly = rig.Acts().Count;
        await rig.PassAsync(TimeSpan.FromMinutes(30), 5);
        Assert.True(actsOnly == rig.Acts().Count, "acts while resting: " + string.Join(",", rig.Acts().Skip(actsOnly)) + "; log: " + await LogOf(rig));
        s = await rig.StateAsync();
        Assert.Equal(tier, s["tier"]?["title"]?.ToString() ?? "");
        Assert.False(s["question"] is JsonObject);
        Assert.DoesNotContain("power", s["notice"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.False(rig.Ghost.World.Power);
        _ = acts;
    }

    [Fact]
    public async Task P15_AC17_a_running_industry_job_keeps_the_power_on_and_an_NPC_ship_at_30_km_too()
    {
        using var rig = await AutoAsync(r =>
        {
            var w = r.Ghost.World;
            var recipe = w.Recipes.First(x => !x.Print && x.FacilityIds.Contains(FakeWorld.ProcessorId));
            var now = r.Time.GetUtcNow();
            w.Jobs[FakeWorld.ProcessorId] = new FakeJob { JobId = w.NewJobId(), ModuleId = FakeWorld.ProcessorId, Recipe = recipe, Runs = 40, RunsMade = 0, StartedAt = now, EndsAt = now.AddHours(3) };
        }, go: false);
        await rig.RunQueueAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(10), 5);
        Assert.True(rig.Ghost.World.Power, "power stays on while a job of the industry runs");
    }

    [Fact]
    public async Task P15_AC17_an_NPC_ship_at_30_km_the_power_is_not_switched_off()
    {
        using var rig = await AutoAsync(r =>
        {
            var w = r.Ghost.World;
            w.AddShip(new Vec3(w.ShipPosition.X + 30_000, w.ShipPosition.Y, w.ShipPosition.Z), npc: true, type: "Caird");
        }, go: false);
        await rig.RunQueueAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(10), 5);
        Assert.True(rig.Ghost.World.Power, "power stays on with an NPC ship within 50 km; log: " + await LogOf(rig));
    }
}
