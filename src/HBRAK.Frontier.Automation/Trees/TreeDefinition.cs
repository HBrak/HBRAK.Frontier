namespace HBRAK.Frontier.Automation.Trees;

/// <summary>What the runner needs besides the plain file content: the resolved blocks and typed params.</summary>
internal sealed class NodeBinding
{
    public ConditionBlock? Condition { get; init; }
    public ActionBlock? Action { get; init; }
    public BlockArgs Args { get; init; } = BlockArgs.Empty;
    public int Times { get; init; } = 1;
    public TimeSpan Delay { get; init; }
    public TimeSpan Timeout { get; init; }
    public ConditionBlock? Until { get; init; }
    public BlockArgs UntilArgs { get; init; } = BlockArgs.Empty;
}

/// <summary>One node as written in the file. Equality ignores <see cref="Line"/>.</summary>
public sealed class NodeDefinition : IEquatable<NodeDefinition>
{
    public NodeDefinition(string id, string type, string? name = null, IReadOnlyDictionary<string, string>? parameters = null,
        IReadOnlyList<NodeDefinition>? children = null, string? comment = null, int line = 0)
    {
        Id = id;
        Type = type;
        Name = name;
        Params = parameters ?? new Dictionary<string, string>();
        Children = children ?? [];
        Comment = comment;
        Line = line;
    }

    public string Id { get; }
    public string Type { get; }
    public string? Name { get; }
    /// <summary>The params as written (text), in file order.</summary>
    public IReadOnlyDictionary<string, string> Params { get; }
    public IReadOnlyList<NodeDefinition> Children { get; }
    public string? Comment { get; }
    public int Line { get; }
    internal NodeBinding? Binding { get; init; }

    public bool Equals(NodeDefinition? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Id != other.Id || Type != other.Type || Name != other.Name || Comment != other.Comment) return false;
        if (Params.Count != other.Params.Count) return false;
        foreach (var kv in Params)
            if (!other.Params.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
        if (Children.Count != other.Children.Count) return false;
        for (int i = 0; i < Children.Count; i++)
            if (!Children[i].Equals(other.Children[i])) return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is NodeDefinition n && Equals(n);
    public override int GetHashCode() => HashCode.Combine(Id, Type, Name, Children.Count);
}

/// <summary>A loaded tree. <see cref="Layout"/> is the editor's free-form data (strings, lists, maps), kept as read.</summary>
public sealed class TreeDefinition : IEquatable<TreeDefinition>
{
    public TreeDefinition(string id, int version, NodeDefinition root, object? layout = null)
    {
        Id = id;
        Version = version;
        Root = root;
        Layout = layout;
    }

    public string Id { get; }
    public int Version { get; }
    public NodeDefinition Root { get; }
    public object? Layout { get; }

    public bool Equals(TreeDefinition? other) =>
        other is not null && Id == other.Id && Version == other.Version && Root.Equals(other.Root) && LayoutEquals(Layout, other.Layout);

    public override bool Equals(object? obj) => obj is TreeDefinition t && Equals(t);
    public override int GetHashCode() => HashCode.Combine(Id, Version, Root);

    internal static bool LayoutEquals(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is string sa) return b is string sb && sa == sb;
        if (a is IReadOnlyDictionary<string, object?> da)
        {
            if (b is not IReadOnlyDictionary<string, object?> db || da.Count != db.Count) return false;
            foreach (var kv in da)
                if (!db.TryGetValue(kv.Key, out var v) || !LayoutEquals(kv.Value, v)) return false;
            return true;
        }
        if (a is IReadOnlyList<object?> la)
        {
            if (b is not IReadOnlyList<object?> lb || la.Count != lb.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!LayoutEquals(la[i], lb[i])) return false;
            return true;
        }
        return a.Equals(b);
    }
}

public sealed record TreeLoadResult(TreeDefinition? Tree, IReadOnlyList<string> Errors);
