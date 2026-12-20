using System.Text.Json;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class FoundBaseTests
{
    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
    private static GhostReply Confirm(string leaving) => new(GhostOutcome.GameRefused, null, new GhostError("confirm_needed", "confirm_needed",
        "{\"code\":-32000,\"data\":{\"code\":\"game_error\",\"detail\":{\"reason\":\"confirm_needed\",\"sections_leaving\":" + leaving + "}},\"message\":\"confirm\"}"), TimeSpan.Zero);

    [Theory]
    [InlineData("[{\"section_id\":8}]", 130, "[]", true, "founded", true)]
    [InlineData("[{\"section_id\":8}]", 130, "[]", false, "denied", false)]                       // no yes, no detach
    [InlineData("[{\"section_id\":8},{\"section_id\":9}]", 130, "[]", true, "wrong_part", false)] // more than the base would leave
    [InlineData("[{\"section_id\":8}]", 400, "[]", true, "bad_place", false)]
    [InlineData("[{\"section_id\":8}]", 130, "[{\"ball_id\":5}]", true, "bad_place", false)]      // somebody is there
    public async Task The_base_is_detached_only_with_a_yes_at_a_good_place(string leaving, double kelvin, string ships, bool yes, string code, bool gone)
    {
        using var rig = new PilotRig(null, null, TierEngine.FoundBaseId).Ready();
        var dir = Directory.CreateTempSubdirectory().FullName;
        bool detached = false; int asked = 0;
        var now = (await rig.Builder.BuildAsync(default)).Snapshot!;
        string place = Path.Combine(dir, "place.json");
        File.WriteAllText(place, JsonSerializer.Serialize(new { System = now.Ship.SolarSystemId, now.Ship.Position!.Value.X, now.Ship.Position!.Value.Y, now.Ship.Position!.Value.Z }));
        rig.Ghost.Override("get_temperature", _ => Reply("{\"external\":" + kelvin + ",\"internal\":300,\"overheat_at\":500,\"state\":\"nominal\"}"));
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":" + ships + "}"));
        rig.Ghost.Override("list_sections", _ => Reply("{\"sections\":[{\"section_id\":7,\"type_id\":1,\"type_name\":\"a\",\"joints\":[]}" + (detached ? "" : ",{\"section_id\":8,\"type_id\":99225,\"type_name\":\"b\",\"joints\":[{\"connector\":1,\"section_id\":7,\"their_connector\":2}]}") + "]}"));
        rig.Ghost.Override("detach_section", q => { if (q.Arguments!["confirm"]!.GetValue<bool>()) { detached = true; return Reply("{}"); } return Confirm(leaving); });
        var client = rig.ClientWith(new StubBroker { Handler = _ => { asked++; return Task.FromResult(yes); } });
        var book = new FileAssetBook(Path.Combine(dir, "assets.json"));
        var job = new FoundBaseJob(client, rig.Pilot, rig.Builder, book, rig.Time, place);
        var need = new BuildNeed(TierEngine.FoundBaseId, "base", NeedKind.FoundAssembly, "Root 04", 99225, 1, null, null, "");
        var r = await rig.Drive(job.RunAsync(need, default), 0.5);
        Assert.Equal(code, r.Code);
        Assert.Equal(gone, detached);
        Assert.Equal(code is "founded" or "denied" ? 1 : 0, asked);
        Assert.Equal(gone ? 1 : 0, new FileAssetBook(Path.Combine(dir, "assets.json")).All.Count);      // still known after a restart
        if (code == "denied") { Assert.Equal("denied", (await rig.Drive(job.RunAsync(need, default), 0.5)).Code); Assert.Equal(1, asked); }
    }
}
