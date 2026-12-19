using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec10;

/// <summary>M1 change C3, part A: rock type to ore map, threats and quiet sites in the store, signal clusters and NPC threats in the scan.</summary>
public class C3Tests : IDisposable
{
    private readonly WorldRig rig = new();
    public void Dispose() => rig.Dispose();

    private FilePlacesStore NewStore(string? file = null) => new(file ?? rig.Dir.File("places.json"), rig.Time, new List<MiningPlace>());
    private async Task<Surroundings> Scan() => await rig.Drive(new SurroundingsScanner(rig.Client, rig.Time, rig.Log).ScanAsync(await rig.Snapshot(), default));
    private static GhostReply Reply(JsonNode n) => new(GhostOutcome.Ok, JsonSerializer.SerializeToElement(n), null, TimeSpan.Zero);

    // ---------------------------------------------------------------- the rock type -> ore map

    [Fact]
    public void C3_RecordRock_teaches_the_map_and_it_survives_a_restart()
    {
        var store = NewStore();
        Assert.Null(store.OreOfRock(40123));
        store.RecordRock(40123, 97948, 12);
        Assert.Equal(97948, store.OreOfRock(40123));
        Assert.Equal(97948, store.RockOres[40123]);
        Assert.Equal(97948, NewStore().OreOfRock(40123));
        Assert.Null(NewStore().OreOfRock(40124));
    }

    [Fact]
    public void C3_RecordRock_keeps_the_units_of_a_chunk_and_the_last_ore_wins()
    {
        var store = NewStore();
        Assert.Null(store.ChunkUnits(40123));
        store.RecordRock(40123, 97948, 12);
        Assert.Equal(12, store.ChunkUnits(40123));
        store.RecordRock(40123, 97948, 12);
        Assert.Single(store.RockOres, kv => kv.Key == 40123);
        Assert.Equal(12, NewStore().ChunkUnits(40123));
    }

    [Fact]
    public void C3_the_store_has_no_approval_field_even_with_the_new_records()
    {
        var store = NewStore();
        store.RecordRock(40123, 97948, 12);
        store.RecordThreatSpot(new ThreatSpot(30000001, new Vec3(1, 2, 3), 2, true, true, rig.Time.GetUtcNow()));
        store.RecordQuiet(30000001, new Vec3(4, 5, 6), true);
        Assert.DoesNotContain("approv", File.ReadAllText(rig.Dir.File("places.json")), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- threats and quiet sites

    [Fact]
    public void C3_RecordThreatSpot_is_kept_and_survives_a_restart()
    {
        var store = NewStore();
        var spot = new ThreatSpot(30000001, new Vec3(65000, 0, 0), 6, true, true, rig.Time.GetUtcNow());
        store.RecordThreatSpot(spot);
        var kept = Assert.Single(store.Threats);
        Assert.Equal(spot.Position, kept.Position);
        Assert.Equal(6, kept.Ships);
        Assert.True(kept.Attacked);
        var again = Assert.Single(NewStore().Threats);
        Assert.Equal(spot.Position, again.Position);
        Assert.True(again.Attacked);
        Assert.Equal(30000001, again.SolarSystemId);
    }

    [Fact]
    public void C3_a_threat_spot_carries_no_names_and_no_ids()
    {
        Assert.Equal(new[] { "Attacked", "LastSeen", "Npc", "Position", "Ships", "SolarSystemId" }, typeof(ThreatSpot).GetProperties().Select(p => p.Name).OrderBy(n => n));
        var store = NewStore();
        store.RecordThreatSpot(new ThreatSpot(30000001, new Vec3(1, 2, 3), 1, true, false, rig.Time.GetUtcNow()));
        var text = File.ReadAllText(rig.Dir.File("places.json"));
        Assert.DoesNotContain("ball", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name", text.Substring(text.IndexOf("hreat", StringComparison.OrdinalIgnoreCase)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void C3_RecordQuiet_records_and_withdraws_a_quiet_site_with_a_time()
    {
        var store = NewStore();
        store.RecordQuiet(30000001, new Vec3(10, 20, 30), true);
        var site = Assert.Single(store.QuietSites);
        Assert.True(site.Quiet);
        Assert.Equal(30000001, site.SolarSystemId);
        Assert.Equal(new Vec3(10, 20, 30), site.Position);
        Assert.Equal(rig.Time.GetUtcNow(), site.At);
        Assert.Single(NewStore().QuietSites, q => q.Quiet);
        rig.Time.Advance(TimeSpan.FromHours(1));
        store.RecordQuiet(30000001, new Vec3(10, 20, 30), false);                   // seen disturbed: no longer quiet
        Assert.DoesNotContain(store.QuietSites, q => q.Quiet && q.Position == new Vec3(10, 20, 30));
    }

    // ---------------------------------------------------------------- signals and NPC ships in a scan

    [Fact]
    public async Task C3_10_signals_become_clusters_centred_at_ship_plus_direction_times_distance()
    {
        rig.Ghost.Override("list_signatures", _ => Reply(new JsonObject
        {
            ["signatures"] = new JsonArray(
                new JsonObject { ["bars"] = new JsonObject { ["GR"] = 0.5 }, ["count"] = 40, ["direction"] = new JsonArray(1.0, 0.0, 0.0), ["distance"] = 30000.0, ["radius"] = 5000.0, ["scan_id"] = "11", ["title"] = "T1" },
                new JsonObject { ["bars"] = new JsonObject(), ["count"] = 27, ["direction"] = new JsonArray(0.0, 1.0, 0.0), ["distance"] = 100000.0, ["radius"] = 8000.0, ["scan_id"] = "12", ["title"] = "T2" })
        }));
        var s = await Scan();
        Assert.Equal(2, s.Signals.Count);
        var rich = s.Signals.Single(x => x.Count == 40);
        Assert.Equal(new Vec3(31000, 2000, 3000), rich.Centre);                     // the sample ship stands at (1000, 2000, 3000)
        Assert.Equal(5000, rich.RadiusM);
        Assert.Equal(30000, rich.DistanceM);
        Assert.Equal(new Vec3(1000, 102000, 3000), s.Signals.Single(x => x.Count == 27).Centre);
    }

    [Fact]
    public async Task C3_10_no_signatures_gives_no_clusters()
    {
        Assert.Empty((await Scan()).Signals);
    }

    [Fact]
    public async Task C3_11_every_npc_ship_becomes_a_threat_spot_at_the_position_get_direction_gives()
    {
        var p = rig.Ghost.World.ShipPosition;
        rig.Ghost.World.AddNpc(new Vec3(p.X + 65000, p.Y, p.Z));
        var s = await Scan();
        var t = Assert.Single(s.Threats);
        Assert.True(t.Npc);
        Assert.False(t.Attacked);
        Assert.Equal(1, t.Ships);
        Assert.Equal(p.X + 65000, t.Position.X, 1);
        Assert.Equal(p.Y, t.Position.Y, 1);
        Assert.Equal(30000001, t.SolarSystemId);
        Assert.Contains(rig.Ghost.Calls, c => c.Command == "get_direction");
    }

    [Fact]
    public async Task C3_11_an_attacking_npc_ship_gives_an_attacked_spot()
    {
        var p = rig.Ghost.World.ShipPosition;
        var npc = rig.Ghost.World.AddNpc(new Vec3(p.X + 5000, p.Y, p.Z));
        rig.Ghost.StartAttack(npc);
        Assert.Contains((await Scan()).Threats, t => t.Attacked);
    }

    [Fact]
    public async Task C3_11_two_npc_ships_standing_together_count_two_ships()
    {
        var p = rig.Ghost.World.ShipPosition;
        rig.Ghost.World.AddNpc(new Vec3(p.X + 65000, p.Y, p.Z));
        rig.Ghost.World.AddNpc(new Vec3(p.X + 65200, p.Y, p.Z));
        Assert.Equal(2, (await Scan()).Threats.Sum(t => t.Ships));
    }

    [Fact]
    public async Task C3_11_no_ships_gives_no_threats_and_a_refused_list_ships_gives_none_and_no_failure()
    {
        Assert.Empty((await Scan()).Threats);
        rig.Ghost.World.AddNpc(new Vec3(1, 1, 1));
        rig.Ghost.FailNext("list_ships", GhostOutcome.GameRefused, "refused_for_test");
        var s = await Scan();
        Assert.Empty(s.Threats);
        Assert.NotEmpty(s.Warnings!);
    }

    [Fact]
    public async Task C3_scanning_with_npc_ships_stays_read_only()
    {
        rig.Ghost.World.AddNpc(new Vec3(65000, 0, 0));
        await Scan();
        rig.AssertOnlyReads();
    }
}
