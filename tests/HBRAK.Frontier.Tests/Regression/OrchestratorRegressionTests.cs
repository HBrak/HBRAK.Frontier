using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Spec25;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Cases of the run end and the escape (specs 13, 15, 25): the shut-down must never cut an escape short, and the lease goes last.</summary>
[Collection("ui")]
public class OrchestratorRegressionTests
{
    private static async Task<UiRig> RunningAsync(bool auto = true)
    {
        var rig = new UiRig();
        rig.PrepareWorld(leap: true);
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        if (auto) Assert.Equal(200, (await rig.Post("/api/auto", """{"on":true}""")).Status);
        await rig.WaitWorldAsync(() => rig.Ghost.ControlHolder is not null, "the run holds the lease", 60);
        return rig;
    }

    private static void StartEscape(UiRig rig)
    {
        var w = rig.Ghost.World;
        var npc = w.AddNpc(new Vec3(w.ShipPosition.X + 5000, w.ShipPosition.Y, w.ShipPosition.Z));
        rig.Ghost.StartAttack(npc);
    }

    [Fact]
    public async Task Before_the_first_job_the_game_is_asked_which_stacks_are_good_enough_for_it()
    {
        var rig = await RunningAsync();
        using var _ = rig;
        await rig.WaitWorldAsync(() => rig.Ghost.Calls.Any(c => c.Command == "start_job"), "a job starts", 120);
        var calls = rig.Ghost.Calls.ToList();
        int at = calls.FindIndex(c => c.Command == "start_job");
        Assert.Contains(calls.Take(at), c => c.Command == "list_recipes" && c.Arguments?["recipe_id"]?.ToString() == calls[at].Arguments!["recipe_id"]!.ToString());
    }

    // ---------------------------------------------------------------- 1

    [Fact]
    public async Task RX1_hull_critical_the_run_end_does_not_cut_the_Leap_off_and_the_lease_goes_only_after_the_escape_ended_repeated_50_times()
    {
        using var rig = await RunningAsync();
        var w = rig.Ghost.World;
        bool leapAtRelease = false, released = false;
        rig.Spy.OnControl = v => { if (v == ControlVerb.Release) { leapAtRelease = w.LeapActive; released = true; } };
        for (int i = 0; i < 50; i++)
        {
            released = false;
            w.HullDamage = 0;
            w.Npcs.Clear();
            var from = w.ShipPosition;
            StartEscape(rig);
            rig.Ghost.Raise("hull_critical", new { });
            await rig.WaitWorldAsync(() => w.LeapActive || released, $"round {i}: the escape starts", 60);
            Assert.False(released, $"round {i}: the lease was released before the escape began");
            var s = await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), $"round {i}: the run ends", 120);
            await rig.WaitWorldAsync(() => rig.Ghost.ControlHolder is null, $"round {i}: the lease is released", 60);
            Assert.True(released);
            Assert.False(leapAtRelease, $"round {i}: the Leap was still on when the lease was released");
            Assert.False(w.LeapActive);
            Assert.True(w.Distance(from, w.ShipPosition) > 10_000, $"round {i}: the escape was cut short at {w.Distance(from, w.ShipPosition):0} m");
            // the page stays open: the next round starts a new run
            Assert.Equal(200, (await rig.Post("/api/auto", """{"on":true}""")).Status);
            await rig.WaitWorldAsync(() => rig.Ghost.ControlHolder is not null, $"round {i}: the next run holds the lease", 60);
        }
    }

    // ---------------------------------------------------------------- 2

    [Fact]
    public async Task RX2_ParkAndStop_during_an_escape_waits_for_the_escape_and_then_rests_with_the_power_off()
    {
        using var rig = await RunningAsync();
        var w = rig.Ghost.World;
        bool? leapWhenPowerOff = null;
        rig.Ghost.Override("set_ship_power", r => { if (r.Arguments["on"]?.GetValue<bool>() == false) leapWhenPowerOff ??= w.LeapActive; return null; });
        StartEscape(rig);
        await rig.WaitWorldAsync(() => w.LeapActive, "the escape", 60);
        Assert.Equal(200, (await rig.Post("/api/park")).Status);
        w.Npcs.Clear();          // the attackers are gone and the hull cools: the rest can switch the power off
        w.InternalK = 291;
        await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run ended", 300);
        Assert.True(leapWhenPowerOff is not null, "no power-off was sent; power=" + w.Power + "; log: " + string.Join(" / ", (await rig.StateAsync())["log"]!.AsArray().Select(l => l!["text"]!.ToString())));
        Assert.False(leapWhenPowerOff, "the power was switched off during the escape");
        Assert.False(w.Power, "it rested: main power off");
        Assert.Null(rig.Ghost.ControlHolder);
    }

    // ---------------------------------------------------------------- 4

    [Fact]
    public async Task RX4_run_command_ctrl_C_sends_the_stop_commands_before_the_lease_is_released()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        bool beamAtRelease = true;
        var w = rig.Ghost.World;
        rig.Spy.OnControl = v => { if (v == ControlVerb.Release) beamAtRelease = w.BeamFiring; };
        using var cts = new CancellationTokenSource();
        var run = rig.StartRun(cts.Token);
        await rig.WaitWorldAsync(() => w.BeamFiring, "the run mines", 120);
        cts.Cancel();
        int code = await rig.Drive(run);
        Assert.Equal(130, code);
        Assert.False(beamAtRelease, "the beam was on at the release of the lease");
        var order = rig.Spy.Log.ToList();
        int stop = order.LastIndexOf("call:stop_mining"), release = order.LastIndexOf("control:Release");
        Assert.True(stop >= 0 && release > stop, $"stop_mining at {stop}, release at {release}");
        Assert.Null(rig.Ghost.ControlHolder);
    }

    // ---------------------------------------------------------------- 3

    [Fact]
    public async Task RX3_the_game_closes_between_the_snapshot_and_the_scan_the_run_goes_on_and_the_job_is_done_when_the_game_is_back()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.Inkstone);
        int hits = 0;
        volatile_bool closed = new();
        rig.Ghost.Override("list_nearby", _ => { if (!closed.Value) return null; Interlocked.Increment(ref hits); return new GhostReply(GhostOutcome.NoClient, null, null, TimeSpan.Zero); });
        closed.Value = true;
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => Volatile.Read(ref hits) >= 1, "a scan lost its reads", 60);
        var seen = new List<JsonObject>();
        for (int i = 0; i < 20; i++) { seen.Add(await rig.StateAsync()); await rig.PassAsync(TimeSpan.FromSeconds(3), 1); }
        Assert.All(seen, s => Assert.True(s["mode"]!["active"]!.GetValue<bool>(), "the run ended: " + string.Join(" / ", s["log"]!.AsArray().Select(l => l!["text"]!.ToString()))));
        closed.Value = false;
        await rig.WaitStateAsync(x => x["queue"]!.AsArray().Count == 0, "the job is done after the game is back", 180);
        Assert.True(w.Total(UiRig.Inkstone) - before >= 7);
    }

    private sealed class volatile_bool { private int _v; public bool Value { get => Volatile.Read(ref _v) == 1; set => Volatile.Write(ref _v, value ? 1 : 0); } }

    [Fact]
    public async Task RX3_any_other_exception_in_the_run_still_runs_the_shut_down_the_beam_is_off_the_lease_released_and_the_page_says_why()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var w = rig.Ghost.World;
        var boom = new volatile_bool();
        bool beamAtRelease = true;
        rig.Spy.OnControl = v => { if (v == ControlVerb.Release) beamAtRelease = w.BeamFiring; };
        rig.Ghost.Override("get_vitals", _ => boom.Value ? throw new InvalidOperationException("a bug in a reader") : null);
        await rig.AddGetAsync(UiRig.Inkstone, 70);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.BeamFiring, "the job mines", 120);
        boom.Value = true;
        var s = await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run ends because of the exception", 120);
        Assert.False(w.BeamFiring, "the beam is off after the run ended");
        Assert.False(beamAtRelease, "the beam was on when the lease was released");
        Assert.Null(rig.Ghost.ControlHolder);
        var logLines = s["log"]!.AsArray().Select(l => l!["text"]!.ToString()).ToList();
        Assert.True(logLines.Any(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("a bug in a reader")), string.Join(" / ", logLines));
        Assert.Contains("call:stop_mining", rig.Spy.Log);
    }
}
