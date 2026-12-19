namespace HBRAK.Frontier.Automation.World;

/// <summary>What get_respawn_state says while there is no ship. Phase: death_screen, choosing_location, dying, none (or null when unreadable). Texts are player or game data, already stripped of control characters.</summary>
public sealed record RespawnState(string? Phase, string? Title, string? Cause, string? DiedAt, string? SolarSystemName, bool HasLocations);
