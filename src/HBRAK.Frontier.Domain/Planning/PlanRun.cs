using System.Globalization;

namespace HBRAK.Frontier.Domain.Planning;

internal sealed class GoalInfo
{
    public GoalConfig G = null!;
    public int Order;
    public int Type;                 // 0 = unknown
    public double Have;
    public double InFlight;
    public bool Active;
    public bool Blocked;
    public GoalState State = GoalState.Idle;
    public string Explanation = string.Empty;
}

internal sealed class PlanRun
{
    private readonly PlannerInput _in;
    private readonly PlannerLimits _lim;
    private readonly WorldSnapshot _w;
    private readonly Dictionary<int, string> _names = new();
    private readonly Dictionary<int, double> _vol = new();
    private readonly Dictionary<int, MaterialUnit> _unit = new();
    private readonly Dictionary<string, List<int>> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _fold = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RInfo> _recipes = new();
    private readonly Dictionary<int, RInfo> _recipeById = new();
    private readonly double _capacity;
    private readonly double _free;
    private readonly List<(int Type, double Keep)> _reserves = new();
    private readonly List<string> _problems = new();
    private readonly HashSet<string> _problemSet = new(StringComparer.Ordinal);
    private List<GoalInfo> _goals = new();
    private HashSet<int> _goalTypes = new();
    private long _seq;

    public PlanRun(PlannerInput input, PlannerLimits lim)
    {
        _in = input;
        _lim = lim;
        _w = input.World;
        foreach (var kv in _w.TypeNames.OrderBy(k => k.Key))
        {
            _names[kv.Key] = kv.Value;
            Index(_exact, kv.Value, kv.Key);
            Index(_fold, kv.Value, kv.Key);
        }
        foreach (var kv in _w.VolumePerUnit) _vol[kv.Key] = kv.Value;
        foreach (var r in _w.Recipes.OrderBy(r => r.RecipeId))
        {
            if (_recipeById.ContainsKey(r.RecipeId)) continue;
            var info = MakeInfo(r);
            _recipes.Add(info);
            _recipeById[r.RecipeId] = info;
        }
        foreach (var c in _w.Cargo) _unit[c.TypeId] = c.Unit;
        var open = _w.Containers.Where(c => !c.Dedicated).ToList();
        _capacity = open.Sum(c => c.Capacity);
        _free = open.Sum(c => Math.Max(0, c.Free));
        foreach (var rc in _in.Config.Reserves)
            if (ResolveType(rc.Item, out int id, out _) && id != 0) _reserves.Add((id, rc.Keep));
    }

    internal IReadOnlyList<RInfo> AllRecipes => _recipes;

    private static void Index(Dictionary<string, List<int>> d, string name, int id)
    {
        if (!d.TryGetValue(name, out var l)) d[name] = l = new List<int>();
        if (!l.Contains(id)) l.Add(id);
    }

    private RInfo MakeInfo(Recipe r)
    {
        var inputs = new List<RIn>();
        foreach (var i in r.Inputs.OrderBy(i => i.Index))
        {
            var ri = new RIn
            {
                Index = i.Index, TypeId = i.TypeId ?? 0, PerRun = i.PerRun, PerRunM3 = i.PerRunM3, Unit = i.Unit,
                Fit = i.TypeId.HasValue || i.Fitting == null ? null : i.Fitting.GroupBy(x => x.TypeId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity)),
                Cands = i.TypeId.HasValue ? [] : i.QualifyingTypeIds.Distinct().OrderBy(x => x).ToArray(),
            };
            inputs.Add(ri);
            if (ri.TypeId != 0) _unit.TryAdd(ri.TypeId, i.Unit);
            foreach (var c in ri.Cands) _unit.TryAdd(c, i.Unit);
        }
        var outs = r.Outputs.GroupBy(o => o.TypeId).OrderBy(g => g.Key).Select(g => (g.Key, g.Sum(o => o.PerRun))).ToArray();
        foreach (var o in r.Outputs) _unit.TryAdd(o.TypeId, o.Unit);
        return new RInfo { R = r, Inputs = inputs.ToArray(), Outputs = outs, Facilities = r.FacilityIds.OrderBy(x => x).ToArray() };
    }

    // ---------------------------------------------------------------- names

    internal string Name(int type) => _names.TryGetValue(type, out var n) ? n : "type " + type.ToString(CultureInfo.InvariantCulture);

    internal MaterialUnit UnitOf(int type, MaterialUnit fallback) => _unit.TryGetValue(type, out var u) ? u : fallback;

    internal bool ResolveType(string item, out int id, out string? problem)
    {
        id = 0;
        problem = null;
        if (item.Length > 0 && item.All(char.IsAsciiDigit) && int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out int num))
        {
            if (_names.ContainsKey(num)) { id = num; return true; }
            problem = $"unknown item {item}: no fitted facility shows it";
            return false;
        }
        if (_exact.TryGetValue(item, out var l1))
        {
            if (l1.Count == 1) { id = l1[0]; return true; }
            problem = $"item {item} matches several type ids; use the id";
            return false;
        }
        if (_fold.TryGetValue(item, out var l2))
        {
            if (l2.Count == 1) { id = l2[0]; return true; }
            problem = $"item {item} matches several type ids; use the id";
            return false;
        }
        problem = $"unknown item {item}: no fitted facility shows it";
        return false;
    }

    internal void Problem(string text)
    {
        if (_problemSet.Add(text)) _problems.Add(text);
    }

    // ---------------------------------------------------------------- run

    public PlannerResult Run()
    {
        _goals = _in.Goals
            .OrderBy(g => g.Priority).ThenBy(g => g.Id, StringComparer.Ordinal)
            .Select((g, i) => new GoalInfo { G = g, Order = i }).ToList();

        var cargo = new Dictionary<int, double>();
        foreach (var c in _w.Cargo.OrderBy(c => c.TypeId).ThenBy(c => c.ItemId)) cargo[c.TypeId] = cargo.GetValueOrDefault(c.TypeId) + c.Quantity;

        var inflight = new Dictionary<int, double>();
        foreach (var f in _w.Facilities.OrderBy(f => f.ModuleId))
        {
            var job = f.Job;
            if (job?.RecipeId is not int rid || !_recipeById.TryGetValue(rid, out var ri)) continue;
            double runs = job.Runs ?? 0;
            foreach (var (t, q) in ri.Outputs) inflight[t] = inflight.GetValueOrDefault(t) + q * runs;
        }

        // pass 1: type, have, state
        foreach (var gi in _goals)
        {
            if (!ResolveType(gi.G.Item, out int type, out string? prob))
            {
                gi.Blocked = true;
                gi.State = GoalState.Blocked;
                gi.Explanation = prob ?? "unknown item";
                Problem(prob ?? "unknown item " + gi.G.Item);
                continue;
            }
            gi.Type = type;
            gi.Have = cargo.GetValueOrDefault(type);
            if (gi.G.Measure == StockMeasure.TankAndCargo)
            {
                if (_w.Vitals.Fuel is not double fuel)
                {
                    gi.Blocked = true;
                    gi.State = GoalState.Blocked;
                    gi.Explanation = $"{gi.G.Id}: fuel unknown, cannot judge the stock of {Name(type)}.";
                    Problem("fuel unknown");
                    continue;
                }
                gi.Have += fuel + _w.Vitals.FuelOffline;
            }
            gi.InFlight = inflight.GetValueOrDefault(type);
            bool was = _in.ActiveGoals.Contains(gi.G.Id);
            gi.Active = gi.Have < gi.G.Minimum - 1e-9 || (was && gi.Have < gi.G.Target - 1e-9);
            gi.State = gi.Active ? GoalState.Active : GoalState.Idle;
        }
        _goalTypes = _goals.Where(g => g.Type != 0).Select(g => g.Type).ToHashSet();

        var ledger = new Dictionary<int, double>(cargo);
        foreach (var kv in inflight.OrderBy(k => k.Key)) ledger[kv.Key] = ledger.GetValueOrDefault(kv.Key) + kv.Value;
        var cargoNow = new Dictionary<int, double>(cargo);

        var statuses = new List<GoalStatus>();
        var steps = new List<PlanStep>();
        var acquisitions = new List<Acquisition>();
        double waste = 0;
        var usedFacilities = new HashSet<long>();

        foreach (var gi in _goals)
        {
            if (!gi.Blocked && gi.Active)
                Process(gi, ref ledger, cargoNow, steps, acquisitions, ref waste, usedFacilities);
            else if (!gi.Blocked)
                gi.Explanation = $"{Name(gi.Type)}: have {Fmt.N(gi.Have)}, minimum {Fmt.N(gi.G.Minimum)}, nothing to do.";
            statuses.Add(new GoalStatus(gi.G.Id, gi.Type, gi.Have, gi.InFlight, gi.G.Minimum, gi.G.Target, gi.State, gi.Explanation));
        }

        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gi in _goals)
        {
            if (gi.Type == 0 || (gi.Blocked && gi.State == GoalState.Blocked && !gi.Active))
            {
                if (_in.ActiveGoals.Contains(gi.G.Id)) active.Add(gi.G.Id);
            }
            else if (gi.Active) active.Add(gi.G.Id);
        }

        var surplus = Surplus(ledger);
        var plan = new Plan(statuses, steps, acquisitions, waste, surplus, _problems);
        return new PlannerResult(plan, active);
    }

    /// <summary>Items some tier, blueprint, charge or goal names: never surplus.</summary>
    private bool IsNamedByPlan(int type, string cargoName)
    {
        bool Hit(string? name, int? id) => id.HasValue ? id.Value == type : name != null && string.Equals(name.Trim(), cargoName.Trim(), StringComparison.OrdinalIgnoreCase);
        bool HitText(string t) => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n == type : Hit(t, null);
        var cfg = _in.Config;
        foreach (var u in cfg.Upkeep) if (HitText(u.Goal.Item)) return true;
        foreach (var g in _in.Goals) if (HitText(g.Item)) return true;
        foreach (var t in cfg.Tiers)
        {
            foreach (var g in t.Stock) if (HitText(g.Item)) return true;
            foreach (var bp in t.Blueprints)
            {
                foreach (var m in bp.Modules)
                {
                    if (Hit(m.Item.Name, m.Item.TypeId)) return true;
                    if (m.Charge != null && HitText(m.Charge)) return true;
                    foreach (var l in m.LinkTo) if (Hit(l.Name, l.TypeId)) return true;
                }
                foreach (var sct in bp.Sections) if (Hit(sct.Item.Name, sct.Item.TypeId)) return true;
            }
        }
        return false;
    }

    private List<SurplusStack> Surplus(Dictionary<int, double> ledger)
    {
        var res = new List<SurplusStack>();
        var fuelTypes = _w.Cargo.Where(c => c.IsFuel).Select(c => c.TypeId).ToHashSet();
        // only bulk materials and recipe inputs can be called surplus; whether anything else (a charge, a module) is needed cannot be known
        var recipeInputs = _recipes.SelectMany(r => r.Inputs).Where(i => !i.IsTrait).Select(i => i.TypeId).ToHashSet();
        var traitMaterials = _recipes.SelectMany(r => r.Inputs).SelectMany(i => i.Cands).ToHashSet();
        bool ChargeOrModule(int t) => _w.Modules.Any(m => m.TypeId == t || m.Charge?.TypeId == t);
        foreach (var grp in _w.Cargo.GroupBy(c => c.TypeId).OrderBy(g => g.Key))
        {
            int t = grp.Key;
            if (_goalTypes.Contains(t) || fuelTypes.Contains(t) || ChargeOrModule(t)) continue;
            var first = grp.First();
            bool known = first.Unit == MaterialUnit.Kg || recipeInputs.Contains(t) || traitMaterials.Contains(t);
            if (!known || IsNamedByPlan(t, first.Name)) continue;
            double qty = grp.Sum(c => c.Quantity);
            double left = Math.Min(qty, Math.Max(0, ledger.GetValueOrDefault(t)));
            double keep = _reserves.Where(r => r.Type == t).Select(r => r.Keep).DefaultIfEmpty(0).Max();
            double extra = left - keep;
            if (extra <= 1e-9) continue;
            double? v = _vol.TryGetValue(t, out var vv) ? extra * vv : null;
            res.Add(new SurplusStack(t, extra, first.Unit, v));
        }
        return res;
    }

    // ---------------------------------------------------------------- keep-back

    internal double KeepBack(int type, GoalInfo cur)
    {
        double keep = 0;
        foreach (var r in _reserves)
            if (r.Type == type && r.Keep > keep) keep = r.Keep;
        foreach (var o in _goals)
        {
            if (ReferenceEquals(o, cur) || o.Type != type) continue;
            double floor = o.Active && o.Order < cur.Order ? o.G.Target : o.G.Minimum;
            if (floor > keep) keep = floor;
        }
        return keep;
    }

    // ---------------------------------------------------------------- one goal

    private void Process(GoalInfo gi, ref Dictionary<int, double> ledger, Dictionary<int, double> cargoNow, List<PlanStep> steps,
        List<Acquisition> acquisitions, ref double waste, HashSet<long> usedFacilities)
    {
        var g = gi.G;
        string name = Name(gi.Type);
        double deficit = g.Target - gi.Have - gi.InFlight;
        string why = gi.Have < g.Minimum - 1e-9
            ? $"{name}: have {Fmt.N(gi.Have)}, below minimum {Fmt.N(g.Minimum)}"
            : $"{name}: have {Fmt.N(gi.Have)}, still filling up to target {Fmt.N(g.Target)}";
        if (deficit <= 1e-9)
        {
            gi.State = GoalState.Completing;
            gi.Explanation = $"{why}; {Fmt.N(gi.InFlight)} already in production covers the target {Fmt.N(g.Target)}.";
            return;
        }

        // storage check
        if (_vol.TryGetValue(gi.Type, out double vol))
        {
            double tank = g.Measure == StockMeasure.TankAndCargo ? _w.Vitals.FuelCapacity ?? 0 : 0;
            double need = Math.Max(0, g.Target - tank) * vol;
            if (need > _capacity + 1e-9)
            {
                gi.Blocked = true;
                gi.State = GoalState.Blocked;
                string msg = $"target does not fit: needs {Fmt.N(need)} m3, hold is {Fmt.N(_capacity)} m3";
                gi.Explanation = $"{name}: {msg}.";
                Problem($"{name}: {msg}");
                return;
            }
            double others = _w.Containers.Where(c => !c.Dedicated).Sum(c => c.Used) - _w.Cargo.Where(c => c.TypeId == gi.Type).Sum(c => c.Volume);
            if (need > _capacity - Math.Max(0, others) + 1e-9)
                Problem($"{name}: target needs {Fmt.N(need)} m3 but only {Fmt.N(Math.Max(0, _capacity - others))} m3 is left after other cargo");
        }
        else
        {
            Problem($"storage need unknown: volume of {name} is not known");
        }

        var search = new GoalSearch(this, gi, ledger, deficit, _lim, _in, _goalTypes, () => ++_seq);
        var best = search.Run();
        foreach (var p in search.Problems) Problem(p);
        if (best == null)
        {
            gi.Blocked = true;
            gi.State = GoalState.Blocked;
            string reason = search.Problems.Count > 0 ? search.Problems[0] : "no route to make it was found";
            gi.Explanation = $"{why}; blocked: {reason}.";
            if (search.Problems.Count == 0) Problem($"{name}: no route to make it was found");
            return;
        }

        gi.State = GoalState.Active;
        waste += best.Waste;
        ledger = best.Ledger;

        var raws = new List<(int Type, double Qty, MaterialUnit Unit, bool Source)>();
        var rn = new List<RawNode>();
        for (var r = best.Raws; r != null; r = r.Next) rn.Add(r);
        rn.Reverse();
        foreach (var r in rn)
        {
            int ix = raws.FindIndex(x => x.Type == r.TypeId);
            if (ix < 0) raws.Add((r.TypeId, r.Qty, r.Unit, r.Source));
            else raws[ix] = (r.TypeId, raws[ix].Qty + r.Qty, raws[ix].Unit, raws[ix].Source && r.Source);
        }
        foreach (var r in raws)
        {
            string rname = Name(r.Type);
            bool isOre = _w.Recipes.Any(x => x.Kind == RecipeKind.Refine && x.Inputs.Any(i => i.TypeId == r.Type));
            string ex = r.Source
                ? $"Obtain {Fmt.N(r.Qty)} {Fmt.Unit(r.Unit)} of {rname} for {name}: an approved place lists it."
                : isOre
                    ? $"Obtain {Fmt.N(r.Qty)} {Fmt.Unit(r.Unit)} of {rname} for {name}: no approved place lists it."
                    : $"Obtain {Fmt.N(r.Qty)} {Fmt.Unit(r.Unit)} of {rname} for {name}: no recipe makes it and no place mines it, so it must be looted or traded.";
            acquisitions.Add(new Acquisition(g.Id, r.Type, r.Qty, r.Unit, r.Source, ex));
        }

        var made = BuildSteps(gi, best, cargoNow, usedFacilities, search);
        steps.AddRange(made);
        string route = made.Count == 0 ? "nothing to make" : string.Join(", ", made.Select(s => $"{Fmt.N(s.Runs)} x {s.RecipeName}"));
        gi.Explanation = $"{why}; making {Fmt.N(deficit)} more up to target {Fmt.N(g.Target)}: {route}"
            + (raws.Count > 0 ? $"; to obtain: {string.Join(", ", raws.Select(r => $"{Fmt.N(r.Qty)} {Name(r.Type)}"))}" : string.Empty) + ".";
    }

    // ---------------------------------------------------------------- steps

    private sealed class MStep
    {
        public RInfo R = null!;
        public double F;
        public double Runs;
        public SortedDictionary<int, (int Type, double Qty)> Inputs = new();
        public SortedDictionary<int, double> Out = new();
        public int MinUse = int.MaxValue;
        public List<int> Uses = new();
    }

    /// <summary>kg per run of one material in one input (a volume input is converted with the volume of that material).</summary>
    private double PerRunKg(RInfo r, int inputIndex, int type)
    {
        var ri = r.Inputs.First(x => x.Index == inputIndex);
        if (ri.PerRunM3.HasValue && _vol.TryGetValue(type, out double v) && v > 0) return ri.PerRunM3.Value / v;
        return ri.PerRun;
    }

    /// <summary>Cuts one use of a recipe into runs with one material per input: whole use unless a trait input was given to several materials (split runs).</summary>
    private List<(double Runs, SortedDictionary<int, (int Type, double Qty)> Inputs)> Segments(UseNode u, SortedDictionary<int, List<(int Type, double Qty)>> ch)
    {
        var res = new List<(double, SortedDictionary<int, (int, double)>)>();
        var splitInputs = ch.Where(kv => kv.Value.Count > 1).ToList();
        if (splitInputs.Count == 0)
        {
            var one = new SortedDictionary<int, (int, double)>();
            foreach (var kv in ch) one[kv.Key] = kv.Value[0];
            res.Add((u.Runs, one));
            return res;
        }
        var ranges = new Dictionary<int, List<(int Type, double Lo, double Hi)>>();
        var cuts = new SortedSet<double> { 0, u.Runs };
        foreach (var kv in splitInputs)
        {
            var list = new List<(int, double, double)>();
            var sorted = kv.Value.OrderBy(x => x.Type).ToList();
            double acc = 0;
            for (int j = 0; j < sorted.Count; j++)
            {
                double perKg = PerRunKg(u.Recipe, kv.Key, sorted[j].Type);
                double share = perKg > 1e-12 ? Math.Round(sorted[j].Qty / perKg) : 0;
                double hi = j == sorted.Count - 1 ? u.Runs : Math.Min(u.Runs, acc + share);
                if (hi > acc + 1e-9) { list.Add((sorted[j].Type, acc, hi)); cuts.Add(hi); acc = hi; }
            }
            ranges[kv.Key] = list;
        }
        var points = cuts.ToList();
        for (int p = 0; p + 1 < points.Count; p++)
        {
            double lo = points[p], hi = points[p + 1];
            if (hi - lo < 1e-9) continue;
            var seg = new SortedDictionary<int, (int, double)>();
            foreach (var kv in ch)
            {
                if (ranges.TryGetValue(kv.Key, out var rg))
                {
                    var hit = rg.FirstOrDefault(x => x.Lo <= lo + 1e-9 && lo < x.Hi - 1e-9);
                    seg[kv.Key] = (hit.Type, (hi - lo) * PerRunKg(u.Recipe, kv.Key, hit.Type));
                }
                else seg[kv.Key] = (kv.Value[0].Type, kv.Value[0].Qty * (hi - lo) / u.Runs);
            }
            res.Add((hi - lo, seg));
        }
        return res;
    }

    private readonly Dictionary<(int Recipe, int Input, int Type), double> _fitHanded = new();

    private List<PlanStep> BuildSteps(GoalInfo gi, SState best, Dictionary<int, double> cargoNow, HashSet<long> usedFacilities, GoalSearch search)
    {
        var uses = new List<UseNode>();
        for (var u = best.Uses; u != null; u = u.Next) uses.Add(u);
        uses.Reverse();
        var choices = new Dictionary<int, SortedDictionary<int, List<(int Type, double Qty)>>>();
        var chain = new List<ChoiceNode>();
        for (var c = best.Choices; c != null; c = c.Next) chain.Add(c);
        chain.Reverse();
        foreach (var c in chain)
        {
            if (!choices.TryGetValue(c.Use, out var d)) choices[c.Use] = d = new SortedDictionary<int, List<(int, double)>>();
            if (!d.TryGetValue(c.InputIndex, out var l)) d[c.InputIndex] = l = new List<(int, double)>();
            l.Add((c.TypeId, c.Qty));
        }

        // merge uses of the same recipe with the same materials; a use with split runs becomes one step per material
        var merged = new List<MStep>();
        var byKey = new Dictionary<string, MStep>(StringComparer.Ordinal);
        var useToSteps = new Dictionary<int, List<MStep>>();
        foreach (var u in uses)
        {
            var ch = choices.GetValueOrDefault(u.Id) ?? new SortedDictionary<int, List<(int, double)>>();
            string outSig = string.Join(",", u.OutF.OrderBy(k => k.Key).Select(k => k.Key.ToString(CultureInfo.InvariantCulture) + "=" + k.Value.ToString("R", CultureInfo.InvariantCulture)));
            foreach (var (segRuns, segInputs) in Segments(u, ch))
            {
                string key = u.Recipe.Id.ToString(CultureInfo.InvariantCulture) + "|" + u.F.ToString("R", CultureInfo.InvariantCulture) + "|" + outSig + "|"
                    + string.Join(",", segInputs.Select(k => k.Key.ToString(CultureInfo.InvariantCulture) + ":" + k.Value.Type.ToString(CultureInfo.InvariantCulture)));
                if (!byKey.TryGetValue(key, out var m))
                {
                    m = new MStep { R = u.Recipe, F = u.F };
                    byKey[key] = m;
                    merged.Add(m);
                }
                m.Runs += segRuns;
                m.MinUse = Math.Min(m.MinUse, u.Id);
                if (!m.Uses.Contains(u.Id)) m.Uses.Add(u.Id);
                foreach (var kv in segInputs)
                    m.Inputs[kv.Key] = m.Inputs.TryGetValue(kv.Key, out var old) ? (kv.Value.Type, old.Qty + kv.Value.Qty) : kv.Value;
                foreach (var (ot, q) in u.Recipe.Outputs)
                    m.Out[ot] = m.Out.GetValueOrDefault(ot) + q * u.OutF.GetValueOrDefault(ot, 1) * segRuns;
                if (!useToSteps.TryGetValue(u.Id, out var sl)) useToSteps[u.Id] = sl = new List<MStep>();
                if (!sl.Contains(m)) sl.Add(m);
            }
        }

        // edges: producer -> consumer
        int n = merged.Count;
        var edges = new HashSet<(int From, int To)>();
        for (int i = 0; i < n; i++)
        {
            foreach (var uid in merged[i].Uses)
            {
                var node = uses.First(x => x.Id == uid);
                if (node.Parent >= 0 && useToSteps.TryGetValue(node.Parent, out var parents))
                    foreach (var pm in parents)
                    {
                        int pi = merged.IndexOf(pm);
                        if (pi != i) edges.Add((i, pi));
                    }
            }
        }
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
            {
                if (a == b) continue;
                if (merged[a].R.Outputs.Any(o => merged[b].Inputs.Values.Any(iv => iv.Type == o.Type))) edges.Add((a, b));
            }
        var order = new List<int>();
        var placed = new bool[n];
        while (order.Count < n)
        {
            int pick = -1;
            for (int i = 0; i < n; i++)
            {
                if (placed[i]) continue;
                bool ok = true;
                for (int j = 0; j < n && ok; j++)
                    if (!placed[j] && j != i && edges.Contains((j, i))) ok = false;
                if (ok && (pick < 0 || merged[i].MinUse < merged[pick].MinUse)) pick = i;
            }
            if (pick < 0)
                for (int i = 0; i < n; i++)
                    if (!placed[i] && (pick < 0 || merged[i].MinUse < merged[pick].MinUse)) pick = i;
            placed[pick] = true;
            order.Add(pick);
        }

        // demand for explanations
        var demand = new Dictionary<int, double>();
        for (var c = best.Consumes; c != null; c = c.Next) demand[c.TypeId] = demand.GetValueOrDefault(c.TypeId) + c.Qty;
        var remaining = new Dictionary<int, double>();
        foreach (var kv in demand)
        {
            double fromStock = kv.Key == gi.Type ? 0 : Math.Max(0, search.StartLedgerValue(kv.Key) - KeepBack(kv.Key, gi));
            remaining[kv.Key] = Math.Max(0, kv.Value - Math.Min(kv.Value, fromStock));
        }

        var result = new List<PlanStep>();
        foreach (int idx in order)
        {
            var m = merged[idx];
            var r = m.R;
            double runs = m.Runs;
            var inputs = m.Inputs.Select(kv => new InputChoice(kv.Key, kv.Value.Type, kv.Value.Qty)).ToList();
            var outputs = r.Outputs.Select(o => new RecipeOutput(o.Type, m.Out.GetValueOrDefault(o.Type), UnitOf(o.Type, MaterialUnit.Units))).ToList();

            // explanation of outputs
            var outParts = new List<string>();
            foreach (var o in outputs)
            {
                double need = Math.Min(o.PerRun, remaining.GetValueOrDefault(o.TypeId));
                if (need > 1e-9)
                {
                    remaining[o.TypeId] = remaining[o.TypeId] - need;
                    outParts.Add($"{Name(o.TypeId)} {Fmt.N(o.PerRun)} {Fmt.Unit(o.Unit)} (need {Fmt.N(need)})");
                }
            }
            if (outParts.Count == 0 && outputs.Count > 0)
                outParts.Add($"{Name(outputs[0].TypeId)} {Fmt.N(outputs[0].PerRun)} {Fmt.Unit(outputs[0].Unit)}");
            string verb = r.R.Kind == RecipeKind.Refine ? "Refine" : "Print";
            var text = new System.Text.StringBuilder();
            text.Append($"{verb} {Fmt.N(runs)} x {r.R.Name}: gives {Fmt.List(outParts)}.");
            foreach (var ri in r.Inputs.Where(x => x.IsTrait))
                if (m.Inputs.TryGetValue(ri.Index, out var cv))
                    text.Append($" Input {ri.Index} uses {Name(cv.Type)} ({Fmt.N(cv.Qty)} {Fmt.Unit(UnitOf(cv.Type, ri.Unit))}).");

            // material in cargo right now
            int startable = (int)Math.Floor(runs + 1e-9);
            var missing = new List<string>();
            foreach (var iv in inputs)
            {
                double perRun = iv.Quantity / runs;
                if (perRun <= 1e-12) continue;
                double avail = Math.Max(0, cargoNow.GetValueOrDefault(iv.TypeId) - KeepBack(iv.TypeId, gi));
                var inDef = r.Inputs.First(x => x.Index == iv.InputIndex);
                if (inDef.IsTrait && inDef.Fit != null)
                    avail = Math.Min(avail, Math.Max(0, inDef.Fit.GetValueOrDefault(iv.TypeId) - _fitHanded.GetValueOrDefault((r.Id, iv.InputIndex, iv.TypeId))));
                int can = (int)Math.Floor(avail / perRun + 1e-9);
                startable = Math.Min(startable, can);
                double shortBy = iv.Quantity - avail;
                if (shortBy > 1e-9) missing.Add($"{Name(iv.TypeId)} {Fmt.N(shortBy)} {Fmt.Unit(UnitOf(iv.TypeId, MaterialUnit.Units))}");
            }
            startable = Math.Min(startable, Math.Max(0, r.R.MaxRuns));
            startable = Math.Max(0, startable);
            bool haveMaterial = startable > 0;

            // room
            bool roomBlocked = false;
            if (haveMaterial)
            {
                bool known = true;
                double inM3 = 0, outM3 = 0;
                foreach (var iv in inputs)
                {
                    if (_vol.TryGetValue(iv.TypeId, out var v)) inM3 += iv.Quantity / runs * v; else known = false;
                }
                foreach (var o in outputs)
                {
                    if (_vol.TryGetValue(o.TypeId, out var v)) outM3 += o.PerRun / runs * v; else known = false;
                }
                if (!known)
                {
                    if (startable > 1) startable = 1;
                    text.Append(" A volume is unknown, so at most 1 run is started at a time.");
                }
                else if (outM3 > inM3 + 1e-9)
                {
                    int byRoom = (int)Math.Floor(_free / (outM3 - inM3) + 1e-9);
                    if (byRoom < startable) startable = byRoom;
                    if (startable <= 0) { startable = 0; roomBlocked = true; }
                }
            }

            // facility
            long? facility = null;
            StepState state;
            if (!haveMaterial) state = StepState.WaitingForInput;
            else if (roomBlocked) state = StepState.CargoFull;
            else
            {
                var cand = r.Facilities.Select(id => _w.Facilities.FirstOrDefault(f => f.ModuleId == id)).Where(f => f != null && f.Online).ToList();
                if (cand.Count == 0) state = StepState.FacilityOffline;
                else
                {
                    var free = cand.Where(f => f!.Job == null && !usedFacilities.Contains(f.ModuleId)).OrderBy(f => f!.ModuleId).FirstOrDefault();
                    if (free == null) state = StepState.FacilityBusy;
                    else
                    {
                        state = StepState.Ready;
                        facility = free.ModuleId;
                        usedFacilities.Add(free.ModuleId);
                    }
                }
            }

            // hand out cargo
            if (startable > 0)
                foreach (var iv in inputs)
                {
                    double use = iv.Quantity / runs * startable;
                    cargoNow[iv.TypeId] = Math.Max(0, cargoNow.GetValueOrDefault(iv.TypeId) - use);
                    var inDef = r.Inputs.First(x => x.Index == iv.InputIndex);
                    if (inDef.IsTrait && inDef.Fit != null)
                    {
                        var fk = (r.Id, iv.InputIndex, iv.TypeId);
                        _fitHanded[fk] = _fitHanded.GetValueOrDefault(fk) + use;
                    }
                }

            switch (state)
            {
                case StepState.Ready: text.Append($" Ready: {startable} of {Fmt.N(runs)} runs can start now."); break;
                case StepState.WaitingForInput: text.Append(missing.Count > 0 ? $" Waiting for input: missing {Fmt.List(missing)}." : " Waiting for input."); break;
                case StepState.CargoFull: text.Append(" No room in the hold for the outputs."); break;
                case StepState.FacilityOffline: text.Append(" No online facility can run it."); break;
                case StepState.FacilityBusy: text.Append(" The facility is busy."); break;
            }
            result.Add(new PlanStep(gi.G.Id, r.Id, r.R.Name, runs, startable, facility, inputs, outputs, state, false, text.ToString()));
        }
        return result;
    }
}
