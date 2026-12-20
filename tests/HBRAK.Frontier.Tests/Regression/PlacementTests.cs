using System.Text.Json;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class PlacementTests
{
    [Theory]
    [InlineData("""{"level":1,"rotation":90,"section_id":1000001400737,"x":-2,"y":-3}""", 1000001400737L)]
    [InlineData("""{"level":1,"rotation":90,"section_id":"1000001400737","x":-2,"y":-3}""", 1000001400737L)]
    [InlineData("null", null)]
    public void The_section_of_a_fitted_module_is_read(string placement, long? section)
    {
        using var doc = JsonDocument.Parse("""{"modules":[{"module_id":7,"type_id":98838,"type_name":"Hatch","group_name":"Utility","online":true,"placement":""" + placement + "}]}");
        var read = typeof(SnapshotBuilder).Assembly.GetType("HBRAK.Frontier.Automation.World.SnapshotMapper")!.GetMethod("Modules")!;
        var modules = (IReadOnlyList<ModuleState>)read.Invoke(null, [doc.RootElement])!;
        Assert.Equal(section, modules[0].Placement?.SectionId);
    }
}
