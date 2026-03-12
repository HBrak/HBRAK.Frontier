using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Api.Data.Meta.Config;

public class ConfigRpcEndpoint
{
    [JsonPropertyName("rpcUrl")]
    public string RpcUrl { get; set; } = string.Empty;

    [JsonPropertyName("graphqlUrl")]
    public string GraphQLUrl { get; set; } = string.Empty;
}
