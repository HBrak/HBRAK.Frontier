using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.World;

public sealed record SnapshotResult(WorldSnapshot? Snapshot, SnapshotFailure? Failure);
