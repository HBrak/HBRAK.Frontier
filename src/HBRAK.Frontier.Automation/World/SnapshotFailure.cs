namespace HBRAK.Frontier.Automation.World;

/// <summary>Respawn is set for code no_ship when get_respawn_state could be read.</summary>
public sealed record SnapshotFailure(string Code, string Message, bool IsDrift, RespawnState? Respawn = null);
