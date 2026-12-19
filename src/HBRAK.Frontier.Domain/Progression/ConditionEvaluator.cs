using System.Globalization;
using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Domain.Progression;

/// <summary>The assembly a check looks at: the one aboard, or what was last seen of another one.</summary>
internal sealed record AssemblyView(IReadOnlyList<ModuleState> Modules, IReadOnlyList<SectionState> Sections, IReadOnlyList<CargoStack> Cargo);

/// <summary>What the checks that look beyond the snapshot need: ore evidence, quiet sites, how far a threat blocks (spec 17, C5).</summary>
public sealed record ConditionContext(IReadOnlyList<PlaceRecord> Places, IReadOnlyList<(int System, Vec3 At)> QuietSites, double ThreatClearanceM)
{
    public IReadOnlyList<QuietSite> QuietRecords { get; init; } = [];
    public static readonly ConditionContext Empty = new([], [], 50_000);
}

public static class ConditionEvaluator
{
    internal static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(string name, int typeId, string wantName, int? wantId)
        => wantId.HasValue ? typeId == wantId.Value : SameName(name, wantName);   // a given type_id is the only key: two types can share a name

    internal static AssemblyView? View(WorldSnapshot w, string role)
    {
        if (SameName(role, w.AssemblyRole)) return new AssemblyView(w.Modules, w.Sections, w.Cargo);
        var other = w.OtherAssemblies.FirstOrDefault(a => SameName(a.Role, role));
        return other == null ? null : new AssemblyView(other.Modules, other.Sections, other.Cargo);
    }

    private static string Arg(TierCondition c, string key) => c.Args.TryGetValue(key, out var v) ? v : string.Empty;
    private static bool Has(TierCondition c, string key) => c.Args.ContainsKey(key);

    private static int? TypeIdArg(TierCondition c)
        => c.Args.TryGetValue("type_id", out var v) && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : null;

    private static double Dbl(TierCondition c, string key, double def)
        => c.Args.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : def;

    private static ConditionResult R(TierCondition c, Truth t, string detail) => new(c, t, detail);
    private static ConditionResult B(TierCondition c, bool b, string detail) => new(c, b ? Truth.True : Truth.False, detail);

    private static string N(double v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    public static ConditionResult Evaluate(TierCondition c, WorldSnapshot w) => Evaluate(c, w, ConditionContext.Empty);

    /// <summary>Role <c>any</c>: the assembly aboard and every remembered one.</summary>
    internal static IReadOnlyList<AssemblyView> Views(WorldSnapshot w, string role)
    {
        if (SameName(role, "any"))
        {
            var all = new List<AssemblyView> { new(w.Modules, w.Sections, w.Cargo) };
            all.AddRange(w.OtherAssemblies.Select(a => new AssemblyView(a.Modules, a.Sections, a.Cargo)));
            return all;
        }
        var v = View(w, role);
        return v == null ? [] : [v];
    }

    public static ConditionResult Evaluate(TierCondition c, WorldSnapshot w, ConditionContext ctx)
    {
        string role = Has(c, "role") ? Arg(c, "role") : "ship";
        switch (c.Check)
        {
            case "powered":
                return B(c, w.ShipPowered, w.ShipPowered ? "main power is on" : "main power is off");
            case "module_fitted":
            case "module_online":
            {
                var views = Views(w, role);
                if (views.Count == 0) return R(c, Truth.False, $"assembly '{role}' has never been seen");
                int want = (int)Dbl(c, "count", 1);
                bool online = c.Check == "module_online";
                string what = Has(c, "group") ? "group " + Arg(c, "group") : Arg(c, "item");
                int have = views.Sum(v => v.Modules.Count(m => (!online || m.Online) && (Has(c, "group")
                    ? SameName(m.Group, Arg(c, "group"))
                    : Matches(m.Name, m.TypeId, Arg(c, "item"), TypeIdArg(c)))));
                return B(c, have >= want, $"{have} of {want} {what} {(online ? "online" : "fitted")}");
            }
            case "facility":
            {
                string item = Arg(c, "item");
                var f = w.Facilities.Where(x => SameName(x.Name, item)).ToList();
                bool ok = f.Any(x => x.Online);
                return B(c, ok, f.Count == 0 ? $"{item} is not among the facilities" : ok ? $"{item} is online" : $"{item} is offline");
            }
            case "can_mine":
            {
                var ext = w.Modules.Where(m => SameName(m.Group, "Extractor")).ToList();
                bool ok = ext.Any(m => m.Online && m.Charge != null);
                string d = ext.Count == 0 ? "no extractor fitted" : ext.Any(m => m.Online) ? (ok ? "extractor online with a charge" : "extractor has no charge") : "extractor is offline";
                return B(c, ok, d);
            }
            case "can_fly":
                if (!w.ShipPowered) return R(c, Truth.Unknown, "unknown while main power is off");
                if (w.Ship.MaxSpeed is not double ms) return R(c, Truth.Unknown, "top speed not known");
                return B(c, ms > 0, $"top speed {N(ms)}");
            case "can_cast":
                if (!w.ShipPowered) return R(c, Truth.Unknown, "unknown while main power is off");
                if (w.CanCast is not bool cc) return R(c, Truth.Unknown, "cast ability not known");
                return B(c, cc, cc ? "can cast" : "cannot cast");
            case "can_leap":
                if (!w.ShipPowered) return R(c, Truth.Unknown, "unknown while main power is off");
                if (w.CanLeap is not bool cl) return R(c, Truth.Unknown, "leap ability not known");
                return B(c, cl, cl ? "can leap" : "cannot leap: a Leap and a Leap Booster must be online");
            case "source_known":
                return SourceKnown(c, w, ctx);
            case "quiet_site":
                return QuietSite(c, w, ctx);
            case "left_start":
                return B(c, !w.Vitals.InStartCloud, w.Vitals.InStartCloud ? "still in the start cloud" : "outside the start cloud");
            case "cargo_capacity":
            {
                double cap = w.Containers.Sum(x => x.Capacity), want = Dbl(c, "at_least", 0);
                return B(c, cap >= want - 1e-9, $"capacity {N(cap)} m3, wanted {N(want)} m3");
            }
            case "sections":
            {
                var views = Views(w, role);
                if (views.Count == 0) return R(c, Truth.False, $"assembly '{role}' has never been seen");
                int have = views.Sum(v => v.Sections.Count(s => !Has(c, "item") || Matches(s.TypeName, s.TypeId, Arg(c, "item"), TypeIdArg(c))));
                double want = Dbl(c, "at_least", 0);
                return B(c, have >= want, $"{have} sections, wanted {N(want)}");
            }
            case "assembly":
            {
                var v = View(w, role);
                if (v == null) return R(c, Truth.False, $"assembly '{role}' is not known");
                if (Arg(c, "complete") != "true") return R(c, Truth.True, $"assembly '{role}' is known");
                return R(c, Truth.Unknown, "completeness is judged by the tier engine");   // replaced by TierEngine, which knows the blueprints
            }
            case "stock":
            {
                string item = Arg(c, "item");
                int? id = ResolveType(w, item, TypeIdArg(c));
                if (id == null) return R(c, Truth.Unknown, $"item {item} is not known yet");
                double have = w.Cargo.Where(x => x.TypeId == id.Value).Sum(x => x.Quantity);
                if (Arg(c, "measure") == "tank_and_cargo")
                {
                    if (w.Vitals.Fuel is not double fuel) return R(c, Truth.Unknown, "fuel not known");
                    have += fuel + w.Vitals.FuelOffline;
                }
                double want = Dbl(c, "at_least", 0);
                return B(c, have >= want - 1e-9, $"{item}: have {N(have)}, wanted {N(want)}");
            }
            default:
                return R(c, Truth.Unknown, $"unknown check '{c.Check}'");
        }
    }

    private static readonly TimeSpan ThreatMemory = TimeSpan.FromHours(24);
    private static readonly TimeSpan QuietMemory = TimeSpan.FromHours(48);

    /// <summary>The ore names of an <c>any_of</c> argument: separated by |, comma, semicolon or new line.</summary>
    internal static IReadOnlyList<string> NameList(string text)
        => text.Split(new[] { '|', ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static double Dist(Vec3 a, Vec3 b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static bool ThreatNear(WorldSnapshot w, int system, Vec3? at, double clearance, TimeSpan memory)
        => at.HasValue && w.Threats.Any(t => t.SolarSystemId == system && (t.Attacked || t.Ships > 0 || t.Npc) && w.TakenAt - t.LastSeen < memory && Dist(t.Position, at.Value) <= clearance);

    private static ConditionResult SourceKnown(TierCondition c, WorldSnapshot w, ConditionContext ctx)
    {
        var ores = NameList(Arg(c, "any_of"));
        string wanted = string.Join(" or ", ores);
        if (ores.Count == 0) return R(c, Truth.Unknown, "no ore named");
        int system = w.Ship.SolarSystemId;
        string? blockedBy = null;
        foreach (var p in ctx.Places.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            if (p.SolarSystemId != system) continue;
            string? ore = ores.FirstOrDefault(o => p.OresMined.Keys.Any(k => SameName(k, o))) ?? ores.FirstOrDefault(o => p.OresSeen.Keys.Any(k => SameName(k, o)));
            if (ore == null) continue;
            if (p.DepletedAt.HasValue && w.TakenAt - p.DepletedAt.Value < ThreatMemory) { blockedBy ??= $"{p.Id} was depleted in the last 24 h"; continue; }
            if ((p.LastThreat.HasValue && w.TakenAt - p.LastThreat.Value < ThreatMemory) || (p.ThreatCount > 0 && !p.LastThreat.HasValue) || ThreatNear(w, system, p.Position, ctx.ThreatClearanceM, ThreatMemory))
            {
                blockedBy ??= $"{p.Id} has a threat nearby";
                continue;
            }
            bool mined = p.OresMined.Keys.Any(k => SameName(k, ore));
            return B(c, true, $"{ore} is known at {p.Id} ({(mined ? "mined" : "seen")})");
        }
        return B(c, false, blockedBy == null ? $"no known place has {wanted}" : $"no usable place has {wanted}: {blockedBy}");
    }

    private static ConditionResult QuietSite(TierCondition c, WorldSnapshot w, ConditionContext ctx)
    {
        int system = w.Ship.SolarSystemId;
        if (ctx.QuietRecords.Count > 0)
        {
            var recs = ctx.QuietRecords.Where(q => q.SolarSystemId == system && q.Quiet && w.TakenAt - q.At <= QuietMemory).ToList();
            if (recs.Count == 0) return B(c, false, "no site was recorded quiet in this system within 48 h");
            foreach (var q in recs)
                if (!w.Threats.Any(t => t.SolarSystemId == system && (t.Attacked || t.Ships > 0 || t.Npc) && t.LastSeen > q.At && Dist(t.Position, q.Position) <= ctx.ThreatClearanceM))
                    return B(c, true, "a site was recorded quiet within 48 h and nothing was seen near it since");
            return B(c, false, "a threat was seen near every quiet site since it was recorded");
        }
        var here = ctx.QuietSites.Where(q => q.System == system).ToList();
        if (here.Count == 0) return B(c, false, "no quiet site is recorded in this system");
        foreach (var q in here)
            if (!ThreatNear(w, system, q.At, ctx.ThreatClearanceM, QuietMemory)) return B(c, true, "a quiet site is recorded and no threat was seen near it");
        return B(c, false, "every recorded quiet site has a threat nearby");
    }

    internal static int? ResolveType(WorldSnapshot w, string name, int? typeId)
    {
        if (typeId.HasValue) return w.TypeNames.ContainsKey(typeId.Value) ? typeId : null;
        foreach (var kv in w.TypeNames.OrderBy(k => k.Key))
            if (SameName(kv.Value, name)) return kv.Key;
        return null;
    }

    internal static bool NameKnown(WorldSnapshot w, ItemRef item)
        => item.TypeId.HasValue
            ? w.TypeNames.ContainsKey(item.TypeId.Value) || w.Modules.Any(m => m.TypeId == item.TypeId.Value) || w.Cargo.Any(m => m.TypeId == item.TypeId.Value)
            : w.TypeNames.Values.Any(n => SameName(n, item.Name))
              || w.Modules.Any(m => SameName(m.Name, item.Name))
              || w.Cargo.Any(m => SameName(m.Name, item.Name))
              || w.Sections.Any(s => SameName(s.TypeName, item.Name));
}
