using HBRAK.Frontier.Communication.Chain.Service;
using HBRAK.Frontier.Communication.Chain.Sui.Options;
using HBRAK.Frontier.Communication.Chain.Sui.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HBRAK.Frontier.Communication.Chain.Sui.Extensions;

public static class SuiChainServiceExtensions
{
    public static IServiceCollection AddSuiChainServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<SuiChainServiceOptions>(config.GetSection("Chain"));
        services.AddSingleton<IChainService, SuiChainService>();
        services.AddSingleton<IChainContracts, SuiChainContractsService>();
        return services;
    }
}
