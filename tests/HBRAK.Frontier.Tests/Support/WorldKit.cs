using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Testing;

namespace HBRAK.Frontier.Tests.Support;

/// <summary>Builds WorldSnapshot and AutomationConfig values for tests of the planner and the config resolver, straight from docs/samples.</summary>
public sealed class TestWorld
{
    public const long ProcessorId = 1000000480254, PrinterId = 1000000480255, ContainerId = 1000000480266;
    public const int SolarSystem = 30000001;
    public const int DFuel = 98667, Organics = 96697, Water = 96717, Salts = 97999, Oxidiser = 98215, Floe = 97948, Bitumen = 97938, Lampblack = 97946,
        Hoarfrost = 97953, Evaporite = 97952, Ochre = 97950, R10Chamber = 98178, LightVolatiles = 96709, CarbonDioxide = 96701;

    public double? Fuel { get; set; } = 150;
    public double FuelOffline { get; set; }
    public double TankCapacity { get; set; } = 499;
    public double HoldCapacity { get; set; } = 12.3;
    public double? HoldFreeOverride { get; set; }
    public bool PrinterOnline { get; set; } = true;
    public bool ProcessorOnline { get; set; } = true;
    public List<Recipe> Recipes { get; set; } = new();
    public Dictionary<int, string> TypeNames { get; } = new();
    public Dictionary<int, double> Volumes { get; } = new();
    public Dictionary<int, MaterialUnit> Units { get; } = new();
    public List<(int TypeId, double Quantity)> CargoList { get; } = new();
    public List<Facility>? FacilitiesOverride { get; set; }

    public static TestWorld Default()
    {
        var w = new TestWorld();
        foreach (var (file, module) in new[] { ("list_recipes.processor", ProcessorId), ("list_recipes.printer", PrinterId) })
            foreach (var r in Samples.Load(file).GetProperty("recipes").EnumerateArray()) w.Recipes.Add(w.Parse(r, module));
        foreach (var (id, unit) in w.Units)
            w.Volumes[id] = unit == MaterialUnit.Kg ? 0.001 : 0.01;
        foreach (var r in w.Recipes.Where(r => r.Kind == RecipeKind.Refine))
            foreach (var i in r.Inputs.Where(i => i.TypeId != null)) w.Volumes[i.TypeId!.Value] = 1.0;      // ores: 1 m3 each
        w.TypeNames[DFuel] = "D-Fuel";
        w.Units[DFuel] = MaterialUnit.Kg;
        w.Volumes.TryAdd(DFuel, 0.001);
        return w;
    }

    private Recipe Parse(JsonElement r, long module)
    {
        var inputs = new List<RecipeInput>();
        foreach (var i in r.GetProperty("inputs_per_run").EnumerateArray())
        {
            var unit = i.GetProperty("unit").GetString() == "kg" ? MaterialUnit.Kg : MaterialUnit.Units;
            int? typeId = i.GetProperty("type_id").ValueKind == JsonValueKind.Number ? i.GetProperty("type_id").GetInt32() : null;
            var qualifying = new List<int>();
            if (i.TryGetProperty("qualifying_types", out var q))
                foreach (var t in q.EnumerateArray())
                {
                    var id = t.GetProperty("type_id").GetInt32();
                    qualifying.Add(id);
                    TypeNames[id] = t.GetProperty("type_name").GetString()!;
                    Units[id] = MaterialUnit.Kg;
                }
            if (typeId != null) { TypeNames[typeId.Value] = i.GetProperty("name").GetString()!; Units[typeId.Value] = unit; }
            double? m3 = i.TryGetProperty("per_run_m3", out var pm) && pm.ValueKind == JsonValueKind.Number ? pm.GetDouble() : null;
            inputs.Add(new RecipeInput(i.GetProperty("index").GetInt32(), typeId, qualifying, i.GetProperty("per_run").GetDouble(), m3, unit));
        }
        var outputs = new List<RecipeOutput>();
        foreach (var o in r.GetProperty("outputs_per_run").EnumerateArray())
        {
            var unit = o.GetProperty("unit").GetString() == "kg" ? MaterialUnit.Kg : MaterialUnit.Units;
            var id = o.GetProperty("type_id").GetInt32();
            TypeNames[id] = o.GetProperty("name").GetString()!;
            Units[id] = unit;
            outputs.Add(new RecipeOutput(id, o.GetProperty("per_run").GetDouble(), unit));
        }
        return new Recipe(r.GetProperty("recipe_id").GetInt32(), r.GetProperty("name").GetString()!,
            r.GetProperty("kind").GetString() == "print" ? RecipeKind.Print : RecipeKind.Refine, r.GetProperty("run_seconds").GetDouble(), r.GetProperty("max_runs").GetInt32(),
            new[] { module }, inputs, outputs);
    }

    public TestWorld Add(int typeId, double quantity) { CargoList.Add((typeId, quantity)); return this; }

    public TestWorld Volume(int typeId, double perUnit) { Volumes[typeId] = perUnit; return this; }

    public WorldSnapshot Build()
    {
        var cargo = new List<CargoStack>();
        long item = 5000;
        foreach (var (type, qty) in CargoList)
        {
            var unit = Units.TryGetValue(type, out var u) ? u : MaterialUnit.Units;
            var vol = Volumes.TryGetValue(type, out var v) ? v * qty : 0;
            cargo.Add(new CargoStack(item++, type, TypeNames.TryGetValue(type, out var n) ? n : "type " + type, qty, unit, vol, type == DFuel, ContainerId));
        }
        var used = cargo.Sum(c => c.Volume);
        var free = HoldFreeOverride ?? Math.Max(0, HoldCapacity - used);
        var containers = new[] { new CargoContainer(ContainerId, HoldCapacity, HoldCapacity - free, free, false) };
        var facilities = FacilitiesOverride ?? new List<Facility>
        {
            new(ProcessorId, "Emergency Processor", ProcessorOnline, null),
            new(PrinterId, "Emergency Printer", PrinterOnline, null)
        };
        var ship = new ShipState(1000000480253, SolarSystem, true, false, new Vec3(1000, 2000, 3000), 0, 0, null);
        var vitals = new Vitals(Fuel, TankCapacity, FuelOffline, null, 2100, 0, 0, 0, false, true, false, false);
        var volumes = Volumes.ToDictionary(k => k.Key, k => k.Value);
        return new WorldSnapshot(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), "ship", true, ship, vitals, cargo, containers, new List<ModuleState>(), facilities,
            Recipes, new List<SectionState>(), new List<RememberedAssembly>(), null, new Dictionary<int, string>(TypeNames), volumes, new List<string>());
    }

    // ---------------------------------------------------------------- config

    public static AutomationConfig Config(IEnumerable<string>? ores = null, IEnumerable<ReserveConfig>? reserves = null, IEnumerable<MiningPlace>? places = null)
    {
        var list = new List<MiningPlace>();
        if (places != null) list.AddRange(places);
        else if (ores != null && ores.Any())
            list.Add(new MiningPlace("home", SolarSystem, null, new Vec3(0, 0, 0), 50000, ores.ToList(), 100));
        return new AutomationConfig("hbrak-frontier", "ghostprotocol.exe", new List<UpkeepConfig>(), new List<TierConfig>(), (reserves ?? Array.Empty<ReserveConfig>()).ToList(),
            new MiningConfig(PlaceMode.Approved, null, 120, 1.0, 0.1, list), new TravelConfig(false, 0.95, 1.25, 100000, null, null, null),
            new SafetyConfig(100, 60, 300, 0.7, 0.35, 240, true, 10), new ApprovalConfig(true, true), 0.5);
    }
}
