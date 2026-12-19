namespace HBRAK.Frontier.Domain.Locating;

/// <summary>When does a stored threat spot keep the ship away from a point? (10, rule 11.) Pure.</summary>
public static class ThreatBlocking
{
    public const double SingleShipRadiusM = 5_000;
    public static readonly TimeSpan Memory = TimeSpan.FromHours(24);

    public static double RadiusOf(ThreatSpot t, double clearanceM)
    {
        if (t.Attacked) return clearanceM;
        return t.Ships >= 2 ? clearanceM : SingleShipRadiusM;
    }

    /// <summary>NPC spots, and any spot where the ship was attacked (also by a player), count for 24 h after they were last seen.</summary>
    public static bool IsLive(ThreatSpot t, DateTimeOffset now) => (t.Npc || t.Attacked) && now - t.LastSeen < Memory;

    public static bool Blocks(ThreatSpot t, Vec3 point, DateTimeOffset now, double clearanceM) =>
        IsLive(t, now) && ResourceLocator.Distance(t.Position, point) <= RadiusOf(t, clearanceM);

    public static ThreatSpot? Nearest(IReadOnlyList<ThreatSpot> threats, int solarSystemId, Vec3 point, DateTimeOffset now, double clearanceM) =>
        threats.Where(t => t.SolarSystemId == solarSystemId && Blocks(t, point, now, clearanceM)).OrderBy(t => ResourceLocator.Distance(t.Position, point)).FirstOrDefault();
}
