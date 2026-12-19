namespace HBRAK.Frontier.Domain.Locating;

public sealed record SourceOption(string PlaceId, bool Approved, string Ore, TravelTier Tier, double? DistanceM, string Evidence /* mined | seen | configured */, IReadOnlyList<string> Blockers);
