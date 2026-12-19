using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Testing;
using Xunit;
using static HBRAK.Frontier.Tests.Spec23.FreeRig;

namespace HBRAK.Frontier.Tests.Spec23;

/// <summary>Spec 23 acceptance criteria 1-4, 7, 13-17 on the real pilot and mining job over the fake (default config: mining.mode rules). The pilot goes to the rock first (as the orchestrator does), then the job mines.</summary>
public class FreeMiningTests
{
    private const int Noble = 97949;
    private static string Why(TravelResult r) => r.Arrived + " " + r.Code + ": " + r.Message;
    private static string Why(MiningReport? r) => r is null ? "no report" : r.Outcome + " " + r.Code + ": " + r.Message;

    // ---------------------------------------------------------------- AC1

    [Fact]
    public async Task P23_AC1_default_config_one_safe_bone_rock_at_60_km_inkstone_wanted_the_ship_goes_there_and_mines_it_without_a_question()
    {
        using var f = new FreeRig();
        Assert.Equal(PlaceMode.Rules, f.Rig.Config.Mining.Mode);
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone", chunkGroup: "Carbonaceous Regoliths");
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(go.Arrived, Why(go));
        Assert.True(report!.Outcome == JobOutcome.Done, Why(report));
        Assert.True(report.Mined >= 6, Why(report));
        Assert.True(f.DistanceToShip(rock.Position!.Value) <= 2_500, "the ship stands at the rock");
        Assert.False(f.World.BeamFiring);
    }

    [Fact]
    public async Task P23_AC1_the_mining_job_alone_brings_the_ship_to_a_rock_that_is_60_km_away()
    {
        using var f = new FreeRig();
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone", chunkGroup: "Carbonaceous Regoliths");
        var report = await f.Mine(Inkstone, 7, rock.BallId);                           // as the orchestrator does: an order, nothing else
        Assert.True(report.Outcome == JobOutcome.Done, Why(report));
        Assert.True(f.Count("start_mining") >= 1);
    }

    // ---------------------------------------------------------------- AC2

    [Fact]
    public async Task P23_AC2_two_npc_ships_at_the_rock_the_ship_stops_30_km_short_never_enters_and_records_the_threat()
    {
        using var f = new FreeRig();
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        f.World.AddShip(f.Ahead(60_000, 800), npc: true, type: "Caird");
        f.World.AddShip(f.Ahead(60_000, -800), npc: true, type: "Caird");
        var closest = double.MaxValue;
        f.Ghost.Override("get_ship_state", _ => { closest = Math.Min(closest, f.DistanceToShip(rock.Position!.Value)); return null; });
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.False(go.Arrived, Why(go));
        Assert.Null(report);
        Assert.Equal(0, f.Count("start_mining"));
        Assert.True(closest >= 25_000, $"the ship came as near as {closest:0} m");
        Assert.NotEmpty(f.Rig.Store.Threats);
    }

    // ---------------------------------------------------------------- AC3

    [Fact]
    public async Task P23_AC3_nothing_seen_at_30_km_a_piloted_ship_seen_from_inside_no_start_mining_the_place_is_busy_and_a_candidate_again_after_an_hour()
    {
        using var f = new FreeRig();
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        var stranger = f.World.AddShip(f.Ahead(60_000, 4_000), pilot: 777);
        f.Tribe.MarkHostile(777);                                                      // was aggressive before (rule of 2026-12-19)
        stranger.VisibleWithinM = 20_000;                                              // not in the list from 30 km
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(go.Arrived, "nothing is seen from 30 km: " + Why(go));
        Assert.NotNull(report);
        Assert.NotEqual(JobOutcome.Done, report!.Outcome);
        Assert.Equal(0, f.Count("start_mining"));
        var now = f.Rig.Time.GetUtcNow();
        var order = f.Order(Inkstone, 7, rock.BallId);
        Assert.True(f.Rig.Store.IsBusy(order.PlaceId, now), "the place is busy: " + Why(report));
        f.Rig.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.False(f.Rig.Store.IsBusy(order.PlaceId, f.Rig.Time.GetUtcNow()));
    }

    // ---------------------------------------------------------------- AC4

    [Fact]
    public async Task P23_AC4_a_piloted_ship_arrives_during_the_beam_beam_off_within_10_seconds_outcome_unsafe()
    {
        using var f = new FreeRig();
        var rock = f.Rock(20_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        var (go, _) = await f.Visit(rock, Inkstone, 60, mine: false);
        Assert.True(go.Arrived, Why(go));
        var task = f.Job.RunAsync(f.Order(Inkstone, 60, rock.BallId), default);
        for (var i = 0; i < 8000 && f.Count("start_mining") == 0 && !task.IsCompleted; i++) { await Task.Delay(1); f.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.True(f.Count("start_mining") >= 1, "the beam never started");
        for (var t = 0.0; t < 3; t += 0.25) { await Task.Delay(1); f.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        var arrived = f.Rig.Time.GetUtcNow();
        f.Tribe.MarkHostile(777);
        f.World.AddShip(new Vec3(f.World.ShipPosition.X + 4_000, f.World.ShipPosition.Y, f.World.ShipPosition.Z), pilot: 777);
        var report = await f.Rig.Drive(task, 0.25);
        Assert.Equal("unsafe", report.Code);
        var stop = f.Rig.TimesOf("stop_mining").First(t => t >= arrived);
        Assert.True((stop - arrived).TotalSeconds <= 10, $"the beam went off after {(stop - arrived).TotalSeconds:0.0} s");
        f.Ghost.Tick();
        Assert.False(f.World.BeamFiring);
    }

    // ---------------------------------------------------------------- AC7

    [Fact]
    public async Task P23_AC7_an_unknown_type_that_gives_the_wanted_ore_is_sampled_then_mined_in_the_same_visit()
    {
        using var f = new FreeRig();
        var rock = f.Rock(5_000, 98999, Noble, "Noble", typeName: "Wedge");
        await f.Prime();
        var go = await f.Rig.Drive(f.Pilot.GoAsync(rock.Position!.Value, 800, f.Rig.Travel("ore"), default), 0.5);
        Assert.True(go.Arrived, Why(go));
        var order = new MiningOrder("ore", "auto-30000001-test", rock.BallId, null, 0) { WantedOreTypeId = Noble, WantedUnits = 24 };
        var report = await f.Rig.Drive(f.Job.RunAsync(order, default), 0.5);
        Assert.True(report.Outcome == JobOutcome.Done, Why(report));
        Assert.Equal(Noble, f.Rig.Store.OreOfRock(98999));
        Assert.True(report.Mined >= 24, Why(report));
    }

    [Fact]
    public async Task P23_AC7_an_unknown_type_that_gives_another_ore_is_remembered_and_nothing_more_is_mined()
    {
        using var f = new FreeRig();
        var rock = f.Rock(5_000, 98999, Noble, "Noble", typeName: "Wedge");
        await f.Prime();
        var go = await f.Rig.Drive(f.Pilot.GoAsync(rock.Position!.Value, 800, f.Rig.Travel("ore"), default), 0.5);
        Assert.True(go.Arrived, Why(go));
        var order = new MiningOrder("ore", "auto-30000001-test", rock.BallId, null, 0) { WantedOreTypeId = Inkstone, WantedUnits = 24 };
        var report = await f.Rig.Drive(f.Job.RunAsync(order, default), 0.5);
        Assert.True(report.Outcome == JobOutcome.Done, Why(report));
        Assert.Equal(Noble, f.Rig.Store.OreOfRock(98999));
        Assert.Equal(1, report.Chunks);
        Assert.Equal(1, f.Count("start_mining"));
    }

    // ---------------------------------------------------------------- AC13

    [Fact]
    public async Task P23_AC13_a_tribe_member_at_5_km_also_one_that_locks_the_ship_mining_goes_on()
    {
        using var f = new FreeRig();
        f.World.TribeMembers = new HashSet<long> { 555 };
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        f.World.AddShip(new Vec3(f.Start.X + 8_000, f.Start.Y, f.Start.Z), pilot: 555, targeting: true);
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(go.Arrived, Why(go));
        Assert.True(report!.Outcome == JobOutcome.Done, Why(report));
    }

    [Fact]
    public async Task P23_AC13_the_same_member_attacks_he_is_a_stranger_from_then_on_also_after_a_restart()
    {
        using var f = new FreeRig();
        f.World.TribeMembers = new HashSet<long> { 555 };
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        var ship = f.World.AddShip(new Vec3(f.Start.X + 8_000, f.Start.Y, f.Start.Z), pilot: 555);
        var (go, _) = await f.Visit(rock, Inkstone, 60, mine: false);
        Assert.True(go.Arrived, Why(go));
        await f.Tribe.RefreshAsync(default);
        Assert.True(f.Tribe.IsFriend(555));
        var task = f.Job.RunAsync(f.Order(Inkstone, 60, rock.BallId), default);
        for (var i = 0; i < 8000 && f.Count("start_mining") == 0 && !task.IsCompleted; i++) { await Task.Delay(1); f.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        ship.Attacking = true;
        var report = await f.Rig.Drive(task, 0.25);
        Assert.NotEqual(JobOutcome.Done, report.Outcome);
        Assert.False(f.Tribe.IsFriend(555), "he attacked");
        f.Wire();                                                                         // a restart: new roster from data/tribe.json
        await f.Tribe.RefreshAsync(default);
        Assert.False(f.Tribe.IsFriend(555));
    }

    // ---------------------------------------------------------------- AC14

    [Fact]
    public async Task P23_AC14_an_npc_tribe_gives_no_list_so_every_pilot_is_a_stranger()
    {
        using var f = new FreeRig();
        f.World.TribeMembers = null;                                                      // refused: npc_tribe
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        f.World.AddShip(new Vec3(f.Start.X + 8_000, f.Start.Y, f.Start.Z), pilot: 555);
        f.Tribe.MarkHostile(555);
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(report is null || report.Outcome != JobOutcome.Done, Why(go) + " / " + Why(report));
        Assert.Equal(0, f.Count("start_mining"));
        Assert.False(f.Tribe.IsFriend(555));
    }

    /// <summary>User, 2026-12-19: a place does not have to be empty, only free of aggressive players and NPC ships.</summary>
    [Fact]
    public async Task A_calm_player_nearby_does_not_stop_the_mining_and_one_who_locks_is_remembered()
    {
        using var f = new FreeRig();
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        f.World.AddShip(new Vec3(f.Start.X + 8_000, f.Start.Y, f.Start.Z), pilot: 555);
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.Equal(JobOutcome.Done, report?.Outcome);
        Assert.False(f.Tribe.IsAggressor(555));
        f.World.OtherShips[^1].Targeting = true;
        HBRAK.Frontier.Automation.World.ShipReader.Read((await f.Rig.Client.ReadAsync("list_ships", null, default)).Result, f.Tribe);
        Assert.True(f.Tribe.IsAggressor(555));
        f.Wire();                                                                         // a restart
        Assert.True(f.Tribe.IsAggressor(555));
    }

    [Fact]
    public async Task P23_AC14_a_failed_first_read_makes_everyone_a_stranger_a_later_failed_read_keeps_the_last_list()
    {
        using var f = new FreeRig();
        f.World.TribeMembers = new HashSet<long> { 555 };
        f.World.TribeReadFails = true;
        await f.Tribe.RefreshAsync(default);
        Assert.False(f.Tribe.IsFriend(555));
        f.World.TribeReadFails = false;
        f.Rig.Time.Advance(TimeSpan.FromMinutes(11));
        await f.Tribe.RefreshAsync(default);
        Assert.True(f.Tribe.IsFriend(555));
        f.World.TribeReadFails = true;
        f.Rig.Time.Advance(TimeSpan.FromMinutes(11));
        await f.Tribe.RefreshAsync(default);
        Assert.True(f.Tribe.IsFriend(555), "the last list is kept");
    }

    // ---------------------------------------------------------------- AC15

    [Fact]
    public async Task P23_AC15_five_wrecks_and_empty_ships_around_the_rock_the_place_is_safe_and_not_busy()
    {
        using var f = new FreeRig();
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        for (var i = 0; i < 5; i++) f.World.AddShip(new Vec3(f.Start.X + 3_000 + 200 * i, f.Start.Y + 300, f.Start.Z), type: i % 2 == 0 ? "Freighter Wreck" : "Reflex");
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(go.Arrived, Why(go));
        Assert.True(report!.Outcome == JobOutcome.Done, Why(report));
        Assert.False(f.Rig.Store.IsBusy(f.Order(Inkstone, 7, rock.BallId).PlaceId, f.Rig.Time.GetUtcNow()));
    }

    // ---------------------------------------------------------------- AC16

    [Fact]
    public async Task P23_AC16_one_caird_at_20_km_is_not_safe()
    {
        using var f = new FreeRig();
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        f.World.AddShip(f.Ahead(3_000, 20_000), npc: true, type: "Caird");
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(!go.Arrived || report!.Outcome != JobOutcome.Done, Why(go) + " / " + Why(report));
        Assert.Equal(0, f.Count("start_mining"));
    }

    [Fact]
    public async Task P23_AC16_two_ships_of_a_peaceful_type_at_3_km_mining_goes_on()
    {
        using var f = new FreeRig();
        var rock = f.Rock(3_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        for (var t = 0; t < 40; t++) { f.Types.Observe("Drifter", true, false, false); f.Rig.Time.Advance(TimeSpan.FromSeconds(5)); }     // 3 minutes of calm within 10 km
        Assert.Equal(NpcStanding.Peaceful, f.Types.StandingOf("Drifter"));
        f.World.AddShip(f.Ahead(3_000, 3_000), npc: true, type: "Drifter");
        f.World.AddShip(f.Ahead(3_000, -3_000), npc: true, type: "Drifter");
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.True(go.Arrived, Why(go));
        Assert.True(report!.Outcome == JobOutcome.Done, Why(report));
    }

    // ---------------------------------------------------------------- AC17

    [Fact]
    public async Task P23_AC17_two_ships_of_an_unknown_type_the_ship_stops_at_30_20_and_12_km_for_60_s_each_then_mines_and_the_type_becomes_peaceful_also_after_a_restart()
    {
        using var f = new FreeRig();
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        var a = f.World.AddShip(f.Ahead(60_000, 800), npc: true, type: "Wanderer");
        f.World.AddShip(f.Ahead(60_000, -800), npc: true, type: "Wanderer");
        var seen = new List<(DateTimeOffset At, double Km)>();
        f.Ghost.Override("list_ships", _ => { seen.Add((f.Rig.Time.GetUtcNow(), f.DistanceToShip(a.Position) / 1000)); return null; });
        var (go, report) = await f.Visit(rock, Inkstone, 70);
        Assert.True(go.Arrived, Why(go));
        foreach (var stage in new[] { 30.0, 20.0, 12.0 })
        {
            var at = seen.Where(s => Math.Abs(s.Km - stage) <= 1.5).Select(s => s.At).ToList();
            Assert.True(at.Count > 0, $"never stopped near {stage} km");
            Assert.True((at.Max() - at.Min()).TotalSeconds >= 55, $"stood at {stage} km for {(at.Max() - at.Min()).TotalSeconds:0} s");
        }
        Assert.True(report!.Outcome == JobOutcome.Done, Why(report));
        for (var i = 0; i < 3 && f.Types.StandingOf("Wanderer") != NpcStanding.Peaceful; i++)   // three calm minutes take more than one job (120 s of beam at most)
        {
            var more = await f.Mine(Inkstone, 70, rock.BallId);
            Assert.True(more.Outcome == JobOutcome.Done, Why(more));
        }
        Assert.Equal(NpcStanding.Peaceful, f.Types.StandingOf("Wanderer"));
        f.Wire();
        Assert.Equal(NpcStanding.Peaceful, f.Types.StandingOf("Wanderer"));
    }

    [Fact]
    public async Task P23_AC17_if_they_attack_at_12_km_the_type_is_dangerous_for_good_and_the_ship_does_not_go_in()
    {
        using var f = new FreeRig();
        var rock = f.Rock(60_000, Bone, Inkstone, "Inkstone", typeName: "Bone");
        var a = f.World.AddShip(f.Ahead(60_000, 800), npc: true, type: "Wanderer");
        var b = f.World.AddShip(f.Ahead(60_000, -800), npc: true, type: "Wanderer");
        f.Ghost.Override("list_ships", _ =>
        {
            if (f.DistanceToShip(a.Position) <= 13_000) { a.Attacking = true; b.Attacking = true; a.Targeting = true; b.Targeting = true; }
            return null;
        });
        var (go, report) = await f.Visit(rock, Inkstone, 7);
        Assert.False(go.Arrived, Why(go));
        Assert.Equal(0, f.Count("start_mining"));
        Assert.Equal(NpcStanding.Dangerous, f.Types.StandingOf("Wanderer"));
        f.Wire();
        Assert.Equal(NpcStanding.Dangerous, f.Types.StandingOf("Wanderer"));
        _ = report;
    }
}
