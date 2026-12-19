namespace HBRAK.Frontier.Domain.Locating;

public sealed record PlaceRecord(string Id, int SolarSystemId, long? SiteId, string Kind, Vec3? Position, IReadOnlyDictionary<string, double> OresSeen,
    IReadOnlyDictionary<string, double> OresMined, double BeamSeconds /* yield = mined / seconds */, int ThreatCount, DateTimeOffset? LastThreat, DateTimeOffset LastSeen, DateTimeOffset? DepletedAt)
{
    /// <summary>C3: every rock type name seen here and how many, known ore or not. OresSeen holds only ores.</summary>
    public IReadOnlyDictionary<string, double> RocksSeen { get; init; } = new Dictionary<string, double>();
}
