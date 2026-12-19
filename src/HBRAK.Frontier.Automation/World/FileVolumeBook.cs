using System.Globalization;
using System.Text.Json;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.World;

/// <summary>Learned volumes per unit, kept in a JSON file (data/volumes.json).</summary>
public sealed class FileVolumeBook : IVolumeBook
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<int, double> _values = new();
    private readonly List<string> _warnings = new();

    public FileVolumeBook(string path)
    {
        _path = path;
        foreach (var kv in JsonFile.ReadNumberMap(path)) _values[kv.Key] = kv.Value;
    }

    public IReadOnlyDictionary<int, double> PerUnit
    {
        get { lock (_lock) return new Dictionary<int, double>(_values); }
    }

    public void Learn(IReadOnlyList<CargoStack> cargo, IReadOnlyList<CargoContainer> containers)
    {
        var changed = false;
        lock (_lock)
        {
            foreach (var s in cargo)
            {
                if (s.Quantity <= 0 || s.Volume <= 0 || double.IsNaN(s.Volume)) continue;
                var v = s.Volume / s.Quantity;
                if (_values.TryGetValue(s.TypeId, out var old))
                {
                    if (Math.Abs(v - old) <= 0.05 * old) continue;
                    _warnings.Add($"volume_changed:{s.TypeId.ToString(CultureInfo.InvariantCulture)}:{old.ToString("R", CultureInfo.InvariantCulture)}->{v.ToString("R", CultureInfo.InvariantCulture)}");
                }
                _values[s.TypeId] = v;
                changed = true;
            }
            if (changed) JsonFile.WriteNumberMap(_path, _values);
        }
    }

    public IReadOnlyList<string> TakeWarnings()
    {
        lock (_lock)
        {
            var w = _warnings.ToList();
            _warnings.Clear();
            return w;
        }
    }
}
