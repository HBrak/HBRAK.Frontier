using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Flight;

/// <summary>Lenient readers for the pilot: a missing field is null, never an exception (the shapes of some replies are not yet verified).</summary>
internal static class PilotJson
{
    public static JsonElement? Get(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static double? Num(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    public static string? Str(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static bool? Bool(JsonElement? e, string name) => Get(e, name) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static Vec3? Vec(JsonElement? e, string name)
    {
        if (Get(e, name) is not { ValueKind: JsonValueKind.Array } a || a.GetArrayLength() != 3) return null;
        var n = a.EnumerateArray().ToArray();
        return n.All(x => x.ValueKind == JsonValueKind.Number) ? new Vec3(n[0].GetDouble(), n[1].GetDouble(), n[2].GetDouble()) : null;
    }

    public static string Code(GhostReply r) => r.Error?.Code is { Length: > 0 } c ? c : r.Outcome.ToString();

    public static Vec3 Add(Vec3 a, Vec3 dir, double k) => new(a.X + dir.X * k, a.Y + dir.Y * k, a.Z + dir.Z * k);

    public static Vec3 Unit(Vec3 v)
    {
        var n = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return n < 1e-9 ? new Vec3(0, 0, 0) : new Vec3(v.X / n, v.Y / n, v.Z / n);
    }

    public static Vec3 Sub(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static System.Text.Json.Nodes.JsonObject Target(Vec3 p, double gap, bool goAround = true) =>
        new() { ["ball_id"] = 0, ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z, ["distance"] = gap, ["go_around"] = goAround };
}
