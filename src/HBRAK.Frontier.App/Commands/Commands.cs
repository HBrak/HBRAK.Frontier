using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.App.Render;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;
using HBRAK.Frontier.Domain.Progression;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;

namespace HBRAK.Frontier.App.Commands;

internal static class Commands
{
    // ------------------------------------------------------------------ status
    public static async Task<int> StatusAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        var w = await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false);
        var tw = env.Out;
        tw.WriteLine(PlanText.Header(w));
        tw.WriteLine($"Ship {w.Ship.ShipItemId} in system {w.Ship.SolarSystemId}; speed {(w.Ship.MaxSpeed is double ms ? Text.N(ms) : "unknown")}; can cast: {(w.CanCast is bool c ? (c ? "yes" : "no") : "unknown")}");
        tw.WriteLine($"Hull {(w.Vitals.HullHp is double hp ? Text.N(hp) : "?")} hp   Capacitor {(w.Vitals.Capacitor is double cap ? Text.N(cap) : "?")}");
        foreach (var l in PlanText.Base(w)) tw.WriteLine(l);
        tw.WriteLine("MODULES:");
        foreach (var m in w.Modules) tw.WriteLine($"  {Text.Clean(m.Name, 40),-28} {Text.Clean(m.Group, 20),-16} {(m.Online ? "online" : "offline")}{(m.Charge != null ? ", charged" : "")}{(m.OfflineReason != null ? " (" + Text.Clean(m.OfflineReason, 60) + ")" : "")}");
        tw.WriteLine("FACILITIES:");
        foreach (var f in w.Facilities) tw.WriteLine($"  {Text.Clean(f.Name, 40),-28} {(f.Online ? "online" : "offline")}, {(f.Job == null ? "idle" : "job " + f.Job.State)}");
        tw.WriteLine("CARGO:");
        foreach (var s in w.Cargo) tw.WriteLine($"  {Text.Clean(s.Name, 40),-28} {Text.N(s.Quantity)} {(s.Unit == MaterialUnit.Kg ? "kg" : "units")}");
        tw.WriteLine("SECTIONS: " + (w.Sections.Count == 0 ? "none" : string.Join(", ", w.Sections.Select(s => $"{Text.Clean(s.TypeName, 40)} ({s.FreeConnectors} free connectors)"))));
        tw.WriteLine($"RECIPES: {w.Recipes.Count} known");
        foreach (var x in w.Warnings) tw.WriteLine("WARNING: " + Text.Clean(x, 200));
        if (ctx.RunLogPath != null) tw.WriteLine("Run log: " + ctx.RunLogPath);
        return ExitCodes.Ok;
    }

    private static void Warn(HostContext ctx)
    {
        foreach (var w in ctx.Warnings) ctx.Env.Error.WriteLine("warning: " + w);
    }

    // ------------------------------------------------------------------ plan
    public static async Task<int> PlanAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        return await RunPlanAsync(ctx, o.Watch, ct).ConfigureAwait(false);
    }

    public static async Task<int> RunPlanAsync(HostContext ctx, bool watch, CancellationToken ct)
    {
        var svc = new PlanService(ctx);
        if (watch) return await Dashboard.RunAsync(ctx, svc, ct).ConfigureAwait(false);
        var view = await svc.RunAsync(ct).ConfigureAwait(false);
        foreach (var l in PlanText.Full(view)) ctx.Env.Out.WriteLine(l);
        return ExitCodes.Ok;
    }

    public static async Task<int> ReplayAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        if (o.Args.Count != 2 || o.Args[1] != "plan")
        {
            env.Error.WriteLine("Usage: replay <log folder> plan");
            return ExitCodes.Usage;
        }
        await using var ctx = Startup.StartReplay(env, o, Path.GetFullPath(o.Args[0], env.CurrentDirectory));
        return await RunPlanAsync(ctx, false, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ tiers
    public static async Task<int> TiersAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        var w = await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false);
        var current = TierEngine.Evaluate(PlanService.MakeInput(ctx, w, null, null, new Dictionary<string, DateTimeOffset>()));
        int i = 0;
        foreach (var t in ctx.Config.Tiers)
        {
            i++;
            env.Out.WriteLine($"{i}. {Text.Clean(t.Id, 40)} \"{Text.Clean(t.Title, 60)}\"{(t.Id == current.TierId ? "   <- current" : "")}");
            if (t.Enter.Count > 0) env.Out.WriteLine("   enter:     " + Checks(t.Enter, w));
            env.Out.WriteLine("   milestone: " + (t.Milestone.Count == 0 ? "none" : Checks(t.Milestone, w)));
            env.Out.WriteLine("   keep:      " + (t.Keep.Count == 0 ? "none" : Checks(t.Keep, w)));
        }
        return ExitCodes.Ok;
    }

    private static string Checks(IReadOnlyList<TierCondition> cs, WorldSnapshot w)
        => string.Join(", ", cs.Select(c => $"{PlanText.Label(c)} {Text.Truth(ConditionEvaluator.Evaluate(c, w).Truth)}"));

    // ------------------------------------------------------------------ places
    public static async Task<int> PlacesAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        var w = await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false);
        var s = await ctx.Scanner!.ScanAsync(w, ct).ConfigureAwait(false);
        ctx.Places!.RecordScan(s);
        var places = ctx.Places.All;
        var tw = env.Out;
        tw.WriteLine($"PLACES: {places.Count} recorded; {s.Sites.Count} cast targets and {s.Nearby.Count} nearby objects seen now; {s.UnresolvedSignatures} unresolved signatures.");
        var tier = TierEngine.Evaluate(PlanService.MakeInput(ctx, w, null, null, new Dictionary<string, DateTimeOffset>()));
        var typeByName = w.TypeNames.GroupBy(k => k.Value, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Min(x => x.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var p in places.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            bool approved = ResourceLocator.IsApproved(p.Id, ctx.Config);
            double? dist = p.Position is { } pos && w.Ship.Position is { } me ? ResourceLocator.Distance(pos, me)
                : p.SiteId is long sid ? s.Sites.FirstOrDefault(x => x.BallId == sid)?.DistanceM : null;   // sites carry no position: the cast list has their distance
            tw.WriteLine($"  {Text.Clean(p.Id, 40)} [{Text.Clean(p.Kind, 20)}] system {p.SolarSystemId}{(p.SiteId != null ? ", site " + p.SiteId : "")}, {(approved ? "approved" : "not approved")}, {Text.Dist(dist)}");
            var ores = p.OresMined.Keys.Concat(p.OresSeen.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (ores.Count > 0) tw.WriteLine("      ores: " + string.Join(", ", ores.Select(x => $"{Text.Clean(x, 30)} ({(p.OresMined.TryGetValue(x, out var m) ? $"mined {Text.N(m)}" : $"seen {Text.N(p.OresSeen.GetValueOrDefault(x))}")}{Nearest(s, x)})")));
            foreach (var ore in ores)
                if (typeByName.TryGetValue(ore, out int tid))
                    foreach (var opt in ResourceLocator.Find(tid, w, s, places, ctx.Config, tier.Limits, new LocatorContext(ctx.Places.RockOres)).Where(x => x.PlaceId == p.Id))
                        tw.WriteLine($"      {Text.Clean(ore, 30)}: {(opt.Blockers.Count == 0 ? "no blockers" : "blocked: " + string.Join("; ", opt.Blockers.Select(b => Text.Clean(b, 100))))}");
            if (p.ThreatCount > 0) tw.WriteLine($"      threats seen: {p.ThreatCount}");
        }
        if (ctx.Places.RockOres.Count > 0)
            tw.WriteLine("ROCK -> ORE: " + string.Join(", ", ctx.Places.RockOres.OrderBy(k => k.Key).Select(k => $"{Text.Clean(w.TypeNames.GetValueOrDefault(k.Key, "type " + k.Key), 30)} -> {Text.Clean(w.TypeNames.GetValueOrDefault(k.Value, "type " + k.Value), 30)}")));
        var rocks = s.Nearby.Where(o => string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase)).GroupBy(o => o.TypeName).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (rocks.Count > 0)
            tw.WriteLine("ROCKS IN SIGHT: " + string.Join("; ", rocks.Select(g =>
            {
                int? rt = g.First().TypeId;
                string ore = rt is int id && ctx.Places.RockOres.TryGetValue(id, out int oid) ? $"ore {Text.Clean(w.TypeNames.GetValueOrDefault(oid, "type " + oid), 30)}" : "ore unknown, one sample chunk needed";
                return $"{Text.Clean(g.Key, 30)} x{g.Count()} ({ore}), nearest {Text.Dist(g.Where(o => o.DistanceM != null).Select(o => o.DistanceM).Min())}";
            })));
        if (s.Signals.Count > 0)
            tw.WriteLine("SIGNAL CLUSTERS: " + string.Join("; ", s.Signals.OrderBy(c => c.DistanceM).Take(8).Select(c => $"{c.Count} signals, {Text.Dist(c.DistanceM)}")));
        var quietSites = ctx.Places.QuietSites;
        if (quietSites.Count > 0)
            tw.WriteLine("QUIET SITES: " + string.Join("; ", quietSites.Select(q => $"system {q.SolarSystemId} ({Text.N(q.Position.X)}, {Text.N(q.Position.Y)}, {Text.N(q.Position.Z)}) {(q.Quiet ? "quiet" : "not quiet")} on {q.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}")));
        if (ctx.Places.Threats.Count > 0)
            tw.WriteLine("THREATS: " + string.Join("; ", ctx.Places.Threats.Select(t => $"{t.Ships} ship(s){(t.Attacked ? ", attacked us" : "")} seen {t.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}")));
        var candidates = places.Where(p => !ResourceLocator.IsApproved(p.Id, ctx.Config) && (p.OresSeen.Count > 0 || p.OresMined.Count > 0)).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        if (candidates.Count > 0)
        {
            tw.WriteLine();
            tw.WriteLine("Paste into mining.places in config/automation.yaml to approve a place (the app never approves one itself):");
            foreach (var p in candidates)
            {
                tw.WriteLine($"  - id: {p.Id}");
                tw.WriteLine($"    solar_system_id: {p.SolarSystemId}");
                if (p.SiteId != null) tw.WriteLine($"    site_id: \"{p.SiteId}\"");
                if (p.Position is { } v) tw.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "    position: [{0}, {1}, {2}]", Math.Round(v.X), Math.Round(v.Y), Math.Round(v.Z)));
                tw.WriteLine("    radius_m: 50000");
                tw.WriteLine("    ores: [" + string.Join(", ", p.OresMined.Keys.Concat(p.OresSeen.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal)) + "]");
                tw.WriteLine("    max_units_per_trip: 10");
            }
        }
        return ExitCodes.Ok;
    }

    private static string Nearest(Surroundings s, string ore)
    {
        double? best = null;
        foreach (var o in s.Nearby)
            if (o.DistanceM is double d && string.Equals(o.Kind, "Asteroid", StringComparison.OrdinalIgnoreCase) && string.Equals(o.TypeName, ore, StringComparison.OrdinalIgnoreCase) && (best == null || d < best)) best = d;
        return best is double b ? $", nearest {Text.Dist(b)}" : "";
    }

    // ------------------------------------------------------------------ capture
    public static async Task<int> CaptureAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        if (o.Args.Count is < 1 or > 2)
        {
            env.Error.WriteLine("Usage: capture <command> [json] [--out file]");
            return ExitCodes.Usage;
        }
        string command = o.Args[0];
        JsonObject? args = null;
        if (o.Args.Count == 2)
        {
            try { args = JsonNode.Parse(o.Args[1]) as JsonObject ?? throw new JsonException("not an object"); }
            catch (JsonException)
            {
                env.Error.WriteLine("The arguments must be a JSON object, for example '{\"category_ids\":[25]}'.");
                return ExitCodes.Usage;
            }
        }
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        var cmd = ctx.Guard.Find(command);
        if (cmd is null)
        {
            env.Error.WriteLine($"'{Text.Clean(command, 60)}' is not a command of the game's catalog.");
            return ExitCodes.Usage;
        }
        if (cmd.Effect != "read")
        {
            env.Error.WriteLine($"'{Text.Clean(command, 60)}' is not a read command (effect {Text.Clean(cmd.Effect, 20)}); capture only runs reads, and nothing was sent.");
            return ExitCodes.Usage;
        }
        var reply = await ctx.Client.ReadAsync(command, args, ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || reply.Result is not { } result) throw Failures.From(reply, ctx.Config.GhostExe);
        string path = o.OutFile != null ? Path.GetFullPath(o.OutFile, env.CurrentDirectory)
            : Path.Combine(ctx.Paths.CapturesDir, $"{command}-{env.Time.GetLocalNow().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, result.GetRawText(), new UTF8Encoding(false), ct).ConfigureAwait(false);
        env.Out.WriteLine($"Saved the raw answer of {command} to {path}");
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ events
    public static async Task<int> EventsAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
        Warn(ctx);
        env.Out.WriteLine("Listening for game events (Ctrl+C to stop). They are also written to the run log.");
        try
        {
            await foreach (var e in ctx.Transport.EventsAsync(ct).ConfigureAwait(false))
                env.Out.WriteLine($"{e.ReceivedAt.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)} {Text.Clean(e.Name, 40)} {Text.Clean(e.Payload.GetRawText(), 200)}");
        }
        catch (OperationCanceledException) { return ExitCodes.Stopped; }
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ baseline
    public static async Task<int> BaselineAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        if (o.Args.Count != 1 || o.Args[0] != "accept")
        {
            env.Error.WriteLine("Usage: baseline accept [--from <catalog.json>]");
            return ExitCodes.Usage;
        }
        var paths = Startup.ResolvePaths(env, o.ConfigPath);
        string catalog;
        if (o.FromFile != null)
        {
            string from = Path.GetFullPath(o.FromFile, env.CurrentDirectory);
            if (!File.Exists(from)) { env.Error.WriteLine($"The catalog file {from} does not exist."); return ExitCodes.Usage; }
            catalog = await File.ReadAllTextAsync(from, ct).ConfigureAwait(false);
        }
        else
        {
            await using var ctx = await Startup.StartLiveAsync(env, o, ct).ConfigureAwait(false);
            catalog = ctx.CatalogJson;
        }
        string existing = File.Exists(paths.BaselineFile) ? File.ReadAllText(paths.BaselineFile) : "";
        var guard = CatalogGuard.Create(catalog, existing);
        if (guard.Differences.Contains("live catalog is unreadable"))
        {
            env.Error.WriteLine("The catalog could not be read, so no baseline can be made from it.");
            return ExitCodes.Failure;
        }
        var diffs = guard.Differences.Where(d => !d.StartsWith("no readable baseline", StringComparison.Ordinal)).ToList();
        if (existing.Length == 0) env.Out.WriteLine("There is no baseline yet.");
        env.Out.WriteLine(diffs.Count == 0 ? "No differences in the commands and events this app uses." : "Differences found:");
        foreach (var d in diffs) env.Out.WriteLine("  - " + Text.Clean(d, 200));
        env.Out.Write($"Accept this catalog as the baseline and write {paths.BaselineFile}? [y/N] ");
        var answer = env.In.ReadLine();
        if (answer is null || !answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase))
        {
            env.Out.WriteLine("Nothing was written.");
            return ExitCodes.Ok;
        }
        string json = CatalogGuard.CreateBaseline(catalog, UsedCommands.Commands, UsedCommands.Events);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.BaselineFile)!);
        string tmp = paths.BaselineFile + ".tmp";
        await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(tmp, paths.BaselineFile, true);
        env.Out.WriteLine("Baseline written.");
        return ExitCodes.Ok;
    }
}
