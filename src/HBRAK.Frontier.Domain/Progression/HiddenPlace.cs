namespace HBRAK.Frontier.Domain.Progression;

/// <summary>
/// A point in empty space for the base (spec 21, goal 1). The star is the origin; sites and planets lie close to the plane y = 0, so a point high above or below it
/// is on no line between two of them. Pure; the result belongs in data/ only, never in messages or logs.
/// </summary>
public static class HiddenPlace
{
    /// <summary>Temperature in full sunlight times the root of the distance in million km; measured 3,930 in the first system (19 Dec 2026).</summary>
    public const double SunConstant = 3930;

    public static double SunlitK(Vec3 p, double sun = SunConstant) => sun / Math.Sqrt(Math.Max(1e-6, Math.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z) / 1e9));

    /// <summary>The random numbers decide the direction, so that nobody can compute the place from the rule.</summary>
    public static Vec3 Choose(Random random, double sun = SunConstant)
    {
        // very cool, so that the base is also the place to cool the ship (user, 2026-12-19). Not colder: that is farther out, and a cast lands less exactly there
        // (the game's own quotes: 173 km off at 1,000 million km = 124 K, 1,546 km off at 2,400 million km = 80 K)
        double kelvin = 125 + random.NextDouble() * 15;
        double r = Math.Pow(sun / kelvin, 2) * 1e9;
        double up = (50 + random.NextDouble() * 25) * Math.PI / 180, around = random.NextDouble() * 2 * Math.PI;
        double flat = r * Math.Cos(up), y = r * Math.Sin(up) * (random.Next(2) == 0 ? 1 : -1);
        return new Vec3(flat * Math.Cos(around), y, flat * Math.Sin(around));
    }
}
