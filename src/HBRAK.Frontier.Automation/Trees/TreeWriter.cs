using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace HBRAK.Frontier.Automation.Trees;

/// <summary>Writes a <see cref="TreeDefinition"/> back as a behaviour file (what an editor saves).</summary>
public static class TreeWriter
{
    public static string ToYaml(TreeDefinition tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var top = new YamlMappingNode
        {
            { "version", Plain(tree.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)) },
            { "id", Text(tree.Id) },
            { "root", Node(tree.Root) },
        };
        if (tree.Layout != null) top.Add("layout", Data(tree.Layout));

        var stream = new YamlStream(new YamlDocument(top));
        using var sw = new StringWriter();
        stream.Save(sw, assignAnchors: false);
        var lines = sw.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[0] == "---") lines.RemoveAt(0);
        while (lines.Count > 0 && (lines[^1].Length == 0 || lines[^1] == "...")) lines.RemoveAt(lines.Count - 1);
        return string.Join("\n", lines) + "\n";
    }

    private static YamlNode Node(NodeDefinition n)
    {
        var m = new YamlMappingNode { { "id", Text(n.Id) }, { "type", Text(n.Type) } };
        if (n.Name != null) m.Add("name", Text(n.Name));
        if (n.Comment != null) m.Add("comment", Text(n.Comment));
        if (n.Params.Count > 0)
        {
            var p = new YamlMappingNode();
            foreach (var kv in n.Params) p.Add(Text(kv.Key), Text(kv.Value));
            m.Add("params", p);
        }
        if (n.Children.Count > 0) m.Add("children", new YamlSequenceNode(n.Children.Select(Node)));
        return m;
    }

    private static YamlNode Data(object? v)
    {
        switch (v)
        {
            case null: return Plain("~");
            case string s: return Text(s);
            case IReadOnlyDictionary<string, object?> d:
                var m = new YamlMappingNode();
                foreach (var kv in d) m.Add(Text(kv.Key), Data(kv.Value));
                return m;
            case IReadOnlyList<object?> l:
                return new YamlSequenceNode(l.Select(Data));
            default:
                return Text(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "");
        }
    }

    private static YamlScalarNode Plain(string s) => new(s);

    /// <summary>A string that must read back as a string: quoted when plain text would read as null.</summary>
    private static YamlScalarNode Text(string s)
    {
        var n = new YamlScalarNode(s);
        if (s.Length == 0 || s is "~" or "null" or "Null" or "NULL") n.Style = ScalarStyle.DoubleQuoted;
        return n;
    }
}
