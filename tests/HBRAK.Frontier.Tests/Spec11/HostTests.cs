using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;
using static HBRAK.Frontier.Tests.Support.Settling;

namespace HBRAK.Frontier.Tests.Spec11;

public class HostTests : IDisposable
{
    private readonly List<CliRig> rigs = new();
    public void Dispose() { foreach (var r in rigs) r.Dispose(); }

    private CliRig Rig(double? fuel = null, string? yaml = null) { var r = new CliRig(fuel, yaml); rigs.Add(r); return r; }

    private static int Count(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;
    private static void AssertNoStackTrace(string text) => Assert.DoesNotMatch(new Regex(@"^\s+at [\w.<>]+\(", RegexOptions.Multiline), text);
    private static void AssertPlain(string text)
    {
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain(text, c => c < ' ' && c != '\n' && c != '\r' && c != '\t');
    }

    private static GhostReply Fail(GhostOutcome o, string code, string message, string? raw = null) =>
        new(o, null, new GhostError(code, message, raw ?? new JsonObject { ["code"] = code, ["message"] = message }.ToJsonString()), TimeSpan.Zero);

    // ------------------------------------------------------------------ options and usage

    [Fact]
    public void C11_Options_ParseTheDocumentedFlags()
    {
        var o = Options.Parse(new[] { "plan", "--watch", "--config", "x.yaml", "--no-color" }, out var error)!;
        Assert.Null(error);
        Assert.Equal("plan", o.Command);
        Assert.True(o.Watch);
        Assert.True(o.NoColor);
        Assert.Equal("x.yaml", o.ConfigPath);
        var run = Options.Parse(new[] { "run", "--dry-run" }, out _)!;
        Assert.True(run.DryRun);
        var capture = Options.Parse(new[] { "capture", "list_nearby", "{\"a\":1}", "--out", "f.json" }, out _)!;
        Assert.Equal("capture", capture.Command);
        Assert.Contains("list_nearby", capture.Args);
        Assert.Equal("f.json", capture.OutFile);
        var baseline = Options.Parse(new[] { "baseline", "accept", "--from", "c.json" }, out _)!;
        Assert.Equal("baseline", baseline.Command);
        Assert.Contains("accept", baseline.Args);
        Assert.Equal("c.json", baseline.FromFile);
    }

    [Fact]
    public async Task C11_Usage_UnknownCommandExitsTwoWithoutTouchingTheGame()
    {
        var rig = Rig();
        Assert.Equal(ExitCodes.Usage, await rig.Run(new[] { "frobnicate" }));
        Assert.Equal(0, rig.TransportCreations);
        Assert.Empty(rig.Ghost.Calls);
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public void C11_ExitCodesAreTheDocumentedOnes()
    {
        Assert.Equal(0, ExitCodes.Ok);
        Assert.Equal(1, ExitCodes.Failure);
        Assert.Equal(2, ExitCodes.Usage);
        Assert.Equal(3, ExitCodes.GameUnavailable);
        Assert.Equal(4, ExitCodes.Refused);
        Assert.Equal(130, ExitCodes.Stopped);
    }

    // ------------------------------------------------------------------ criterion 1: plan from the samples

    [Fact]
    public async Task C11_1_PlanOnTheSamplesExitsZeroAndPrintsTierMilestoneNeedsOneNextStepAndTheIdleFuelGoal()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "plan" });
        Assert.Equal(0, exit);
        var text = rig.Text;
        Assert.Contains("power-up", text);
        Assert.Contains("Milestone", text);
        Assert.Matches(@"powered\s+NO", text);
        Assert.Contains("Emergency Processor NO", text);
        Assert.Contains("Emergency Printer NO", text);
        Assert.Matches(@"can_mine\s+NO", text);
        Assert.Contains("NEEDED", text);
        Assert.Contains("Emergency Processor", text.Substring(text.IndexOf("NEEDED", StringComparison.Ordinal)));
        Assert.Equal(1, Count(text, "NEXT STEP"));
        var goal = text.Split('\n').Single(l => l.StartsWith("GOAL fuel"));
        Assert.Contains("ACTIVE", goal, StringComparison.OrdinalIgnoreCase);            // C6: the fuel minimum is 1000, the tank holds 499
        Assert.True(goal.Length > "GOAL fuel (priority 1): ACTIVE".Length, "the goal says why");
        Assert.Contains("DRY RUN", text);
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_1_PlanPrintsTheHeaderLineOfTheDocumentedShape()
    {
        var rig = Rig(fuel: 150);
        await rig.Run(new[] { "plan" });
        var header = rig.Text.Split('\n').First(l => l.StartsWith("Fuel"));
        Assert.Contains("Fuel 150.0 / 499.5 kg", header);
        Assert.Contains("Cargo 2.0 / 12.3 m3", header);
        Assert.Contains("Power OFF", header);
        Assert.Contains("Jobs: none", header);
        Assert.Contains("In the starter area", header);
        Assert.Matches(@"TIER 1 of 21: power-up", rig.Text);
    }

    [Fact]
    public async Task C11_1_ThePlanShowsTheGameHintFromObjectivesAndMarkersWithoutActingOnIt()
    {
        var rig = Rig();
        await rig.Run(new[] { "plan" });
        Assert.Contains("HINT from the game", rig.Text);
        Assert.Contains("Practice maneuvering your Vessel", rig.Text);
        Assert.Contains("0 of 46", rig.Text);
        Assert.Contains("691 m", rig.Text);
    }

    // ------------------------------------------------------------------ criterion 2

    [Fact]
    public async Task C11_2_WithFuelOneFiftyAndOresApprovedTheThreeStepsAppearInOrderWithTheirAmounts()
    {
        var rig = Rig(fuel: 150, yaml: CliRig.YamlWithPlaces());
        var exit = await rig.Run(new[] { "plan" });
        Assert.Equal(0, exit);
        var text = rig.Text;
        var floe = text.IndexOf("Refine 4 x Floe", StringComparison.Ordinal);
        var oxidiser = text.IndexOf("Print 1 x Oxidiser", StringComparison.Ordinal);
        var fieldFuel = text.IndexOf("Print 5 x Field Fuel", StringComparison.Ordinal);
        Assert.True(floe >= 0 && oxidiser > floe && fieldFuel > oxidiser, text);
        var lines = text.Split('\n');
        var floeLine = lines.Single(l => l.Contains("Refine 4 x Floe"));
        Assert.Contains("1.", floeLine);
        Assert.Contains("WAITING", floeLine);
        Assert.Contains("Organics 540 kg", floeLine);
        Assert.Contains("Water 1500 kg", floeLine);
        Assert.Contains("needs 4 Floe", floeLine);
        var oxLine = lines.Single(l => l.Contains("Print 1 x Oxidiser"));
        Assert.Contains("100 units", oxLine);
        Assert.Contains("uses Water 1125 kg", oxLine);
        var ffLine = lines.Single(l => l.Contains("Print 5 x Field Fuel"));
        Assert.Contains("D-Fuel 942.9 kg", ffLine);
        Assert.Contains("Organics 500 kg", ffLine);
        Assert.Contains("Oxidiser 45", ffLine);
        Assert.True(Regex.IsMatch(text, @"GOAL fuel \(priority 1\)[^:\n]*: ACTIVE"), text);
        Assert.Matches(@"Have 150( kg)? \(tank 150, cargo 0\), minimum 200, target 1000\. Need 850", text);
        Assert.Contains("TO OBTAIN: 4 Floe", text);
        Assert.Contains("WASTE of this plan: 1763 kg", text);
        Assert.Contains("home-rocks", text);
        Assert.Contains("approved", text);
        Assert.Equal(1, Count(text, "NEXT STEP"));
    }

    [Fact]
    public async Task C11_2_TheNextStepAsksForMainPowerAndTheNoteSaysAmountsAreStandardYields()
    {
        var rig = Rig(fuel: 150, yaml: CliRig.YamlWithPlaces());
        await rig.Run(new[] { "plan" });
        var next = rig.Text.Split('\n').Single(l => l.StartsWith("NEXT STEP"));
        Assert.Contains("power", next, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOTE", rig.Text);
        Assert.Contains("standard yields", rig.Text);
    }

    // ------------------------------------------------------------------ criterion 3 and must-have (a): every M1 command only reads

    [Fact]
    public async Task C11_3_StatusOnlyReads()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "status" }));
        Assert.NotEmpty(rig.Ghost.Calls);
        rig.AssertOnlyReads();
        Assert.Contains("499", rig.Text);
    }

    [Fact]
    public async Task C11_3_PlanOnlyReads()
    {
        var rig = Rig(fuel: 150, yaml: CliRig.YamlWithPlaces());
        await rig.Run(new[] { "plan" });
        Assert.NotEmpty(rig.Ghost.Calls);
        rig.AssertOnlyReads();
    }

    [Fact]
    public async Task C11_3_PlacesOnlyReads()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "places" }));
        Assert.NotEmpty(rig.Ghost.Calls);
        rig.AssertOnlyReads();
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "directional_scan");
    }

    [Fact]
    public async Task C11_3_TiersOnlyReads()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "tiers" }));
        rig.AssertOnlyReads();
    }

    [Fact]
    public async Task C11_3_CaptureOnlyReads()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "capture", "list_nearby" }));
        rig.AssertOnlyReads();
    }

    [Fact]
    public async Task C11_3_EventsOnlyReadsAndNeverClaimsControl()
    {
        var rig = Rig();
        rig.Ghost.Raise("fuel_low", new { fuel = 12 });
        using var cts = new CancellationTokenSource();
        var run = rig.Run(new[] { "events" }, ct: cts.Token);
        await WaitFor(() => rig.Text.Contains("fuel_low"));
        cts.Cancel();
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains(exit, new[] { ExitCodes.Ok, ExitCodes.Stopped });
        rig.AssertOnlyReads();
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_3_BaselineAcceptOnlyReads()
    {
        var rig = Rig();
        await rig.Run(new[] { "baseline", "accept" }, stdin: "n\n");
        rig.AssertOnlyReads();
    }

    [Fact]
    public async Task C11_3_ReplayNeverTouchesTheGame()
    {
        var live = Rig();
        await live.Run(new[] { "plan" });
        var log = live.RunLogFiles();
        Assert.NotEmpty(log);
        var replayRig = Rig();
        var folder = Path.GetDirectoryName(log[0])!;
        var exit = await replayRig.Run(new[] { "replay", folder, "plan" });
        Assert.Equal(0, exit);
        Assert.Empty(replayRig.Ghost.Calls);
        Assert.Equal(0, replayRig.TransportCreations);
    }

    [Fact]
    public async Task C11_Rule1_OneTransportPerStartAndOneRunLogPerStart()
    {
        var rig = Rig();
        await rig.Run(new[] { "status" });
        Assert.Equal(1, rig.TransportCreations);
        var files = rig.RunLogFiles();
        Assert.Single(files);
        Assert.Contains("\"kind\":\"call\"", File.ReadAllText(files[0]));
        await rig.Run(new[] { "status" });
        Assert.Equal(2, rig.TransportCreations);
    }

    [Fact]
    public async Task C11_Rule2_TheDenyAllGateAndTheNoControlLeaseAndTheReadOnlyClient()
    {
        var gate = new DenyAllSafetyGate();
        Assert.False(gate.Allows(new CommandIntent(IntentKind.Safety, "stop"), out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        var lease = new NoControlLease();
        Assert.False(lease.IsHeld);
        Assert.False(await lease.ClaimAsync(default));
        var inner = new SpyClient();
        var client = new ReadOnlyClient(inner, new ListRunLog());
        var act = await client.ActAsync("start_job", new JsonObject { ["runs"] = 1 }, new CommandIntent(IntentKind.Production, "x", "g"), default);
        Assert.Equal(GhostOutcome.Denied, act.Outcome);
        Assert.Empty(inner.Acts);
        await client.ReadAsync("list_cargo", null, default);
        Assert.Single(inner.Reads);
    }

    private sealed class SpyClient : IGhostClient
    {
        public List<string> Reads { get; } = new();
        public List<string> Acts { get; } = new();
        public Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal)
        {
            Reads.Add(command);
            return Task.FromResult(new GhostReply(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero));
        }
        public Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct)
        {
            Acts.Add(command);
            return Task.FromResult(new GhostReply(GhostOutcome.Ok, JsonDocument.Parse("{}").RootElement.Clone(), null, TimeSpan.Zero));
        }
    }

    // ------------------------------------------------------------------ criterion 4: capture

    [Fact]
    public async Task C11_4_CaptureOfAnActCommandExitsTwoWithoutAnyCall()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "capture", "start_job" });
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == "start_job");
        AssertNoStackTrace(rig.All);
    }

    [Theory]
    [InlineData("set_ship_power")]
    [InlineData("answer_prompt")]
    [InlineData("refuel")]
    [InlineData("no_such_command_at_all")]
    public async Task C11_4_CaptureRefusesEverythingThatIsNotARead(string command)
    {
        var rig = Rig();
        Assert.Equal(ExitCodes.Usage, await rig.Run(new[] { "capture", command, "{}" }));
        Assert.DoesNotContain(rig.Ghost.Calls, c => c.Command == command);
    }

    [Fact]
    public async Task C11_4_CaptureOfAReadWritesTheRawJsonUnderDataCaptures()
    {
        var rig = Rig();
        rig.Ghost.World.AddRock(97948, "Floe", 1);
        var exit = await rig.Run(new[] { "capture", "list_nearby" });
        Assert.Equal(0, exit);
        var dir = Path.Combine(rig.Root.Path, "data", "captures");
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
        var file = Assert.Single(files);
        Assert.Contains("list_nearby", Path.GetFileName(file));
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        Assert.True(doc.RootElement.GetProperty("objects").GetArrayLength() >= 1);
        Assert.Contains(rig.Ghost.Calls, c => c.Command == "list_nearby");
    }

    [Fact]
    public async Task C11_4_CaptureWithOutWritesToTheGivenFileAndPassesTheArguments()
    {
        var rig = Rig();
        var target = rig.Root.File("my-capture.json");
        var exit = await rig.Run(new[] { "capture", "show_info", "{\"type_id\":97938}", "--out", target });
        Assert.Equal(0, exit);
        Assert.Equal("Bitumen", JsonDocument.Parse(File.ReadAllText(target)).RootElement.GetProperty("title").GetString());
        Assert.Equal(97938, rig.Ghost.Calls.Last(c => c.Command == "show_info").Arguments["type_id"]!.GetValue<int>());
    }

    [Fact]
    public async Task C11_4_CaptureWithBrokenJsonArgumentsIsAUsageError()
    {
        var rig = Rig();
        Assert.Equal(ExitCodes.Usage, await rig.Run(new[] { "capture", "show_info", "{not json" }));
        AssertNoStackTrace(rig.All);
    }

    // ------------------------------------------------------------------ criterion 5: start-up failures

    [Fact]
    public async Task C11_5_AnInvalidConfigExitsTwoWithOneClearSentenceAndNoStackTrace()
    {
        var rig = Rig(yaml: "version: 1\nupkeep:\n  - id: fuel\n    item: D-Fuel\n    minimum: 1000\n    target: 200\n    priority: 1\n");
        var exit = await rig.Run(new[] { "plan" });
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("1000", rig.All);
        Assert.Contains("200", rig.All);
        AssertNoStackTrace(rig.All);
        Assert.Empty(rig.Ghost.Calls);
    }

    [Fact]
    public async Task C11_5_AMissingConfigFileExitsTwo()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "plan", "--config", rig.Root.File("nowhere.yaml") }, withConfig: false);
        Assert.Equal(ExitCodes.Usage, exit);
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_5_AMissingExeIsAClearFailureWithAnExitCodeAndNoStackTrace()
    {
        var rig = Rig();
        rig.FileExists = _ => false;
        var exit = await rig.Run(new[] { "plan" });
        Assert.Contains(exit, new[] { ExitCodes.Usage, ExitCodes.GameUnavailable });
        Assert.Contains("ghostprotocol", rig.All, StringComparison.OrdinalIgnoreCase);
        AssertNoStackTrace(rig.All);
        Assert.Empty(rig.Ghost.Calls);
    }

    [Fact]
    public async Task C11_5_NoClientSaysToStartTheGameAndExitsThree()
    {
        var rig = Rig();
        rig.Factory = _ => new ScriptedTransport
        {
            Handler = _ => Task.FromResult(Fail(GhostOutcome.NoClient, "no_client", "no client")),
            Catalog = () => Fail(GhostOutcome.NoClient, "no_client", "no client")
        };
        var exit = await rig.Run(new[] { "plan" });
        Assert.Equal(ExitCodes.GameUnavailable, exit);
        Assert.Contains("Start EVE Frontier and log in to your character.", rig.All);
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_5_AmbiguousClientSaysToCloseTheOthersAndExitsThree()
    {
        var rig = Rig();
        rig.Factory = _ => new ScriptedTransport
        {
            Handler = _ => Task.FromResult(Fail(GhostOutcome.AmbiguousClient, "ambiguous_client", "several")),
            Catalog = () => Fail(GhostOutcome.AmbiguousClient, "ambiguous_client", "several")
        };
        var exit = await rig.Run(new[] { "status" });
        Assert.Equal(ExitCodes.GameUnavailable, exit);
        Assert.Contains("More than one game client is running. Close the others.", rig.All);
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_5_AnUnreadableCatalogIsAClearFailureNotAStackTrace()
    {
        var rig = Rig();
        rig.Factory = _ => new ScriptedTransport { Catalog = () => Fail(GhostOutcome.Unknown, "timeout", "catalog timed out") };
        var exit = await rig.Run(new[] { "status" });
        Assert.NotEqual(0, exit);
        Assert.False(string.IsNullOrWhiteSpace(rig.ErrText + rig.Text));
        AssertNoStackTrace(rig.All);
    }

    [Fact]
    public async Task C11_5_AMissingBaselineIsOnlyAWarningInM1()
    {
        var rig = Rig();
        Assert.False(File.Exists(Path.Combine(rig.Root.Path, "config", "ghost-baseline.json")));
        Assert.Equal(0, await rig.Run(new[] { "status" }));
        Assert.Contains("baseline", rig.All, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task C11_5_AnUnknownConfiguredItemNameFailsTheNamesCheckClearly()
    {
        var yaml = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "config", "automation.yaml")).Replace("item: D-Fuel", "item: D-Feul");
        var rig = Rig(yaml: yaml);
        var exit = await rig.Run(new[] { "plan" });
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("D-Fuel", rig.All);                                           // the suggestion
        AssertNoStackTrace(rig.All);
    }

    // ------------------------------------------------------------------ the "no ship" case

    [Theory]
    [InlineData("status")]
    [InlineData("plan")]
    public async Task C11_NoShip_GameErrorOnGetVitalsIsStatedClearlyWithWhatToDo(string command)
    {
        var rig = Rig();
        rig.AutoAdvance = true;
        const string message = "You have no ship: it was destroyed or never boarded";
        rig.Ghost.Override("get_vitals", _ => Fail(GhostOutcome.GameRefused, "game_error", message));
        var exit = await rig.Run(new[] { command });
        var text = rig.All;
        Assert.NotEqual(0, exit);
        Assert.Contains("no ship", text, StringComparison.OrdinalIgnoreCase);
        Assert.True(Regex.IsMatch(text, "respawn|board|new ship|log in|pilot|starter", RegexOptions.IgnoreCase), "it must say what to do:\n" + text);
        Assert.DoesNotContain("unexpected", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", text);
        AssertNoStackTrace(text);
    }

    [Fact]
    public async Task C11_NoShip_TheStructuredNoShipCodeIsRecognisedToo()
    {
        var rig = Rig();
        rig.AutoAdvance = true;
        rig.Ghost.Override("get_ship_state", _ => new GhostReply(GhostOutcome.GameRefused, null,
            new GhostError("no_ship", "You have no ship: it was destroyed or never boarded", "{\"code\":\"game_error\",\"data\":{\"code\":\"no_ship\"},\"message\":\"You have no ship: it was destroyed or never boarded\"}"), TimeSpan.Zero));
        var exit = await rig.Run(new[] { "status" });
        Assert.NotEqual(0, exit);
        Assert.Contains("no ship", rig.All, StringComparison.OrdinalIgnoreCase);
        AssertNoStackTrace(rig.All);
    }

    // ------------------------------------------------------------------ criterion 6: baseline accept

    [Fact]
    public async Task C11_6_BaselineAcceptWritesNothingWhenTheAnswerIsNotY()
    {
        foreach (var answer in new[] { "n\n", "\n", "no\n", "maybe\n", "" })
        {
            var rig = Rig();
            await rig.Run(new[] { "baseline", "accept" }, stdin: answer);
            Assert.False(File.Exists(Path.Combine(rig.Root.Path, "config", "ghost-baseline.json")), $"answer '{answer.Trim()}' must not write the baseline");
        }
    }

    [Fact]
    public async Task C11_6_BaselineAcceptWritesTheBaselineOnY()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "baseline", "accept" }, stdin: "y\n");
        Assert.Equal(0, exit);
        var file = Path.Combine(rig.Root.Path, "config", "ghost-baseline.json");
        Assert.True(File.Exists(file));
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.Contains("start_job", File.ReadAllText(file));
    }

    [Fact]
    public async Task C11_6_BaselineAcceptFromAFileUsesThatCatalog()
    {
        var rig = Rig();
        var catalog = rig.Root.File("catalog.json");
        File.WriteAllText(catalog, FakeCatalog.Build(new[] { new CatalogEntry("get_vitals", "observe", "read"), new CatalogEntry("only_in_file", "ship", "act") }, Array.Empty<EventEntry>()));
        var exit = await rig.Run(new[] { "baseline", "accept", "--from", catalog }, stdin: "y\n");
        Assert.Equal(0, exit);
        var written = File.ReadAllText(Path.Combine(rig.Root.Path, "config", "ghost-baseline.json"));
        Assert.Contains("get_vitals", written);
        Assert.DoesNotContain("only_in_file", written);                                // not a used command
    }

    // ------------------------------------------------------------------ criterion 7: replay

    private static string[] PlanLines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => Regex.IsMatch(l, @"^(TIER|NEEDED|GOAL|NEXT STEP|TO OBTAIN|WASTE|NOTE|HINT|  \d\.)")).ToArray();

    [Fact]
    public async Task C11_7_ReplayOfARecordedPlanPrintsTheSamePlan()
    {
        var live = Rig(fuel: 150, yaml: CliRig.YamlWithPlaces());
        Assert.Equal(0, await live.Run(new[] { "plan" }));
        var logs = live.RunLogFiles();
        Assert.NotEmpty(logs);

        var replay = Rig(fuel: 150, yaml: CliRig.YamlWithPlaces());
        var exit = await replay.Run(new[] { "replay", Path.GetDirectoryName(logs[0])!, "plan" });
        Assert.Equal(0, exit);
        Assert.NotEmpty(PlanLines(live.Text));
        Assert.Equal(PlanLines(live.Text), PlanLines(replay.Text));
    }

    [Fact]
    public async Task C11_7_ReplayOfAMissingFolderIsAClearFailure()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "replay", rig.Root.File("no-such-log"), "plan" });
        Assert.NotEqual(0, exit);
        AssertNoStackTrace(rig.All);
    }

    // ------------------------------------------------------------------ criterion 9: the console broker

    [Theory]
    [InlineData("y\n", true)]
    [InlineData("Y\n", true)]
    [InlineData("n\n", false)]
    [InlineData("\n", false)]
    [InlineData("yes please\n", false)]
    [InlineData("", false)]
    public async Task C11_9_TheConsoleBrokerOnlyAcceptsY(string input, bool expected)
    {
        var output = new StringWriter();
        var broker = new ConsoleApprovalBroker(new StringReader(input), output);
        Assert.Equal(expected, await broker.AskAsync("Refuel now?", default));
        Assert.Contains("Refuel now?", output.ToString());
        Assert.Contains("[y/N]", output.ToString());
    }

    // ------------------------------------------------------------------ other commands and output rules

    [Fact]
    public async Task C11_Tiers_PrintsAllElevenTiersWithTheirMilestoneAndKeepChecksAsTrueFalseOrUnknown()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "tiers" }));
        foreach (var id in new[] { "power-up", "get-moving", "leap", "leave-start", "ore-and-fuel", "more-room", "casting", "scout", "assembler", "base", "ship-expansion-1", "ship-expansion-2", "ship-expansion-3", "ship-expansion-4", "ship-expansion-5", "ship-expansion-6", "ship-expansion-7", "base-2", "base-3", "relay", "maintain" }) Assert.Contains(id, rig.Text);
        Assert.Matches(@"(?i)milestone", rig.Text);
        Assert.Matches(@"(?i)keep", rig.Text);
        Assert.Matches(@"(?i)\b(true|false|unknown|yes|no)\b", rig.Text);
        Assert.True(Regex.IsMatch(rig.Text, @"(?i)unknown|\?"), rig.Text);                // can_fly with power off
    }

    [Fact]
    public async Task C11_Places_PrintsKnownPlacesAndPasteReadyEntriesForUnapprovedOnes()
    {
        var rig = Rig();
        Assert.Equal(0, await rig.Run(new[] { "places" }));
        Assert.Contains("auto-30000001-", rig.Text);
        Assert.Contains("not approved", rig.Text);
        Assert.True(File.Exists(Path.Combine(rig.Root.Path, "data", "places.json")));
    }

    [Fact]
    public async Task C11_Places_ADistanceBelowTenKmIsInMetres()
    {
        var rig = Rig();
        rig.Ghost.World.AddRock(97938, "Bitumen", 1, rockTypeName: "Pitch");           // 1000 m away; C3: the rock Pitch gives the ore Bitumen
        await rig.Run(new[] { "places" });
        var tail = rig.Text.Substring(Math.Max(0, rig.Text.Length - 1500));
        Assert.True(Regex.IsMatch(rig.Text, @"\b1,?000 m\b"), "rock at 1000 m should print in metres:\n" + tail);
        Assert.True(rig.Text.Contains("solar_system_id: 30000001"), "an unapproved place with ore must come with a paste-ready entry:\n" + tail);
        Assert.Contains("- id:", rig.Text);
    }

    [Fact]
    public async Task C11_Output_RedirectedOutputIsPlainTextWithoutControlCodes()
    {
        foreach (var args in new[] { new[] { "status" }, new[] { "plan" }, new[] { "tiers" }, new[] { "places" }, new[] { "plan", "--no-color" } })
        {
            var rig = Rig();
            await rig.Run(args);
            AssertPlain(rig.Text);
        }
    }

    [Fact]
    public async Task C11_7_PlayerWrittenTextIsPrintedWithoutControlCharactersAndCutTo80Characters()
    {
        var rig = Rig();
        rig.Ghost.World.Ships.Add(new FakeShipObject { BallId = 9223372036800000999L, Name = "\u001b[31mEVIL\u0007" + new string('A', 300) });
        rig.Ghost.Override("list_objectives", _ => null);
        foreach (var cmd in new[] { "status", "plan", "places" })
        {
            await rig.Run(new[] { cmd });
            AssertPlain(rig.Text);
            Assert.DoesNotMatch(new Regex("A{81,}"), rig.Text);
        }
    }

    [Fact]
    public async Task C11_10_PlanWatchWithRedirectedOutputPrintsPlainTextBlocksEveryThirtySeconds()
    {
        var rig = Rig();
        using var cts = new CancellationTokenSource();
        var run = rig.Run(new[] { "plan", "--watch" }, ct: cts.Token);
        await WaitFor(() => Count(rig.Text, "NEXT STEP") >= 1);
        Assert.Equal(1, Count(rig.Text, "NEXT STEP"));
        await Settle(10);
        Assert.Equal(1, Count(rig.Text, "NEXT STEP"));                                  // nothing more until 30 s have passed
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await WaitFor(() => Count(rig.Text, "NEXT STEP") >= 2);
        cts.Cancel();
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains(exit, new[] { ExitCodes.Ok, ExitCodes.Stopped });
        AssertPlain(rig.Text);
        Assert.Contains("DRY RUN", rig.Text);
        rig.AssertOnlyReads();
    }

    [Fact]
    public async Task C11_Help_ExitsZeroAndListsTheCommands()
    {
        var rig = Rig();
        var exit = await rig.Run(new[] { "--help" }, withConfig: false);
        Assert.Equal(0, exit);
        var text = rig.All;
        foreach (var c in new[] { "status", "plan", "places", "tiers", "capture", "events", "baseline", "replay" }) Assert.Contains(c, text);
        Assert.Empty(rig.Ghost.Calls);
    }
}
