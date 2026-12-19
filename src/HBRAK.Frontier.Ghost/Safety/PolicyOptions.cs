namespace HBRAK.Frontier.Ghost.Safety;

public sealed record PolicyOptions(bool SignedShipOperations, bool PowerShip, IReadOnlySet<string> ApprovedIds /* goal, blueprint need and errand ids */)
{
    public bool RespawnWilderness { get; init; }      // C2
    public ILiveFacts? Facts { get; init; }           // C2
}

/// <summary>C2: facts from the latest snapshot. An unknown id is always false.</summary>
public interface ILiveFacts
{
    bool IsLeap(long moduleId);
    bool InstalledByApp(long moduleId);
    bool IsRemedy(long itemId);
    /// <summary>The Section Repair Unit: it mends the own hull.</summary>
    bool IsRepairer(long moduleId) => false;
}
