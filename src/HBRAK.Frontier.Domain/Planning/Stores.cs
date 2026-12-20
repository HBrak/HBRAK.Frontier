namespace HBRAK.Frontier.Domain.Planning;

/// <summary>What stays aboard, what goes to the base and what may go overboard (user, 2026-12-19). Pure.</summary>
public static class Stores
{
    private const double LeastM3 = 5;

    /// <summary>By-products of refining and the m3 of each that is kept; more may be jettisoned without a question. Nothing else ever is: no ore, metal, part, module or fuel.</summary>
    public static readonly IReadOnlyDictionary<string, double> ByProducts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
    {
        ["Organics"] = 10, ["Pyroxene"] = 10, ["Iron sulfide"] = 5, ["Serpentine"] = 5, ["Feldspar"] = 5, ["Water"] = 5, ["Light Volatiles"] = 5, ["Carbon Dioxide"] = 5, ["Carbon"] = 5,
    };

    /// <summary>Whole stacks to throw out: of each by-product at least its limit stays. Empty when it is not worth a can.</summary>
    public static IReadOnlyList<CargoStack> Waste(IReadOnlyList<CargoStack> cargo)
    {
        var res = new List<CargoStack>();
        foreach (var (name, limit) in ByProducts)
        {
            var stacks = cargo.Where(c => !c.IsFuel && c.Unit == MaterialUnit.Kg && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(c => c.Volume).ToList();
            double left = stacks.Sum(c => c.Volume);
            foreach (var s in stacks) if (left - s.Volume >= limit) { res.Add(s); left -= s.Volume; }
        }
        return res.Sum(s => s.Volume) >= LeastM3 ? res : [];
    }

    /// <summary>Goods that take little room for what they are worth, and how much stays aboard (units or kg), the most useful first. The rest goes to the base when the hold is tight.</summary>
    public static readonly IReadOnlyList<(string Name, double Keep)> ForTheBase =
        [("Structural Plate", 300), ("Control Frame", 20), ("Signal Wiring", 20), ("Conductor Winding", 60), ("Nickel-iron", 100_000), ("Tetrataenite", 10_000), ("Olivine", 30_000), ("Chromite-spinel", 10_000), ("Silica", 10_000), ("Girder", 60), ("Headlight", 0)];

    public const double TightM3 = 60;
    private const double LowMetalKg = 20_000;
    private static bool Is(CargoStack c, string name) => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>What to carry between the hold and the base. <paramref name="wanted"/>: type and amount of what is being built now.</summary>
    public static IReadOnlyList<(CargoStack Stack, double Quantity, bool ToBase)> Exchange(IReadOnlyList<CargoStack> ship, IReadOnlyList<CargoStack> atBase, double shipFreeM3, IReadOnlyDictionary<int, double> wanted, bool visiting = false)
    {
        var res = new List<(CargoStack, double, bool)>();
        double free = shipFreeM3;
        void Fetch(IEnumerable<CargoStack> stacks, double amount)
        {
            foreach (var s in stacks.OrderByDescending(x => x.Quantity))
            {
                double each = s.Quantity > 0 ? s.Volume / s.Quantity : 0, q = Math.Min(Math.Min(s.Quantity, amount), each > 0 ? Math.Max(0, free - 5) / each : s.Quantity);
                if (q < s.Quantity) q = Math.Floor(q);
                if (q <= 0) continue;
                res.Add((s, q, false)); amount -= q; free -= q * each;
            }
        }
        bool building = false;
        foreach (var (type, target) in wanted)
        {
            double lack = target - ship.Where(c => c.TypeId == type).Sum(c => c.Quantity);
            if (lack <= 0) continue;
            building = true;
            Fetch(atBase.Where(c => c.TypeId == type), lack);
        }
        if (building && ship.Where(c => Is(c, "Nickel-iron")).Sum(c => c.Quantity) < LowMetalKg && atBase.Where(c => Is(c, "Nickel-iron")).Sum(c => c.Quantity) >= LowMetalKg)
            Fetch(atBase.Where(c => Is(c, "Nickel-iron")), double.MaxValue);
        if (shipFreeM3 < TightM3)
            foreach (var (name, keep) in ForTheBase)
            {
                var stacks = ship.Where(c => Is(c, name)).OrderByDescending(c => c.Quantity).ToList();
                if (stacks.Count == 0) continue;
                double extra = stacks.Sum(c => c.Quantity) - Math.Max(keep, wanted.GetValueOrDefault(stacks[0].TypeId));
                foreach (var s in stacks)
                {
                    double q = Math.Min(s.Quantity, Math.Floor(extra));
                    if (q < 1) continue;
                    res.Add((s, q, true)); extra -= q;
                }
            }
        // the base keeps what is not needed now (user, 2026-12-20); after the parts, and never worth a trip of its own
        if (visiting || shipFreeM3 < TightM3)
            res.AddRange(ship.Where(c => ByProducts.ContainsKey(c.Name) && c.Volume >= 0.5 && !wanted.ContainsKey(c.TypeId)).OrderByDescending(c => c.Volume).Select(c => (c, c.Quantity, true)));
        return res;
    }

    public static double Volume(IEnumerable<(CargoStack Stack, double Quantity, bool ToBase)> moves, bool toBase) =>
        moves.Where(m => m.ToBase == toBase && m.Stack.Quantity > 0).Sum(m => m.Stack.Volume * m.Quantity / m.Stack.Quantity);
}
