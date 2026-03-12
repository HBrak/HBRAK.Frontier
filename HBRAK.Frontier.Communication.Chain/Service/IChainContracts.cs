namespace HBRAK.Frontier.Communication.Chain.Service;

public interface IChainContracts
{
    // Call a named Move view function using config-driven package mapping
    Task<T?> MoveViewAsync<T>(string moduleAlias, string function,
        string[]? typeArgs = null, object[]? args = null, CancellationToken ct = default);
}
