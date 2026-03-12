using HBRAK.Frontier.Communication.Chain.Service;
using HBRAK.Frontier.Communication.Chain.Sui.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HBRAK.Frontier.Communication.Chain.Sui.Service;

public class SuiChainContractsService : IChainContracts
{
    private readonly IChainService _chain;
    private readonly SuiChainServiceOptions _options;
    private readonly ILogger<SuiChainContractsService> _logger;

    public SuiChainContractsService(IChainService chain, IOptions<SuiChainServiceOptions> options, ILogger<SuiChainContractsService> logger)
    {
        _chain = chain;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<T?> MoveViewAsync<T>(string moduleAlias, string function,
        string[]? typeArgs = null, object[]? args = null, CancellationToken ct = default)
    {
        if (!_options.ModuleAliases.TryGetValue(moduleAlias, out var packageModule))
        {
            // Fall back to WorldPackageId::moduleAlias
            packageModule = $"{_options.WorldPackageId}::{moduleAlias}";
        }

        var parts = packageModule.Split("::", 2);
        if (parts.Length != 2)
        {
            _logger.LogWarning("Invalid module alias mapping for {Alias}: {Value}", moduleAlias, packageModule);
            return default;
        }

        return await _chain.CallMoveViewAsync<T>(parts[0], parts[1], function, typeArgs, args, ct);
    }
}
