using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class HiddenPlaceTests
{
    [Fact]
    public void The_place_is_cool_in_sunlight_and_far_above_the_plane_of_the_sites()
    {
        var random = new Random(1);
        var all = Enumerable.Range(0, 2000).Select(_ => HiddenPlace.Choose(random)).ToList();
        Assert.All(all, p => Assert.InRange(HiddenPlace.SunlitK(p), 124.9, 140.1));
        Assert.All(all, p => Assert.True(Math.Abs(p.Y) > 500e9));                         // at least 500 million km off every line between sites
        Assert.Contains(all, p => p.Y < 0);
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.InRange(HiddenPlace.SunlitK(new Vec3(69.7e9, 0, 0)), 465, 475);            // measured: 471 K
    }
}
