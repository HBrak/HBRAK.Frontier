namespace HBRAK.Frontier.Communication.Chain.Sui.Options;

public class SuiChainServiceOptions
{
    public string RpcUrl { get; set; } = "https://fullnode.mainnet.sui.io:443";
    public string GraphQLUrl { get; set; } = "https://graphql.mainnet.sui.io/graphql";
    public string Network { get; set; } = "mainnet";
    public string WorldPackageId { get; set; } = string.Empty;
    public string Tenant { get; set; } = "stillness";
    public int TimeoutSeconds { get; set; } = 20;

    // module alias -> package::module mapping for IChainContracts
    public Dictionary<string, string> ModuleAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
