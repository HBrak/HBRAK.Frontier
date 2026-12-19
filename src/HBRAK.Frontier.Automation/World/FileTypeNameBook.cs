using System.Text.Json;

namespace HBRAK.Frontier.Automation.World;

/// <summary>Type names seen so far (data/type-names.json), so a name is known before the item is in sight.</summary>
public sealed class FileTypeNameBook : ITypeNameBook
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<int, string> _names = new();

    public FileTypeNameBook(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (int.TryParse(p.Name, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) && p.Value.ValueKind == JsonValueKind.String)
                            _names[id] = p.Value.GetString() ?? "";
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            JsonFile.QuarantineBad(path);
        }
    }

    public IReadOnlyDictionary<int, string> Names
    {
        get { lock (_lock) return new Dictionary<int, string>(_names); }
    }

    public void Remember(IReadOnlyDictionary<int, string> names)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var kv in names)
            {
                if (kv.Value.Length == 0) continue;
                if (_names.TryGetValue(kv.Key, out var old) && old == kv.Value) continue;
                _names[kv.Key] = kv.Value;
                changed = true;
            }
            if (!changed) return;
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var o = new System.Text.Json.Nodes.JsonObject();
                foreach (var kv in _names.OrderBy(k => k.Key)) o[kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = kv.Value;
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, o.ToJsonString(), new System.Text.UTF8Encoding(false));
                File.Move(tmp, _path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort: names are a convenience
            }
        }
    }
}
