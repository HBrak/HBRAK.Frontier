using System.Text.Json;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

/// <summary>Live 2026-12-19: the Emergency Assembler (4 x 4 x 1 cells) found no room because other modules stuck into every block.</summary>
public class RoomTests
{
    // section 175, level 2 as it was: '.' is free
    private static readonly string[] Level2 = ["###.###", "####...", "####...", "##.....", ".......", "######."];

    [Fact]
    public void The_nearly_free_block_is_found_and_the_module_beside_it_is_the_one_to_shift()
    {
        var free = new List<(long, int, int, int)>();
        for (int r = 1; r < Level2.Length; r++) for (int c = 0; c < 7; c++) if (Level2[r][c] == '.') free.Add((175, c - 3, r - 5, 2));
        var w = RoomFinder.Windows(free, 4, 4, 1)[0];
        Assert.Equal((0, -4, 2), (w.X, w.Y, w.Level));
        Assert.Equal([(0, -4, 2), (0, -3, 2)], w.Taken);
        var leap = new FitSpot(175, -2, -4, 2, null, 90);
        Assert.InRange(RoomFinder.Reach(w, leap), 1, 3);
        Assert.DoesNotContain(RoomFinder.Aside(w, leap, [leap, new(175, 1, -3, 2, null, 0), new(175, -2, -3, 2, null, 90)]), s => s.X == 1);
    }

    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_module_is_shifted_when_that_helps_and_put_back_when_it_does_not(bool helps)
    {
        using var rig = new PilotRig(null, null, "need").Ready();
        int sensorX = 0;
        bool fitted = false;
        rig.Ghost.Override("list_cargo", _ => Reply("""{"items":[{"item_id":55,"type_id":99663,"type_name":"Emergency Assembler","quantity":1}]}"""));
        rig.Ghost.Override("list_modules", _ => Reply("{\"modules\":[" +
            "{\"module_id\":1,\"type_id\":1,\"type_name\":\"Capacitor\",\"group_name\":\"Energy\",\"placement\":{\"section_id\":7,\"x\":9,\"y\":9,\"level\":0,\"rotation\":0}}," +
            "{\"module_id\":2,\"type_id\":2,\"type_name\":\"Gravity Sensor\",\"group_name\":\"Sensor\",\"placement\":{\"section_id\":7,\"x\":" + sensorX + ",\"y\":0,\"level\":0,\"rotation\":0}}," +
            "{\"module_id\":3,\"type_id\":3,\"type_name\":\"Cargo Hold\",\"group_name\":\"Storage\",\"placement\":{\"section_id\":7,\"x\":0,\"y\":1,\"level\":0,\"rotation\":0}}" +
            (fitted ? ",{\"module_id\":4,\"type_id\":99663,\"type_name\":\"Emergency Assembler\",\"group_name\":\"Manufacturing\"}" : "") + "]}"));
        rig.Ghost.Override("list_sections", _ => Reply("""{"sections":[{"section_id":7,"root":true}]}"""));
        rig.Ghost.Override("list_fit_spots", q => (long)q.Arguments["item_id"]! switch
        {
            55 => Reply(helps && sensorX != 0 ? """{"count":1,"size":[2,2,1],"spots":[{"section_id":7,"x":0,"y":0,"level":0,"rotation":0}]}""" : """{"count":0,"size":[2,2,1],"why":"no_room","spots":[]}"""),
            1 => Reply("""{"count":3,"spots":[{"section_id":7,"x":1,"y":0,"level":0,"rotation":0},{"section_id":7,"x":1,"y":1,"level":0,"rotation":0},{"section_id":7,"x":0,"y":1,"level":0,"rotation":0},{"section_id":7,"x":5,"y":5,"level":0,"rotation":0}]}"""),
            _ => Reply("""{"count":2,"spots":[{"section_id":7,"x":0,"y":0,"level":0,"rotation":0},{"section_id":7,"x":5,"y":0,"level":0,"rotation":0}]}"""),
        });
        rig.Ghost.Override("move_module", q => { sensorX = (int)q.Arguments["x"]!; return Reply("{}"); });
        rig.Ghost.Override("install_module", _ => { fitted = true; return Reply("""{"fitted":true}"""); });
        var r = await rig.Drive(new FittingJob(rig.Client, rig.Time).RunAsync(new BuildNeed("need", "ship", NeedKind.InstallModule, "Emergency Assembler", 99663, 1, null, null, ""), default), 0.5);
        Assert.Equal(helps ? JobOutcome.Done : JobOutcome.Refused, r.Outcome);
        Assert.All(rig.Ghost.Calls.Where(c => c.Command == "move_module"), c => Assert.Equal(2, (long)c.Arguments["module_id"]!));     // never the hold
        Assert.Equal(helps ? 5 : 0, sensorX);
    }
}
