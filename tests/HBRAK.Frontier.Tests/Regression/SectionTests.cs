using System.Text.Json;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class SectionTests
{
    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);
    private static GhostReply No(string reason) => new(GhostOutcome.GameRefused, null, new GhostError(reason, reason, reason), TimeSpan.Zero);

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]       // a section made before a restart is delivered, not built again
    public async Task The_section_is_built_once_and_attached_at_the_first_port_that_takes_it(bool madeBefore, int starts)
    {
        using var rig = new PilotRig(null, null, "need").Ready();
        bool made = madeBefore, attached = false;
        int tries = 0;
        rig.Ghost.Override("list_sections", _ => Reply("{\"sections\":[{\"section_id\":7,\"type_id\":1}" + (attached ? ",{\"section_id\":8,\"type_id\":99225}" : "") + "]}"));
        rig.Ghost.Override("list_industry", _ => Reply("""{"facilities":[{"module_id":3,"name":"Emergency Printer","job":null},{"module_id":4,"name":"Emergency Assembler","job":null}]}"""));
        rig.Ghost.Override("list_recipes", _ => Reply("""{"recipes":[{"recipe_id":292,"outputs_per_run":[{"type_id":99225}]}]}"""));
        rig.Ghost.Override("start_job", _ => { made = true; return Reply("{}"); });
        rig.Ghost.Override("list_deliver_ports", _ => !made ? No("nothing_made") : Reply("""{"ports":[{"port":[7,2],"fits":[{"item_connector":1,"rotation":0},{"item_connector":1,"rotation":90}]},{"port":[7,4],"fits":[{"item_connector":2,"rotation":0}]}]}"""));
        rig.Ghost.Override("deliver_section", _ => { if (tries++ == 0) return No("overlap"); attached = true; return Reply("{}"); });
        var r = await rig.Drive(new SectionJob(rig.Client, rig.Time, (_, _) => Task.FromResult<JobReport?>(null)).RunAsync(new BuildNeed("need", "ship", NeedKind.AddSection, "Root 04", 99225, 1, null, null, ""), default), 0.5);
        Assert.Equal(JobOutcome.Done, r.Outcome);
        Assert.Equal(starts, rig.Count("start_job"));
        var calls = rig.Ghost.Calls.Where(c => c.Command == "deliver_section").Select(c => c.Arguments["port"]!.ToJsonString()).ToList();
        Assert.Equal(["[7,2]", "[7,4]"], calls);      // another port before another turn at the same one
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_port_beside_the_torches_comes_first_and_the_cast_is_checked_after(bool fits)
    {
        using var rig = new PilotRig(null, null, "need").Ready();
        bool attached = false;
        rig.Ghost.Override("list_sections", _ => Reply("{\"sections\":[{\"section_id\":7,\"type_id\":1,\"joints\":[{\"connector\":1,\"section_id\":9,\"their_connector\":1}]},{\"section_id\":9,\"type_id\":2,\"joints\":[{\"connector\":1,\"section_id\":7,\"their_connector\":1}]}"
            + (attached ? ",{\"section_id\":8,\"type_id\":99225,\"joints\":[{\"connector\":1,\"section_id\":9,\"their_connector\":4}]}" : "") + "]}"));
        rig.Ghost.Override("list_modules", _ => Reply("""{"modules":[{"module_id":5,"type_name":"Cast Torch","placement":{"section_id":9}}]}"""));
        rig.Ghost.Override("list_industry", _ => Reply("""{"facilities":[{"module_id":4,"name":"Emergency Assembler","job":null}]}"""));
        rig.Ghost.Override("list_recipes", _ => Reply("""{"recipes":[{"recipe_id":292,"outputs_per_run":[{"type_id":99225}]}]}"""));
        rig.Ghost.Override("list_deliver_ports", _ => Reply("""{"ports":[{"port":[7,2],"fits":[{"item_connector":1,"rotation":0}]},{"port":[9,4],"fits":[{"item_connector":1,"rotation":0}]}]}"""));
        rig.Ghost.Override("deliver_section", _ => { attached = true; return Reply("{}"); });
        rig.Ghost.Override("get_cast_quote", _ => Reply(!attached || fits ? """{"castable":true}""" : """{"castable":false,"why_not":"Your ship does not fit inside its own field"}"""));
        var r = await rig.Drive(new SectionJob(rig.Client, rig.Time, (_, _) => Task.FromResult<JobReport?>(null)).RunAsync(new BuildNeed("need", "ship", NeedKind.AddSection, "Root 04", 99225, 1, null, null, ""), default), 0.5);
        Assert.Equal("[9,4]", rig.Ghost.Calls.First(c => c.Command == "deliver_section").Arguments["port"]!.ToJsonString());
        Assert.Equal(fits ? "attached" : "no_cast", r.Code);
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "detach_section" && (bool?)c.Arguments["confirm"] == true);     // that waits for the user's yes
    }

    [Fact]
    public async Task A_port_that_once_stopped_casting_is_never_used_again()
    {
        using var rig = new PilotRig(null, null, "need").Ready();
        bool attached = false;
        rig.Ghost.Override("list_sections", _ => Reply("{\"sections\":[{\"section_id\":7,\"type_id\":1}" + (attached ? ",{\"section_id\":8,\"type_id\":99225}" : "") + "]}"));
        rig.Ghost.Override("list_industry", _ => Reply("""{"facilities":[{"module_id":4,"name":"Emergency Assembler","job":null}]}"""));
        rig.Ghost.Override("list_recipes", _ => Reply("""{"recipes":[{"recipe_id":292,"outputs_per_run":[{"type_id":99225}]}]}"""));
        rig.Ghost.Override("list_deliver_ports", _ => Reply("""{"ports":[{"port":[7,1],"fits":[{"item_connector":1,"rotation":0}]},{"port":[7,3],"fits":[{"item_connector":1,"rotation":0}]}]}"""));
        rig.Ghost.Override("deliver_section", _ => { attached = true; return Reply("{}"); });
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "7,1\r\n");
            var r = await rig.Drive(new SectionJob(rig.Client, rig.Time, (_, _) => Task.FromResult<JobReport?>(null)) { BadPortsFile = file }.RunAsync(new BuildNeed("need", "ship", NeedKind.AddSection, "Root 04", 99225, 1, null, null, ""), default), 0.5);
            Assert.Equal(JobOutcome.Done, r.Outcome);
            Assert.Equal("[7,3]", rig.Ghost.Calls.Single(c => c.Command == "deliver_section").Arguments["port"]!.ToJsonString());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Away_from_the_base_place_nothing_is_attached()
    {
        using var rig = new PilotRig(null, null, "need").Ready();
        rig.Ghost.Override("list_sections", _ => Reply("""{"sections":[{"section_id":7,"type_id":1}]}"""));
        rig.Ghost.Override("list_industry", _ => Reply("""{"facilities":[{"module_id":4,"name":"Emergency Assembler","job":null}]}"""));
        rig.Ghost.Override("list_recipes", _ => Reply("""{"recipes":[{"recipe_id":292,"outputs_per_run":[{"type_id":99225}]}]}"""));
        rig.Ghost.Override("list_deliver_ports", _ => Reply("""{"ports":[{"port":[7,2],"fits":[{"item_connector":1,"rotation":0}]}]}"""));
        var r = await rig.Drive(new SectionJob(rig.Client, rig.Time, (_, _) => Task.FromResult<JobReport?>(JobReport.Of(JobOutcome.Blocked, "not_there", ""))).RunAsync(new BuildNeed("need", "ship", NeedKind.AddSection, "Root 04", 99225, 1, null, null, ""), default), 0.5);
        Assert.Equal("not_there", r.Code);
        Assert.Equal(0, rig.Count("deliver_section"));
    }
}
