using System.Globalization;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Config;

/// <summary>Checks names in the config against what the live snapshot knows.</summary>
public static class ConfigResolver
{
    public static IReadOnlyList<ConfigIssue> Check(AutomationConfig config, WorldSnapshot world)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(world);
        var issues = new List<ConfigIssue>();
        ConfigLoader.LineTable.TryGetValue(config, out var lines);
        int Line(string path) => lines?.Get(path) ?? 0;

        var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var fold = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in world.TypeNames.OrderBy(k => k.Key))
        {
            Add(exact, kv.Value, kv.Key);
            Add(fold, kv.Value, kv.Key);
        }
        var allNames = world.TypeNames.Values.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        // Returns true when the name is known and unique.
        void Resolve(string item, string path, bool mustBeKnown, bool asWarning = false)
        {
            item = item.Trim();
            if (item.Length > 0 && item.All(char.IsAsciiDigit))
            {
                if (int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && world.TypeNames.ContainsKey(id)) return;
                if (mustBeKnown) issues.Add(new ConfigIssue(!asWarning, path, Line(path), $"type id {item} is not known to the game data seen so far"));
                return;
            }
            if (exact.TryGetValue(item, out var l1))
            {
                if (l1.Count > 1) issues.Add(Ambiguous(path, item, l1));
                return;
            }
            if (fold.TryGetValue(item, out var l2))
            {
                if (l2.Count > 1) issues.Add(Ambiguous(path, item, l2));
                return;
            }
            if (!mustBeKnown) return;     // "not visible yet": information only, see spec 17
            var close = Suggest.Closest(item, allNames, 3);
            string msg = close.Count > 0
                ? $"unknown item '{item}'. Did you mean {string.Join(" or ", close.Select(c => "'" + c + "'"))}?"
                : $"unknown item '{item}': no recipe, cargo or module seen so far has that name";
            issues.Add(new ConfigIssue(!asWarning, path, Line(path), msg));
        }

        ConfigIssue Ambiguous(string path, string item, List<int> ids)
            => new(true, path, Line(path), $"'{item}' matches several type ids ({string.Join(", ", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)))}): use the id instead");

        for (int i = 0; i < config.Upkeep.Count; i++)
        {
            var u = config.Upkeep[i];
            Resolve(u.Goal.Item, $"upkeep[{i}].item", u.FromTier == null);
        }
        for (int i = 0; i < config.Reserves.Count; i++)
            Resolve(config.Reserves[i].Item, $"reserves[{i}].item", true);
        for (int i = 0; i < config.Mining.Places.Count; i++)
        {
            var p = config.Mining.Places[i];
            for (int j = 0; j < p.Ores.Count; j++)
                Resolve(p.Ores[j], $"mining.places[{i}].ores[{j}]", true, asWarning: true);   // a pasted place may name a rock not seen yet
            if (p.SolarSystemId != world.Ship.SolarSystemId)
                issues.Add(new ConfigIssue(false, $"mining.places[{i}]", Line($"mining.places[{i}]"),
                    $"place '{p.Id}' is in another solar system ({p.SolarSystemId.ToString(CultureInfo.InvariantCulture)}): out of scope in v1"));
        }
        foreach (var t in config.Tiers)
        {
            foreach (var g in t.Stock) Resolve(g.Item, $"{t.Id}.stock.{g.Id}", false);
            foreach (var bp in t.Blueprints)
            {
                foreach (var m in bp.Modules) if (m.Item.TypeId == null) Resolve(m.Item.Name, $"{t.Id}.blueprints.{bp.Role}.modules", false);
                foreach (var s in bp.Sections) if (s.Item.TypeId == null) Resolve(s.Item.Name, $"{t.Id}.blueprints.{bp.Role}.sections", false);
            }
        }
        return issues;
    }

    private static void Add(Dictionary<string, List<int>> d, string name, int id)
    {
        if (!d.TryGetValue(name, out var l)) d[name] = l = new List<int>();
        if (!l.Contains(id)) l.Add(id);
    }
}
