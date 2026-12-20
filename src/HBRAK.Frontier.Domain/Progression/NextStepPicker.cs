using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Domain.Progression;

public static class NextStepPicker
{
    private const string PowerOff = "main power is off";

    /// <summary>First that applies: app action, ready plan step, running job, obtainable item, a request for the user, done. Never null.</summary>
    public static NextStep Pick(TierResult tier, Plan plan, IReadOnlyList<SourceOption> sources)
    {
        string head = $"Tier {tier.TierId}: ";

        if (tier.Needs.Any(n => n.Kind == NeedKind.BringOnline && n.Blocker == PowerOff))
            return new NextStep(NextStepKind.AppAction, head + "would switch on main power and the generator first, then the other modules.");
        foreach (var n in tier.Needs)
            if (n.Blocker == null && n.Kind is NeedKind.InstallModule or NeedKind.LinkModule or NeedKind.BringOnline or NeedKind.LoadCharge or NeedKind.AddSection or NeedKind.Errand)
                return new NextStep(NextStepKind.AppAction, head + "would " + Lower(n.Explanation));
        var ready = plan.Steps.FirstOrDefault(s => s.State == StepState.Ready);
        if (ready != null)
            return new NextStep(NextStepKind.RunJob, head + $"would start {ready.StartableRuns} of {Fmt(ready.Runs)} runs of {ready.RecipeName}.");

        if (plan.Goals.Any(g => g.State == GoalState.Completing))
            return new NextStep(NextStepKind.Wait, head + "waiting for the production already running to finish.");
        var busy = plan.Steps.FirstOrDefault(s => s.State == StepState.FacilityBusy);
        if (busy != null) return new NextStep(NextStepKind.Wait, head + $"waiting for the facility to finish before {busy.RecipeName} can start.");

        foreach (var a in plan.Acquisitions.Where(a => a.SourceKnown))
        {
            // match by ore: the acquisition's explanation names the item ("... of <name> for ...")
            var open = sources.FirstOrDefault(s => s.Approved && s.Blockers.Count == 0 && a.Explanation.Contains(" of " + s.Ore + " for ", StringComparison.OrdinalIgnoreCase));
            if (open != null)
                return new NextStep(NextStepKind.Obtain, head + $"would obtain {Fmt(a.Quantity)} x {open.Ore} at {open.PlaceId}.");
        }

        if (tier.Requests.Count > 0)
            return new NextStep(NextStepKind.AskUser, head + tier.Requests[0].Action);
        var blocked = tier.Needs.FirstOrDefault(n => n.Blocker != null && n.Blocker != PowerOff && !IsWaiting(n));
        if (blocked != null)
            return new NextStep(NextStepKind.AskUser, head + $"{blocked.ItemName}: {blocked.Blocker}.");
        var noSource = plan.Acquisitions.FirstOrDefault(a => !a.SourceKnown);
        if (noSource != null)
            return new NextStep(NextStepKind.AskUser, head + noSource.Explanation + (noSource.Explanation.Contains("looted or traded", StringComparison.Ordinal) ? "" : " Please obtain it yourself or approve a place that has it."));
        var problem = plan.Problems.FirstOrDefault();
        if (plan.Goals.Any(g => g.State == GoalState.Blocked) && problem != null)
            return new NextStep(NextStepKind.AskUser, head + problem);

        bool met = tier.Milestone.Count == 0 || tier.Milestone.All(m => m.Truth == Truth.True);
        if (met && tier.Needs.All(n => n.Blocker != null) && plan.Steps.Count == 0)
            return new NextStep(NextStepKind.Done, head + "all conditions are met.");
        return new NextStep(NextStepKind.Wait, head + "nothing to do right now; waiting for the milestone conditions.");
    }

    /// <summary>Blockers that are not a question for the user: later milestones, errands waiting their turn, items nobody can hand out yet.</summary>
    private static bool IsWaiting(BuildNeed n)
        => n.Blocker != null && (n.Blocker.StartsWith("handled after", StringComparison.Ordinal) || n.Blocker.StartsWith("waits for errand", StringComparison.Ordinal)
            || n.Blocker.StartsWith("not available yet", StringComparison.Ordinal) || n.Blocker == TierEngine.BaseNotFittedOut);

    private static string Lower(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
    private static string Fmt(double v) => Math.Round(v, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}
