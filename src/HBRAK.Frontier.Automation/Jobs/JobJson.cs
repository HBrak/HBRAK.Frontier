using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Lenient readers and reply classification for the job units. A missing field is null, never an exception.</summary>
internal static class JobJson
{
    public static JsonElement? Get(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static double? Num(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    public static string? Str(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static bool? Bool(JsonElement? e, string name) => Get(e, name) is { } v && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static int? Int(JsonElement? e, string name) => Get(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var i) ? i : null;

    public static long? Id(JsonElement? e, string name)
    {
        if (Get(e, name) is not { } v) return null;
        try { return GhostJson.ReadId(v); } catch (FormatException) { return null; }
    }

    public static IReadOnlyList<JsonElement> Arr(JsonElement? e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToArray() : [];

    public static JsonObject Args(params (string Name, JsonNode? Value)[] items)
    {
        var o = new JsonObject();
        foreach (var (n, v) in items) o[n] = v;
        return o;
    }

    public static JsonNode Id(long id) => GhostJson.WriteId(id);

    public static string Code(GhostReply r) => r.Error?.Code is { Length: > 0 } c ? c : r.Outcome.ToString();

    public static string Message(GhostReply r) => r.Error?.Message ?? r.Outcome.ToString();

    /// <summary>The game's <c>data.detail</c> object of a refusal, if there is one.</summary>
    public static JsonElement? Detail(GhostReply r)
    {
        var raw = r.Error?.RawJson;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                return detail.Clone();
        }
        catch (JsonException) { }
        return null;
    }

    public static bool Mentions(GhostReply r, string text) =>
        (r.Error?.Code?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
        || (r.Error?.Message?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
        || (r.Error?.RawJson?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

    public static Reply Classify(GhostReply r) => r.Outcome switch
    {
        GhostOutcome.Ok => Reply.Ok,
        GhostOutcome.GameRefused or GhostOutcome.BadRequest => Reply.Refused,
        GhostOutcome.Denied => Reply.Denied,
        GhostOutcome.NoClient or GhostOutcome.AmbiguousClient => Reply.NotSent,
        _ => Reply.Unknown
    };
}

internal enum Reply { Ok, Refused, Denied, NotSent, Unknown }
