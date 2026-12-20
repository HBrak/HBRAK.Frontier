using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec23;

/// <summary>Spec 23 part C and criteria 5, 6, 8, 9, 10 on the real search, pilot and scanner over the fake. Leads are put into the store (as a scan of signal clusters would).</summary>
public class SearchTests
{
    private static readonly SearchGoal Goal = new("Noble", SourceSearch.WantedKeyOf(new[] { "Noble" }), _ => false, false);
    private const int System = 30000001;

    private static void Rich(FreeRig f)
    {
        f.World.AddCargo(FakeWorld.DFuelTypeId, "D-Fuel", 1500, HBRAK.Frontier.Domain.MaterialUnit.Kg);      // fuel for the legs, the way back and the 500 kg floor
        f.Ghost.Override("list_signatures", _ => null);
    }

    private static Lead L(FreeRig f, string id, double ahead, double side = 0, int count = 12) =>
        new(id, System, f.Ahead(ahead, side), "cluster", count, null, f.Rig.Time.GetUtcNow(), f.Rig.Time.GetUtcNow());

    private static async Task<JobReport> Run(FreeRig f, SourceSearch s) => await f.Rig.Drive(s.RunAsync(Goal, default), 1, 20000);

    // ---------------------------------------------------------------- AC5

    [Fact]
    public async Task P23_AC5_all_leads_of_ring_1_are_visited_before_any_of_ring_2_and_the_ring_grows_only_after_that()
    {
        using var f = new FreeRig();
        Rich(f);
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "far", 600_000));                                  // ring 2 (200 km - 1,000 km)
        f.Rig.Store.RecordLead(L(f, "near-b", 150_000, 30_000));                       // ring 1
        f.Rig.Store.RecordLead(L(f, "near-a", 120_000, -30_000));
        await f.Prime();
        var result = await Run(f, f.Search());
        var order = f.Rig.Store.Visits.OrderBy(v => v.At).Select(v => v.LeadId).ToList();
        Assert.True(order.IndexOf("far") > order.IndexOf("near-a") && order.IndexOf("far") > order.IndexOf("near-b"), "visited: " + string.Join(",", order) + " / " + result.Code + ": " + result.Message);
        Assert.Contains(f.Feed.Lines, l => l.Contains("200 km") && l.Contains("1,000 km"));
        Assert.True(f.Rig.Store.Ring(Goal.WantedKey) >= 1);
    }

    [Fact]
    public async Task P23_AC5_after_a_restart_the_search_continues_in_the_same_ring()
    {
        using var f = new FreeRig();
        Rich(f);
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "near", 120_000));
        await f.Prime();
        await Run(f, f.Search());
        var ring = f.Rig.Store.Ring(Goal.WantedKey);
        Assert.True(ring >= 1, "the ring grew once the near lead was used");
        var again = new FilePlacesStore(f.Rig.Dir.File("places.json"), f.Rig.Time, new List<MiningPlace>());
        Assert.Equal(ring, again.Ring(Goal.WantedKey));
    }

    // ---------------------------------------------------------------- AC6

    [Fact]
    public async Task P23_AC6_leads_at_the_same_distance_from_the_ship_the_one_nearer_to_home_goes_first()
    {
        using var f = new FreeRig();
        Rich(f);
        f.Rig.Store.RecordSafeRest(System, f.Ahead(0, 100_000));                       // home 100 km to the side
        f.Rig.Store.RecordLead(L(f, "a-away-from-home", 0, -150_000));                 // 250 km from home: ring 2, though 150 km from the ship
        f.Rig.Store.RecordLead(L(f, "z-near-home", 0, 150_000));                       // 50 km from home: ring 1, also 150 km from the ship
        await f.Prime();
        await Run(f, f.Search());
        var order = f.Rig.Store.Visits.OrderBy(v => v.At).Select(v => v.LeadId).ToList();
        Assert.Equal("z-near-home", order.FirstOrDefault());
    }

    // ---------------------------------------------------------------- AC8

    [Fact]
    public async Task P23_AC8_fuel_not_enough_for_leg_way_back_and_reserve_no_departure_then_with_fuel_the_search_goes_on()
    {
        using var f = new FreeRig();
        f.Ghost.Override("list_signatures", _ => null);
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "lead", 120_000));
        await f.Prime();
        var s = f.Search();
        var first = await Run(f, s);
        Assert.Equal(JobOutcome.Blocked, first.Outcome);
        Assert.Contains("fuel", first.Code + first.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, f.Count("fly_to") + f.Count("activate_module") + f.Count("cast_commit"));
        Assert.Contains(f.Feed.Lines, l => l.Contains("fuel", StringComparison.OrdinalIgnoreCase));
        f.World.AddCargo(FakeWorld.DFuelTypeId, "D-Fuel", 1500, HBRAK.Frontier.Domain.MaterialUnit.Kg);
        await Run(f, s);
        Assert.Contains(f.Rig.Store.Visits, v => v.LeadId == "lead");
    }

    // ---------------------------------------------------------------- AC9

    [Fact]
    public async Task P23_AC9_all_leads_used_one_message_then_the_search_ends_and_does_not_loop()
    {
        using var f = new FreeRig();
        Rich(f);
        f.Rig.Store.RecordSafeRest(System, f.Start);
        await f.Prime();
        var s = f.Search();
        var one = await Run(f, s);
        var two = await Run(f, s);
        Assert.Equal(JobOutcome.Blocked, one.Outcome);
        Assert.Equal("leads_used", one.Code);
        Assert.Equal("leads_used", two.Code);
        Assert.Single(f.Feed.Alerts);
    }

    /// <summary>Found with the real game on 2026-12-19: three leads around the ship, then 24 hours of rest although the map is full of places.</summary>
    [Fact]
    public async Task When_the_leads_are_used_the_search_goes_on_at_the_next_natural_place_of_the_map_once()
    {
        using var f = new FreeRig();
        Rich(f);
        f.World.CastEnabled = true;
        f.World.Sites[901] = new Vec3(5e9, 0, 0);
        f.World.Sites[902] = new Vec3(3e9, 0, 0);
        static HBRAK.Frontier.Ghost.GhostReply Reply(string json) => new(HBRAK.Frontier.Ghost.GhostOutcome.Ok, global::System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        f.Ghost.Override("list_cast_targets", _ => Reply("""{"count":2,"targets":[{"distance":3e9,"kind":"site","name":"Hot","target_id":902},{"distance":5e9,"kind":"site","name":"Crossing","target_id":901}]}"""));
        f.Ghost.Override("get_map_info", q => q.Arguments?["item_id"] is not { } id ? null
            : Reply("{\"body\":[{\"caption\":\"Local Temperature\",\"text\":\"" + (id.ToJsonString().Contains("901") ? 300 : 600) + " K\"},{\"caption\":\"Classification\",\"text\":\"NATURAL\"}]}"));
        f.Rig.Store.RecordSafeRest(System, f.Start);
        await f.Prime();
        var end = await Run(f, f.Search());
        Assert.Equal("leads_used", end.Code);
        Assert.True(f.Count("cast_commit") >= 1);
        Assert.All(f.Ghost.Calls.Where(c => c.Command == "cast_plot"), c => Assert.Contains("901", c.Arguments!.ToJsonString()));
        Assert.Contains(f.Feed.Lines, l => l.Contains("Crossing"));
        Assert.NotNull(f.Rig.Store.LastVisit("site-901"));
        Assert.Null(f.Rig.Store.LastVisit("site-902"));
    }

    [Theory]
    [InlineData(306, 11, 1000442L, true)]      // Freighter Wreck
    [InlineData(306, 11, 500021L, true)]       // Insulated Tank
    [InlineData(5128, 6, 1L, false)]           // a player's wreck
    [InlineData(306, 11, 1L, false)]
    [InlineData(306, 11, 2112120927L, false)]  // a character
    [InlineData(5128, 6, 1000442L, false)]
    [InlineData(306, 6, 1000442L, false)]
    public void Only_NPC_containers_may_be_looted(int group, int category, long owner, bool may) => Assert.Equal(may, SalvageRules.MayLoot(group, category, owner));

    [Fact]
    public void Useful_things_first_and_room_is_kept_for_ore()
    {
        Assert.True(SalvageRules.Take("Control Frame", 1, 2));
        Assert.False(SalvageRules.Take("Control Frame", 3, 2));
        Assert.True(SalvageRules.Take("Debris", 0.9, 100));
        Assert.False(SalvageRules.Take("Debris", 0.9, 20));
        Assert.False(SalvageRules.Take("Silica", 60, 100));
        Assert.True(SalvageRules.Take("Feral Data", 0.0001, 1));          // at any amount (user, 2026-12-20)
        Assert.False(SalvageRules.Take("Nickel-iron", 0.0001, 100));     // 24 s for a crumb
    }

    [Fact]
    public async Task Feral_data_first_and_the_ship_stays_until_each_stack_is_aboard()
    {
        using var f = new FreeRig();
        Rich(f);
        static HBRAK.Frontier.Ghost.GhostReply Reply(string json) => new(HBRAK.Frontier.Ghost.GhostOutcome.Ok, global::System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        f.Ghost.Override("list_nearby", q => q.Arguments.ToJsonString().Contains("skip_category_ids") && q.Arguments["distance"] is not null && (double)q.Arguments["distance"]! == 60_000
            ? Reply("""{"objects":[{"ball_id":71,"group_id":306,"category_id":11,"owner_id":1000442,"type_name":"Frigate Wreck","distance":900},{"ball_id":72,"group_id":5128,"category_id":6,"owner_id":1,"type_name":"Assembly Wreck","distance":500}]}""") : null);
        f.Ghost.Override("list_container", _ => Reply("""{"items":[{"item_id":6,"type_id":98376,"type_name":"Control Frame","quantity":7,"volume":0.1},{"item_id":7,"type_id":72244,"type_name":"Feral Data","quantity":3,"volume":0.1}]}"""));
        var order = new List<string>(); DateTimeOffset asked = default; bool early = false;
        f.Ghost.Override("take_from_container", q =>
        {
            early |= order.Count > 0 && f.Rig.Time.GetUtcNow() - asked < TimeSpan.FromSeconds(24);      // the first one is still under way
            order.Add(q.Arguments!["item_id"]!.ToJsonString().Trim('"')); asked = f.Rig.Time.GetUtcNow();
            return Reply("""{"taken":[],"pending":true}""");
        });
        f.World.VolumePerUnit[72244] = 0.03;
        f.Ghost.Override("get_temperature", _ => { Land(); return null; });      // read all the time: the place where the fake game's clock moves the stack
        f.Ghost.Override("list_cargo", _ => { Land(); return null; });           // 24 s after it was asked for
        void Land() { if (order.Count == 1 && f.World.Total(72244) == 0 && f.Rig.Time.GetUtcNow() - asked >= TimeSpan.FromSeconds(24)) f.World.AddCargo(72244, "Feral Data", 3, HBRAK.Frontier.Domain.MaterialUnit.Units); }
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "lead", 60_000));
        await f.Prime();
        var s = f.Search();
        s.Approve = id => f.Rig.Approved.Add(id);
        await Run(f, s);
        Assert.Equal(["7", "6"], order);
        Assert.False(early);
    }

    [Fact]
    public async Task A_wreck_at_a_safe_place_is_looted_and_a_player_s_wreck_is_not()
    {
        using var f = new FreeRig();
        Rich(f);
        static HBRAK.Frontier.Ghost.GhostReply Reply(string json) => new(HBRAK.Frontier.Ghost.GhostOutcome.Ok, global::System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        f.Ghost.Override("list_nearby", q => q.Arguments.ToJsonString().Contains("skip_category_ids") && q.Arguments["distance"] is not null && (double)q.Arguments["distance"]! == 60_000
            ? Reply("""{"objects":[{"ball_id":71,"group_id":306,"category_id":11,"owner_id":1000442,"type_name":"Frigate Wreck","distance":900},{"ball_id":72,"group_id":5128,"category_id":6,"owner_id":1,"type_name":"Assembly Wreck","distance":500}]}""") : null);
        f.Ghost.Override("list_container", _ => Reply("""{"items":[{"item_id":5,"type_name":"Silica","quantity":6512,"volume":400},{"item_id":6,"type_name":"Control Frame","quantity":7,"volume":0.1}]}"""));
        f.Ghost.Override("take_from_container", _ => Reply("""{"taken":[]}"""));
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "lead", 60_000));
        await f.Prime();
        var s = f.Search();
        s.Approve = id => f.Rig.Approved.Add(id);
        await Run(f, s);
        var took = f.Ghost.Calls.Where(c => c.Command == "take_from_container").ToList();
        Assert.Single(took);
        Assert.Contains("71", took[0].Arguments.ToJsonString());
        Assert.Contains("6", took[0].Arguments["item_id"]!.ToJsonString());
        Assert.DoesNotContain(f.Ghost.Calls, c => c.Command is "list_container" or "loot" && c.Arguments.ToJsonString().Contains("72"));
    }

    [Fact]
    public async Task A_lead_that_cannot_be_reached_is_left_for_the_next_one()
    {
        using var f = new FreeRig();
        Rich(f);
        f.World.CastEnabled = true;
        f.World.CastArrivalChance = 0;                                                  // no cast ever works: the far lead is out of reach, the near one needs only the Leap
        f.Rig.Store.RecordSafeRest(System, f.Start);
        f.Rig.Store.RecordLead(L(f, "far", 190_000, 0, 20));
        f.Rig.Store.RecordLead(L(f, "near", 60_000, -20_000, 2));
        await f.Prime();
        var end = await Run(f, f.Search());
        Assert.Equal("leads_used", end.Code);
        Assert.NotNull(f.Rig.Store.LastVisit("far"));
        Assert.NotNull(f.Rig.Store.LastVisit("near"));
    }

    // ---------------------------------------------------------------- AC10

    [Fact]
    public async Task P23_AC10_a_place_in_mining_avoid_is_never_entered_and_the_route_keeps_clear_of_it()
    {
        var centre = new Vec3(0, 0, 0);
        using var f = new FreeRig(c =>
        {
            var start = new Vec3(1000, 2000, 3000);
            var avoid = new AvoidArea(System, new Vec3(start.X + 60_000, start.Y, start.Z), 15_000, null);
            return c with { Mining = c.Mining with { Avoid = new[] { avoid } } };
        });
        Rich(f);
        f.Rig.Store.RecordSafeRest(System, f.Start);
        var inside = L(f, "inside-avoid", 60_000);
        var beyond = L(f, "beyond-avoid", 130_000);                                     // more than 50 km apart, or the store takes both for one lead; the straight line passes through the avoided circle
        f.Rig.Store.RecordLead(inside);
        f.Rig.Store.RecordLead(beyond);
        var closest = double.MaxValue;
        var circle = f.Ahead(60_000);
        f.Ghost.Override("get_ship_state", _ => { closest = Math.Min(closest, f.World.Distance(f.World.ShipPosition, circle)); return null; });
        await f.Prime();
        await Run(f, f.Search());
        Assert.True(!f.Rig.Store.Visits.Any(v => v.LeadId == "inside-avoid"), "visits: " + string.Join("; ", f.Rig.Store.Visits.Select(v => $"{v.LeadId} safe={v.Safe}")) + " | " + string.Join(" | ", f.Feed.Lines));
        Assert.Contains(f.Rig.Store.Visits, v => v.LeadId == "beyond-avoid");
        Assert.True(closest >= 15_000, $"the ship came {closest:0} m from the centre of the avoided circle");
        _ = centre;
    }
}
