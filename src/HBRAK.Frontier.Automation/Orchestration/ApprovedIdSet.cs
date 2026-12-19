using System.Collections;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>The ids of goals, blueprint needs and errands the policy treats as approved (spec 04). Filled by the orchestrator each pass; safe to read from any thread.</summary>
public sealed class ApprovedIdSet : IReadOnlySet<string>
{
    private readonly object _lock = new();
    private HashSet<string> _items = new(StringComparer.Ordinal);

    public void Add(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            var next = new HashSet<string>(_items, StringComparer.Ordinal);
            foreach (var id in ids) next.Add(id);
            _items = next;
        }
    }

    private HashSet<string> Snapshot() { lock (_lock) return _items; }   // replaced, never mutated
    public int Count => Snapshot().Count;
    public bool Contains(string item) => Snapshot().Contains(item);
    public bool IsProperSubsetOf(IEnumerable<string> other) => Snapshot().IsProperSubsetOf(other);
    public bool IsProperSupersetOf(IEnumerable<string> other) => Snapshot().IsProperSupersetOf(other);
    public bool IsSubsetOf(IEnumerable<string> other) => Snapshot().IsSubsetOf(other);
    public bool IsSupersetOf(IEnumerable<string> other) => Snapshot().IsSupersetOf(other);
    public bool Overlaps(IEnumerable<string> other) => Snapshot().Overlaps(other);
    public bool SetEquals(IEnumerable<string> other) => Snapshot().SetEquals(other);
    public IEnumerator<string> GetEnumerator() => Snapshot().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Places the user said yes to in this session ("Mine Bitumen at X?"). Shared by the orchestrator and the mining job; never saved.</summary>
public sealed class SessionApprovals
{
    private readonly object _lock = new();
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    public void Add(string placeId) { lock (_lock) _ids.Add(placeId); }
    public bool Contains(string placeId) { lock (_lock) return _ids.Contains(placeId); }
    public IReadOnlySet<string> Snapshot() { lock (_lock) return new HashSet<string>(_ids, StringComparer.Ordinal); }
}
