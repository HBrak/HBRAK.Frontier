using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class MakeRoomTests
{
    private static long _id = 1;
    private static CargoStack S(string name, double m3, bool units = false) => new(_id++, 1, name, 10, units ? MaterialUnit.Units : MaterialUnit.Kg, m3, false, 1);

    [Fact]
    public void Named_goods_go_first_then_by_products_and_never_ore_metal_or_parts()
    {
        CargoStack[] cargo = [S("Headlight", 8, true), S("Headlight", 8, true), S("Organics", 6), S("Organics", 3), S("Water", 1.5), S("Nickel-iron", 20), S("Bloom", 24, true), S("Girder", 5, true)];
        HashSet<string> names = ["Headlight"];
        Assert.Equal(["Headlight"], MakeRoomJob.ForRoom(cargo, names, 5).Select(s => s.Name));
        Assert.Equal(["Headlight", "Headlight", "Organics"], MakeRoomJob.ForRoom(cargo, names, 99).Select(s => s.Name));      // 3 m3 of Organics and all Water stay
        Assert.Empty(MakeRoomJob.ForRoom(cargo, names, 0));
    }
}
