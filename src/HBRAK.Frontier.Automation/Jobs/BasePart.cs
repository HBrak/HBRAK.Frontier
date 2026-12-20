using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Detaches exactly the sections of the base, never one more.</summary>
internal static class BasePart
{
    /// <summary>Null = the detach was sent (the caller looks whether it happened). <paramref name="sure"/> gets the joint once the game has said that only the base would leave.</summary>
    public static async Task<JobReport?> DetachAsync(IGhostClient client, IReadOnlyList<JsonElement> sections, IReadOnlySet<long> part, string why, string needId, Action<long, int>? sure, CancellationToken ct)
    {
        // the joint is named from the side that stays: the part beyond it leaves
        var joints = sections.Where(s => JobJson.Id(s, "section_id") is { } id && part.Contains(id)).SelectMany(s => JobJson.Arr(s, "joints"))
            .Where(j => JobJson.Id(j, "section_id") is not { } other || !part.Contains(other)).ToList();
        if (joints.Count != 1) return JobReport.Of(JobOutcome.Refused, "joints", $"the base section hangs on {joints.Count} joints; one is needed");
        if (JobJson.Id(joints[0], "section_id") is not { } stays || JobJson.Int(joints[0], "their_connector") is not { } connector) return JobReport.Of(JobOutcome.Blocked, "read_failed", "the joint could not be read");
        JsonObject Args(bool confirm) => new() { ["section_id"] = JobJson.Id(stays), ["connector_id"] = connector, ["confirm"] = confirm };

        // without confirm nothing happens: the refusal says what would leave
        var ask = await client.ActAsync("detach_section", Args(false), new CommandIntent(IntentKind.Build, "see what would leave", needId), ct).ConfigureAwait(false);
        if (ask.Outcome != GhostOutcome.GameRefused || JobJson.Code(ask) != "confirm_needed") return JobReport.Of(JobOutcome.Blocked, JobJson.Code(ask), "the game did not say what would leave: " + JobJson.Message(ask));
        var leaving = JobJson.Arr(JobJson.Detail(ask), "sections_leaving").Select(s => s.ValueKind == JsonValueKind.Object ? JobJson.Id(s, "section_id") : s.ValueKind == JsonValueKind.Number ? s.GetInt64() : long.TryParse(s.ToString(), out var n) ? n : null).ToList();
        if (leaving.Count != part.Count || leaving.Any(l => l is not { } id || !part.Contains(id))) return JobReport.Of(JobOutcome.Refused, "wrong_part", $"the detach would take {leaving.Count} sections, not just the base");

        sure?.Invoke(stays, connector);
        var r = await client.ActAsync("detach_section", Args(true), new CommandIntent(IntentKind.Build, why, needId), ct).ConfigureAwait(false);
        if (r.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Blocked, "denied", "the base waits for your yes to detach it");
        return r.Outcome == GhostOutcome.GameRefused ? JobReport.Of(JobOutcome.Blocked, JobJson.Code(r), "detach: " + JobJson.Message(r)) : null;
    }
}
