using HBRAK.Frontier.Automation.Trees;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec12;

/// <summary>Spec 12, always_after and rule 3 / acceptance criterion 4: a clean-up step runs exactly once, whatever happens to the first child.</summary>
public sealed class CleanupTests
{
    private static string Doc(string root) => "version: 1\nid: t\nroot: " + root + "\n";
    private static string A(string id, string name, string? p = null) => "{ id: " + id + ", type: action, name: " + name + (p == null ? "" : ", params: " + p) + " }";
    private static string C(string id, string name) => "{ id: " + id + ", type: condition, name: " + name + " }";
    private static string Node(string id, string type, string? p, params string[] kids) =>
        "{ id: " + id + ", type: " + type + (p == null ? "" : ", params: " + p) + ", children: [" + string.Join(", ", kids) + "] }";
    private static string After(string id, string first, string second) => Node(id, "always_after", null, first, second);

    private static readonly string Simple = Doc(After("main", A("work", "work"), A("clean", "cleanup")));

    private static TreeProbe Probe(bool cleanupOk = true)
    {
        var p = new TreeProbe();
        p.Act("cleanup", async (_, _) => { await Task.Yield(); p.Finished.AddOrUpdate("cleanup", 1, (_, v) => v + 1); return new ActionResult(cleanupOk); });
        return p;
    }

    /// <summary>Lets pending work finish without ticking (a finished tree would start over on the next tick).</summary>
    private static async Task Settle(Func<bool> done) { for (var i = 0; i < 200 && !done(); i++) await Task.Delay(2); }

    // ---------------------------------------------------------------- the first child ends by itself

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_after_success_and_result_is_the_first_childs()
    {
        var p = Probe();
        p.Ok("work");
        var r = p.Runner(Simple);
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("work"));
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Equal(1, p.Finished["cleanup"]);
    }

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_after_failure_and_result_is_failure()
    {
        var p = Probe();
        p.Fail("work");
        var r = p.Runner(Simple);
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Equal(1, p.Finished["cleanup"]);
    }

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_when_the_action_delegate_throws_at_once()
    {
        var p = Probe();
        p.Act("work", (_, _) => throw new InvalidOperationException("boom-sync"));
        var r = p.Runner(Simple);
        NodeStatus s = default;
        var ex = await Record.ExceptionAsync(async () => s = await p.Drive(r));
        Assert.Null(ex);                                            // rule 2: nothing leaves Tick
        Assert.Equal(NodeStatus.Failure, s);
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Contains(p.Traces, t => t.NodeId == "work" && t.Status == NodeStatus.Failure && (t.Note ?? "").Contains("boom-sync"));
    }

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_when_the_action_task_faults()
    {
        var p = Probe();
        p.Act("work", async (_, _) => { await Task.Yield(); throw new InvalidOperationException("boom-async"); });
        var r = p.Runner(Simple);
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Contains(p.Traces, t => t.NodeId == "work" && (t.Note ?? "").Contains("boom-async"));
    }

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_when_the_first_child_is_a_condition_that_throws()
    {
        var p = Probe();
        p.Blocks.Condition("explode", "throws", (_, _) => throw new InvalidOperationException("boom-cond"));
        var r = p.Runner(Simple.Replace("{ id: work, type: action, name: work }", C("work", "explode")));
        NodeStatus s = default;
        Assert.Null(await Record.ExceptionAsync(async () => s = await p.Drive(r)));
        Assert.Equal(NodeStatus.Failure, s);
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_cleanup_runs_once_when_the_first_child_is_a_condition_that_fails()
    {
        var p = Probe().Flag("never", false);
        var r = p.Runner(Doc(After("main", C("work", "never"), A("clean", "cleanup"))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_a_failing_cleanup_does_not_change_the_result()
    {
        var p = Probe(cleanupOk: false);
        p.Ok("work");
        var r = p.Runner(Simple);
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_a_throwing_cleanup_does_not_change_the_result_and_does_not_leave_tick()
    {
        var p = new TreeProbe();
        p.Fail("work");
        p.Act("cleanup", (_, _) => throw new InvalidOperationException("boom-clean"));
        var r = p.Runner(Simple);
        NodeStatus s = default;
        Assert.Null(await Record.ExceptionAsync(async () => s = await p.Drive(r)));
        Assert.Equal(NodeStatus.Failure, s);
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_each_round_of_a_restarted_tree_gets_exactly_one_cleanup()
    {
        var p = Probe();
        p.Act("work", (n, _) => Task.FromResult(new ActionResult(n % 2 == 1)));   // success, failure, success
        var r = p.Runner(Simple);
        for (var round = 1; round <= 3; round++)
        {
            var s = await p.Drive(r);
            Assert.Equal(round % 2 == 1 ? NodeStatus.Success : NodeStatus.Failure, s);
            Assert.Equal(round, p.StartsOf("work"));
            Assert.Equal(round, p.StartsOf("cleanup"));
        }
    }

    [Fact]
    public async Task S12_AC4_halting_a_finished_tree_does_not_run_the_cleanup_again()
    {
        var p = Probe();
        p.Ok("work");
        var r = p.Runner(Simple);
        await p.Drive(r);
        await r.HaltAsync();
        await r.HaltAsync();
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_every_attempt_of_a_retried_always_after_has_its_own_single_cleanup()
    {
        var p = Probe();
        p.Fail("work");
        var r = p.Runner(Doc(Node("outer", "retry", "{ times: 3, delay: 1 }", After("main", A("work", "work"), A("clean", "cleanup")))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, TimeSpan.FromSeconds(1)));
        Assert.Equal(3, p.StartsOf("work"));
        Assert.Equal(3, p.StartsOf("cleanup"));
    }

    // ---------------------------------------------------------------- halt (rule 3)

    [Fact]
    public async Task S12_AC4_halt_while_the_first_child_runs_cancels_it_and_runs_the_cleanup_once()
    {
        var p = Probe();
        p.Hold("work");
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.CancelledOf("work"));
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Equal(1, p.Finished["cleanup"]);
    }

    [Fact]
    public async Task S12_AC4_halt_twice_runs_the_cleanup_once()
    {
        var p = Probe();
        p.Hold("work");
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_two_halts_at_the_same_time_run_the_cleanup_once()
    {
        var p = Probe();
        p.Hold("work");
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        var both = Task.WhenAll(r.HaltAsync(), r.HaltAsync());
        await p.Advancing(both, TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_halt_before_the_first_tick_does_not_throw_and_runs_no_second_cleanup()
    {
        var p = Probe();
        p.Ok("work");
        var r = p.Runner(Simple);
        Assert.Null(await Record.ExceptionAsync(() => r.HaltAsync()));
        Assert.True(p.StartsOf("cleanup") <= 1);
    }

    [Fact]
    public async Task S12_AC4_first_child_ignoring_cancellation_is_waited_for_10_seconds_then_cleanup_runs_once_even_if_it_ends_later()
    {
        var p = Probe();
        var work = p.Hold("work", honourCancel: false);
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        var t0 = p.Time.GetUtcNow();
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        var waited = (p.Time.GetUtcNow() - t0).TotalSeconds;
        Assert.InRange(waited, 9, 12);                                 // rule 3: at most 10 s
        Assert.Equal(1, p.StartsOf("cleanup"));
        Assert.Equal(1, p.CancelledOf("work"));
        work.SetResult(new ActionResult(true));                        // the ignored task finally ends
        await Task.Delay(50);
        Assert.Equal(1, p.StartsOf("cleanup"));
        await r.HaltAsync();
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_first_child_that_ends_while_halting_does_not_cause_a_second_cleanup()
    {
        var p = Probe();
        var work = p.Hold("work", honourCancel: false);
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        var halt = r.HaltAsync();
        work.SetResult(new ActionResult(true));                        // ends in the middle of the halt
        await p.Advancing(halt, TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_a_cleanup_that_hangs_is_given_up_after_15_seconds_and_not_started_again()
    {
        var p = new TreeProbe();
        p.Ok("work");
        p.Hold("cleanup", honourCancel: false);
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("cleanup") == 1));
        var t0 = p.Time.GetUtcNow();
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        var waited = (p.Time.GetUtcNow() - t0).TotalSeconds;
        Assert.InRange(waited, 0, 17);
        Assert.Equal(1, p.StartsOf("cleanup"));
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_halt_while_the_first_child_ignores_cancellation_and_the_cleanup_hangs_ends_within_25_seconds()
    {
        var p = new TreeProbe();
        p.Hold("work", honourCancel: false);
        p.Hold("cleanup", honourCancel: false);
        var r = p.Runner(Simple);
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        var t0 = p.Time.GetUtcNow();
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.InRange((p.Time.GetUtcNow() - t0).TotalSeconds, 9, 27);   // 10 s + 15 s, with the step of the test clock
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    // ---------------------------------------------------------------- halt from inside the tree

    [Fact]
    public async Task S12_AC4_a_timeout_that_halts_the_always_after_leads_to_exactly_one_cleanup()
    {
        var p = Probe();
        p.Hold("work");
        var r = p.Runner(Doc(Node("limit", "timeout", "{ seconds: 5 }", After("main", A("work", "work"), A("clean", "cleanup")))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, TimeSpan.FromSeconds(1)));
        Assert.Equal(1, p.CancelledOf("work"));
        await Settle(() => p.StartsOf("cleanup") >= 1);                // in the tree or at the latest on halt
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_a_guard_that_turns_false_halts_the_running_always_after_and_the_cleanup_runs_once()
    {
        var p = Probe().Flag("go", true);
        p.Hold("work");
        var r = p.Runner(Doc(Node("g", "guarded_sequence", null, C("guard", "go"), After("main", A("work", "work"), A("clean", "cleanup")))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        p.Flags["go"] = false;
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, TimeSpan.FromSeconds(1)));
        Assert.Equal(1, p.CancelledOf("work"));
        await Settle(() => p.StartsOf("cleanup") >= 1);
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_nested_always_after_nodes_each_run_their_own_cleanup_once_on_halt()
    {
        var p = new TreeProbe();
        p.Hold("work");
        p.Ok("cleanup-inner");
        p.Ok("cleanup-outer");
        var inner = After("inner", A("work", "work"), A("ci", "cleanup-inner"));
        var r = p.Runner(Doc(After("outer", inner, A("co", "cleanup-outer"))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("work") == 1));
        await p.Advancing(r.HaltAsync(), TimeSpan.FromSeconds(1));
        Assert.Equal(1, p.StartsOf("cleanup-inner"));
        Assert.Equal(1, p.StartsOf("cleanup-outer"));
    }

    [Fact]
    public async Task S12_AC4_a_selector_that_never_reaches_a_running_always_after_runs_no_cleanup()
    {
        var p = Probe().Flag("never", false);
        p.Ok("work");
        var r = p.Runner(Doc(Node("sel", "selector", null, C("c", "never"), A("alt", "work"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        await r.HaltAsync();
        Assert.Equal(0, p.StartsOf("cleanup"));
    }

    [Fact]
    public async Task S12_AC4_cleanup_still_runs_when_the_first_child_throws_a_cancellation_exception_by_itself()
    {
        var p = Probe();
        p.Act("work", async (_, _) => { await Task.Yield(); throw new OperationCanceledException(); });
        var r = p.Runner(Simple);
        NodeStatus s = default;
        Assert.Null(await Record.ExceptionAsync(async () => s = await p.Drive(r)));
        Assert.NotEqual(NodeStatus.Running, s);
        Assert.Equal(1, p.StartsOf("cleanup"));
    }
}
