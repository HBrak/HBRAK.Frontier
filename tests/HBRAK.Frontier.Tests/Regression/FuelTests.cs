using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>User, 19 Dec 2026: "It should keep its own fuel in check". The tank fell under the guard's reserve with 1,586 kg of fuel in the hold.</summary>
public class FuelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_low_tank_is_filled_from_the_hold_and_the_user_is_told_only_when_there_is_nothing_to_fill_it_with(bool aboard)
    {
        using var r = new SafetyRig();
        foreach (var c in r.Ghost.World.Cargo.Where(c => c.IsFuel).ToList()) r.Ghost.World.Cargo.Remove(c);
        if (aboard) r.Ghost.World.AddCargo(98667, "D-Fuel", 1500, MaterialUnit.Kg, isFuel: true);
        r.Start();
        await r.Advance(5);
        r.Ghost.World.Fuel = 20;
        await r.Advance(40, 0.5);
        Assert.Equal(aboard, r.Ghost.Calls.Any(c => c.Command == "refuel"));
        Assert.Equal(!aboard, r.Ghost.Calls.Any(c => c.Command == "notify_player" && c.Arguments!.ToJsonString().Contains("Fuel low")));
    }
}
