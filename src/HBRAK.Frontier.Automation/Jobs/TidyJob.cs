using System.Globalization;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>
/// Merges the stacks in the hold, at the base place. The game client stands still after every collect_output, longer with more stacks
/// (live 2026-12-19: 1-2 s in the morning, 45-100 s with 350 stacks); during that time the ship cannot be steered.
/// stack_all keeps stacks with different properties apart, so no good material is spoiled.
/// </summary>
public sealed class TidyJob(IGhostClient client, Func<string, CancellationToken, Task<JobReport?>> toBasePlace, string file, TimeProvider? time = null)
{
    private const int FromStacks = 150, NewStacks = 80;

    /// <summary>What was left last time cannot be merged: only new stacks count.</summary>
    public bool Due(WorldSnapshot w) => w.Cargo.Count >= Math.Max(FromStacks, Left() + NewStacks);

    public async Task<JobReport> RunAsync(WorldSnapshot w, CancellationToken ct)
    {
        if (await toBasePlace("tidy", ct).ConfigureAwait(false) is { } no) return no;
        ct.ThrowIfCancellationRequested();
        int before = await StacksAsync(ct).ConfigureAwait(false) ?? w.Cargo.Count;
        var r = await client.ActAsync("stack_all", new JsonObject(), new CommandIntent(IntentKind.Production, "merge the stacks in the hold"), CancellationToken.None).ConfigureAwait(false);
        if (r.Outcome is GhostOutcome.Denied or GhostOutcome.GameRefused or GhostOutcome.BadRequest) return JobReport.Of(JobOutcome.Blocked, JobJson.Code(r), "stack_all: " + JobJson.Message(r));
        // the merging goes on for minutes after the answer (live 2026-12-20: 368 -> 364 at once, 138 three minutes later)
        int? last = await StacksAsync(ct).ConfigureAwait(false);
        for (int i = 0, same = 0; i < 25 && same < 2; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), time ?? TimeProvider.System, ct).ConfigureAwait(false);
            int? next = await StacksAsync(ct).ConfigureAwait(false);
            same = next == last ? same + 1 : 0;
            last = next ?? last;
        }
        if (last is not { } after) return JobReport.Of(JobOutcome.Blocked, "read_failed", "the hold could not be read after merging");
        try { File.WriteAllText(file, after.ToString(CultureInfo.InvariantCulture)); } catch (IOException) { }
        return JobReport.Of(JobOutcome.Done, "tidy", $"tidied the hold, stacks: {before} -> {after}");
    }

    private async Task<int?> StacksAsync(CancellationToken ct)
    {
        for (int i = 0; i < 8; i++)
        {
            if (await JobReads.StacksAsync(client, ct).ConfigureAwait(false) is { } n) return n;
            await Task.Delay(TimeSpan.FromSeconds(3), time ?? TimeProvider.System, ct).ConfigureAwait(false);
        }
        return null;
    }

    private int Left()
    {
        try { return File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out int n) ? n : 0; }
        catch (IOException) { return 0; }
    }
}
