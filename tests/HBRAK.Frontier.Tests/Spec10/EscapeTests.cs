using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec10;

/// <summary>Spec 10, paragraph "Escape" (<c>IPilot.EscapeAsync</c>) and the Leap release rules. Observable effects only: calls, fake time, world state.</summary>
public class EscapeTests
{
    private static void AssertLeapOff(PilotRig rig) => Assert.False(rig.Ghost.World.LeapActive, "the Leap must be off");

    /// <summary>The supervisor has polled long before an escape: the policy knows the Leap's id from that snapshot. Returns the number of calls so far.</summary>
    private static async Task<int> Prime(PilotRig rig)
    {
        await rig.Drive(rig.Builder.BuildAsync(default), 0.5);
        return rig.Ghost.Calls.Count;
    }

    private static async Task<TravelResult> Escape(PilotRig rig, double step = 0.25)
    {
        await Prime(rig);
        return await rig.Drive(rig.Pilot.EscapeAsync(default), step);
    }

    private static async Task WaitLeap(PilotRig rig, Task task)
    {
        for (var i = 0; i < 4000 && !rig.Ghost.World.LeapActive && !task.IsCompleted; i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.25)); }
        Assert.True(rig.Ghost.World.LeapActive);
    }

    // ---------------------------------------------------------------- the press comes first

    [Fact]
    public async Task P10_escape_presses_the_leap_first_with_at_most_one_list_modules_before_it_and_never_a_snapshot()
    {
        using var rig = new PilotRig().Ready();
        var primed = await Prime(rig);
        var res0 = await rig.Drive(rig.Pilot.EscapeAsync(default), 0.25);
        var calls = rig.Ghost.Calls.Skip(primed).Select(c => c.Command).ToList();
        var press = calls.IndexOf("activate_module");
        Assert.True(press >= 0, "no Leap was pressed: " + res0.Code + " " + res0.Message + " | " + string.Join(",", calls));
        var before = calls.Take(press).ToList();
        Assert.True(before.Count(c => c == "list_modules") <= 1, "at most one list_modules read before the press");
        Assert.True(before.All(c => c == "list_modules"), "nothing but a list_modules read may come before the press: " + string.Join(",", before));
    }

    [Fact]
    public async Task P10_escape_needs_no_aligning_fly_to()
    {
        using var rig = new PilotRig().Ready();
        var start = rig.Ghost.World.ShipPosition;
        await Escape(rig);
        Assert.Equal(0, rig.Count("fly_to"));
        Assert.True(rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, start) > 0);
    }

    // ---------------------------------------------------------------- hot hull

    [Fact]
    public async Task P10_escape_with_the_hull_at_633_K_is_not_ended_by_the_heat_and_holds_20_seconds_at_least()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InternalK = 633;
        rig.Ghost.World.InSun = true;
        var result = await Escape(rig);
        Assert.NotEqual("leap_blocked", result.Code);
        var press = rig.TimesOf("activate_module").First();
        var release = rig.TimesOf("deactivate_module").First(t => t > press);
        Assert.True((release - press).TotalSeconds >= 20, $"held only {(release - press).TotalSeconds:0.0} s despite the heat");
        AssertLeapOff(rig);
    }

    // ---------------------------------------------------------------- hold limits

    [Fact]
    public async Task P10_escape_holds_at_least_20_seconds_and_until_70_km_from_the_start_then_releases()
    {
        using var rig = new PilotRig().Ready();
        var start = rig.Ghost.World.ShipPosition;
        double atRelease = -1;
        rig.Ghost.Override("deactivate_module", _ => { atRelease = rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, start); return null; });
        var result = await Escape(rig);
        Assert.NotEqual("leap_blocked", result.Code);
        var press = rig.TimesOf("activate_module").First();
        var release = rig.TimesOf("deactivate_module").First(t => t > press);
        Assert.InRange((release - press).TotalSeconds, 20, 60);
        Assert.True(atRelease >= 70_000 - 2500, $"released at {atRelease / 1000:0.0} km, the spec wants 70 km (one poll of slack)");
        AssertLeapOff(rig);
    }

    [Fact]
    public async Task P10_escape_releases_after_60_seconds_at_the_latest_even_when_70_km_is_never_reached()
    {
        using var rig = new PilotRig().Ready();
        var start = rig.Ghost.World.ShipPosition;
        // every read shows the ship still at the start, so 70 km is never reached
        rig.Ghost.Override("get_ship_state", _ => { rig.Ghost.World.ShipPosition = start; return null; });
        rig.Ghost.Override("get_direction", _ => { rig.Ghost.World.ShipPosition = start; return null; });
        await Escape(rig);
        var press = rig.TimesOf("activate_module").First();
        var release = rig.TimesOf("deactivate_module").First(t => t > press);
        Assert.InRange((release - press).TotalSeconds, 59, 62);
        AssertLeapOff(rig);
    }

    // ---------------------------------------------------------------- blocked

    [Fact]
    public async Task P10_escape_with_speed_below_100_at_4_seconds_releases_and_returns_leap_blocked_without_trying_again()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.LeapBlocked = true;
        var result = await Escape(rig);
        Assert.False(result.Arrived);
        Assert.Equal("leap_blocked", result.Code);
        var press = rig.TimesOf("activate_module").First();
        var release = rig.TimesOf("deactivate_module").First(t => t > press);
        Assert.InRange((release - press).TotalSeconds, 3.0, 5.0);
        Assert.Equal(1, rig.Count("activate_module"));                                 // the supervisor (13) tries again, not the pilot
        AssertLeapOff(rig);
    }

    // ---------------------------------------------------------------- unknown outcome of the press

    [Fact]
    public async Task P10_escape_whose_press_has_an_unknown_outcome_but_took_effect_is_still_watched_and_released()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.FailNext("activate_module", GhostOutcome.Unknown, "transport_lost", effectHappens: true);
        await Escape(rig);
        Assert.True(rig.Count("get_ship_state") >= 1, "the speed must be watched");
        Assert.True(rig.Count("deactivate_module") >= 1, "the Leap that may be on must be released");
        AssertLeapOff(rig);
    }

    [Fact]
    public async Task P10_escape_whose_press_has_an_unknown_outcome_and_did_nothing_ends_with_the_leap_off()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.FailNext("activate_module", GhostOutcome.Unknown, "transport_lost", effectHappens: false);
        var result = await Escape(rig);
        Assert.NotEqual("arrived", result.Code);                                       // nothing moved: not a finished escape
        AssertLeapOff(rig);
    }

    // ---------------------------------------------------------------- releases that overlap

    [Fact]
    public async Task P10_a_release_still_on_its_way_never_switches_off_a_leap_pressed_after_it()
    {
        using var rig = new PilotRig().Ready();
        await Prime(rig);
        var trip = rig.Pilot.GoAsync(rig.Ahead(100_000 - 1), 100, rig.Travel(), default);
        await WaitLeap(rig, trip);
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Pilot.ReleaseLeap();                                                       // returns at once, the release goes out on its own
        var escape = rig.Pilot.EscapeAsync(default);
        await Record.ExceptionAsync(() => rig.Drive(escape, 0.25));
        await Record.ExceptionAsync(() => rig.Drive(trip, 0.25));
        var presses = rig.TimesOf("activate_module").ToList();
        Assert.True(presses.Count >= 2, "the escape must press its own Leap");
        var second = presses.Last();
        var stray = rig.TimesOf("deactivate_module").Where(t => t > second && (t - second).TotalSeconds < 19).ToList();
        Assert.Empty(stray);                                                           // the escape holds 20 s at least: nothing may switch it off sooner
        AssertLeapOff(rig);
    }

    [Fact]
    public async Task P10_ReleaseLeap_during_a_leap_ends_the_movement_without_pressing_the_leap_again()
    {
        using var rig = new PilotRig().Ready();
        await Prime(rig);
        var trip = rig.Pilot.GoAsync(rig.Ahead(100_000 - 1), 100, rig.Travel(), default);
        await WaitLeap(rig, trip);
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        var presses = rig.Count("activate_module");
        rig.Pilot.ReleaseLeap();
        await Record.ExceptionAsync(() => rig.Drive(trip, 0.5));
        Assert.True(trip.IsCompleted, "the movement must end");
        Assert.True(presses == rig.Count("activate_module"), $"pressed again: {rig.Count("activate_module")} presses, result {(await trip.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result.Code + " " + t.Result.Message : "n/a"))}");
        AssertLeapOff(rig);
    }
}
