using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Chain.Data;

public class SuiTransactionResult
{
    [JsonPropertyName("digest")]
    public string Digest { get; set; } = string.Empty;

    [JsonPropertyName("checkpoint")]
    public string? Checkpoint { get; set; }

    [JsonPropertyName("timestampMs")]
    public string? TimestampMs { get; set; }

    [JsonPropertyName("effects")]
    public SuiTransactionEffects? Effects { get; set; }
}

public class SuiTransactionEffects
{
    [JsonPropertyName("status")]
    public SuiExecutionStatus? Status { get; set; }
}

public class SuiExecutionStatus
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}
