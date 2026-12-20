using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec13;

/// <summary>Spec 13 over FakeGhost with the real pilot, client and gate. Reasons are only checked loosely (their wording is not in the spec).</summary>
public class SupervisorTests
{
    private static CommandIntent Intent(IntentKind k, string? goal = null) => new(k, "test", goal);
    private static bool Allows(SafetyRig r, IntentKind k, string? goal = null) => r.Sup.Allows(Intent(k, goal), out _);
    private static async Task Settle(SafetyRig r) { r.Start(); await r.Advance(8); }
    private static bool HasReason(SafetyRig r, string word) => r.Sup.Status.Reasons.Any(x => x.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static FakeRock StartMining(SafetyRig r)
    {
        var rock = r.Ghost.World.AddRock(97938, "Bitumen", 1, rockTypeName: "Pitch");
        r.Ghost.World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        r.Ghost.World.Modules.First(m => m.ModuleId == FakeWorld.LaserId).Online = true;
        r.Ghost.Call("start_mining", ("module_id", FakeWorld.LaserId), ("ball_id", rock.BallId.ToString())).GetAwaiter().GetResult();
        return rock;
    }

    private static FakeNpc Npc(SafetyRig r, double metres = 5000) => r.Ghost.World.AddNpc(new Vec3(r.Ghost.World.ShipPosition.X + metres, r.Ghost.World.ShipPosition.Y, r.Ghost.World.ShipPosition.Z));

    // ---------------------------------------------------------------- start and gate (behaviour 6, AC2)

    [Fact]
    public void S13_B6_before_the_first_good_poll_the_state_is_hold_with_the_reason_starting()
    {
        using var r = new SafetyRig();
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(HasReason(r, "starting"));
        Assert.False(Allows(r, IntentKind.Mining));
    }

    [Fact]
    public async Task S13_after_a_good_poll_and_an_event_connection_the_state_is_clear_and_everything_is_allowed()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
        foreach (var k in Enum.GetValues<IntentKind>()) Assert.True(Allows(r, k), k.ToString());
    }

    [Fact]
    public async Task S13_AC2_the_gate_is_closed_for_mining_before_any_job_has_been_interrupted()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var job = new FakeJobHandle { Hang = true };
        r.Sup.Register(job);
        var npc = Npc(r);
        r.Ghost.StartAttack(npc);
        await r.AdvanceUntil(() => r.Sup.Status.Level != SafetyLevel.Clear, 3);
        Assert.False(Allows(r, IntentKind.Mining));
        Assert.True(Allows(r, IntentKind.Safety));
        Assert.True(Allows(r, IntentKind.User));
    }

    [Fact]
    public async Task S13_the_gate_table_for_hold_and_stopped()
    {
        using var r = new SafetyRig();
        await Settle(r);
        await r.Sup.StopByUserAsync();
        Assert.Equal(SafetyLevel.Stopped, r.Sup.Status.Level);
        foreach (var k in Enum.GetValues<IntentKind>()) Assert.Equal(k == IntentKind.Safety, Allows(r, k));
        r.Sup.Resume();
        await r.Advance(8);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
    }

    // ---------------------------------------------------------------- AC3: the escape is fast

    [Fact]
    public async Task S13_AC3_an_attack_while_mining_sends_stop_mining_and_the_leap_within_1_5_seconds_before_any_fly_to_even_if_a_job_ignores_the_interrupt()
    {
        using var r = new SafetyRig();
        StartMining(r);
        var stuck = new FakeJobHandle { Name = "stuck", Hang = true };
        r.Sup.Register(stuck);
        await Settle(r);
        var npc = Npc(r);
        var at = r.Rig.Time.GetUtcNow();
        r.Ghost.World.AddNpc(new Vec3(1, 1, 1));   // another ship that does not attack
        npc.Attacking = true; npc.Targeting = true;      // seen by polling (list_ships attacking_me)
        await r.AdvanceUntil(() => r.Rig.Count("activate_module") >= 1, 5, 0.1);
        var calls = r.Ghost.Calls.Zip(r.Ghost.CallTimes).Where(p => p.Second >= at).ToList();
        var stop = calls.FirstOrDefault(p => p.First.Command == "stop_mining");
        var leap = calls.FirstOrDefault(p => p.First.Command == "activate_module");
        Assert.NotNull(stop.First);
        Assert.NotNull(leap.First);
        Assert.InRange((stop.Second - at).TotalSeconds, 0, 1.5 + 2.0);        // polling every 3 s while mining: the first look may come late, the reaction itself within 1.5 s of it
        var firstLook = calls.First(p => p.First.Command == "list_ships" && p.Second >= at).Second;
        Assert.True((leap.Second - firstLook).TotalSeconds <= 1.5, $"the Leap is sent within 1.5 s of the first signal (took {(leap.Second - firstLook).TotalSeconds:0.00} s)");
        Assert.DoesNotContain(calls.TakeWhile(p => p.First.Command != "activate_module"), p => p.First.Command == "fly_to");
    }

    [Fact]
    public async Task S13_AC3_an_attacked_by_event_acts_at_once()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var at = r.Rig.Time.GetUtcNow();
        r.Ghost.StartAttack(Npc(r));
        await r.AdvanceUntil(() => r.Rig.Count("activate_module") >= 1, 3, 0.1);
        var leap = r.Rig.TimesOf("activate_module").First();
        Assert.True((leap - at).TotalSeconds <= 1.5);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(r.Ghost.World.LeapActive);
    }

    [Fact]
    public async Task S13_the_escape_stores_a_threat_spot_and_the_supervisor_sends_nothing_that_fires_or_answers()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.StartAttack(Npc(r));
        await r.Advance(10);
        Assert.Contains(r.Rig.Store.Threats, t => t.Attacked);
        Assert.DoesNotContain(r.Ghost.Calls, c => c.Command is "answer_prompt" or "fire_weapon");
    }

    // ---------------------------------------------------------------- AC4: when to release

    [Fact]
    public async Task S13_AC4_the_leap_is_held_at_least_20_seconds_and_at_most_60_then_released_and_no_fly_to_passes_within_50_km_of_the_attackers()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var npc = Npc(r);
        r.Ghost.StartAttack(npc);
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 3, 0.1);
        var started = r.Rig.Time.GetUtcNow();
        await r.AdvanceUntil(() => !r.Ghost.World.LeapActive, 120, 0.25);
        Assert.False(r.Ghost.World.LeapActive);
        var held = (r.Rig.Time.GetUtcNow() - started).TotalSeconds;
        Assert.InRange(held, 20, 62);
        await r.Advance(20);
        foreach (var c in r.Ghost.Calls.Where(c => c.Command == "fly_to" && c.Arguments["x"] != null))
        {
            var p = new Vec3((double)c.Arguments["x"]!, (double)c.Arguments["y"]!, (double)c.Arguments["z"]!);
            Assert.True(r.Ghost.World.Distance(p, npc.Position) >= 50_000, "a fly_to line ends near the attackers");
        }
    }

    // ---------------------------------------------------------------- AC5: the user takes over

    [Fact]
    public async Task S13_AC5_with_take_over_seconds_10_and_T_at_5_seconds_no_flight_command_is_sent()
    {
        using var r = new SafetyRig(c => c with { Safety = c.Safety with { TakeOverSeconds = 10 } });
        await Settle(r);
        r.Ghost.StartAttack(Npc(r));
        await r.Advance(5);
        r.Sup.TakeOver();
        await r.Advance(30);
        Assert.Equal(0, r.Rig.Count("activate_module"));
        Assert.Equal(0, r.Rig.Count("fly_to"));
    }

    [Fact]
    public async Task S13_AC5_with_0_and_T_during_the_leap_it_is_released_within_1_second_and_nothing_more_is_sent_until_R()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.StartAttack(Npc(r));
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 3, 0.1);
        await r.Advance(6);
        var at = r.Rig.Time.GetUtcNow();
        r.Sup.TakeOver();
        await r.Advance(1);
        Assert.False(r.Ghost.World.LeapActive);
        var release = r.Rig.TimesOf("deactivate_module").First(t => t >= at);
        Assert.True((release - at).TotalSeconds <= 1.0);
        var count = r.Ghost.Calls.Count;
        await r.Advance(30);
        var after = r.Ghost.Calls.Skip(count).Select(c => c.Command).Where(c => c is "fly_to" or "activate_module" or "cast_plot" or "set_flight_input").ToList();
        Assert.Empty(after);
    }

    // ---------------------------------------------------------------- AC6: blocked Leap, retry

    [Fact]
    public async Task S13_AC6_a_leap_stuck_at_5_m_per_s_is_released_and_a_second_leap_is_tried_up_to_three_times()
    {
        using var r = new SafetyRig();
        r.Ghost.World.LeapBlocked = true;
        await Settle(r);
        r.Ghost.StartAttack(Npc(r));
        await r.Advance(40);
        Assert.InRange(r.Rig.Count("activate_module"), 2, 3);
        Assert.True(r.Rig.Count("deactivate_module") >= 2);
        Assert.Contains(r.Ghost.Calls, c => c.Command == "fly_to");                      // the side step between two tries
    }

    // ---------------------------------------------------------------- AC7, AC9: heat

    [Fact]
    public async Task S13_AC7_471_K_in_sunlight_gives_cooling_and_interrupts_mining_and_travel_jobs_but_not_production()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var mining = new FakeJobHandle { Name = "m", Kind = IntentKind.Mining };
        var production = new FakeJobHandle { Name = "p", Kind = IntentKind.Production };
        r.Sup.Register(mining);
        r.Sup.Register(production);
        r.Ghost.World.InSun = true;
        r.Ghost.World.InternalK = 471;
        await r.AdvanceUntil(() => r.Sup.Status.Cooling, 40, 0.5);
        Assert.True(r.Sup.Status.Cooling);
        await r.AdvanceUntil(() => Volatile.Read(ref mining.Interrupts) == 1, 10, 0.25);       // the interrupt runs next to the status change
        Assert.Equal(1, Volatile.Read(ref mining.Interrupts));
        Assert.Equal(0, production.Interrupts);
        Assert.True(Allows(r, IntentKind.Production));
        Assert.False(Allows(r, IntentKind.Mining));
    }

    [Fact]
    public async Task S13_AC7_471_K_while_leaping_or_docked_is_no_reason_to_cool_down()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.World.InSun = true;
        r.Ghost.World.InternalK = 471;
        r.Ghost.World.LeapActive = true;
        r.Ghost.World.LeapStartedAt = r.Rig.Time.GetUtcNow();
        await r.Advance(8);
        Assert.False(r.Sup.Status.Cooling);
    }

    [Fact]
    public async Task S13_AC9_internal_10_K_for_10_minutes_is_no_reaction()
    {
        using var r = new SafetyRig();
        r.Ghost.World.InternalK = 10;
        r.Ghost.World.ShadeKPerSecond = 0;
        await Settle(r);
        var before = r.Ghost.Calls.Count;
        await r.Advance(600, 1);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
        Assert.False(r.Sup.Status.Cooling);
        Assert.DoesNotContain(r.Ghost.Calls.Skip(before), c => c.Command is "fly_to" or "activate_module" or "stop" or "set_module_online");
    }

    // ---------------------------------------------------------------- AC8: salve

    [Fact]
    public async Task S13_AC8_the_heat_effect_armed_with_two_salves_aboard_uses_one_in_the_first_60_seconds()
    {
        using var r = new SafetyRig();
        var salve = r.Ghost.World.AddCargo(98700, "Thermal Salve", 2, MaterialUnit.Units);
        await Settle(r);
        r.Ghost.World.InSun = true;
        r.Ghost.World.InternalK = 471;
        r.Ghost.Raise("status_effect_armed", new { effect = "heat" });                 // payload shape unverified
        await r.Advance(50);
        Assert.Equal(1, r.Rig.Count("use_item"));
    }

    // ---------------------------------------------------------------- AC10: fuel

    [Fact]
    public async Task S13_AC10_a_low_fuel_reading_that_the_re_read_does_not_confirm_changes_nothing()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var reads = 0;
        r.Ghost.Override("get_vitals", _ =>
        {
            if (Interlocked.Increment(ref reads) != 1) return null;
            var o = JsonNode.Parse(Samples.Load("get_vitals").GetRawText())!.AsObject();
            o["fuel"] = 5.0;
            return new GhostReply(GhostOutcome.Ok, JsonSerializer.SerializeToElement(o), null, TimeSpan.Zero);
        });
        await r.Advance(8);
        Assert.False(r.Sup.Status.Conserve);
    }

    [Fact]
    public async Task S13_AC10_a_low_fuel_reading_confirmed_by_the_re_read_sets_conserve_and_production_is_allowed_only_for_the_fuel_goal()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.World.Fuel = 5;
        await r.AdvanceUntil(() => r.Sup.Status.Conserve, 20, 0.5);
        Assert.True(r.Sup.Status.Conserve);
        Assert.True(Allows(r, IntentKind.Production, "fuel"));
        Assert.False(Allows(r, IntentKind.Production, "lenses"));
        Assert.True(Allows(r, IntentKind.Safety));
        r.Ghost.World.Fuel = 499;
        await r.AdvanceUntil(() => !r.Sup.Status.Conserve, 30, 0.5);
        Assert.False(r.Sup.Status.Conserve);
    }

    // ---------------------------------------------------------------- AC11: stop with an unknown outcome

    [Fact]
    public async Task S13_AC11_stop_mining_with_an_unknown_outcome_is_retried_and_five_failures_give_one_alert()
    {
        using var r = new SafetyRig();
        StartMining(r);
        await Settle(r);
        r.Ghost.Override("stop_mining", _ => new GhostReply(GhostOutcome.Unknown, null, new GhostError("timeout", "slow", "{}"), TimeSpan.Zero));
        var stop = r.Sup.StopByUserAsync();
        await r.AdvanceUntil(() => stop.IsCompleted, 30, 0.25);
        await r.Advance(20);
        Assert.InRange(r.Rig.Count("stop_mining"), 2, 6);
        Assert.Equal(1, r.Ghost.Calls.Count(c => c.Command == "notify_player"));                        // one alert after five failures
    }

    // ---------------------------------------------------------------- AC12

    [Fact]
    public async Task S13_AC12_two_reasons_and_one_ends_the_state_is_still_hold()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.Raise("prompt_opened", new { text = "hello" });
        r.Ghost.StartAttack(Npc(r));
        await r.Advance(5);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(r.Sup.Status.Reasons.Count >= 2);
        r.Ghost.World.Npcs.ForEach(n => { n.Attacking = false; n.Targeting = false; });
        await r.Advance(130);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);                          // the prompt is still open
    }

    [Fact]
    public async Task S13_AC12_a_user_stop_returns_within_15_seconds_and_the_gate_is_closed_at_once()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var hang = new FakeJobHandle { Hang = true, Kind = IntentKind.Production };
        r.Sup.Register(hang);
        var stop = r.Sup.StopByUserAsync();
        Assert.False(Allows(r, IntentKind.Mining));
        Assert.False(Allows(r, IntentKind.Production));
        await r.AdvanceUntil(() => stop.IsCompleted, 20, 0.25);
        Assert.True(stop.IsCompleted);
        Assert.InRange((r.Rig.Time.GetUtcNow() - r.Rig.Start).TotalSeconds, 0, 8 + 15.5);
    }

    // ---------------------------------------------------------------- the paths the author left untested

    [Fact]
    public async Task S13_a_lost_lease_gives_hold_until_it_is_free_and_then_the_guard_takes_it_back_by_itself()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Rig.Lease.OtherHolds = true;
        r.Rig.Lease.Lose();
        await r.Advance(3);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(HasReason(r, "lease") || HasReason(r, "control"));
        await r.Advance(300);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        r.Rig.Lease.OtherHolds = false;                 // live 2026-12-19: after a hang nobody held it, and the ship could not have fled
        await r.Advance(8);
        Assert.True(r.Rig.Lease.IsHeld);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
    }

    [Fact]
    public async Task S13_max_session_minutes_parks_then_stops()
    {
        using var r = new SafetyRig(c => c with { Safety = c.Safety with { MaxSessionMinutes = 5 } });
        await Settle(r);
        await r.Advance(5 * 60 + 5, 1);
        await r.AdvanceUntil(() => r.Sup.Status.Level == SafetyLevel.Stopped, 300, 1);
        Assert.Equal(SafetyLevel.Stopped, r.Sup.Status.Level);
        Assert.False(Allows(r, IntentKind.Production));
        r.Sup.Resume();
        await r.Advance(8);
        Assert.NotEqual(SafetyLevel.Stopped, r.Sup.Status.Level);
    }

    [Fact]
    public async Task S13_dead_gives_hold_with_the_reason_dead_until_a_new_ship_is_in_space()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.World.RespawnPhase = "death_screen";
        r.Ghost.Raise("death_screen", new { });
        await r.Advance(5);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(HasReason(r, "dead"));
        Assert.True(Allows(r, IntentKind.Recovery));
        Assert.False(Allows(r, IntentKind.Mining));
    }

    [Fact]
    public async Task S13_hull_damage_found_only_by_polling_is_an_attack_when_no_collision_was_seen()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var at = r.Rig.Time.GetUtcNow();
        r.Ghost.World.HullDamage += 40;                                              // no event, no list_ships entry
        await r.Advance(8);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.True(r.Rig.Count("activate_module") >= 1, "damage of 10 or more without a collision is an attack: escape");
    }

    [Fact]
    public async Task S13_hull_damage_with_a_collision_event_is_no_attack()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.Raise("collision", new { intensity = 0.2 });
        r.Ghost.World.HullDamage += 40;
        await r.Advance(8);
        Assert.Equal(0, r.Rig.Count("activate_module"));
    }

    [Fact]
    public async Task S13_an_attack_while_main_power_is_off_switches_power_on_before_the_first_flight_command()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.World.Power = false;
        foreach (var m in r.Ghost.World.Modules.Where(m => m.HasPowerSwitch)) m.Online = false;
        r.Ghost.StartAttack(Npc(r));
        await r.AdvanceUntil(() => r.Rig.Count("activate_module") >= 1, 30, 0.25);
        var calls = r.Ghost.Calls.Select(c => c.Command).ToList();
        var power = calls.IndexOf("set_ship_power");
        var firstFlight = calls.FindIndex(c => c is "activate_module" or "fly_to");
        Assert.True(power >= 0, "power was never switched on");
        Assert.True(firstFlight < 0 || power < firstFlight, "power on comes before the first flight command");
    }

    [Fact]
    public async Task S13_auto_retreat_false_only_stops_and_alerts()
    {
        using var r = new SafetyRig(c => c with { Safety = c.Safety with { AutoRetreat = false } });
        StartMining(r);
        await Settle(r);
        r.Ghost.StartAttack(Npc(r));
        await r.Advance(10);
        Assert.Equal(0, r.Rig.Count("activate_module"));
        Assert.Equal(0, r.Rig.Count("fly_to"));
        Assert.True(r.Rig.Count("stop_mining") >= 1);
    }

    [Fact]
    public async Task S13_three_failed_polls_in_a_row_give_hold_and_a_good_poll_ends_it()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var fail = true;
        r.Ghost.Override("list_ships", _ => fail ? new GhostReply(GhostOutcome.Unknown, null, new GhostError("timeout", "x", "{}"), TimeSpan.Zero) : null);
        await r.Advance(40);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        fail = false;
        await r.Advance(15);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
    }

    [Fact]
    public async Task S13_every_change_is_logged_as_kind_safety()
    {
        using var r = new SafetyRig();
        await Settle(r);
        await r.Sup.StopByUserAsync();
        Assert.Contains(r.Rig.Log.Lines, l => l.Kind == "safety");
    }

    // ---------------------------------------------------------------- AC13: server_shutdown (at = Unix seconds of the shutdown, 0 = cancelled; seconds_left = until then)

    private static void Shutdown(SafetyRig r, int secondsLeft) =>
        r.Ghost.Raise("server_shutdown", new { at = secondsLeft == 0 ? 0 : r.Rig.Time.GetUtcNow().ToUnixTimeSeconds() + secondsLeft, seconds_left = secondsLeft });

    [Fact]
    public async Task S13_AC13_server_shutdown_holds_only_in_the_last_five_minutes_and_closes_the_gate_for_mining()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Shutdown(r, 900);
        await r.Advance(3);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);                          // the game says it 40 minutes before: work goes on
        Assert.True(Allows(r, IntentKind.Mining));
        await r.Advance(605, 1);                                                       // 292 s left
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Assert.False(Allows(r, IntentKind.Mining));
        Assert.True(Allows(r, IntentKind.Safety));
    }

    [Fact]
    public async Task S13_AC13_server_shutdown_becomes_stopped_when_120_seconds_are_left()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Shutdown(r, 900);
        await r.Advance(3);
        await r.Advance(770, 1);                                                       // 133 s left
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        await r.Advance(20, 1);                                                        // 113 s left
        Assert.Equal(SafetyLevel.Stopped, r.Sup.Status.Level);
    }

    [Fact]
    public async Task S13_AC13_server_shutdown_announced_with_120_seconds_left_is_stopped_at_once()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Shutdown(r, 120);
        await r.Advance(3);
        Assert.Equal(SafetyLevel.Stopped, r.Sup.Status.Level);
    }

    [Fact]
    public async Task S13_AC13_a_cancelled_shutdown_with_at_0_ends_the_hold()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Shutdown(r, 290);
        await r.Advance(3);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        Shutdown(r, 0);
        await r.Advance(8);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
        Assert.True(Allows(r, IntentKind.Mining));
    }
}
