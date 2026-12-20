namespace HBRAK.Frontier.Automation.World;

public interface ISnapshotBuilder
{
    Task<SnapshotResult> BuildAsync(CancellationToken ct);
    /// <summary>The recipes of which the next snapshots read the stacks that are good enough.</summary>
    void SetPlanRecipes(IEnumerable<int> recipeIds) { }
    /// <summary>The ship was merged or cut: the next snapshot reads the sections anew.</summary>
    void ForgetSections() { }
}
