using System.Text.Json;
using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Chain.Data;

public class SuiObject
{
    [JsonPropertyName("objectId")]
    public string ObjectId { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public JsonElement Content { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;
}
