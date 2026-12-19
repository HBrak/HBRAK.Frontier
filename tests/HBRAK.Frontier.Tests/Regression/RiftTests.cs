using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Found with the real game on 2026-12-19: a rift is listed as an asteroid; near it "Strain" took 1 point of vitality every 21 s while the app held still.</summary>
public class RiftTests
{
    private static GhostReply Shell(bool on) => new(GhostOutcome.Ok, System.Text.Json.JsonDocument.Parse(
        "{\"vitality\":92,\"effects\":[{\"key\":\"temporal_drift\",\"name\":\"Strain\",\"armed\":" + (on ? "true" : "false") + ",\"triggered\":false}]}").RootElement.Clone(), null, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Strain_makes_the_ship_leave_and_the_hold_ends_when_it_is_gone(bool byEvent)
    {
        using var r = new SafetyRig();
        var start = r.Ghost.World.ShipPosition;
        bool on = false;
        r.Ghost.Override("get_shell_status", _ => Shell(on && r.Ghost.World.Distance(r.Ghost.World.ShipPosition, start) < 60_000));
        r.Start();
        await r.Advance(8);
        on = true;
        if (byEvent) r.Ghost.Raise("status_effect_armed", new { key = "temporal_drift", name = "Strain" });
        await r.AdvanceUntil(() => r.Ghost.World.LeapActive, 25, 0.25);
        Assert.True(r.Ghost.World.LeapActive, "the ship leaves");
        await r.AdvanceUntil(() => r.Sup.SafetyFlight.IsCompleted, 200, 0.5);
        Assert.True(r.Ghost.World.Distance(r.Ghost.World.ShipPosition, start) > 60_000);
        Assert.False(r.Ghost.World.LeapActive);
        Assert.Equal(HBRAK.Frontier.Automation.Safety.SafetyLevel.Clear, r.Sup.Status.Level);
    }
}
