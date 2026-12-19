namespace HBRAK.Frontier.App.Discord;

/// <summary>All sending runs here, on its own loop: callers never wait for Discord. At most 100 waiting items (the oldest routine one is dropped first);
/// an error is logged once, then the same item is tried again with growing pauses up to 5 minutes.</summary>
public sealed class DiscordSender : IAsyncDisposable
{
    public const int Capacity = 100;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(5);

    private sealed class Item
    {
        public required Func<IDiscordLink, CancellationToken, Task<long>> Run;
        public bool Routine;
        public bool InFlight;
        public readonly TaskCompletionSource<long?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IDiscordLink _link;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly Func<string, string> _scrub;
    private readonly object _lock = new();
    private readonly LinkedList<Item> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private bool _errorLogged;

    public DiscordSender(IDiscordLink link, TimeProvider time, Action<string> log, Func<string, string> scrub)
    {
        _link = link;
        _time = time;
        _log = log;
        _scrub = scrub;
        _loop = Task.Run(LoopAsync);
    }

    public int Waiting { get { lock (_lock) return _queue.Count; } }

    /// <summary>Completes with the message id, or null when the item was dropped or the sender stopped.</summary>
    public Task<long?> SendAsync(string text, IReadOnlyList<DiscordButton> buttons, bool routine)
        => Enqueue((l, ct) => l.SendAsync(text, buttons, ct), routine);

    public Task EditAsync(long messageId, string text, IReadOnlyList<DiscordButton> buttons, bool routine = false)
        => Enqueue(async (l, ct) => { await l.EditAsync(messageId, text, buttons, ct).ConfigureAwait(false); return 0; }, routine);

    private Task<long?> Enqueue(Func<IDiscordLink, CancellationToken, Task<long>> run, bool routine)
    {
        var item = new Item { Run = run, Routine = routine };
        Item? dropped = null;
        lock (_lock)
        {
            if (_queue.Count >= Capacity)
            {
                dropped = Oldest(i => i.Routine && !i.InFlight) ?? Oldest(i => !i.InFlight);
                if (dropped is not null) _queue.Remove(dropped);
            }
            _queue.AddLast(item);
        }
        dropped?.Result.TrySetResult(null);
        _signal.Release();
        return item.Result.Task;
    }

    private Item? Oldest(Func<Item, bool> p) { foreach (var i in _queue) if (p(i)) return i; return null; }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                Item? it;
                lock (_lock) { it = _queue.First?.Value; if (it is not null) it.InFlight = true; }
                if (it is null) continue;
                int attempt = 0;
                while (true)
                {
                    try
                    {
                        long id = await it.Run(_link, ct).WaitAsync(CallTimeout, _time, ct).ConfigureAwait(false);
                        lock (_lock) _queue.Remove(it);
                        it.Result.TrySetResult(id);
                        _errorLogged = false;
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { it.Result.TrySetResult(null); return; }
                    catch (Exception e)
                    {
                        if (!_errorLogged) { _errorLogged = true; Log("Discord: sending failed (" + e.GetType().Name + ": " + e.Message + "); trying again with growing pauses."); }
                        var pause = TimeSpan.FromSeconds(Math.Min(MaxPause.TotalSeconds, Math.Pow(2, Math.Min(attempt, 10))));
                        attempt++;
                        await Task.Delay(pause, _time, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Log(string text) { try { _log(_scrub(text)); } catch (Exception) { } }

    /// <summary>At the end: waits for the queue, at most <paramref name="max"/>.</summary>
    public async Task DrainAsync(TimeSpan max)
    {
        try
        {
            using var cts = new CancellationTokenSource(max);   // wall clock: the end of the app must not depend on the clock of the tests
            while (Waiting > 0) await Task.Delay(TimeSpan.FromMilliseconds(50), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        List<Item> rest;
        lock (_lock) { rest = [.. _queue]; _queue.Clear(); }
        foreach (var r in rest) r.Result.TrySetResult(null);
        _cts.Dispose();
    }
}
