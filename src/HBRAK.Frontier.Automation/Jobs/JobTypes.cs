using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

public enum JobOutcome { Done, Partial, Refused, Blocked, Interrupted, Unknown }

/// <summary>Result of one job. Produced: output type -> amount collected. OutputYields: output type -> share of nominal.</summary>
public sealed record JobReport(JobOutcome Outcome, string Code, string Message, IReadOnlyDictionary<int, double> Produced, IReadOnlyDictionary<int, double> OutputYields)
{
    public static JobReport Of(JobOutcome outcome, string code, string message) =>
        new(outcome, code, message, new Dictionary<int, double>(), new Dictionary<int, double>());
}

public interface IProductionJob : IInterruptible
{
    Task<JobReport> RunAsync(PlanStep step, CancellationToken ct);
    Task<JobReport> CollectAsync(long facilityId, CancellationToken ct);
    /// <summary>The m3 a finished job needs, when the game said that it does not fit in the hold.</summary>
    double? NeedsRoom(long? jobId) => null;
}

/// <summary>Handles one or more kinds of blueprint needs (also implemented by units 18-21).</summary>
public interface INeedHandler
{
    bool CanHandle(BuildNeed need);
    bool IsFlyingJob(BuildNeed need);
    Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct);
}

public interface IShipServices : INeedHandler
{
    /// <summary>True while the ship was put to rest on purpose: no job may switch it on again (live 2026-12-19: a running print did, two minutes before the server went down).</summary>
    bool Resting { get => false; set { } }
    Task<JobReport> EnsurePowerAsync(IReadOnlyList<long> facilityIds, CancellationToken ct);
    Task<JobReport> RefuelAsync(double maxKg, CancellationToken ct);
    /// <summary>Loads a lens for a mining job, with that job's own intent: the policy allows it for Mining, not for a Build need nobody approved.</summary>
    Task<JobReport> LoadLensAsync(BuildNeed need, CommandIntent mining, CancellationToken ct) => RunAsync(need, ct);
}
