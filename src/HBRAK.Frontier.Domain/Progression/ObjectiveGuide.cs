using System.Globalization;
using System.Text.RegularExpressions;

namespace HBRAK.Frontier.Domain.Progression;

public sealed record ObjectiveTask(string Title, bool Done, string Value);
public sealed record OpenObjective(string Key, string Title, IReadOnlyList<ObjectiveTask> Tasks);
/// <summary>The game's own objectives (list_objectives): how many are done, and the open ones.</summary>
public sealed record GameObjectives(int Done, int Total, IReadOnlyList<OpenObjective> Open)
{
    public static readonly GameObjectives None = new(0, 0, []);
}

/// <summary>What an open task asks for that is no module and no stock.</summary>
public enum ObjectiveAct { None, Refuel, Hop, SiteCast, Acknowledge }

/// <summary>
/// Puts the game's objectives into the tier system (user, 2026-12-19). An objective never holds a tier back: it adds wishes to the tier the ship is in.
/// "Install the Cast Torch 1/2" = a module of the ship blueprint; "Print 2 Leap Boosters" = a stock goal; refuelling and casts are acts (<see cref="ActOf"/>).
/// A text that is not understood is shown and left to the user.
/// </summary>
public static class ObjectiveGuide
{
    private static readonly Regex Install = new(@"^(?:craft and install|print and install|install|fit|mount)\s+(?:the|an|a)?\s*(?:second|third)?\s*(?<item>.+?)(?:\s+(?<have>\d+)\s*/\s*(?<want>\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Stock = new(@"^(?:craft|print|refine|mine|collect|produce|make|get|gather|manufacture)\s+(?:the|an|a)?\s*(?:(?<n>\d[\d,]*)\s*(?:x|kg|units? of)?\s+)?(?<item>.+?)(?:\s+(?<have>\d[\d,]*)\s*/\s*(?<want>\d[\d,]*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Ratio = new(@"^\s*(?<have>\d[\d,]*)\s*/\s*(?<want>\d[\d,]*)", RegexOptions.CultureInvariant);

    private static double Num(string s) => double.Parse(s.Replace(",", ""), CultureInfo.InvariantCulture);

    /// <summary>The exact type name for a name in a text: as written, or without a plural s.</summary>
    private static (int Id, string Name)? Known(WorldSnapshot w, string item)
    {
        foreach (var n in new[] { item.Trim(), item.Trim().TrimEnd('s'), item.Trim().TrimEnd('.') })
            foreach (var t in w.TypeNames) if (string.Equals(t.Value, n, StringComparison.OrdinalIgnoreCase)) return (t.Key, t.Value);
        // "an Assembler" is the Emergency Assembler: the only known type that ends with the name
        var end = w.TypeNames.Where(t => t.Value.EndsWith(" " + item.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return end.Count == 1 ? (end[0].Key, end[0].Value) : null;
    }

    public static ModuleWish? ModuleOf(ObjectiveTask t, WorldSnapshot w)
    {
        var m = Install.Match(t.Title.Trim());
        if (!m.Success || Known(w, m.Groups["item"].Value) is not { } k) return null;
        int want = m.Groups["want"].Success ? (int)Num(m.Groups["want"].Value) : 1;
        return want is < 1 or > 10 ? null : new ModuleWish(new ItemRef(k.Name, k.Id), want, [], true, null);
    }

    public static GoalConfig? GoalOf(OpenObjective o, ObjectiveTask t, WorldSnapshot w)
    {
        if (ModuleOf(t, w) is not null) return null;
        var m = Stock.Match(t.Title.Trim());
        if (!m.Success || Known(w, m.Groups["item"].Value) is not { } k) return null;
        var r = Ratio.Match(t.Value);
        double want = m.Groups["want"].Success ? Num(m.Groups["want"].Value) : r.Success ? Num(r.Groups["want"].Value) : m.Groups["n"].Success ? Num(m.Groups["n"].Value) : 1;
        return want <= 0 ? null : new GoalConfig("objective-" + o.Key + "-" + k.Id.ToString(CultureInfo.InvariantCulture), k.Id.ToString(CultureInfo.InvariantCulture), StockMeasure.Cargo, want, want, 45);
    }

    /// <summary>The act an objective waits for: only when everything else it asks is done.</summary>
    public static ObjectiveAct ActOf(OpenObjective o)
    {
        // "Install the Cast Torch 2/2" can stay unticked although both are fitted (live after a new login)
        static bool Counted(ObjectiveTask t) => Install.Match(t.Title.Trim()) is { Success: true } m && m.Groups["want"].Success && Num(m.Groups["have"].Value) >= Num(m.Groups["want"].Value);
        var open = o.Tasks.Where(t => !t.Done && !Counted(t)).ToList();
        if (open.Count == 0) return ObjectiveAct.None;
        bool All(Func<string, bool> f) => open.All(t => f(t.Title.Trim().ToLowerInvariant()));
        if (All(t => t is "refuel" or "open radial menu" or "refuel your vessel")) return ObjectiveAct.Refuel;
        if (All(t => t is "continue")) return ObjectiveAct.Acknowledge;
        if (All(t => t.Contains("hop") && t.Contains("cast"))) return ObjectiveAct.Hop;
        if (All(t => t.Contains("site") && t.Contains("cast"))) return ObjectiveAct.SiteCast;
        return ObjectiveAct.None;
    }

    public static bool Understood(OpenObjective o, WorldSnapshot w) =>
        ActOf(o) != ObjectiveAct.None || o.Tasks.Where(t => !t.Done).All(t => ModuleOf(t, w) is not null || GoalOf(o, t, w) is not null || t.Title.Contains("cast", StringComparison.OrdinalIgnoreCase));

    /// <summary><see cref="TierEngine.Evaluate"/> with the objectives in it.</summary>
    public static TierResult Evaluate(TierInput input, GameObjectives objectives)
    {
        var plain = TierEngine.Evaluate(input);
        if (objectives.Open.Count == 0) return plain;
        var w = input.World;
        var wishes = objectives.Open.SelectMany(o => o.Tasks).Where(t => !t.Done).Select(t => ModuleOf(t, w)).OfType<ModuleWish>().ToList();
        var goals = objectives.Open.SelectMany(o => o.Tasks.Where(t => !t.Done).Select(t => GoalOf(o, t, w))).OfType<GoalConfig>().DistinctBy(g => g.Id).ToList();
        var result = plain;
        if (wishes.Count > 0 || goals.Count > 0)
        {
            var tiers = input.Config.Tiers.Select(t => t.Id != plain.TierId ? t : t with { Blueprints = Merge(t.Blueprints, wishes), Stock = [.. t.Stock, .. goals.Where(g => t.Stock.All(s => s.Item != g.Item))] }).ToList();
            result = TierEngine.Evaluate(input with { Config = input.Config with { Tiers = tiers }, CurrentTierId = plain.TierId, ReturnTo = plain.ReturnTo, LossSince = plain.LossSince });
        }
        var lines = objectives.Open.SelectMany(o => o.Tasks.Select(t => new ConditionResult(new TierCondition("objective", new Dictionary<string, string> { ["key"] = o.Key }),
            t.Done ? Truth.True : Truth.False, $"Game objective \"{o.Title}\": {t.Title}")));
        return result with { Milestone = [.. result.Milestone, .. lines] };
    }

    private static IReadOnlyList<Blueprint> Merge(IReadOnlyList<Blueprint> all, List<ModuleWish> wishes)
    {
        if (wishes.Count == 0) return all;
        var ship = all.FirstOrDefault(b => b.Role == "ship") ?? new Blueprint("ship", [], []);
        var modules = ship.Modules.ToList();
        foreach (var x in wishes)
        {
            int i = modules.FindIndex(m => m.Item.TypeId is int id ? id == x.Item.TypeId : string.Equals(m.Item.Name, x.Item.Name, StringComparison.OrdinalIgnoreCase));
            if (i < 0) modules.Add(x); else if (modules[i].Count < x.Count) modules[i] = modules[i] with { Count = x.Count, Online = true };
        }
        return [.. all.Where(b => b.Role != "ship"), ship with { Modules = modules }];
    }
}
