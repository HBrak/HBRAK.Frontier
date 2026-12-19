namespace HBRAK.Frontier.Domain.Locating;

/// <summary>A place in open space noted as quiet (no ships, no threats) or as not quiet, for the base (21).</summary>
public sealed record QuietSite(int SolarSystemId, Vec3 Position, bool Quiet, DateTimeOffset At);
