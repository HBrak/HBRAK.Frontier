using HBRAK.Frontier.Communication.Api.Data.Chain.SmartAssemblies;
using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Api.Data.Chain.SmartCharacters;

public class SmartCharacter
{
    [JsonPropertyName("address")]
    public string Address { get; set; } = string.Empty;

    [JsonPropertyName("suiAddress")]
    public string SuiAddress { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("portraitUrl")]
    public string PortraitUrl { get; set; } = string.Empty;

    [JsonPropertyName("smartAssemblies")]
    public List<SmartAssemblyReference> SmartAssemblies { get; set; } = new();

    [JsonPropertyName("tribeId")]
    public int TribeId { get; set; }
}
