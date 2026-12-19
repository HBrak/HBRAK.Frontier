namespace HBRAK.Frontier.Automation.World;

public interface ISnapshotBuilder
{
    Task<SnapshotResult> BuildAsync(CancellationToken ct);
}
