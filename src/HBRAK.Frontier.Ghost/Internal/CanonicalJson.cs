using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost.Internal;

/// <summary>Canonical JSON: keys sorted ordinally, numbers as written, no whitespace.</summary>
internal static class CanonicalJson
{
    public static string Of(JsonElement e, bool stripDescriptions = false)
    {
        var sb = new StringBuilder();
        Write(sb, e, stripDescriptions);
        return sb.ToString();
    }

    public static string Of(JsonNode? n)
    {
        if (n is null) return "null";
        using var doc = JsonDocument.Parse(n.ToJsonString());
        return Of(doc.RootElement);
    }

    public static string Str(string s) => JsonSerializer.Serialize(s);

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static void Write(StringBuilder sb, JsonElement e, bool strip)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().Where(p => !IsStripped(p, strip)).OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(Str(p.Name)).Append(':');
                    Write(sb, p.Value, strip);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in e.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    Write(sb, item, strip);
                }
                sb.Append(']');
                break;
            case JsonValueKind.String: sb.Append(Str(e.GetString() ?? "")); break;
            case JsonValueKind.Number: sb.Append(e.GetRawText()); break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            default: sb.Append("null"); break;
        }
    }

    // Only a string-valued "description" is documentation; a schema property that happens to be called "description" has an object value and stays.
    private static bool IsStripped(JsonProperty p, bool strip) => strip && p.Name == "description" && p.Value.ValueKind == JsonValueKind.String;

    /// <summary>All string-valued "description" keys with their path, sorted by path.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Descriptions(JsonElement e)
    {
        var list = new List<KeyValuePair<string, string>>();
        Collect(list, e, "");
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list;
    }

    private static void Collect(List<KeyValuePair<string, string>> list, JsonElement e, string path)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                var sub = path.Length == 0 ? p.Name : path + "." + p.Name;
                if (p.Name == "description" && p.Value.ValueKind == JsonValueKind.String) list.Add(new(sub, p.Value.GetString() ?? ""));
                else Collect(list, p.Value, sub);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in e.EnumerateArray()) Collect(list, item, path + "[" + i++ + "]");
        }
    }
}
