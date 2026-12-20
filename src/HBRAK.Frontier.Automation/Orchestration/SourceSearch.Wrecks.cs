using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Orchestration;

/// <summary>Whose wreck is it (spec 18). Everything not clearly an NPC container is left alone; names are not used.</summary>
public static class SalvageRules
{
    /// <summary>Only group 306 (Spawn Container) in category 11 (Entity) with an NPC owner. A player's wreck is a Ship (category 6) and shows owner 1.</summary>
    public static bool MayLoot(int groupId, int categoryId, long? ownerId) =>
        groupId == 306 && categoryId == 11 && ownerId is >= 500_000 and <= 599_999 or >= 1_000_000 and <= 1_999_999 && groupId == 306 && categoryId == 11;

    /// <summary>Worth the room at any amount; the rest only when it is small.</summary>
    private static readonly string[] Wanted = ["Feral Data", "Control Frame", "Signal Wiring", "C-Salt", "D-Fuel", "Inoculation", "Thermal Salve", "Phase Reagent", "Fossilized Exotronics", "Catalyst", "Circuit", "Lens", "Die", "Board"];
    public static bool IsWanted(string typeName) => Wanted.Any(w => typeName.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>The order of taking: Feral Data first, it pays for the lenses (user, 2026-12-20); then the wanted, then the rest.</summary>
    public static int Rank(string typeName) => typeName.Equals("Feral Data", StringComparison.OrdinalIgnoreCase) ? 0 : IsWanted(typeName) ? 1 : 2;

    /// <summary>A stack takes the game about 24 s: crumbs are not worth that.</summary>
    public const double CrumbM3 = 0.05;
    public const double SmallM3 = 8, KeepFreeM3 = 25;
    /// <summary>Take it when it is wanted and fits, or when it is small and plenty of room is left for ore.</summary>
    public static bool Take(string typeName, double volume, double free) => volume <= free && (IsWanted(typeName) || volume is >= CrumbM3 and <= SmallM3 && free - volume >= KeepFreeM3);
}

public sealed partial class SourceSearch
{
    /// <summary>Approves the goal id under which looting is allowed by the command policy; null = no looting.</summary>
    public Action<string>? Approve { get; set; }
    private const string LootGoal = "search:loot-wrecks";
    private const int WrecksPerPlace = 3;
    private const double WreckReachM = 60_000, LootGapM = 300;
    private readonly HashSet<long> _looted = [];

    private static double Number(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    private static string Word(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private async Task<JsonElement?> ReadOkAsync(string command, JsonObject args, CancellationToken ct)
    {
        var r = await _client.ReadAsync(command, args, ct).ConfigureAwait(false);
        return r.Outcome == GhostOutcome.Ok && r.Result is { ValueKind: JsonValueKind.Object } o ? o : null;
    }

    /// <summary>The nearest NPC wrecks of a place that was found safe: fly there, take what is useful.</summary>
    private async Task LootWrecksAsync(CancellationToken ct)
    {
        if (Approve is null) return;
        Approve(LootGoal);
        var near = await ReadOkAsync("list_nearby", new JsonObject { ["distance"] = WreckReachM, ["skip_category_ids"] = new JsonArray(2, 25) }, ct).ConfigureAwait(false);
        if (near is null || !near.Value.TryGetProperty("objects", out var objects)) return;
        var wrecks = objects.EnumerateArray()
            .Where(o => SalvageRules.MayLoot((int)Number(o, "group_id"), (int)Number(o, "category_id"), (long)Number(o, "owner_id")) && !(o.TryGetProperty("emptied", out var x) && x.ValueKind == JsonValueKind.True))
            .Select(o => (Ball: GhostJson.ReadId(o.GetProperty("ball_id")), Name: Word(o, "type_name"), Distance: Number(o, "distance")))
            .Where(o => !_looted.Contains(o.Ball)).OrderBy(o => o.Distance).Take(WrecksPerPlace).ToList();
        foreach (var wreck in wrecks)
        {
            ct.ThrowIfCancellationRequested();
            _looted.Add(wreck.Ball);
            var travel = new CommandIntent(IntentKind.Travel, "to a wreck", null);
            if (wreck.Distance > 2_000)
            {
                var me = await ReadOkAsync("get_ship_state", [], ct).ConfigureAwait(false);
                var d = await ReadOkAsync("get_direction", new JsonObject { ["ball_id"] = GhostJson.WriteId(wreck.Ball) }, ct).ConfigureAwait(false);
                if (me is not { } m || d is not { } g || !m.TryGetProperty("position", out var p) || !g.TryGetProperty("direction", out var u)) continue;
                double cd = Number(g, "centre_distance"), radius = Math.Max(0, cd - Number(g, "distance"));
                double At(int i) => p[i].GetDouble() + u[i].GetDouble() * cd;
                var go = await _pilot.GoAsync(new Vec3(At(0), At(1), At(2)), radius + LootGapM, travel, ct).ConfigureAwait(false);
                if (go.Code.Contains("interrupt", StringComparison.OrdinalIgnoreCase) || go.Code.EndsWith("_safety", StringComparison.Ordinal)) return;
                if (!go.Arrived) continue;
            }
            await LootOneAsync(wreck.Ball, wreck.Name, ct).ConfigureAwait(false);
        }
    }

    private const int LandTries = 25;

    private async Task<double?> AboardAsync(int type, CancellationToken ct)
    {
        var cargo = await ReadOkAsync("list_cargo", [], ct).ConfigureAwait(false);
        return cargo is { } c && c.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(i => (int)Number(i, "type_id") == type).Sum(i => Number(i, "quantity")) : null;
    }

    private async Task LootOneAsync(long ball, string name, CancellationToken ct)
    {
        var box = await ReadOkAsync("list_container", new JsonObject { ["ball_id"] = GhostJson.WriteId(ball) }, ct).ConfigureAwait(false);
        var snap = (await _snapshots.BuildAsync(ct).ConfigureAwait(false)).Snapshot;
        if (box is null || snap is null || !box.Value.TryGetProperty("items", out var items)) return;
        double free = snap.Containers.Where(c => !c.Dedicated).Sum(c => Math.Max(0, c.Capacity - c.Used));
        var taken = new List<string>();
        var missed = new List<string>();
        foreach (var i in items.EnumerateArray().OrderBy(i => SalvageRules.Rank(Word(i, "type_name"))).ThenBy(i => Number(i, "volume")))
        {
            string type = Word(i, "type_name");
            double volume = Number(i, "volume"), quantity = Number(i, "quantity");
            if (quantity <= 0 || !SalvageRules.Take(type, volume, free)) continue;
            int kind = (int)Number(i, "type_id");
            double before = await AboardAsync(kind, ct).ConfigureAwait(false) ?? 0;
            var r = await _client.ActAsync("take_from_container", new JsonObject { ["ball_id"] = GhostJson.WriteId(ball), ["item_id"] = GhostJson.WriteId(GhostJson.ReadId(i.GetProperty("item_id"))) },
                new CommandIntent(IntentKind.Build, "loot an NPC wreck", LootGoal), ct).ConfigureAwait(false);
            if (r.Outcome == GhostOutcome.Denied) return;
            string text = $"{quantity.ToString("#,0.##", CultureInfo.InvariantCulture)} {type}";
            if (r.Outcome != GhostOutcome.Ok) { missed.Add(text); continue; }
            // the game moves one stack at a time, about 24 s each, and drops what still waits when the ship leaves (live 2026-12-20: 3 Feral Data lost)
            bool landed = false;
            for (int n = 0; n < LandTries && !landed; n++)
            {
                landed = await AboardAsync(kind, ct).ConfigureAwait(false) is { } now && now >= before + quantity * 0.9;
                if (!landed) await Task.Delay(TimeSpan.FromSeconds(3), _time, ct).ConfigureAwait(false);
            }
            if (!landed) { missed.Add(text); if (missed.Count >= 2) break; continue; }
            free -= volume;
            taken.Add(text);
        }
        if (missed.Count > 0) _feed.Info($"Did not arrive from a {name}: {string.Join(", ", missed)}.");
        _feed.Info(taken.Count > 0 ? $"Looted a {name}: {string.Join(", ", taken)}." : $"Nothing useful in a {name}.");
    }
}
