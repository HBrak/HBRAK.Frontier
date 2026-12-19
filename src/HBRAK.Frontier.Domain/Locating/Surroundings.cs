namespace HBRAK.Frontier.Domain.Locating;

public sealed record Surroundings(DateTimeOffset At, int SolarSystemId, Vec3? ShipPosition, IReadOnlyList<SeenObject> Nearby, bool NearbyCut,
    IReadOnlyList<SeenObject> Sites /* from list_cast_targets */, IReadOnlyList<SeenObject> Markers, int UnresolvedSignatures, IReadOnlyDictionary<string, double> SystemComposition, double? BeamRangeM, bool? CanFly, IReadOnlyList<string>? Warnings = null)   // null = unknown because main power is off; CanCast is in the snapshot. Warnings: reads that gave no usable answer
{
    /// <summary>C3: clusters of list_signatures, centre = ship position + direction x distance.</summary>
    public IReadOnlyList<SignalCluster> Signals { get; init; } = [];

    /// <summary>C3: NPC ships seen from here (list_ships), grouped into spots. Also kept in the places store.</summary>
    public IReadOnlyList<ThreatSpot> Threats { get; init; } = [];
}
