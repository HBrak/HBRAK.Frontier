using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec04;

/// <summary>M1 change C2: the new rows of the policy table, the Leap rule, and the client pipeline for the Leap (spec 04, criteria 10-13).</summary>
public class C2PolicyTests
{
    private const long LeapId = 1000000000000001, OtherModule = 1000000000000002, BigId = 9223372036850000001;
    private static readonly IntentKind[] AllKinds = Enum.GetValues<IntentKind>();

    private static (StubFacts Facts, PolicyOptions Options) Opts(bool respawn = true, params string[] approved)
    {
        var f = new StubFacts();
        f.Leaps.Add(LeapId);
        f.Leaps.Add(BigId);
        return (f, new PolicyOptions(true, true, new HashSet<string>(approved.Length == 0 ? new[] { "goal-1" } : approved)) { Facts = f, RespawnWilderness = respawn });
    }

    private static PolicyDecision Decide(string name, IntentKind kind, JsonObject? args = null, string? goal = null, PolicyOptions? o = null, StubFacts? facts = null)
    {
        var options = o ?? Opts().Options;
        return new CommandPolicy(options).Decide(StubGuard.Cmd(name), args ?? new JsonObject(), new CommandIntent(kind, "because", goal));
    }

    private static void Expect(Verdict v, string name, IntentKind kind, JsonObject? args = null, string? goal = null, PolicyOptions? o = null)
    {
        var d = Decide(name, kind, args, goal, o);
        Assert.True(d.Verdict == v, $"{name} / {kind} / goal={goal} / {args?.ToJsonString()}: expected {v}, got {d.Verdict} ({d.Reason})");
    }

    private static JsonObject Mod(long id) => new() { ["module_id"] = id };

    // ---------------------------------------------------------------- activate_module / deactivate_module (AC10)

    [Fact]
    public void C2_AC10_activate_module_on_a_module_that_is_not_the_leap_is_denied_for_every_intent()
    {
        foreach (var kind in AllKinds)
        {
            Expect(Verdict.Deny, "activate_module", kind, Mod(OtherModule), "goal-1");
            Expect(Verdict.Deny, "activate_module", kind, new JsonObject(), "goal-1");                       // no module id at all
            Expect(Verdict.Deny, "activate_module", kind, new JsonObject { ["module_id"] = "not a number" }, "goal-1");
        }
    }

    [Theory]
    [InlineData(IntentKind.Travel), InlineData(IntentKind.Safety)]
    public void C2_AC10_activate_module_on_the_leap_is_allowed_for_travel_and_safety(IntentKind kind)
    {
        Expect(Verdict.Allow, "activate_module", kind, Mod(LeapId));
        Expect(Verdict.Allow, "activate_module", kind, new JsonObject { ["module_id"] = LeapId.ToString() });     // ids may arrive as text
        Expect(Verdict.Allow, "activate_module", kind, new JsonObject { ["module_id"] = BigId.ToString() });     // above 2^53
    }

    [Theory]
    [InlineData(IntentKind.Mining), InlineData(IntentKind.Production), InlineData(IntentKind.Build), InlineData(IntentKind.User), InlineData(IntentKind.Recovery)]
    public void C2_AC10_activate_module_on_the_leap_is_denied_for_the_other_intents(IntentKind kind) =>
        Expect(Verdict.Deny, "activate_module", kind, Mod(LeapId), "goal-1");

    [Fact]
    public void C2_activate_module_without_live_facts_is_denied()
    {
        var o = new PolicyOptions(true, true, new HashSet<string> { "goal-1" });
        foreach (var kind in AllKinds) Expect(Verdict.Deny, "activate_module", kind, Mod(LeapId), "goal-1", o);
    }

    [Fact]
    public void C2_AC10_deactivate_module_on_the_leap_is_allowed_for_every_intent()
    {
        foreach (var kind in AllKinds)
        {
            Expect(Verdict.Allow, "deactivate_module", kind, Mod(LeapId));
            Expect(Verdict.Allow, "deactivate_module", kind, new JsonObject { ["module_id"] = BigId.ToString() });
        }
    }

    [Fact]
    public void C2_deactivate_module_on_any_other_module_is_denied()
    {
        foreach (var kind in AllKinds)
        {
            Expect(Verdict.Deny, "deactivate_module", kind, Mod(OtherModule), "goal-1");
            Expect(Verdict.Deny, "deactivate_module", kind, new JsonObject(), "goal-1");
        }
        var noFacts = new PolicyOptions(true, true, new HashSet<string>());
        Expect(Verdict.Deny, "deactivate_module", IntentKind.Safety, Mod(LeapId), null, noFacts);
    }

    // ---------------------------------------------------------------- the other C2 rows

    [Fact]
    public void C2_initiate_static_cast_is_allowed_for_travel()
    {
        Expect(Verdict.Allow, "initiate_static_cast", IntentKind.Travel);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Build, IntentKind.User }) Expect(Verdict.Deny, "initiate_static_cast", k, null, "goal-1");
    }

    [Theory]
    [InlineData("loot"), InlineData("take_from_container")]
    public void C2_loot_and_take_from_container_are_allowed_for_build_with_an_approved_goal_only(string name)
    {
        Expect(Verdict.Allow, name, IntentKind.Build, null, "goal-1");
        Expect(Verdict.Deny, name, IntentKind.Build, null, "goal-unknown");
        Expect(Verdict.Deny, name, IntentKind.Build, null, null);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Travel, IntentKind.Safety, IntentKind.User, IntentKind.Recovery }) Expect(Verdict.Deny, name, k, null, "goal-1");
    }

    [Theory]
    [InlineData("dock"), InlineData("undock"), InlineData("take_from_dock"), InlineData("refuel_at_dock")]
    public void C2_dock_family_is_allowed_for_build_and_travel(string name)
    {
        Expect(Verdict.Allow, name, IntentKind.Build, null, "goal-1");
        Expect(Verdict.Allow, name, IntentKind.Travel);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.User }) Expect(Verdict.Deny, name, k, null, "goal-1");
    }

    [Fact]
    public void C2_cancel_docking_is_allowed_for_every_intent()
    {
        foreach (var k in AllKinds) Expect(Verdict.Allow, "cancel_docking", k);
    }

    [Theory]
    [InlineData("install_module"), InlineData("install_exterior_module"), InlineData("move_module")]
    public void C2_fitting_is_allowed_for_build_with_an_approved_goal_only(string name)
    {
        Expect(Verdict.Allow, name, IntentKind.Build, null, "goal-1");
        Expect(Verdict.Deny, name, IntentKind.Build, null, "goal-unknown");
        Expect(Verdict.Deny, name, IntentKind.Build, null, null);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Travel, IntentKind.Safety, IntentKind.User, IntentKind.Recovery }) Expect(Verdict.Deny, name, k, null, "goal-1");
    }

    // ---------------------------------------------------------------- uninstall_module (AC11)

    [Fact]
    public void C2_uninstall_module_of_a_module_the_app_installed_is_allowed_for_build()
    {
        var (facts, o) = Opts();
        facts.InstalledByApps.Add(OtherModule);
        Expect(Verdict.Allow, "uninstall_module", IntentKind.Build, Mod(OtherModule), "goal-1", o);
    }

    [Fact]
    public void C2_AC11_uninstall_module_of_a_module_the_app_did_not_install_asks_and_only_for_user()
    {
        var (facts, o) = Opts();
        facts.InstalledByApps.Add(OtherModule);
        Expect(Verdict.Ask, "uninstall_module", IntentKind.User, Mod(LeapId), null, o);                    // not installed by the app
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Travel, IntentKind.Safety, IntentKind.Recovery })
            Expect(Verdict.Deny, "uninstall_module", k, Mod(LeapId), "goal-1", o);
        Assert.NotEqual(Verdict.Allow, Decide("uninstall_module", IntentKind.Build, Mod(LeapId), "goal-1", o).Verdict);   // Ask or Deny, never Allow
    }

    // ---------------------------------------------------------------- use_item (AC11)

    [Fact]
    public void C2_AC11_use_item_on_an_item_that_is_no_remedy_is_denied_for_every_intent()
    {
        var (facts, o) = Opts();
        facts.Remedies.Add(55);
        foreach (var k in AllKinds) Expect(Verdict.Deny, "use_item", k, new JsonObject { ["item_id"] = 56 }, "goal-1", o);
        foreach (var k in AllKinds) Expect(Verdict.Deny, "use_item", k, new JsonObject(), "goal-1", o);
    }

    [Theory]
    [InlineData(IntentKind.Safety), InlineData(IntentKind.Build)]
    public void C2_use_item_on_a_remedy_is_allowed_for_safety_and_build(IntentKind kind)
    {
        var (facts, o) = Opts();
        facts.Remedies.Add(55);
        Expect(Verdict.Allow, "use_item", kind, new JsonObject { ["item_id"] = 55 }, "goal-1", o);
    }

    [Fact]
    public void C2_use_item_on_a_remedy_is_denied_for_the_other_intents()
    {
        var (facts, o) = Opts();
        facts.Remedies.Add(55);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Travel, IntentKind.User, IntentKind.Recovery })
            Expect(Verdict.Deny, "use_item", k, new JsonObject { ["item_id"] = 55 }, "goal-1", o);
    }

    // ---------------------------------------------------------------- respawn (AC12)

    [Fact]
    public void C2_AC12_respawn_at_is_allowed_for_recovery_with_spawn_index_and_method_index()
    {
        Expect(Verdict.Allow, "respawn_at", IntentKind.Recovery, new JsonObject { ["spawn_index"] = 0, ["method_index"] = 0 });
        Expect(Verdict.Allow, "respawn_at", IntentKind.Recovery, new JsonObject { ["spawn_index"] = 2, ["method_index"] = 1 });
    }

    [Fact]
    public void C2_AC12_respawn_at_is_denied_without_a_method_index_or_with_a_negative_one_or_without_a_spawn_index()
    {
        Expect(Verdict.Deny, "respawn_at", IntentKind.Recovery, new JsonObject { ["spawn_index"] = 0 });
        Expect(Verdict.Deny, "respawn_at", IntentKind.Recovery, new JsonObject { ["spawn_index"] = 0, ["method_index"] = -1 });
        Expect(Verdict.Deny, "respawn_at", IntentKind.Recovery, new JsonObject { ["method_index"] = 0 });
        Expect(Verdict.Deny, "respawn_at", IntentKind.Recovery, new JsonObject());
    }

    [Fact]
    public void C2_AC12_respawn_at_is_denied_for_every_intent_but_recovery()
    {
        foreach (var k in AllKinds.Where(k => k != IntentKind.Recovery))
            Expect(Verdict.Deny, "respawn_at", k, new JsonObject { ["spawn_index"] = 0, ["method_index"] = 0 }, "goal-1");
    }

    [Fact]
    public void C2_AC12_respawn_at_and_sever_connection_are_denied_when_respawn_wilderness_is_false()
    {
        var (_, o) = Opts(respawn: false);
        Expect(Verdict.Deny, "respawn_at", IntentKind.Recovery, new JsonObject { ["spawn_index"] = 0, ["method_index"] = 0 }, null, o);
        Expect(Verdict.Deny, "sever_connection", IntentKind.Recovery, null, null, o);
    }

    [Fact]
    public void C2_sever_connection_is_allowed_for_recovery_only()
    {
        Expect(Verdict.Allow, "sever_connection", IntentKind.Recovery);
        foreach (var k in AllKinds.Where(k => k != IntentKind.Recovery)) Expect(Verdict.Deny, "sever_connection", k, null, "goal-1");
    }

    [Fact]
    public void C2_set_flight_input_is_allowed_for_travel_and_safety_only()
    {
        Expect(Verdict.Allow, "set_flight_input", IntentKind.Travel);
        Expect(Verdict.Allow, "set_flight_input", IntentKind.Safety);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Build, IntentKind.User, IntentKind.Recovery }) Expect(Verdict.Deny, "set_flight_input", k, null, "goal-1");
    }

    // ---------------------------------------------------------------- AC13

    [Theory]
    [InlineData("fly_to")]
    public void C2_AC13_fly_to_with_mining_or_build_is_denied_and_travel_is_allowed(string name)
    {
        Expect(Verdict.Deny, name, IntentKind.Mining, null, "goal-1");
        Expect(Verdict.Deny, name, IntentKind.Build, null, "goal-1");
        Expect(Verdict.Allow, name, IntentKind.Travel, null, "goal-1");
        Expect(Verdict.Allow, name, IntentKind.Safety);
    }

    // ---------------------------------------------------------------- the full client pipeline for the Leap (AC10)

    private sealed class Rig
    {
        public RecordingTransport Transport { get; } = new();
        public StubGuard Guard { get; } = new();
        public StubLease Lease { get; } = new();
        public StubGate Gate { get; } = new();
        public StubBroker Broker { get; } = new();
        public StubFacts Facts { get; } = new();
        public GhostClient Client { get; }

        public Rig()
        {
            foreach (var n in new[] { "activate_module", "deactivate_module", "respawn_at", "install_module" }) Guard.Add(StubGuard.Cmd(n, "ship", "act", 5));
            Facts.Leaps.Add(LeapId);
            var o = new PolicyOptions(true, true, new HashSet<string> { "goal-1" }) { Facts = Facts, RespawnWilderness = true };
            Client = new GhostClient(Transport, new CommandPolicy(o), Guard, Lease, Gate, Broker, new ListRunLog());
        }

        public Task<GhostReply> Act(string name, IntentKind kind, long module, string? goal = null, CallPriority p = CallPriority.Normal) =>
            Client.ActAsync(name, new JsonObject { ["module_id"] = module }, new CommandIntent(kind, "because", goal, p), default);
    }

    [Theory]
    [InlineData(IntentKind.Travel), InlineData(IntentKind.Mining), InlineData(IntentKind.User), InlineData(IntentKind.Production)]
    public async Task C2_AC10_deactivate_module_on_the_leap_is_sent_with_the_gate_closed_and_no_lease_and_with_safety_priority(IntentKind kind)
    {
        var rig = new Rig();
        rig.Gate.Open = false;
        rig.Lease.IsHeld = false;
        rig.Guard.ControlAllowed = false;                                 // even a changed catalog does not stop the release
        var reply = await rig.Act("deactivate_module", kind, LeapId, p: CallPriority.Normal);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var call = Assert.Single(rig.Transport.Calls);
        Assert.Equal("deactivate_module", call.Command);
        Assert.Equal(CallPriority.Safety, call.Priority);
    }

    [Fact]
    public async Task C2_AC10_deactivate_module_on_another_module_is_denied_by_policy_and_nothing_is_sent()
    {
        var rig = new Rig();
        var reply = await rig.Act("deactivate_module", IntentKind.Safety, OtherModule);
        Assert.Equal(GhostOutcome.Denied, reply.Outcome);
        Assert.Equal("policy", reply.Error!.Code);
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C2_AC10_activate_module_on_the_leap_needs_an_open_gate_and_a_lease()
    {
        var rig = new Rig();
        rig.Gate.Open = false;
        var closed = await rig.Act("activate_module", IntentKind.Travel, LeapId);
        Assert.Equal(GhostOutcome.Denied, closed.Outcome);
        Assert.Equal("safety", closed.Error!.Code);
        rig.Gate.Open = true;
        rig.Lease.IsHeld = false;
        var noLease = await rig.Act("activate_module", IntentKind.Travel, LeapId);
        Assert.Equal(GhostOutcome.Denied, noLease.Outcome);
        Assert.Equal("no_control", noLease.Error!.Code);
        Assert.Empty(rig.Transport.Calls);
        rig.Lease.IsHeld = true;
        Assert.Equal(GhostOutcome.Ok, (await rig.Act("activate_module", IntentKind.Travel, LeapId)).Outcome);
        Assert.Single(rig.Transport.Calls);
    }

    [Fact]
    public async Task C2_AC10_activate_module_on_a_module_that_is_not_the_leap_is_denied_for_every_intent_through_the_client()
    {
        var rig = new Rig();
        foreach (var k in AllKinds)
        {
            var r = await rig.Act("activate_module", k, OtherModule, "goal-1");
            Assert.Equal(GhostOutcome.Denied, r.Outcome);
            Assert.Equal("policy", r.Error!.Code);
        }
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C2_AC12_respawn_at_without_a_method_index_is_denied_through_the_client()
    {
        var rig = new Rig();
        var r = await rig.Client.ActAsync("respawn_at", new JsonObject { ["spawn_index"] = 0 }, new CommandIntent(IntentKind.Recovery, "wake up"), default);
        Assert.Equal(GhostOutcome.Denied, r.Outcome);
        Assert.Equal("policy", r.Error!.Code);
        Assert.Empty(rig.Transport.Calls);
    }
}
