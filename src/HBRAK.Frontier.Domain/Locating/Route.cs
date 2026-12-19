namespace HBRAK.Frontier.Domain.Locating;

public enum TravelMode { Fly, Leap, Hop, CastToSite, Blocked }

/// <summary>Pure route rules of spec 10 B: which way, where the shade is, and whether a line keeps clear of known threats.</summary>
public static class Route
{
    /// <summary>
    /// Up to MaxLocalFlightM Fly; up to HopAboveM Leap; beyond that Hop when casting and hopping are possible, else Leap up to MaxLeapM.
    /// Without a working Leap a hop is used instead when it is possible. The reason says why a way was chosen or why none exists.
    /// </summary>
    public static TravelMode Choose(double distanceM, WorldSnapshot w, AutomationConfig c, out string why)
    {
        var hop = c.Travel.AllowHop && w.CanCast == true;
        var leap = w.CanLeap == true;
        if (distanceM <= c.Travel.MaxLocalFlightM) { why = "within local flight range"; return TravelMode.Fly; }
        if (distanceM <= c.Travel.HopAboveM)
        {
            if (leap) { why = "Leap range"; return TravelMode.Leap; }
            if (hop) { why = "no Leap, hop instead"; return TravelMode.Hop; }
            why = w.CanLeap is null ? "movement unknown: main power is off" : $"beyond {c.Travel.MaxLocalFlightM:0} m and no Leap";
            return TravelMode.Blocked;
        }
        if (hop) { why = "beyond the Leap range, hop"; return TravelMode.Hop; }
        if (leap && distanceM <= c.Travel.MaxLeapM) { why = "no hop possible, long Leap"; return TravelMode.Leap; }
        why = leap ? $"beyond {c.Travel.MaxLeapM:0} m and no hop" : "no Leap and no hop";
        return TravelMode.Blocked;
    }

    /// <summary>Point on the far side of the rock from the star, <paramref name="gap"/> outside its surface.</summary>
    public static Vec3 ShadePoint(Vec3 rock, double rockRadius, Vec3 star, double gap)
    {
        var v = new Vec3(rock.X - star.X, rock.Y - star.Y, rock.Z - star.Z);
        var n = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        if (n < 1e-9) return rock;
        var k = (rockRadius + gap) / n;
        return new Vec3(rock.X + v.X * k, rock.Y + v.Y * k, rock.Z + v.Z * k);
    }

    /// <summary>True when the straight line from -> to stays clear of every NPC threat spot (the radius a spot blocks with, see <see cref="ThreatBlocking.RadiusOf"/>).</summary>
    public static bool IsClear(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance) =>
        threats.All(t => !t.Npc || DistanceToSegment(t.Position, from, to).Distance > ThreatBlocking.RadiusOf(t, clearance));

    /// <summary>Spec 23 A2: the line must also stay out of every mining.avoid circle of this system (a site entry has no area and never blocks a line).</summary>
    public static bool IsClear(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance, IReadOnlyList<AvoidArea> avoid, int solarSystemId) =>
        IsClear(from, to, threats, clearance)
        && avoid.All(a => a.Position is not { } c || (a.SolarSystemId is { } sys && sys != solarSystemId) || DistanceToSegment(c, from, to).Distance > a.RadiusM);

    /// <summary>One detour point that makes both legs clear, or null.</summary>
    public static Vec3? Detour(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance) => Detour(from, to, threats, clearance, [], 0);

    /// <summary>The same, also round the mining.avoid circles of this system (23 A2).</summary>
    public static Vec3? Detour(Vec3 from, Vec3 to, IReadOnlyList<ThreatSpot> threats, double clearance, IReadOnlyList<AvoidArea> avoid, int solarSystemId)
    {
        var circles = threats.Where(t => t.Npc).Select(t => (Centre: t.Position, Radius: ThreatBlocking.RadiusOf(t, clearance)))
            .Concat(avoid.Where(a => a.Position is not null && (a.SolarSystemId is not { } sys || sys == solarSystemId)).Select(a => (Centre: a.Position!.Value, Radius: a.RadiusM)));
        foreach (var t in circles.Where(c => DistanceToSegment(c.Centre, from, to).Distance <= c.Radius).OrderBy(c => DistanceToSegment(c.Centre, from, to).Distance))
        {
            var (_, near) = DistanceToSegment(t.Centre, from, to);
            var radius = t.Radius * 1.2;
            var away = new Vec3(near.X - t.Centre.X, near.Y - t.Centre.Y, near.Z - t.Centre.Z);
            var len = Math.Sqrt(away.X * away.X + away.Y * away.Y + away.Z * away.Z);
            if (len < 1e-6)
            {
                var d = new Vec3(to.X - from.X, to.Y - from.Y, to.Z - from.Z);
                away = Math.Abs(d.X) < Math.Abs(d.Y) ? new Vec3(0, -d.Z, d.Y) : new Vec3(-d.Z, 0, d.X);
                len = Math.Sqrt(away.X * away.X + away.Y * away.Y + away.Z * away.Z);
                if (len < 1e-6) return null;
            }
            var p = new Vec3(t.Centre.X + away.X / len * radius, t.Centre.Y + away.Y / len * radius, t.Centre.Z + away.Z / len * radius);
            if (IsClear(from, p, threats, clearance, avoid, solarSystemId) && IsClear(p, to, threats, clearance, avoid, solarSystemId)) return p;
        }
        return null;
    }

    private static (double Distance, Vec3 Nearest) DistanceToSegment(Vec3 p, Vec3 a, Vec3 b)
    {
        var ab = new Vec3(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
        var len2 = ab.X * ab.X + ab.Y * ab.Y + ab.Z * ab.Z;
        var t = len2 < 1e-9 ? 0 : Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y + (p.Z - a.Z) * ab.Z) / len2, 0, 1);
        var n = new Vec3(a.X + ab.X * t, a.Y + ab.Y * t, a.Z + ab.Z * t);
        return (ResourceLocator.Distance(p, n), n);
    }
}
