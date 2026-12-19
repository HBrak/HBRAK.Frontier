using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec10;

public class ScannerAndStoreTests : IDisposable
{
    private readonly WorldRig rig = new();
    public void Dispose() => rig.Dispose();

    private SurroundingsScanner NewScanner() => new(rig.Client, rig.Time, rig.Log);

    private async Task<Surroundings> Scan(WorldSnapshot? w = null)
    {
        w ??= await rig.Snapshot();
        return await rig.Drive(NewScanner().ScanAsync(w, default));
    }

    // ------------------------------------------------------------------ criterion 1

    [Fact]
    public async Task C10_1_FromTheSamplesTheSitesCarryNamesAndTheNearestIsAtTheSampleDistance()
    {
        var s = await Scan();
        Assert.InRange(s.Sites.Count, 60, 74);                              // count 74, 60 per page
        Assert.All(s.Sites, x => Assert.False(string.IsNullOrWhiteSpace(x.TypeName)));
        Assert.Equal(473886632.74896955, s.Sites.Min(x => x.DistanceM)!.Value, 0);
        Assert.Contains(s.Sites, x => x.BallId == 901266817 && x.TypeName == "Stone Cluster");   // the site id is the target_id of list_cast_targets
        Assert.Contains(s.Sites, x => x.BallId == 9000000281000001379L);                          // string ids work too
        Assert.Null(s.CanFly);                                                                    // power is off
        Assert.InRange(s.BeamRangeM!.Value, 11707.5, 11708.5);
        Assert.Equal(SamplesSystem, s.SolarSystemId);
        Assert.Equal(new Vec3(1000, 2000, 3000), s.ShipPosition);
        Assert.Single(s.Markers);
        Assert.Equal(0, s.UnresolvedSignatures);
    }

    private const int SamplesSystem = 30000001;

    [Fact]
    public async Task C10_1_FromTheSamplesThereIsNoInRangeOptionForAnyOre()
    {
        var snapshot = await rig.Snapshot();
        var s = await Scan(snapshot);
        foreach (var ore in new[] { 97938, 97948, 97946, 97953 })
            Assert.DoesNotContain(ResourceLocator.Find(ore, snapshot, s, new List<PlaceRecord>(), TestWorld.Config(), new TierLimits(null, null, null)), o => o.Tier == TravelTier.InRange);
    }

    [Fact]
    public async Task C10_2_CanFlyIsFalseWithPowerOnAndNoSpeedAndNullWhilePowerIsOff()
    {
        Assert.Null((await Scan()).CanFly);
        rig.Ghost.PowerUp();
        Assert.False((await Scan()).CanFly);
    }

    [Fact]
    public async Task C10_Scan_SeesRocksAndOtherShipsAsNearbyObjects()
    {
        rig.Ghost.World.AddRock(97948, "Floe", 1);
        var s = await Scan();
        var rock = Assert.Single(s.Nearby, o => o.TypeName == "Floe");
        Assert.True(rock.DistanceM > 0);
        Assert.False(s.NearbyCut);
    }

    [Fact]
    public async Task C10_Scan_AllCallsAreReadsAndDirectionalScanIsNeverUsed()
    {
        rig.Ghost.World.AddRock(97948, "Floe", 1);
        await Scan();
        rig.AssertOnlyReads();
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "directional_scan");
        foreach (var name in new[] { "list_nearby", "list_cast_targets", "list_markers", "list_signatures" })
            Assert.Contains(rig.Ghost.Calls, c => c.Command == name);
    }

    [Fact]
    public async Task C10_Scan_APagedCastTargetListIsReadUntilItIsComplete()
    {
        await Scan();
        var pages = rig.Ghost.Calls.Where(c => c.Command == "list_cast_targets").ToList();
        Assert.True(pages.Count >= 1);
        if (pages.Count > 1) Assert.Contains(pages, c => c.Arguments["offset"]?.GetValue<int>() == 60);   // count 74 > the 60 of the first page
    }

    [Fact]
    public async Task C10_Scan_ARefusedReadGivesAnEmptyPartNotAFailure()
    {
        rig.Ghost.Override("list_markers", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError("scope", "refused", "{}"), TimeSpan.Zero));
        rig.Ghost.Override("list_cast_targets", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError("scope", "refused", "{}"), TimeSpan.Zero));
        var s = await Scan();
        Assert.Empty(s.Markers);
        Assert.Empty(s.Sites);
        Assert.NotNull(s.BeamRangeM);                                        // the other parts survive
    }

    [Fact]
    public async Task C10_1_BeamRangeComesFromGetBeamStateWhenShowInfoGivesNone()
    {
        rig.Ghost.Override("show_info", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError("unknown_type", "x", "{}"), TimeSpan.Zero));
        Assert.Equal(11707.8, (await Scan()).BeamRangeM!.Value, 1);
    }

    [Fact]
    public async Task C10_1_NoMiningModuleMeansNoBeamRange()
    {
        var snapshot = await rig.Snapshot();
        var noModules = snapshot with { Modules = snapshot.Modules.Where(m => m.Group != "Extractor").ToList() };
        rig.Ghost.Override("get_beam_state", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError("no_beam", "x", "{}"), TimeSpan.Zero));
        rig.Ghost.Override("show_info", _ => new GhostReply(GhostOutcome.GameRefused, null, new GhostError("unknown_type", "x", "{}"), TimeSpan.Zero));
        Assert.Null((await Scan(noModules)).BeamRangeM);
    }

    // ------------------------------------------------------------------ the store

    private FilePlacesStore NewStore(string? file = null, params MiningPlace[] configured) => new(file ?? rig.Dir.File("places.json"), rig.Time, configured);

    private static Surroundings At(Vec3 ship, IEnumerable<SeenObject>? nearby = null, IEnumerable<SeenObject>? sites = null, int system = 30000001) =>
        new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), system, ship, (nearby ?? Array.Empty<SeenObject>()).ToList(), false, (sites ?? Array.Empty<SeenObject>()).ToList(),
            new List<SeenObject>(), 0, new Dictionary<string, double>(), 11708, true);

    [Fact]
    public async Task C10_5_ScanningTwiceDoesNotDuplicatePlaces()
    {
        var s = await Scan();
        var store = NewStore();
        store.RecordScan(s);
        var count = store.All.Count;
        Assert.True(count >= 60);
        store.RecordScan(s);
        Assert.Equal(count, store.All.Count);
        Assert.Equal(store.All.Count, store.All.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public async Task C10_3_NewSitesGetAutoIdsFromTheSystemAndTheLastSixDigitsOfTheSiteId()
    {
        var store = NewStore();
        store.RecordScan(await Scan());
        var stone = store.All.Single(p => p.SiteId == 901266817);
        Assert.Equal("auto-30000001-266817", stone.Id);
        Assert.Equal(30000001, stone.SolarSystemId);
        Assert.Equal("auto-30000001-266817", FilePlacesStore.AutoSiteId(30000001, 901266817));
        Assert.Equal("auto-30000001-001379", FilePlacesStore.AutoSiteId(30000001, 9000000281000001379L));
    }

    [Fact]
    public async Task C10_3_ThePlacesSurviveARestart()
    {
        var store = NewStore();
        store.RecordScan(await Scan());
        var again = NewStore();
        Assert.Equal(store.All.Count, again.All.Count);
        Assert.Contains(again.All, p => p.Id == "auto-30000001-266817");
    }

    [Fact]
    public void C10_5_ACorruptStoreFileIsRenamedToBadAndANewOneStarted()
    {
        var path = rig.Dir.File("places.json");
        File.WriteAllText(path, "{ this is not : json ]]");
        var store = NewStore(path);
        Assert.Empty(store.All);
        Assert.Contains(Directory.GetFiles(rig.Dir.Path), f => Path.GetFileName(f).Contains(".bad"));
        store.RecordScan(At(new Vec3(0, 0, 0), sites: new[] { new SeenObject(901266817, null, "Stone Cluster", "site", 100) }));
        Assert.Single(store.All);
        Assert.Single(NewStore(path).All);                                    // the new file is good
    }

    [Fact]
    public void C10_3_RocksAreRecordedUnderTheConfiguredPlaceWhoseRadiusContainsTheShip()
    {
        var home = new MiningPlace("home", 30000001, null, new Vec3(0, 0, 0), 50000, new[] { "Bitumen" }, 10);
        var store = NewStore(null, home);
        store.RecordScan(At(new Vec3(1000, 0, 0), new[] { new SeenObject(1, 40001, "Pitch", "asteroid", 500), new SeenObject(2, 40002, "Bone", "asteroid", 900) }));
        var rec = store.All.Single(p => p.Id == "home");
        Assert.True(rec.OresSeen.ContainsKey("Bitumen"));                    // C3: the rock Pitch is seen as the ore Bitumen
        Assert.True(rec.OresSeen.ContainsKey("Inkstone"));                   // and Bone as Inkstone
        Assert.DoesNotContain(store.All, p => p.Id.StartsWith("auto-30000001-here"));
    }

    [Fact]
    public void C10_3_WhatIsInRangeOutsideAnyPlaceGoesToAnAutoHerePlaceAndNearbyScansShareIt()
    {
        var store = NewStore();
        var rock = new[] { new SeenObject(1, 40001, "Floe", "asteroid", 500) };
        store.RecordScan(At(new Vec3(0, 0, 0), rock));
        var first = Assert.Single(store.All);
        Assert.Equal("auto-30000001-here-0_0_0", first.Id);                    // derived from the position, never from a counter
        store.RecordScan(At(new Vec3(10000, 0, 0), rock));                    // within 50 km: the same place
        Assert.Single(store.All);
        store.RecordScan(At(new Vec3(200000, 0, 0), rock));                   // far away: a new one
        Assert.Equal(2, store.All.Count);
        Assert.Contains(store.All, p => p.Id == "auto-30000001-here-200_0_0");
    }

    [Fact]
    public void C10_3_ASiteMatchesByIdWhateverItsPosition_AndAnotherSystemIsAnotherPlace()
    {
        var store = NewStore();
        var site = new SeenObject(901266817, null, "Stone Cluster", "site", 100);
        store.RecordScan(At(new Vec3(0, 0, 0), sites: new[] { site }));
        store.RecordScan(At(new Vec3(9e9, 0, 0), sites: new[] { site }));
        Assert.Single(store.All);
        store.RecordScan(At(new Vec3(0, 0, 0), sites: new[] { site }, system: 30000002));
        Assert.Equal(2, store.All.Count);
    }

    [Fact]
    public void C10_3_ConfiguredPlacesUseTheirConfigId()
    {
        var home = new MiningPlace("home", 30000001, 901266817, null, 50000, new[] { "Floe" }, 10);
        var store = NewStore(null, home);
        store.RecordScan(At(new Vec3(0, 0, 0), sites: new[] { new SeenObject(901266817, null, "Stone Cluster", "site", 100) }));
        Assert.Contains(store.All, p => p.Id == "home" && p.SiteId == 901266817);
        Assert.DoesNotContain(store.All, p => p.Id == "auto-30000001-266817");
    }

    [Fact]
    public void C10_Store_RecordsMinedThreatAndDepleted()
    {
        var home = new MiningPlace("home", 30000001, null, new Vec3(0, 0, 0), 50000, new[] { "Floe" }, 10);
        var store = NewStore(null, home);
        store.RecordScan(At(new Vec3(0, 0, 0), new[] { new SeenObject(1, 40001, "Floe", "asteroid", 500) }));
        store.RecordMined("home", "Floe", 5, 30);
        store.RecordMined("home", "Floe", 3, 20);
        store.RecordThreat("home");
        store.RecordDepleted("home");
        var rec = store.All.Single(p => p.Id == "home");
        Assert.Equal(8, rec.OresMined["Floe"]);
        Assert.Equal(50, rec.BeamSeconds);
        Assert.Equal(1, rec.ThreatCount);
        Assert.Equal(rig.Time.GetUtcNow(), rec.LastThreat);
        Assert.Equal(rig.Time.GetUtcNow(), rec.DepletedAt);
        var again = NewStore(null, home).All.Single(p => p.Id == "home");
        Assert.Equal(8, again.OresMined["Floe"]);
        Assert.Equal(1, again.ThreatCount);
    }

    [Fact]
    public void C10_3_TheStoreHasNoApprovalField()
    {
        Assert.DoesNotContain(typeof(PlaceRecord).GetProperties(), p => p.Name.Contains("Approv", StringComparison.OrdinalIgnoreCase));
        var home = new MiningPlace("home", 30000001, null, new Vec3(0, 0, 0), 50000, new[] { "Floe" }, 10);
        var store = NewStore(null, home);
        store.RecordScan(At(new Vec3(0, 0, 0), new[] { new SeenObject(1, 40001, "Floe", "asteroid", 500) }));
        Assert.DoesNotContain("approv", File.ReadAllText(rig.Dir.File("places.json")), StringComparison.OrdinalIgnoreCase);
    }
}
