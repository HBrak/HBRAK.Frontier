namespace HBRAK.Frontier.Automation.Trees;

/// <summary>Ticks one tree. <see cref="Tick"/> is synchronous and never blocks; slow work lives in tasks owned by action nodes.</summary>
public sealed class TreeRunner
{
    private readonly object _gate = new();
    private readonly Node _root;
    private Task? _halt;

    public TreeRunner(TreeDefinition tree, TreeContext ctx)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(ctx);
        _root = NodeFactory.Build(tree.Root, new TreeRuntime(tree.Id, ctx));
    }

    /// <summary>One step. A finished tree starts over on the next call. While a halt is under way this does nothing and says Running.</summary>
    public NodeStatus Tick()
    {
        lock (_gate)
        {
            if (_halt is { IsCompleted: false }) return NodeStatus.Running;
            try { return _root.Tick(); }
            catch { return NodeStatus.Failure; }
        }
    }

    /// <summary>Cancels running actions (waiting at most 10 s for them), then runs the pending <c>always_after</c> clean-ups (each at most 15 s). Safe at any time and twice.</summary>
    public Task HaltAsync()
    {
        lock (_gate)
        {
            if (_halt is { IsCompleted: false }) return _halt;
            return _halt = _root.HaltAsync();
        }
    }
}
