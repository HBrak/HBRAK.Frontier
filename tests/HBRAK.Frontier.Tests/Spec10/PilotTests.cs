using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec10;

/// <summary>Spec 10 part B: the pilot over FakeGhost. Observable effects only (calls, fake time, world state); numbers are those of the spec.</summary>
public class PilotTests
{
    private const long LeapId = 1000000999001;

    private static void AssertLeapOffAndStickZero(PilotRig rig)
    {
        Assert.False(rig.Ghost.World.LeapActive, "the Leap must be off");
        var last = rig.Ghost.World.Sticks.LastOrDefault();
        if (rig.Ghost.World.Sticks.Count > 0)
            Assert.Equal((0.0, 0.0, 0.0, 0.0, 0.0, 0.0), (last.Pitch, last.Yaw, last.Roll, last.Brake, last.Vertical, last.Horizontal));
    }

    // ---------------------------------------------------------------- the Leap: every exit path

    [Fact]
    public async Task P10_AC9_a_leap_that_arrives_ends_with_the_leap_off_and_the_stick_at_zero()
    {
        using var rig = new PilotRig().Ready();
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(50_000), 100, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        AssertLeapOffAndStickZero(rig);
        Assert.True(rig.Count("activate_module") >= 1);
    }

    [Fact]
    public async Task P10_AC9_a_blocked_leap_is_released_within_4_seconds_tried_once_more_and_fails_leap_blocked()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.LeapBlocked = true;
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(50_000), 100, rig.Travel(), default), 0.25);
        Assert.False(result.Arrived);
        Assert.Equal("leap_blocked", result.Code);
        Assert.Equal(2, rig.Count("activate_module"));                              // the first try and one new try
        var activates = rig.TimesOf("activate_module").ToList();
        var firstRelease = rig.TimesOf("deactivate_module").First(t => t > activates[0]);
        Assert.InRange((firstRelease - activates[0]).TotalSeconds, 3.0, 4.5);       // speed < 100 at 3 s and still at 4 s: stop at once (one poll of 0.5 s is allowed)
        AssertLeapOffAndStickZero(rig);
    }

    [Fact]
    public async Task P10_AC9_cancelling_during_a_leap_releases_it_within_one_second()
    {
        using var rig = new PilotRig().Ready();
        using var cts = new CancellationTokenSource();
        var task = rig.Pilot.GoAsync(rig.Ahead(100_000 - 1), 100, rig.Travel(), cts.Token);
        for (var i = 0; i < 4000 && !rig.Ghost.World.LeapActive; i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.5)); }
        Assert.True(rig.Ghost.World.LeapActive);
        rig.Time.Advance(TimeSpan.FromSeconds(8));
        var before = rig.Time.GetUtcNow();
        cts.Cancel();
        var ex = await Record.ExceptionAsync(() => rig.Drive(task, 0.1));
        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        var release = rig.TimesOf("deactivate_module").Where(t => t >= before).ToList();
        Assert.True(release.Count > 0);
        Assert.True((release[0] - before).TotalSeconds <= 1.0);
        AssertLeapOffAndStickZero(rig);
    }

    [Fact]
    public async Task P10_AC9_an_exception_during_a_leap_still_releases_it()
    {
        using var rig = new PilotRig().Ready();
        var boom = false;
        rig.Ghost.Override("get_temperature", _ =>
        {
            if (rig.Ghost.World.LeapActive && rig.Ghost.World.Speed > 500) { boom = true; throw new InvalidOperationException("transport blew up"); }
            return null;
        });
        rig.Ghost.Override("get_ship_state", _ =>
        {
            if (rig.Ghost.World.LeapActive && rig.Ghost.World.Speed > 500) { boom = true; throw new InvalidOperationException("transport blew up"); }
            return null;
        });
        var ex = await Record.ExceptionAsync(() => rig.Drive(rig.Pilot.GoAsync(rig.Ahead(100_000 - 1), 100, rig.Travel(), default), 0.5));
        Assert.True(boom, "the fault was never provoked");
        _ = ex;                                                                     // either an exception or a failed result is fine; the Leap must be off
        AssertLeapOffAndStickZero(rig);
    }

    [Fact]
    public async Task P10_AC9_ReleaseLeap_from_another_thread_ends_the_leap_at_once()
    {
        using var rig = new PilotRig().Ready();
        var task = rig.Pilot.GoAsync(rig.Ahead(100_000 - 1), 100, rig.Travel(), default);
        for (var i = 0; i < 4000 && !rig.Ghost.World.LeapActive; i++) { await Task.Delay(1); rig.Time.Advance(TimeSpan.FromSeconds(0.5)); }
        Assert.True(rig.Ghost.World.LeapActive);
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        var before = rig.Time.GetUtcNow();
        await Task.Run(() => rig.Pilot.ReleaseLeap());
        for (var i = 0; i < 100 && rig.Ghost.World.LeapActive; i++) { await Task.Delay(2); }
        Assert.False(rig.Ghost.World.LeapActive);
        Assert.Contains(rig.TimesOf("deactivate_module"), t => t >= before);
        await rig.Drive(rig.Pilot.InterruptAsync("test"), 0.5);
        await Record.ExceptionAsync(() => rig.Drive(task, 0.5));
        AssertLeapOffAndStickZero(rig);
    }

    // ---------------------------------------------------------------- the hop

    [Fact]
    public async Task P10_AC7_a_hop_goes_quote_plot_status_commit_and_arrives()
    {
        using var rig = new PilotRig().Ready();
        var target = rig.Ahead(150_000);
        var result = await rig.Drive(rig.Pilot.GoAsync(target, 100, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        var order = rig.Ghost.Calls.Select(c => c.Command).Where(c => c is "get_cast_quote" or "cast_plot" or "get_cast_status" or "cast_commit").ToList();
        Assert.True(order.IndexOf("get_cast_quote") < order.IndexOf("cast_plot"));
        Assert.True(order.IndexOf("cast_plot") < order.IndexOf("get_cast_status"));
        Assert.True(order.IndexOf("get_cast_status") < order.IndexOf("cast_commit"));
        Assert.Equal(1, rig.Count("cast_commit"));
        Assert.True(rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, target) < 10_000 + 3000);
    }

    [Fact]
    public async Task A_trip_too_short_for_a_cast_is_leapt_in_legs_and_the_next_one_does_not_plot_again()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.CastArrivalChance = 0.0;                                    // live 2026-12-19: 0 at 177 and at 535 km, again and again
        var target = rig.Ahead(300_000);
        var result = await rig.Drive(rig.Pilot.GoAsync(target, 2_000, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + " " + result.Message);
        Assert.Equal(0, rig.Count("cast_commit"));
        Assert.InRange(rig.Count("cast_plot"), 1, 3);
    }

    [Fact]
    public async Task P10_floor_no_cast_is_committed_below_the_arrival_floor()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.CastArrivalChance = 0.0;                                    // near a rock the quote was 0.0 and a commit broke 99 % short
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(5_000_000), 100, rig.Travel(), default), 0.5);
        Assert.False(result.Arrived);
        Assert.Equal("arrival_low", result.Code);
        Assert.Equal(0, rig.Count("cast_commit"));
        Assert.True(rig.Count("cast_abort") >= 1);
        Assert.InRange(rig.Count("cast_plot"), 1, 3);                               // at most 3 tries
    }

    [Fact]
    public async Task P10_floor_a_quote_just_below_min_arrival_chance_is_not_committed_and_one_at_it_is()
    {
        using var low = new PilotRig().Ready();
        low.Ghost.World.CastArrivalChance = 0.949;
        Assert.False((await low.Drive(low.Pilot.GoAsync(low.Ahead(5_000_000), 100, low.Travel(), default), 0.5)).Arrived);
        Assert.Equal(0, low.Count("cast_commit"));
        using var ok = new PilotRig().Ready();
        ok.Ghost.World.CastArrivalChance = 0.95;
        Assert.True((await ok.Drive(ok.Pilot.GoAsync(ok.Ahead(150_000), 100, ok.Travel(), default), 0.5)).Arrived);
        Assert.Equal(1, ok.Count("cast_commit"));
    }

    [Fact]
    public async Task P10_recharging_waits_the_given_seconds_and_commits_again_without_abort()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.SettleUntil = rig.Time.GetUtcNow() + TimeSpan.FromSeconds(12);        // "Recharging: 12 s"
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        Assert.Equal(1, rig.Ghost.World.CastsCommitted);                                       // the refused commit committed nothing
        var commits = rig.TimesOf("cast_commit").ToList();
        Assert.True(commits.Count >= 1);
        Assert.True((commits.Last() - rig.Start).TotalSeconds >= 12 - 0.01, "the commit must not come before the cast has recharged");
        Assert.Equal(0, rig.Count("cast_abort"));                                              // a refusal is not a failure
    }

    [Fact]
    public async Task P10_a_hop_that_ends_within_100_km_goes_on_by_leap_instead_of_another_cast()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.CastShortFractions.AddRange(new[] { 0.5, 0.0 });
        var target = rig.Ahead(150_000);
        var result = await rig.Drive(rig.Pilot.GoAsync(target, 100, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        Assert.Equal(1, rig.Ghost.World.CastsCommitted);
        Assert.True(rig.Count("activate_module") >= 1);
        Assert.True(rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, target) < 10_000 + 3000);
    }

    [Fact]
    public async Task P10_a_hop_that_stays_short_is_cast_at_most_three_times_in_all()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.CastShortFractions.AddRange(new[] { 0.8, 0.8, 0.8, 0.8, 0.8 });
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(300_000), 100, rig.Travel(), default), 0.5);
        Assert.False(result.Arrived);
        Assert.Equal(3, rig.Ghost.World.CastsCommitted);
        Assert.Equal(3, rig.Count("cast_commit"));
    }

    [Fact]
    public async Task P10_AC8_a_stale_status_is_never_taken_as_success_but_cast_unknown_after_120_seconds_and_no_second_commit()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.CastStatusStale = true;                                    // arrived / landing / 0 left, from the previous cast, throughout
        rig.Ghost.World.CastNeverLands = true;
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.5);
        Assert.False(result.Arrived);
        Assert.Equal("cast_unknown", result.Code);
        Assert.InRange(rig.Elapsed, 115, 200);
        Assert.Equal(1, rig.Count("cast_commit"));                                 // an unknown outcome is never repeated
    }

    [Fact]
    public async Task P10_a_previous_arrival_shown_right_after_the_commit_is_not_success_the_result_comes_after_the_new_phases()
    {
        using var rig = new PilotRig().Ready();
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived);
        var commit = rig.TimesOf("cast_commit").First();
        Assert.True((rig.Time.GetUtcNow() - commit).TotalSeconds >= 5.9, "the cast takes 6 s: nothing before it ended can be the result");
        Assert.True(rig.Ghost.World.CastLanded);
    }

    // ---------------------------------------------------------------- unstick

    [Theory]
    [InlineData(60_000)]        // a Leap
    [InlineData(9_000)]         // a flight
    public async Task A_locked_stick_is_freed_before_a_leap_or_a_flight_too(double metres)
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InputSuppressed = true;
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(metres), 2_000, rig.Travel(), default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        Assert.False(rig.Ghost.World.InputSuppressed);
    }

    [Fact]
    public async Task P10_unstick_runs_when_input_is_suppressed_before_the_cast_and_ends_with_the_zero_stick()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InputSuppressed = true;
        var result = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.5);
        Assert.True(rig.Ghost.World.Sticks.Count >= 2, "strafes and the zero stick");
        Assert.Contains(rig.Ghost.World.Sticks, s => s.Horizontal != 0 || s.Vertical != 0);
        Assert.False(rig.Ghost.World.InputSuppressed);
        Assert.True(rig.Count("cast_abort") >= 1);
        var firstStick = rig.TimesOf("set_flight_input").First();
        var firstCommit = rig.TimesOf("cast_commit").DefaultIfEmpty(DateTimeOffset.MaxValue).First();
        Assert.True(firstStick < firstCommit, "unstick comes before any cast");
        AssertLeapOffAndStickZero(rig);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
    }

    [Fact]
    public async Task P10_unstick_holds_each_strafe_about_2_5_seconds()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InputSuppressed = true;
        rig.Ghost.World.StrafeClearsSuppression = false;                            // it never clears: all four directions are tried
        await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.25);
        var strafes = rig.Ghost.World.Sticks.Where(s => s.Horizontal != 0 || s.Vertical != 0).ToList();
        Assert.True(strafes.Count >= 4, "right, left, up, down");
        Assert.Contains(strafes, s => s.Horizontal > 0);
        Assert.Contains(strafes, s => s.Horizontal < 0);
        Assert.Contains(strafes, s => s.Vertical > 0);
        Assert.Contains(strafes, s => s.Vertical < 0);
        var times = rig.Ghost.World.Sticks.Where(s => s.Horizontal != 0 || s.Vertical != 0).Select(s => s.At).ToList();
        for (var i = 0; i + 1 < times.Count && i < 3; i++) Assert.InRange((times[i + 1] - times[i]).TotalSeconds, 2.2, 3.2);
        Assert.Equal(0, rig.Count("cast_commit"));                                  // still suppressed: no cast
        AssertLeapOffAndStickZero(rig);
    }

    [Fact]
    public async Task P10_a_cast_that_is_not_suppressed_needs_no_unstick()
    {
        using var rig = new PilotRig().Ready();
        await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel(), default), 0.5);
        Assert.DoesNotContain(rig.Ghost.World.Sticks, s => s.Horizontal != 0 || s.Vertical != 0);
    }

    // ---------------------------------------------------------------- the site

    [Fact]
    public async Task P10_site_casts_again_until_within_400_km_and_at_most_three_times()
    {
        using var rig = new PilotRig().Ready();
        const long site = 901266817;
        rig.Ghost.World.Sites[site] = rig.Ahead(473_886_633);
        rig.Ghost.World.CastShortFractions.AddRange(new[] { 0.5, 0.2, 0.0 });
        var result = await rig.Drive(rig.Pilot.CastToSiteAsync(site, default), 0.5);
        Assert.True(result.Arrived, result.Code + ": " + result.Message);
        Assert.Equal(3, rig.Ghost.World.CastsCommitted);
        Assert.True(rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, rig.Ghost.World.Sites[site]) < 400_000);
    }

    [Fact]
    public async Task P10_site_stops_after_three_casts_when_still_out_of_reach()
    {
        using var rig = new PilotRig().Ready();
        const long site = 901266817;
        rig.Ghost.World.Sites[site] = rig.Ahead(473_886_633);
        rig.Ghost.World.CastShortFractions.AddRange(new[] { 0.9, 0.9, 0.9, 0.9 });
        var result = await rig.Drive(rig.Pilot.CastToSiteAsync(site, default), 0.5);
        Assert.False(result.Arrived);
        Assert.Equal(3, rig.Ghost.World.CastsCommitted);
    }

    // ---------------------------------------------------------------- intent

    [Fact]
    public async Task P10_every_movement_command_is_sent_with_travel_intent_and_priority_per_the_policy()
    {
        using var rig = new PilotRig().Ready();
        await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(150_000), 100, rig.Travel("goal-x"), default), 0.5);
        Assert.Contains(rig.Log.Lines, l => l.Kind == "decision" && l.Data.ToJsonString().Contains("cast_commit"));
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "cast_commit" && c.Priority == CallPriority.Safety);
    }
}
