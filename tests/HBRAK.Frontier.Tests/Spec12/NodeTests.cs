using HBRAK.Frontier.Automation.Trees;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec12;

/// <summary>Spec 12 acceptance criteria 1, 2, 3 and 5, and rules 1, 2 and 5 (stub blocks, fake clock).</summary>
public sealed class NodeTests
{
    private static string Doc(string root) => "version: 1\nid: t\nroot: " + root + "\n";
    private static string A(string id, string name) => "{ id: " + id + ", type: action, name: " + name + " }";
    private static string C(string id, string name) => "{ id: " + id + ", type: condition, name: " + name + " }";
    private static string Node(string id, string type, string? p, params string[] kids) =>
        "{ id: " + id + ", type: " + type + (p == null ? "" : ", params: " + p) + ", children: [" + string.Join(", ", kids) + "] }";
    private static readonly TimeSpan Sec = TimeSpan.FromSeconds(1);

    // ---------------------------------------------------------------- AC1: one test per row

    [Fact]
    public async Task S12_AC1_sequence_runs_children_in_order_and_succeeds()
    {
        var p = new TreeProbe().Ok("a").Ok("b");
        var r = p.Runner(Doc(Node("s", "sequence", null, A("x", "a"), A("y", "b"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("a"));
        Assert.Equal(1, p.StartsOf("b"));
    }

    [Fact]
    public async Task S12_AC1_sequence_stops_at_the_first_failure()
    {
        var p = new TreeProbe().Ok("a").Fail("f").Ok("b");
        var r = p.Runner(Doc(Node("s", "sequence", null, A("x", "a"), A("y", "f"), A("z", "b"))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(0, p.StartsOf("b"));
    }

    [Fact]
    public async Task S12_AC1_sequence_resumes_at_the_running_child_without_rerunning_earlier_ones()
    {
        var p = new TreeProbe().Ok("a");
        var hold = p.Hold("h");
        var r = p.Runner(Doc(Node("s", "sequence", null, A("x", "a"), A("y", "h"))));
        for (var i = 0; i < 20; i++) { Assert.Equal(NodeStatus.Running, r.Tick()); await Task.Delay(1); }
        Assert.Equal(1, p.StartsOf("a"));
        Assert.Equal(1, p.StartsOf("h"));
        hold.SetResult(new ActionResult(true));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("a"));
    }

    [Fact]
    public async Task S12_AC1_guarded_sequence_succeeds_when_all_children_succeed()
    {
        var p = new TreeProbe().Flag("go", true).Ok("a");
        var r = p.Runner(Doc(Node("g", "guarded_sequence", null, C("c", "go"), A("x", "a"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
    }

    [Fact]
    public async Task S12_AC1_guarded_sequence_fails_on_the_first_failure()
    {
        var p = new TreeProbe().Flag("go", true).Fail("f").Ok("b");
        var r = p.Runner(Doc(Node("g", "guarded_sequence", null, C("c", "go"), A("x", "f"), A("y", "b"))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(0, p.StartsOf("b"));
    }

    [Fact]
    public async Task S12_AC1_selector_returns_the_first_child_that_does_not_fail()
    {
        var p = new TreeProbe().Fail("f").Ok("a").Ok("b");
        var r = p.Runner(Doc(Node("s", "selector", null, A("x", "f"), A("y", "a"), A("z", "b"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("a"));
        Assert.Equal(0, p.StartsOf("b"));
    }

    [Fact]
    public async Task S12_AC1_selector_fails_when_every_child_fails()
    {
        var p = new TreeProbe().Fail("f").Fail("g");
        var r = p.Runner(Doc(Node("s", "selector", null, A("x", "f"), A("y", "g"))));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
    }

    [Fact]
    public async Task S12_AC1_selector_resumes_at_the_running_child_and_does_not_retry_the_failed_one()
    {
        var p = new TreeProbe().Fail("f");
        var hold = p.Hold("h");
        var r = p.Runner(Doc(Node("s", "selector", null, A("x", "f"), A("y", "h"))));
        for (var i = 0; i < 20; i++) { Assert.Equal(NodeStatus.Running, r.Tick()); await Task.Delay(1); }
        Assert.Equal(1, p.StartsOf("f"));
        hold.SetResult(new ActionResult(true));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("f"));
    }

    [Fact]
    public async Task S12_AC1_invert_swaps_success_and_failure()
    {
        var p = new TreeProbe().Ok("a").Fail("f");
        Assert.Equal(NodeStatus.Failure, await p.Drive(p.Runner(Doc(Node("i", "invert", null, A("x", "a"))))));
        Assert.Equal(NodeStatus.Success, await p.Drive(p.Runner(Doc(Node("i", "invert", null, A("x", "f"))))));
    }

    [Fact]
    public async Task S12_AC1_retry_tries_times_attempts_in_total_with_delay_between_them()
    {
        var p = new TreeProbe().Fail("f");
        var r = p.Runner(Doc(Node("r", "retry", "{ times: 3, delay: 5 }", A("x", "f"))));
        var t0 = p.Time.GetUtcNow();
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, Sec));
        Assert.Equal(3, p.StartsOf("f"));
        Assert.True((p.Time.GetUtcNow() - t0).TotalSeconds >= 10 - 1e-6, "two delays of 5 s lie between three attempts");
    }

    [Fact]
    public async Task S12_AC1_retry_succeeds_as_soon_as_an_attempt_succeeds()
    {
        var p = new TreeProbe().Act("flaky", (n, _) => Task.FromResult(new ActionResult(n == 2)));
        var r = p.Runner(Doc(Node("r", "retry", "{ times: 5, delay: 1 }", A("x", "flaky"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r, Sec));
        Assert.Equal(2, p.StartsOf("flaky"));
    }

    [Fact]
    public async Task S12_AC1_repeat_until_repeats_the_child_until_the_condition_is_true_then_succeeds()
    {
        var p = new TreeProbe().Flag("done", false);
        p.Act("step", (n, _) => { if (n >= 3) p.Flags["done"] = true; return Task.FromResult(new ActionResult(true)); });
        var r = p.Runner(Doc(Node("u", "repeat_until", "{ condition: done, delay: 1 }", A("x", "step"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r, Sec));
        Assert.Equal(3, p.StartsOf("step"));
    }

    [Fact]
    public async Task S12_AC1_repeat_until_ends_with_success_when_the_child_fails()
    {
        var p = new TreeProbe().Flag("done", false);
        p.Act("step", (n, _) => Task.FromResult(new ActionResult(n < 2)));
        var r = p.Runner(Doc(Node("u", "repeat_until", "{ condition: done, delay: 1 }", A("x", "step"))));
        Assert.Equal(NodeStatus.Success, await p.Drive(r, Sec));
        Assert.Equal(2, p.StartsOf("step"));
    }

    [Fact]
    public async Task S12_AC1_timeout_halts_the_child_and_fails_after_the_given_seconds()
    {
        var p = new TreeProbe();
        p.Hold("h");
        var r = p.Runner(Doc(Node("t", "timeout", "{ seconds: 10 }", A("x", "h"))));
        var t0 = p.Time.GetUtcNow();
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, Sec));
        Assert.InRange((p.Time.GetUtcNow() - t0).TotalSeconds, 9, 12);
        Assert.Equal(1, p.CancelledOf("h"));
    }

    [Fact]
    public async Task S12_AC1_timeout_passes_on_the_childs_result_when_it_ends_in_time()
    {
        var p = new TreeProbe().Ok("a");
        Assert.Equal(NodeStatus.Success, await p.Drive(p.Runner(Doc(Node("t", "timeout", "{ seconds: 10 }", A("x", "a")))), Sec));
        var q = new TreeProbe().Fail("f");
        Assert.Equal(NodeStatus.Failure, await q.Drive(q.Runner(Doc(Node("t", "timeout", "{ seconds: 10 }", A("x", "f")))), Sec));
        Assert.Equal(0, q.CancelledOf("f"));
    }

    [Fact]
    public void S12_AC1_condition_is_never_running()
    {
        var p = new TreeProbe().Flag("yes", true).Flag("no", false);
        Assert.Equal(NodeStatus.Success, p.Runner(Doc(C("c", "yes"))).Tick());
        Assert.Equal(NodeStatus.Failure, p.Runner(Doc(C("c", "no"))).Tick());
    }

    [Fact]
    public async Task S12_AC1_action_is_running_until_its_task_ends_then_gives_its_result()
    {
        var p = new TreeProbe();
        var hold = p.Hold("h");
        var r = p.Runner(Doc(A("x", "h")));
        Assert.Equal(NodeStatus.Running, r.Tick());
        hold.SetResult(new ActionResult(false, "no luck"));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
    }

    // ---------------------------------------------------------------- AC2, AC3

    [Fact]
    public async Task S12_AC2_an_action_taking_three_ticks_is_started_once()
    {
        var p = new TreeProbe();
        var hold = p.Hold("h");
        var r = p.Runner(Doc(A("x", "h")));
        for (var i = 0; i < 3; i++) { Assert.Equal(NodeStatus.Running, r.Tick()); await Task.Delay(2); }
        Assert.Equal(1, p.StartsOf("h"));
        hold.SetResult(new ActionResult(true));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(1, p.StartsOf("h"));
    }

    [Fact]
    public async Task S12_AC3_guarded_sequence_cancels_a_running_action_when_an_earlier_condition_becomes_false()
    {
        var p = new TreeProbe().Flag("go", true);
        p.Hold("h");
        var r = p.Runner(Doc(Node("g", "guarded_sequence", null, C("c", "go"), A("x", "h"))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("h") == 1));
        Assert.Equal(0, p.CancelledOf("h"));
        p.Flags["go"] = false;
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
        Assert.Equal(1, p.CancelledOf("h"));
    }

    [Fact]
    public async Task S12_AC3_a_plain_sequence_does_not_test_earlier_conditions_again()
    {
        var p = new TreeProbe().Flag("go", true);
        var hold = p.Hold("h");
        var r = p.Runner(Doc(Node("s", "sequence", null, C("c", "go"), A("x", "h"))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("h") == 1));
        p.Flags["go"] = false;
        for (var i = 0; i < 5; i++) { Assert.Equal(NodeStatus.Running, r.Tick()); await Task.Delay(1); }
        Assert.Equal(0, p.CancelledOf("h"));
        hold.SetResult(new ActionResult(true));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
    }

    // ---------------------------------------------------------------- AC5: the fake clock

    [Fact]
    public async Task S12_AC5_timeout_does_not_fire_while_the_fake_clock_stands_still()
    {
        var p = new TreeProbe();
        p.Hold("h");
        var r = p.Runner(Doc(Node("t", "timeout", "{ seconds: 10 }", A("x", "h"))));
        for (var i = 0; i < 30; i++) { Assert.Equal(NodeStatus.Running, r.Tick()); await Task.Delay(2); }
        p.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(NodeStatus.Running, r.Tick());
        p.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeStatus.Failure, await p.Drive(r));
    }

    [Fact]
    public async Task S12_AC5_retry_waits_for_the_fake_clock_between_attempts()
    {
        var p = new TreeProbe().Fail("f");
        var r = p.Runner(Doc(Node("r", "retry", "{ times: 2, delay: 5 }", A("x", "f"))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("f") == 1));
        for (var i = 0; i < 30; i++) { r.Tick(); await Task.Delay(2); }          // clock stands still
        Assert.Equal(1, p.StartsOf("f"));
        p.Time.Advance(TimeSpan.FromSeconds(5));
        var t0 = p.Time.GetUtcNow();
        Assert.Equal(NodeStatus.Failure, await p.Drive(r, Sec));       // the second attempt is the last: no further delay
        Assert.Equal(2, p.StartsOf("f"));
        Assert.True((p.Time.GetUtcNow() - t0).TotalSeconds < 5, "no delay after the last attempt: 'between them'");
    }

    [Fact]
    public async Task S12_AC5_repeat_until_waits_for_the_fake_clock_between_rounds()
    {
        var p = new TreeProbe().Flag("done", false).Ok("step");
        var r = p.Runner(Doc(Node("u", "repeat_until", "{ condition: done, delay: 30 }", A("x", "step"))));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("step") == 1));
        for (var i = 0; i < 30; i++) { r.Tick(); await Task.Delay(2); }
        Assert.Equal(1, p.StartsOf("step"));
        p.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(await p.TickUntil(r, () => p.StartsOf("step") == 2));
    }

    // ---------------------------------------------------------------- rules 1, 2, 5

    [Fact]
    public async Task S12_R1_a_finished_tree_starts_over_on_the_next_tick()
    {
        var p = new TreeProbe().Ok("a");
        var r = p.Runner(Doc(A("x", "a")));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(NodeStatus.Success, await p.Drive(r));
        Assert.Equal(2, p.StartsOf("a"));
    }

    [Fact]
    public void S12_R2_an_exception_in_a_condition_is_a_failure_with_the_message_as_note()
    {
        var p = new TreeProbe();
        p.Blocks.Condition("explode", "throws", (_, _) => throw new InvalidOperationException("kaboom"));
        var r = p.Runner(Doc(C("c", "explode")));
        NodeStatus s = default;
        Assert.Null(Record.Exception(() => s = r.Tick()));
        Assert.Equal(NodeStatus.Failure, s);
        Assert.Contains(p.Traces, t => t.NodeId == "c" && t.Status == NodeStatus.Failure && (t.Note ?? "").Contains("kaboom"));
    }

    [Fact]
    public async Task S12_R2_an_exception_in_an_action_is_a_failure_and_never_leaves_tick()
    {
        var p = new TreeProbe();
        p.Act("explode", (_, _) => throw new InvalidOperationException("kaboom"));
        var r = p.Runner(Doc(A("x", "explode")));
        NodeStatus s = default;
        Assert.Null(await Record.ExceptionAsync(async () => s = await p.Drive(r)));
        Assert.Equal(NodeStatus.Failure, s);
    }

    [Fact]
    public async Task S12_R5_trace_is_called_only_when_a_nodes_status_changes()
    {
        var p = new TreeProbe();
        var hold = p.Hold("h");
        var r = p.Runner(Doc(Node("s", "sequence", null, A("x", "h"))));
        for (var i = 0; i < 15; i++) { r.Tick(); await Task.Delay(1); }
        Assert.Equal(1, p.Traces.Count(t => t.NodeId == "x" && t.Status == NodeStatus.Running));
        Assert.Equal(1, p.Traces.Count(t => t.NodeId == "s" && t.Status == NodeStatus.Running));
        hold.SetResult(new ActionResult(true));
        await p.Drive(r);
        Assert.Equal(1, p.Traces.Count(t => t.NodeId == "x" && t.Status == NodeStatus.Success));
        Assert.All(p.Traces, t => Assert.Equal("t", t.TreeId));
        Assert.DoesNotContain(p.Traces.Zip(p.Traces.Skip(1)), pair => pair.First == pair.Second);
    }
}
