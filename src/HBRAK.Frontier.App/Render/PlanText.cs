using System.Globalization;
using HBRAK.Frontier.App.Commands;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Progression;

namespace HBRAK.Frontier.App.Render;

/// <summary>Plain-text renderings: no colour, no control codes.</summary>
internal static class PlanText
{
    public static string Header(WorldSnapshot w)
    {
        var v = w.Vitals;
        double used = w.Containers.Sum(c => c.Used), cap = w.Containers.Sum(c => c.Capacity);
        string fuel = v.Fuel is double f ? $"Fuel {Text.One(f)} / {(v.FuelCapacity is double fc ? Text.One(fc) : "?")} kg" : "Fuel unknown";
        var jobs = w.Facilities.Where(x => x.Job != null).ToList();
        string jobText = jobs.Count == 0 ? "none" : string.Join(", ", jobs.Select(x => $"{Text.Clean(x.Name, 30)} {x.Job!.State.ToString().ToLowerInvariant()}{(x.Job.SecondsLeft is double s ? $" {Text.N(s, 0)} s left" : "")}"));
        string where = v.Docked ? "Docked" : v.InStartCloud ? "In the starter area" : "Outside the starter area";
        string heat = w.Heat is { } h ? $"   Heat {Text.N(h.InternalK, 0)} K" : "";
        string threats = w.Threats.Count > 0 ? $"   Threats {w.Threats.Count}" : "";
        return $"{fuel}   Cargo {Text.One(used)} / {Text.One(cap)} m3   Power {(w.ShipPowered ? "ON" : "OFF")}   Jobs: {jobText}   {where}{heat}{threats}";
    }

    public static string Label(TierCondition c)
    {
        string item = c.Args.TryGetValue("item", out var i) ? i : c.Args.TryGetValue("group", out var g) ? g : "";
        string role = c.Args.TryGetValue("role", out var r) ? r : "";
        return c.Check switch
        {
            "facility" or "module_fitted" or "module_online" when item.Length > 0 => Text.Clean(item, 40) + (c.Args.TryGetValue("count", out var n) && n != "1" ? " x" + n : ""),
            "stock" => $"{Text.Clean(item, 30)} {(c.Args.TryGetValue("at_least", out var a) ? a : "")}",
            "assembly" => $"assembly {role}{(c.Args.ContainsKey("complete") ? " complete" : "")}",
            "source_known" => "source of " + (c.Args.TryGetValue("any_of", out var ao) ? Text.Clean(ao.Replace("|", " or "), 60) : ""),
            "cargo_capacity" or "sections" => $"{c.Check} {(c.Args.TryGetValue("at_least", out var al) ? al : "")}",
            _ => c.Check,
        };
    }

    public static string Checks(IReadOnlyList<ConditionResult> results) => results.Count == 0 ? "none" : string.Join(", ", results.Select(r => $"{Label(r.Condition)} {Text.Truth(r.Truth)}"));

    public static IEnumerable<string> Needed(TierResult t)
    {
        var parts = new List<string>();
        var later = t.Needs.Where(n => n.Blocker != null && n.Blocker.StartsWith("handled after", StringComparison.Ordinal)).ToList();
        var now = t.Needs.Except(later).ToList();
        foreach (var grp in now.Where(n => n.Kind == NeedKind.BringOnline).GroupBy(n => n.Blocker ?? ""))
            parts.Add($"switch on {Join(grp.Select(n => Text.Clean(n.ItemName, 40)).Distinct())}{(grp.Key.Length > 0 ? $" ({grp.Key})" : "")}");
        foreach (var n in now.Where(n => n.Kind != NeedKind.BringOnline))
        {
            string what = n.Kind switch
            {
                NeedKind.ObtainItem => $"obtain {n.Count} x {Text.Clean(n.ItemName, 40)}",
                NeedKind.InstallModule => $"install {n.Count} x {Text.Clean(n.ItemName, 40)}",
                NeedKind.LinkModule => $"link {Text.Clean(n.ItemName, 40)}",
                NeedKind.LoadCharge => Text.Clean(n.Explanation.TrimEnd('.'), 120).Replace("Load whatever", "load whatever").Replace("Load ", "load "),
                NeedKind.AddSection => $"add {n.Count} x section {Text.Clean(n.ItemName, 40)}",
                _ => Text.Clean(n.Explanation, 120),
            };
            parts.Add(what + (n.Blocker != null ? $" ({Text.Clean(n.Blocker, 120)})" : ""));
        }
        if (later.Count > 0)
            parts.Add($"{later.Count} item(s) for the {later[0].Role}: handled after milestone M7");
        if (parts.Count > 0) yield return "NEEDED: " + string.Join("; ", parts);
        foreach (var r in t.Requests) yield return "ASK: " + Text.Clean(r.Action, 300);
    }

    private static string Join(IEnumerable<string> items)
    {
        var l = items.ToList();
        return l.Count <= 1 ? string.Concat(l) : string.Join(", ", l.Take(l.Count - 1)) + " and " + l[^1];
    }

    public static IEnumerable<string> Goals(PlanView v)
    {
        foreach (var g in v.Plan.Plan.Goals)
        {
            var cfg = v.Tier.Goals.FirstOrDefault(x => x.Id == g.GoalId);
            string pr = cfg != null ? $" (priority {cfg.Priority})" : "";
            string name = g.TypeId != 0 && v.World.TypeNames.TryGetValue(g.TypeId, out var nm) ? nm : cfg?.Item ?? "?";
            string have = $"Have {Text.N(g.Have)}";
            if (cfg is { Measure: StockMeasure.TankAndCargo } && v.World.Vitals.Fuel is double fuel)
            {
                double inCargo = v.World.Cargo.Where(c => c.TypeId == g.TypeId).Sum(c => c.Quantity);
                have += $" (tank {Text.N(fuel + v.World.Vitals.FuelOffline)}, cargo {Text.N(inCargo)})";
            }
            string state = g.State switch
            {
                GoalState.Idle => $"IDLE. {have}, minimum {Text.N(g.Minimum)}, target {Text.N(g.Target)}: nothing to do.",
                GoalState.Active => $"ACTIVE. {have}, minimum {Text.N(g.Minimum)}, target {Text.N(g.Target)}. Need {Text.N(g.Target - g.Have - g.InFlight)}.",
                GoalState.Completing => $"COMPLETING. {have}, {Text.N(g.InFlight)} already in production.",
                _ => $"BLOCKED. {Text.Clean(g.Explanation, 200)}",
            };
            yield return $"GOAL {Text.Clean(g.GoalId, 40)}{pr} {Text.Clean(name, 40)}: {state}";
        }
    }

    public static IEnumerable<string> Steps(PlanView v)
    {
        var plan = v.Plan.Plan;
        var raw = plan.Acquisitions.Select(a => a.TypeId).ToHashSet();
        var consumed = plan.Steps.SelectMany(s => s.Inputs.Select(i => i.TypeId)).ToHashSet();
        foreach (var g in v.Plan.Plan.Goals) if (g.TypeId != 0) consumed.Add(g.TypeId);
        string N(int id) => v.World.TypeNames.TryGetValue(id, out var n) ? Text.Clean(n, 40) : "type " + id.ToString(CultureInfo.InvariantCulture);
        string U(int id) => v.World.Recipes.SelectMany(r => r.Outputs).FirstOrDefault(o => o.TypeId == id)?.Unit == MaterialUnit.Kg ? " kg" : "";
        int k = 1;
        foreach (var s in plan.Steps)
        {
            string state = s.State switch
            {
                StepState.Ready => "READY", StepState.WaitingForInput => "WAITING", StepState.FacilityBusy => "BUSY", StepState.FacilityOffline => "OFFLINE", _ => "FULL",
            };
            var shown = s.ExpectedOutputs.Where(o => consumed.Contains(o.TypeId)).ToList();
            var others = s.ExpectedOutputs.Count - shown.Count;
            string outs = string.Join(", ", shown.Select(o => $"{N(o.TypeId)} {Text.N(o.PerRun)}{(o.Unit == MaterialUnit.Kg ? " kg" : " units")}"));
            if (outs.Length == 0 && s.ExpectedOutputs.Count > 0) { outs = $"{N(s.ExpectedOutputs[0].TypeId)} {Text.N(s.ExpectedOutputs[0].PerRun)}"; others = s.ExpectedOutputs.Count - 1; }
            if (others > 0) outs += $", +{others} by-products";
            string verb = v.World.Recipes.FirstOrDefault(r => r.RecipeId == s.RecipeId)?.Kind == RecipeKind.Refine ? "Refine" : "Print";
            var needs = s.Inputs.Where(i => raw.Contains(i.TypeId)).Select(i => $"{Text.N(i.Quantity)} {N(i.TypeId)}").ToList();
            var uses = s.Inputs.Where(i => !raw.Contains(i.TypeId)).Select(i => $"{N(i.TypeId)} {Text.N(i.Quantity)}{U(i.TypeId)}").ToList();
            string inputs = (needs.Count > 0 ? "needs " + string.Join(", ", needs) : "") + (needs.Count > 0 && uses.Count > 0 ? "; " : "") + (uses.Count > 0 ? "uses " + string.Join(", ", uses) : "");
            string startable = s.State == StepState.Ready || s.StartableRuns > 0 ? $"  ({s.StartableRuns} of {Text.N(s.Runs)} runs can start)" : "";
            yield return $"  {k++}. {state,-8} {verb} {Text.N(s.Runs)} x {Text.Clean(s.RecipeName, 40)} -> {outs}      {inputs}{startable}";
        }
    }

    public static IEnumerable<string> Sources(PlanView v)
    {
        var plan = v.Plan.Plan;
        if (plan.Acquisitions.Count == 0) yield break;
        string N(int id) => v.World.TypeNames.TryGetValue(id, out var n) ? Text.Clean(n, 40) : "type " + id.ToString(CultureInfo.InvariantCulture);
        yield return "TO OBTAIN: " + string.Join(", ", plan.Acquisitions.Select(a => $"{Text.N(a.Quantity)} {N(a.TypeId)}"));
        foreach (var a in plan.Acquisitions)
        {
            if (!v.Sources.TryGetValue(a.TypeId, out var opts) || opts.Count == 0)
            {
                yield return a.Explanation.Contains("looted or traded", StringComparison.Ordinal)
                    ? $"  {N(a.TypeId)} cannot be made or mined: it must be looted or traded"
                    : $"  no known place has {N(a.TypeId)}";
                continue;
            }
            foreach (var o in opts.Take(5))
                yield return $"  {Text.Clean(o.PlaceId, 40)} ({(o.Approved ? "approved" : "not approved")}, {o.Evidence}): {Text.Dist(o.DistanceM)}"
                    + (o.Blockers.Count > 0 ? ", blocked: " + string.Join("; ", o.Blockers.Select(b => Text.Clean(b, 100))) : ", no blockers");
        }
    }

    public static string Other(PlanView v)
    {
        var sites = v.Surroundings.Sites.Where(s => s.DistanceM != null).OrderBy(s => s.DistanceM).ToList();
        if (sites.Count == 0) return "OTHER PLACES: none known.";
        var n = sites[0];
        string block = !v.World.ShipPowered ? ResourceLocator.BlockerMovementUnknown
            : v.World.Ship.MaxSpeed is not > 0 ? ResourceLocator.BlockerNoThrust
            : v.World.CanCast == false ? ResourceLocator.BlockerNoCast : "none";
        return $"OTHER PLACES: {sites.Count} known sites, nearest \"{Text.Clean(n.TypeName, 60)}\" {Text.Dist(n.DistanceM)}. Blocked: {block}.";
    }

    public static IEnumerable<string> Errands(PlanView v)
    {
        var errands = v.Tier.Needs.Where(n => n.Kind == NeedKind.Errand).ToList();
        if (errands.Count == 0) yield break;
        yield return "ERRANDS: " + string.Join("; ", errands.Select(n => $"{Text.Clean(n.ItemName, 30)}{(n.Errand is { Optional: true } ? " (optional)" : "")}{(n.Blocker != null ? " [" + Text.Clean(n.Blocker, 60) + "]" : "")}"));
    }

    public static IEnumerable<string> Base(WorldSnapshot w)
    {
        foreach (var a in w.OtherAssemblies)
            yield return $"ASSEMBLY {Text.Clean(a.Role, 20)}: {a.Status.ToString().ToLowerInvariant()}, system {a.SolarSystemId}, {a.Modules.Count} modules, last seen {a.SeenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}.";
    }

    public static IEnumerable<string> Full(PlanView v, bool dry = true)
    {
        yield return Header(v.World);
        yield return $"TIER {v.TierIndex + 1} of {v.TierCount}: {Text.Clean(v.Tier.TierId, 40)} \"{Text.Clean(v.TierTitle, 60)}\".  Milestone: {Checks(v.Tier.Milestone)}";
        if (v.Tier.Enter.Any(e => e.Truth != Truth.True)) yield return "ENTRY not met: " + Checks(v.Tier.Enter);
        yield return "WHY: " + Text.Clean(v.Tier.Reason, 300);
        foreach (var l in Needed(v.Tier)) yield return l;
        foreach (var l in Errands(v)) yield return l;
        foreach (var l in Base(v.World)) yield return l;
        if (v.Hint != null)
            yield return $"HINT from the game: \"{v.Hint.Title}\" ({v.Hint.Completed} of {v.Hint.Total} done){(v.Hint.Marker != null ? ", marker at " + v.Hint.Marker : "")}";
        foreach (var l in Goals(v)) yield return l;
        foreach (var l in Steps(v)) yield return l;
        foreach (var l in Sources(v)) yield return l;
        var surplus = v.Plan.Plan.Surplus.Count == 0 ? "none" : string.Join(", ", v.Plan.Plan.Surplus.Select(s => $"{(v.World.TypeNames.TryGetValue(s.TypeId, out var nm) ? Text.Clean(nm, 40) : "type " + s.TypeId.ToString(CultureInfo.InvariantCulture))} {Text.N(s.Quantity)}"));
        yield return $"WASTE of this plan: {Text.N(v.Plan.Plan.WasteKg, 0)} kg.  SURPLUS in the hold: {surplus}";
        foreach (var p in v.Plan.Plan.Problems) yield return "PROBLEM: " + Text.Clean(p, 200);
        yield return Other(v);
        yield return $"NEXT STEP ({(v.Next.Kind is NextStepKind.AskUser ? "you" : v.Next.Kind is NextStepKind.Done or NextStepKind.Wait ? "none" : "you, by hand in M1")}): {Text.Clean(v.Next.Text, 300)}"
            + (v.Next.Kind is NextStepKind.AppAction or NextStepKind.RunJob or NextStepKind.Obtain ? " From M2 on the app does this itself." : "");
        yield return "NOTE: amounts are standard yields, not confirmed." + (v.World.ShipPowered ? "" : " Main power is off, so the game cannot preview recipes.");
        foreach (var w in v.World.Warnings) yield return "WARNING: " + Text.Clean(w, 200);
        if (dry) yield return "DRY RUN: nothing was sent to the game except reads.";
    }

}
