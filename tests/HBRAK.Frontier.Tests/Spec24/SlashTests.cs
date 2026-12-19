using System.Text.RegularExpressions;
using HBRAK.Frontier.App.Discord;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec24;

public class SlashTests
{
    [Fact]
    public void Discord_accepts_every_command_name_and_text()
    {
        Assert.Equal(ChatCommands.Slash.Count, ChatCommands.Slash.Select(c => c.Name).Distinct().Count());
        foreach (var c in ChatCommands.Slash)
        {
            Assert.Matches(new Regex("^[a-z]{1,32}$"), c.Name);
            Assert.InRange(c.About.Length, 1, 100);
            if (c.Option is not null) Assert.InRange(c.OptionAbout!.Length, 1, 100);
        }
    }
}
