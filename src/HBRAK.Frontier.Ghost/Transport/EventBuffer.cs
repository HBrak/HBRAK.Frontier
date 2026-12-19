using System.Globalization;
using System.Text.Json;

namespace HBRAK.Frontier.Ghost.Transport;

/// <summary>
/// Bounded event queue for one consumer. When full, the oldest data event is replaced by a gap marker (neighbouring gaps merge), which is read as
/// <c>$overflow</c> at exactly that point. Control events ($connected, $disconnected) are never dropped and never counted.
/// </summary>
internal sealed class EventBuffer
{
    private sealed class Entry
    {
        public GhostEvent? Event;
        public bool Control;
        public int Dropped;   // > 0: a gap
    }

    private readonly object _lock = new();
    private readonly LinkedList<Entry> _list = new();
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private int _data;
    private bool _completed;
    private TaskCompletionSource? _waiter;

    public EventBuffer(int capacity, TimeProvider time)
    {
        _capacity = capacity;
        _time = time;
    }

    public void Add(GhostEvent ev, bool control)
    {
        TaskCompletionSource? wake;
        lock (_lock)
        {
            _list.AddLast(new Entry { Event = ev, Control = control });
            if (!control)
            {
                _data++;
                if (_data > _capacity) DropOldestData();
            }
            wake = _waiter;
            _waiter = null;
        }
        wake?.TrySetResult();
    }

    public void Complete()
    {
        TaskCompletionSource? wake;
        lock (_lock)
        {
            _completed = true;
            wake = _waiter;
            _waiter = null;
        }
        wake?.TrySetResult();
    }

    private void DropOldestData()
    {
        for (var node = _list.First; node is not null; node = node.Next)
        {
            var e = node.Value;
            if (e.Dropped > 0 || e.Control) continue;
            _data--;
            e.Event = null;
            e.Dropped = 1;
            if (node.Previous is { Value.Dropped: > 0 } prev)
            {
                prev.Value.Dropped += e.Dropped;
                _list.Remove(node);
                node = prev;
            }
            if (node.Next is { Value.Dropped: > 0 } next)
            {
                node.Value.Dropped += next.Value.Dropped;
                _list.Remove(next);
            }
            return;
        }
    }

    /// <summary>Waits for an entry. False when the buffer is completed and empty.</summary>
    public async Task<bool> WaitToReadAsync(CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_list.Count > 0) return true;
                if (_completed) return false;
                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public bool TryRead(out GhostEvent ev)
    {
        lock (_lock)
        {
            if (_list.First is not { } node)
            {
                ev = null!;
                return false;
            }
            _list.RemoveFirst();
            var e = node.Value;
            if (e.Dropped > 0)
            {
                using var doc = JsonDocument.Parse("{\"dropped\":" + e.Dropped.ToString(CultureInfo.InvariantCulture) + "}");
                ev = new GhostEvent("$overflow", _time.GetUtcNow(), doc.RootElement.Clone());
            }
            else
            {
                if (!e.Control) _data--;
                ev = e.Event!;
            }
            return true;
        }
    }
}
