namespace HBRAK.Frontier.Domain.Locating;

/// <summary>A place worth a look when an ore is wanted and no source is known (spec 23 C1): a signal cluster, a rock of unknown type or a cast-target site.</summary>
public sealed record Lead(string Id, int SolarSystemId, Vec3 Position, string Kind /* cluster | rock | site */, int Count, double? TemperatureK, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

/// <summary>One look at a lead. Safe = the look found nothing against going in; Attacked = it involved an attack.</summary>
public sealed record LeadVisit(string LeadId, DateTimeOffset At, bool Safe, bool Attacked);

/// <summary>Where the ship last rested safely (the home of last resort, spec 23 A6).</summary>
public sealed record RestSpot(int SolarSystemId, Vec3 Position, DateTimeOffset At);

/// <summary>The growing search rings around home (spec 23 C2). Distances in metres.</summary>
public static class Rings
{
    /// <summary>200 km, 1,000 km, 1 million km, 5 million km, 20 million km, then the whole system.</summary>
    public static readonly IReadOnlyList<double> Limits = [200_000, 1_000_000, 1e9, 5e9, 2e10, double.PositiveInfinity];

    public static int Count => Limits.Count;

    /// <summary>Index of the smallest ring that holds the distance.</summary>
    public static int RingOf(double distanceFromHomeM)
    {
        for (var i = 0; i < Limits.Count; i++) if (distanceFromHomeM <= Limits[i]) return i;
        return Limits.Count - 1;
    }
}
