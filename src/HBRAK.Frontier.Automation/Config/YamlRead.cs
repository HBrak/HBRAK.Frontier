using System.Globalization;
using System.Text;
using YamlDotNet.RepresentationModel;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Config;

/// <summary>Collects issues for one source file.</summary>
internal sealed class IssueSink(string prefix)
{
    private readonly List<ConfigIssue> _issues = new();
    public IReadOnlyList<ConfigIssue> All => _issues;
    public bool HasError => _issues.Any(i => i.IsError);
    public string Describe() => prefix.Length == 0 ? "automation.yaml" : prefix.TrimEnd(' ', ':');
    public void Error(string path, int line, string message) => _issues.Add(new ConfigIssue(true, prefix + path, line, message));
    public void Warn(string path, int line, string message) => _issues.Add(new ConfigIssue(false, prefix + path, line, message));
}

internal static class MarkExt
{
    public static int Ln(this YamlDotNet.Core.Mark m) => (int)m.Line;
}

internal static class Suggest
{
    /// <summary>Optimal string alignment distance, case-insensitive.</summary>
    public static int Distance(string a, string b)
    {
        a = a.ToLowerInvariant();
        b = b.ToLowerInvariant();
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    public static List<string> Closest(string word, IEnumerable<string> candidates, int max)
    {
        int limit = Math.Max(2, word.Length / 3);
        return candidates.Distinct(StringComparer.Ordinal)
            .Select(c => (Name: c, Dist: Distance(word, c)))
            .Where(x => x.Dist <= limit)
            .OrderBy(x => x.Dist).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Take(max).Select(x => x.Name).ToList();
    }
}

internal static class Num
{
    public static string F(double v) => v.ToString("0.###############", CultureInfo.InvariantCulture);
}

/// <summary>A YAML mapping with known keys: reports unknown keys, wrong types and missing keys with line numbers.</summary>
internal sealed class MapReader
{
    private readonly IssueSink _sink;
    private readonly Dictionary<string, (YamlNode Key, YamlNode Value)> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _typos = new(StringComparer.Ordinal);

    public YamlMappingNode Node { get; }
    public string Path { get; }
    public int Line => Node.Start.Ln();

    private MapReader(YamlMappingNode node, string path, IssueSink sink)
    {
        Node = node;
        Path = path;
        _sink = sink;
    }

    public static MapReader? Open(YamlNode? node, string path, IssueSink sink, IReadOnlyCollection<string> allowed)
    {
        if (node is not YamlMappingNode map)
        {
            sink.Error(path, node?.Start.Ln() ?? 0, "must be a mapping (key: value lines)");
            return null;
        }
        var r = new MapReader(map, path, sink);
        foreach (var kv in map.Children)
        {
            if (kv.Key is not YamlScalarNode ks || ks.Value == null)
            {
                sink.Error(path, kv.Key.Start.Ln(), "keys must be plain words");
                continue;
            }
            string key = ks.Value;
            if (!allowed.Contains(key))
            {
                var close = Suggest.Closest(key, allowed, 1);
                string msg = close.Count > 0
                    ? $"unknown key '{key}'. Did you mean '{close[0]}'?"
                    : $"unknown key '{key}'. Known keys here: {string.Join(", ", allowed)}.";
                sink.Error(Join(path, key), kv.Key.Start.Ln(), msg);
                if (close.Count > 0) r._typos.Add(close[0]);
                continue;
            }
            r._entries[key] = (kv.Key, kv.Value);
        }
        return r;
    }

    private static string Join(string path, string key) => path.Length == 0 ? key : path + "." + key;
    public string P(string key) => Join(Path, key);
    public bool Has(string key) => _entries.ContainsKey(key);
    public YamlNode? Get(string key) => _entries.TryGetValue(key, out var e) ? e.Value : null;
    public int LineOf(string key) => _entries.TryGetValue(key, out var e) ? e.Key.Start.Ln() : Line;

    public static bool IsNull(YamlNode? n) =>
        n == null || (n is YamlScalarNode s && s.Style == YamlDotNet.Core.ScalarStyle.Plain && (s.Value == null || s.Value.Length == 0 || s.Value == "~" || s.Value == "null" || s.Value == "Null" || s.Value == "NULL"));

    private bool Present(string key, bool required)
    {
        if (_entries.ContainsKey(key)) return true;
        if (required && !_typos.Contains(key)) _sink.Error(P(key), Line, $"missing required key '{key}'");
        return false;
    }

    public void Error(string key, string message) => _sink.Error(P(key), LineOf(key), message);

    public string? Str(string key, bool required = false)
    {
        if (!Present(key, required)) return null;
        var n = _entries[key].Value;
        if (n is not YamlScalarNode s || s.Value == null)
        {
            Error(key, "must be a single text value");
            return null;
        }
        return s.Value;
    }

    public double? Number(string key, bool required = false, double? min = null, double? max = null, bool minExclusive = false)
    {
        if (!Present(key, required)) return null;
        if (_entries[key].Value is not YamlScalarNode s || s.Value == null
            || !double.TryParse(s.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            Error(key, "must be a number");
            return null;
        }
        if (!double.IsFinite(v)) { Error(key, "must be a finite number"); return null; }
        if (min.HasValue && (minExclusive ? v <= min.Value : v < min.Value))
        {
            Error(key, minExclusive ? $"must be greater than {Num.F(min.Value)} (it is {Num.F(v)})" : $"must be at least {Num.F(min.Value)} (it is {Num.F(v)})");
            return null;
        }
        if (max.HasValue && v > max.Value)
        {
            Error(key, $"must be at most {Num.F(max.Value)} (it is {Num.F(v)})");
            return null;
        }
        return v;
    }

    public long? Long(string key, bool required = false, long? min = null, long? max = null)
    {
        if (!Present(key, required)) return null;
        if (_entries[key].Value is not YamlScalarNode s || s.Value == null
            || !long.TryParse(s.Value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v))
        {
            Error(key, "must be a whole number");
            return null;
        }
        if (min.HasValue && v < min.Value) { Error(key, $"must be at least {min.Value.ToString(CultureInfo.InvariantCulture)} (it is {v.ToString(CultureInfo.InvariantCulture)})"); return null; }
        if (max.HasValue && v > max.Value) { Error(key, $"must be at most {max.Value.ToString(CultureInfo.InvariantCulture)} (it is {v.ToString(CultureInfo.InvariantCulture)})"); return null; }
        return v;
    }

    public int? Int(string key, bool required = false, int? min = null, int? max = null)
    {
        var l = Long(key, required, min, max);
        if (l == null) return null;
        if (l < int.MinValue || l > int.MaxValue) { Error(key, "is too large"); return null; }
        return (int)l;
    }

    public bool? Bool(string key, bool required = false)
    {
        if (!Present(key, required)) return null;
        if (_entries[key].Value is YamlScalarNode s && s.Value != null)
        {
            string v = s.Value.Trim().ToLowerInvariant();
            if (v == "true") return true;
            if (v == "false") return false;
        }
        Error(key, "must be true or false");
        return null;
    }

    public YamlSequenceNode? Seq(string key, bool required = false)
    {
        if (!Present(key, required)) return null;
        var n = _entries[key].Value;
        if (IsNull(n)) return null;
        if (n is YamlSequenceNode q) return q;
        Error(key, "must be a list");
        return null;
    }

    public MapReader? Map(string key, IReadOnlyCollection<string> allowed, bool required = false)
    {
        if (!Present(key, required)) return null;
        var n = _entries[key].Value;
        if (IsNull(n)) return null;
        return Open(n, P(key), _sink, allowed);
    }

    /// <summary>[x, y, z] as numbers.</summary>
    public Vec3? Vec(string key)
    {
        if (!Has(key)) return null;
        var n = _entries[key].Value;
        if (IsNull(n)) return null;
        if (n is YamlSequenceNode q && q.Children.Count == 3)
        {
            var v = new double[3];
            for (int i = 0; i < 3; i++)
            {
                if (q.Children[i] is not YamlScalarNode s || s.Value == null
                    || !double.TryParse(s.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
                {
                    Error(key, "must be three numbers [x, y, z]");
                    return null;
                }
            }
            return new Vec3(v[0], v[1], v[2]);
        }
        Error(key, "must be three numbers [x, y, z]");
        return null;
    }
}
