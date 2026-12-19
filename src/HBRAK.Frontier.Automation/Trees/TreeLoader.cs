using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;
using HBRAK.Frontier.Automation.Config;

namespace HBRAK.Frontier.Automation.Trees;

/// <summary>Reads one behaviour file (spec 12 format) and checks it against the registered blocks.</summary>
public static class TreeLoader
{
    private static readonly string[] TopKeys = ["version", "id", "root", "layout"];
    private static readonly string[] NodeKeys = ["id", "type", "name", "params", "children", "comment"];
    private static readonly Regex IdPattern = new("^[a-z0-9-]+$", RegexOptions.CultureInvariant);

    internal sealed record TypeSpec(int MinChildren, int MaxChildren, bool Leaf, ParamSpec[] Params);

    private static readonly ParamSpec Delay = new("delay", ParamType.Duration, false, TimeSpan.Zero, "Wait between rounds.");

    internal static readonly Dictionary<string, TypeSpec> Types = new(StringComparer.Ordinal)
    {
        ["sequence"] = new(1, int.MaxValue, false, []),
        ["guarded_sequence"] = new(2, int.MaxValue, false, []),
        ["selector"] = new(1, int.MaxValue, false, []),
        ["invert"] = new(1, 1, false, []),
        ["retry"] = new(1, 1, false, [new ParamSpec("times", ParamType.Integer, true, null, "Attempts in total."), Delay]),
        ["repeat_until"] = new(1, 1, false, [new ParamSpec("condition", ParamType.Text, true, null, "Condition name that ends the loop."), Delay]),
        ["timeout"] = new(1, 1, false, [new ParamSpec("seconds", ParamType.Duration, true, null, "Time limit.")]),
        ["always_after"] = new(2, 2, false, []),
        ["condition"] = new(0, 0, true, []),
        ["action"] = new(0, 0, true, []),
    };

    private sealed class State(IssueSink sink, TreeBlocks blocks)
    {
        public IssueSink Sink { get; } = sink;
        public TreeBlocks Blocks { get; } = blocks;
        public Dictionary<string, int> SeenIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Labels { get; } = new(StringComparer.Ordinal);
    }

    public static TreeLoadResult Load(string yaml, string source, ITreeBlocks blocks)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(blocks);
        if (blocks is not TreeBlocks registry) throw new ArgumentException("Load needs the TreeBlocks registry", nameof(blocks));
        var sink = new IssueSink("");
        var st = new State(sink, registry);
        TreeDefinition? tree = null;

        var root = ConfigLoader.LoadRoot(yaml, sink);
        var top = root == null ? null : MapReader.Open(root, "", sink, TopKeys);
        if (top != null)
        {
            long? version = top.Long("version", required: true);
            if (version.HasValue && version.Value != 1) top.Error("version", $"version must be 1 (it is {version.Value.ToString(CultureInfo.InvariantCulture)})");
            string? id = top.Str("id", required: true);
            if (id != null && !IdPattern.IsMatch(id)) top.Error("id", $"tree id '{id}' must consist of a-z, 0-9 and '-'");
            object? layout = top.Has("layout") ? ToObject(top.Get("layout")) : null;
            NodeDefinition? rootDef = null;
            if (top.Has("root")) rootDef = ReadNode(top.Get("root")!, "@root", st);
            else top.Seq("root", required: true);   // reports the missing key (unless it is a typo already reported)
            if (!sink.HasError && id != null && rootDef != null) tree = new TreeDefinition(id, 1, rootDef, layout);
        }

        var errors = sink.All.Where(i => i.IsError).Select(i => Format(i, source, st.Labels)).ToList();
        if (errors.Count > 0) tree = null;
        return new TreeLoadResult(tree, errors);
    }

    private static string Format(ConfigIssue issue, string source, HashSet<string> labels)
    {
        string head = $"{source}, line {issue.Line.ToString(CultureInfo.InvariantCulture)}";
        string p = issue.Path;
        if (p.Length == 0) return $"{head}: {issue.Message}";
        if (p[0] is '#' or '@')
        {
            string? best = null;
            foreach (string l in labels)
                if ((p == l || p.StartsWith(l + ".", StringComparison.Ordinal)) && (best == null || l.Length > best.Length)) best = l;
            if (best != null)
            {
                string rest = p.Length > best.Length ? $" ({p[(best.Length + 1)..]})" : "";
                string who = best[0] == '#' ? $"node '{best[1..]}'" : $"node at {best[1..]}";
                return $"{head}: {who}{rest}: {issue.Message}";
            }
        }
        return $"{head}: {p}: {issue.Message}";
    }

    // ------------------------------------------------------------------ nodes

    private static NodeDefinition? ReadNode(YamlNode yn, string structural, State st)
    {
        var sink = st.Sink;
        if (yn is not YamlMappingNode map)
        {
            st.Labels.Add(structural);
            sink.Error(structural, yn.Start.Ln(), "a node must be a mapping (id, type, ...)");
            return null;
        }
        string? idRaw = null;
        foreach (var kv in map.Children)
            if (kv.Key is YamlScalarNode ks && ks.Value == "id" && kv.Value is YamlScalarNode vs) idRaw = vs.Value;
        string label = idRaw != null && IdPattern.IsMatch(idRaw) ? "#" + idRaw : structural;
        st.Labels.Add(label);

        var m = MapReader.Open(map, label, sink, NodeKeys);
        if (m == null) return null;
        string? id = m.Str("id", required: true);
        if (id != null)
        {
            if (!IdPattern.IsMatch(id)) m.Error("id", $"node id '{id}' must consist of a-z, 0-9 and '-'");
            else if (st.SeenIds.TryGetValue(id, out int first)) m.Error("id", $"node id '{id}' is used twice (first on line {first.ToString(CultureInfo.InvariantCulture)})");
            else st.SeenIds[id] = m.LineOf("id");
        }

        string? type = m.Str("type", required: true);
        TypeSpec? spec = null;
        if (type != null && !Types.TryGetValue(type, out spec))
        {
            var close = Suggest.Closest(type, Types.Keys, 1);
            m.Error("type", close.Count > 0 ? $"unknown node type '{type}'. Did you mean '{close[0]}'?" : $"unknown node type '{type}'. Known types: {string.Join(", ", Types.Keys)}.");
        }
        string? comment = m.Str("comment");

        // name and block
        string? name = m.Str("name", required: spec is { Leaf: true });
        if (name != null && spec is { Leaf: false })
        {
            m.Error("name", "'name' is only used by condition and action nodes");
            name = null;
        }
        ConditionBlock? cond = null;
        ActionBlock? act = null;
        if (spec is { Leaf: true } && name != null)
        {
            if (type == "condition")
            {
                cond = st.Blocks.FindCondition(name);
                if (cond == null) m.Error("name", Unknown("condition", name, st.Blocks.ConditionNames()));
            }
            else
            {
                act = st.Blocks.FindAction(name);
                if (act == null) m.Error("name", Unknown("action", name, st.Blocks.ActionNames()));
            }
        }

        // params
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        NodeBinding? binding = null;
        ParamSpec[]? pspecs = spec == null ? null : spec.Leaf ? (cond?.Params ?? act?.Params) : spec.Params;
        if (pspecs != null) binding = ReadParams(m, pspecs, raw, st, cond, act, type!);

        // children
        var kids = new List<NodeDefinition>();
        if (spec is { Leaf: true })
        {
            var cs = m.Get("children");
            if (m.Has("children") && !MapReader.IsNull(cs) && !(cs is YamlSequenceNode { Children.Count: 0 }))
                m.Error("children", "condition and action nodes cannot have children");
        }
        else
        {
            var seq = m.Seq("children");
            int count = seq?.Children.Count ?? 0;
            if (seq != null)
                for (int i = 0; i < seq.Children.Count; i++)
                {
                    var kid = ReadNode(seq.Children[i], $"{label}.children[{i.ToString(CultureInfo.InvariantCulture)}]", st);
                    if (kid != null) kids.Add(kid);
                }
            if (spec != null && (count < spec.MinChildren || count > spec.MaxChildren))
            {
                string need = spec.MinChildren == spec.MaxChildren ? $"exactly {spec.MinChildren}" : $"at least {spec.MinChildren}";
                string noun = spec.MinChildren == 1 ? "child" : "children";
                m.Error("children", $"node type '{type}' needs {need} {noun} (it has {count})");
            }
        }

        if (id == null || type == null) return null;
        return new NodeDefinition(id, type, name, raw, kids, comment, m.Line) { Binding = binding };
    }

    private static string Unknown(string kind, string name, IReadOnlyList<string> known)
    {
        var close = Suggest.Closest(name, known, 1);
        if (close.Count > 0) return $"unknown {kind} '{name}'. Did you mean '{close[0]}'?";
        return known.Count == 0 ? $"unknown {kind} '{name}': no {kind}s are registered." : $"unknown {kind} '{name}'. Known {kind}s: {string.Join(", ", known.Order(StringComparer.Ordinal))}.";
    }

    private static NodeBinding ReadParams(MapReader m, ParamSpec[] specs, Dictionary<string, string> raw, State st, ConditionBlock? cond, ActionBlock? act, string type)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        MapReader? pm = null;
        if (specs.Length == 0)
        {
            var pn = m.Get("params");
            if (m.Has("params") && !MapReader.IsNull(pn) && !(pn is YamlMappingNode { Children.Count: 0 }))
                m.Error("params", "this node takes no params");
        }
        else pm = m.Map("params", specs.Select(s => s.Name).ToArray());

        void Fail(string key, string msg)
        {
            if (pm != null && pm.Has(key)) pm.Error(key, msg); else m.Error("params", msg);
        }

        foreach (var s in specs)
        {
            if (pm == null || !pm.Has(s.Name))
            {
                if (s.Required)
                {
                    if (pm != null) pm.Str(s.Name, required: true);   // reports "missing required key" unless a typo was already reported
                    else m.Error("params", $"missing required param '{s.Name}'");
                }
                else if (s.Default != null) values[s.Name] = s.Default;
                continue;
            }
            object? v = null;
            string? text = (pm.Get(s.Name) as YamlScalarNode)?.Value;
            switch (s.Type)
            {
                case ParamType.Text: v = pm.Str(s.Name); text = v as string; break;
                case ParamType.Number: v = pm.Number(s.Name); break;
                case ParamType.Integer: v = pm.Long(s.Name); break;
                case ParamType.Boolean: v = pm.Bool(s.Name); break;
                default:
                    string? d = pm.Str(s.Name);
                    if (d != null)
                    {
                        if (DurationText.TryParse(d, out var ts)) v = ts;
                        else pm.Error(s.Name, $"must be a duration: seconds or text like 30s, 2m, 1h (it is '{d}')");
                    }
                    break;
            }
            if (v != null && text != null)
            {
                values[s.Name] = v;
                raw[s.Name] = text;
            }
        }

        int times = 1;
        TimeSpan delay = default, timeout = default;
        ConditionBlock? until = null;
        BlockArgs untilArgs = BlockArgs.Empty;
        if (type == "retry")
        {
            if (values.TryGetValue("times", out var t))
            {
                long n = (long)t!;
                if (n < 1) Fail("times", $"must be at least 1 (it is {n.ToString(CultureInfo.InvariantCulture)})");
                else if (n > 1_000_000) Fail("times", "is too large");
                else times = (int)n;
            }
        }
        if (type is "retry" or "repeat_until" && values.TryGetValue("delay", out var dl)) delay = (TimeSpan)dl!;
        if (type == "timeout" && values.TryGetValue("seconds", out var sec))
        {
            timeout = (TimeSpan)sec!;
            if (timeout <= TimeSpan.Zero) Fail("seconds", "must be greater than 0");
        }
        if (type == "repeat_until" && values.TryGetValue("condition", out var cn))
        {
            string cname = (string)cn!;
            until = st.Blocks.FindCondition(cname);
            if (until == null) Fail("condition", Unknown("condition", cname, st.Blocks.ConditionNames()));
            else
            {
                var need = until.Params.FirstOrDefault(p => p.Required && p.Default == null);
                if (need != null) Fail("condition", $"condition '{cname}' needs param '{need.Name}'; repeat_until can only use conditions without required params");
                else untilArgs = DefaultArgs(until.Params);
            }
        }

        return new NodeBinding
        {
            Condition = cond,
            Action = act,
            Args = new BlockArgs(values),
            Times = times,
            Delay = delay,
            Timeout = timeout,
            Until = until,
            UntilArgs = untilArgs,
        };
    }

    private static BlockArgs DefaultArgs(ParamSpec[] specs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var s in specs)
            if (s.Default != null) d[s.Name] = s.Default;
        return new BlockArgs(d);
    }

    // ------------------------------------------------------------------ layout

    /// <summary>Plain data from a YAML node: string, null, list or map (same shapes <see cref="TreeWriter"/> writes).</summary>
    internal static object? ToObject(YamlNode? node)
    {
        switch (node)
        {
            case YamlMappingNode map:
                var d = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var kv in map.Children)
                    d[(kv.Key as YamlScalarNode)?.Value ?? ""] = ToObject(kv.Value);
                return d;
            case YamlSequenceNode seq:
                return seq.Children.Select(ToObject).ToList();
            case YamlScalarNode:
                return MapReader.IsNull(node) ? null : ((YamlScalarNode)node).Value;
            default:
                return null;
        }
    }
}
