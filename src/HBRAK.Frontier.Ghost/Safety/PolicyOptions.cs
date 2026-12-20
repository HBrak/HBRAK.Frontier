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
    /// <summary>The ball is the user's own remembered base, checked by the job that visits it (user, 2026-12-19: merge and detach there need no question).</summary>
    bool IsOwnBase(long ballId) => false;
    /// <summary>A by-product stack above the limit the user set (2026-12-19), checked a moment ago.</summary>
    bool IsWaste(long itemId) => false;
    /// <summary>The joint behind which exactly the own base hangs, checked a moment ago.</summary>
    bool IsOwnBaseJoint(long sectionId, long connectorId) => false;
}
