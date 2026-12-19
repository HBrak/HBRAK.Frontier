using System.Globalization;

namespace HBRAK.Frontier.Automation.Trees;

/// <summary>Shared services of one running tree.</summary>
internal sealed class TreeRuntime(string treeId, TreeContext ctx)
{
    public static readonly TimeSpan ActionHaltWait = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CleanupPoll = TimeSpan.FromMilliseconds(50);

    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string TreeId { get; } = treeId;
    public TreeContext Ctx { get; } = ctx;
    public TimeProvider Time => Ctx.Time ?? TimeProvider.System;

    /// <summary>Completes the next time any action task ends.</summary>
    public Task NextSignal => _signal.Task;

    public void Signal() => Interlocked.Exchange(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public void Trace(TreeTrace t)
    {
        var cb = Ctx.Trace;
        if (cb == null) return;
        try { cb(t); } catch { /* a faulty observer must not break the tree */ }
    }

    /// <summary>Waits for the task, but at most the limit (on the tree's clock). Never throws.</summary>
    public async Task WaitAsync(Task t, TimeSpan limit)
    {
        if (t.IsCompleted) return;
        using var stop = new CancellationTokenSource();
        var delay = Task.Delay(limit, Time, stop.Token);
        await Task.WhenAny(t, delay).ConfigureAwait(false);
        stop.Cancel();
    }
}

internal abstract class Node
{
    private NodeStatus? _traced;
    private Task? _pending;
    private NodeStatus _pendingStatus;
    private string? _pendingNote;
    private Task? _halt;

    protected Node(NodeDefinition def, TreeRuntime rt)
    {
        Def = def;
        Rt = rt;
    }

    public NodeDefinition Def { get; }
    protected TreeRuntime Rt { get; }
    protected string? Note { get; set; }
    public string? LastNote => Note;

    public NodeStatus Tick()
    {
        NodeStatus s;
        Note = null;
        try
        {
            if (_pending != null)
            {
                if (!_pending.IsCompleted) s = NodeStatus.Running;
                else
                {
                    _pending = null;
                    s = _pendingStatus;
                    Note = _pendingNote;
                }
            }
            else s = TickCore();
        }
        catch (Exception e)
        {
            s = NodeStatus.Failure;
            Note = e.Message;
        }
        if (_traced != s)
        {
            _traced = s;
            Rt.Trace(new TreeTrace(Rt.TreeId, Def.Id, s, Note));
        }
        return s;
    }

    protected abstract NodeStatus TickCore();
    protected virtual void ResetState() { }
    protected abstract Task HaltCore();

    /// <summary>Ends this node with a result once the given halt is done: at once if it already is, otherwise Running until then.</summary>
    protected NodeStatus FinishAfter(Task halt, NodeStatus status, string? note)
    {
        ResetState();
        Note = note;
        if (halt.IsCompleted) return status;
        _pending = halt;
        _pendingStatus = status;
        _pendingNote = note;
        return NodeStatus.Running;
    }

    /// <summary>Cancels what runs below and waits for it. The cancelling starts before this returns. Safe to call twice.</summary>
    public Task HaltAsync()
    {
        if (_halt is { IsCompleted: false }) return _halt;
        return _halt = HaltWrapper();
    }

    private async Task HaltWrapper()
    {
        try
        {
            var p = _pending;
            if (p != null)
            {
                await p.ConfigureAwait(false);
                _pending = null;
            }
            await HaltCore().ConfigureAwait(false);
        }
        catch
        {
            // halting must never throw
        }
        finally
        {
            _traced = null;
        }
    }
}

internal sealed class ConditionNode(NodeDefinition def, TreeRuntime rt) : Node(def, rt)
{
    private readonly NodeBinding _b = def.Binding ?? throw new InvalidOperationException("the tree was not made by TreeLoader");

    protected override NodeStatus TickCore() => _b.Condition!.Test(Rt.Ctx, _b.Args) ? NodeStatus.Success : NodeStatus.Failure;
    protected override Task HaltCore() => Task.CompletedTask;
}

internal sealed class ActionNode(NodeDefinition def, TreeRuntime rt) : Node(def, rt)
{
    private readonly NodeBinding _b = def.Binding ?? throw new InvalidOperationException("the tree was not made by TreeLoader");
    private Task<ActionResult>? _task;
    private CancellationTokenSource? _cts;

    protected override NodeStatus TickCore()
    {
        if (_task == null)
        {
            var cts = new CancellationTokenSource();
            Task<ActionResult>? t;
            try
            {
                t = _b.Action!.Run(Rt.Ctx, _b.Args, cts.Token);
            }
            catch (Exception e)
            {
                cts.Dispose();
                Note = e.Message;
                return NodeStatus.Failure;
            }
            if (t == null)
            {
                cts.Dispose();
                Note = "the action returned no task";
                return NodeStatus.Failure;
            }
            _cts = cts;
            _task = t;
            var rt = Rt;
            t.ContinueWith(static (done, state) =>
            {
                _ = done.Exception;   // observed
                ((TreeRuntime)state!).Signal();
            }, rt, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (!_task.IsCompleted) return NodeStatus.Running;

        var finished = _task;
        _cts?.Dispose();
        _task = null;
        _cts = null;
        if (finished.IsFaulted)
        {
            Note = finished.Exception!.GetBaseException().Message;
            return NodeStatus.Failure;
        }
        if (finished.IsCanceled)
        {
            Note = "cancelled";
            return NodeStatus.Failure;
        }
        var r = finished.Result;
        if (r == null)
        {
            Note = "the action returned no result";
            return NodeStatus.Failure;
        }
        Note = r.Note;
        return r.Ok ? NodeStatus.Success : NodeStatus.Failure;
    }

    protected override async Task HaltCore()
    {
        var task = _task;
        var cts = _cts;
        _task = null;
        _cts = null;
        if (task == null) return;
        try { cts?.Cancel(); } catch { /* a cancellation callback threw; the task is still abandoned below */ }
        await Rt.WaitAsync(task, TreeRuntime.ActionHaltWait).ConfigureAwait(false);
        if (task.IsCompleted) cts?.Dispose();   // otherwise the stubborn task may still use the token
    }
}

internal abstract class Composite(NodeDefinition def, TreeRuntime rt, Node[] kids) : Node(def, rt)
{
    protected Node[] Kids { get; } = kids;

    protected override async Task HaltCore()
    {
        foreach (var k in Kids) await k.HaltAsync().ConfigureAwait(false);
        ResetState();
    }
}

internal sealed class SequenceNode(NodeDefinition def, TreeRuntime rt, Node[] kids, bool guarded) : Composite(def, rt, kids)
{
    private int _idx;

    protected override void ResetState() => _idx = 0;

    protected override NodeStatus TickCore()
    {
        if (guarded)
            for (int j = 0; j < _idx; j++)
            {
                if (Kids[j].Def.Type != "condition") continue;
                if (Kids[j].Tick() == NodeStatus.Success) continue;
                string note = $"guard '{Kids[j].Def.Id}' failed";
                return FinishAfter(Kids[_idx].HaltAsync(), NodeStatus.Failure, note);
            }
        while (_idx < Kids.Length)
        {
            var s = Kids[_idx].Tick();
            if (s == NodeStatus.Running) return NodeStatus.Running;
            if (s == NodeStatus.Failure)
            {
                string? n = Kids[_idx].LastNote;
                ResetState();
                Note = n;
                return NodeStatus.Failure;
            }
            _idx++;
        }
        ResetState();
        return NodeStatus.Success;
    }
}

internal sealed class SelectorNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    private int _idx;

    protected override void ResetState() => _idx = 0;

    protected override NodeStatus TickCore()
    {
        while (_idx < Kids.Length)
        {
            var s = Kids[_idx].Tick();
            if (s == NodeStatus.Running) return NodeStatus.Running;
            if (s == NodeStatus.Success)
            {
                ResetState();
                return NodeStatus.Success;
            }
            _idx++;
        }
        string? n = Kids[^1].LastNote;
        ResetState();
        Note = n;
        return NodeStatus.Failure;
    }
}

internal sealed class InvertNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    protected override NodeStatus TickCore() => Kids[0].Tick() switch
    {
        NodeStatus.Success => NodeStatus.Failure,
        NodeStatus.Failure => NodeStatus.Success,
        _ => NodeStatus.Running,
    };
}

internal sealed class RetryNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    private readonly NodeBinding _b = def.Binding!;
    private int _attempts;
    private DateTimeOffset? _waitUntil;

    protected override void ResetState()
    {
        _attempts = 0;
        _waitUntil = null;
    }

    protected override NodeStatus TickCore()
    {
        if (_waitUntil is { } w)
        {
            if (Rt.Time.GetUtcNow() < w) return NodeStatus.Running;
            _waitUntil = null;
        }
        while (true)
        {
            var s = Kids[0].Tick();
            if (s == NodeStatus.Running) return NodeStatus.Running;
            if (s == NodeStatus.Success)
            {
                ResetState();
                return NodeStatus.Success;
            }
            _attempts++;
            if (_attempts >= _b.Times)
            {
                string note = $"failed {_attempts.ToString(CultureInfo.InvariantCulture)} times" + (Kids[0].LastNote is { } n ? ": " + n : "");
                ResetState();
                Note = note;
                return NodeStatus.Failure;
            }
            if (_b.Delay > TimeSpan.Zero)
            {
                _waitUntil = Rt.Time.GetUtcNow() + _b.Delay;
                return NodeStatus.Running;
            }
        }
    }
}

internal sealed class RepeatUntilNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    private readonly NodeBinding _b = def.Binding!;
    private bool _started;
    private DateTimeOffset? _waitUntil;

    protected override void ResetState()
    {
        _started = false;
        _waitUntil = null;
    }

    protected override NodeStatus TickCore()
    {
        if (_waitUntil is { } w)
        {
            if (Rt.Time.GetUtcNow() < w) return NodeStatus.Running;
            _waitUntil = null;
        }
        if (!_started)
        {
            _started = true;
            if (_b.Until!.Test(Rt.Ctx, _b.UntilArgs))
            {
                ResetState();
                return NodeStatus.Success;
            }
        }
        var s = Kids[0].Tick();
        if (s == NodeStatus.Running) return NodeStatus.Running;
        if (s == NodeStatus.Failure)
        {
            ResetState();
            Note = "child failed";
            return NodeStatus.Success;
        }
        if (_b.Until!.Test(Rt.Ctx, _b.UntilArgs))
        {
            ResetState();
            return NodeStatus.Success;
        }
        if (_b.Delay > TimeSpan.Zero) _waitUntil = Rt.Time.GetUtcNow() + _b.Delay;
        return NodeStatus.Running;   // the next round starts on the next tick
    }
}

internal sealed class TimeoutNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    private readonly NodeBinding _b = def.Binding!;
    private DateTimeOffset? _start;

    protected override void ResetState() => _start = null;

    protected override NodeStatus TickCore()
    {
        var now = Rt.Time.GetUtcNow();
        _start ??= now;
        var s = Kids[0].Tick();
        if (s != NodeStatus.Running)
        {
            string? n = Kids[0].LastNote;
            ResetState();
            Note = n;
            return s;
        }
        if (now - _start.Value >= _b.Timeout)
            return FinishAfter(Kids[0].HaltAsync(), NodeStatus.Failure, $"timed out after {_b.Timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s");
        return NodeStatus.Running;
    }
}

internal sealed class AlwaysAfterNode(NodeDefinition def, TreeRuntime rt, Node[] kids) : Composite(def, rt, kids)
{
    private enum Phase { Idle, Main, Cleanup }

    private Phase _phase;
    private NodeStatus _saved;
    private string? _savedNote;

    protected override void ResetState()
    {
        _phase = Phase.Idle;
        _saved = NodeStatus.Failure;
        _savedNote = null;
    }

    protected override NodeStatus TickCore()
    {
        if (_phase == Phase.Idle) _phase = Phase.Main;
        if (_phase == Phase.Main)
        {
            var s = Kids[0].Tick();
            if (s == NodeStatus.Running) return NodeStatus.Running;
            _saved = s;
            _savedNote = Kids[0].LastNote;
            _phase = Phase.Cleanup;
        }
        if (Kids[1].Tick() == NodeStatus.Running) return NodeStatus.Running;
        var result = _saved;
        string? note = _savedNote;
        ResetState();
        Note = note;
        return result;
    }

    protected override async Task HaltCore()
    {
        if (_phase == Phase.Idle) return;
        if (_phase == Phase.Main)
        {
            _phase = Phase.Cleanup;   // set first: from here on the clean-up is owed, whatever happens to the main child
            _saved = NodeStatus.Failure;
            await Kids[0].HaltAsync().ConfigureAwait(false);
        }
        await DriveCleanup().ConfigureAwait(false);
        ResetState();
    }

    /// <summary>Ticks the clean-up child until it ends, for at most 15 s, without any outside ticking.</summary>
    private async Task DriveCleanup()
    {
        using var stop = new CancellationTokenSource();
        var limit = Task.Delay(TreeRuntime.CleanupLimit, Rt.Time, stop.Token);
        try
        {
            while (true)
            {
                var signal = Rt.NextSignal;   // taken before the tick so that a completion during it is not missed
                if (Kids[1].Tick() != NodeStatus.Running) return;
                using var pollStop = new CancellationTokenSource();
                var poll = Task.Delay(TreeRuntime.CleanupPoll, Rt.Time, pollStop.Token);
                await Task.WhenAny(signal, poll, limit).ConfigureAwait(false);
                pollStop.Cancel();
                if (limit.IsCompleted)
                {
                    _ = Kids[1].HaltAsync();   // out of time: cancel it and move on
                    return;
                }
            }
        }
        finally
        {
            stop.Cancel();
        }
    }
}

internal static class NodeFactory
{
    public static Node Build(NodeDefinition d, TreeRuntime rt)
    {
        var kids = d.Children.Select(c => Build(c, rt)).ToArray();
        if (d.Binding == null) throw new InvalidOperationException($"node '{d.Id}' was not made by TreeLoader");
        return d.Type switch
        {
            "condition" => new ConditionNode(d, rt),
            "action" => new ActionNode(d, rt),
            "sequence" => new SequenceNode(d, rt, kids, false),
            "guarded_sequence" => new SequenceNode(d, rt, kids, true),
            "selector" => new SelectorNode(d, rt, kids),
            "invert" => new InvertNode(d, rt, kids),
            "retry" => new RetryNode(d, rt, kids),
            "repeat_until" => new RepeatUntilNode(d, rt, kids),
            "timeout" => new TimeoutNode(d, rt, kids),
            "always_after" => new AlwaysAfterNode(d, rt, kids),
            _ => throw new InvalidOperationException($"unknown node type '{d.Type}'"),
        };
    }
}
