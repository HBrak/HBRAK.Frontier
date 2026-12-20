using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Jobs;

public sealed record FitSpot(long SectionId, int X, int Y, int Level, string? Facing, int Turn);
public sealed record FittedAt(string TypeName, string Group, FitSpot Spot);

/// <summary>Which spot first (spec 19, "Where it goes"). Pure.</summary>
public static class SpotChooser
{
    private static double Apart(FitSpot a, FitSpot b) => a.SectionId != b.SectionId ? 100 : Math.Max(Math.Abs(a.X - b.X), Math.Max(Math.Abs(a.Y - b.Y), Math.Abs(a.Level - b.Level)));

    public static IReadOnlyList<FitSpot> Rank(string typeName, string group, IReadOnlyList<FitSpot> spots, IReadOnlyList<FittedAt> fitted, long? rootSection)
    {
        if (spots.Count == 0) return spots;
        if (spots[0].Facing is null)        // interior: the root section, low, towards a corner
            return spots.OrderBy(s => s.SectionId == rootSection ? 0 : 1).ThenBy(s => s.Level).ThenBy(s => s.X).ThenBy(s => s.Y).ThenBy(s => s.Turn).ToList();

        var same = fitted.Where(f => f.Spot.Facing is not null && f.TypeName == typeName).Select(f => f.Spot).ToList();
        var outside = fitted.Where(f => f.Spot.Facing is not null).Select(f => f.Spot).ToList();
        double Free(FitSpot s) => outside.Count == 0 ? 9 : outside.Min(o => Apart(o, s));
        if (typeName == "Cast Torch" && same.Count > 0)   // the same flat side, the same way, well apart
        {
            var first = same[0];
            return spots.OrderBy(s => s.Facing == first.Facing && s.SectionId == first.SectionId && s.Level == first.Level ? 0 : s.Facing == first.Facing && s.SectionId == first.SectionId ? 1 : s.Facing == first.Facing ? 2 : 3)
                .ThenBy(s => s.Turn == first.Turn ? 0 : 1).ThenByDescending(s => Math.Min(4, Apart(first, s))).ThenByDescending(s => Math.Min(2, Free(s))).ThenBy(s => Math.Abs(s.X) + Math.Abs(s.Y)).ToList();
        }
        if (typeName == "Cast Torch")
            return spots.OrderBy(s => s.Facing switch { "up" => 0, "down" => 1, _ => 2 }).ThenBy(s => s.SectionId == rootSection ? 0 : 1).ThenBy(s => Math.Abs(s.X) + Math.Abs(s.Y)).ThenByDescending(s => s.Level).ThenBy(s => s.Turn).ToList();
        if (group == "Propulsion")
        {
            var push = fitted.Where(f => f.Group == "Propulsion" && f.Spot.Facing is not null).Select(f => f.Spot).ToList();
            string facing = push.GroupBy(p => p.Facing!).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "y-";
            return spots.Where(s => s.Facing == facing).OrderBy(s => push.Count == 0 ? 0 : push.Min(p => Apart(p, s))).ThenBy(s => s.Turn).ToList();
        }
        return spots.OrderBy(s => s.Facing!.StartsWith('x') ? 0 : 1).ThenByDescending(Free).ThenBy(s => s.Turn).ToList();
    }
}

/// <summary>Installs a module that the blueprint (or an objective) wants and that lies in the cargo (spec 19). Shifts a fitted module aside when there is no room; a full hull (15 exterior modules) is a question to the user: may a switched-off one come off?</summary>
public sealed partial class FittingJob(IGhostClient client, TimeProvider time, SnapshotLiveFacts? facts = null) : INeedHandler
{
    private const int MaxPages = 12, MaxSpots = 16;
    private const string NoRoom = "there is no free room for it";
    private static readonly HashSet<int> Anchors = [99419, 99000];

    public bool CanHandle(BuildNeed need) => need.Kind == NeedKind.InstallModule && need.Role == "ship";
    public bool IsFlyingJob(BuildNeed need) => false;

    private static JsonElement? P(JsonElement? e, string k) => e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    private static int I(JsonElement e, string k) => P(e, k) is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : 0;
    private static string S(JsonElement e, string k) => P(e, k) is { ValueKind: JsonValueKind.String } s ? s.GetString()! : "";
    private static bool Told(GhostReply r, string reason) => (r.Error?.Code + " " + r.Error?.RawJson + " " + r.Error?.Message).Contains(reason, StringComparison.OrdinalIgnoreCase);

    private async Task<List<(long Id, int Type, string Name, string Group, bool Online, FitSpot? Spot)>?> ModulesAsync(CancellationToken ct)
    {
        var r = await client.ReadAsync("list_modules", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || P(r.Result, "modules") is not { ValueKind: JsonValueKind.Array } arr) return null;
        return arr.EnumerateArray().Select(m =>
        {
            var p = P(m, "placement");
            FitSpot? at = p is { } x && P(x, "section_id") is { } sec ? new FitSpot(GhostJson.ReadId(sec), I(x, "x"), I(x, "y"), I(x, "level"), S(x, "facing") is { Length: > 0 } f ? f : null, P(x, "quarter_turns") is null ? I(x, "rotation") : I(x, "quarter_turns")) : null;
            return (GhostJson.ReadId(m.GetProperty("module_id")), I(m, "type_id"), S(m, "type_name"), S(m, "group_name"), P(m, "online") is { ValueKind: JsonValueKind.True }, at);
        }).ToList();
    }

    private async Task<(long Item, int Type, string Name)?> InCargoAsync(BuildNeed need, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_cargo", null, ct).ConfigureAwait(false);
        if (r.Outcome != GhostOutcome.Ok || P(r.Result, "items") is not { ValueKind: JsonValueKind.Array } items) return null;
        foreach (var i in items.EnumerateArray())
            if (need.TypeId is int t ? I(i, "type_id") == t : string.Equals(S(i, "type_name"), need.ItemName, StringComparison.OrdinalIgnoreCase))
                return (GhostJson.ReadId(i.GetProperty("item_id")), I(i, "type_id"), S(i, "type_name"));
        return null;
    }

    private async Task<(List<FitSpot> Spots, bool Exterior, string? Problem)> SpotsAsync(long item, CancellationToken ct)
    {
        bool exterior = false;
        var spots = new List<FitSpot>();
        for (int page = 0, offset = 0; page < MaxPages; page++)
        {
            var args = new JsonObject { ["item_id"] = GhostJson.WriteId(item) };
            if (offset > 0) args["offset"] = offset;
            var r = await client.ReadAsync(exterior ? "list_exterior_spots" : "list_fit_spots", args, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok)
            {
                if (!exterior && Told(r, "not_an_interior_module")) { exterior = true; page = -1; continue; }
                return (spots, exterior, r.Error?.Message ?? "the spots could not be read");
            }
            if (P(r.Result, "spots") is not { ValueKind: JsonValueKind.Array } arr) break;
            int got = 0;
            foreach (var s in arr.EnumerateArray())
            {
                got++;
                spots.Add(new FitSpot(GhostJson.ReadId(s.GetProperty("section_id")), I(s, "x"), I(s, "y"), I(s, "level"), exterior ? S(s, "facing") : null, exterior ? I(s, "quarter_turns") : I(s, "rotation")));
            }
            offset += got;
            if (got == 0 || offset >= I(r.Result!.Value, "count")) 
            {
                if (spots.Count == 0) return (spots, exterior, S(r.Result!.Value, "why") switch { "hull_limit" => "this hull takes no more of them", "too_big" => "it is too big for this hull", "only_tipped" => "it only fits lying on its side", _ => NoRoom });
                break;
            }
        }
        return (spots, exterior, spots.Count == 0 ? "no free place was found" : null);
    }

    public async Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        int placed = 0;
        for (int n = 0; n < Math.Max(1, need.Count); n++)
        {
            var one = await InstallOneAsync(need, ct).ConfigureAwait(false);
            if (one.Outcome != JobOutcome.Done) return placed > 0 ? JobReport.Of(JobOutcome.Partial, one.Code, $"{placed} installed, then: {one.Message}") : one;
            placed++;
        }
        return JobReport.Of(JobOutcome.Done, "installed", $"{placed} x {need.ItemName} installed");
    }

    private async Task<HashSet<long>> SectionsOfAsync(int type, CancellationToken ct)
    {
        var r = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        return P(r.Result, "sections") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Where(s => I(s, "type_id") == type).Select(s => GhostJson.ReadId(s.GetProperty("section_id"))).ToHashSet() : [];
    }

    private async Task<JobReport> InstallOneAsync(BuildNeed need, CancellationToken ct)
    {
        if (await InCargoAsync(need, ct).ConfigureAwait(false) is not { } item) return JobReport.Of(JobOutcome.Blocked, "not_in_cargo", $"no {need.ItemName} is in the cargo");
        if (await ModulesAsync(ct).ConfigureAwait(false) is not { } before) return JobReport.Of(JobOutcome.Blocked, "read_failed", "the modules could not be read");
        var (spots, exterior, problem) = await SpotsAsync(item.Item, ct).ConfigureAwait(false);
        if (need.InSectionType is { } wanted)
        {
            var ids = await SectionsOfAsync(wanted, ct).ConfigureAwait(false);
            spots = spots.Where(s => ids.Contains(s.SectionId)).ToList();
            if (spots.Count == 0) return JobReport.Of(JobOutcome.Refused, "no_spot", $"{item.Name}: no free place in the wanted section");
        }
        else if (problem == NoRoom && await MakeRoomAsync(item.Item, before.Select(m => (m.Id, m.Name, m.Group, m.Spot)).ToList(), need, ct).ConfigureAwait(false))
            (spots, exterior, problem) = await SpotsAsync(item.Item, ct).ConfigureAwait(false);
        if (problem is not null) return JobReport.Of(JobOutcome.Refused, "no_spot", $"{item.Name}: {problem}");
        string group = before.FirstOrDefault(m => m.Type == item.Type).Group ?? (item.Name.Contains("Booster") || item.Name.Contains("Thruster") || item.Name.Contains("Engine") ? "Propulsion" : "");
        var root = await client.ReadAsync("list_sections", null, ct).ConfigureAwait(false);
        long? rootId = P(root.Result, "sections") is { ValueKind: JsonValueKind.Array } secs ? secs.EnumerateArray().Where(s => P(s, "root") is { ValueKind: JsonValueKind.True }).Select(s => (long?)GhostJson.ReadId(s.GetProperty("section_id"))).FirstOrDefault() : null;
        var ranked = SpotChooser.Rank(item.Name, group, spots, before.Where(m => m.Spot is not null).Select(m => new FittedAt(m.Name, m.Group, m.Spot!)).ToList(), rootId);
        if (ranked.Count == 0) return JobReport.Of(JobOutcome.Refused, "no_spot", $"{item.Name}: no place points the right way");

        int had = before.Count(m => m.Type == item.Type);
        string why = "";
        bool asked = false;
        foreach (var s in ranked.Take(MaxSpots))
        {
            ct.ThrowIfCancellationRequested();
            var args = new JsonObject { ["item_id"] = GhostJson.WriteId(item.Item), ["section_id"] = GhostJson.WriteId(s.SectionId), ["x"] = s.X, ["y"] = s.Y, ["level"] = s.Level };
            if (exterior) { args["facing"] = s.Facing; args["quarter_turns"] = s.Turn; } else args["rotation"] = s.Turn;
            var r = await client.ActAsync(exterior ? "install_exterior_module" : "install_module", args, new CommandIntent(IntentKind.Build, "install " + item.Name, need.Id), CancellationToken.None).ConfigureAwait(false);
            if (r.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Blocked, "denied", r.Error?.Message ?? "not allowed");
            if (r.Outcome == GhostOutcome.GameRefused) { why = r.Error?.Message ?? "refused"; if (Told(r, "no_fit") || why.Contains("Blocked by", StringComparison.OrdinalIgnoreCase)) continue;
                if (!why.Contains("Too many exterior", StringComparison.OrdinalIgnoreCase)) return JobReport.Of(JobOutcome.Blocked, "refused", why);
                if (asked || !await AskToTakeOffAsync(item.Name, item.Type, need, ct).ConfigureAwait(false)) return JobReport.Of(JobOutcome.Blocked, "hull_full", $"{item.Name}: {why}. A switched-off exterior module has to come off first");
                asked = true;
                r = await client.ActAsync("install_exterior_module", args.DeepClone().AsObject(), new CommandIntent(IntentKind.Build, "install " + item.Name, need.Id), CancellationToken.None).ConfigureAwait(false);
                if (r.Outcome == GhostOutcome.GameRefused) { why = r.Error?.Message ?? "refused"; continue; }
            }
            // ok, pending or unknown: the list of modules decides, the call is never repeated blindly
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
                if (await ModulesAsync(ct).ConfigureAwait(false) is not { } now || now.Count(m => m.Type == item.Type) <= had) continue;
                var fresh = now.First(m => m.Type == item.Type && before.All(b => b.Id != m.Id));
                facts?.MarkInstalledByApp(fresh.Id);
                if (Anchors.Contains(item.Type)) return await AnchorOffAsync(fresh.Id, need, ct).ConfigureAwait(false);
                return JobReport.Of(JobOutcome.Done, "installed", item.Name + " installed");
            }
            return JobReport.Of(JobOutcome.Blocked, "not_seen", $"{item.Name} was sent but does not show as installed after 30 s");
        }
        return JobReport.Of(JobOutcome.Blocked, "no_fit", $"{item.Name} was refused at {Math.Min(MaxSpots, ranked.Count)} places: {why}");
    }

    private static readonly TimeSpan AskAgain = TimeSpan.FromHours(12);
    private DateTimeOffset _saidNo = DateTimeOffset.MinValue;

    /// <summary>Live 2026-12-19: the app tried the same container for half an hour and the user heard nothing. The command policy puts the question to the user; the module goes to the cargo.</summary>
    private async Task<bool> AskToTakeOffAsync(string forItem, int forType, BuildNeed need, CancellationToken ct)
    {
        if (time.GetUtcNow() - _saidNo < AskAgain || await ModulesAsync(ct).ConfigureAwait(false) is not { } now) return false;
        var off = now.Where(m => m is { Online: false, Spot.Facing: not null } && m.Type != forType && m.Name != "Hatch").OrderByDescending(m => m.Name == "Headlight").ToList();
        if (off.Count == 0) return false;
        var m0 = off[0];
        var r = await client.ActAsync("uninstall_module", new JsonObject { ["module_id"] = GhostJson.WriteId(m0.Id) },
            new CommandIntent(IntentKind.User, $"take off a switched-off {m0.Name} and keep it in the cargo, to make room for {forItem} (the hull takes 15 exterior modules)", need.Id), ct).ConfigureAwait(false);
        if (r.Outcome == GhostOutcome.Denied) { _saidNo = time.GetUtcNow(); return false; }
        for (int i = 0; i < 30; i++)
        {
            if (await ModulesAsync(ct).ConfigureAwait(false) is { } left && left.All(m => m.Id != m0.Id)) return true;
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>A fitted Anchor comes online by itself and then holds the ship.</summary>
    private async Task<JobReport> AnchorOffAsync(long id, BuildNeed need, CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
            if (await ModulesAsync(ct).ConfigureAwait(false) is { } now && now.FirstOrDefault(m => m.Id == id) is { Online: false } && i >= 3) return JobReport.Of(JobOutcome.Done, "installed", "Anchor installed and switched off");
            await client.ActAsync("set_module_online", new JsonObject { ["module_id"] = GhostJson.WriteId(id), ["online"] = false }, new CommandIntent(IntentKind.Build, "Anchor off", need.Id), ct).ConfigureAwait(false);
        }
        return JobReport.Of(JobOutcome.Blocked, "anchor_online", "the Anchor does not switch off: the ship cannot move until it does");
    }
}
