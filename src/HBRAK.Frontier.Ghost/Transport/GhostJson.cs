using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost.Transport;

public static class GhostJson
{
    private const long MaxExactInDouble = 9007199254740992L;   // 2^53

    public static long ReadId(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n)) return n;
        if (e.ValueKind == JsonValueKind.String
            && long.TryParse(e.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var s)) return s;
        throw new FormatException($"Not a valid id: {e.GetRawText()}");
    }

    public static JsonNode WriteId(long id)
    {
        var big = id == long.MinValue || Math.Abs(id) > MaxExactInDouble;
        return big ? JsonValue.Create(id.ToString(CultureInfo.InvariantCulture))! : JsonValue.Create(id)!;
    }
}
