using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Config;

public static class ConfigLoader
{
    internal const string DefaultGhostExe = @"C:\CCP\EVE Frontier\stillness\bin64\ghostprotocol.exe";

    private static readonly string[] TopKeys = ["version", "program", "ghost_exe", "upkeep", "reserves", "mining", "travel", "safety", "approvals", "production", "discord"];
    private static readonly string[] GoalKeys = ["id", "item", "measure", "minimum", "target", "priority"];
    private static readonly string[] UpkeepKeys = [.. GoalKeys, "from_tier"];
    private static readonly string[] ReserveKeys = ["item", "keep"];
    private static readonly string[] MiningKeys = ["mode", "rules", "max_beam_seconds", "cargo_margin_m3", "min_lens_health", "places", "avoid"];
    private static readonly string[] AvoidKeys = ["solar_system_id", "position", "radius_m", "site_id"];
    private static readonly PlaceRules DefaultRules = new(null, 400, true);
    private static readonly string[] RulesKeys = ["max_distance_m", "max_trip_fuel_kg", "no_threats"];
    private static readonly string[] PlaceKeys = ["id", "solar_system_id", "site_id", "position", "radius_m", "ores", "max_units_per_trip"];
    private static readonly string[] TravelKeys = ["allow_cast", "min_arrival_chance", "fuel_safety_factor", "max_local_flight_m", "max_leap_m", "hop_above_m", "allow_hop", "home", "retreat_position"];
    private static readonly string[] HomeKeys = ["solar_system_id", "site_id"];
    private static readonly string[] SafetyKeys = ["fuel_reserve_kg", "fuel_reserve_minutes", "refuel_below_kg", "min_hull_fraction", "min_capacitor_fraction", "max_session_minutes", "auto_retreat", "take_over_seconds", "heat_limit_k", "heat_resume_k", "threat_clearance_m"];
    private static readonly string[] ApprovalKeys = ["signed_ship_operations", "power_ship", "respawn_wilderness"];
    private static readonly string[] ProductionKeys = ["min_yield_ratio"];

    internal static readonly Regex IdPattern = new("^[a-z0-9-]{1,32}$", RegexOptions.CultureInvariant);

    internal static readonly ConditionalWeakTable<AutomationConfig, ConfigLines> LineTable = new();

    /// <summary>Loads the config file (or <c>automation.local.yaml</c> next to it, if present) and the tier files in <c>tiers/</c> beside it.</summary>
    public static ConfigResult Load(string path)
    {
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            string actual = path;
            if (string.Equals(Path.GetFileName(path), "automation.yaml", StringComparison.OrdinalIgnoreCase))
            {
                string local = Path.Combine(dir, "automation.local.yaml");
                if (File.Exists(local)) actual = local;
            }
            if (!File.Exists(actual))
                return new ConfigResult(null, [new ConfigIssue(true, "", 0, $"config file not found: {actual}")]);
            string yaml = File.ReadAllText(actual);
            var tiers = new List<(string FileName, string Yaml)>();
            string tierDir = Path.Combine(dir, "tiers");
            if (Directory.Exists(tierDir))
                foreach (string f in Directory.GetFiles(tierDir, "*.yaml").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                    tiers.Add((Path.GetFileName(f), File.ReadAllText(f)));
            return ParseWithTiers(yaml, Path.GetFileName(actual), tiers);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ConfigResult(null, [new ConfigIssue(true, "", 0, $"cannot read {path}: {e.Message}")]);
        }
    }

    /// <summary>Parses the main file only. Rules that need the tier files (tier required, <c>from_tier</c>, <c>limits.places</c>) are not checked here.</summary>
    public static ConfigResult Parse(string yaml, string sourceName) => ParseCore(yaml, sourceName, null);

    /// <summary>Parses the main file together with the tier files (file name and text, in file name order).</summary>
    public static ConfigResult ParseWithTiers(string yaml, string sourceName, IReadOnlyList<(string FileName, string Yaml)> tierFiles)
        => ParseCore(yaml, sourceName, tierFiles);

    internal static YamlNode? LoadRoot(string yaml, IssueSink sink)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            if (stream.Documents.Count == 0) { sink.Error("", 1, "the file is empty"); return null; }
            if (stream.Documents.Count > 1) { sink.Error("", 1, "the file has more than one YAML document"); return null; }
            return stream.Documents[0].RootNode;
        }
        catch (YamlDotNet.Core.YamlException e)
        {
            sink.Error("", e.Start.Ln(), "not valid YAML: " + (e.InnerException?.Message ?? e.Message));
            return null;
        }
        catch (ArgumentException e)
        {
            sink.Error("", 1, "not valid YAML: " + e.Message);
            return null;
        }
    }

    internal sealed record GoalEntry(GoalConfig Goal, string Path, int Line, string? FromTier, int FromTierLine, int ItemLine);

    private static ConfigResult ParseCore(string yaml, string sourceName, IReadOnlyList<(string FileName, string Yaml)>? tierFiles)
    {
        _ = sourceName;
        var main = new IssueSink("");
        var lines = new ConfigLines();
        var all = new List<ConfigIssue>();

        var root = LoadRoot(yaml, main);
        string program = "hbrak-frontier";
        string ghostExe = DefaultGhostExe;
        var upkeepEntries = new List<GoalEntry>();
        var reserves = new List<ReserveConfig>();
        MiningConfig mining = new(PlaceMode.Rules, DefaultRules, 120, 1.0, 0.1, []);
        TravelConfig travel = new(false, 0.95, 1.25, 15000, null, null, null);
        SafetyConfig safety = new(100, 60, 300, 0.7, 0.35, 240, true, 0);
        ApprovalConfig approvals = new(true, true);
        double minYield = 0.5;
        DiscordConfig discord = new(true, null);
        var placeIds = new List<(string Id, int Line)>();

        if (root != null)
        {
            var top = MapReader.Open(root, "", main, TopKeys);
            if (top != null)
            {
                long? version = top.Long("version", required: true);
                if (version.HasValue && version.Value != 1) top.Error("version", $"version must be 1 (it is {version.Value.ToString(CultureInfo.InvariantCulture)})");
                program = top.Str("program") ?? program;
                ghostExe = top.Str("ghost_exe") ?? ghostExe;

                ReadUpkeep(top, main, upkeepEntries);
                ReadReserves(top, main, reserves);
                mining = ReadMining(top, main, lines, placeIds);
                travel = ReadTravel(top, main);
                safety = ReadSafety(top, main);
                var ap = top.Map("approvals", ApprovalKeys);
                if (ap != null)
                    approvals = new ApprovalConfig(ap.Bool("signed_ship_operations") ?? true, ap.Bool("power_ship") ?? true) { RespawnWilderness = ap.Bool("respawn_wilderness") ?? true };
                var prod = top.Map("production", ProductionKeys);
                if (prod != null) minYield = prod.Number("min_yield_ratio", min: 0, max: 1) ?? minYield;
                var dc = top.Map("discord", ["enabled", "quiet_hours"]);
                if (dc != null)
                {
                    string? quiet = dc.Str("quiet_hours");
                    if (quiet is not null && (quiet.Trim().Length == 0 || quiet.Trim() is "null" or "~" or "none")) quiet = null;
                    if (quiet != null && !System.Text.RegularExpressions.Regex.IsMatch(quiet, @"^([01]\d|2[0-3]):[0-5]\d-([01]\d|2[0-3]):[0-5]\d$"))
                        dc.Error("quiet_hours", "quiet_hours must look like \"23:00-08:00\" (local time) or be empty");
                    discord = new DiscordConfig(dc.Bool("enabled") ?? true, quiet);
                }
            }
        }

        // goal-level cross checks in the main file
        var allGoals = new List<(GoalEntry E, IssueSink S)>(upkeepEntries.Select(e => (e, main)));
        CheckGoalList(upkeepEntries, main, "upkeep");
        if (root != null && upkeepEntries.Count == 0 && !main.HasError)
            main.Warn("upkeep", 1, "no upkeep goals: nothing is kept in stock outside the tiers");
        if (safety.FuelReserveKg >= safety.RefuelBelowKg)
            main.Warn("safety.fuel_reserve_kg", 1, "fuel_reserve_kg is not below refuel_below_kg, so refuelling would start only after the reserve is touched");

        // tiers
        var tiers = new List<TierConfig>();
        var tierSinks = new List<IssueSink>();
        if (tierFiles != null)
        {
            var parsed = new List<TierLoader.Parsed>();
            foreach (var (fileName, text) in tierFiles)
            {
                var sink = new IssueSink(fileName + ": ");
                tierSinks.Add(sink);
                var p = TierLoader.Read(text, sink, new HashSet<string>(placeIds.Select(x => x.Id), StringComparer.Ordinal), true);
                if (p != null) parsed.Add(p);
            }
            if (tierFiles.Count == 0)
                main.Error("tiers", 1, "no tier file found: put at least one file like config/tiers/01-start.yaml next to automation.yaml");
            TierLoader.CrossCheck(parsed, tierSinks, main, upkeepEntries, tierFiles.Select(f => f.FileName).ToList());
            foreach (var p in parsed) { tiers.Add(p.Tier); allGoals.AddRange(p.Goals.Select(e => (e, p.Sink))); }
        }

        // tank_and_cargo only for one item
        string? tankItem = null;
        foreach (var (e, sink) in allGoals.Where(x => x.E.Goal.Measure == StockMeasure.TankAndCargo))
        {
            if (tankItem == null) tankItem = e.Goal.Item;
            else if (!string.Equals(tankItem.Trim(), e.Goal.Item.Trim(), StringComparison.OrdinalIgnoreCase))
                sink.Error(e.Path + ".measure", e.Line, $"tank_and_cargo is only allowed for one item (already used for '{tankItem}', now '{e.Goal.Item}')");
        }

        all.AddRange(main.All);
        foreach (var s in tierSinks) all.AddRange(s.All);
        bool hasError = all.Any(i => i.IsError);
        if (hasError) return new ConfigResult(null, all);

        var cfg = new AutomationConfig(program, ghostExe, upkeepEntries.Select(e => new UpkeepConfig(e.Goal, e.FromTier)).ToList(), tiers, reserves, mining, travel, safety, approvals, minYield) { Discord = discord };
        for (int i = 0; i < upkeepEntries.Count; i++) { lines.Set($"upkeep[{i}]", upkeepEntries[i].Line); lines.Set($"upkeep[{i}].item", upkeepEntries[i].ItemLine); }
        LineTable.Add(cfg, lines);
        return new ConfigResult(cfg, all);
    }

    // ------------------------------------------------------------------ goals

    internal static GoalEntry? ReadGoal(MapReader m, bool upkeep)
    {
        string? id = m.Str("id", required: true);
        string? item = m.Str("item", required: true);
        string? measure = m.Str("measure");
        double? min = m.Number("minimum", required: true, min: 0);
        double? target = m.Number("target", required: true);
        int? prio = m.Int("priority", required: true, min: 1, max: 99);
        string? from = upkeep ? m.Str("from_tier") : null;
        bool ok = true;
        if (id != null && !IdPattern.IsMatch(id))
        {
            m.Error("id", $"id '{id}' must be 1-32 characters of a-z, 0-9 and '-'");
            ok = false;
        }
        else if (id != null && id.StartsWith("build-", StringComparison.Ordinal))
        {
            m.Error("id", $"goal ids starting with 'build-' are reserved (id '{id}')");
            ok = false;
        }
        if (item != null && item.Trim().Length == 0) { m.Error("item", "item must not be empty"); ok = false; }
        var meas = StockMeasure.Cargo;
        if (measure != null)
        {
            if (measure == "cargo") meas = StockMeasure.Cargo;
            else if (measure == "tank_and_cargo") meas = StockMeasure.TankAndCargo;
            else { m.Error("measure", $"measure must be 'cargo' or 'tank_and_cargo' (it is '{measure}')"); ok = false; }
        }
        if (min.HasValue && target.HasValue && min.Value >= target.Value)
        {
            m.Error("minimum", $"minimum ({Num.F(min.Value)}) must be less than target ({Num.F(target.Value)})");
            ok = false;
        }
        if (id == null || item == null || !min.HasValue || !target.HasValue || !prio.HasValue || !ok) return null;
        int fromLine = m.Has("from_tier") ? m.LineOf("from_tier") : 0;
        return new GoalEntry(new GoalConfig(id, item.Trim(), meas, min.Value, target.Value, prio.Value), m.Path, m.Line, from, fromLine, m.LineOf("item"));
    }

    internal static void CheckGoalList(List<GoalEntry> goals, IssueSink sink, string scope)
    {
        var byItem = new Dictionary<string, GoalEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in goals)
        {
            if (byItem.TryGetValue(e.Goal.Item, out var prev))
                sink.Error(e.Path + ".item", e.Line, $"two goals for '{e.Goal.Item}' in {scope}: '{prev.Goal.Id}' and '{e.Goal.Id}'");
            else byItem[e.Goal.Item] = e;
        }
    }

    private static void ReadUpkeep(MapReader top, IssueSink sink, List<GoalEntry> into)
    {
        var seq = top.Seq("upkeep");
        if (seq == null) return;
        for (int i = 0; i < seq.Children.Count; i++)
        {
            var m = MapReader.Open(seq.Children[i], $"upkeep[{i}]", sink, UpkeepKeys);
            if (m == null) continue;
            var e = ReadGoal(m, true);
            if (e != null) into.Add(e);
        }
    }

    private static void ReadReserves(MapReader top, IssueSink sink, List<ReserveConfig> into)
    {
        var seq = top.Seq("reserves");
        if (seq == null) return;
        for (int i = 0; i < seq.Children.Count; i++)
        {
            var m = MapReader.Open(seq.Children[i], $"reserves[{i}]", sink, ReserveKeys);
            if (m == null) continue;
            string? item = m.Str("item", required: true);
            double? keep = m.Number("keep", required: true, min: 0);
            if (item != null && keep.HasValue) into.Add(new ReserveConfig(item.Trim(), keep.Value));
        }
    }

    // ------------------------------------------------------------------ mining

    private static MiningConfig ReadMining(MapReader top, IssueSink sink, ConfigLines lines, List<(string Id, int Line)> placeIds)
    {
        var def = new MiningConfig(PlaceMode.Rules, DefaultRules, 120, 1.0, 0.1, []);
        var m = top.Map("mining", MiningKeys);
        if (m == null) return def;
        var mode = PlaceMode.Rules;      // spec 23: the app chooses rocks itself unless the user asks for "approved"
        string? modeText = m.Str("mode");
        if (modeText != null)
        {
            if (modeText == "approved") mode = PlaceMode.Approved;
            else if (modeText == "rules") mode = PlaceMode.Rules;
            else m.Error("mode", $"mode must be 'approved' or 'rules' (it is '{modeText}')");
        }
        PlaceRules? rules = DefaultRules;
        var rm = m.Map("rules", RulesKeys);
        if (rm != null)
        {
            // spec 23: every key is optional; max_distance_m null or absent = no fixed limit
            double? maxDistance = null;
            if (rm.Has("max_distance_m") && rm.Str("max_distance_m")?.Trim() is { } md && md is not ("null" or "~" or ""))
                maxDistance = rm.Number("max_distance_m", min: 0, minExclusive: true);
            double maxFuel = rm.Number("max_trip_fuel_kg", min: 0) ?? DefaultRules.MaxTripFuelKg;
            bool noThreats = rm.Bool("no_threats") ?? true;
            if (!noThreats) rm.Error("no_threats", "no_threats: false is refused: a rule must never allow mining next to a threat");
            else rules = new PlaceRules(maxDistance, maxFuel, true);
        }
        double beam = m.Number("max_beam_seconds", min: 0, minExclusive: true) ?? def.MaxBeamSeconds;
        double margin = m.Number("cargo_margin_m3", min: 0) ?? def.CargoMarginM3;
        double lens = m.Number("min_lens_health", min: 0, max: 1) ?? def.MinLensHealth;

        var places = new List<MiningPlace>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var seq = m.Seq("places");
        if (seq != null)
            for (int i = 0; i < seq.Children.Count; i++)
            {
                string path = $"mining.places[{i}]";
                var pm = MapReader.Open(seq.Children[i], path, sink, PlaceKeys);
                if (pm == null) continue;
                bool ok = true;
                string? id = pm.Str("id", required: true);
                if (id != null)
                {
                    if (!IdPattern.IsMatch(id)) { pm.Error("id", $"id '{id}' must be 1-32 characters of a-z, 0-9 and '-'"); ok = false; }
                    else if (seen.TryGetValue(id, out int prevLine)) { pm.Error("id", $"place id '{id}' is used twice (first on line {prevLine.ToString(CultureInfo.InvariantCulture)})"); ok = false; }
                    else { seen[id] = pm.LineOf("id"); placeIds.Add((id, pm.LineOf("id"))); }
                }
                else ok = false;
                int? system = pm.Int("solar_system_id", required: true, min: 0);
                long? site = pm.Long("site_id", min: 0);
                var pos = pm.Vec("position");
                if (!pm.Has("site_id") && !pm.Has("position"))
                {
                    pm.Error("position", "a place needs a position or a site_id");
                    ok = false;
                }
                double? radius = pm.Number("radius_m", required: true, min: 1, max: 1_000_000);
                var ores = new List<string>();
                bool oreBad = false;
                var oseq = pm.Seq("ores");
                if (oseq != null)
                    foreach (var o in oseq.Children)
                    {
                        if (o is YamlScalarNode os && !string.IsNullOrWhiteSpace(os.Value)) ores.Add(os.Value.Trim());
                        else { pm.Error("ores", "every ore must be a name"); ok = false; oreBad = true; }
                    }
                if (ores.Count == 0 && !oreBad) { pm.Error("ores", "a place needs at least one ore"); ok = false; }
                double? units = pm.Number("max_units_per_trip", required: true, min: 0, minExclusive: true);
                if (!ok || id == null || !system.HasValue || !radius.HasValue || !units.HasValue) continue;
                if (!site.HasValue && !pos.HasValue) continue;
                places.Add(new MiningPlace(id, system.Value, site, pos, radius.Value, ores, units.Value));
                lines.Set($"mining.places[{i}]", pm.Line);
                for (int j = 0; j < ores.Count; j++)
                    lines.Set($"mining.places[{i}].ores[{j}]", oseq != null ? oseq.Children[j].Start.Ln() : pm.Line);
            }
        var avoid = new List<AvoidArea>();
        var aseq = m.Seq("avoid");
        if (aseq != null)
            for (int i = 0; i < aseq.Children.Count; i++)
            {
                var am = MapReader.Open(aseq.Children[i], $"mining.avoid[{i}]", sink, AvoidKeys);
                if (am == null) continue;
                int? system = am.Int("solar_system_id", min: 0);
                long? site = am.Long("site_id", min: 0);
                var pos = am.Vec("position");
                double? radius = am.Number("radius_m", min: 0, minExclusive: true);
                if (!site.HasValue && !(pos.HasValue && radius.HasValue))
                {
                    am.Error("position", "an avoid entry needs a site_id, or a position and a radius_m");
                    continue;
                }
                avoid.Add(new AvoidArea(system, pos, radius ?? 0, site));
            }
        return new MiningConfig(mode, rules, beam, margin, lens, places) { Avoid = avoid };
    }

    // ------------------------------------------------------------------ travel, safety

    private static TravelConfig ReadTravel(MapReader top, IssueSink sink)
    {
        _ = sink;
        var def = new TravelConfig(true, 0.8, 1.25, 15000, null, null, null);
        var m = top.Map("travel", TravelKeys);
        if (m == null) return def;
        bool allow = m.Bool("allow_cast") ?? def.AllowCast;
        double chance = m.Number("min_arrival_chance", min: 0, max: 1) ?? def.MinArrivalChance;
        double factor = m.Number("fuel_safety_factor", min: 1) ?? def.FuelSafetyFactor;
        double flight = m.Number("max_local_flight_m", min: 0, minExclusive: true) ?? def.MaxLocalFlightM;
        double leap = m.Number("max_leap_m", min: 0, minExclusive: true) ?? def.MaxLeapM;
        double hopAbove = m.Number("hop_above_m", min: 0, minExclusive: true) ?? def.HopAboveM;
        bool allowHop = m.Bool("allow_hop") ?? def.AllowHop;
        if (hopAbove > leap)
            m.Error(m.Has("hop_above_m") ? "hop_above_m" : "max_leap_m", $"hop_above_m ({Num.F(hopAbove)}) must not be more than max_leap_m ({Num.F(leap)})");
        long? homeSite = null;
        int? homeSystem = null;
        var hm = m.Map("home", HomeKeys);
        if (hm != null)
        {
            homeSystem = hm.Int("solar_system_id", min: 0);
            homeSite = hm.Long("site_id", min: 0);
            if (!homeSystem.HasValue && !homeSite.HasValue && !hm.Has("solar_system_id") && !hm.Has("site_id"))
                hm.Error("solar_system_id", "home needs a solar_system_id and a site_id");
        }
        var retreat = m.Vec("retreat_position");
        return new TravelConfig(allow, chance, factor, flight, homeSite, homeSystem, retreat) { AllowHop = allowHop, MaxLeapM = leap, HopAboveM = hopAbove };
    }

    private static SafetyConfig ReadSafety(MapReader top, IssueSink sink)
    {
        _ = sink;
        var d = new SafetyConfig(100, 60, 300, 0.7, 0.35, 240, true, 0);
        var m = top.Map("safety", SafetyKeys);
        if (m == null) return d;
        double heatLimit = m.Number("heat_limit_k", min: 0, minExclusive: true) ?? d.HeatLimitK;
        double heatResume = m.Number("heat_resume_k", min: 0, minExclusive: true) ?? d.HeatResumeK;
        double clearance = m.Number("threat_clearance_m", min: 10_000, max: 200_000) ?? d.ThreatClearanceM;
        if (heatLimit > 495)
            m.Error("heat_limit_k", $"heat_limit_k must be at most 495 (it is {Num.F(heatLimit)}): the pilot is hurt above 500 K");
        else if (heatResume >= heatLimit)
            m.Error(m.Has("heat_resume_k") ? "heat_resume_k" : "heat_limit_k", $"heat_resume_k ({Num.F(heatResume)}) must be below heat_limit_k ({Num.F(heatLimit)})");
        return new SafetyConfig(
            m.Number("fuel_reserve_kg", min: 0) ?? d.FuelReserveKg,
            m.Number("fuel_reserve_minutes", min: 0) ?? d.FuelReserveMinutes,
            m.Number("refuel_below_kg", min: 0) ?? d.RefuelBelowKg,
            m.Number("min_hull_fraction", min: 0, max: 1) ?? d.MinHullFraction,
            m.Number("min_capacitor_fraction", min: 0.25, max: 1) ?? d.MinCapacitorFraction,
            m.Number("max_session_minutes", min: 0, minExclusive: true) ?? d.MaxSessionMinutes,
            m.Bool("auto_retreat") ?? d.AutoRetreat,
            m.Number("take_over_seconds", min: 0, max: 120) ?? d.TakeOverSeconds)
        { HeatLimitK = heatLimit, HeatResumeK = heatResume, ThreatClearanceM = clearance };
    }
}

/// <summary>Source lines of config entries, kept beside a loaded config so that <see cref="ConfigResolver"/> can point at them.</summary>
internal sealed class ConfigLines
{
    private readonly Dictionary<string, int> _lines = new(StringComparer.Ordinal);
    public void Set(string path, int line) => _lines[path] = line;
    public int Get(string path) => _lines.TryGetValue(path, out int l) ? l : 0;
}
