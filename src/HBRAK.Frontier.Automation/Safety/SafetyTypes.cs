using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Safety;

public enum SafetyLevel { Clear, Hold, Stopped }

public sealed record SafetyStatus(SafetyLevel Level, bool Conserve, bool Cooling, IReadOnlyList<string> Reasons, DateTimeOffset Since);

public interface ISafetySupervisor : ISafetyGate
{
    SafetyStatus Status { get; }
    event Action<SafetyStatus>? Changed;
    /// <summary>Own loop: events and polling. Never ends because of an exception.</summary>
    Task RunAsync(CancellationToken ct);
    /// <summary>Key S: gate closed at once, returns within 15 s.</summary>
    Task StopByUserAsync();
    /// <summary>Key T: the user flies; no flight command from here until <see cref="Resume"/>.</summary>
    void TakeOver();
    /// <summary>The panic button: leap away at once, whoever is near, then cast to another place. False = it could not start.</summary>
    bool Flee() => false;
    /// <summary>Key R: clears every reason that needs a restart.</summary>
    void Resume();
    /// <summary>Completes when no safety flight (escape, cool-down, park) is running. Every end of a run except the user's own Stop waits for it before the pilot is interrupted or the lease is released.</summary>
    Task SafetyFlight { get; }
    /// <summary>A pilot who is no friend is within <see cref="SafetySupervisor.PlayerRangeM"/>: an idle ship stays powered, so that it can leave at once.</summary>
    bool PlayerNear => false;
    void Register(IInterruptible job);
    void Unregister(IInterruptible job);
}
