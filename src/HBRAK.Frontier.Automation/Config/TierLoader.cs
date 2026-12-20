using System.Globalization;
using YamlDotNet.RepresentationModel;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Config;

/// <summary>Reads one tier file (spec 17 format).</summary>
internal static class TierLoader
{
    private static readonly string[] TierKeys = ["version", "id", "title", "enter", "stock", "blueprints", "limits", "milestone", "keep", "help", "errands"];
    private static readonly string[] Roles = ["ship", "base"];
    private static readonly string[] CheckRoles = ["ship", "base", "any"];
    internal static readonly string[] ErrandNames = ["dock_supply", "loot_container", "cut_debris", "slingshot", "scout", "return_to_base"];
    private static readonly string[] ErrandKeys = ["name", "optional", "done_when", "pieces"];
    private static readonly string[] ModuleKeys = ["item", "count", "online", "link_to", "charge", "in", "parts"];
    private static readonly string[] PartKeys = ["item", "count"];
    private static readonly string[] SectionKeys = ["item", "count", "for", "girders", "plates"];
    private static readonly string[] BlueprintKeys = ["modules", "sections"];
    private static readonly string[] LimitKeys = ["recipes", "ores", "places"];
    private static readonly string[] ItemKeys = ["name", "type_id"];

    private static readonly Dictionary<string, string[]> Checks = new(StringComparer.Ordinal)
    {
        ["powered"] = [],
        ["module_fitted"] = ["item", "group", "count", "role"],
        ["module_online"] = ["item", "group", "count", "role"],
        ["can_leap"] = [],
        ["source_known"] = ["any_of"],
        ["quiet_site"] = [],
        ["facility"] = ["item"],
        ["can_mine"] = [],
        ["can_fly"] = [],
        ["can_cast"] = [],
        ["left_start"] = [],
        ["cargo_capacity"] = ["at_least"],
        ["sections"] = ["at_least", "item", "role"],
        ["assembly"] = ["role", "complete"],
        ["stock"] = ["item", "at_least", "measure"],
    };

    internal sealed record Parsed(TierConfig Tier, List<ConfigLoader.GoalEntry> Goals, int IdLine, int MilestoneLine, string FileName, IssueSink Sink);

    internal static Parsed? Read(string yaml, IssueSink sink, ISet<string> placeIds, bool checkPlaces)
    {
        var root = ConfigLoader.LoadRoot(yaml, sink);
        if (root == null) return null;
        var top = MapReader.Open(root, "", sink, TierKeys);
        if (top == null) return null;

        long? version = top.Long("version", required: true);
        if (version.HasValue && version.Value != 1) top.Error("version", $"version must be 1 (it is {version.Value.ToString(CultureInfo.InvariantCulture)})");
        string? id = top.Str("id", required: true);
        if (id != null && !ConfigLoader.IdPattern.IsMatch(id))
        {
            top.Error("id", $"tier id '{id}' must be 1-32 characters of a-z, 0-9 and '-'");
        }
        string title = top.Str("title") ?? id ?? "";
        string help = top.Str("help") ?? "";

        var enter = ReadConditions(top, "enter", false, sink);

        var goals = new List<ConfigLoader.GoalEntry>();
        var stock = new List<GoalConfig>();
        var seq = top.Seq("stock");
        if (seq != null)
            for (int i = 0; i < seq.Children.Count; i++)
            {
                var m = MapReader.Open(seq.Children[i], $"stock[{i}]", sink, ["id", "item", "measure", "minimum", "target", "priority"]);
                if (m == null) continue;
                var e = ConfigLoader.ReadGoal(m, false);
                if (e != null) { goals.Add(e); stock.Add(e.Goal); }
            }
        ConfigLoader.CheckGoalList(goals, sink, "this tier");

        var blueprints = ReadBlueprints(top, sink);
        var limits = ReadLimits(top, sink, placeIds, checkPlaces);
        var errands = ReadErrands(top, sink);

        int milestoneLine = top.Has("milestone") ? top.LineOf("milestone") : 0;
        var milestone = ReadConditions(top, "milestone", false, sink);
        if (!top.Has("keep"))
            sink.Error("keep", top.Line, "a tier needs a 'keep' list: the checks that must stay true while this tier or a later one is active");
        var keep = ReadConditions(top, "keep", true, sink);

        var tier = new TierConfig(id ?? "", title, enter, stock, blueprints, limits, milestone, keep, help) { Errands = errands };
        return new Parsed(tier, goals, top.Has("id") ? top.LineOf("id") : top.Line, milestoneLine, "", sink);
    }

    // ------------------------------------------------------------------ conditions

    private static List<TierCondition> ReadConditions(MapReader top, string key, bool inKeep, IssueSink sink)
    {
        var res = new List<TierCondition>();
        var seq = top.Seq(key);
        if (seq == null) return res;
        for (int i = 0; i < seq.Children.Count; i++)
        {
            string path = $"{top.P(key)}[{i}]";
            var node = seq.Children[i];
            if (node is not YamlMappingNode mapNode)
            {
                sink.Error(path, node.Start.Ln(), "must be a mapping like { check: powered }");
                continue;
            }
            string? checkName = null;
            foreach (var kv in mapNode.Children)
                if (kv.Key is YamlScalarNode ks && ks.Value == "check" && kv.Value is YamlScalarNode vs) checkName = vs.Value;
            if (checkName == null)
            {
                sink.Error(path, node.Start.Ln(), "missing required key 'check'");
                continue;
            }
            if (!Checks.TryGetValue(checkName, out var argKeys))
            {
                var close = Suggest.Closest(checkName, Checks.Keys, 1);
                sink.Error(path + ".check", node.Start.Ln(), close.Count > 0
                    ? $"unknown check '{checkName}'. Did you mean '{close[0]}'?"
                    : $"unknown check '{checkName}'. Known checks: {string.Join(", ", Checks.Keys)}.");
                continue;
            }
            var m = MapReader.Open(mapNode, path, sink, ["check", .. argKeys]);
            if (m == null) continue;
            if (inKeep && checkName == "stock")
            {
                m.Error("check", "the 'stock' check is not allowed in keep: stock dips and recovers, it is not a capability");
                continue;
            }
            if (inKeep && checkName is "source_known" or "quiet_site")
            {
                m.Error("check", $"the '{checkName}' check is not allowed in keep: it is knowledge about the world, not a capability, and losing it must never move the tier back");
                continue;
            }
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            bool ok = true;
            foreach (string a in argKeys)
            {
                if (!m.Has(a)) continue;
                if (a == "item")
                {
                    var item = ReadItem(m, "item", sink);
                    if (item == null) { ok = false; continue; }
                    args["item"] = item.Name;
                    if (item.TypeId.HasValue) args["type_id"] = item.TypeId.Value.ToString(CultureInfo.InvariantCulture);
                }
                else if (a == "count") { var v = m.Int("count", min: 1, max: 100); if (v.HasValue) args[a] = v.Value.ToString(CultureInfo.InvariantCulture); else ok = false; }
                else if (a == "at_least") { var v = m.Number("at_least", min: 0); if (v.HasValue) args[a] = Num.F(v.Value); else ok = false; }
                else if (a == "complete") { var v = m.Bool("complete"); if (v.HasValue) args[a] = v.Value ? "true" : "false"; else ok = false; }
                else if (a == "role")
                {
                    string? v = m.Str("role");
                    var known = checkName is "module_fitted" or "module_online" or "sections" ? CheckRoles : Roles;
                    if (v != null && Array.IndexOf(known, v) < 0) { m.Error("role", $"unknown role '{v}'. Known roles: {string.Join(", ", known)}."); ok = false; }
                    else if (v != null) args[a] = v;
                    else ok = false;
                }
                else if (a == "any_of")
                {
                    string? names = ReadNameList(m, "any_of");
                    if (names != null) args[a] = names; else ok = false;
                }
                else if (a == "measure")
                {
                    string? v = m.Str("measure");
                    if (v == "cargo" || v == "tank_and_cargo") args[a] = v;
                    else { m.Error("measure", "measure must be 'cargo' or 'tank_and_cargo'"); ok = false; }
                }
                else
                {
                    string? v = m.Str(a);
                    if (v != null) args[a] = v.Trim(); else ok = false;
                }
            }
            if (!RequireArgs(checkName, args, m)) ok = false;
            if (ok) res.Add(new TierCondition(checkName, args));
        }
        return res;
    }

    private static bool RequireArgs(string check, Dictionary<string, string> args, MapReader m)
    {
        bool Need(params string[] keys)
        {
            foreach (string k in keys) if (!args.ContainsKey(k)) { m.Error("check", $"check '{check}' needs '{k}'"); return false; }
            return true;
        }
        switch (check)
        {
            case "module_fitted":
            case "module_online":
                if (!args.ContainsKey("item") && !args.ContainsKey("group")) { m.Error("check", $"check '{check}' needs 'item' or 'group'"); return false; }
                return true;
            case "facility": return Need("item");
            case "cargo_capacity": return Need("at_least");
            case "sections": return Need("at_least");
            case "assembly": return Need("role");
            case "source_known": return Need("any_of");
            case "stock": return Need("item", "at_least");
            default: return true;
        }
    }

    // ------------------------------------------------------------------ errands

    /// <summary>Names of ores or items as a list; kept in one condition argument, separated by '|' (the evaluator also accepts ',' ';' and new lines).</summary>
    private static string? ReadNameList(MapReader m, string key)
    {
        var node = m.Get(key);
        var names = new List<string>();
        if (node is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value)) names.Add(s.Value.Trim());
        else if (node is YamlSequenceNode q)
        {
            foreach (var c in q.Children)
            {
                if (c is YamlScalarNode cs && !string.IsNullOrWhiteSpace(cs.Value)) names.Add(cs.Value.Trim());
                else { m.Error(key, "every entry must be a name"); return null; }
            }
        }
        else { m.Error(key, "must be a list of names like [Bitumen, Floe]"); return null; }
        if (names.Count == 0) { m.Error(key, "needs at least one name"); return null; }
        return string.Join('|', names);
    }

    private static List<ErrandWish> ReadErrands(MapReader top, IssueSink sink)
    {
        var res = new List<ErrandWish>();
        var seq = top.Seq("errands");
        if (seq == null) return res;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < seq.Children.Count; i++)
        {
            string path = $"errands[{i}]";
            var m = MapReader.Open(seq.Children[i], path, sink, ErrandKeys);
            if (m == null) continue;
            bool ok = true;
            string? name = m.Str("name", required: true);
            if (name == null) ok = false;
            else if (Array.IndexOf(ErrandNames, name) < 0)
            {
                var close = Suggest.Closest(name, ErrandNames, 1);
                m.Error("name", close.Count > 0
                    ? $"unknown errand '{name}'. Did you mean '{close[0]}'?"
                    : $"unknown errand '{name}'. Known errands: {string.Join(", ", ErrandNames)}.");
                ok = false;
            }
            else if (!seen.Add(name)) { m.Error("name", $"errand '{name}' is listed twice in this tier"); ok = false; }
            bool optional = m.Bool("optional") ?? false;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            if (m.Has("pieces"))
            {
                int? pieces = m.Int("pieces", min: 1, max: 1000);
                if (name != null && name != "cut_debris") { m.Error("pieces", "'pieces' belongs to the errand cut_debris only"); ok = false; }
                else if (pieces.HasValue) args["pieces"] = pieces.Value.ToString(CultureInfo.InvariantCulture);
                else ok = false;
            }
            if (!m.Has("done_when")) { m.Error("done_when", "an errand needs a 'done_when' list with at least one check"); ok = false; }
            var done = ReadConditions(m, "done_when", false, sink);
            if (m.Has("done_when") && done.Count == 0) { m.Error("done_when", "needs at least one known check"); ok = false; }
            if (ok && name != null) res.Add(new ErrandWish(name, args, done, optional));
        }
        return res;
    }

    // ------------------------------------------------------------------ items, blueprints, limits

    private static ItemRef? ReadItem(MapReader m, string key, IssueSink sink)
    {
        var node = m.Get(key);
        if (node is YamlScalarNode s && s.Value != null)
        {
            string name = s.Value.Trim();
            if (name.Length == 0) { m.Error(key, "item must not be empty"); return null; }
            int? tid = name.All(char.IsAsciiDigit) && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : null;
            return new ItemRef(name, tid);
        }
        if (node is YamlMappingNode)
        {
            var im = MapReader.Open(node, m.P(key), sink, ItemKeys);
            if (im == null) return null;
            string? name = im.Str("name", required: true);
            int? tid = im.Int("type_id", min: 0);
            if (name == null || name.Trim().Length == 0) return null;
            return new ItemRef(name.Trim(), tid);
        }
        m.Error(key, "item must be a name or { name: ..., type_id: ... }");
        return null;
    }

    private static Dictionary<int, double> ReadParts(MapReader m, IssueSink sink)
    {
        var parts = new Dictionary<int, double>();
        if (m.Has("parts") && !m.Has("in")) m.Error("parts", "parts are for a module that the base makes: it needs 'in' as well");
        if (m.Seq("parts") is { } seq)
            foreach (var node in seq.Children)
                if (MapReader.Open(node, m.P("parts"), sink, PartKeys) is { } p)
                {
                    if (ReadItem(p, "item", sink) is not { TypeId: int type } || p.Number("count", required: true, min: 0, minExclusive: true) is not { } count) p.Error("item", "a part needs a type_id and a count");
                    else parts[type] = count;
                }
        return parts;
    }

    private static List<Blueprint> ReadBlueprints(MapReader top, IssueSink sink)
    {
        var res = new List<Blueprint>();
        var bm = top.Map("blueprints", Roles);
        if (bm == null) return res;
        foreach (string role in Roles)
        {
            var rm = bm.Map(role, BlueprintKeys);
            if (rm == null) continue;
            var modules = new List<ModuleWish>();
            var mseq = rm.Seq("modules");
            if (mseq != null)
                for (int i = 0; i < mseq.Children.Count; i++)
                {
                    var m = MapReader.Open(mseq.Children[i], $"blueprints.{role}.modules[{i}]", sink, ModuleKeys);
                    if (m == null) continue;
                    ItemRef? item = m.Has("item") ? ReadItem(m, "item", sink) : null;
                    if (!m.Has("item")) m.Error("item", "missing required key 'item'");
                    int count = m.Int("count", min: 1, max: 100) ?? 1;
                    bool online = m.Bool("online") ?? false;
                    var links = new List<ItemRef>();
                    var lseq = m.Seq("link_to");
                    if (lseq != null)
                        foreach (var ln in lseq.Children)
                        {
                            if (ln is YamlScalarNode ls && !string.IsNullOrWhiteSpace(ls.Value)) links.Add(new ItemRef(ls.Value.Trim(), null));
                            else if (ln is YamlMappingNode)
                            {
                                var lm = MapReader.Open(ln, m.P("link_to"), sink, ItemKeys);
                                string? n = lm?.Str("name", required: true);
                                if (n != null) links.Add(new ItemRef(n.Trim(), lm!.Int("type_id", min: 0)));
                            }
                            else m.Error("link_to", "every entry must be an item name");
                        }
                    string? charge = null;
                    if (m.Has("charge") && !MapReader.IsNull(m.Get("charge"))) charge = m.Str("charge")?.Trim();
                    if (item != null) modules.Add(new ModuleWish(item, count, links, online, charge) { In = m.Has("in") ? ReadItem(m, "in", sink) : null, Parts = ReadParts(m, sink) });
                }
            var sections = new List<SectionWish>();
            var sseq = rm.Seq("sections");
            if (sseq != null)
                for (int i = 0; i < sseq.Children.Count; i++)
                {
                    var m = MapReader.Open(sseq.Children[i], $"blueprints.{role}.sections[{i}]", sink, SectionKeys);
                    if (m == null) continue;
                    ItemRef? item = m.Has("item") ? ReadItem(m, "item", sink) : null;
                    if (!m.Has("item")) m.Error("item", "missing required key 'item'");
                    int count = m.Int("count", min: 1, max: 100) ?? 1;
                    if (item != null) sections.Add(new SectionWish(item, count) 
                    {
                        ForBase = m.Str("for") == "base",
                        Parts = new[] { (Type: 99446, Count: m.Int("girders", min: 1, max: 10_000)), (Type: 98214, Count: m.Int("plates", min: 1, max: 100_000)) }
                            .Where(p => p.Count is not null).ToDictionary(p => p.Type, p => (double)p.Count!.Value),
                    });
                }
            res.Add(new Blueprint(role, modules, sections));
        }
        return res;
    }

    private static TierLimits ReadLimits(MapReader top, IssueSink sink, ISet<string> placeIds, bool checkPlaces)
    {
        var lm = top.Map("limits", LimitKeys);
        if (lm == null) return new TierLimits(null, null, null);
        IReadOnlySet<string>? One(string key)
        {
            if (!lm.Has(key)) return null;
            var n = lm.Get(key);
            if (n is YamlScalarNode s && s.Value == "all") return null;
            if (n is YamlSequenceNode q)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in q.Children)
                {
                    if (c is YamlScalarNode cs && !string.IsNullOrWhiteSpace(cs.Value))
                    {
                        string v = cs.Value.Trim();
                        if (key == "places" && checkPlaces && !placeIds.Contains(v))
                        {
                            var close = Suggest.Closest(v, placeIds, 1);
                            sink.Error($"limits.places", c.Start.Ln(), close.Count > 0
                                ? $"limits.places names unknown place '{v}'. Did you mean '{close[0]}'?"
                                : $"limits.places names unknown place '{v}'. Places are listed under mining.places in automation.yaml.");
                        }
                        set.Add(v);
                    }
                    else sink.Error($"limits.{key}", c.Start.Ln(), "every entry must be a name");
                }
                return set;
            }
            lm.Error(key, "must be 'all' or a list of names");
            return null;
        }
        return new TierLimits(One("recipes"), One("ores"), One("places"));
    }

    // ------------------------------------------------------------------ cross checks

    internal static void CrossCheck(List<Parsed> parsed, List<IssueSink> sinks, IssueSink main, List<ConfigLoader.GoalEntry> upkeep, List<string> fileNames)
    {
        _ = sinks;
        _ = fileNames;
        // tier ids
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in parsed)
        {
            string id = p.Tier.Id;
            if (id.Length == 0) continue;
            if (ids.TryGetValue(id, out string? other))
                p.Sink.Error("id", p.IdLine, $"tier id '{id}' is also used by another tier file ({other})");
            else ids[id] = p.Sink.Describe();
        }
        // milestone on the last tier
        if (parsed.Count > 0)
        {
            var last = parsed[^1];
            if (last.Tier.Milestone.Count > 0)
                last.Sink.Error("milestone", last.MilestoneLine, "the last tier cannot have a milestone: there is no tier after it");
        }
        // from_tier
        var known = parsed.Select(p => p.Tier.Id).Where(x => x.Length > 0).ToList();
        foreach (var e in upkeep)
        {
            if (e.FromTier == null) continue;
            if (!known.Contains(e.FromTier, StringComparer.Ordinal))
            {
                var close = Suggest.Closest(e.FromTier, known, 1);
                main.Error(e.Path + ".from_tier", e.FromTierLine, close.Count > 0
                    ? $"unknown from_tier '{e.FromTier}'. Did you mean '{close[0]}'?"
                    : $"unknown from_tier '{e.FromTier}'. Tier ids: {string.Join(", ", known)}.");
            }
        }
        // goal ids unique over upkeep and all tiers
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in upkeep)
        {
            if (seen.TryGetValue(e.Goal.Id, out string? w)) main.Error(e.Path + ".id", e.Line, $"goal id '{e.Goal.Id}' is already used in {w}");
            else seen[e.Goal.Id] = "upkeep";
        }
        foreach (var p in parsed)
            foreach (var e in p.Goals)
            {
                if (seen.TryGetValue(e.Goal.Id, out string? w)) p.Sink.Error(e.Path + ".id", e.Line, $"goal id '{e.Goal.Id}' is already used in {w}");
                else seen[e.Goal.Id] = p.Sink.Describe();
            }
    }
}
