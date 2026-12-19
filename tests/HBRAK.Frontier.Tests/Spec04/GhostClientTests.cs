using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec04;

public class GhostClientTests
{
    private static readonly string[] ReadNames =
    {
        "get_vitals", "get_ship_state", "list_cargo", "list_modules", "list_abilities", "list_industry", "list_recipes", "preview_recipe", "show_info", "list_charges", "list_nearby",
        "get_beam_state", "list_sections"
    };

    private sealed class Rig
    {
        public RecordingTransport Transport { get; } = new();
        public StubGuard Guard { get; } = new();
        public StubLease Lease { get; } = new();
        public StubGate Gate { get; } = new();
        public StubBroker Broker { get; } = new();
        public ListRunLog Log { get; } = new();
        public GhostClient Client { get; }

        public Rig(bool signed = true, bool power = true, params string[] approved)
        {
            foreach (var n in ReadNames) Guard.Add(StubGuard.Cmd(n, "observe", "read"));
            foreach (var n in new[] { "start_job", "collect_output", "stop_job", "set_ship_power", "set_module_online", "refuel", "load_charge", "aim_mining", "take",
                         "stop_mining", "stop", "clear_route", "cast_abort", "fly_to", "cast_plot", "cast_commit", "notify_player", "ask_player" })
                Guard.Add(StubGuard.Cmd(n));
            Guard.Add(StubGuard.Cmd("start_mining", maxDuration: 30));
            Guard.Add(StubGuard.Cmd("answer_prompt", "observe", "act"));
            Guard.Add(StubGuard.Cmd("warp_to"));
            Guard.Add(StubGuard.Cmd("list_unused_read", "observe", "read"));
            Guard.Add(StubGuard.Cmd("wallet_read", "wallet", "read"));
            Guard.Add(StubGuard.Cmd("deposit_fuel", "wallet", "act"));
            var opts = new PolicyOptions(signed, power, new HashSet<string>(approved.Length == 0 ? new[] { "goal-1" } : approved));
            Client = new GhostClient(Transport, new CommandPolicy(opts), Guard, Lease, Gate, Broker, Log);
        }

        public Task<GhostReply> Act(string name, IntentKind kind = IntentKind.Mining, string? goal = null, JsonObject? args = null, string reason = "because", CallPriority p = CallPriority.Normal) =>
            Client.ActAsync(name, args, new CommandIntent(kind, reason, goal, p), default);
    }

    private static void AssertDenied(GhostReply r, string code)
    {
        Assert.Equal(GhostOutcome.Denied, r.Outcome);
        Assert.Equal(code, r.Error!.Code);
        Assert.Null(r.Result);
    }

    // ------------------------------------------------------------------ the happy path

    [Fact]
    public async Task C04_AllowedActGoesToTheTransportWithControllerIdAndMaxDurationPlusFiveSeconds()
    {
        var rig = new Rig();
        var args = new JsonObject { ["module_id"] = 7 };
        var reply = await rig.Act("start_mining", args: args);

        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var call = Assert.Single(rig.Transport.Calls);
        Assert.Equal("start_mining", call.Command);
        Assert.Equal("ctrl-test", call.ControllerId);
        Assert.Equal(TimeSpan.FromSeconds(35), call.Timeout);
        Assert.Equal(7, call.Arguments["module_id"]!.GetValue<int>());
    }

    [Fact]
    public async Task C04_ActWithNullArgumentsSendsAnEmptyObject()
    {
        var rig = new Rig();
        await rig.Act("stop_mining");
        Assert.NotNull(Assert.Single(rig.Transport.Calls).Arguments);
        Assert.Empty(rig.Transport.Calls[0].Arguments);
    }

    [Fact]
    public async Task C04_TransportFailuresPassThroughUnchangedAndAreNotRetried()
    {
        var rig = new Rig();
        rig.Transport.Reply = _ => new GhostReply(GhostOutcome.Unknown, null, new GhostError("timeout", "slow", "{}"), TimeSpan.FromSeconds(3));
        var reply = await rig.Act("start_mining");
        Assert.Equal(GhostOutcome.Unknown, reply.Outcome);
        Assert.Equal("timeout", reply.Error!.Code);
        Assert.Single(rig.Transport.Calls);
    }

    // ------------------------------------------------------------------ denied: policy

    [Fact]
    public async Task C04_UnknownCommandIsDeniedByPolicyAndNothingIsSent()
    {
        var rig = new Rig();
        AssertDenied(await rig.Act("no_such_command"), "policy");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_2_AnswerPromptIsDeniedEvenThoughItsScopeIsObserve()
    {
        var rig = new Rig();
        foreach (var kind in Enum.GetValues<IntentKind>())
            AssertDenied(await rig.Act("answer_prompt", kind, "goal-1"), "policy");
        Assert.Empty(rig.Transport.Calls);
        Assert.Empty(rig.Broker.Questions);                              // denied, not asked
    }

    [Fact]
    public async Task C04_CommandsNotInTheTableAreDeniedAndWalletCommandsToo()
    {
        var rig = new Rig();
        AssertDenied(await rig.Act("warp_to", IntentKind.Travel), "policy");
        AssertDenied(await rig.Act("deposit_fuel", IntentKind.User), "policy");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_3_StartJobIsDeniedWithUnknownIdMiningIntentOrWithoutRuns_AllowedOtherwise()
    {
        var rig = new Rig();
        AssertDenied(await rig.Act("start_job", IntentKind.Production, "unknown", new JsonObject { ["runs"] = 1 }), "policy");
        AssertDenied(await rig.Act("start_job", IntentKind.Mining, "goal-1", new JsonObject { ["runs"] = 1 }), "policy");
        AssertDenied(await rig.Act("start_job", IntentKind.Production, "goal-1", new JsonObject()), "policy");
        Assert.Empty(rig.Transport.Calls);

        var ok = await rig.Act("start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 1 });
        Assert.Equal(GhostOutcome.Ok, ok.Outcome);
        Assert.Single(rig.Transport.Calls);
    }

    // ------------------------------------------------------------------ questions

    [Fact]
    public async Task C04_4_RefuelRunsWithoutAQuestionWhenSignedShipOperationsIsTrue()
    {
        var rig = new Rig(signed: true);
        var reply = await rig.Act("refuel", IntentKind.Production);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.Empty(rig.Broker.Questions);
        Assert.Single(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_4_RefuelAsksWhenNotApproved_AndApprovalSendsIt()
    {
        var rig = new Rig(signed: false);
        var reply = await rig.Act("refuel", IntentKind.Production, args: new JsonObject { ["quantity"] = 123 }, reason: "tank low");
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var question = Assert.Single(rig.Broker.Questions);
        Assert.Contains("refuel", question);                             // names the command
        Assert.Contains("123", question);                                // ... its arguments
        Assert.Contains("tank low", question);                           // ... and the reason
        Assert.Single(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_4_RefuelDeclinedIsDeniedDeclinedWithNoTransportCall()
    {
        var rig = new Rig(signed: false);
        rig.Broker.Handler = _ => Task.FromResult(false);
        var reply = await rig.Act("refuel", IntentKind.Production);
        AssertDenied(reply, "declined");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_PowerShipAsksWhenNotApproved()
    {
        var rig = new Rig(power: false);
        await rig.Act("set_ship_power", IntentKind.User, args: new JsonObject { ["on"] = true });
        Assert.Single(rig.Broker.Questions);
        var allowed = new Rig(power: true);
        await allowed.Act("set_ship_power", IntentKind.User, args: new JsonObject { ["on"] = true });
        Assert.Empty(allowed.Broker.Questions);
    }

    [Fact]
    public async Task C04_StopJobNowAsksButPlainStopJobDoesNot()
    {
        var rig = new Rig();
        await rig.Act("stop_job", IntentKind.Production);
        Assert.Empty(rig.Broker.Questions);
        var r2 = await rig.Act("stop_job", IntentKind.Production, args: new JsonObject { ["now"] = true });
        Assert.Equal(GhostOutcome.Ok, r2.Outcome);
        Assert.Single(rig.Broker.Questions);
    }

    [Fact]
    public async Task C04_NoAnswerFromTheBrokerMeansNo()
    {
        var rig = new Rig(signed: false);
        rig.Broker.Handler = _ => Task.FromResult(false);                // IApprovalBroker: no answer = false
        AssertDenied(await rig.Act("set_module_online", IntentKind.Build), "declined");
    }

    [Fact]
    public async Task C04_5_IfTheSafetyGateClosesWhileTheQuestionIsOpenTheCommandIsNotSent()
    {
        var rig = new Rig(signed: false);
        var open = new TaskCompletionSource<bool>();
        rig.Broker.Handler = _ => open.Task;

        var pending = rig.Act("refuel", IntentKind.Production);
        await Settling.WaitFor(() => !rig.Broker.Questions.IsEmpty);
        rig.Gate.Open = false;                                           // danger while the user is thinking
        open.SetResult(true);                                            // ... and the user says yes

        AssertDenied(await pending, "safety");
        Assert.Empty(rig.Transport.Calls);
    }

    // ------------------------------------------------------------------ denied: control, safety, lease

    [Fact]
    public async Task C04_ClosedSafetyGateDeniesWithSafety_AndSeesTheIntent()
    {
        var rig = new Rig();
        rig.Gate.Open = false;
        var reply = await rig.Act("start_mining");
        AssertDenied(reply, "safety");
        Assert.Contains("closed in test", reply.Error!.Message);
        Assert.Empty(rig.Transport.Calls);
        Assert.Equal(IntentKind.Mining, rig.Gate.Seen.Single().Kind);
    }

    [Fact]
    public async Task C04_ControlNotAllowedDeniesWithCatalogChanged()
    {
        var rig = new Rig();
        rig.Guard.ControlAllowed = false;
        AssertDenied(await rig.Act("start_mining"), "catalog_changed");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_9_ALostLeaseMakesTheNextActNoControl()
    {
        var rig = new Rig();
        Assert.Equal(GhostOutcome.Ok, (await rig.Act("start_mining")).Outcome);
        rig.Lease.Lose();
        AssertDenied(await rig.Act("start_mining"), "no_control");
        Assert.Single(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_ClientNeverReclaimsALostLeaseOnItsOwn()
    {
        var rig = new Rig();
        rig.Lease.Lose();
        await rig.Act("start_mining");
        await rig.Act("start_mining");
        Assert.Equal(0, rig.Lease.Claims);
        Assert.False(rig.Lease.IsHeld);
    }

    [Fact]
    public async Task C04_CommandsThatDoNotNeedTheLeaseRunWithoutIt()
    {
        var rig = new Rig();
        rig.Lease.IsHeld = false;
        var reply = await rig.Act("notify_player", IntentKind.User, args: new JsonObject { ["text"] = "hi" });
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        Assert.Single(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_PipelineOrder_PolicyBeforeQuestion_QuestionBeforeControlCheck()
    {
        var denied = new Rig(signed: false);
        await denied.Act("answer_prompt");
        Assert.Empty(denied.Broker.Questions);                           // denied by policy: never asked

        var rig = new Rig(signed: false);
        rig.Guard.ControlAllowed = false;
        AssertDenied(await rig.Act("refuel", IntentKind.Production), "catalog_changed");
        Assert.Single(rig.Broker.Questions);                             // asked first (policy -> ask -> control)
        Assert.Empty(rig.Transport.Calls);
    }

    // ------------------------------------------------------------------ stop commands always pass

    [Theory]
    [InlineData("stop_mining")]
    [InlineData("stop")]
    [InlineData("clear_route")]
    [InlineData("cast_abort")]
    public async Task C04_StopCommandsSkipControlSafetyAndLeaseChecksForEveryIntent(string name)
    {
        foreach (var kind in Enum.GetValues<IntentKind>())
        {
            var rig = new Rig();
            rig.Guard.ControlAllowed = false;                            // catalog changed
            rig.Gate.Open = false;                                       // danger
            rig.Lease.IsHeld = false;                                    // no lease
            var reply = await rig.Act(name, kind);
            Assert.Equal(GhostOutcome.Ok, reply.Outcome);
            var call = Assert.Single(rig.Transport.Calls);
            Assert.Equal(name, call.Command);
            Assert.Empty(rig.Broker.Questions);
        }
    }

    [Fact]
    public async Task C04_StopCommandsStillGoThroughPolicyForUnknownNames()
    {
        var rig = new Rig();
        rig.Guard.Remove("stop_mining");
        AssertDenied(await rig.Act("stop_mining"), "policy");
    }

    [Fact]
    public async Task C04_SafetyPriorityOfTheIntentReachesTheTransport()
    {
        var rig = new Rig();
        await rig.Act("stop", IntentKind.Safety, p: CallPriority.Safety);
        await rig.Act("start_mining", IntentKind.Mining, p: CallPriority.Normal);
        Assert.Equal(CallPriority.Safety, rig.Transport.Calls[0].Priority);
        Assert.Equal(CallPriority.Normal, rig.Transport.Calls[1].Priority);
    }

    // ------------------------------------------------------------------ logging

    [Theory]
    [InlineData("stop_mining")]
    [InlineData("stop")]
    [InlineData("clear_route")]
    [InlineData("cast_abort")]
    public async Task C04_StopCommandsAreAlwaysSentWithSafetyPriorityWhateverTheIntentSays(string name)
    {
        foreach (var kind in Enum.GetValues<IntentKind>())
        {
            var rig = new Rig();
            await rig.Act(name, kind, p: CallPriority.Normal);
            Assert.Equal(CallPriority.Safety, Assert.Single(rig.Transport.Calls).Priority);
        }
    }

    [Fact]
    public async Task C04_EveryDecisionIsLoggedAsKindDecision()
    {
        var rig = new Rig(signed: false);
        await rig.Act("start_mining");                                  // allowed
        await rig.Act("answer_prompt");                                 // denied
        await rig.Act("refuel", IntentKind.Production);                 // asked and approved
        rig.Broker.Handler = _ => Task.FromResult(false);
        await rig.Act("refuel", IntentKind.Production);                 // declined
        rig.Gate.Open = false;
        await rig.Act("start_mining");                                  // safety
        Assert.True(rig.Log.Lines.Count(l => l.Kind == "decision") >= 5, string.Join(",", rig.Log.Lines.Select(l => l.Kind)));
        Assert.All(rig.Log.Lines.Where(l => l.Kind == "decision"), l => Assert.NotNull(l.Data));
    }

    // ------------------------------------------------------------------ reads

    [Fact]
    public async Task C04_ReadGoesToTheTransportWithMaxDurationPlusFiveSeconds()
    {
        var rig = new Rig();
        var reply = await rig.Client.ReadAsync("list_cargo", null, default);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var call = Assert.Single(rig.Transport.Calls);
        Assert.Equal("list_cargo", call.Command);
        Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout);
        Assert.NotNull(call.Arguments);
    }

    [Fact]
    public async Task C04_ReadPassesArgumentsAndPriorityAndNeedsNoLeaseOrOpenGate()
    {
        var rig = new Rig();
        rig.Lease.IsHeld = false;
        rig.Gate.Open = false;
        rig.Guard.ControlAllowed = false;                                // a fingerprint mismatch leaves reads alone
        var reply = await rig.Client.ReadAsync("list_recipes", new JsonObject { ["module_id"] = 5 }, default, CallPriority.Safety);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
        var call = Assert.Single(rig.Transport.Calls);
        Assert.Equal(5, call.Arguments["module_id"]!.GetValue<int>());
        Assert.Equal(CallPriority.Safety, call.Priority);
    }

    [Fact]
    public async Task C04_6_ReadingAStartJobIsDeniedByPolicyAndNothingIsSent()
    {
        var rig = new Rig();
        AssertDenied(await rig.Client.ReadAsync("start_job", new JsonObject { ["runs"] = 1 }, default), "policy");
        AssertDenied(await rig.Client.ReadAsync("answer_prompt", null, default), "policy");
        AssertDenied(await rig.Client.ReadAsync("stop_mining", null, default), "policy");
        AssertDenied(await rig.Client.ReadAsync("set_ship_power", null, default), "policy");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_ReadOfAnUnknownCommandOrAWalletReadIsDenied()
    {
        var rig = new Rig();
        AssertDenied(await rig.Client.ReadAsync("no_such_read", null, default), "policy");
        AssertDenied(await rig.Client.ReadAsync("wallet_read", null, default), "policy");
        Assert.Empty(rig.Transport.Calls);
    }

    [Fact]
    public async Task C04_3_ReadsOutsideUsedCommandsAreStillAllowed()
    {
        var rig = new Rig();
        var reply = await rig.Client.ReadAsync("list_unused_read", null, default);
        Assert.Equal(GhostOutcome.Ok, reply.Outcome);
    }

    [Fact]
    public async Task C04_ReadsAreNeverRetriedHere()
    {
        var rig = new Rig();
        rig.Transport.Reply = _ => new GhostReply(GhostOutcome.NoClient, null, new GhostError("no_client", "none", "{}"), TimeSpan.Zero);
        var reply = await rig.Client.ReadAsync("get_vitals", null, default);
        Assert.Equal(GhostOutcome.NoClient, reply.Outcome);
        Assert.Single(rig.Transport.Calls);
    }
}
