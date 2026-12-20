using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class StepAwayTests
{
    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);

    [Theory]
    [InlineData("blocked: something is in the way", 5.9, 3)]      // live 2026-12-20: the base, touching the ship
    [InlineData("blocked: something is in the way", 5000, 1)]     // a rock far off is the route's business
    [InlineData("stopped", 5.9, 1)]                               // somebody stopped the ship: never fly on
    public async Task Something_the_ship_touches_is_left_straight_away(string end, double distance, int flights)
    {
        using var rig = new PilotRig(null, null, "test").Ready();
        var here = (await rig.Builder.BuildAsync(default)).Snapshot!.Ship.Position!.Value;
        var to = new List<Vec3>(); bool around = true;
        rig.Ghost.Override("fly_to", q => { var a = q.Arguments!; around = a["go_around"]!.GetValue<bool>(); to.Add(new Vec3(a["x"]!.GetValue<double>(), a["y"]!.GetValue<double>(), a["z"]!.GetValue<double>())); return Reply("{\"issued\":true}"); });
        rig.Ghost.Override("get_flight_input", _ => Reply("{\"forward\":[1,0,0],\"up\":[0,1,0],\"guided\":{\"flight\":null,\"last_end\":\"" + (to.Count is 2 or 3 && !around || to.Count == 3 ? "arrived" : end) + "\",\"blocked_by\":{\"cause\":\"no_way_round\",\"distance\":"
            + distance.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"bearing\":{\"ahead\":0.6,\"right\":-0.5,\"up\":0.6}}}}"));
        await rig.Drive(rig.Pilot.GoAsync(new Vec3(here.X, here.Y, here.Z + 3_000), 300, new CommandIntent(IntentKind.Travel, "clear of the base", "test"), default), 0.5);
        Assert.Equal(flights, to.Count);
        if (flights != 3) return;
        Assert.Equal(to[0], to[2]);
        Assert.Equal(here.Y + 800, to[1].Y, 1.0);      // straight up, in the ship's own sense
    }
}
