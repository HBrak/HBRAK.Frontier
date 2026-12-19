using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>One place for a big module that is nearly free: its cells, and those taken now.</summary>
public sealed record RoomWindow(long SectionId, int X, int Y, int Level, int Width, int Depth, IReadOnlyList<(int X, int Y, int Level)> Taken);

/// <summary>Which module to shift for a big one (spec 19, rule 4). Pure.</summary>
public static class RoomFinder
{
    public const int MaxTaken = 4;

    /// <summary>Blocks of the wanted size with at least one and at most <see cref="MaxTaken"/> taken cells, the nearly free ones first.</summary>
    public static IReadOnlyList<RoomWindow> Windows(IReadOnlyCollection<(long Section, int X, int Y, int Level)> free, int width, int depth, int height)
    {
        var set = free.ToHashSet();
        var found = new List<RoomWindow>();
        foreach (var floor in free.GroupBy(f => (f.Section, f.Level)))
        {
            int x0 = floor.Min(f => f.X), x1 = floor.Max(f => f.X), y0 = floor.Min(f => f.Y), y1 = floor.Max(f => f.Y);
            foreach (var (w, d) in new[] { (width, depth), (depth, width) }.Distinct())
                for (int x = x0; x + w - 1 <= x1; x++)
                    for (int y = y0; y + d - 1 <= y1; y++)
                    {
                        var taken = new List<(int, int, int)>();
                        for (int i = 0; i < w; i++) for (int j = 0; j < d; j++) for (int l = 0; l < height; l++)
                            if (!set.Contains((floor.Key.Section, x + i, y + j, floor.Key.Level + l))) taken.Add((x + i, y + j, floor.Key.Level + l));
                        if (taken.Count is >= 1 and <= MaxTaken) found.Add(new RoomWindow(floor.Key.Section, x, y, floor.Key.Level, w, d, taken));
                    }
        }
        return found.OrderBy(f => f.Taken.Count).ThenBy(f => f.Level).ThenBy(f => f.X).ThenBy(f => f.Y).ToList();
    }

    private static bool Inside(RoomWindow w, FitSpot s) => s.SectionId == w.SectionId && s.X >= w.X && s.X < w.X + w.Width && s.Y >= w.Y && s.Y < w.Y + w.Depth && Math.Abs(s.Level - w.Level) <= 1;

    /// <summary>Other spots of a module that may clear the window: the anchor outside it, the nearest to where it stands first (a small shift keeps the rest of the ship as it is).</summary>
    public static IReadOnlyList<FitSpot> Aside(RoomWindow w, FitSpot now, IReadOnlyList<FitSpot> spots) =>
        spots.Where(s => s != now && !Inside(w, s)).OrderBy(s => s.Turn == now.Turn ? 0 : 1)
            .ThenBy(s => (s.SectionId == now.SectionId ? 0 : 20) + Math.Abs(s.X - now.X) + Math.Abs(s.Y - now.Y) + 2 * Math.Abs(s.Level - now.Level)).ToList();

    /// <summary>How near the anchor of a module stands to the taken cells: only a near one can be what is in the way.</summary>
    public static int Reach(RoomWindow w, FitSpot s) => s.SectionId != w.SectionId ? 99 : w.Taken.Min(t => Math.Max(Math.Abs(t.X - s.X), Math.Max(Math.Abs(t.Y - s.Y), Math.Abs(t.Level - s.Level))));
}

public sealed partial class FittingJob
{
    private const int MaxMoves = 10, MaxReach = 3, SpotsPerModule = 3;
    // what may be shifted: nothing that holds cargo or fuel, makes things, steers the ship or anchors it
    private static readonly string[] Fixed = ["Cargo", "Fuel", "Command", "Printer", "Processor", "Assembler", "Anchor", "Generator", "Docking", "Hatch"];
    private static readonly string[] OneCell = ["Capacitor", "Torchlighter", "CHISTA", "Headlight Controller"];

    /// <summary>Shifts one module aside, looks if the new one fits now, and puts it back when it does not. True = there is room.</summary>
    private async Task<bool> MakeRoomAsync(long item, List<(long Id, string Name, string Group, FitSpot? Spot)> fitted, BuildNeed need, CancellationToken ct)
    {
        var ask = await client.ReadAsync("list_fit_spots", new JsonObject { ["item_id"] = GhostJson.WriteId(item) }, ct).ConfigureAwait(false);
        if (P(ask.Result, "size") is not { ValueKind: JsonValueKind.Array } size || size.GetArrayLength() != 3) return false;
        var inside = fitted.Where(m => m.Spot is { Facing: null }).Select(m => (m.Id, m.Name, Spot: m.Spot!)).ToList();
        var probe = inside.FirstOrDefault(m => OneCell.Contains(m.Name));
        if (probe.Spot is null) return false;
        var (cells, _, _) = await SpotsAsync(probe.Id, ct).ConfigureAwait(false);
        var free = cells.Where(c => !(c.SectionId == probe.Spot.SectionId && c.X == probe.Spot.X && c.Y == probe.Spot.Y && c.Level == probe.Spot.Level)).Select(c => (c.SectionId, c.X, c.Y, c.Level)).Distinct().ToList();

        int moves = 0;
        var tried = new HashSet<(long, FitSpot)>();
        foreach (var window in RoomFinder.Windows(free, size[0].GetInt32(), size[1].GetInt32(), size[2].GetInt32()).Take(12))
            foreach (var m in inside.Where(m => !Fixed.Any(f => m.Name.Contains(f, StringComparison.OrdinalIgnoreCase)) && RoomFinder.Reach(window, m.Spot) <= MaxReach).OrderBy(m => RoomFinder.Reach(window, m.Spot)))
            {
                var (others, _, _) = await SpotsAsync(m.Id, ct).ConfigureAwait(false);
                foreach (var to in RoomFinder.Aside(window, m.Spot, others).Take(SpotsPerModule))
                {
                    if (!tried.Add((m.Id, to))) continue;
                    if (moves++ >= MaxMoves) return false;
                    ct.ThrowIfCancellationRequested();
                    var moved = await MoveAsync(m.Id, m.Name, to, need).ConfigureAwait(false);
                    if (moved is null) return false;      // not known where it stands now: nothing more is moved
                    if (moved == false) continue;
                    var again = await client.ReadAsync("list_fit_spots", new JsonObject { ["item_id"] = GhostJson.WriteId(item) }, CancellationToken.None).ConfigureAwait(false);
                    if (again.Outcome == GhostOutcome.Ok && I(again.Result!.Value, "count") > 0) return true;
                    if (await MoveAsync(m.Id, m.Name, m.Spot, need).ConfigureAwait(false) != true) return false;      // it could not go back: stop here, nothing is lost
                }
            }
        return false;
    }

    /// <summary>True = it stands there, false = refused, null = sent but not seen.</summary>
    private async Task<bool?> MoveAsync(long id, string name, FitSpot to, BuildNeed need)
    {
        var r = await client.ActAsync("move_module", new JsonObject { ["module_id"] = GhostJson.WriteId(id), ["section_id"] = GhostJson.WriteId(to.SectionId), ["x"] = to.X, ["y"] = to.Y, ["level"] = to.Level, ["rotation"] = to.Turn },
            new CommandIntent(IntentKind.Build, "shift " + name + " aside", need.Id), CancellationToken.None).ConfigureAwait(false);
        if (r.Outcome is GhostOutcome.Denied or GhostOutcome.GameRefused) return false;
        for (int i = 0; i < 15; i++)
        {
            if (await ModulesAsync(CancellationToken.None).ConfigureAwait(false) is { } now && now.FirstOrDefault(m => m.Id == id).Spot is { } at && at.SectionId == to.SectionId && at.X == to.X && at.Y == to.Y && at.Level == to.Level) return true;
            await Task.Delay(TimeSpan.FromSeconds(1), time).ConfigureAwait(false);
        }
        return null;
    }
}
