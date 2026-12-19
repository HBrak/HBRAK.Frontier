using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec04;

public class FingerprintTests
{
    // ------------------------------------------------------------------ catalog fixtures (shape assumed, see FakeCatalog)

    private static JsonObject BuildCatalog()
    {
        var commands = new List<CatalogEntry>();
        foreach (var name in UsedCommands.Commands.OrderBy(n => n))
        {
            var isRead = name.StartsWith("get_") || name.StartsWith("list_") || name is "preview_recipe" or "show_info" or "look_around" or "available_commands";
            commands.Add(new CatalogEntry(name, isRead ? "observe" : "ship", isRead ? "read" : name == "start_job" ? "value" : "act",
                FakeCatalog.Schema(("runs", "integer"), ("recipe_id", "integer")), WalletWhen: name == "refuel" ? "tank change" : null, MaxDurationS: 5, Description: "Does " + name));
        }
        commands.Add(new CatalogEntry("warp_to", "ship", "act", FakeCatalog.Schema(("distance", "number")), Description: "unused one"));
        commands.Add(new CatalogEntry("approach", "ship", "act", FakeCatalog.Schema(("target", "integer")), Description: "another unused one"));
        var events = UsedCommands.Events.OrderBy(n => n).Select(n => new EventEntry(n, FakeCatalog.Schema(("hull", "number")), "event " + n)).ToList();
        events.Add(new EventEntry("object_added", FakeCatalog.Schema(("distance", "number")), "unused event"));
        return JsonNode.Parse(FakeCatalog.Build(commands, events))!.AsObject();
    }

    private static JsonObject Command(JsonObject root, string name) => root["commands"]!.AsArray().Select(n => n!.AsObject()).First(c => (string)c["name"]! == name);
    private static JsonObject Event(JsonObject root, string name) => root["events"]!.AsArray().Select(n => n!.AsObject()).First(c => (string)c["name"]! == name);

    private static string Baseline(JsonObject root) => CatalogGuard.CreateBaseline(root.ToJsonString(), UsedCommands.Commands, UsedCommands.Events);

    private static CatalogGuard Guard(JsonObject live, JsonObject? baselineFrom = null) =>
        CatalogGuard.Create(live.ToJsonString(), Baseline(baselineFrom ?? BuildCatalog()));

    private static JsonObject Reordered(JsonObject o)
    {
        var copy = new JsonObject();
        foreach (var p in o.Reverse())
            copy[p.Key] = p.Value switch { JsonObject c => Reordered(c), JsonArray a => new JsonArray(a.Select(x => x is JsonObject xo ? Reordered(xo) : x?.DeepClone()).ToArray()), var v => v?.DeepClone() };
        return copy;
    }

    private static JsonObject ReorderedCatalog(JsonObject root)
    {
        var r = Reordered(root);
        var commands = r["commands"]!.AsArray().Select(n => n!.DeepClone()).Reverse().ToArray();
        var events = r["events"]!.AsArray().Select(n => n!.DeepClone()).Reverse().ToArray();
        r["commands"] = new JsonArray(commands);
        r["events"] = new JsonArray(events);
        return r;
    }

    private sealed class Rig
    {
        public RecordingTransport Transport { get; } = new();
        public StubLease Lease { get; } = new();
        public GhostClient Client { get; }
        public Rig(ICatalogGuard guard) =>
            Client = new GhostClient(Transport, new CommandPolicy(new PolicyOptions(true, true, new HashSet<string> { "goal-1" })), guard, Lease, new StubGate(), new StubBroker(), new ListRunLog());
        public Task<GhostReply> Act(string name, IntentKind kind = IntentKind.Mining) =>
            Client.ActAsync(name, new JsonObject(), new CommandIntent(kind, "r", "goal-1"), default);
    }

    // ------------------------------------------------------------------ baseline basics

    [Fact]
    public void C04_UnchangedCatalogHasNoDifferencesAndControlIsAllowed()
    {
        var g = Guard(BuildCatalog());
        Assert.True(g.ControlAllowed);
        Assert.Empty(g.Differences);
    }

    [Fact]
    public void C04_FindReturnsTheCatalogEntry()
    {
        var g = Guard(BuildCatalog());
        var c = g.Find("start_job")!;
        Assert.Equal("start_job", c.Name);
        Assert.Equal("ship", c.Scope);
        Assert.Equal("value", c.Effect);
        Assert.Equal(5, c.MaxDurationS);
        Assert.Equal("Does start_job", c.Description);
        Assert.Equal(JsonValueKind.Object, c.InputSchema.ValueKind);
        Assert.Equal("tank change", g.Find("refuel")!.WalletWhen);
        Assert.Null(g.Find("start_job")!.WalletWhen);
        Assert.NotNull(g.Find("warp_to"));                               // unused commands are still found (policy denies them)
        Assert.Null(g.Find("not_in_the_catalog"));
    }

    [Fact]
    public void C04_BaselineIsJsonAndRoundTripsToNoDifferences()
    {
        var baseline = Baseline(BuildCatalog());
        using var doc = JsonDocument.Parse(baseline);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        var g = CatalogGuard.Create(BuildCatalog().ToJsonString(), baseline);
        Assert.True(g.ControlAllowed);
    }

    [Fact]
    public void C04_BaselineOnlyCoversUsedCommandsSoUnusedOnesAreNotInIt()
    {
        var baseline = Baseline(BuildCatalog());
        Assert.Contains("start_job", baseline);
        Assert.DoesNotContain("warp_to", baseline);
        Assert.DoesNotContain("approach", baseline);
        Assert.DoesNotContain("object_added", baseline);
    }

    // ------------------------------------------------------------------ criterion 7

    [Fact]
    public async Task C04_7_ChangingAPropertyTypeInAUsedSchemaBlocksActsButNotReadsAndNotStopMining()
    {
        var live = BuildCatalog();
        Command(live, "start_mining")["input_schema"]!["properties"]!["runs"]!["type"] = "string";
        var g = Guard(live);
        Assert.False(g.ControlAllowed);
        Assert.Contains(g.Differences, d => d.Contains("start_mining"));
        Assert.DoesNotContain(g.Differences, d => d.StartsWith("text:"));

        var rig = new Rig(g);
        var blocked = await rig.Act("start_mining");
        Assert.Equal(GhostOutcome.Denied, blocked.Outcome);
        Assert.Equal("catalog_changed", blocked.Error!.Code);
        Assert.Empty(rig.Transport.Calls);

        var read = await rig.Client.ReadAsync("list_cargo", null, default);
        Assert.Equal(GhostOutcome.Ok, read.Outcome);

        var stop = await rig.Act("stop_mining");
        Assert.Equal(GhostOutcome.Ok, stop.Outcome);
        Assert.Equal(new[] { "list_cargo", "stop_mining" }, rig.Transport.Calls.Select(c => c.Command));
    }

    [Fact]
    public async Task C04_7_ChangingOnlyADescriptionBlocksNeitherActsNorReads()
    {
        var live = BuildCatalog();
        Command(live, "start_mining")["description"] = "Now with a different explanation.";
        Command(live, "start_mining")["input_schema"]!["properties"]!["runs"]!["description"] = "reworded";
        var g = Guard(live);
        Assert.True(g.ControlAllowed);
        Assert.Contains(g.Differences, d => d.StartsWith("text:"));      // a warning, prefixed text:
        Assert.Contains(g.Differences, d => d.Contains("start_mining"));

        var rig = new Rig(g);
        Assert.Equal(GhostOutcome.Ok, (await rig.Act("start_mining")).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await rig.Client.ReadAsync("list_cargo", null, default)).Outcome);
    }

    [Fact]
    public void C04_7_OnlyDescriptionChangesProduceOnlyTextWarnings()
    {
        var live = BuildCatalog();
        foreach (var name in new[] { "start_job", "list_cargo", "stop" }) Command(live, name)["description"] = "changed " + name;
        Event(live, "fuel_low")["description"] = "changed event";
        var g = Guard(live);
        Assert.True(g.ControlAllowed);
        Assert.NotEmpty(g.Differences);
        Assert.All(g.Differences, d => Assert.StartsWith("text:", d));
    }

    [Fact]
    public async Task C04_7_ChangingAnUnusedCommandDoesNothing()
    {
        var live = BuildCatalog();
        Command(live, "warp_to")["input_schema"]!["properties"]!["distance"]!["type"] = "string";
        Command(live, "warp_to")["scope"] = "wallet";
        Command(live, "approach")["description"] = "renamed";
        Event(live, "object_added")["payload_schema"]!["properties"]!["distance"]!["type"] = "string";
        live["commands"]!.AsArray().Add(new CatalogEntry("brand_new_command", "ship", "act").ToJson());
        var g = Guard(live);
        Assert.True(g.ControlAllowed);
        Assert.Empty(g.Differences);
        Assert.Equal(GhostOutcome.Ok, (await new Rig(g).Act("start_mining")).Outcome);
    }

    [Theory]
    [InlineData("scope", "wallet")]
    [InlineData("effect", "read")]
    [InlineData("wallet_when", "always")]
    public void C04_7_ChangingScopeEffectOrWalletWhenOfAUsedCommandBlocksControl(string field, string value)
    {
        var live = BuildCatalog();
        Command(live, "start_mining")[field] = value;
        var g = Guard(live);
        Assert.False(g.ControlAllowed);
        Assert.Contains(g.Differences, d => d.Contains("start_mining"));
    }

    [Fact]
    public void C04_7_AddingARequiredPropertyOrRemovingOneBlocksControl()
    {
        var live = BuildCatalog();
        Command(live, "start_job")["input_schema"]!["properties"]!["extra"] = new JsonObject { ["type"] = "boolean" };
        Assert.False(Guard(live).ControlAllowed);

        var live2 = BuildCatalog();
        ((JsonObject)Command(live2, "start_job")["input_schema"]!["properties"]!).Remove("runs");
        Assert.False(Guard(live2).ControlAllowed);
    }

    [Fact]
    public void C04_7_AChangedUsedReadSchemaBlocksControlButTheReadStaysFindable()
    {
        var live = BuildCatalog();
        Command(live, "list_cargo")["input_schema"]!["properties"]!["runs"]!["type"] = "number";
        var g = Guard(live);
        Assert.False(g.ControlAllowed);
        Assert.NotNull(g.Find("list_cargo"));
    }

    [Fact]
    public void C04_7_AUsedCommandMissingFromTheLiveCatalogBlocksControl()
    {
        var live = BuildCatalog();
        var commands = live["commands"]!.AsArray();
        commands.Remove(Command(live, "start_mining"));
        var g = Guard(live);
        Assert.False(g.ControlAllowed);
        Assert.Contains(g.Differences, d => d.Contains("start_mining"));
        Assert.Null(g.Find("start_mining"));
    }

    [Fact]
    public void C04_7_AChangedUsedEventSchemaBlocksControl_ADescriptionChangeDoesNot()
    {
        var live = BuildCatalog();
        Event(live, "fuel_low")["payload_schema"]!["properties"]!["hull"]!["type"] = "string";
        var g = Guard(live);
        Assert.False(g.ControlAllowed);
        Assert.Contains(g.Differences, d => d.Contains("fuel_low"));

        var live2 = BuildCatalog();
        Event(live2, "fuel_low")["description"] = "different";
        Event(live2, "fuel_low")["payload_schema"]!["properties"]!["hull"]!["description"] = "different";
        var g2 = Guard(live2);
        Assert.True(g2.ControlAllowed);
    }

    [Fact]
    public void C04_7_AUsedEventMissingFromTheLiveCatalogBlocksControl()
    {
        var live = BuildCatalog();
        live["events"]!.AsArray().Remove(Event(live, "hull_critical"));
        Assert.False(Guard(live).ControlAllowed);
    }

    // ------------------------------------------------------------------ criterion 8

    [Fact]
    public void C04_8_ReorderedJsonKeysDoNotChangeAnyHash()
    {
        var original = BuildCatalog();
        var g = Guard(ReorderedCatalog(original), baselineFrom: original);
        Assert.True(g.ControlAllowed);
        Assert.Empty(g.Differences);
    }

    [Fact]
    public void C04_8_ABaselineMadeFromAReorderedCatalogMatchesTheOriginal()
    {
        var original = BuildCatalog();
        var g = CatalogGuard.Create(original.ToJsonString(), Baseline(ReorderedCatalog(original)));
        Assert.True(g.ControlAllowed);
        Assert.Empty(g.Differences);
    }

    [Fact]
    public void C04_8_ReorderingDoesNotHideARealChange()
    {
        var original = BuildCatalog();
        var live = ReorderedCatalog(original);
        Command(live, "start_mining")["input_schema"]!["properties"]!["runs"]!["type"] = "string";
        Assert.False(Guard(live, baselineFrom: original).ControlAllowed);
    }

    // ------------------------------------------------------------------ no or unreadable baseline

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("this is not json")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task C04_NoOrUnreadableBaselineRefusesControlButNotReads(string baseline)
    {
        var g = CatalogGuard.Create(BuildCatalog().ToJsonString(), baseline);
        Assert.False(g.ControlAllowed);
        var rig = new Rig(g);
        Assert.Equal(GhostOutcome.Denied, (await rig.Act("start_mining")).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await rig.Client.ReadAsync("list_cargo", null, default)).Outcome);
        Assert.Equal(GhostOutcome.Ok, (await rig.Act("stop_mining")).Outcome);
    }

    [Fact]
    public void C04_BaselineWrittenForADifferentCommandListDoesNotCoverUsedCommands()
    {
        var live = BuildCatalog().ToJsonString();
        var partial = CatalogGuard.CreateBaseline(live, new[] { "list_cargo" }, Array.Empty<string>());
        var g = CatalogGuard.Create(live, partial);
        Assert.False(g.ControlAllowed);                                   // start_mining etc. have no baseline entry
    }

    [Fact]
    public void C04_ABaselineWrittenForTheUsedSetOfAnotherCatalogIsDetectedPerCommand()
    {
        var live = BuildCatalog();
        var g = Guard(live);
        Assert.True(g.ControlAllowed);
        Command(live, "take")["effect"] = "value";
        var changed = Guard(live);
        Assert.False(changed.ControlAllowed);
        Assert.Contains(changed.Differences, d => d.Contains("take"));
    }
}
