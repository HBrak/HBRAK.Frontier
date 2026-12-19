using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost.Internal;

namespace HBRAK.Frontier.Ghost.Safety;

/// <summary>Compares the live catalog with the accepted baseline. Used commands and events only; reads stay allowed on any difference.</summary>
public sealed class CatalogGuard : ICatalogGuard
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Dictionary<string, CatalogCommand> _commands;
    private readonly List<string> _differences;

    private CatalogGuard(Dictionary<string, CatalogCommand> commands, List<string> differences, bool controlAllowed)
    {
        _commands = commands;
        _differences = differences;
        ControlAllowed = controlAllowed;
    }

    public bool ControlAllowed { get; }
    public IReadOnlyList<string> Differences => _differences;
    public CatalogCommand? Find(string name) => _commands.GetValueOrDefault(name);

    public static CatalogGuard Create(string liveCatalogJson, string baselineJson)
    {
        var differences = new List<string>();
        var control = true;
        var commands = new Dictionary<string, CatalogCommand>(StringComparer.Ordinal);

        if (!TryParseCatalog(liveCatalogJson, out var cmdEls, out var evEls))
        {
            differences.Add("live catalog is unreadable");
            return new CatalogGuard(commands, differences, false);
        }
        foreach (var (name, el) in cmdEls) commands[name] = ToCommand(name, el);

        JsonElement baseCmds = default, baseEvents = default;
        var baselineOk = TryParseBaseline(baselineJson, out baseCmds, out baseEvents);
        if (!baselineOk)
        {
            differences.Add("no readable baseline: control is refused until a baseline is accepted");
            control = false;
        }

        foreach (var (kind, used, live, baseline) in new[]
        {
            ("command", UsedCommands.Commands, cmdEls, baseCmds),
            ("event", UsedCommands.Events, evEls, baseEvents),
        })
        {
            foreach (var name in used.OrderBy(n => n, StringComparer.Ordinal))
            {
                if (!live.TryGetValue(name, out var el))
                {
                    differences.Add($"used {kind} {name} is missing from the live catalog");
                    control = false;
                    continue;
                }
                if (!baselineOk) continue;
                if (baseline.ValueKind != JsonValueKind.Object || !baseline.TryGetProperty(name, out var b) || b.ValueKind != JsonValueKind.Object
                    || !b.TryGetProperty("hash", out var bh) || bh.ValueKind != JsonValueKind.String)
                {
                    differences.Add($"used {kind} {name} is not in the baseline");
                    control = false;
                    continue;
                }
                var (hash, text) = Fingerprint(el, kind == "event");
                if (!string.Equals(bh.GetString(), hash, StringComparison.Ordinal))
                {
                    differences.Add($"{kind} {name} changed (name, scope, effect, wallet_when or schema)");
                    control = false;
                }
                else if (!b.TryGetProperty("text", out var bt) || bt.ValueKind != JsonValueKind.String || !string.Equals(bt.GetString(), text, StringComparison.Ordinal))
                {
                    differences.Add($"text: {kind} {name} description changed");
                }
            }
        }
        return new CatalogGuard(commands, differences, control);
    }

    public static string CreateBaseline(string catalogJson, IEnumerable<string> commands, IEnumerable<string> events)
    {
        if (!TryParseCatalog(catalogJson, out var cmdEls, out var evEls)) throw new JsonException("The catalog is not readable.");
        var root = new JsonObject { ["version"] = 1, ["commands"] = Entries(commands, cmdEls, false), ["events"] = Entries(events, evEls, true) };
        return root.ToJsonString(Indented);
    }

    private static JsonObject Entries(IEnumerable<string> names, Dictionary<string, JsonElement> live, bool isEvent)
    {
        var o = new JsonObject();
        foreach (var name in names.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!live.TryGetValue(name, out var el)) continue;   // a missing used name shows up as a difference when the baseline is used
            var (hash, text) = Fingerprint(el, isEvent);
            o[name] = new JsonObject { ["hash"] = hash, ["text"] = text };
        }
        return o;
    }

    /// <summary>First hash: name, scope, effect, wallet_when and the schema without descriptions. Second hash: all descriptions.</summary>
    private static (string Hash, string Text) Fingerprint(JsonElement el, bool isEvent)
    {
        string Get(string p) => el.TryGetProperty(p, out var v) ? CanonicalJson.Of(v, stripDescriptions: true) : "null";
        var schemaKey = isEvent ? "payload_schema" : "input_schema";
        var canon = "{" + $"\"effect\":{Get("effect")},\"name\":{Get("name")},\"scope\":{Get("scope")},\"{schemaKey}\":{Get(schemaKey)},\"wallet_when\":{Get("wallet_when")}" + "}";
        var sb = new System.Text.StringBuilder();
        foreach (var kv in CanonicalJson.Descriptions(el)) sb.Append(CanonicalJson.Str(kv.Key)).Append(':').Append(CanonicalJson.Str(kv.Value)).Append('\n');
        return (CanonicalJson.Sha256(canon), CanonicalJson.Sha256(sb.ToString()));
    }

    private static CatalogCommand ToCommand(string name, JsonElement el)
    {
        string? S(string p) => el.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var max = el.TryGetProperty("max_duration_s", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out var d) ? d : 10.0;
        JsonElement schema;
        if (el.TryGetProperty("input_schema", out var s)) schema = s.Clone();
        else { using var doc = JsonDocument.Parse("{}"); schema = doc.RootElement.Clone(); }
        return new CatalogCommand(name, S("scope") ?? "", S("effect") ?? "", S("wallet_when"), max, schema, S("description") ?? "");
    }

    private static bool TryParseCatalog(string json, out Dictionary<string, JsonElement> commands, out Dictionary<string, JsonElement> events)
    {
        commands = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        events = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            Fill(doc.RootElement, "commands", commands);
            Fill(doc.RootElement, "events", events);
            return commands.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Fill(JsonElement root, string key, Dictionary<string, JsonElement> into)
    {
        if (!root.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } name)
                into[name] = item.Clone();
    }

    private static bool TryParseBaseline(string json, out JsonElement commands, out JsonElement events)
    {
        commands = events = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("commands", out var c) || c.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("events", out var e) || e.ValueKind != JsonValueKind.Object) return false;
            commands = c.Clone();
            events = e.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
