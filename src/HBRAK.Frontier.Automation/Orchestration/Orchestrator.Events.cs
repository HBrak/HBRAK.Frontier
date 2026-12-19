using HBRAK.Frontier.Domain;
using System.Globalization;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>Spec 24: what the user should hear about. Never waits, never throws.</summary>
public sealed partial class Orchestrator
{
    private string? _lastRequestText;
    private bool _startedTold;

    /// <summary>Set by the host before <see cref="RunAsync"/>; the default hears nothing.</summary>
    public IUserEvents Events { get; set; } = NullUserEvents.Instance;

    private void Emit(UserEvent e) { try { Events.Raise(e); } catch (Exception) { } }

    private void EmitTier(string tierId, string reason)
    {
        if (!_startedTold) { _startedTold = true; Emit(new RunStarted(tierId, $"Started. Tier {tierId}: {reason}")); return; }
        int Index(string? id) => id is null ? -1 : _config.Tiers.ToList().FindIndex(t => t.Id == id);
        Emit(new TierChanged(tierId, reason, Index(tierId) < Index(_tierId) && Index(_tierId) >= 0));
    }

    private static string Human(string key)
        => key.StartsWith("search:", StringComparison.Ordinal) ? "the search for " + key[7..].Replace('|', ' ') : key.Replace(':', ' ');

    private string IdleReason()
    {
        if (_requestKey is not null && _lastRequestText is not null) return "you (" + _lastRequestText + ")";
        var now = _time.GetUtcNow();
        var first = _backoff.Where(b => b.Value.Until > now).OrderBy(b => b.Value.Until).Select(b => (b.Key, b.Value.Until)).FirstOrDefault();
        return first.Key is null ? "nothing to do right now" : Human(first.Key) + ", next try at " + TimeZoneInfo.ConvertTime(first.Until, _time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Why a resting ship wakes (the same tests as ShouldWake, read only).</summary>
    private string WakeReason(WorldSnapshot w)
    {
        if (_userAnswered) return "you answered";
        var st = _safety.Status;
        if (st.Level != Safety.SafetyLevel.Clear || st.Cooling) return "the safety status changed";
        if (HullK(w) > WakeHullK) return "the hull is hot";
        if (NpcNear(w, ThreatMemoryForRest)) return "an NPC is near";
        if (CargoSignature(w) != _lastCargoSignature) return "the cargo changed";
        var now = _time.GetUtcNow();
        var ended = _backoff.Where(b => b.Value.Until != DateTimeOffset.MinValue && b.Value.Until <= now && b.Value.Until > _restSince).Select(b => b.Key).FirstOrDefault();
        return ended is null ? "time to look again" : "a waiting time ended: " + Human(ended);
    }
}
