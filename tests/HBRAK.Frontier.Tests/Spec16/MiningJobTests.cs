using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Spec16.MiningRig;

namespace HBRAK.Frontier.Tests.Spec16;

/// <summary>Spec 16 (mining.mode approved) over FakeGhost: the acceptance criteria, debris cutting, failing beams, a late list_cargo.</summary>
public class MiningJobTests
{
    private static bool IsAct(string c) => !(c.StartsWith("get_") || c.StartsWith("list_") || c is "look_around" or "show_info");

    // ---------------------------------------------------------------- AC1

    [Fact]
    public async Task P16_AC1_30_bloom_wanted_12_per_chunk_8_s_each_gives_three_chunks_two_beams_every_beam_off_before_its_takes_mined_36_done()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        var firingAtTake = new List<bool>();
        m.Ghost.Override("take", _ => { firingAtTake.Add(m.World.BeamFiring); return null; });
        var report = await m.Run(30);
        Assert.True(report.Outcome == JobOutcome.Done, report.Code + ": " + report.Message);
        Assert.Equal(36, report.Mined, 3);
        Assert.Equal(3, report.Chunks);
        Assert.Equal(Bloom, report.OreTypeId);
        Assert.True(m.Count("start_mining") >= 2, "20 s of beam is at most two chunks, so a second beam is needed");
        Assert.True(firingAtTake.Count >= 3);
        Assert.DoesNotContain(true, firingAtTake);                                    // every beam is off before the takes
        Assert.Equal(36, m.Cargo(Bloom), 3);
        Assert.False(m.World.BeamFiring);
    }

    [Fact]
    public async Task P16_a_beam_is_never_longer_than_20_seconds()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        var starts = new List<DateTimeOffset>();
        var report = await m.Run(30);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        foreach (var s in m.Rig.TimesOf("start_mining"))
        {
            var stop = m.Rig.TimesOf("stop_mining").FirstOrDefault(t => t >= s);
            Assert.NotEqual(default, stop);
            Assert.True((stop - s).TotalSeconds <= 21.5, $"a beam ran {(stop - s).TotalSeconds:0.0} s");
        }
        _ = starts;
        Assert.InRange(report.BeamSeconds, 23, 45);
    }

    // ---------------------------------------------------------------- AC2

    [Fact]
    public async Task P16_AC2_a_place_that_is_not_approved_sends_no_start_mining()
    {
        using var m = new MiningRig(approved: false);
        m.AddBloomRock();
        var report = await m.Run(12);
        Assert.NotEqual(JobOutcome.Done, report.Outcome);
        Assert.Equal(JobOutcome.Refused, report.Outcome);
        Assert.Equal("not_at_place", report.Code);
        Assert.Equal(0, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_AC2_a_place_in_another_system_sends_no_start_mining()
    {
        using var m = new MiningRig(system: 30000099);
        m.AddBloomRock();
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Refused, report.Outcome);
        Assert.Equal("not_at_place", report.Code);
        Assert.Equal(0, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_AC2_no_shade_sends_no_start_mining_and_is_blocked_no_shade()
    {
        using var m = new MiningRig(sun: true); m.World.ExternalSunK = 471;           // hotter than the hull can work in, at every star and every rock
        m.World.Stars.Add((40115853, new HBRAK.Frontier.Domain.Vec3(1e10, 0, 0)));
        m.AddBloomRock();
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.True(report.Code == "no_shade", report.Code + ": " + report.Message);
        Assert.Equal(0, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_a_rock_that_is_not_there_is_blocked_no_rock()
    {
        using var m = new MiningRig();
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal("no_rock", report.Code);
        Assert.Equal(0, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_a_rock_of_another_ore_is_not_mined_for_this_order()
    {
        using var m = new MiningRig();
        m.AddBitumenRock();
        var report = await m.Run(12, Bloom);
        Assert.Equal("no_rock", report.Code);
        Assert.Equal(0, m.Count("start_mining"));
    }

    // ---------------------------------------------------------------- AC3

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(21)]
    [InlineData(24)]
    public async Task P16_AC3_cancelling_at_any_step_after_start_mining_leaves_the_beam_off_and_stop_mining_the_last_act(double afterSeconds)
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        using var cts = new CancellationTokenSource();
        var task = m.Job.RunAsync(m.Order(60), cts.Token);
        for (var i = 0; i < 4000 && m.Count("start_mining") == 0 && !task.IsCompleted; i++) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.True(m.Count("start_mining") >= 1);
        for (var t = 0.0; t < afterSeconds; t += 0.25) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        cts.Cancel();
        var ex = await Record.ExceptionAsync(() => m.Rig.Drive(task, 0.25));
        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        m.Ghost.Tick();
        Assert.False(m.World.BeamFiring, "the beam must be off");
        Assert.Equal("stop_mining", m.Acts().Last(IsAct));
    }

    // ---------------------------------------------------------------- AC4

    [Fact]
    public async Task P16_AC4_start_mining_with_an_unknown_outcome_but_a_real_beam_stops_the_beam()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("start_mining", GhostOutcome.Unknown, "transport_lost", effectHappens: true);
        using var cts = new CancellationTokenSource();
        var task = m.Job.RunAsync(m.Order(12), cts.Token);
        for (var i = 0; i < 400 && m.Count("start_mining") == 0; i++) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.True(m.World.BeamFiring, "the beam is really on");
        await Record.ExceptionAsync(() => m.Rig.Drive(task, 0.25));
        m.Ghost.Tick();
        Assert.False(m.World.BeamFiring, "the beam is off at the end");
        Assert.True(m.Count("stop_mining") >= 1);
    }

    [Fact]
    public async Task P16_AC4_start_mining_with_an_unknown_outcome_and_a_cancel_still_stops_the_beam()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("start_mining", GhostOutcome.Unknown, "transport_lost", effectHappens: true);
        using var cts = new CancellationTokenSource();
        var task = m.Job.RunAsync(m.Order(60), cts.Token);
        for (var i = 0; i < 400 && m.Count("start_mining") == 0; i++) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        cts.Cancel();
        await Record.ExceptionAsync(() => m.Rig.Drive(task, 0.25));
        m.Ghost.Tick();
        Assert.False(m.World.BeamFiring);
        Assert.True(m.Count("stop_mining") >= 1);
    }

    [Fact]
    public async Task P16_AC4_a_cooldown_refusal_twice_is_waited_out_and_the_third_try_starts_the_beam()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("start_mining", GhostOutcome.GameRefused, "cooldown");
        m.Ghost.FailNext("start_mining", GhostOutcome.GameRefused, "cooldown");
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(3, m.Count("start_mining"));
        Assert.Equal(12, report.Mined, 3);
        var t = m.Rig.TimesOf("start_mining").ToList();
        Assert.True((t[2] - t[0]).TotalSeconds >= 1.0, "it waited, it did not spin");
    }

    // ---------------------------------------------------------------- AC5, AC6

    [Fact]
    public async Task P16_AC5_take_refused_with_unknown_object_while_the_chunk_did_arrive_is_counted_once_and_done()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("take", GhostOutcome.GameRefused, "unknown_object", effectHappens: true);
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(12, report.Mined, 3);
        Assert.Equal(1, report.Chunks);
        Assert.Equal(12, m.Cargo(Bloom), 3);
    }

    [Fact]
    public async Task P16_AC5_a_chunk_that_is_gone_is_skipped_and_the_job_goes_on()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("take", GhostOutcome.GameRefused, "unknown_object", effectHappens: false);   // gone for real: another pilot took it
        var report = await m.Run(12);
        Assert.False(m.World.BeamFiring);
        Assert.NotEqual(JobOutcome.Unknown, report.Outcome);
    }

    [Fact]
    public async Task P16_AC6_a_list_cargo_that_lags_4_seconds_still_reports_the_full_amount()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.World.CargoLag = TimeSpan.FromSeconds(4);
        var report = await m.Run(24);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(24, report.Mined, 3);
        Assert.Equal(2, report.Chunks);
    }

    [Fact]
    public async Task P16_a_late_list_cargo_does_not_make_the_job_mine_the_same_chunk_twice()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.World.CargoLag = TimeSpan.FromSeconds(6);
        var report = await m.Run(12);
        Assert.Equal(12, report.Mined, 3);
        Assert.Equal(1, m.Count("start_mining"));
        Assert.Equal(12, m.Cargo(Bloom) + m.World.PendingCargo.Sum(p => p.Quantity), 3);
    }

    // ---------------------------------------------------------------- AC7

    [Fact]
    public async Task P16_AC7_a_chunk_that_lay_there_before_the_beam_and_a_spawn_container_are_never_taken()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        var old = new FakeChunk { BallId = 9223372036830000001L, TypeId = Bloom, Name = "Bloom", Quantity = 12, GroupName = "Metallic Regoliths", Distance = 450 };
        m.World.Chunks.Add(old);
        var container = new FakeObject { BallId = 9223372036830000002L, CategoryId = 11, CategoryName = "Entity", GroupName = "Spawn Container", Name = "", TypeId = 87373, TypeName = "Freighter Wreck", OwnerId = 1000442, Distance = 600 };
        m.World.Objects.Add(container);
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(12, report.Mined, 3);
        var taken = m.Ghost.Calls.Where(c => c.Command == "take").Select(c => c.Arguments["ball_id"]!.ToString()).ToList();
        Assert.DoesNotContain(old.BallId.ToString(), taken);
        Assert.DoesNotContain(container.BallId.ToString(), taken);
        Assert.Contains(old, m.World.Chunks);                                         // still lying there
    }

    // ---------------------------------------------------------------- AC8

    [Fact]
    public async Task P16_AC8_free_room_10_m3_and_bloom_is_blocked_chunk_too_big_and_nothing_is_started()
    {
        using var m = new MiningRig(hold: 10);
        m.AddBloomRock();
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal("chunk_too_big", report.Code);
        Assert.Equal(0, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_AC8_free_room_10_m3_and_bitumen_7_takes_one_chunk()
    {
        using var m = new MiningRig(hold: 10);
        m.AddBitumenRock();
        var report = await m.Run(7, Bitumen);
        Assert.True(report.Outcome == JobOutcome.Done, report.Code + ": " + report.Message);
        Assert.Equal(1, report.Chunks);
        Assert.Equal(7, report.Mined, 3);
    }

    // ---------------------------------------------------------------- AC9

    [Fact]
    public async Task P16_AC9_7_units_per_chunk_learned_in_the_first_beam_changes_the_number_of_chunks_in_the_next()
    {
        using var m = new MiningRig();
        m.World.ChunkSeconds = 6;
        m.World.ChunkUnitsByOre[Bloom] = 7;                                           // the job first assumes 12
        m.AddBloomRock();
        var report = await m.Run(36);
        // beam 1: ceil(36/12) = 3 chunks = 21 units; beam 2 knows 7 per chunk: ceil(15/7) = 3 chunks. Without the lesson it would take 2 and need a third beam.
        Assert.Equal(2, m.Count("start_mining"));
        Assert.Equal(6, report.Chunks);
        Assert.Equal(42, report.Mined, 3);
        Assert.Equal(JobOutcome.Done, report.Outcome);
    }

    // ---------------------------------------------------------------- AC10

    [Fact]
    public async Task P16_AC10_an_unknown_rock_wedge_giving_noble_is_sampled_with_one_chunk_and_the_map_learns_wedge_to_noble()
    {
        using var m = new MiningRig();
        var rock = m.World.AddRock(Noble, "Noble", 1, rockTypeName: "Wedge");
        rock.Distance = 1000;
        rock.TypeId = 98999;                                                          // a rock type nobody has measured
        Assert.Null(m.Rig.Store.OreOfRock(rock.TypeId));
        var report = await m.Run(0, null, rock: rock.BallId);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(Noble, report.OreTypeId);
        Assert.Equal(1, report.Chunks);
        Assert.Equal(12, report.Mined, 3);
        Assert.Equal(Noble, m.Rig.Store.OreOfRock(rock.TypeId));
        Assert.Equal(1, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_AC10_the_learned_chunk_size_is_kept_in_the_store()
    {
        using var m = new MiningRig();
        m.World.ChunkUnitsByOre[Bloom] = 7;
        var rock = m.AddBloomRock();
        await m.Run(7);
        Assert.Equal(7, m.Rig.Store.ChunkUnits(rock.TypeId) ?? -1, 3);
    }

    // ---------------------------------------------------------------- AC11

    [Fact]
    public async Task P16_AC11_when_safety_interrupts_the_job_sends_stop_mining_and_ends_and_never_flies()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        var task = m.Job.RunAsync(m.Order(60), default);
        for (var i = 0; i < 4000 && m.Count("start_mining") == 0; i++) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        for (var t = 0.0; t < 3; t += 0.25) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        var before = m.Ghost.Calls.Count;
        var interrupt = m.Job.InterruptAsync("attack");
        await m.Rig.Drive(Task.WhenAll(interrupt, task), 0.25);
        var report = await task;
        Assert.Equal(JobOutcome.Interrupted, report.Outcome);
        m.Ghost.Tick();
        Assert.False(m.World.BeamFiring);
        Assert.Contains(m.Ghost.Calls.Skip(before), c => c.Command == "stop_mining");
        Assert.DoesNotContain(m.Ghost.Calls.Skip(before), c => c.Command is "fly_to" or "activate_module" or "cast_commit" or "set_flight_input");
        Assert.All(m.Ghost.Calls.Skip(before).Where(c => c.Command == "stop_mining"), c => Assert.Equal(CallPriority.Safety, c.Priority));
    }

    // ---------------------------------------------------------------- lens

    [Fact]
    public async Task P16_a_lens_in_the_hold_is_loaded_when_the_laser_has_none()
    {
        using var m = new MiningRig(lens: false);
        m.AddBloomRock();
        m.World.AddCargo(FakeWorld.ChippedLensTypeId, "Chipped Lens", 3, HBRAK.Frontier.Domain.MaterialUnit.Units);
        var report = await m.Run(12);
        Assert.True(report.Outcome == JobOutcome.Done, report.Code + ": " + report.Message);
        Assert.True(m.Count("load_charge") >= 1);
    }

    [Fact]
    public async Task P16_no_lens_at_all_is_blocked_no_lens()
    {
        using var m = new MiningRig(lens: false);
        m.AddBloomRock();
        m.World.Cargo.RemoveAll(c => m.World.ChargeTypes.Contains(c.TypeId));          // the sample hold carries lenses
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal("no_lens", report.Code);
        Assert.False(m.World.BeamFiring);
    }

    // ---------------------------------------------------------------- failing beams (step 11)

    [Fact]
    public async Task P16_beam_failed_NoCharges_goes_back_to_the_lens_step_and_goes_on()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.Override("start_mining", _ => { m.World.Modules.First(x => x.ModuleId == FakeWorld.LaserId).ChargeQuantity = 0; m.Ghost.Override("start_mining", __ => null); return null; });   // the lens burns out as the beam starts: the fake then answers NoCharges
        m.World.AddCargo(FakeWorld.ChippedLensTypeId, "Chipped Lens", 3, HBRAK.Frontier.Domain.MaterialUnit.Units);
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(12, report.Mined, 3);
        Assert.Equal(2, m.Count("start_mining"));
        Assert.True(m.Count("load_charge") >= 1);
    }

    [Fact]
    public async Task P16_beam_failed_NotEnoughEnergy_waits_for_the_capacitor_and_tries_again()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.World.BeamFailQueue.Enqueue("NotEnoughEnergy");
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(2, m.Count("start_mining"));
        Assert.False(m.World.BeamFiring);
    }

    [Fact]
    public async Task P16_beam_failed_TooHot_waits_the_release_time_and_after_three_times_is_blocked_overheating()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.World.BeamReleaseInS = 7;
        for (var i = 0; i < 5; i++) m.World.BeamFailQueue.Enqueue("TooHot");
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal("overheating", report.Code);
        Assert.Equal(3, m.Count("start_mining"));
        var t = m.Rig.TimesOf("start_mining").ToList();
        Assert.True((t[1] - t[0]).TotalSeconds >= 6.5, "it waits heat.release_in_s");
        Assert.False(m.World.BeamFiring);
    }

    [Fact]
    public async Task P16_beam_failed_TooHot_once_waits_and_then_mines()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.World.BeamFailQueue.Enqueue("TooHot");
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(2, m.Count("start_mining"));
    }

    [Fact]
    public async Task P16_beam_failed_MiningLaserTooWeak_goes_on_to_the_next_rock()
    {
        using var m = new MiningRig();
        var weak = m.AddBloomRock(1000);
        var good = m.AddBloomRock(1100);
        m.World.BeamFailFor = r => r.BallId == weak.BallId ? "MiningLaserTooWeak" : null;
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(12, report.Mined, 3);
        var targets = m.Ghost.Calls.Where(c => c.Command == "start_mining").Select(c => c.Arguments["ball_id"]!.ToString()).ToList();
        Assert.Equal(weak.BallId.ToString(), targets.First());
        Assert.Equal(good.BallId.ToString(), targets.Last());
        Assert.Equal(1, targets.Count(t => t == weak.BallId.ToString()));             // not tried again
    }

    [Fact]
    public async Task P16_any_other_beam_failure_twice_is_blocked_and_the_beam_is_off()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        for (var i = 0; i < 6; i++) m.World.BeamFailQueue.Enqueue("SomethingNew");
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Blocked, report.Outcome);
        Assert.Equal(2, m.Count("start_mining"));
        Assert.False(m.World.BeamFiring);
    }

    // ---------------------------------------------------------------- beam off, stopping

    [Fact]
    public async Task P16_a_stop_that_is_not_firing_counts_as_success_and_an_unknown_stop_is_retried()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        m.Ghost.FailNext("stop_mining", GhostOutcome.Unknown, "transport_lost", effectHappens: false);
        var report = await m.Run(12);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.False(m.World.BeamFiring);
        Assert.True(m.Count("stop_mining") >= 2, "the unknown outcome of the first stop is tried again");
    }

    [Fact]
    public async Task P16_the_beam_is_never_started_while_it_is_still_stopping()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        var report = await m.Run(30);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.Equal(0, m.Ghost.Calls.Count(c => c.Command == "start_mining") - m.Rig.TimesOf("start_mining").Count());
        var refused = m.Rig.Log.Lines.Count(l => l.Data.ToJsonString().Contains("already_firing"));
        Assert.Equal(0, refused);
    }

    // ---------------------------------------------------------------- intent

    [Fact]
    public async Task P16_beam_and_take_go_out_with_intent_mining_and_the_goal_id()
    {
        using var m = new MiningRig();
        m.AddBloomRock();
        await m.Run(12);
        Assert.Contains(m.Rig.Gate.Seen, i => i.Kind == IntentKind.Mining && i.GoalId == Goal);
        Assert.DoesNotContain(m.Rig.Gate.Seen, i => i.Kind == IntentKind.Safety && i.Priority != CallPriority.Safety);
    }

    // ---------------------------------------------------------------- debris

    [Fact]
    public async Task P16_debris_cut_in_bursts_of_1_5_s_each_burst_off_before_its_takes_until_enough_pieces()
    {
        using var m = new MiningRig();
        m.AddDebris();
        var firingAtTake = new List<bool>();
        m.Ghost.Override("take", _ => { firingAtTake.Add(m.World.BeamFiring); return null; });
        var report = await m.Rig.Drive(m.Job.CutDebrisAsync("errand", 10, default), 0.25);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.True(m.Cargo(DebrisType) >= 10, $"only {m.Cargo(DebrisType)} pieces");
        Assert.True(m.Count("start_mining") >= 2, "1.5 s of beam gives 2 to 5 pieces, so several bursts");
        Assert.DoesNotContain(true, firingAtTake);
        var starts = m.Rig.TimesOf("start_mining").ToList();
        foreach (var s in starts)
        {
            var stop = m.Rig.TimesOf("stop_mining").First(t => t >= s);
            Assert.InRange((stop - s).TotalSeconds, 1.0, 2.6);
        }
        Assert.Contains(m.Rig.Gate.Seen, i => i.Kind == IntentKind.Mining && i.GoalId == "errand");
        Assert.False(m.World.BeamFiring);
    }

    [Fact]
    public async Task P16_debris_three_bursts_without_a_piece_go_on_to_the_next_debris()
    {
        using var m = new MiningRig();
        var barren = m.AddDebris(800, barren: true);
        var rich = m.AddDebris(850);
        var report = await m.Rig.Drive(m.Job.CutDebrisAsync("errand", 6, default), 0.25);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        var targets = m.Ghost.Calls.Where(c => c.Command == "start_mining").Select(c => c.Arguments["ball_id"]!.ToString()).ToList();
        var seq = string.Join(" ", targets.Select(t => t == barren.BallId.ToString() ? "B" : t == rich.BallId.ToString() ? "R" : "?"));
        Assert.True(targets.Count(t => t == barren.BallId.ToString()) == 3, "start_mining targets in order: " + seq);
        Assert.Equal(barren.BallId.ToString(), targets[0]);
        Assert.Contains(rich.BallId.ToString(), targets);
        Assert.True(m.Cargo(DebrisType) >= 6);
    }

    [Fact]
    public async Task P16_debris_pieces_that_lay_there_before_the_burst_are_not_taken()
    {
        using var m = new MiningRig();
        m.AddDebris();
        var old = new FakeChunk { BallId = 9223372036830000009L, TypeId = DebrisType, Name = "Debris", Quantity = 1, GroupName = "Salvage", CategoryId = 17, Distance = 855 };
        m.World.Chunks.Add(old);
        var report = await m.Rig.Drive(m.Job.CutDebrisAsync("errand", 4, default), 0.25);
        Assert.Equal(JobOutcome.Done, report.Outcome);
        Assert.DoesNotContain(m.Ghost.Calls, c => c.Command == "take" && c.Arguments["ball_id"]!.ToString() == old.BallId.ToString());
    }

    [Fact]
    public async Task P16_cancelling_a_debris_run_leaves_the_beam_off()
    {
        using var m = new MiningRig();
        m.AddDebris(800, barren: true);
        using var cts = new CancellationTokenSource();
        var task = m.Job.CutDebrisAsync("errand", 10, cts.Token);
        for (var i = 0; i < 4000 && m.Count("start_mining") == 0; i++) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        for (var t = 0.0; t < 0.75; t += 0.25) { await Task.Delay(1); m.Rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        cts.Cancel();
        var ex = await Record.ExceptionAsync(() => m.Rig.Drive(task, 0.25));
        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        m.Ghost.Tick();
        Assert.False(m.World.BeamFiring);
    }
}
