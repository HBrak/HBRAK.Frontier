using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Automation.World;

internal static class JsonFile
{
    public static Dictionary<int, double> ReadNumberMap(string path)
    {
        var map = new Dictionary<int, double>();
        try
        {
            if (!File.Exists(path)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("not an object");
            foreach (var p in doc.RootElement.EnumerateObject())
                if (int.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && p.Value.ValueKind == JsonValueKind.Number)
                    map[id] = p.Value.GetDouble();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            QuarantineBad(path);
            map.Clear();
        }
        return map;
    }

    public static void WriteNumberMap(string path, Dictionary<int, double> map)
    {
        try
        {
            var o = new JsonObject();
            foreach (var kv in map.OrderBy(k => k.Key)) o[kv.Key.ToString(CultureInfo.InvariantCulture)] = kv.Value;
            WriteAtomic(path, o.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    public static void WriteAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    /// <summary>Moves a corrupt file to path.bad so a new one can start.</summary>
    public static void QuarantineBad(string path)
    {
        try { if (File.Exists(path)) File.Move(path, path + ".bad", true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
