using System.Text.Json;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Planning;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using System.Text.Json.Nodes;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class StoresTests
{
    private static int _id = 100;
    private static CargoStack S(string name, double quantity, double m3, int type = 1, bool units = false) => new(_id++, type, name, quantity, units ? MaterialUnit.Units : MaterialUnit.Kg, m3, false, 9);
    private static readonly Dictionary<int, double> Nothing = [];

    [Fact]
    public void Only_by_products_above_the_limit_are_waste()
    {
        var waste = Stores.Waste([S("Organics", 9000, 9), S("Organics", 9000, 9), S("Organics", 9000, 9), S("Nickel-iron", 900000, 115), S("Bloom", 99, 99, units: true), S("Water", 5000, 5)]);
        Assert.Single(waste);                                   // 27 m3: one stack of 9 leaves 18, a second would leave 9, below the limit
        Assert.All(waste, w => Assert.Equal("Organics", w.Name));
        Assert.Empty(Stores.Waste([S("Carbon", 3, 3), S("Carbon", 5, 5)]));      // 3 m3 is not worth a can
    }

    [Fact]
    public void A_tight_hold_sends_parts_away_but_not_what_is_being_built()
    {
        var plates = S("Structural Plate", 5000, 6, 7, true);
        Assert.Empty(Stores.Exchange([plates], [], 200, Nothing));
        Assert.Equal((4700.0, true), Stores.Exchange([plates], [], 20, Nothing).Select(m => (m.Quantity, m.ToBase)).Single());
        Assert.Equal(1000, Stores.Exchange([plates], [], 20, new Dictionary<int, double> { [7] = 4000 }).Single().Quantity);
    }

    [Fact]
    public void What_is_needed_comes_back_and_by_products_leave_the_base()
    {
        var back = Stores.Exchange([], [S("Structural Plate", 5000, 6, 7, true)], 100, new Dictionary<int, double> { [7] = 800 }).Single();
        Assert.Equal((800.0, false), (back.Quantity, back.ToBase));
        Assert.Empty(Stores.Exchange([], [S("Organics", 9000, 9)], 200, Nothing));      // the base is where they are kept
        Assert.Empty(Stores.Exchange([S("Organics", 9000, 9)], [], 200, Nothing));      // not worth a trip
        Assert.True(Stores.Exchange([S("Organics", 9000, 9)], [], 200, Nothing, true).Single().ToBase);
    }

    [Theory]
    [InlineData(5_000_000, 1)]
    [InlineData(1_000, 0)]          // a can would mark the base
    public async Task By_products_go_overboard_only_far_from_the_base(double away, int cans)
    {
        using var rig = new PilotRig(null, null, "goal").Ready();
        var w = (await rig.Builder.BuildAsync(default)).Snapshot! with { Cargo = [S("Organics", 20000, 20), S("Organics", 12000, 12)] };
        int sent = 0;
        rig.Ghost.Override("jettison", _ => { sent++; return new(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero); });
        var book = new FileAssetBook(Path.Combine(Directory.CreateTempSubdirectory().FullName, "assets.json"));
        var at = w.Ship.Position!.Value;
        book.Record(new RememberedAssembly("base", 8, w.Ship.SolarSystemId, new Vec3(at.X + away, at.Y, at.Z), [], [], [], rig.Time.GetUtcNow()));
        var m3 = await rig.Drive(new WasteDump(rig.ClientWith(new StubBroker()), rig.Facts, book).RunAsync(w, "goal", default), 0.5);
        Assert.Equal((cans, cans * 20.0), (sent, m3));
        Assert.False(rig.Facts.IsWaste(w.Cargo[0].ItemId));     // the permission is taken back
        var other = await rig.ClientWith(new StubBroker()).ActAsync("jettison", new JsonObject { ["item_ids"] = new JsonArray(w.Cargo[1].ItemId) }, new CommandIntent(IntentKind.Mining, "x", "goal"), default);
        Assert.Equal(GhostOutcome.Denied, other.Outcome);
    }
}
