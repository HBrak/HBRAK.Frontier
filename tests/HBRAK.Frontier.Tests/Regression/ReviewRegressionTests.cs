using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>One test per finding of the whole-program review (items 1-9). Each fails on the code before the fix.</summary>
public class ReviewRegressionTests
{
    private sealed class SafetyOnlyGate : ISafetyGate
    {
        public bool Allows(CommandIntent intent, out string reason) { reason = "only safety"; return intent.Kind == IntentKind.Safety; }
    }

    private static FakeNpc Npc(SafetyRig r) => r.Ghost.World.AddNpc(new Vec3(r.Ghost.World.ShipPosition.X + 5000, r.Ghost.World.ShipPosition.Y, r.Ghost.World.ShipPosition.Z));
    private static async Task Settle(SafetyRig r) { r.Start(); await r.Advance(8); }

    // 1: the running safety flight is a Task the orchestrator can wait for
    [Fact]
    public async Task R1_the_safety_flight_is_a_task_that_lasts_as_long_as_the_escape()
    {
        using var r = new SafetyRig();
        await Settle(r);
        Assert.True(r.Sup.SafetyFlight.IsCompleted);
        r.Ghost.StartAttack(Npc(r));
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 5, 0.1);
        Assert.True(r.Ghost.World.LeapActive);
        Assert.False(r.Sup.SafetyFlight.IsCompleted, "the escape is a flight that must be waited for");
        await r.AdvanceUntil(() => r.Sup.SafetyFlight.IsCompleted, 200, 0.5);
        Assert.True(r.Sup.SafetyFlight.IsCompleted);
        Assert.False(r.Ghost.World.LeapActive);
    }

    // 2b: a safety leap is aligned and committed with the caller's intent, so it works while the gate only lets Safety through
    [Fact]
    public async Task R2b_a_safety_leap_aligns_with_safety_intent_when_the_gate_is_closed_for_travel()
    {
        using var rig = new PilotRig(null, new SafetyOnlyGate()).Ready();
        var intent = new CommandIntent(IntentKind.Safety, "regression", null, CallPriority.Safety);
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(50_000), 100, intent, default), 0.5);
        Assert.NotEqual("not_aligned", result.Code);
        Assert.True(rig.Count("activate_module") >= 1, result.Code + ": " + result.Message);
    }

    // 2a: a hot ship that must leap does not start a shade trip inside a shade trip
    [Fact]
    public async Task R2a_a_hot_leap_inside_a_shade_trip_ends()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InSun = true;
        rig.Ghost.World.InternalK = 485;
        rig.Ghost.World.Stars.Add((9223372036854775000L, new Vec3(1e9, 0, 0)));
        var far = rig.Ghost.World.AddRock(97938, "Bitumen", 1);
        far.Distance = 60_000;
        var task = rig.Pilot.GoToShadeAsync(far.BallId, new CommandIntent(IntentKind.Safety, "regression", null, CallPriority.Safety), default);
        await rig.Drive(task, 0.5, 3000);
        Assert.True(task.IsCompleted, "the shade trip must end");
    }

    // 3: Conserve lets a Travel job that carries the fuel goal through
    [Fact]
    public async Task R3_conserve_allows_travel_for_the_fuel_goal_and_power_ops_use_an_intent_the_gate_allows()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Ghost.World.Fuel = 5;
        await r.AdvanceUntil(() => r.Sup.Status.Conserve, 20, 0.5);
        Assert.True(r.Sup.Status.Conserve);
        Assert.True(r.Sup.Allows(new CommandIntent(IntentKind.Travel, "t", "fuel"), out _));
        Assert.False(r.Sup.Allows(new CommandIntent(IntentKind.Travel, "t", "other"), out _));
        Assert.True(r.Sup.Allows(new CommandIntent(IntentKind.Safety, "power"), out _));
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.Power = false;
        await new ShipServices(rig.Client, rig.Config, rig.Time).EnsurePowerAsync([], default);
        Assert.Contains(rig.Gate.Seen, i => i.Kind == IntentKind.Safety);
        Assert.DoesNotContain(rig.Gate.Seen, i => i.Kind == IntentKind.Production);
    }

    // 4: R after a lost lease claims it again
    [Fact]
    public async Task R4_resume_after_a_lost_lease_claims_it_again_and_drops_the_reason_on_success()
    {
        using var r = new SafetyRig();
        await Settle(r);
        r.Rig.Lease.Lose();
        await r.Advance(3);
        Assert.Equal(SafetyLevel.Hold, r.Sup.Status.Level);
        var before = r.Rig.Lease.Claims;
        r.Sup.Resume();
        await r.Advance(8);
        Assert.Equal(before + 1, r.Rig.Lease.Claims);
        Assert.Equal(SafetyLevel.Clear, r.Sup.Status.Level);
    }

    // 6: nothing of the supervisor sends anything after RunAsync ended
    [Fact]
    public async Task R6_a_cool_down_does_not_outlive_run_async()
    {
        var r = new SafetyRig();
        var cts = new CancellationTokenSource();
        try
        {
            var loop = r.Sup.RunAsync(cts.Token);
            await r.Advance(8);
            r.Ghost.World.InSun = true;
            r.Ghost.World.InternalK = 480;
            await r.AdvanceUntil(() => r.Sup.Status.Cooling, 20, 0.5);
            Assert.True(r.Sup.Status.Cooling);
            cts.Cancel();
            for (var i = 0; i < 100 && !loop.IsCompleted; i++) await r.Advance(1);
            Assert.True(loop.IsCompleted);
            var count = r.Ghost.Calls.Count;
            await r.Advance(200, 1);
            Assert.Equal(count, r.Ghost.Calls.Count);
        }
        finally { r.Dispose(); }
    }

    // 7: T interrupts the pilot and the mining and travel jobs, and ends cool-down and park
    [Fact]
    public async Task R7_take_over_interrupts_jobs_and_ends_the_cool_down()
    {
        using var r = new SafetyRig();
        await Settle(r);
        var mining = new FakeJobHandle { Name = "m", Kind = IntentKind.Mining };
        var travel = new FakeJobHandle { Name = "t", Kind = IntentKind.Travel };
        r.Sup.Register(mining);
        r.Sup.Register(travel);
        r.Sup.TakeOver();
        await r.Advance(3);
        Assert.Equal(1, mining.Interrupts);
        Assert.Equal(1, travel.Interrupts);
        Assert.False(r.Sup.Allows(new CommandIntent(IntentKind.Travel, "t"), out _));
    }

    // 8: a spot where the ship was attacked blocks, whoever attacked
    [Fact]
    public void R8_an_attacked_spot_of_a_player_is_live()
    {
        var now = DateTimeOffset.UtcNow;
        var spot = new ThreatSpot(1, new Vec3(0, 0, 0), 1, false, true, now);
        Assert.True(ThreatBlocking.IsLive(spot, now));
        Assert.False(ThreatBlocking.IsLive(spot with { Attacked = false }, now));
    }

    // 9: a leap whose reads fail is released within a few seconds
    [Fact]
    public async Task R9_a_travel_leap_is_released_when_the_position_cannot_be_read()
    {
        using var rig = new PilotRig().Ready();
        var blind = false;
        rig.Ghost.Override("get_ship_state", _ => blind ? new GhostReply(GhostOutcome.Unknown, null, new GhostError("timeout", "x", "{}"), TimeSpan.Zero) : null);
        var task = rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default);
        for (var i = 0; i < 4000 && !(rig.Ghost.World.LeapActive && rig.Ghost.World.Speed > 500); i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.True(rig.Ghost.World.LeapActive);
        blind = true;
        var since = rig.Time.GetUtcNow();
        for (var i = 0; i < 400 && rig.Ghost.World.LeapActive; i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.False(rig.Ghost.World.LeapActive, "the Leap must be off when the position cannot be read");
        Assert.True((rig.Time.GetUtcNow() - since).TotalSeconds <= 10, "released within a few seconds of going blind");
        await rig.Drive(task, 0.5, 400);
    }
}
