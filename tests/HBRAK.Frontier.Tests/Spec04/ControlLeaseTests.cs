using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static HBRAK.Frontier.Tests.Support.Settling;

namespace HBRAK.Frontier.Tests.Spec04;

public class ControlLeaseTests
{
    private static (FakeGhost G, FakeTimeProvider T) Make()
    {
        var t = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        return (new FakeGhost(t), t);
    }

    private static async Task Pass(FakeTimeProvider t, double seconds)
    {
        await Settle(5);
        for (var i = 0; i < (int)seconds; i++) { t.Advance(TimeSpan.FromSeconds(1)); await Settle(3); }
    }

    private static int Count(FakeGhost g, ControlVerb v) => g.ControlCalls.Count(c => c.Verb == v);

    private sealed class ControlStub : IGhostTransport
    {
        public Func<ControlVerb, GhostReply> Control { get; set; } = _ => ScriptedTransport.Ok("{}");
        public List<ControlVerb> Verbs { get; } = new();
        public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct) => Task.FromResult(ScriptedTransport.Ok("{}"));
        public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct) { lock (Verbs) Verbs.Add(verb); return Task.FromResult(Control(verb)); }
        public Task<GhostReply> CatalogAsync(CancellationToken ct) => Task.FromResult(ScriptedTransport.Ok("{}"));
        public async IAsyncEnumerable<GhostEvent> EventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void C04_Lease_ControllerIdIsANewGuidPerRunUnlessGiven()
    {
        var (g, t) = Make();
        var a = new ControlLease(g, t, null);
        var b = new ControlLease(g, t, null);
        Assert.True(Guid.TryParse(a.ControllerId, out _), a.ControllerId);
        Assert.NotEqual(a.ControllerId, b.ControllerId);
        Assert.Equal("mine", new ControlLease(g, t, "mine").ControllerId);
        Assert.False(a.IsHeld);
    }

    [Fact]
    public async Task C04_Lease_ClaimTakesTheClaimAndReleaseOnDisposeGivesItBack()
    {
        var (g, t) = Make();
        var lease = new ControlLease(g, t, "c1");
        Assert.True(await lease.ClaimAsync(default));
        Assert.True(lease.IsHeld);
        Assert.Equal("c1", g.ControlHolder);
        await lease.DisposeAsync();
        Assert.Equal(1, Count(g, ControlVerb.Release));
        Assert.Null(g.ControlHolder);
        Assert.False(lease.IsHeld);
    }

    [Fact]
    public async Task C04_Lease_ExplicitReleaseGivesTheClaimBack()
    {
        var (g, t) = Make();
        var lease = new ControlLease(g, t, "c1");
        await lease.ClaimAsync(default);
        await lease.ReleaseAsync(default);
        Assert.False(lease.IsHeld);
        Assert.Null(g.ControlHolder);
    }

    [Fact]
    public async Task C04_Lease_ARefusedClaimIsFalse()
    {
        var (g, t) = Make();
        await g.ControlAsync(ControlVerb.Claim, "someone-else", default);
        var lease = new ControlLease(g, t, "c1");
        Assert.False(await lease.ClaimAsync(default));
        Assert.False(lease.IsHeld);
    }

    [Fact]
    public async Task C04_Lease_RenewsEveryTwentySeconds()
    {
        var (g, t) = Make();
        await using var lease = new ControlLease(g, t, "c1");
        await lease.ClaimAsync(default);
        await Pass(t, 19);
        Assert.Equal(0, Count(g, ControlVerb.Renew));
        await Pass(t, 1);
        await WaitFor(() => Count(g, ControlVerb.Renew) == 1);
        await Pass(t, 40);
        await WaitFor(() => Count(g, ControlVerb.Renew) == 3);
        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task C04_9_ARefusedRenewalMakesTheLeaseLostAndLostFiresExactlyOnce_NoAutomaticReclaim()
    {
        var (g, t) = Make();
        await using var lease = new ControlLease(g, t, "c1");
        var lost = new List<string>();
        lease.Lost += r => { lock (lost) lost.Add(r); };
        await lease.ClaimAsync(default);
        g.RevokeControl();
        await Pass(t, 25);
        await WaitFor(() => !lease.IsHeld);
        await Pass(t, 120);
        Assert.Single(lost);
        Assert.False(string.IsNullOrWhiteSpace(lost[0]));
        Assert.Equal(1, Count(g, ControlVerb.Claim));                       // never re-claims
        Assert.False(lease.IsHeld);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]      // somebody else holds it
    public async Task After_a_silent_game_the_own_claim_is_taken_up_again(bool own, bool held)
    {
        var t = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var stub = new ControlStub();
        await using var lease = new ControlLease(stub, t, "c1");
        Assert.True(await lease.ClaimAsync(default));
        stub.Control = _ => ScriptedTransport.Fail(GhostOutcome.NoClient, "no_client", "silent", "{}");
        await Pass(t, 60);
        await WaitFor(() => !lease.IsHeld);
        stub.Control = verb => verb == ControlVerb.Renew && own ? ScriptedTransport.Ok("{}") : ScriptedTransport.Fail(GhostOutcome.GameRefused, "control_busy", "busy", "{}");
        Assert.Equal(held, await lease.ClaimAsync(default));
        Assert.Equal(held, lease.IsHeld);
    }

    [Fact]
    public async Task C04_9_FailingToRenewForFiftySecondsLosesTheLease()
    {
        var t = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var stub = new ControlStub();
        await using var lease = new ControlLease(stub, t, "c1");
        var lost = 0;
        lease.Lost += _ => Interlocked.Increment(ref lost);
        Assert.True(await lease.ClaimAsync(default));
        stub.Control = verb => verb == ControlVerb.Renew ? ScriptedTransport.Fail(GhostOutcome.Unknown, "timeout", "slow", "{}") : ScriptedTransport.Ok("{}");
        await Pass(t, 45);
        Assert.True(lease.IsHeld);                                           // not yet 50 s without a successful renewal
        await Pass(t, 25);
        await WaitFor(() => !lease.IsHeld);
        await Pass(t, 60);
        Assert.Equal(1, Volatile.Read(ref lost));
    }

    [Fact]
    public async Task C04_9_AnIsolatedFailedRenewalFollowedByASuccessKeepsTheLease()
    {
        var t = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var stub = new ControlStub();
        await using var lease = new ControlLease(stub, t, "c1");
        await lease.ClaimAsync(default);
        var renewals = 0;
        stub.Control = verb => verb == ControlVerb.Renew && Interlocked.Increment(ref renewals) == 1 ? ScriptedTransport.Fail(GhostOutcome.Unknown, "timeout", "slow", "{}") : ScriptedTransport.Ok("{}");
        await Pass(t, 130);
        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task C04_9_LeaseLossDuringARunMakesTheNextActNoControl_ThroughTheRealClient()
    {
        var (g, t) = Make();
        g.CatalogCommands.Add(new CatalogEntry("start_mining", "ship", "act"));
        var catalog = FakeCatalog.Build(g.CatalogCommands, g.CatalogEvents);
        var lease = new ControlLease(g, t, "c1");
        var lost = 0;
        lease.Lost += _ => Interlocked.Increment(ref lost);
        await lease.ClaimAsync(default);
        var guard = new StubGuard().Add(StubGuard.Cmd("start_mining"));
        g.Override("start_mining", _ => new GhostReply(GhostOutcome.Ok, FileKit.Json("{}"), null, TimeSpan.Zero));
        var client = new GhostClient(g, new CommandPolicy(new PolicyOptions(true, true, new HashSet<string>())), guard, lease, new StubGate(), new StubBroker(), new ListRunLog());
        var intent = new CommandIntent(IntentKind.Mining, "test");

        Assert.Equal(GhostOutcome.Ok, (await client.ActAsync("start_mining", null, intent, default)).Outcome);
        g.RevokeControl();
        await Pass(t, 25);
        await WaitFor(() => !lease.IsHeld);
        var denied = await client.ActAsync("start_mining", null, intent, default);
        Assert.Equal(GhostOutcome.Denied, denied.Outcome);
        Assert.Equal("no_control", denied.Error!.Code);
        Assert.Equal(1, Volatile.Read(ref lost));
        Assert.Equal(1, g.Calls.Count(c => c.Command == "start_mining"));
        await lease.DisposeAsync();
    }
}
