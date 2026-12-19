using System.Collections.Concurrent;
using HBRAK.Frontier.Automation.Trees;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Tests.Support;

public sealed class EmptyServices : IServiceProvider { public object? GetService(Type serviceType) => null; }

/// <summary>Stub blocks for tree tests: counted actions and conditions whose behaviour the test scripts, a fake clock, and a trace list.</summary>
public sealed class TreeProbe
{
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    public TreeBlocks Blocks { get; } = new();
    public ConcurrentDictionary<string, int> Starts { get; } = new();
    public ConcurrentDictionary<string, int> Cancelled { get; } = new();
    public ConcurrentDictionary<string, int> Finished { get; } = new();
    public ConcurrentDictionary<string, bool> Flags { get; } = new();
    public List<TreeTrace> Traces { get; } = new();
    public Dictionary<string, object?> Blackboard { get; } = new();

    public int StartsOf(string name) => Starts.TryGetValue(name, out var n) ? n : 0;
    public int CancelledOf(string name) => Cancelled.TryGetValue(name, out var n) ? n : 0;

    /// <summary>An action whose behaviour is given by the test. The delegate gets the 1-based call number and the cancellation token.</summary>
    public TreeProbe Act(string name, Func<int, CancellationToken, Task<ActionResult>> run)
    {
        Blocks.Action(name, "test action " + name, (ctx, args, ct) =>
        {
            var n = Starts.AddOrUpdate(name, 1, (_, v) => v + 1);
            ct.Register(() => Cancelled.AddOrUpdate(name, 1, (_, v) => v + 1));
            return run(n, ct);
        });
        return this;
    }

    public TreeProbe Ok(string name) => Act(name, (_, _) => Task.FromResult(new ActionResult(true)));
    public TreeProbe Fail(string name) => Act(name, (_, _) => Task.FromResult(new ActionResult(false, "failed on purpose")));

    /// <summary>An action that stays running until the returned source is completed (cancellation is honoured when <paramref name="honourCancel"/>).</summary>
    public TaskCompletionSource<ActionResult> Hold(string name, bool honourCancel = true)
    {
        var tcs = new TaskCompletionSource<ActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Act(name, (_, ct) =>
        {
            if (honourCancel) ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        });
        return tcs;
    }

    public TreeProbe Flag(string name, bool initial)
    {
        Flags[name] = initial;
        Blocks.Condition(name, "test condition " + name, (_, _) => Flags[name]);
        return this;
    }

    public TreeRunner Runner(string yaml)
    {
        var result = TreeLoader.Load(yaml, "test.yaml", Blocks);
        if (result.Tree == null) throw new InvalidOperationException("tree did not load: " + string.Join(" | ", result.Errors));
        var ctx = new TreeContext { Time = Time, Services = new EmptyServices(), Blackboard = Blackboard, Trace = t => { lock (Traces) Traces.Add(t); } };
        return new TreeRunner(result.Tree, ctx);
    }

    /// <summary>Ticks until the tree stops running. The fake clock moves by <paramref name="step"/> each round; real time only lets action tasks run.</summary>
    public async Task<NodeStatus> Drive(TreeRunner runner, TimeSpan? step = null, int maxRounds = 4000)
    {
        for (var i = 0; i < maxRounds; i++)
        {
            var s = runner.Tick();
            if (s != NodeStatus.Running) return s;
            if (step is { } d) Time.Advance(d);
            await Task.Delay(1);
        }
        throw new TimeoutException("tree still running after " + maxRounds + " rounds");
    }

    /// <summary>Ticks while still running until <paramref name="until"/> holds (or the rounds run out).</summary>
    public async Task<bool> TickUntil(TreeRunner runner, Func<bool> until, TimeSpan? step = null, int maxRounds = 2000)
    {
        for (var i = 0; i < maxRounds; i++)
        {
            if (until()) return true;
            runner.Tick();
            if (step is { } d) Time.Advance(d);
            await Task.Delay(1);
        }
        return until();
    }

    /// <summary>Awaits a task while moving the fake clock; fails the test if it does not end.</summary>
    public async Task<T> Advancing<T>(Task<T> task, TimeSpan step, int maxRounds = 4000)
    {
        for (var i = 0; i < maxRounds; i++)
        {
            if (task.IsCompleted) return await task;
            Time.Advance(step);
            await Task.Delay(1);
        }
        throw new TimeoutException("task did not complete while the clock advanced");
    }

    public async Task Advancing(Task task, TimeSpan step, int maxRounds = 4000)
    {
        for (var i = 0; i < maxRounds; i++)
        {
            if (task.IsCompleted) { await task; return; }
            Time.Advance(step);
            await Task.Delay(1);
        }
        throw new TimeoutException("task did not complete while the clock advanced");
    }
}
