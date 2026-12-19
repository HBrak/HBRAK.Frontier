using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Recovery;

// Spec 22, exactly as given. The implementation (recovery after a death, the file-based asset book) is a later unit; M2 passes null / an empty book.
public interface IAssetBook      // data/assets.json, atomic write, corrupt file -> .bad
{ IReadOnlyList<RememberedAssembly> All { get; } RememberedAssembly? Base(int solarSystemId); void Record(RememberedAssembly a); void SetStatus(long shipItemId, AssetStatus s, DateTimeOffset at); }
public interface IAssetVerifier { Task<AssetStatus> VerifyAsync(RememberedAssembly a, CancellationToken ct); }
public enum RecoveryEnd { Alive, BackAtBase, StartedOver, NeedsUser }
public interface IRecovery { Task<RecoveryEnd> RecoverAsync(CancellationToken ct); }      // called by 15 while safety holds with reason "dead"
public sealed record RespawnLocation(int SolarSystemId, int SpawnIndex, int MethodIndex, string Method, bool Available, string? Ship);
public sealed record RespawnChoice(int SolarSystemId, int SpawnIndex, int MethodIndex, string Why);

/// <summary>No asset is remembered (M2: the base does not exist yet).</summary>
public sealed class EmptyAssetBook : IAssetBook
{
    public IReadOnlyList<RememberedAssembly> All => [];
    public RememberedAssembly? Base(int solarSystemId) => null;
    public void Record(RememberedAssembly a) { }
    public void SetStatus(long shipItemId, AssetStatus s, DateTimeOffset at) { }
}
