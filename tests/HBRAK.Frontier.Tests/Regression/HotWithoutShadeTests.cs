using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Found with the real game on 2026-12-19: 471 K sunlight in empty space, nothing to shade behind.</summary>
public class HotWithoutShadeTests
{
    private const long Cool = 901266820;

    private static GhostReply Reply(JsonNode n) => new(GhostOutcome.Ok, JsonDocument.Parse(n.ToJsonString()).RootElement.Clone(), null, TimeSpan.Zero);

    private static SafetyRig Rig(bool coolSite)
    {
        var r = new SafetyRig();
        r.Ghost.World.ExternalSunK = 471;
        r.Ghost.World.SunKPerSecond = 0.5;
        r.Ghost.World.CastEnabled = true;
        r.Ghost.World.Sites[Cool] = new Vec3(5e9, 0, 0);
        r.Ghost.Override("list_cast_targets", _ => Reply(new JsonObject { ["count"] = 2, ["targets"] = new JsonArray(
            new JsonObject { ["distance"] = 2e9, ["kind"] = "site", ["name"] = "Hot", ["target_id"] = 901266817 },
            new JsonObject { ["distance"] = 5e9, ["kind"] = "site", ["name"] = "Cool", ["target_id"] = Cool }) }));
        r.Ghost.Override("get_map_info", q => q.Arguments?["item_id"] is not { } id ? null : Reply(new JsonObject { ["body"] = new JsonArray(
            new JsonObject { ["caption"] = "Status", ["text"] = "VISITED" },
            new JsonObject { ["caption"] = "Local Temperature", ["text"] = coolSite && id.ToJsonString().Contains(Cool.ToString()) ? "287 K" : "459 K" },
            new JsonObject { ["caption"] = "Classification", ["text"] = "NATURAL" }) }));
        return r;
    }

    private static int SystemOf(SafetyRig r) => JsonNode.Parse(global::HBRAK.Frontier.Testing.Samples.Load("get_ship_state").GetRawText())!["solar_system_id"]!.GetValue<int>();
    private static int Count(SafetyRig r, string command) => r.Ghost.Calls.Count(c => c.Command == command);

    private static async Task Heat(SafetyRig r, bool power)
    {
        r.Ghost.World.Power = power;
        foreach (var m in r.Ghost.World.Modules.Where(m => m.HasPowerSwitch)) m.Online = power;
        r.Start();
        await r.Advance(8);
        r.Ghost.World.InSun = true;
        r.Ghost.World.InternalK = 471;
    }

    [Fact]
    public async Task Hot_without_shade_casts_to_the_cool_site()
    {
        using var r = Rig(coolSite: true);
        var start = r.Ghost.World.ShipPosition;
        await Heat(r, power: true);
        await r.AdvanceUntil(() => r.Ghost.World.CastsCommitted > 0, 90, 0.25);
        Assert.True(r.Ghost.World.CastsCommitted > 0, string.Join(",", r.Ghost.Calls.TakeLast(30).Select(c => c.Command)));
        var plot = r.Ghost.Calls.Last(c => c.Command == "cast_plot");
        Assert.Contains(Cool.ToString(), plot.Arguments!.ToJsonString());
        Assert.True(r.Ghost.World.Power);
        // the hot spot is remembered, also after a restart, and forgotten after 12 hours
        var again = new HBRAK.Frontier.Automation.Places.FilePlacesStore(r.Rig.Dir.File("places.json"), r.Rig.Time, new List<MiningPlace>());
        var now = r.Rig.Time.GetUtcNow();
        Assert.True(again.IsHot(SystemOf(r), new Vec3(start.X + 600_000, start.Y, start.Z), now));
        Assert.False(again.IsHot(SystemOf(r), new Vec3(start.X + 10e9, start.Y, start.Z), now));
        Assert.False(again.IsHot(SystemOf(r), start, now.AddHours(13)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]      // never lead a pilot to the base
    public async Task Hot_without_shade_goes_to_the_own_base_first_but_not_while_a_pilot_is_in_sight(bool pilot)
    {
        using var r = Rig(coolSite: true);
        var at = new Vec3(0, 900e9, 0);
        r.Sup.CoolPlace = _ => at;
        if (pilot) r.Ghost.World.AddShip(new Vec3(r.Ghost.World.ShipPosition.X + 60_000, r.Ghost.World.ShipPosition.Y, r.Ghost.World.ShipPosition.Z), npc: false, pilot: 777, type: "Assembly");
        await Heat(r, power: true);
        await r.AdvanceUntil(() => r.Ghost.World.CastsCommitted > 0, 90, 0.25);
        Assert.True(r.Ghost.World.CastsCommitted > 0);
        var plot = r.Ghost.Calls.Last(c => c.Command == "cast_plot").Arguments!.ToJsonString();
        Assert.Equal(pilot, plot.Contains(Cool.ToString()));
    }

    [Fact]
    public async Task Hot_without_shade_or_cool_site_switches_the_power_off_and_leaves_it_off()
    {
        using var r = Rig(coolSite: false);
        await Heat(r, power: true);
        await r.AdvanceUntil(() => !r.Ghost.World.Power, 90, 0.25);
        Assert.False(r.Ghost.World.Power);
        r.Ghost.World.SunKPerSecond = 0;
        await r.Advance(180, 0.5);
        Assert.False(r.Ghost.World.Power);
        Assert.True(r.Sup.Status.Cooling);
        Assert.Equal(0, r.Ghost.World.CastsCommitted);
    }

    [Fact]
    public async Task A_ship_that_is_switched_off_at_471_K_is_left_alone()
    {
        using var r = Rig(coolSite: true);
        await Heat(r, power: false);
        r.Ghost.World.SunKPerSecond = 0;
        await r.Advance(120, 0.5);
        Assert.False(r.Sup.Status.Cooling);
        Assert.Equal(0, Count(r, "set_ship_power"));
        Assert.Equal(0, r.Ghost.World.CastsCommitted);
    }
}

/// <summary>User, 2026-12-19: five minutes before the server goes down the ship goes to a safe, cool place, switches off and says how it stands.</summary>
public class ShutdownTests
{
    private static async Task<(SafetyRig, List<string>)> Run(bool hot)
    {
        var r = new SafetyRig();
        var notes = new List<string>();
        var bus = new HBRAK.Frontier.Automation.Orchestration.UserEventBus();
        bus.Subscribe(e => { if (e is HBRAK.Frontier.Automation.Orchestration.SafetyNote n) lock (notes) notes.Add(n.Text); });
        r.Sup.Events = bus;
        r.Ghost.World.CastEnabled = true;
        r.Ghost.World.Sites[901] = new HBRAK.Frontier.Domain.Vec3(5e9, 0, 0);
        static GhostReply Reply(string json) => new(GhostOutcome.Ok, System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
        r.Ghost.Override("list_cast_targets", _ => Reply("""{"targets":[{"distance":5e9,"kind":"site","name":"Cool","target_id":901}]}"""));
        r.Ghost.Override("get_map_info", q => q.Arguments?["item_id"] is null ? null : Reply("""{"body":[{"caption":"Local Temperature","text":"287 K"},{"caption":"Classification","text":"NATURAL"}]}"""));
        r.Ghost.Override("get_temperature", _ => Reply(hot && r.Ghost.World.CastsCommitted == 0 ? """{"external":455,"internal":440}""" : """{"external":290,"internal":300}"""));
        r.Start();
        await r.Advance(8);
        r.Ghost.Raise("server_shutdown", new { at = r.Rig.Time.GetUtcNow().ToUnixTimeSeconds() + 2400, seconds_left = 2400 });
        await r.Advance(20);
        Assert.Empty(notes);
        Assert.True(r.Ghost.World.Power);
        r.Ghost.Raise("server_shutdown", new { at = r.Rig.Time.GetUtcNow().ToUnixTimeSeconds() + 290, seconds_left = 290 });
        await r.AdvanceUntil(() => { lock (notes) return notes.Any(n => n.Contains("server shutdown")); }, 250, 0.5);
        return (r, notes);
    }

    [Theory]
    [InlineData(true, "moved to a cooler place")]
    [InlineData(false, "stayed where it was")]
    public async Task The_ship_is_safe_cool_and_off_and_the_user_is_told(bool hot, string how)
    {
        var (r, notes) = await Run(hot);
        using var _ = r;
        var text = Assert.Single(notes, n => n.Contains("server shutdown"));
        Assert.Contains("Safe and ready", text);
        Assert.Contains(how, text);
        Assert.Contains("\nOutside: 290 K\n", text);
        Assert.Contains("\nPower: off\n", text);
        Assert.False(r.Ghost.World.Power);
        Assert.Equal(hot ? 1 : 0, r.Ghost.World.CastsCommitted);
    }
}

/// <summary>Live 2026-12-19: a running print switched a resting ship on again, and a restarted app did not know of the shutdown announced before.</summary>
public class RestStaysRestTests
{
    [Fact]
    public async Task A_job_cannot_switch_a_resting_ship_on()
    {
        using var rig = new PilotRig().Ready();
        var ship = new HBRAK.Frontier.Automation.Jobs.ShipServices(rig.Client, rig.Config, rig.Time) { Resting = true };
        rig.Ghost.World.Power = false;
        var r = await rig.Drive(ship.EnsurePowerAsync([], default), 0.5);
        Assert.Equal("resting", r.Code);
        Assert.Equal(0, rig.Count("set_ship_power"));
    }

    [Fact]
    public async Task A_shutdown_known_from_before_closes_the_run_in_the_last_five_minutes()
    {
        using var r = new SafetyRig();
        r.Start();
        await r.Advance(8);
        r.Sup.NoteShutdown(r.Rig.Time.GetUtcNow() + TimeSpan.FromSeconds(400));
        await r.Advance(20);
        Assert.Equal(HBRAK.Frontier.Automation.Safety.SafetyLevel.Clear, r.Sup.Status.Level);
        await r.Advance(120, 1);
        Assert.Equal(HBRAK.Frontier.Automation.Safety.SafetyLevel.Hold, r.Sup.Status.Level);
        await r.AdvanceUntil(() => !r.Ghost.World.Power, 120, 0.5);
        Assert.False(r.Ghost.World.Power);
    }
}
