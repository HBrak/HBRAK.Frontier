using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.GhostTestKit;

namespace HBRAK.Frontier.Tests.Spec06;

/// <summary>M1 change C7: reply shapes taken from the play session (no names or ids copied) and the new behaviour of the fake.</summary>
public class LiveFakeTests
{
    private const int Bitumen = 97938, Floe = 97948;
    private static readonly TimeSpan Sec = TimeSpan.FromSeconds(1);

    private static long LeapId(FakeGhost g) => g.World.Modules.First(m => m.Name == "Leap").ModuleId;

    private static FakeGhost WithLeap(FakeGhost g)
    {
        g.PowerUp();
        g.World.Modules.Add(new FakeModule { ModuleId = 1000000999001, TypeId = 95500, Name = "Leap", Group = "Propulsion", HasPowerSwitch = true, Online = true });
        g.World.MaxSpeed = 78;
        return g;
    }

    // ---------------------------------------------------------------- shapes (C7: remove "shape unverified")

    [Fact]
    public async Task C7_preview_recipe_has_the_live_shape()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        var p = await g.Ok("preview_recipe", ("recipe_id", 13), ("runs", 2));
        Assert.Equal("Bitumen", p.GetProperty("recipe").GetString());
        Assert.Equal(13, p.GetProperty("recipe_id").GetInt32());
        Assert.Equal("refine", p.GetProperty("kind").GetString());
        Assert.Equal(2.0, p.GetProperty("runs").GetDouble());
        Assert.True(p.TryGetProperty("max_runs", out _) && p.TryGetProperty("seconds", out _) && p.TryGetProperty("module_id", out _));
        Assert.Equal(JsonValueKind.Array, p.GetProperty("skipped_outputs").ValueKind);
        var input = p.GetProperty("inputs")[0];
        foreach (var key in new[] { "consumed", "draws", "index", "item_ids", "left_over", "name", "share", "unit" }) Assert.True(input.TryGetProperty(key, out _), "input." + key);
        Assert.Equal(2.0, input.GetProperty("consumed").GetDouble());
        Assert.Equal(2.0, input.GetProperty("draws")[0].GetProperty("takes").GetDouble());
        var output = p.GetProperty("outputs")[0];
        foreach (var key in new[] { "index", "quantity", "type_id", "type_name", "unit", "yield" }) Assert.True(output.TryGetProperty(key, out _), "output." + key);
        Assert.False(p.TryGetProperty("job_id", out _));
        Assert.False(p.TryGetProperty("started", out _));
    }

    [Fact]
    public async Task C7_start_job_adds_job_id_and_started_and_list_industry_shows_the_live_job_shape()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        var s = await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        Assert.True(s.GetProperty("started").GetBoolean());
        Assert.True(s.TryGetProperty("job_id", out _));
        var industry = await g.Ok("list_industry");
        var job = industry.GetProperty("modules").EnumerateArray().First(m => m.GetProperty("module_id").GetInt64() == FakeWorld.ProcessorId).GetProperty("job");
        foreach (var key in new[] { "consumed", "job_id", "makes", "recipe", "recipe_id", "runs", "runs_done", "runs_produced", "seconds_left", "started_by_you", "state" }) Assert.True(job.TryGetProperty(key, out _), key);
        Assert.Equal("Bitumen", job.GetProperty("recipe").GetString());
        Assert.Equal("running", job.GetProperty("state").GetString());
        Assert.True(job.GetProperty("started_by_you").GetBoolean());
        Assert.Equal(2.0, job.GetProperty("consumed")[0].GetProperty("quantity").GetDouble());
        Assert.Equal("Organics", job.GetProperty("makes").EnumerateArray().Select(m => m.GetProperty("type_name").GetString()).First(n => n == "Organics"));
    }

    [Fact]
    public async Task C7_collect_output_has_the_live_shape()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        time.Advance(TimeSpan.FromSeconds(2));
        var c = await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
        Assert.True(c.GetProperty("collected").GetBoolean());
        Assert.Equal("All Cargo", c.GetProperty("destination").GetString());
        Assert.Equal(g.World.MainContainer.ContainerId, c.GetProperty("destination_id").GetInt64());
        Assert.Equal(FakeWorld.ProcessorId, c.GetProperty("module_id").GetInt64());
        var item = c.GetProperty("items")[0];
        foreach (var key in new[] { "item_id", "quantity", "type_id", "type_name" }) Assert.True(item.TryGetProperty(key, out _), key);
        Assert.Contains(c.GetProperty("items").EnumerateArray(), i => i.GetProperty("type_name").GetString() == "Organics" && Math.Abs(i.GetProperty("quantity").GetDouble() - 996) < 1e-6);
    }

    [Fact]
    public async Task C7_refusals_carry_the_live_error_shape_with_the_reason_in_detail()
    {
        var (g, _) = Fake();
        g.PowerUp();
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        var e = await g.Refused("collect_output", ("module_id", FakeWorld.ProcessorId));
        Assert.Equal("not_finished", e.Code);
        var raw = JsonNode.Parse(e.RawJson)!;
        Assert.Equal(-32000, (int)raw["code"]!);
        Assert.Equal("game_error", (string)raw["data"]!["code"]!);
        Assert.Equal("not_finished", (string)raw["data"]!["detail"]!["reason"]!);
        Assert.True((double)raw["data"]!["detail"]!["seconds_left"]! > 0);
    }

    [Fact]
    public async Task C7_missing_input_names_what_is_missing_in_detail()
    {
        var (g, _) = Fake();
        g.PowerUp();
        var e = await g.Refused("preview_recipe", ("recipe_id", 13), ("runs", 1));
        Assert.Equal("missing_input", e.Code);
        var missing = JsonNode.Parse(e.RawJson)!["data"]!["detail"]!["missing"]!.AsArray();
        Assert.NotEmpty(missing);
        Assert.NotNull(missing[0]!["name"]);
    }

    // ---------------------------------------------------------------- chunks, cooldown, lag

    private static FakeRock MineSetup(FakeGhost g, double rate = 2)
    {
        g.PowerUp();
        var rock = g.World.AddRock(Bitumen, "Bitumen", rate);
        g.World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        return rock;
    }

    [Fact]
    public async Task C7_mined_ore_floats_as_chunks_that_need_take()
    {
        var (g, time) = Fake();
        var rock = MineSetup(g);
        g.World.ChunksFloat = true;
        g.World.StoppingDelay = TimeSpan.Zero;
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        time.Advance(TimeSpan.FromSeconds(5));
        await g.Ok("stop_mining", ("module_id", FakeWorld.LaserId));
        Assert.Equal(0, (await g.Ok("list_cargo")).CargoOf(Bitumen));
        var chunk = Assert.Single(g.World.Chunks);
        Assert.Contains((await g.Ok("list_nearby")).GetProperty("objects").EnumerateArray(), o => o.GetProperty("ball_id").ToString() == chunk.BallId.ToString());

        var taken = await g.Ok("take", ("ball_id", chunk.BallId.ToString()));
        Assert.True(taken.GetProperty("issued").GetBoolean());
        Assert.False(taken.GetProperty("pending").GetBoolean());
        Assert.Equal("Bitumen", taken.GetProperty("type_name").GetString());
        Assert.Equal(10, (await g.Ok("list_cargo")).CargoOf(Bitumen), 6);
    }

    [Fact]
    public async Task C7_take_of_a_chunk_that_did_arrive_is_unknown_object_and_a_rock_is_not_takeable()
    {
        var (g, time) = Fake();
        var rock = MineSetup(g);
        g.World.ChunksFloat = true;
        g.World.StoppingDelay = TimeSpan.Zero;
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        time.Advance(TimeSpan.FromSeconds(3));
        await g.Ok("stop_mining", ("module_id", FakeWorld.LaserId));
        var id = g.World.Chunks.Single().BallId.ToString();
        await g.Ok("take", ("ball_id", id));
        Assert.Equal("unknown_object", (await g.Refused("take", ("ball_id", id))).Code);
        Assert.Equal("not_takeable", (await g.Refused("take", ("ball_id", rock.BallId.ToString()))).Code);
        Assert.Equal("unknown_object", (await g.Refused("take", ("ball_id", "9223372036830099999"))).Code);
    }

    [Fact]
    public async Task C7_start_mining_is_refused_with_cooldown_after_stop_mining_until_the_cooldown_ends()
    {
        var (g, time) = Fake();
        var rock = MineSetup(g);
        g.World.StoppingDelay = TimeSpan.Zero;
        g.World.MiningCooldown = TimeSpan.FromSeconds(6);
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("stop_mining", ("module_id", FakeWorld.LaserId));
        Assert.Equal("cooldown", (await g.Refused("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()))).Code);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("cooldown", (await g.Refused("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()))).Code);
        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString()));
    }

    [Fact]
    public async Task C7_list_cargo_lags_by_n_seconds()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.CargoLag = TimeSpan.FromSeconds(3);
        g.World.AddCargo(Bitumen, "Bitumen", 2, MaterialUnit.Units);
        await g.Ok("start_job", ("recipe_id", 13), ("runs", 2));
        time.Advance(TimeSpan.FromSeconds(2));
        await g.Ok("collect_output", ("module_id", FakeWorld.ProcessorId));
        const int Organics = 96697;
        Assert.Equal(0, (await g.Ok("list_cargo")).CargoOf(Organics));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, (await g.Ok("list_cargo")).CargoOf(Organics));
        time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(996, (await g.Ok("list_cargo")).CargoOf(Organics), 6);
    }

    // ---------------------------------------------------------------- heat

    [Fact]
    public async Task C7_the_hull_heats_in_sun_and_cools_in_shade()
    {
        var (g, time) = Fake();
        var cold = await g.Ok("get_temperature");
        Assert.Equal("nominal", cold.GetProperty("state").GetString());
        Assert.Equal(500, cold.GetProperty("overheat_at").GetDouble());
        g.World.InternalK = 300;
        g.World.InSun = true;
        time.Advance(TimeSpan.FromSeconds(10));
        var hot = await g.Ok("get_temperature");
        Assert.Equal(335, hot.GetProperty("internal").GetDouble(), 1);
        Assert.InRange(hot.GetProperty("external").GetDouble(), 462, 471);
        g.World.InSun = false;
        time.Advance(TimeSpan.FromSeconds(10));
        var shade = await g.Ok("get_temperature");
        Assert.Equal(305, shade.GetProperty("internal").GetDouble(), 1);
        Assert.Equal(3, shade.GetProperty("external").GetDouble());
        time.Advance(TimeSpan.FromSeconds(1000));
        Assert.True((await g.Ok("get_temperature")).GetProperty("internal").GetDouble() >= 3);          // never below the outside
    }

    // ---------------------------------------------------------------- flight

    [Fact]
    public async Task C7_fly_to_moves_at_78_m_per_second_and_ends_arrived()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.MaxSpeed = 78;
        var start = g.World.ShipPosition;
        var reply = await g.Ok("fly_to", ("x", start.X + 780), ("y", start.Y), ("z", start.Z), ("distance", 0), ("go_around", true));
        Assert.True(reply.GetProperty("issued").GetBoolean());
        time.Advance(TimeSpan.FromSeconds(5));
        var mid = await g.Ok("get_flight_input");
        Assert.Equal("fly_to", mid.GetProperty("guided").GetProperty("flight").GetString());
        Assert.Equal(390, (await g.Ok("get_ship_state")).GetProperty("position")[0].GetDouble() - start.X, 1);
        Assert.Equal(78, (await g.Ok("get_ship_state")).GetProperty("speed").GetDouble(), 3);
        time.Advance(TimeSpan.FromSeconds(6));
        var end = await g.Ok("get_flight_input");
        Assert.Equal(JsonValueKind.Null, end.GetProperty("guided").GetProperty("flight").ValueKind);
        Assert.StartsWith("arrived", end.GetProperty("guided").GetProperty("last_end").GetString());
        Assert.Equal(0, (await g.Ok("get_ship_state")).GetProperty("speed").GetDouble());
    }

    [Fact]
    public async Task C7_fly_to_stops_at_the_gap_and_without_thrust_is_refused()
    {
        var (g, time) = Fake();
        g.PowerUp();
        var start = g.World.ShipPosition;
        await g.Refused("fly_to", ("x", start.X + 1000), ("y", start.Y), ("z", start.Z), ("distance", 100));        // MaxSpeed is 0 in the samples
        g.World.MaxSpeed = 78;
        await g.Ok("fly_to", ("x", start.X + 1000), ("y", start.Y), ("z", start.Z), ("distance", 100));
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(900, (await g.Ok("get_ship_state")).GetProperty("position")[0].GetDouble() - start.X, 1);
    }

    [Fact]
    public async Task C7_stop_cancels_a_flight()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.MaxSpeed = 78;
        var start = g.World.ShipPosition;
        await g.Ok("fly_to", ("x", start.X + 10000), ("y", start.Y), ("z", start.Z), ("distance", 0));
        time.Advance(TimeSpan.FromSeconds(10));
        await g.Ok("stop");
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(780, (await g.Ok("get_ship_state")).GetProperty("position")[0].GetDouble() - start.X, 1);
    }

    // ---------------------------------------------------------------- the Leap

    [Fact]
    public async Task C7_the_leap_reaches_1500_m_per_s_after_4_seconds_and_2500_after_15()
    {
        var (g, time) = Fake();
        WithLeap(g);
        var leap = await g.Ok("activate_module", ("module_id", LeapId(g)));
        Assert.True(leap.GetProperty("active").GetBoolean());
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.True((await g.Ok("get_ship_state")).GetProperty("speed").GetDouble() > 100);
        time.Advance(Sec);
        Assert.Equal(1500, (await g.Ok("get_ship_state")).GetProperty("speed").GetDouble(), 0);
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2500, (await g.Ok("get_ship_state")).GetProperty("speed").GetDouble(), 0);
        Assert.True(g.World.ShipPosition.X > 10000);
    }

    [Fact]
    public async Task C7_a_blocked_leap_stays_below_100_m_per_s_and_heats_the_hull_in_sun()
    {
        var (g, time) = Fake();
        WithLeap(g);
        g.World.LeapBlocked = true;
        g.World.InSun = true;
        var before = g.World.InternalK;
        await g.Ok("activate_module", ("module_id", LeapId(g)));
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.True((await g.Ok("get_ship_state")).GetProperty("speed").GetDouble() < 100);
        time.Advance(TimeSpan.FromSeconds(10));
        g.Tick();
        Assert.True(g.World.InternalK > before + 40);
    }

    [Fact]
    public async Task C7_the_leap_coasts_after_the_release_and_a_second_release_is_not_active()
    {
        var (g, time) = Fake();
        WithLeap(g);
        await g.Ok("activate_module", ("module_id", LeapId(g)));
        time.Advance(TimeSpan.FromSeconds(10));
        await g.Ok("deactivate_module", ("module_id", LeapId(g)));
        var releasedAt = g.World.ShipPosition.X;
        time.Advance(TimeSpan.FromSeconds(5));
        var coasting = (await g.Ok("get_ship_state")).GetProperty("speed").GetDouble();
        Assert.InRange(coasting, 100, 2400);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.True((await g.Ok("get_ship_state")).GetProperty("speed").GetDouble() < 100);
        var coast = g.World.ShipPosition.X - releasedAt;
        Assert.InRange(coast, 7000, 40000);
        var e = await g.Refused("deactivate_module", ("module_id", LeapId(g)));
        Assert.Equal("not_active", e.Code);
    }

    [Fact]
    public async Task C7_activate_module_refuses_an_offline_module_and_deactivate_of_an_idle_one_is_not_active()
    {
        var (g, _) = Fake();
        WithLeap(g);
        g.World.Modules.First(m => m.Name == "Leap").Online = false;
        Assert.Equal("offline", (await g.Refused("activate_module", ("module_id", LeapId(g)))).Code);
        Assert.Equal("not_active", (await g.Refused("deactivate_module", ("module_id", LeapId(g)))).Code);
    }

    [Fact]
    public async Task C7_the_leap_ends_a_fly_to()
    {
        var (g, time) = Fake();
        WithLeap(g);
        var start = g.World.ShipPosition;
        await g.Ok("fly_to", ("x", start.X + 100000), ("y", start.Y), ("z", start.Z), ("distance", 3000));
        await g.Ok("activate_module", ("module_id", LeapId(g)));
        time.Advance(Sec);
        Assert.Equal(JsonValueKind.Null, (await g.Ok("get_flight_input")).GetProperty("guided").GetProperty("flight").ValueKind);
    }

    // ---------------------------------------------------------------- the hop

    [Fact]
    public async Task C7_a_hop_quote_has_a_null_arrival_and_the_plot_quote_has_one()
    {
        var (g, _) = Fake();
        g.PowerUp();
        var quote = await g.Ok("get_cast_quote", ("target_id", 0), ("distance", 1000000));
        Assert.Equal(JsonValueKind.Null, quote.GetProperty("arrival").ValueKind);
        Assert.True(quote.GetProperty("castable").GetBoolean());
        Assert.True(quote.GetProperty("reaches").GetProperty("fathom").GetDouble() > 3e8);
        var plot = await g.Ok("cast_plot", ("target_id", 0), ("distance", 50000), ("x", 51000), ("y", 2000), ("z", 3000));
        Assert.True(plot.GetProperty("plotted").GetBoolean());
        Assert.Equal(1.0, plot.GetProperty("plot").GetProperty("quote").GetProperty("arrival").GetDouble());
    }

    [Fact]
    public async Task C7_cast_commit_needs_an_aligned_plot_and_the_status_shows_the_previous_cast_at_first()
    {
        var (g, time) = Fake();
        g.PowerUp();
        await g.Ok("cast_plot", ("target_id", 0), ("distance", 50000), ("x", 51000), ("y", 2000), ("z", 3000));
        Assert.Equal("not_aligned", (await g.Refused("cast_commit")).Code);
        Assert.False((await g.Ok("get_cast_status")).GetProperty("plot").GetProperty("aligned").GetBoolean());
        time.Advance(TimeSpan.FromSeconds(2.5));
        Assert.True((await g.Ok("get_cast_status")).GetProperty("plot").GetProperty("aligned").GetBoolean());
        var committed = await g.Ok("cast_commit");
        Assert.True(committed.GetProperty("committed").GetBoolean());

        time.Advance(TimeSpan.FromSeconds(0.5));
        var stale = await g.Ok("get_cast_status");                                              // the trap: still the PREVIOUS cast
        Assert.Equal("landing", stale.GetProperty("phase").GetProperty("name").GetString());
        Assert.Equal(0, stale.GetProperty("phase").GetProperty("left_s").GetDouble());

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("charge", (await g.Ok("get_cast_status")).GetProperty("phase").GetProperty("name").GetString());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("formation", (await g.Ok("get_cast_status")).GetProperty("phase").GetProperty("name").GetString());
        time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal("transit", (await g.Ok("get_cast_status")).GetProperty("phase").GetProperty("name").GetString());
        Assert.DoesNotContain(g.DrainEvents(), e => e.Name == "cast_arrived");
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("landing", (await g.Ok("get_cast_status")).GetProperty("phase").GetProperty("name").GetString());
        Assert.Single(g.DrainEvents(), e => e.Name == "cast_arrived");
        Assert.Equal(51000, g.World.ShipPosition.X);
    }

    [Fact]
    public async Task C7_a_stale_cast_status_never_leaves_landing_so_a_test_can_drive_the_cast_unknown_path()
    {
        var (g, time) = Fake();
        g.PowerUp();
        g.World.CastStatusStale = true;
        await g.Ok("cast_plot", ("target_id", 0), ("distance", 50000), ("x", 51000), ("y", 2000), ("z", 3000));
        time.Advance(TimeSpan.FromSeconds(3));
        await g.Ok("cast_commit");
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal("landing", (await g.Ok("get_cast_status")).GetProperty("phase").GetProperty("name").GetString());
    }

    [Fact]
    public async Task C7_cast_abort_drops_the_plot_and_a_ship_without_a_cast_module_cannot_plot()
    {
        var (g, _) = Fake();
        g.PowerUp();
        await g.Ok("cast_plot", ("target_id", 0), ("distance", 50000), ("x", 51000), ("y", 2000), ("z", 3000));
        await g.Ok("cast_abort");
        Assert.False((await g.Ok("get_cast_status")).GetProperty("plotted").GetBoolean());
        g.World.CastEnabled = false;
        await g.Refused("cast_plot", ("target_id", 0), ("distance", 1000));
        Assert.False((await g.Ok("get_cast_quote", ("target_id", 0), ("distance", 1000))).GetProperty("castable").GetBoolean());
    }

    // ---------------------------------------------------------------- installing

    [Fact]
    public async Task C7_install_module_is_immediate_or_pending_and_an_anchor_comes_online_by_itself()
    {
        var (g, time) = Fake();
        g.PowerUp();
        var stack = g.World.AddCargo(99419, "Anchor", 1, MaterialUnit.Units);
        g.World.InstallDelay = TimeSpan.FromSeconds(10);
        var reply = await g.Ok("install_module", ("item_id", stack.ItemId), ("section_id", 1), ("x", 0), ("y", 0), ("level", 1), ("rotation", 0));
        Assert.True(reply.GetProperty("pending").GetBoolean());
        Assert.False(reply.GetProperty("fitted").GetBoolean());
        Assert.DoesNotContain(g.World.Modules, m => m.Name == "Anchor");
        Assert.Equal(0, (await g.Ok("list_cargo")).CargoOf(99419));
        time.Advance(TimeSpan.FromSeconds(11));
        g.Tick();
        var anchor = Assert.Single(g.World.Modules, m => m.Name == "Anchor");
        Assert.True(anchor.Online);
        Assert.Contains((await g.Ok("list_modules")).GetProperty("modules").EnumerateArray(), m => m.GetProperty("type_name").GetString() == "Anchor" && m.GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task C7_install_module_without_a_delay_says_fitted()
    {
        var (g, _) = Fake();
        g.PowerUp();
        var stack = g.World.AddCargo(99419, "Anchor", 1, MaterialUnit.Units);
        var reply = await g.Ok("install_module", ("item_id", stack.ItemId));
        Assert.True(reply.GetProperty("fitted").GetBoolean());
        Assert.True(reply.GetProperty("issued").GetBoolean());
        Assert.Contains(g.World.Modules, m => m.Name == "Anchor");
    }

    // ---------------------------------------------------------------- NPC ships and death

    [Fact]
    public async Task C7_npc_ships_are_listed_from_far_away_and_an_attack_raises_events_and_costs_hull_and_heat()
    {
        var (g, time) = Fake();
        var npc = g.World.AddNpc(new Vec3(g.World.ShipPosition.X + 65000, g.World.ShipPosition.Y, g.World.ShipPosition.Z));
        var ships = await g.Ok("list_ships");
        var first = ships.GetProperty("ships")[0];
        Assert.True(first.GetProperty("npc").GetBoolean());
        Assert.False(first.GetProperty("attacking_me").GetBoolean());
        Assert.Equal(65000, first.GetProperty("distance").GetDouble(), 1);

        npc.Position = new Vec3(g.World.ShipPosition.X + 5000, g.World.ShipPosition.Y, g.World.ShipPosition.Z);
        g.StartAttack(npc);
        var events = g.DrainEvents();
        Assert.Contains(events, e => e.Name == "attacked_by");
        Assert.Contains(events, e => e.Name == "locked_by");
        var temp0 = g.World.InternalK;
        time.Advance(TimeSpan.FromSeconds(10));
        g.Tick();
        Assert.Equal(g.World.HullHp * 0.10, g.World.HullDamage, 0);
        Assert.Equal(temp0 + 250 - 30, g.World.InternalK, 0);           // 25 K per second under fire; the hull also cools 3 K/s in shade
        Assert.True((await g.Ok("list_ships")).GetProperty("ships")[0].GetProperty("attacking_me").GetBoolean());
    }

    [Fact]
    public async Task C7_an_attack_ends_when_the_ship_is_more_than_20_km_away()
    {
        var (g, time) = Fake();
        var npc = g.World.AddNpc(new Vec3(g.World.ShipPosition.X + 1000, g.World.ShipPosition.Y, g.World.ShipPosition.Z));
        g.StartAttack(npc);
        time.Advance(TimeSpan.FromSeconds(2));
        g.Tick();
        var damage = g.World.HullDamage;
        Assert.True(damage > 0);
        g.World.ShipPosition = new Vec3(g.World.ShipPosition.X - 30000, g.World.ShipPosition.Y, g.World.ShipPosition.Z);
        time.Advance(TimeSpan.FromSeconds(5));
        g.Tick();
        Assert.Equal(damage, g.World.HullDamage, 6);
        Assert.False((await g.Ok("list_ships")).GetProperty("ships")[0].GetProperty("attacking_me").GetBoolean());
    }

    [Fact]
    public async Task C7_death_and_respawn_pass_through_their_phases_shape_unverified()
    {
        var (g, time) = Fake();
        var alive = await g.Ok("get_respawn_state");
        Assert.Equal(JsonValueKind.Null, alive.GetProperty("phase").ValueKind);
        g.World.HullDamage = g.World.HullHp - 10;
        g.StartAttack(g.World.AddNpc(g.World.ShipPosition));
        time.Advance(TimeSpan.FromSeconds(2));
        var events = g.DrainEvents();
        Assert.Contains(events, e => e.Name == "ship_lost");
        Assert.Contains(events, e => e.Name == "death_screen");
        Assert.Equal("death_screen", (await g.Ok("get_respawn_state")).GetProperty("phase").GetString());
        Assert.Equal("not_choosing", (await g.Refused("respawn_at", ("spawn_index", 0), ("method_index", 0))).Code);

        await g.Ok("sever_connection");
        var choosing = await g.Ok("get_respawn_state");
        Assert.Equal("choosing_location", choosing.GetProperty("phase").GetString());
        Assert.NotEqual(JsonValueKind.Null, choosing.GetProperty("locations").ValueKind);
        Assert.Contains(g.DrainEvents(), e => e.Name == "respawn_map");

        await g.Ok("respawn_at", ("spawn_index", 0), ("method_index", 0));
        Assert.Equal("respawning", (await g.Ok("get_respawn_state")).GetProperty("phase").GetString());
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(JsonValueKind.Null, (await g.Ok("get_respawn_state")).GetProperty("phase").ValueKind);
        Assert.Equal(0, g.World.HullDamage);
    }

    // ---------------------------------------------------------------- the same script gives the same result

    [Fact]
    public async Task C7_the_same_scripted_flight_gives_the_same_positions_twice()
    {
        async Task<string> Script()
        {
            var (g, time) = Fake();
            WithLeap(g);
            await g.Ok("activate_module", ("module_id", LeapId(g)));
            time.Advance(TimeSpan.FromSeconds(7.3));
            await g.Ok("deactivate_module", ("module_id", LeapId(g)));
            time.Advance(TimeSpan.FromSeconds(30));
            return g.World.ShipPosition.ToString() + g.World.InternalK;
        }
        Assert.Equal(await Script(), await Script());
    }
}
