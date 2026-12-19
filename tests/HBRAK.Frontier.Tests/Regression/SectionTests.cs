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
        var r = await rig.Drive(new SectionJob(rig.Client, rig.Time).RunAsync(new BuildNeed("need", "ship", NeedKind.AddSection, "Root 04", 99225, 1, null, null, ""), default), 0.5);
        Assert.Equal(JobOutcome.Done, r.Outcome);
        Assert.Equal(starts, rig.Count("start_job"));
        var calls = rig.Ghost.Calls.Where(c => c.Command == "deliver_section").Select(c => c.Arguments["port"]!.ToJsonString()).ToList();
        Assert.Equal(["[7,2]", "[7,4]"], calls);      // another port before another turn at the same one
    }
}
