using System.Text.Json;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using System.Text.Json.Nodes;
using Xunit;

namespace HBRAK.Frontier.Tests.Regression;

public class VisitBaseTests
{
    private static GhostReply Reply(string json) => new(GhostOutcome.Ok, JsonDocument.Parse(json).RootElement.Clone(), null, TimeSpan.Zero);

    private sealed class NoFit : INeedHandler
    {
        public int Runs;
        public bool CanHandle(BuildNeed n) => true;
        public bool IsFlyingJob(BuildNeed n) => false;
        public Task<JobReport> RunAsync(BuildNeed n, CancellationToken ct) { Runs++; return Task.FromResult(JobReport.Of(JobOutcome.Refused, "no_spot", "no place")); }
    }

    [Theory]
    [InlineData(8, "true", "[]", "false", "visited", 1, 1)]
    [InlineData(9, "true", "[]", "false", "not_the_base", 0, 0)]        // another assembly stands there
    [InlineData(8, "false", "[]", "false", "not_mergeable", 0, 0)]
    [InlineData(8, "true", "[4]", "false", "would_shed", 0, 0)]
    [InlineData(8, "true", "[]", "true", "root_changes", 0, 0)]
    public async Task Merges_only_the_own_base_and_detaches_only_it(int port, string mergeable, string shed, string root, string code, int merges, int detaches)
    {
        using var rig = new PilotRig(null, null, TierEngine.VisitBaseId).Ready();
        var start = (await rig.Builder.BuildAsync(default)).Snapshot!;
        bool merged = false; int m = 0, d = 0, asked = 0;
        const string Other = "{\"section_id\":7,\"type_id\":1,\"type_name\":\"a\",\"root\":true,\"free_connectors\":[],\"joints\":[],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"a\"}";
        const string Base = "{\"section_id\":8,\"type_id\":99225,\"type_name\":\"b\",\"root\":false,\"free_connectors\":[],\"joints\":[{\"connector\":1,\"section_id\":7,\"their_connector\":2}],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"b\"}";
        rig.Ghost.Override("list_sections", _ => Reply("{\"exterior_limit\":15,\"exterior_modules\":1,\"interior_modules\":2,\"section_count\":2,\"sections\":[" + Other + (merged ? "," + Base : "") + "]}"));
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":[]}"));
        rig.Ghost.Override("list_nearby", _ => Reply("{\"objects\":[{\"ball_id\":\"55\",\"category_name\":\"Ship\",\"distance\":3}]}"));
        rig.Ghost.Override("get_dock_status", _ => Reply("{\"docked\":false}"));
        rig.Ghost.Override("list_dock_ports", _ => Reply("{\"lanes\":[{\"target_ports\":[{\"port\":[" + port + ",1]}]}]}"));
        rig.Ghost.Override("get_merge_preview", _ => Reply("{\"mergeable\":" + mergeable + ",\"shed_section_ids\":" + shed + ",\"root_changes\":" + root + "}"));
        rig.Ghost.Override("undock", _ => Reply("{}"));
        rig.Ghost.Override("merge_section", _ => { m++; merged = true; return Reply("{}"); });
        rig.Ghost.Override("detach_section", q =>
        {
            if (q.Arguments!["confirm"]!.GetValue<bool>()) { d++; merged = false; return Reply("{}"); }
            return new(GhostOutcome.GameRefused, null, new GhostError("confirm_needed", "confirm_needed", "{\"data\":{\"detail\":{\"sections_leaving\":[{\"section_id\":8}]}}}"), TimeSpan.Zero);
        });
        var facts = rig.Facts;
        var client = rig.ClientWith(new StubBroker { Handler = _ => { asked++; return Task.FromResult(false); } });
        var book = new FileAssetBook(Path.Combine(Directory.CreateTempSubdirectory().FullName, "assets.json"));
        book.Record(new RememberedAssembly("base", 8, start.Ship.SolarSystemId, start.Ship.Position, [], [new SectionState(8, 99225, "b", false, 3, 1, 9)], [], rig.Time.GetUtcNow()));
        var job = new VisitBaseJob(client, rig.Pilot, rig.Builder, book, rig.Time, facts, new NoFit(), async (_, _, _, right, _, _) => await right() ? JobReport.Of(JobOutcome.Done, "docked", "") : JobReport.Of(JobOutcome.Blocked, "not_the_base", ""));
        var r = await rig.Drive(job.RunAsync(new BuildNeed(TierEngine.VisitBaseId, "base", NeedKind.FoundAssembly, "Base", null, 1, null, null, ""), default), 0.5);
        if (r.Code == "merged")      // docked: the app works here first; the next run lets go
        {
            Assert.Equal((1, 0), (m, d));
            r = await rig.Drive(job.RunAsync(new BuildNeed(TierEngine.VisitBaseId, "base", NeedKind.FoundAssembly, "Base", null, 1, null, null, ""), default), 0.5);
        }
        Assert.Equal((code, merges, detaches, 0), (r.Code, m, d, asked));
        Assert.False(facts.IsOwnBase(55));                    // the permission is taken back
        Assert.False(facts.IsOwnBaseJoint(7, 2));
        Assert.Single(book.All);
    }

    [Theory]
    [InlineData(0, 2)]       // the empty section between ship and base stays behind
    [InlineData(1, 1)]       // a module of the ship is in it: only the base leaves
    [InlineData(5, 2, true)] // the user gave it to the base with all that is in it
    public async Task Leaves_the_wanted_section_at_the_base_only_when_empty(int inside, int leaves, bool whole = false)
    {
        using var rig = new PilotRig(null, null, TierEngine.VisitBaseId).Ready();
        var start = (await rig.Builder.BuildAsync(default)).Snapshot!;
        bool off = false; long cut = 0;
        static string S(int id, int type, bool root, int inner, string joints) => $"{{\"section_id\":{id},\"type_id\":{type},\"type_name\":\"s{id}\",\"root\":{(root ? "true" : "false")},\"free_connectors\":[],\"joints\":[{joints}],\"interior_modules\":{inner},\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"s\"}}";
        static string J(int own, int other, int their) => $"{{\"connector\":{own},\"section_id\":{other},\"their_connector\":{their}}}";
        rig.Ghost.Override("list_sections", _ =>
        {
            var all = new List<string> { S(7, 1, true, 1, off && leaves == 2 ? "" : J(2, 6, 1)) };
            if (!off || leaves == 1) all.Add(S(6, 97304, false, inside, off ? J(1, 7, 2) : J(1, 7, 2) + "," + J(4, 8, 1)));
            if (!off) all.Add(S(8, 99225, false, 1, J(1, 6, 4)));
            return Reply("{\"exterior_limit\":15,\"exterior_modules\":1,\"interior_modules\":2,\"section_count\":3,\"sections\":[" + string.Join(",", all) + "]}");
        });
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":[]}"));
        rig.Ghost.Override("detach_section", q =>
        {
            if (q.Arguments!["confirm"]!.GetValue<bool>()) { off = true; cut = q.Arguments!["section_id"]!.GetValue<long>(); return Reply("{}"); }
            string gone = q.Arguments!["section_id"]!.GetValue<long>() == 7 ? "{\\\"section_id\\\":6},{\\\"section_id\\\":8}" : "{\\\"section_id\\\":8}";
            return new(GhostOutcome.GameRefused, null, new GhostError("confirm_needed", "confirm_needed", ("{\"data\":{\"detail\":{\"sections_leaving\":[" + gone + "]}}}").Replace("\\", "")), TimeSpan.Zero);
        });
        var book = new FileAssetBook(Path.Combine(Directory.CreateTempSubdirectory().FullName, "assets.json"));
        book.Record(new RememberedAssembly("base", 8, start.Ship.SolarSystemId, start.Ship.Position, [], [new SectionState(8, 99225, "b", false, 3, 1, 9)], [], rig.Time.GetUtcNow()) { TakeOver = whole ? [] : [97304], HandOver = whole ? 6 : null });
        var job = new VisitBaseJob(rig.ClientWith(new StubBroker()), rig.Pilot, rig.Builder, book, rig.Time, rig.Facts, new NoFit(), (_, _, _, _, _, _) => throw new InvalidOperationException("already merged"));
        var r = await rig.Drive(job.RunAsync(new BuildNeed(TierEngine.VisitBaseId, "base", NeedKind.FoundAssembly, "Base", null, 1, null, null, ""), default), 0.5);
        Assert.Equal("visited", r.Code);
        Assert.Equal(leaves == 2 ? 7 : 6, cut);
        Assert.Equal(leaves, book.All.Single().Sections.Count);
        Assert.Empty(book.All.Single().TakeOver);          // one try
        Assert.Null(book.All.Single().HandOver);
    }

    [Fact]
    public async Task A_machine_in_the_base_makes_the_wanted_part()
    {
        using var rig = new PilotRig(null, null, TierEngine.VisitBaseId).Ready();
        var start = (await rig.Builder.BuildAsync(default)).Snapshot!;
        bool off = false, started = false; int made = 0, collected = 0;
        const string Ship = "{\"section_id\":7,\"type_id\":1,\"type_name\":\"a\",\"root\":true,\"free_connectors\":[],\"joints\":[],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"a\"}";
        const string Base = "{\"section_id\":8,\"type_id\":99225,\"type_name\":\"b\",\"root\":false,\"free_connectors\":[],\"joints\":[{\"connector\":1,\"section_id\":7,\"their_connector\":2}],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"b\"}";
        rig.Ghost.Override("list_sections", _ => Reply("{\"exterior_limit\":15,\"exterior_modules\":1,\"interior_modules\":2,\"section_count\":2,\"sections\":[" + Ship + (off ? "" : "," + Base) + "]}"));
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":[]}"));
        var modules = rig.Ghost;
        string printed = HBRAK.Frontier.Testing.Samples.Load("list_modules").GetRawText(), id = "1000000480255";      // the sample's Emergency Printer, moved into the base
        modules.Override("list_modules", _ => Reply(System.Text.RegularExpressions.Regex.Replace(printed, "\"section_id\": ?\\d+", "\"section_id\": 8")));
        modules.Override("list_industry", _ => Reply("{\"modules\":[{\"module_id\":" + id + ",\"name\":\"Assembler\",\"online\":true,\"job\":" + (started && collected == 0 ? "{\"state\":\"ready\",\"recipe_id\":348}" : "null") + "}]}"));
        modules.Override("list_recipes", _ => Reply("{\"recipes\":[{\"recipe_id\":348,\"name\":\"Network Relay\",\"outputs_per_run\":[{\"type_id\":98848,\"name\":\"Network Relay\"}]}]}"));
        modules.Override("start_job", q => { started = true; made = q.Arguments!["recipe_id"]!.GetValue<int>(); return Reply("{}"); });
        modules.Override("collect_output", _ => { collected++; return Reply("{}"); });
        modules.Override("detach_section", q =>
        {
            if (q.Arguments!["confirm"]!.GetValue<bool>()) { off = true; return Reply("{}"); }
            return new(GhostOutcome.GameRefused, null, new GhostError("confirm_needed", "confirm_needed", "{\"data\":{\"detail\":{\"sections_leaving\":[{\"section_id\":8}]}}}"), TimeSpan.Zero);
        });
        var book = new FileAssetBook(Path.Combine(Directory.CreateTempSubdirectory().FullName, "assets.json"));
        book.Record(new RememberedAssembly("base", 8, start.Ship.SolarSystemId, start.Ship.Position, [], [new SectionState(8, 99225, "b", false, 3, 1, 9)], [], rig.Time.GetUtcNow()));
        var job = new VisitBaseJob(rig.ClientWith(new StubBroker()), rig.Pilot, rig.Builder, book, rig.Time, rig.Facts, new NoFit(), (_, _, _, _, _, _) => throw new InvalidOperationException("already merged"));
        var r = await rig.Drive(job.RunAsync(new BuildNeed(TierEngine.VisitBaseId, "base", NeedKind.FoundAssembly, "Base", 98848, 1, null, null, "") { MakeThere = 98848 }, default), 0.5);
        Assert.Equal("visited", r.Code);                       // and the base is let go again
        Assert.Equal((348, 1), (made, collected));
        Assert.Contains("the base made Network Relay", r.Message);
    }

    [Fact]
    public async Task The_base_works_on_alone_with_the_metal_told_per_recipe()
    {
        using var rig = new PilotRig(null, null, TierEngine.VisitBaseId).Ready();
        var start = (await rig.Builder.BuildAsync(default)).Snapshot!;
        bool off = false; int runs = 0;
        const string Ship = "{\"section_id\":7,\"type_id\":1,\"type_name\":\"a\",\"root\":true,\"free_connectors\":[],\"joints\":[],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"a\"}";
        const string Base = "{\"section_id\":8,\"type_id\":99225,\"type_name\":\"b\",\"root\":false,\"free_connectors\":[],\"joints\":[{\"connector\":1,\"section_id\":7,\"their_connector\":2}],\"interior_modules\":1,\"exterior_modules\":0,\"load_t\":1,\"limit_t\":9,\"name\":\"b\"}";
        rig.Ghost.Override("list_sections", _ => Reply("{\"exterior_limit\":15,\"exterior_modules\":1,\"interior_modules\":2,\"section_count\":2,\"sections\":[" + Ship + (off ? "" : "," + Base) + "]}"));
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":[]}"));
        var modules = rig.Ghost;
        string printed = HBRAK.Frontier.Testing.Samples.Load("list_modules").GetRawText(), id = "1000000480255";      // the sample's Emergency Printer, moved into the base
        modules.Override("list_modules", _ => Reply(System.Text.RegularExpressions.Regex.Replace(printed, "\"section_id\": ?\\d+", "\"section_id\": 8")));
        modules.Override("list_industry", _ => Reply("{\"modules\":[{\"module_id\":" + id + ",\"name\":\"Emergency Printer\",\"online\":true,\"job\":null}]}"));
        modules.Override("list_recipes", q => Reply("{\"recipes\":[{\"recipe_id\":301,\"name\":\"Girder\",\"kind\":\"print\",\"max_runs\":1000,\"run_seconds\":5,\"runs_covered\":40,\"outputs_per_run\":[{\"index\":0,\"name\":\"Girder\",\"per_run\":3,\"type_id\":99446,\"unit\":\"units\"}],\"inputs_per_run\":[{\"index\":0,\"name\":\"metal\",\"unit\":\"kg\",\"type_id\":null,\"traits\":[],\"qualifying_types\":[{\"type_id\":96710,\"type_name\":\"Nickel-iron\"}],\"you_have\":4000,\"per_run\":100" + (q.Arguments!.ContainsKey("recipe_id") ? ",\"stacks\":[{\"type_name\":\"Nickel-iron\",\"quantity\":4000}]" : "") + "}]}]}"));
        modules.Override("start_job", q => { runs = q.Arguments!["runs"]!.GetValue<int>(); return Reply("{}"); });
        modules.Override("detach_section", q =>
        {
            if (q.Arguments!["confirm"]!.GetValue<bool>()) { off = true; return Reply("{}"); }
            return new(GhostOutcome.GameRefused, null, new GhostError("confirm_needed", "confirm_needed", "{\"data\":{\"detail\":{\"sections_leaving\":[{\"section_id\":8}]}}}"), TimeSpan.Zero);
        });
        var book = new FileAssetBook(Path.Combine(Directory.CreateTempSubdirectory().FullName, "assets.json"));
        book.Record(new RememberedAssembly("base", 8, start.Ship.SolarSystemId, start.Ship.Position, [], [new SectionState(8, 99225, "b", false, 3, 1, 9)], [], rig.Time.GetUtcNow()));
        var job = new VisitBaseJob(rig.ClientWith(new StubBroker()), rig.Pilot, rig.Builder, book, rig.Time, rig.Facts, new NoFit(), (_, _, _, _, _, _) => throw new InvalidOperationException("already merged"));
        var r = await rig.Drive(job.RunAsync(new BuildNeed(TierEngine.VisitBaseId, "base", NeedKind.FoundAssembly, "Base", null, 1, null, null, ""), default), 0.5);
        Assert.Equal(("visited", 40), (r.Code, runs));
        Assert.NotNull(book.All.Single().WorkingSince);
    }

    [Fact]
    public async Task The_ships_tanks_come_back_on_even_when_the_fuel_reserve_says_no()
    {
        var f = typeof(VisitBaseJob).GetMethod("FuelAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        bool off = false;
        using var rig = new PilotRig(null, new ReserveGate(() => off), TierEngine.VisitBaseId).Ready();
        var w = (await rig.Builder.BuildAsync(default)).Snapshot!;
        ModuleState Bay(long id, long section) => new(id, 95324, "Fuel Bay", "Energy", true, false, true, null, null) { Placement = new(null, 1, 0, 0, section) };
        w = w with { Modules = [Bay(1, 7), Bay(2, 8)], Cargo = [new CargoStack(5, 98667, "D-Fuel", 900, MaterialUnit.Kg, 1, true, 3)] };
        var calls = new List<(string Name, bool On, IntentKind Kind)>(); double loaded = 0;
        rig.Ghost.Override("get_vitals", _ => Reply("{\"fuel_tanks\":[{\"module_id\":2,\"fuel\":" + loaded.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}]}"));
        rig.Ghost.Override("list_ships", _ => Reply("{\"ships\":[]}"));
        rig.Ghost.Override("refuel", q => { loaded = q.Arguments!["amount"]!.GetValue<double>(); off = true; return Reply("{}"); });
        rig.Ghost.Override("set_module_online", q => { bool on = q.Arguments!["online"]!.GetValue<bool>(); if (on) off = false; calls.Add(("", on, default)); return Reply("{}"); });
        var job = new VisitBaseJob(rig.ClientWith(new StubBroker()), rig.Pilot, rig.Builder, new EmptyAssetBook(), rig.Time, rig.Facts, new NoFit(), (_, _, _, _, _, _) => throw new InvalidOperationException());
        await rig.Drive((Task)f.Invoke(job, [w, new HashSet<long> { 8 }, new CommandIntent(IntentKind.Build, "x", "x"), new List<string>(), CancellationToken.None])!, 0.5);
        Assert.Equal([false, true], calls.Select(c => c.On));
        Assert.True(loaded is > 0 and <= 80);       // what stays in the bay is lost at the next merge
    }

    private sealed class ReserveGate(Func<bool> low) : ISafetyGate
    {
        public bool Allows(CommandIntent intent, out string reason) { reason = "reserve"; return !low() || intent.Kind is IntentKind.Safety; }
    }
}
