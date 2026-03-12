using System.Text.Json;
using System.Text.Json.Serialization;

namespace HBRAK.Frontier.Communication.Chain.Data;

public class SuiDryRunResult
{
    [JsonPropertyName("effects")]
    public SuiTransactionEffects? Effects { get; set; }

    [JsonPropertyName("events")]
    public IReadOnlyList<SuiEvent>? Events { get; set; }
}
