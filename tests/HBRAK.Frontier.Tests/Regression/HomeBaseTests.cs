using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Domain;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>User, 2026-12-19: several bases, also in other systems; the first is home until the user chooses another.</summary>
public class HomeBaseTests
{
    private static RememberedAssembly Base(long id, int system) => new("base", id, system, new Vec3(id, 0, 0), [], [], [], DateTimeOffset.UnixEpoch) { Status = AssetStatus.Confirmed };

    [Fact]
    public void The_first_base_is_home_until_the_user_chooses_another_and_that_outlives_a_restart()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("hbrak-home").FullName, "assets.json");
        var book = new FileAssetBook(file);
        book.Record(Base(1, 10)); book.Record(Base(2, 10)); book.Record(Base(3, 20));
        Assert.Equal(1, book.Base(10)!.ShipItemId);
        Assert.Equal([true, false, false], book.Bases.Select(b => b.Home));

        Assert.True(book.SetHome(2));
        Assert.False(book.SetHome(99));
        book.Record(Base(2, 10));                               // seen again: still home, same number
        var again = new FileAssetBook(file);
        Assert.Equal(2, again.Base(10)!.ShipItemId);
        Assert.Equal([1L, 2, 3], again.Bases.Select(b => b.ShipItemId));
        Assert.Equal(3, again.Base(20)!.ShipItemId);            // the only one there
        Assert.Single(again.Bases, b => b.Home);

        again.SetStatus(2, AssetStatus.Missing, DateTimeOffset.UnixEpoch);
        Assert.Equal(1, again.Base(10)!.ShipItemId);            // home is gone: work from the other one here
    }
}
