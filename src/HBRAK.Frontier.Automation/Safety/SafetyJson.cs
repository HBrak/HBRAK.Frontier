using System.Text;
using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Safety;

/// <summary>Lenient readers for the supervisor: a missing field is null, never an exception.</summary>
internal static class SafetyJson
{
    public static JsonElement? Get(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static double? Num(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    public static string? Str(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static bool? Bool(JsonElement? e, string name) => Get(e, name) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static long? Id(JsonElement? e, string name)
    {
        if (Get(e, name) is not { } v) return null;
        try { return GhostJson.ReadId(v); } catch (FormatException) { return null; }
    }

    public static Vec3? Vec(JsonElement? e, string name)
    {
        if (Get(e, name) is not { ValueKind: JsonValueKind.Array } a || a.GetArrayLength() != 3) return null;
        var n = a.EnumerateArray().ToArray();
        return n.All(x => x.ValueKind == JsonValueKind.Number) ? new Vec3(n[0].GetDouble(), n[1].GetDouble(), n[2].GetDouble()) : null;
    }

    public static IReadOnlyList<JsonElement> Arr(JsonElement? e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToArray() : [];

    public static string Code(GhostReply r) => r.Error?.Code is { Length: > 0 } c ? c : r.Outcome.ToString();

    /// <summary>Lower-case without separators: "not_firing" and "NotFiring" are the same.</summary>
    public static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static double Dist(Vec3 a, Vec3 b)
    {
        double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
        return Math.Sqrt(x * x + y * y + z * z);
    }

    /// <summary>Game or player text is data: no control characters, bounded length.</summary>
    public static string Clean(string? s, int max = 200)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        foreach (var c in s) { if (!char.IsControl(c)) sb.Append(c); if (sb.Length >= max) break; }
        return sb.ToString();
    }
}
