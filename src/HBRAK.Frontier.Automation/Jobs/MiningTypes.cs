using HBRAK.Frontier.Automation.Safety;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Mine <see cref="Units"/> of one ore at an approved place. OreTypeId null = sample one chunk of an unknown rock.</summary>
public sealed record MiningOrder(string GoalId, string PlaceId, long? RockId, int? OreTypeId, double Units)
{
    /// <summary>Spec 23 B5, for a sample (OreTypeId null): when the sampled rock gives this ore, mining goes on at once up to <see cref="WantedUnits"/>.</summary>
    public int? WantedOreTypeId { get; init; }
    public double WantedUnits { get; init; }
}

/// <summary>Real numbers of one run: Mined = increase of the ore in the cargo, Chunks = chunks that arrived, BeamSeconds = time the beam was on.</summary>
public sealed record MiningReport(JobOutcome Outcome, string Code, string Message, int? OreTypeId, double Mined, int Chunks, double OtherMinedUnits, double BeamSeconds);

public interface IMiningJob : IInterruptible
{
    Task<MiningReport> RunAsync(MiningOrder order, CancellationToken ct);
    Task<MiningReport> CutDebrisAsync(string goalId, double pieces, CancellationToken ct);
}
