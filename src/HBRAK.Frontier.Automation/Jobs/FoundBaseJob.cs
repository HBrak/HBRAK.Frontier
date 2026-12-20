using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Takes the finished base section to a hidden place and detaches it there (spec 21, way A). The detach itself is asked by the command policy, every time.
/// The place is kept in data/ only and never named in a message.</summary>
public sealed class FoundBaseJob(IGhostClient client, IPilot pilot, ISnapshotBuilder snapshots, IAssetBook assets, TimeProvider time, string placeFile, Random? random = null) : INeedHandler
{
    private const double NearM = 60_000, MaxK = 170, TripFuelKg = 260;
    private static readonly TimeSpan AskAgain = TimeSpan.FromHours(12);
    private DateTimeOffset _saidNo = DateTimeOffset.MinValue;

    private sealed record Place(int System, double X, double Y, double Z);

    public bool CanHandle(BuildNeed need) => need.Kind == NeedKind.FoundAssembly && need.Id == TierEngine.FoundBaseId;
    public bool IsFlyingJob(BuildNeed need) => true;

    private Place? Load(int system)
    {
        try { return File.Exists(placeFile) && JsonSerializer.Deserialize<Place>(File.ReadAllText(placeFile)) is { } p && p.System == system ? p : null; }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    public async Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        if (time.GetUtcNow() - _saidNo < AskAgain) return JobReport.Of(JobOutcome.Blocked, "denied", "the base waits for your yes to detach it");
        if (need.TypeId is not int type) return JobReport.Of(JobOutcome.Refused, "unknown_section", "the type of the base section is not known");
        var snap = await snapshots.BuildAsync(ct).ConfigureAwait(false);
        if (snap.Snapshot is not { } w || w.Ship.Position is not { } here) return JobReport.Of(JobOutcome.Blocked, "no_snapshot", "the position is not known");

        if (Load(w.Ship.SolarSystemId) is not { } place)
        {
            var p = HiddenPlace.Choose(random ?? Random.Shared);
            place = new Place(w.Ship.SolarSystemId, p.X, p.Y, p.Z);
            File.WriteAllText(placeFile, JsonSerializer.Serialize(place));
        }
        var to = new Vec3(place.X, place.Y, place.Z);
        double Away(Vec3 a) => Math.Sqrt(Math.Pow(a.X - to.X, 2) + Math.Pow(a.Y - to.Y, 2) + Math.Pow(a.Z - to.Z, 2));
        if (Away(here) > NearM)
        {
            if ((w.Vitals.Fuel ?? 0) < TripFuelKg) return JobReport.Of(JobOutcome.Blocked, "fuel", $"the way to the hidden place and back needs {TripFuelKg} kg in the tank");
            var go = await pilot.GoAsync(to, 20_000, new CommandIntent(IntentKind.Travel, "to the place for the base", need.Id), ct).ConfigureAwait(false);
            if (!go.Arrived) return JobReport.Of(JobOutcome.Blocked, go.Code, "the hidden place was not reached: " + go.Message);
        }

        var heat = await client.ReadAsync("get_temperature", null, ct).ConfigureAwait(false);
        var ships = await client.ReadAsync("list_ships", null, ct).ConfigureAwait(false);
        if (heat.Outcome != GhostOutcome.Ok || ships.Outcome != GhostOutcome.Ok) return JobReport.Of(JobOutcome.Blocked, "read_failed", "the hidden place could not be checked");
        if (JobJson.Num(heat.Result, "external") is not { } k || k > MaxK || JobJson.Arr(ships.Result, "ships").Count > 0)
        {
            File.Delete(placeFile);
            return JobReport.Of(JobOutcome.Blocked, "bad_place", "the place is too warm or somebody is there; another one is chosen");
        }

        var list = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        var rows = JobJson.Arr(list.Result, "sections");
        var mine = rows.FirstOrDefault(s => JobJson.Int(s, "type_id") == type);
        if (mine.ValueKind != JsonValueKind.Object || JobJson.Id(mine, "section_id") is not { } part) return JobReport.Of(JobOutcome.Blocked, "no_section", "the base section is not on the ship");
        var modules = w.Modules.Where(m => m.Placement?.SectionId == part).ToList();
        var problem = await BasePart.DetachAsync(client, rows, new HashSet<long> { part }, $"detach the base here, at its hidden place, with {modules.Count} modules: {string.Join(", ", modules.Select(m => m.Name))}", need.Id, null, ct).ConfigureAwait(false);
        if (problem?.Code == "denied") _saidNo = time.GetUtcNow();
        if (problem is not null) return problem;

        for (int i = 0; i < 20; i++)
        {
            var now = await client.ReadAsync("list_sections", null, CancellationToken.None).ConfigureAwait(false);
            if (now.Outcome == GhostOutcome.Ok && JobJson.Arr(now.Result, "sections") is { Count: > 0 } left && left.All(s => JobJson.Id(s, "section_id") != part))
            {
                var at = (await snapshots.BuildAsync(CancellationToken.None).ConfigureAwait(false)).Snapshot?.Ship.Position ?? to;
                assets.Record(new RememberedAssembly("base", part, w.Ship.SolarSystemId, at, modules, w.Sections.Where(s => s.SectionId == part).ToList(), [], time.GetUtcNow()) { Status = AssetStatus.Confirmed });
                return JobReport.Of(JobOutcome.Done, "founded", "the base stands at its hidden place");
            }
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
        }
        return JobReport.Of(JobOutcome.Unknown, "not_seen", "the detach was sent, but the section still shows on the ship");
    }
}
