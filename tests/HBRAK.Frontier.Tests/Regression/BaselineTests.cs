using System.Text.Json;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class BaselineTests
{
    // 19 Dec 2026: two new used commands without an accepted baseline kept the guard from taking control, with the ship in space.
    [Fact]
    public void Every_used_command_is_in_the_accepted_baseline()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "config", "ghost-baseline.json")));
        var accepted = doc.RootElement.GetProperty("commands").EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Empty(UsedCommands.Commands.Where(c => !accepted.Contains(c)).Order());
    }
}
