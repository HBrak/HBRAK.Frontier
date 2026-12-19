using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Flight;

/// <summary>A natural site of the map where a search can go on.</summary>
public sealed record ScoutSite(long Id, string Name, double Kelvin, double DistanceM);

public sealed record TravelResult(bool Arrived, string Code, string Message);

/// <summary>The only code that moves the ship; one movement at a time (spec 10 B).</summary>
public interface IPilot : IInterruptible
{
    /// <summary>Chooses fly, leap or hop, with the route check. Stops 30 km short of a destination never visited and looks first.</summary>
    Task<TravelResult> GoAsync(Vec3 point, double gapM, CommandIntent intent, CancellationToken ct);
    /// <summary>null = the best rock in reach.</summary>
    Task<TravelResult> GoToShadeAsync(long? ballId, CommandIntent intent, CancellationToken ct);
    /// <summary>Shade + shield.</summary>
    Task<TravelResult> ParkAsync(CancellationToken ct);
    /// <summary>Used by the supervisor (13) only: stops any movement, then leaps away in the current direction.</summary>
    Task<TravelResult> EscapeAsync(CancellationToken ct);
    Task<TravelResult> SlingshotAsync(CancellationToken ct);
    Task<TravelResult> CastToSiteAsync(long siteId, CancellationToken ct);
    /// <summary>Casts that landed in this run: hops to open space, and casts to a site.</summary>
    int HopsLanded => 0;
    int SiteCastsLanded => 0;
    /// <summary>Turns an idle ship so that the nose points away from <paramref name="danger"/>, then stands still. Does nothing (false) while any movement runs.</summary>
    Task<bool> LineUpAwayAsync(Vec3 danger, CancellationToken ct) => Task.FromResult(false);
    /// <summary>Reads only: the nearest sites in this system below 400 K (natural ones; visited ones first), at most three. For a hot place without shade.</summary>
    Task<IReadOnlyList<long>> FindCoolSitesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<long>>([]);
    /// <summary>Reads only: natural sites of this system below 450 K, at least a million km away, nearest first.</summary>
    Task<IReadOnlyList<ScoutSite>> FindScoutSitesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ScoutSite>>([]);
    /// <summary>Used by the supervisor (13) only: the cast to that site with Safety intent.</summary>
    Task<TravelResult> CastToCoolSiteAsync(long siteId, CancellationToken ct) => Task.FromResult(new TravelResult(false, "no_cast", "this pilot cannot cast"));
    /// <summary>At once, from any thread: deactivate_module on the Leap.</summary>
    void ReleaseLeap();
}
