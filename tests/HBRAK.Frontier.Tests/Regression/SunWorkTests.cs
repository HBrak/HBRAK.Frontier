using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Live 2026-12-19 at 465 K: the ship landed 2.5 km from the Bloom, leapt 31 km away for shade and was then too hot to leap back.</summary>
public class SunWorkTests
{
    [Theory]
    [InlineData(435, true)]
    [InlineData(465, false)]     // the lighter ship ran on to 537 K there (live 2026-12-20)
    [InlineData(471, false)]     // hotter: shade as before
    public async Task At_a_place_the_hull_can_stand_the_ship_works_without_shade(double outside, bool stays)
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InSun = true;
        rig.Ghost.World.ExternalSunK = outside;
        var r = await rig.Drive(rig.Pilot.GoToShadeAsync(null, rig.Travel(), default), 0.5);
        Assert.Equal(stays, r.Code == "no_shade_needed");
    }

    [Fact]
    public async Task Too_hot_to_leap_there_it_casts()
    {
        using var rig = new PilotRig().Ready();
        rig.Ghost.World.InSun = true;
        rig.Ghost.World.ExternalSunK = 465;
        rig.Ghost.World.SunKPerSecond = 0;
        rig.Ghost.World.InternalK = 476;
        rig.Ghost.World.CastEnabled = true;
        var r = await rig.Drive(rig.Pilot.GoAsync(rig.Ahead(90_000), 2_000, rig.Travel(), default), 0.5);
        Assert.True(r.Arrived, r.Code + ": " + r.Message);
        Assert.True(rig.Count("cast_commit") >= 1);
    }
}
