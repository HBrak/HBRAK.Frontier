using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Ui;

namespace HBRAK.Frontier.App.Discord;

/// <summary>One thing the user can pick: a job of kind <paramref name="Kind"/> ("dock" or "go") with its place id.</summary>
internal sealed record PlaceChoice(string Kind, string Id, string Label);

internal sealed record Objectives(int Done, int Total, IReadOnlyList<(string Title, IReadOnlyList<(string Text, bool Done)> Tasks)> Open);

internal sealed record Roadmap(int Stage, int Of, string Title, IReadOnlyList<string> Done, IReadOnlyList<string> Actions, IReadOnlyList<string> Later, bool PowerOff);

/// <summary>What the typed commands can do; the page's session gives it.</summary>
internal interface IChatShip
{
    JsonObject State();
    /// <summary>What is in the hold: name, amount, unit; null = not read yet.</summary>
    IReadOnlyList<(string Name, double Amount, string Unit)>? Inventory();
    Task<ApiResult> AutoAsync(bool on);
    Task<ApiResult> RunQueueAsync();
    Task<ApiResult> StopAsync();
    Task<ApiResult> ParkAsync();
    Task<ApiResult> FleeAsync();
    Task<ApiResult> TakeOverAsync();
    Task<ApiResult> ResumeAsync();
    Task<ApiResult> SkipAsync();
    Task<ApiResult> AddJobAsync(JsonElement body);
    Task<ApiResult> MoveAsync(string id, int to);
    /// <summary>The way to the next milestone.</summary>
    Roadmap? Next();
    /// <summary>The game's own open objectives; null = not readable now.</summary>
    Task<Objectives?> ObjectivesAsync(CancellationToken ct);
    JsonArray Items(string query);
    JsonArray Bases() => [];
    Task<ApiResult> SetHomeAsync(int number) => Task.FromResult(ApiResult.Bad("There is no such base."));
    Task<IReadOnlyList<PlaceChoice>> DocksAsync(CancellationToken ct);
    Task<IReadOnlyList<PlaceChoice>> SitesAsync(CancellationToken ct);
}

/// <summary>Typed commands in the private chat (spec 24, "Typed commands"). A fixed list of words: text is never run or passed on as anything else.</summary>
internal sealed class ChatCommands(IChatShip ship, TimeProvider time)
{
    public const string Help = "**Commands**\n`status` - what the ship is doing\n`inventory` - what is in the hold\n`next` - what is left to the next milestone\n`objectives` - the game's own objectives\n`auto on` / `auto off`\n`run` - start the queued jobs\n`stop` - stop now\n`park` - park, switch off and stop\n"
        + "`dock` - choose a dock\n`undock`\n`go` - choose a place to fly to\n`get 5000 iron`\n`search inkstone`\n`home` - back to the base\n`bases` - your bases; `set home 2` - choose the one to work from\n`rest` - switch the ship off\n"
        + "`jobs` / `skip`\n`take over` / `resume` - you fly, or the app flies\n`logout` - about logging out";
    /// <summary>The same commands as Discord's own "/" list.</summary>
    public static readonly IReadOnlyList<SlashCommand> Slash =
    [
        new("status", "What the ship is doing"), new("inventory", "What is in the hold"), new("next", "What is left to the next milestone"), new("objectives", "The game's own objectives"), new("jobs", "The waiting jobs"),
        new("auto", "Let the app play by itself", "mode", "on or off", true, ["on", "off"]), new("run", "Start the queued jobs"), new("skip", "Skip the running job"),
        new("flee", "Panic: leap away at once, then cast far away"), new("stop", "Stop everything now"), new("park", "Park, switch off and stop"), new("rest", "Switch the ship off"),
        new("dock", "Choose a dock"), new("undock", "Leave the dock"), new("go", "Choose a place to fly to", "place", "Part of the name"),
        new("get", "Get a material or item", "what", "Amount and name, like: 5000 iron", true), new("search", "Search for an ore", "ore", "Name of the ore, like: inkstone", true),
        new("home", "Back to the base"), new("takeover", "You fly, the app keeps off"), new("resume", "The app flies again"), new("help", "All commands"),
    ];
    private static readonly TimeSpan ChoiceLife = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (DateTimeOffset Until, string Group, string Label, Func<Task<string>> Do)> _open = new();

    public async Task<(string Text, IReadOnlyList<DiscordButton> Buttons)> HandleAsync(string typed, CancellationToken ct)
    {
        var t = (typed ?? "").Trim().TrimStart('/', '!').Trim();
        if (t.Length > 100) return ("That is too long for a command. Type `help`.", []);
        var low = t.ToLowerInvariant();
        int sp = low.IndexOf(' ');
        string word = sp < 0 ? low : low[..sp], rest = sp < 0 ? "" : t[(sp + 1)..].Trim();
        switch (low)
        {
            case "bases": return (Bases(), []);
            case "take over" or "takeover": return (Say(await ship.TakeOverAsync().ConfigureAwait(false), "You are flying. Type `resume` to give control back."), []);
            case "auto on": return (Say(await ship.AutoAsync(true).ConfigureAwait(false), "Auto mode is on."), []);
            case "auto off": return (Say(await ship.AutoAsync(false).ConfigureAwait(false), "Auto mode is off. Only your own jobs run now."), []);
            case "log out" or "logoff" or "log off": word = "logout"; break;
        }
        if (low.StartsWith("set home ", StringComparison.Ordinal))
            return int.TryParse(low[9..].Trim(), out int n) ? (Say(await ship.SetHomeAsync(n).ConfigureAwait(false), $"Base {n} is home now."), []) : ("Type a number, like `set home 2`. `bases` shows them.", []);
        switch (word)
        {
            case "help" or "?" or "commands" or "start": return (Help, []);
            case "status" or "what": return (Status(), []);
            case "inventory" or "inv" or "cargo" or "hold": return (Hold(), []);
            case "next" or "milestone" or "todo" or "plan": return (NextText(), []);
            case "objectives" or "objective" or "quests":
            {
                if (await ship.ObjectivesAsync(ct).ConfigureAwait(false) is not { } o) return ("The objectives cannot be read now. Is the game connected?", []);
                var b = new StringBuilder($"**Objectives: {o.Done} of {o.Total} done**");
                foreach (var (title, tasks) in o.Open.Take(8))
                {
                    b.Append("\n**").Append(DiscordText.Escape(title)).Append("**");
                    foreach (var (text, done) in tasks.Take(6)) b.Append(done ? "\n[x] " : "\n[ ] ").Append(DiscordText.Escape(text));
                }
                return (b.ToString(), []);
            }
            case "auto": return ("Type `auto on` or `auto off`.", []);
            case "run": return (Say(await ship.RunQueueAsync().ConfigureAwait(false), "The queue is running."), []);
            case "stop": return (Say(await ship.StopAsync().ConfigureAwait(false), "Stopped."), []);
            case "flee" or "panic" or "run away": return (Say(await ship.FleeAsync().ConfigureAwait(false), "Leaving now: leap first, then a cast to another place."), []);
            case "park": return (Say(await ship.ParkAsync().ConfigureAwait(false), "Parking, then switching off."), []);
            case "resume": return (Say(await ship.ResumeAsync().ConfigureAwait(false), "The app flies again."), []);
            case "skip": return (Say(await ship.SkipAsync().ConfigureAwait(false), "Skipped. The job waits at the end of the queue."), []);
            case "jobs" or "queue": return (Jobs(), []);
            case "home" or "base" or "go to base": return (await JobAsync("home", null, null, 0, "Going home").ConfigureAwait(false), []);
            case "rest" or "off": return (await JobAsync("rest", null, null, 0, "Parking if it is hot, then switching off").ConfigureAwait(false), []);
            case "undock": return (await JobAsync("undock", null, null, 0, "Undocking").ConfigureAwait(false), []);
            case "logout": return ("The game gives apps no way to log out, so I cannot do that. `park` stops everything and switches the ship off; the ship stays in space.", []);
            case "dock":
            {
                var list = await ship.DocksAsync(ct).ConfigureAwait(false);
                if (list.Count == 0) return ("I see no dock here and know none in this system.", []);
                bool here = list.Any(x => x.Kind == "dock");
                return Offer(here ? "Where do you want to dock?" : "There is no dock within 100 km. These places have buildings; fly to one and type `dock` again:", list);
            }
            case "go" or "fly":
            {
                var list = await ship.SitesAsync(ct).ConfigureAwait(false);
                if (rest.Length > 0) list = list.Where(x => x.Label.Contains(rest, StringComparison.OrdinalIgnoreCase)).ToList();
                return list.Count == 0 ? ("I found no such place in this system.", []) : Offer("Where to?", list);
            }
            case "get" or "mine": return Get(rest);
            case "search" or "find": return Pick(rest, x => x == "ore", "search", 0, "Type an ore, like `search inkstone`.");
        }
        return ("I do not know that command. Type `help` for the list.", []);
    }

    /// <summary>Null: the button is closed (used, too old, or from before a restart).</summary>
    public async Task<string?> ClickAsync(string buttonId)
    {
        Func<Task<string>> act;
        lock (_open)
        {
            if (!_open.Remove(buttonId, out var o)) return null;
            foreach (var k in _open.Where(x => x.Value.Group == o.Group).Select(x => x.Key).ToList()) _open.Remove(k);   // one choice per message
            if (time.GetUtcNow() > o.Until) return null;
            act = o.Do;
        }
        return await act().ConfigureAwait(false);
    }

    private (string, IReadOnlyList<DiscordButton>) Offer(string text, IReadOnlyList<PlaceChoice> list) =>
        Buttons(text, list.Take(10).Select(c => (c.Label, (Func<Task<string>>)(() => JobAsync(c.Kind, null, c.Id, 0, (c.Kind == "dock" ? "Docking at " : "Flying to ") + c.Label)))));

    private (string, IReadOnlyList<DiscordButton>) Buttons(string text, IEnumerable<(string Label, Func<Task<string>> Do)> options)
    {
        var now = time.GetUtcNow();
        string group = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        var list = new List<DiscordButton>();
        lock (_open)
        {
            foreach (var k in _open.Where(x => x.Value.Until < now).Select(x => x.Key).ToList()) _open.Remove(k);
            foreach (var (label, act) in options)
            {
                string id = "d:" + group + ":" + list.Count.ToString(CultureInfo.InvariantCulture);
                _open[id] = (now + ChoiceLife, group, label, act);
                list.Add(new DiscordButton(id, label.Length > 75 ? label[..75] : label));
            }
        }
        return (text, list);
    }

    private (string, IReadOnlyList<DiscordButton>) Get(string rest)
    {
        int sp = rest.IndexOf(' ');
        const string how = "Type an amount and a name, like `get 5000 iron`.";
        if (sp < 0 || !double.TryParse(rest[..sp].Replace(",", "").Replace(".", ""), NumberStyles.None, CultureInfo.InvariantCulture, out double amount) || amount <= 0) return (how, []);
        return Pick(rest[(sp + 1)..].Trim(), _ => true, "get", amount, how);
    }

    private (string, IReadOnlyList<DiscordButton>) Pick(string name, Func<string, bool> kinds, string job, double amount, string how)
    {
        if (name.Length == 0) return (how, []);
        var found = ship.Items(name).OfType<JsonObject>().Where(x => kinds((string?)x["kind"] ?? "")).Select(x => (Id: (int)x["typeId"]!, Name: (string?)x["name"] ?? "", Unit: (string?)x["unit"] ?? "")).ToList();
        if (found.Count == 0) return ("I do not know \"" + DiscordText.Escape(name) + "\". " + how, []);
        var exact = found.Where(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) found = exact;
        string What((int Id, string Name, string Unit) x) => job == "get" ? $"{amount.ToString("#,0", CultureInfo.InvariantCulture)}{(x.Unit == "kg" ? " kg" : "")} {x.Name}" : x.Name;
        string verb = job == "get" ? "Getting " : "Searching for ";
        return Buttons(found.Count == 1 ? "Start this job?" : "Which one?", found.Take(5).Select(x => (What(x), (Func<Task<string>>)(() => JobAsync(job, x.Id, null, amount, verb + What(x))))));
    }

    /// <summary>Puts the job first in the queue and starts the queue.</summary>
    private async Task<string> JobAsync(string kind, int? type, string? place, double amount, string what)
    {
        var body = new JsonObject { ["kind"] = kind, ["amount"] = amount };
        if (type is { } t) body["typeId"] = t;
        if (place is not null) body["placeId"] = place;
        using var doc = JsonDocument.Parse(body.ToJsonString());
        var r = await ship.AddJobAsync(doc.RootElement.Clone()).ConfigureAwait(false);
        if (r.Status != 200) return Say(r, "");
        if ((string?)r.Body?["id"] is { } id) await ship.MoveAsync(id, 0).ConfigureAwait(false);
        return Say(await ship.RunQueueAsync().ConfigureAwait(false), DiscordText.Escape(what) + ". Type `status` to see how it goes.");
    }

    private string Bases()
    {
        var all = ship.Bases();
        return all.Count == 0 ? "There is no base yet." : "**Bases**" + string.Concat(all.Select(b => $"\nBase {b!["number"]}, system {b["system"]}{((bool?)b["home"] == true ? " (home)" : "")}{((bool?)b["missing"] == true ? ", not found any more" : "")}"));
    }

    private static string Say(ApiResult r, string ok) => r.Status == 200 ? ok : DiscordText.Escape((string?)r.Body?["error"] ?? "That did not work.");

    private string Status()
    {
        var s = ship.State();
        var b = new StringBuilder();
        if ((string?)s["connection"]?["state"] != "connected") return DiscordText.Escape((string?)s["connection"]?["text"] ?? "Not connected to the game.");
        bool active = (bool?)s["mode"]?["active"] == true;
        b.Append("**").Append(DiscordText.Escape((string?)s["now"]?["title"] ?? (active ? "Waiting for work" : "Nothing is running"))).Append("**");
        foreach (var step in (s["now"]?["steps"] as JsonArray ?? []).OfType<JsonObject>().Take(8))
            b.Append('\n').Append((string?)step["state"] switch { "done" => "[x] ", "doing" => "[>] ", "failed" => "[!] ", _ => "[ ] " }).Append(DiscordText.Escape((string?)step["text"] ?? ""));
        foreach (var job in (s["alongside"] as JsonArray ?? []).OfType<JsonObject>().Take(6))
        {
            b.Append("\n- ").Append(DiscordText.Escape((string?)job["title"] ?? "a job"));
            if ((double?)job["total"] is { } runs && runs > 1) b.Append(CultureInfo.InvariantCulture, $" ({runs:0} runs)");
            if (DateTimeOffset.TryParse((string?)job["endsAt"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ends)) b.Append(", ready ").Append(DiscordText.Countdown(ends));
        }
        if (s["ship"] is JsonObject sh)
        {
            string N(string k) => (double?)sh[k] is { } v ? v.ToString("#,0", CultureInfo.InvariantCulture) : "?";
            double? hull = (double?)sh["hull"];
            b.Append($"\nFuel {N("fuel")} / {N("fuelMax")} kg, hold {N("cargo")} / {N("cargoMax")} m³, heat {N("temperature")} K");
            if (hull is { } h) b.Append(", hull ").Append((h <= 1 ? h * 100 : h).ToString("0", CultureInfo.InvariantCulture)).Append('%');
            b.Append(sh["power"]?.ToString() is "true" or "on" ? ", power on" : ", power off");
        }
        if ((string?)s["safety"]?["text"] is { Length: > 0 } safety && (string?)s["safety"]?["level"] != "clear") b.Append("\nSafety: ").Append(DiscordText.Escape(safety));
        b.Append((bool?)s["mode"]?["auto"] == true ? "\nAuto mode is on." : "\nAuto mode is off.");
        return b.ToString();
    }

    private string NextText()
    {
        if (ship.Next() is not { } r) return "I cannot tell yet. Is the game connected?";
        var b = new StringBuilder($"**Next milestone: {DiscordText.Escape(r.Title)}** (stage {r.Stage} of {r.Of}, {r.Done.Count} of {r.Done.Count + r.Actions.Count} done)");
        if (r.PowerOff) b.Append("\nThe ship is off, so anything that needs power shows as not done.");
        for (int i = 0; i < r.Actions.Count; i++) b.Append(CultureInfo.InvariantCulture, $"\n{i + 1}. {DiscordText.Escape(r.Actions[i])}");
        if (r.Actions.Count == 0) b.Append("\nEverything is done: the next stage starts by itself.");
        foreach (var d in r.Done.Take(8)) b.Append("\nDone: ").Append(DiscordText.Escape(d));
        if (r.Later.Count > 0) b.Append("\n**After that**");
        foreach (var l in r.Later) b.Append("\n- ").Append(DiscordText.Escape(l));
        return b.ToString();
    }

    private string Hold()
    {
        if (ship.Inventory() is not { } all) return "The hold has not been read yet. Is the game connected?";
        if (all.Count == 0) return "The hold is empty.";
        var b = new StringBuilder("**In the hold**");
        if (ship.State()["ship"] is JsonObject sh && (double?)sh["cargo"] is { } used && (double?)sh["cargoMax"] is { } max) b.Append(CultureInfo.InvariantCulture, $" ({used:#,0} / {max:#,0} m³)");
        int shown = 0;
        foreach (var (name, amount, unit) in all)
        {
            string line = $"\n{DiscordText.Escape(name)}: {amount.ToString(amount < 100 ? "#,0.##" : "#,0", CultureInfo.InvariantCulture)}{(unit.Length > 0 ? " " + unit : "")}";
            if (b.Length + line.Length > 1800) { b.Append($"\nand {all.Count - shown} more"); break; }
            b.Append(line);
            shown++;
        }
        return b.ToString();
    }

    private string Jobs()
    {
        var q = (ship.State()["queue"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return q.Count == 0 ? "No jobs are waiting." : string.Join("\n", q.Take(10).Select((j, i) => $"{i + 1}. {DiscordText.Escape((string?)j["title"] ?? "")} ({(string?)j["state"]})" + ((string?)j["text"] is { Length: > 0 } t ? ": " + DiscordText.Escape(t) : "")));
    }
}
