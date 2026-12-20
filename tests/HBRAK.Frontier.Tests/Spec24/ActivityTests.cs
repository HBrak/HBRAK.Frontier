using HBRAK.Frontier.Automation.Orchestration;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec24;

/// <summary>User, 2026-12-19: "Crafting, searching for Bloom, found Bloom after ..., not everything it is doing".</summary>
public class ActivityTests
{
    [Fact]
    public async Task Big_steps_are_told_once_and_never_flood()
    {
        await using var rig = new DiscordRig();
        rig.Raise(new Activity("Searching for Bloom."));
        rig.Raise(new Activity("Searching for Bloom."));
        rig.Raise(new SearchFinished(true, "Bloom", "after 12 min, 5 places looked at"));
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        string all = string.Join("\n", rig.Link.Sent.Select(s => s.Text));
        Assert.Equal(2, all.Split("Searching for Bloom.").Length);
        Assert.Contains("Found Bloom, after 12 min, 5 places looked at", all);
        for (int i = 0; i < 40; i++) rig.Raise(new Activity("Crafting thing " + i + "."));
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        all = string.Join("\n", rig.Link.Sent.Select(s => s.Text));
        Assert.InRange(all.Split("Crafting thing").Length - 1, 5, 10);
    }

    [Fact]
    public async Task Crafting_shows_a_countdown_when_the_time_is_known()
    {
        await using var rig = new DiscordRig();
        rig.Raise(new Activity("Crafting Girder (99 runs).") { EndsAt = DateTimeOffset.FromUnixTimeSeconds(1797710000) });
        rig.Raise(new Activity("Crafting Bloom."));
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        string all = string.Join("\n", rig.Link.Sent.Select(s => s.Text));
        Assert.Contains("Ready <t:1797710000:R> (<t:1797710000:t>)", all);
        Assert.Equal(2, all.Split("Ready").Length);      // nothing for the one without a time
    }
}
