using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec25;

/// <summary>Spec 25 mode 5 (Stop), the end of the app (the ship first: beam off, engines off), and AC12 (names are text).</summary>
[Collection("ui")]
public class StopTests
{
    private static async Task<UiRig> ReadyAsync()
    {
        var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        return rig;
    }

    [Fact]
    public async Task P25_Modes_5_Stop_pressed_while_the_run_is_still_being_built_the_run_never_starts_and_the_lease_is_given_back()
    {
        using var rig = await ReadyAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool reached = false;
        rig.Spy.HoldControl = v => { if (v != ControlVerb.Claim) return null; reached = true; return gate.Task; };
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        var auto = rig.Post("/api/auto", """{"on":true}""");     // the start press: it waits at the claim of the lease
        await rig.WaitWorldAsync(() => reached, "the claim of the lease is on its way", 30);
        var stop = await rig.Post("/api/stop");
        Assert.Equal(200, stop.Status);
        gate.SetResult();
        var started = await auto;
        Assert.Equal(400, started.Status);     // "Stopped before it started."
        await rig.WaitWorldAsync(() => rig.Ghost.ControlHolder is null, "the lease is released", 30);
        await rig.PassAsync(TimeSpan.FromMinutes(2));
        var s = await rig.StateAsync();
        Assert.False(s["mode"]!["active"]!.GetValue<bool>());
        Assert.False(s["mode"]!["auto"]!.GetValue<bool>());
        Assert.Empty(rig.Acts());
        Assert.Null(s["now"]);
    }

    [Fact]
    public async Task P25_Modes_5_Stop_during_a_run_ends_it_with_the_beam_off_and_the_page_stays_open_and_can_start_again()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        await rig.AddGetAsync(UiRig.Inkstone, 70);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.BeamFiring, "mining", 120);
        Assert.Equal(200, (await rig.Post("/api/stop")).Status);
        Assert.False(w.BeamFiring);
        var s = await rig.WaitStateAsync(x => !x["mode"]!["active"]!.GetValue<bool>(), "the run has ended");
        Assert.Null(rig.Ghost.ControlHolder);
        Assert.Equal("connected", s["connection"]!["state"]!.ToString());
        await rig.RunQueueAsync();
        await rig.WaitStateAsync(x => x["mode"]!["active"]!.GetValue<bool>(), "it starts again");
    }

    [Fact]
    public async Task P25_End_ending_the_app_during_a_beam_stops_the_ship_first_the_beam_is_off_before_the_lease_is_released()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        bool beamAtRelease = true;
        bool released = false;
        rig.Spy.OnControl = v => { if (v == ControlVerb.Release) { beamAtRelease = w.BeamFiring; released = true; } };
        await rig.AddGetAsync(UiRig.Inkstone, 70);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.BeamFiring, "mining", 120);
        int code = await rig.EndAsync();
        Assert.Equal(0, code);
        Assert.True(released, "the lease was released");
        Assert.False(beamAtRelease, "the beam was still on when the lease was released");
        var order = rig.Spy.Log;
        int stopAt = order.ToList().LastIndexOf("call:stop_mining"), releaseAt = order.ToList().LastIndexOf("control:Release");
        Assert.True(stopAt >= 0 && stopAt < releaseAt, $"stop_mining at {stopAt}, release at {releaseAt}");
        Assert.False(w.BeamFiring);
        Assert.Null(rig.Ghost.ControlHolder);
    }

    [Fact]
    public async Task P25_End_ending_the_app_during_a_flight_the_engines_are_off_before_the_lease_is_released()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        double speedAtRelease = -1;
        rig.Spy.OnControl = v => { if (v == ControlVerb.Release) speedAtRelease = w.Speed; };
        await rig.AddGetAsync(UiRig.Inkstone, 70);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.Speed > 5, "flying to the rock", 120);
        Assert.Equal(0, await rig.EndAsync());
        Assert.True(speedAtRelease >= 0, "the lease was released");
        Assert.True(speedAtRelease < 0.5, $"the ship still moved at {speedAtRelease} when the lease was released");
        var order = rig.Spy.Log.ToList();
        Assert.Equal("control:Release", order.Last(o => o.StartsWith("control:")));
    }

    [Fact]
    public async Task P25_AC12_the_page_code_shows_names_with_textContent_only_and_never_builds_html_or_loads_anything_from_outside()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        var s = await rig.StateAsync();
        string js = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "src", "HBRAK.Frontier.App", "Ui", "wwwroot", "app.js"));
        Assert.DoesNotMatch(@"innerHTML|outerHTML|insertAdjacentHTML|document\.write|eval\(|new Function", js);
        Assert.Contains("textContent", js);
        string html = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "src", "HBRAK.Frontier.App", "Ui", "wwwroot", "index.html"));
        Assert.DoesNotMatch(@"<script>|(src|href)=""https?://", html);
    }
}
