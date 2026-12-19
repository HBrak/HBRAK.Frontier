using System.Globalization;
using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.World;

/// <summary>Strict readers: a missing or mistyped required field is drift naming the command and the JSON path.</summary>
internal readonly struct Js
{
    private readonly string _command;

    public Js(string command) => _command = command;

    public SnapshotException Drift(string path, string what) => new("drift", $"{_command}: {path} {what}", true);

    private static string Join(string path, string name) => path + "/" + name;

    public JsonElement Obj(JsonElement e, string path)
    {
        if (e.ValueKind != JsonValueKind.Object) throw Drift(path.Length == 0 ? "/" : path, "is not an object");
        return e;
    }

    public JsonElement Req(JsonElement parent, string path, string name)
    {
        Obj(parent, path);
        if (!parent.TryGetProperty(name, out var v)) throw Drift(Join(path, name), "is missing");
        return v;
    }

    public JsonElement? Opt(JsonElement parent, string path, string name)
    {
        Obj(parent, path);
        return parent.TryGetProperty(name, out var v) ? v : null;
    }

    public JsonElement.ArrayEnumerator Array(JsonElement parent, string path, string name)
    {
        var v = Req(parent, path, name);
        if (v.ValueKind != JsonValueKind.Array) throw Drift(Join(path, name), "is not an array");
        return v.EnumerateArray();
    }

    public double Num(JsonElement parent, string path, string name)
    {
        var v = Req(parent, path, name);
        if (v.ValueKind != JsonValueKind.Number) throw Drift(Join(path, name), "is not a number");
        return v.GetDouble();
    }

    /// <summary>Present as number or null; missing is drift.</summary>
    public double? NumOrNull(JsonElement parent, string path, string name) => ToNum(Req(parent, path, name), Join(path, name));

    /// <summary>Optional: missing or null is null; any other type is drift.</summary>
    public double? OptNum(JsonElement parent, string path, string name) => Opt(parent, path, name) is { } v ? ToNum(v, Join(path, name)) : null;

    private double? ToNum(JsonElement v, string p)
    {
        if (v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Number) throw Drift(p, "is not a number");
        return v.GetDouble();
    }

    public int Int(JsonElement parent, string path, string name)
    {
        var v = Req(parent, path, name);
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i)) throw Drift(Join(path, name), "is not an integer");
        return i;
    }

    public int? OptInt(JsonElement parent, string path, string name)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i)) throw Drift(Join(path, name), "is not an integer");
        return i;
    }

    public bool Bool(JsonElement parent, string path, string name)
    {
        var v = Req(parent, path, name);
        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Drift(Join(path, name), "is not a boolean");
        return v.GetBoolean();
    }

    public bool OptBool(JsonElement parent, string path, string name, bool fallback = false)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return fallback;
        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Drift(Join(path, name), "is not a boolean");
        return v.GetBoolean();
    }

    public string OptStr(JsonElement parent, string path, string name)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return "";
        if (v.ValueKind != JsonValueKind.String) throw Drift(Join(path, name), "is not a string");
        return v.GetString() ?? "";
    }

    public string? OptStrOrNull(JsonElement parent, string path, string name)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw Drift(Join(path, name), "is not a string");
        return v.GetString();
    }

    public long Id(JsonElement parent, string path, string name)
    {
        var v = Req(parent, path, name);
        try { return GhostJson.ReadId(v); }
        catch (FormatException) { throw Drift(Join(path, name), "is not an id"); }
    }

    public long? OptId(JsonElement parent, string path, string name)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return null;
        try { return GhostJson.ReadId(v); }
        catch (FormatException) { throw Drift(Join(path, name), "is not an id"); }
    }

    public Vec3? OptVec(JsonElement parent, string path, string name)
    {
        if (Opt(parent, path, name) is not { } v || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) throw Drift(Join(path, name), "is not [x,y,z]");
        var a = v.EnumerateArray().ToArray();
        if (a.Any(x => x.ValueKind != JsonValueKind.Number)) throw Drift(Join(path, name), "is not [x,y,z]");
        return new Vec3(a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble());
    }

    public static MaterialUnit Unit(string? text) => string.Equals(text, "kg", StringComparison.OrdinalIgnoreCase) ? MaterialUnit.Kg : MaterialUnit.Units;

    public static string P(string path, int index) => path + "/" + index.ToString(CultureInfo.InvariantCulture);
}
