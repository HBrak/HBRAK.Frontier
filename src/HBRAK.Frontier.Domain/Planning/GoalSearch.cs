using System.Globalization;
using System.Runtime.CompilerServices;

namespace HBRAK.Frontier.Domain.Planning;

/// <summary>Best-first search over recipe and material choices for one goal (spec 09 section 3).</summary>
internal sealed class GoalSearch
{
    private const double Eps = 1e-9;

    private readonly PlanRun _run;
    private readonly GoalInfo _gi;
    private readonly Dictionary<int, double> _start;
    private readonly double _deficit;
    private readonly PlannerLimits _lim;
    private readonly PlannerInput _in;
    private readonly HashSet<int> _goalTypes;
    private readonly Func<long> _nextSeq;
    private readonly TierLimits? _limits;
    private readonly Dictionary<int, List<RInfo>> _byOutput = new();
    private readonly PriorityQueue<SState, SState> _queue = new(new StateComparer());
    private readonly Dictionary<int, bool> _sourceCache = new();
    private readonly double _capacity;
    private readonly Dictionary<int, double> _vol;
    private readonly HashSet<string> _problemSet = new(StringComparer.Ordinal);

    public List<string> Problems { get; } = new();
    public Dictionary<int, double> Start => _start;

    public GoalSearch(PlanRun run, GoalInfo gi, Dictionary<int, double> start, double deficit, PlannerLimits lim, PlannerInput input,
        HashSet<int> goalTypes, Func<long> nextSeq)
    {
        _run = run;
        _gi = gi;
        _start = start;
        _deficit = deficit;
        _lim = lim;
        _in = input;
        _goalTypes = goalTypes;
        _nextSeq = nextSeq;
        _limits = gi.G.Measure == StockMeasure.TankAndCargo ? null : input.Limits;
        _vol = new Dictionary<int, double>(input.World.VolumePerUnit);
        _capacity = input.World.Containers.Where(c => !c.Dedicated).Sum(c => c.Capacity);
        foreach (var r in run.AllRecipes)
        {
            if (!RecipeAllowed(r)) continue;
            foreach (var (t, _) in r.Outputs)
            {
                if (!_byOutput.TryGetValue(t, out var l)) _byOutput[t] = l = new List<RInfo>();
                l.Add(r);
            }
        }
    }

    private void Note(string text)
    {
        if (_problemSet.Add(text)) Problems.Add(text);
    }

    private bool RecipeAllowed(RInfo r)
    {
        var set = _limits?.Recipes;
        if (set == null) return true;
        foreach (var s in set)
            if (string.Equals(s, r.R.Name, StringComparison.OrdinalIgnoreCase) || s == r.Id.ToString(CultureInfo.InvariantCulture)) return true;
        return false;
    }

    private static bool InSet(IReadOnlySet<string>? set, string name, int id)
    {
        if (set == null) return true;
        foreach (var s in set)
            if (string.Equals(s, name, StringComparison.OrdinalIgnoreCase) || s == id.ToString(CultureInfo.InvariantCulture)) return true;
        return false;
    }

    private bool HasSource(int type)
    {
        if (_sourceCache.TryGetValue(type, out bool v)) return v;
        string name = _run.Name(type);
        bool res = false;
        if (InSet(_limits?.Ores, name, type))
        {
            int system = _in.World.Ship.SolarSystemId;
            foreach (var p in _in.Config.Mining.Places)
            {
                if (p.SolarSystemId != system) continue;
                if (_limits?.Places != null && !_limits.Places.Contains(p.Id)) continue;
                foreach (var o in p.Ores)
                    if (string.Equals(o, name, StringComparison.OrdinalIgnoreCase) || o == type.ToString(CultureInfo.InvariantCulture)) { res = true; break; }
                if (res) break;
            }
            res |= _in.KnownOres?.Contains(name) == true;
        }
        _sourceCache[type] = res;
        return res;
    }

    private double Factor(int recipeId, int material, int output)
        => _in.YieldFactors.TryGetValue((recipeId, material, output), out double f) ? f : 1;

    private const int UnfitRank = 1 << 30;

    // ------------------------------------------------------------------ run

    /// <summary>Many small stacks give too many ways to share an input between materials (live 2026-12-19: no route for 300 Girders with 30 Bloom aboard, the printers stood still).
    /// Then a second search takes one material for each input.</summary>
    public SState? Run()
    {
        var found = Search(out bool capped);
        if (found is not null || !capped) return found;
        _oneMaterial = true;
        _queue.Clear();
        return Search(out _);
    }

    private bool _oneMaterial;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private SState? Search(out bool capped)
    {
        int goalType = _gi.Type;
        var root = new Need
        {
            TypeId = goalType, Quantity = _deficit, Unit = _run.UnitOf(goalType, MaterialUnit.Units), ForTypes = [], Depth = 0,
            ConsumerUse = -1, First = true,
        };
        var s0 = new SState { Needs = new NeedNode(root, null), Ledger = new Dictionary<int, double>(_start), Seq = _nextSeq() };
        _queue.Enqueue(s0, s0);

        var finished = new List<SState>();
        SState? first = null;
        int expansions = 0;
        capped = false;
        while (_queue.TryDequeue(out var s, out _))
        {
            if (first != null && Cost.Cmp12(s, first) > 0) break;
            if (s.Needs == null)
            {
                s.Waste = Waste(s);
                finished.Add(s);
                first ??= s;
                continue;
            }
            if (++expansions > _lim.MaxExpansions) { capped = true; break; }
            Expand(s);
        }
        if (finished.Count == 0)
        {
            if (capped && _oneMaterial) Note($"{_run.Name(goalType)}: search limit reached without a complete route");
            else if (!capped && Problems.Count == 0) Note($"{_run.Name(goalType)}: no way to make it was found");
            return null;
        }
        if (capped) Note($"{_run.Name(goalType)}: search limit reached, using the best route found so far");
        SState best = finished[0];
        for (int i = 1; i < finished.Count; i++)
            if (Cost.CmpFinal(finished[i], best) < 0) best = finished[i];
        return best;
    }

    private double Waste(SState s)
    {
        double end = 0, begin = 0;
        foreach (var kv in s.Ledger.OrderBy(k => k.Key))
            if (IsWasteType(kv.Key)) end += kv.Value;
        foreach (var kv in _start.OrderBy(k => k.Key))
            if (IsWasteType(kv.Key)) begin += kv.Value;
        return end - begin;
    }

    private bool IsWasteType(int type) => !_goalTypes.Contains(type) && _run.UnitOf(type, MaterialUnit.Units) == MaterialUnit.Kg;

    public double StartLedgerValue(int type) => _start.GetValueOrDefault(type);

    private void Push(SState child)
    {
        child.Seq = _nextSeq();
        _queue.Enqueue(child, child);
    }

    // ------------------------------------------------------------------ expand

    private void Expand(SState s)
    {
        var node = s.Needs!;
        var need = node.Need;
        if (need.Depth > _lim.MaxDepth) return;
        if (need.IsTrait) ExpandTrait(s, need, node.Next);
        else ExpandType(s, need, node.Next);
    }

    /// <summary>What the ledger can give of one type to a trait input: the ledger less the floors of other goals, and for a quality input (fitting stacks read) at most the fitting stock not yet used.</summary>
    private double AvailableFor(SState s, Need trait, int type)
    {
        double avail = Math.Max(0, s.Ledger.GetValueOrDefault(type) - _run.KeepBack(type, _gi));
        if (trait.Fit != null)
            avail = Math.Min(avail, Math.Max(0, trait.Fit.GetValueOrDefault(type) - s.FitUsed.GetValueOrDefault((trait.ConsumerRecipeId, trait.InputIndex, type))));
        return avail;
    }

    private Need MaterialNeed(Need trait, int type, double quantity) => new()
    {
        TypeId = type, Quantity = quantity, Unit = _run.UnitOf(type, trait.Unit), ForTypes = trait.ForTypes, Depth = trait.Depth,
        ConsumerUse = trait.ConsumerUse, InputIndex = trait.InputIndex, ConsumerRecipeId = trait.ConsumerRecipeId, MinF = trait.MinF, ConsumerOut = trait.ConsumerOut,
        FitLimit = trait.Fit == null ? null : trait.Fit.GetValueOrDefault(type), FitKey = (trait.ConsumerRecipeId, trait.InputIndex, type),
    };

    /// <summary>The game gives every stack of a type to the first input it fits: one type never feeds two inputs of the same job (live 2026-12-19: Girder with Nickel-iron twice was refused).</summary>
    private static bool UsedByOtherInput(SState s, Need trait, int type)
    {
        for (var n = s.Choices; n != null; n = n.Next)
            if (n.Use == trait.ConsumerUse && n.InputIndex != trait.InputIndex && n.TypeId == type) return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExpandTrait(SState s, Need need, NeedNode? rest)
    {
        // usable materials, with the whole runs their stock can cover
        var cands = new List<(int Type, double PerRunKg, double Qty, int Cover, double Avail)>();
        foreach (int c in need.Candidates)
        {
            if (Array.IndexOf(need.ForTypes, c) >= 0 || Array.IndexOf(need.Exclude, c) >= 0) continue;
            if (UsedByOtherInput(s, need, c)) continue;
            double fa = Factor(need.ConsumerRecipeId, c, need.ConsumerOut);
            if (fa <= 0 || fa < need.MinF - 1e-12) continue;
            double perKg = need.PerRun, qty = need.Quantity;
            if (need.IsVolume)
            {
                if (!_vol.TryGetValue(c, out double v) || v <= 0)
                {
                    Note($"{_run.Name(c)} cannot be used here: its volume is not known");
                    continue;
                }
                perKg = need.PerRun / v;
                qty = need.Quantity / v;
            }
            double avail = AvailableFor(s, need, c);
            int cover = perKg > 1e-12 ? (int)Math.Floor(avail / perKg + 1e-9) : 0;
            cands.Add((c, perKg, qty, cover, avail));
        }
        // split runs only when no single material can cover them all
        bool anyFull = cands.Any(x => x.Cover >= need.Runs - 1e-9);
        foreach (var (c, perKg, qty, cover, avail) in cands)
        {
            // a type that is aboard but does not fit the input is tried after all others
            bool unfit = need.Fit != null && need.Fit.GetValueOrDefault(c) <= 0 && _start.GetValueOrDefault(c) > 0;
            int idKey = c + (unfit ? UnfitRank : 0);

            var child = s.Copy();
            child.Needs = new NeedNode(MaterialNeed(need, c, qty), rest);
            child.Ids = [.. s.Ids, idKey];
            child.Choices = new ChoiceNode(need.ConsumerUse, need.InputIndex, c, qty, s.Choices);
            Push(child);

            if (_oneMaterial || anyFull || cover < 1 || cover >= need.Runs - 1e-9) continue;
            double part = Math.Min(cover * perKg, avail);
            var restNeed = new Need
            {
                IsTrait = true, Candidates = need.Candidates, IsVolume = need.IsVolume, Unit = need.Unit, ForTypes = need.ForTypes, Depth = need.Depth,
                ConsumerUse = need.ConsumerUse, InputIndex = need.InputIndex, ConsumerRecipeId = need.ConsumerRecipeId, MinF = need.MinF, ConsumerOut = need.ConsumerOut,
                PerRun = need.PerRun, Runs = need.Runs - cover, Quantity = need.PerRun * (need.Runs - cover), Exclude = [.. need.Exclude, c], Fit = need.Fit,
            };
            var split = s.Copy();
            split.Needs = new NeedNode(MaterialNeed(need, c, part), new NeedNode(restNeed, rest));
            split.Ids = [.. s.Ids, idKey];
            split.Choices = new ChoiceNode(need.ConsumerUse, need.InputIndex, c, part, s.Choices);
            Push(split);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExpandType(SState s, Need need, NeedNode? rest)
    {
        int t = need.TypeId;
        var ledger = s.Ledger;       // shared until something is taken from it
        var fitUsed = s.FitUsed;
        double use = 0;
        if (!need.First)
        {
            double avail = Math.Max(0, ledger.GetValueOrDefault(t) - _run.KeepBack(t, _gi));
            if (need.FitLimit.HasValue) avail = Math.Min(avail, Math.Max(0, need.FitLimit.Value - fitUsed.GetValueOrDefault(need.FitKey)));
            use = Math.Min(avail, need.Quantity);
            if (use > 0)
            {
                ledger = new Dictionary<int, double>(ledger);
                ledger[t] -= use;
                if (need.FitLimit.HasValue)
                {
                    fitUsed = new Dictionary<(int Recipe, int Input, int Type), double>(fitUsed);
                    fitUsed[need.FitKey] = fitUsed.GetValueOrDefault(need.FitKey) + use;
                }
            }
        }
        double left = need.Quantity - use;
        if (left < Eps) left = 0;
        var consumes = use > 0 ? new ConsumeNode(t, use, s.Consumes) : s.Consumes;

        if (left == 0)
        {
            var done = s.Copy();
            done.Ledger = ledger;
            done.FitUsed = fitUsed;
            done.Needs = rest;
            done.Consumes = consumes;
            Push(done);
            return;
        }

        var forTypes = need.ForTypes;
        int[] nextFor = [.. forTypes, t];
        bool recipesExist = _byOutput.TryGetValue(t, out var list) && list.Count > 0;
        bool anyNonCycle = false;
        if (recipesExist)
        {
            foreach (var r in list!)
            {
                if (IsCycle(r, nextFor)) continue;
                anyNonCycle = true;
                TryRecipe(s, need, rest, r, ledger, fitUsed, left, consumes, nextFor);
            }
        }
        if (!recipesExist || !anyNonCycle)
        {
            double qty = need.Unit == MaterialUnit.Units ? Math.Ceiling(left - Eps) : left;
            bool src = HasSource(t);
            var raw = s.Copy();
            raw.Ledger = ledger;
            raw.FitUsed = fitUsed;
            raw.Needs = rest;
            raw.Consumes = consumes;
            raw.Raws = new RawNode(t, qty, need.Unit, src, s.Raws);
            if (src) raw.RawSrc += qty; else raw.RawNo += qty;
            Push(raw);
        }
    }

    private static bool IsCycle(RInfo r, int[] nextFor)
    {
        foreach (var i in r.Inputs)
        {
            if (!i.IsTrait)
            {
                if (Array.IndexOf(nextFor, i.TypeId) >= 0) return true;
            }
            else if (i.Cands.Length == 0 || i.Cands.All(c => Array.IndexOf(nextFor, c) >= 0)) return true;
        }
        return false;
    }

    /// <summary>The yield factor credited for an output other than the one being made: the lowest over the fixed inputs and over the materials a trait input may still use.</summary>
    private double OutputFactor(RInfo r, int output, int target, double f, int[] nextFor)
    {
        double fo = 1;
        foreach (var i in r.Inputs)
        {
            if (!i.IsTrait) { fo = Math.Min(fo, Factor(r.Id, i.TypeId, output)); continue; }
            double lowest = double.MaxValue;
            foreach (int c in i.Cands)
            {
                if (Array.IndexOf(nextFor, c) >= 0) continue;
                double ft = Factor(r.Id, c, target);
                if (ft <= 0 || ft < f - 1e-12) continue;
                lowest = Math.Min(lowest, Factor(r.Id, c, output));
            }
            if (lowest < double.MaxValue) fo = Math.Min(fo, lowest);
        }
        return fo;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void TryRecipe(SState s, Need need, NeedNode? rest, RInfo r, Dictionary<int, double> ledger, Dictionary<(int Recipe, int Input, int Type), double> fitUsed,
        double left, ConsumeNode? consumes, int[] nextFor)
    {
        int t = need.TypeId;
        double outPerRun = 0;
        foreach (var (ot, q) in r.Outputs) if (ot == t) outPerRun += q;
        if (outPerRun <= 1e-12) return;

        // one run too big for the hold?
        if (_capacity > 0)
        {
            double total = 0;
            bool known = true;
            foreach (var i in r.Inputs)
            {
                if (i.PerRunM3.HasValue) total += i.PerRunM3.Value;
                else if (!i.IsTrait)
                {
                    if (_vol.TryGetValue(i.TypeId, out double v)) total += i.PerRun * v; else known = false;
                }
                else
                {
                    double? min = null;
                    foreach (int c in i.Cands) if (_vol.TryGetValue(c, out double v) && (min == null || v < min)) min = v;
                    if (min.HasValue) total += i.PerRun * min.Value; else known = false;
                }
            }
            if (known && total > _capacity + Eps)
            {
                Note($"one run of {r.R.Name} needs {Fmt.N(total)} m3 at once, the hold is {Fmt.N(_capacity)} m3");
                return;
            }
        }

        // yield factor states, for the output that is needed: a factor of 0 makes the material unusable for it
        var fvals = new SortedSet<double>(Comparer<double>.Create((a, b) => b.CompareTo(a)));
        foreach (var i in r.Inputs)
        {
            if (!i.IsTrait)
            {
                double fa = Factor(r.Id, i.TypeId, t);
                if (fa <= 0) return;
                fvals.Add(fa);
            }
            else foreach (int c in i.Cands)
            {
                double fa = Factor(r.Id, c, t);
                if (fa > 0) fvals.Add(fa);
            }
        }
        if (fvals.Count == 0) fvals.Add(1);

        foreach (double f in fvals)
        {
            bool valid = true;
            foreach (var i in r.Inputs)
            {
                if (!i.IsTrait) { if (Factor(r.Id, i.TypeId, t) < f - 1e-12) { valid = false; break; } }
                else if (!i.Cands.Any(c => Factor(r.Id, c, t) >= f - 1e-12 && Factor(r.Id, c, t) > 0 && Array.IndexOf(nextFor, c) < 0)) { valid = false; break; }
            }
            if (!valid) continue;

            var outF = new Dictionary<int, double>();
            foreach (var (ot, _) in r.Outputs) outF[ot] = ot == t ? f : OutputFactor(r, ot, t, f, nextFor);

            double runs = Math.Ceiling(left / (outPerRun * f) - Eps);
            if (runs < 1) runs = 1;
            var led = new Dictionary<int, double>(ledger);
            foreach (var (ot, q) in r.Outputs) led[ot] = led.GetValueOrDefault(ot) + q * outF[ot] * runs;
            led[t] = Math.Max(0, led[t] - left);
            if (led[t] < Eps) led[t] = 0;

            var child = s.Copy();
            child.Ledger = led;
            child.FitUsed = fitUsed;
            child.Consumes = new ConsumeNode(t, left, consumes);
            int useId = s.UseCount;
            child.UseCount = s.UseCount + 1;
            child.Uses = new UseNode(useId, r, f, runs, need.ConsumerUse, _gi.Order, outF, s.Uses);
            child.Seconds = s.Seconds + runs * r.R.RunSeconds;
            child.Recipes = s.Recipes + 1;
            child.Ids = [.. s.Ids, r.Id];

            NeedNode? chain = rest;
            ChoiceNode? choices = s.Choices;
            bool ok = true;
            for (int k = r.Inputs.Length - 1; k >= 0 && ok; k--)
            {
                var i = r.Inputs[k];
                var nn = new Need
                {
                    Unit = i.Unit, ForTypes = nextFor, Depth = need.Depth + 1, ConsumerUse = useId, InputIndex = i.Index,
                    ConsumerRecipeId = r.Id, MinF = f, ConsumerOut = t,
                };
                if (i.IsTrait)
                {
                    nn.IsTrait = true;
                    nn.Candidates = i.Cands;
                    nn.IsVolume = i.PerRunM3.HasValue;
                    nn.PerRun = i.PerRunM3 ?? i.PerRun;
                    nn.Runs = runs;
                    nn.Fit = i.Fit;
                    nn.Quantity = nn.PerRun * runs;
                }
                else
                {
                    nn.TypeId = i.TypeId;
                    double q = i.PerRun * runs;
                    if (i.PerRunM3.HasValue)
                    {
                        if (!_vol.TryGetValue(i.TypeId, out double v) || v <= 0)
                        {
                            Note($"{_run.Name(i.TypeId)} cannot be used for {r.R.Name}: its volume is not known");
                            ok = false;
                            break;
                        }
                        q = i.PerRunM3.Value * runs / v;
                    }
                    nn.Quantity = q;
                    choices = new ChoiceNode(useId, i.Index, i.TypeId, q, choices);
                }
                chain = new NeedNode(nn, chain);
            }
            if (!ok) continue;
            child.Needs = chain;
            child.Choices = choices;
            Push(child);
        }
    }
}
