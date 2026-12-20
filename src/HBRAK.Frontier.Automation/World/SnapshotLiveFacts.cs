using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.Automation.World;

/// <summary>
/// <see cref="ILiveFacts"/> from the latest snapshot (spec 04, C2). An unknown id is always false, so before the first snapshot
/// the policy denies the Leap, remedies and uninstalls. The snapshot builder calls <see cref="Update"/> after every snapshot.
/// </summary>
public sealed class SnapshotLiveFacts : ILiveFacts
{
    private static readonly string[] RemedyNames = ["Thermal Salve", "Homeostatic Inoculation", "Psyche Inoculation"];

    private sealed record State(IReadOnlySet<long> Leaps, IReadOnlySet<long> Remedies, IReadOnlySet<long> Repairers);
    public const int RepairUnitTypeId = 95316;

    private volatile State _state = new(new HashSet<long>(), new HashSet<long>(), new HashSet<long>());
    private readonly object _lock = new();
    private HashSet<long> _installed = new();

    public void Update(WorldSnapshot w) => _state = new State(
        w.Modules.Where(m => string.Equals(m.Name, "Leap", StringComparison.OrdinalIgnoreCase)).Select(m => m.ModuleId).ToHashSet(),
        w.Cargo.Where(c => RemedyNames.Any(n => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase))).Select(c => c.ItemId).ToHashSet(),
        w.Modules.Where(m => m.TypeId == RepairUnitTypeId).Select(m => m.ModuleId).ToHashSet());

    /// <summary>The app installed this module itself (a Cast Torch at the wrong place, spec 19): it may take it out again.</summary>
    public void MarkInstalledByApp(long moduleId)
    {
        lock (_lock) _installed = new HashSet<long>(_installed) { moduleId };
    }

    public void ForgetInstalledByApp(long moduleId)
    {
        lock (_lock) { var next = new HashSet<long>(_installed); next.Remove(moduleId); _installed = next; }
    }

    public bool IsLeap(long moduleId) => _state.Leaps.Contains(moduleId);

    public bool InstalledByApp(long moduleId)
    {
        lock (_lock) return _installed.Contains(moduleId);
    }

    private long? _baseBall;
    private (long Section, long Connector)? _baseJoint;
    /// <summary>Set by the visit to the base right before it merges or detaches, and taken back after it.</summary>
    public void MarkBase(long? ball) { lock (_lock) _baseBall = ball; }
    public void MarkBaseJoint(long? section, long connector) { lock (_lock) _baseJoint = section is { } s ? (s, connector) : null; }
    private HashSet<long> _waste = [];
    /// <summary>Set right before the by-products go overboard, and emptied after it.</summary>
    public void MarkWaste(IEnumerable<long> items) { lock (_lock) _waste = items.ToHashSet(); }
    public bool IsWaste(long itemId) { lock (_lock) return _waste.Contains(itemId); }
    public bool IsOwnBase(long ballId) { lock (_lock) return _baseBall == ballId; }
    public bool IsOwnBaseJoint(long sectionId, long connectorId) { lock (_lock) return _baseJoint == (sectionId, connectorId); }

    public bool IsRepairer(long moduleId) => _state.Repairers.Contains(moduleId);

    public bool IsRemedy(long itemId) => _state.Remedies.Contains(itemId);
}
