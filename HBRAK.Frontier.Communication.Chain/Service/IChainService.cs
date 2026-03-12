using HBRAK.Frontier.Communication.Chain.Data;

namespace HBRAK.Frontier.Communication.Chain.Service;

public interface IChainService
{
    // Node
    Task<string?> GetNodeInfoAsync(CancellationToken ct = default);
    Task<ulong?> GetLatestCheckpointAsync(CancellationToken ct = default);

    // Objects
    Task<SuiObject?> GetObjectAsync(string objectId, CancellationToken ct = default);
    Task<IReadOnlyList<SuiObject>> GetOwnedObjectsAsync(string address, string? structType = null, CancellationToken ct = default);

    // Move view calls (read-only)
    Task<T?> CallMoveViewAsync<T>(string packageId, string module, string function,
        string[]? typeArgs = null, object[]? args = null, CancellationToken ct = default);

    // Events
    Task<IReadOnlyList<SuiEvent>> QueryEventsAsync(string moveEventType,
        ulong? fromCheckpoint = null, int limit = 50, CancellationToken ct = default);

    // Accounts
    Task<ulong?> GetSuiBalanceAsync(string address, CancellationToken ct = default);

    // Transactions (read)
    Task<SuiTransactionResult?> GetTransactionAsync(string digest, CancellationToken ct = default);

    // Transactions (write)
    Task<string?> ExecuteTransactionAsync(string txBytesBase64, string[] signatures, CancellationToken ct = default);
    Task<SuiDryRunResult?> DryRunTransactionAsync(string txBytesBase64, CancellationToken ct = default);
}
