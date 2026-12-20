using System.Text.Json;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Recovery;

/// <summary>The user's other assemblies (the base), in data/assets.json. Private: it holds the hidden position.</summary>
public sealed class FileAssetBook : IAssetBook
{
    private readonly string _file;
    private readonly object _lock = new();
    private readonly List<RememberedAssembly> _all = [];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FileAssetBook> Shared = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One book per file in this process: the run and the page see the same bases.</summary>
    public static FileAssetBook At(string file) => Shared.GetOrAdd(Path.GetFullPath(file), f => new FileAssetBook(f));

    public FileAssetBook(string file)
    {
        _file = file;
        if (!File.Exists(file)) return;
        try { _all = JsonSerializer.Deserialize<List<RememberedAssembly>>(File.ReadAllText(file)) ?? []; }
        catch (JsonException) { File.Move(file, file + ".bad", true); }
    }

    public IReadOnlyList<RememberedAssembly> All { get { lock (_lock) return _all.ToList(); } }
    public RememberedAssembly? Base(int solarSystemId) { lock (_lock) return _all.Where(a => a.Role == "base" && a.SolarSystemId == solarSystemId && a.Status != AssetStatus.Missing).OrderByDescending(a => a.Home).FirstOrDefault(); }
    public void Record(RememberedAssembly a) { lock (_lock) { 
            int i = _all.FindIndex(x => x.ShipItemId == a.ShipItemId);
            bool home = i >= 0 && _all[i].Home || a.Role == "base" && !_all.Any(x => x.Role == "base" && x.Home);
            if (i >= 0) _all[i] = a with { Home = home }; else _all.Add(a with { Home = home });       // in place: the numbers the user sees stay
            Save();
        }
    }

    public IReadOnlyList<RememberedAssembly> Bases { get { lock (_lock) return _all.Where(a => a.Role == "base").ToList(); } }

    /// <summary>The user chooses home. False: there is no such base.</summary>
    public bool SetHome(long shipItemId)
    {
        lock (_lock)
        {
            if (!_all.Any(a => a.Role == "base" && a.ShipItemId == shipItemId)) return false;
            for (int i = 0; i < _all.Count; i++) _all[i] = _all[i] with { Home = _all[i].ShipItemId == shipItemId };
            Save();
            return true;
        }
    }

    public void SetStatus(long shipItemId, AssetStatus s, DateTimeOffset at)
    {
        lock (_lock)
        {
            int i = _all.FindIndex(a => a.ShipItemId == shipItemId);
            if (i < 0) return;
            _all[i] = _all[i] with { Status = s, VerifiedAt = at };
            Save();
        }
    }

    private void Save()
    {
        if (Path.GetDirectoryName(_file) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_all));
        File.Move(_file + ".tmp", _file, true);
    }
}
