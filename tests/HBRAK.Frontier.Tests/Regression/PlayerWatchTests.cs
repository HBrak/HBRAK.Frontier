using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Asked for on 2026-12-19: a player within range is checked every second and the idle ship lines up to leave.</summary>
public class PlayerWatchTests
{
    private static int Count(SafetyRig r, string c) => r.Ghost.Calls.Count(x => x.Command == c);
    private static Vec3 Off(SafetyRig r, double x) => new(r.Ghost.World.ShipPosition.X + x, r.Ghost.World.ShipPosition.Y, r.Ghost.World.ShipPosition.Z);

    private static async Task<(SafetyRig, List<PlayerNear>)> Near(double metres, double seconds)
    {
        var r = new SafetyRig();
        var seen = new List<PlayerNear>();
        var bus = new UserEventBus();
        bus.Subscribe(e => { if (e is PlayerNear p) lock (seen) seen.Add(p); });
        r.Sup.Events = bus;
        r.Start();
        await r.Advance(8);
        r.Ghost.World.AddShip(Off(r, metres), npc: false, pilot: 777, type: "Assembly");
        await r.Advance(seconds);
        return (r, seen);
    }

    [Fact]
    public async Task A_player_at_39_km_is_told_once_and_the_idle_ship_turns_away_without_leaping()
    {
        var (r, seen) = await Near(39_000, 40);
        using var _ = r;
        Assert.True(r.Sup.PlayerNear);
        Assert.Single(seen);
        Assert.True(Count(r, "fly_to") >= 1, "the ship lines up");
        Assert.Equal(0, Count(r, "activate_module"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]       // also while the user flies
    public async Task The_panic_button_leaps_at_once_though_nobody_targets_the_ship(bool takenOver)
    {
        var (r, _) = await Near(39_000, 30);
        using var __ = r;
        Assert.False(r.Ghost.World.LeapActive);
        if (takenOver) { r.Sup.TakeOver(); await r.Advance(2); }
        Assert.True(r.Sup.Flee());
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 3, 0.1);
        Assert.True(r.Ghost.World.LeapActive);
        Assert.False(r.Sup.Flee());      // a second press does not start it again
    }

    [Fact]
    public async Task While_a_player_is_near_the_ships_are_read_every_second()
    {
        var (r, _) = await Near(39_000, 10);
        using var __ = r;
        int before = Count(r, "list_ships");
        await r.Advance(10);
        Assert.InRange(Count(r, "list_ships") - before, 7, 40);
    }

    [Fact]
    public async Task A_player_far_away_changes_nothing()
    {
        var (r, seen) = await Near(150_000, 20);
        using var _ = r;
        Assert.False(r.Sup.PlayerNear);
        Assert.Empty(seen);
        Assert.Equal(0, Count(r, "fly_to"));
    }

    [Fact]
    public async Task When_the_player_targets_the_ship_it_leaps_within_two_seconds()
    {
        var (r, _) = await Near(39_000, 30);
        using var __ = r;
        r.Ghost.World.OtherShips[^1].Targeting = true;
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 2.5, 0.1);
        Assert.True(r.Ghost.World.LeapActive);
    }

    private sealed class Remembers(long pilot) : HBRAK.Frontier.Automation.World.ITribeRoster
    {
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public bool IsFriend(long? p) => false;
        public void MarkHostile(long p) { }
        public bool IsAggressor(long? p) => p == pilot;
    }

    [Theory]
    [InlineData(80_000, true)]
    [InlineData(150_000, false)]
    public async Task A_player_who_was_aggressive_before_makes_the_ship_leave_at_once_without_any_lock(double metres, bool leaves)
    {
        using var r = new SafetyRig(tribe: new Remembers(777));
        r.Start();
        await r.Advance(8);
        r.Ghost.World.AddShip(Off(r, metres), npc: false, pilot: 777, type: "Assembly");
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 4, 0.1);
        Assert.Equal(leaves, r.Ghost.World.LeapActive);
    }

    [Fact]
    public async Task A_rock_in_the_way_out_makes_the_ship_choose_a_free_direction()
    {
        using var rig = new PilotRig().Ready();
        var me = rig.Ghost.World.ShipPosition;
        static HBRAK.Frontier.Ghost.GhostReply Reply(string json) => new(HBRAK.Frontier.Ghost.GhostOutcome.Ok, System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        rig.Ghost.Override("look_around", _ => Reply("""{"looks":[{"direction":[-1,0,0],"ball_id":5,"distance":300},{"direction":[1,0,0],"ball_id":null,"distance":null},{"direction":[0,1,0],"ball_id":null,"distance":null},{"direction":[0,0,1],"ball_id":6,"distance":900}]}"""));
        await rig.Drive(rig.Pilot.LineUpAwayAsync(new Vec3(me.X + 39_000, me.Y - 5_000, me.Z), default), 0.5);      // away is -x, where the rock is
        var fly = rig.Ghost.Calls.First(c => c.Command == "fly_to").Arguments;
        Assert.True((double)fly["y"]! - me.Y > 90_000, fly.ToJsonString());
    }
}
