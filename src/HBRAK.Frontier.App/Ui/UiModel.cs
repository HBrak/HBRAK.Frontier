using System.Globalization;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Automation.Orchestration;

namespace HBRAK.Frontier.App.Ui;

internal sealed record ConnectionInfo(string State, string Text, string? Action);
internal sealed record ShipInfo(double? Fuel, double? FuelMax, double? Cargo, double? CargoMax, double? Hull, bool? Power, string? Place, double? Temperature);
internal sealed record TierInfo(int Index, int Count, string Title, IReadOnlyList<(string Text, bool Done)> Checks);

/// <summary>The state of the spec as one object. A session fills the fields and the host sends <see cref="ToJson"/>; the page only shows it.</summary>
internal sealed class UiModel(TimeProvider time, ItemCatalog catalog, JobQueue queue, IActivityBoard board, WebChoiceChannel question, LogBook log)
{
    private readonly object _lock = new();
    private ConnectionInfo _connection = new("starting", "Starting…", null);
    private bool _auto, _active, _takeOver, _resting = true;
    private string _level = "clear", _safetyText = "";
    private bool _cooling;
    private ShipInfo? _ship;
    private TierInfo? _tier;
    private IReadOnlyList<string> _goals = [];
    private string? _notice;
    public Func<string, string?>? PlaceName { get; set; }
    public event Action? Changed;

    public ItemCatalog Catalog => catalog;
    public JobQueue Queue => queue;
    public IActivityBoard Board => board;
    public LogBook Log => log;
    public WebChoiceChannel Question => question;
    public TimeProvider Time => time;

    public void Hook()
    {
        queue.Changed += Raise; board.Changed += Raise; question.Changed += Raise; log.Changed += Raise;
    }

    public void Raise() { try { Changed?.Invoke(); } catch (Exception) { } }

    public ConnectionInfo Connection { get { lock (_lock) return _connection; } set { lock (_lock) _connection = value; Raise(); } }
    public bool Auto { get { lock (_lock) return _auto; } set { lock (_lock) _auto = value; Raise(); } }
    public bool Active { get { lock (_lock) return _active; } set { lock (_lock) _active = value; Raise(); } }
    public bool TakeOver { get { lock (_lock) return _takeOver; } set { lock (_lock) _takeOver = value; Raise(); } }
    public bool Resting { get { lock (_lock) return _resting; } set { lock (_lock) _resting = value; Raise(); } }
    public ShipInfo? Ship { get { lock (_lock) return _ship; } set { lock (_lock) _ship = value; Raise(); } }
    public TierInfo? Tier { get { lock (_lock) return _tier; } set { lock (_lock) _tier = value; Raise(); } }
    public IReadOnlyList<string> Goals { get { lock (_lock) return _goals; } set { lock (_lock) _goals = value; Raise(); } }
    public string? Notice { get { lock (_lock) return _notice; } set { lock (_lock) _notice = value; Raise(); } }
    public void SetSafety(string level, bool cooling, string text) { lock (_lock) { _level = level; _cooling = cooling; _safetyText = text; } Raise(); }

    private static string Iso(DateTimeOffset t) => t.ToString("O", CultureInfo.InvariantCulture);
    private static JsonNode? Num(double? v) => v is double d && !double.IsNaN(d) && !double.IsInfinity(d) ? JsonValue.Create(Math.Round(d, 2)) : null;
    private static string N(double v) => v.ToString("#,0.##", CultureInfo.InvariantCulture);

    public string Title(ManualJob j) => j.Kind switch
    {
        ManualKind.Get => $"Get {N(j.Amount)}{(catalog.Find(j.TypeId ?? 0) is { Unit: "kg" } ? " kg" : "")} {catalog.NameOf(j.TypeId)}",
        ManualKind.Go => "Fly to " + (j.PlaceId is null ? "a place" : PlaceName?.Invoke(j.PlaceId) ?? Text.Clean(j.PlaceId, 60)),
        ManualKind.Home => "Return to base",
        ManualKind.Dock => "Dock",
        ManualKind.Undock => "Undock",
        ManualKind.Search => "Search for " + catalog.NameOf(j.TypeId),
        _ => "Park and switch off",
    };

    public JsonObject ToJson()
    {
        ConnectionInfo c; bool auto, active, take, resting, cooling; string level, stext; ShipInfo? ship; TierInfo? tier; IReadOnlyList<string> goals; string? notice;
        lock (_lock) { c = _connection; auto = _auto; active = _active; take = _takeOver; resting = _resting; level = _level; cooling = _cooling; stext = _safetyText; ship = _ship; tier = _tier; goals = _goals; notice = _notice; }

        var o = new JsonObject
        {
            ["connection"] = new JsonObject { ["state"] = c.State, ["text"] = c.Text, ["action"] = c.Action },
            ["mode"] = new JsonObject { ["auto"] = auto, ["active"] = active, ["takeOver"] = take, ["resting"] = resting },
            ["safety"] = new JsonObject { ["level"] = level, ["cooling"] = cooling, ["text"] = stext },
            ["ship"] = ship is null ? null : new JsonObject
            {
                ["fuel"] = Num(ship.Fuel), ["fuelMax"] = Num(ship.FuelMax), ["cargo"] = Num(ship.Cargo), ["cargoMax"] = Num(ship.CargoMax), ["hull"] = Num(ship.Hull),
                ["power"] = ship.Power, ["place"] = ship.Place, ["temperature"] = Num(ship.Temperature),
            },
            ["tier"] = tier is null ? null : new JsonObject
            {
                ["index"] = tier.Index, ["count"] = tier.Count, ["title"] = tier.Title,
                ["checks"] = new JsonArray(tier.Checks.Select(k => (JsonNode)new JsonObject { ["text"] = k.Text, ["done"] = k.Done }).ToArray()),
            },
            ["now"] = Now(board.Now, board.OverrideText),
            ["alongside"] = new JsonArray(board.Alongside.Select(a => (JsonNode)new JsonObject
            {
                ["title"] = a.Title, ["done"] = Num(a.Done), ["total"] = Num(a.Total), ["unit"] = a.Unit, ["endsAt"] = a.EndsAt is { } e ? Iso(e) : null,
            }).ToArray()),
            ["queue"] = new JsonArray(queue.Open.Select(j => (JsonNode)new JsonObject
            {
                ["id"] = j.Id, ["title"] = Title(j), ["state"] = j.State.ToString().ToLowerInvariant(), ["text"] = j.Text is null ? null : Text.Clean(j.Text, 300),
            }).ToArray()),
            ["autoNext"] = new JsonArray(board.AutoNext.Select(a => (JsonNode)new JsonObject { ["title"] = Text.Clean(a.Title, 300), ["why"] = Text.Clean(a.Why, 120) }).ToArray()),
            ["goals"] = new JsonArray(goals.Select(g => (JsonNode)JsonValue.Create(Text.Clean(g, 200))!).ToArray()),
            ["question"] = question.ToJson(),
            ["notice"] = notice is null ? null : Text.Clean(notice, 600),
            ["log"] = log.ToJson(),
        };
        return o;
    }

    private static JsonNode? Now(NowInfo? n, string? over)
    {
        if (n is null && over is null) return null;
        if (over is not null)
            return new JsonObject
            {
                ["title"] = Text.Clean(over, 200), ["source"] = n is { Manual: true } ? "manual" : "auto", ["jobId"] = n?.JobId, ["done"] = null, ["total"] = null, ["unit"] = null,
                ["since"] = n is null ? null : Iso(n.Since), ["steps"] = new JsonArray(),
            };
        return new JsonObject
        {
            ["title"] = Text.Clean(n!.Title, 200), ["source"] = n.Manual ? "manual" : "auto", ["jobId"] = n.JobId, ["done"] = Num(n.Done), ["total"] = Num(n.Total), ["unit"] = n.Unit,
            ["since"] = Iso(n.Since),
            ["steps"] = new JsonArray(n.Steps.Select(s => (JsonNode)new JsonObject
            {
                ["id"] = s.Id, ["text"] = Text.Clean(s.Text, 200), ["state"] = s.State.ToString().ToLowerInvariant(), ["done"] = Num(s.Done), ["total"] = Num(s.Total), ["unit"] = s.Unit,
                ["detail"] = s.Detail is null ? null : Text.Clean(s.Detail, 200),
            }).ToArray()),
        };
    }
}
