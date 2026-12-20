using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class TidyTests
{
    private sealed class Fake : IGhostClient
    {
        public int Stacks = 200;
        public List<string> Acts = [];
        public Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal)
        {
            var items = string.Join(",", Enumerable.Range(1, Stacks).Select(i => $$"""{"item_id":{{i}},"type_id":1,"type_name":"Olivine","quantity":1}"""));
            return Task.FromResult(Reply($$"""{"items":[{{items}}],"containers":[]}"""));
        }
        public Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct) { Acts.Add(command); Stacks = 30; return Task.FromResult(Reply("{}")); }
        private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
    }

    /// <summary>Waits end at once.</summary>
    private sealed class Quick : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => base.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : dueTime, period);
    }

    [Fact]
    public async Task MergesOnlyAtTheBasePlace()
    {
        var file = Path.GetTempFileName();
        var client = new Fake();
        var w = new TestWorld().Build();
        var away = new TidyJob(client, (_, _) => Task.FromResult<JobReport?>(JobReport.Of(JobOutcome.Blocked, "somebody_near", "no")), file, new Quick());
        Assert.Equal(JobOutcome.Blocked, (await away.RunAsync(w, default)).Outcome);
        Assert.Empty(client.Acts);

        var there = new TidyJob(client, (_, _) => Task.FromResult<JobReport?>(null), file, new Quick());
        var r = await there.RunAsync(w, default);
        Assert.Equal(JobOutcome.Done, r.Outcome);
        Assert.Contains("200 -> 30", r.Message);
        Assert.Equal(["stack_all"], client.Acts);
        Assert.Equal("30", File.ReadAllText(file));
        File.Delete(file);
    }
}
