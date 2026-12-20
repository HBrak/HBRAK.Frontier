using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>The hidden place of the base. A Section is attached only there (user, 2026-12-19): it may leave the ship unable to cast.</summary>
public sealed class HomeSpot(IGhostClient client, IPilot? pilot, ISnapshotBuilder snapshots, IAssetBook assets)
{
    private const double NearM = 60_000, TripFuelKg = 260;

    /// <summary>Null = the ship is at the place and nobody is near. Anything not known is a no.</summary>
    public async Task<JobReport?> ReachAsync(string needId, CancellationToken ct)
    {
        static JobReport No(string code, string text) => JobReport.Of(JobOutcome.Blocked, code, text);
        var w = (await snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot;
        if (w?.Ship.Position is not { } here) return No("no_snapshot", "the position is not known");
        if (assets.Base(w.Ship.SolarSystemId)?.Position is not { } at) return No("no_base", "a new section is attached only at the base place, and none is known in this system");
        if (Away(here, at) > NearM)
        {
            if (pilot is null) return No("no_pilot", "the ship is not at the base place");
            if ((w.Vitals.Fuel ?? 0) < TripFuelKg) return No("fuel", $"the way to the base place and back needs {TripFuelKg} kg in the tank");
            var go = await pilot.GoAsync(at, 20_000, new CommandIntent(IntentKind.Travel, "to the base place", needId), ct).ConfigureAwait(false);
            if (!go.Arrived) return No(go.Code, "the base place was not reached: " + go.Message);
            if ((await snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot?.Ship.Position is not { } now || Away(now, at) > NearM) return No("not_there", "the ship is not at the base place");
        }
        var ships = await client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        return ships.Outcome != GhostOutcome.Ok || JobJson.Arr(ships.Result, "ships").Count > 0 ? No("somebody_near", "another ship is near the base place: the section waits") : null;
    }

    private static double Away(Vec3 a, Vec3 b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));
}
