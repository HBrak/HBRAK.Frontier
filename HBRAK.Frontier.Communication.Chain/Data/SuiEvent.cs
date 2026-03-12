using System.Text.Json;
using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Chain.Data;

public class SuiEvent
{
    [JsonPropertyName("packageId")]
    public string PackageId { get; set; } = string.Empty;

    [JsonPropertyName("transactionModule")]
    public string Module { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string EventType { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public SuiEventId Id { get; set; } = new();

    [JsonPropertyName("parsedJson")]
    public JsonElement ParsedJson { get; set; }

    [JsonPropertyName("timestampMs")]
    public string? TimestampMs { get; set; }

    [JsonPropertyName("checkpoint")]
    public string? Checkpoint { get; set; }
}

public class SuiEventId
{
    [JsonPropertyName("txDigest")]
    public string TxDigest { get; set; } = string.Empty;

    [JsonPropertyName("eventSeq")]
    public string EventSeq { get; set; } = string.Empty;
}
