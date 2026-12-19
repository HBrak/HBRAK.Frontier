using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Testing;

public sealed class FakeStack
{
    public long ItemId { get; set; }
    public int TypeId { get; set; }
    public string Name { get; set; } = "";
    public double Quantity { get; set; }
    public MaterialUnit Unit { get; set; }
    public bool IsFuel { get; set; }
    public long ContainerId { get; set; }
}

public sealed class FakeContainer
{
    public long ContainerId { get; set; }
    public string Name { get; set; } = "Cargo";
    public double Capacity { get; set; }
    public bool Dedicated { get; set; }
}

public sealed class FakeModule
{
    public long ModuleId { get; set; }
    public int TypeId { get; set; }
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public bool HasPowerSwitch { get; set; } = true;
    public bool Online { get; set; }
    public int? ChargeTypeId { get; set; }
    public double ChargeQuantity { get; set; }
}

public sealed class FakeInput
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int? TypeId { get; set; }                      // null = trait input
    public List<int> Qualifying { get; set; } = new();
    /// <summary>C7/C4: which stacks fit this input by quality (list_recipes with a recipe_id shows them as <c>stacks</c>). null = every stack of a qualifying type.</summary>
    public Func<FakeStack, bool>? Fits { get; set; }
    public double PerRun { get; set; }
    public MaterialUnit Unit { get; set; }
}

public sealed class FakeOutput
{
    public int TypeId { get; set; }
    public string Name { get; set; } = "";
    public double PerRun { get; set; }
    public MaterialUnit Unit { get; set; }
}

public sealed class FakeRecipe
{
    public int RecipeId { get; set; }
    public string Name { get; set; } = "";
    public bool Print { get; set; }
    public double RunSeconds { get; set; } = 1;
    public int MaxRuns { get; set; } = 25;
    public List<long> FacilityIds { get; set; } = new();
    public List<FakeInput> Inputs { get; set; } = new();
    public List<FakeOutput> Outputs { get; set; } = new();
    public JsonObject? Raw { get; set; }                  // original sample entry, if any
}

public sealed class FakeJobInput { public int TypeId { get; set; } public double PerRun { get; set; } }

public sealed class FakeJob
{
    public long JobId { get; set; }
    public long ModuleId { get; set; }
    public FakeRecipe Recipe { get; set; } = null!;
    public int Runs { get; set; }
    public int RunsMade { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public bool Ready { get; set; }
    public bool EndedEarly { get; set; }
    public List<FakeJobInput> Drawn { get; set; } = new();   // material chosen per input, per run
    public List<(int TypeId, double Quantity)> Returned { get; set; } = new();
}

public sealed class FakeRock
{
    public long BallId { get; set; }
    public int TypeId { get; set; }
    public string Name { get; set; } = "";
    public int OreTypeId { get; set; }
    public string OreName { get; set; } = "";
    /// <summary>What the game calls the rock (C3: the name of a rock is not the name of its ore, for example Pitch gives Bitumen). null = the ore name, as before.</summary>
    public string? RockTypeName { get; set; }
    public double RatePerSecond { get; set; } = 1;
    public double Distance { get; set; } = 1000;
    /// <summary>An absolute position (the ship flies to it and its distance follows the ship); null = the fixed <see cref="Distance"/> from wherever the ship is.</summary>
    public Vec3? Position { get; set; }
    public double Remaining { get; set; } = double.PositiveInfinity;
    /// <summary>list_nearby group_name; debris is "Cuttable Container Debris" (category 25, owner 500021 like every rock).</summary>
    public string GroupName { get; set; } = "Asteroid";
    /// <summary>Overrides the world's chunk timing for this rock (debris breaks into a piece every 0.5 s).</summary>
    public double? ChunkSeconds { get; set; }
    public double? ChunkUnits { get; set; }
    public string ChunkGroup { get; set; } = "Carbonaceous Regoliths";
    public int ChunkCategory { get; set; } = 25;
}

public sealed class FakeShipObject
{
    public long BallId { get; set; }
    public int TypeId { get; set; } = 95968;
    public string Name { get; set; } = "Assembly";
    public double Distance { get; set; } = 700;
}

/// <summary>Mutable state behind <see cref="FakeGhost"/>. Everything a test needs to set up or inspect lives here.</summary>
public sealed partial class FakeWorld
{
    public const int DFuelTypeId = 98667;
    public const int ChippedLensTypeId = 99294;
    public const long DefaultContainerId = 1000000480266;
    public const long ProcessorId = 1000000480254;
    public const long PrinterId = 1000000480255;
    public const long LaserId = 1000000480260;

    private long nextItemId = 1000001000000;
    private long nextJobId = 1;

    public bool Power { get; set; }
    public double Fuel { get; set; } = 499.4584;
    public double FuelOffline { get; set; }
    public double TankCapacity { get; set; } = 499.4584;
    /// <summary>The fuel the tank currently runs on; <c>refuel</c> refuses other fuels with <c>other_fuel</c>.</summary>
    public int TankFuelTypeId { get; set; } = DFuelTypeId;
    public double HullHp { get; set; } = 2100;
    public double HullDamage { get; set; }

    public List<FakeContainer> Containers { get; } = new();
    public List<FakeStack> Cargo { get; } = new();
    public List<FakeModule> Modules { get; } = new();
    public List<FakeRecipe> Recipes { get; } = new();
    public List<FakeRock> Rocks { get; } = new();
    public List<FakeShipObject> Ships { get; } = new();
    public Dictionary<long, FakeJob> Jobs { get; } = new();          // by facility module id
    public Dictionary<int, string> TypeNames { get; } = new();
    /// <summary>m3 per unit (for units) or per kg (for kg). Types not listed use the defaults below.</summary>
    public Dictionary<int, double> VolumePerUnit { get; } = new();
    public double DefaultKgVolume { get; set; } = 0.001;
    public double DefaultUnitVolume { get; set; } = 1.0;
    /// <summary>Measured/nominal yield per type: scales mined ore and job outputs of that type. Absent = 1.</summary>
    public Dictionary<int, double> YieldFactor { get; } = new();
    public HashSet<int> ChargeTypes { get; } = new() { ChippedLensTypeId };
    /// <summary>How long a beam keeps firing (and ore keeps arriving) after stop_mining.</summary>
    public TimeSpan StoppingDelay { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>When set, quantities of one type are split over stacks of at most this size.</summary>
    public double? MaxStackSize { get; set; }

    // ---- beam state (maintained by FakeGhost) ----
    public long? BeamModuleId { get; set; }
    public bool BeamFiring { get; set; }
    public bool BeamStopping { get; set; }
    public DateTimeOffset BeamStoppingUntil { get; set; }
    public long? BeamTargetBallId { get; set; }
    public List<(long Seq, string Reason)> BeamFailures { get; } = new();

    public long NewItemId() => nextItemId++;
    public long NewJobId() => nextJobId++;

    public string NameOf(int typeId) => TypeNames.TryGetValue(typeId, out var n) ? n : $"type {typeId}";

    public double VolumeOf(int typeId, MaterialUnit unit) =>
        VolumePerUnit.TryGetValue(typeId, out var v) ? v : unit == MaterialUnit.Kg ? DefaultKgVolume : DefaultUnitVolume;

    public double StackVolume(FakeStack s) => s.Quantity * VolumeOf(s.TypeId, s.Unit);
    public double Used(long containerId) => Cargo.Where(s => s.ContainerId == containerId).Sum(StackVolume);
    public double Free(long containerId)
    {
        var c = Containers.First(c => c.ContainerId == containerId);
        return Math.Max(0, c.Capacity - Used(containerId));
    }
    public double TotalFree() => Containers.Where(c => !c.Dedicated).Sum(c => Free(c.ContainerId));
    public double Total(int typeId) => Cargo.Where(s => s.TypeId == typeId).Sum(s => s.Quantity);

    public FakeModule? Module(long id) => Modules.FirstOrDefault(m => m.ModuleId == id);
    public FakeModule? ModuleNamed(string name) => Modules.FirstOrDefault(m => m.Name == name);
    public FakeRecipe? Recipe(int id) => Recipes.FirstOrDefault(r => r.RecipeId == id);

    public FakeContainer MainContainer => Containers.First(c => !c.Dedicated);

    /// <summary>Adds to cargo, merging into an existing stack of the type (or splitting when MaxStackSize is set).</summary>
    public FakeStack AddCargo(int typeId, string? name, double quantity, MaterialUnit unit, bool? isFuel = null, long? containerId = null)
    {
        if (name != null) TypeNames[typeId] = name;
        var cid = containerId ?? MainContainer.ContainerId;
        var fuel = isFuel ?? (typeId == DFuelTypeId);
        FakeStack? last = null;
        var left = quantity;
        while (left > 1e-12)
        {
            var existing = Cargo.FirstOrDefault(s => s.TypeId == typeId && s.ContainerId == cid && (MaxStackSize == null || s.Quantity < MaxStackSize));
            var put = left;
            if (MaxStackSize != null) put = Math.Min(left, MaxStackSize.Value - (existing?.Quantity ?? 0));
            if (existing == null)
            {
                existing = new FakeStack { ItemId = NewItemId(), TypeId = typeId, Name = NameOf(typeId), Unit = unit, IsFuel = fuel, ContainerId = cid };
                Cargo.Add(existing);
            }
            existing.Quantity += put;
            left -= put;
            last = existing;
        }
        return last ?? new FakeStack { TypeId = typeId };
    }

    /// <summary>Removes up to quantity of a type from cargo (stacks in order). Returns what was taken as (stack, takes, holds).</summary>
    public List<(FakeStack Stack, double Takes, double Holds)> TakeCargo(int typeId, double quantity)
    {
        var draws = new List<(FakeStack, double, double)>();
        var left = quantity;
        foreach (var s in Cargo.Where(s => s.TypeId == typeId).ToList())
        {
            if (left <= 1e-12) break;
            var takes = Math.Min(s.Quantity, left);
            draws.Add((s, takes, s.Quantity));
            s.Quantity -= takes;
            left -= takes;
            if (s.Quantity <= 1e-12) Cargo.Remove(s);
        }
        return draws;
    }

    public FakeRock AddRock(int oreTypeId, string oreName, double ratePerSecond, long? ballId = null, double remaining = double.PositiveInfinity, string? rockTypeName = null)
    {
        TypeNames[oreTypeId] = oreName;
        var rock = new FakeRock
        {
            BallId = ballId ?? (9223372036800000000L + Rocks.Count + 1), TypeId = 40000 + Rocks.Count, Name = oreName + " rock", OreTypeId = oreTypeId,
            OreName = oreName, RockTypeName = rockTypeName, RatePerSecond = ratePerSecond, Remaining = remaining, Distance = 1000 + 100 * Rocks.Count
        };
        Rocks.Add(rock);
        return rock;
    }

    public void LoadCharge(long moduleId, int typeId, double quantity)
    {
        var m = Module(moduleId) ?? throw new InvalidOperationException("no such module");
        m.ChargeTypeId = typeId;
        m.ChargeQuantity = quantity;
    }

    // ---------------------------------------------------------------- loading from samples

    internal static FakeWorld FromSamples()
    {
        var w = new FakeWorld();
        var vit = Samples.Load("get_vitals");
        w.Fuel = vit.GetProperty("fuel").GetDouble();
        w.TankCapacity = vit.GetProperty("fuel_capacity").GetDouble();
        w.HullHp = vit.GetProperty("hull_hp").GetDouble();
        w.Power = Samples.Load("list_abilities").GetProperty("ship_powered").GetBoolean();
        var ship = Samples.Load("get_ship_state");
        w.MaxSpeed = ship.GetProperty("max_speed").GetDouble();
        w.ShipRadius = ship.GetProperty("radius").GetDouble();
        var pos = ship.GetProperty("position").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        w.ShipPosition = new Vec3(pos[0], pos[1], pos[2]);

        var cargo = Samples.Load("list_cargo");
        foreach (var c in cargo.GetProperty("containers").EnumerateArray())
            w.Containers.Add(new FakeContainer
            {
                ContainerId = c.GetProperty("container_id").GetInt64(), Name = c.GetProperty("name").GetString() ?? "",
                Capacity = c.GetProperty("capacity").GetDouble(), Dedicated = c.GetProperty("dedicated").GetBoolean()
            });
        foreach (var i in cargo.GetProperty("items").EnumerateArray())
        {
            var type = i.GetProperty("type_id").GetInt32();
            var qty = i.GetProperty("quantity").GetDouble();
            var unit = i.GetProperty("unit").GetString() == "kg" ? MaterialUnit.Kg : MaterialUnit.Units;
            w.TypeNames[type] = i.GetProperty("type_name").GetString() ?? "";
            w.VolumePerUnit[type] = i.GetProperty("volume").GetDouble() / qty;          // list_cargo volume is the stack total
            w.Cargo.Add(new FakeStack
            {
                ItemId = i.GetProperty("item_id").GetInt64(), TypeId = type, Name = w.TypeNames[type], Quantity = qty, Unit = unit,
                IsFuel = i.GetProperty("is_fuel").GetBoolean(), ContainerId = i.GetProperty("container_id").GetInt64()
            });
        }

        foreach (var m in Samples.Load("list_modules").GetProperty("modules").EnumerateArray())
        {
            var type = m.GetProperty("type_id").GetInt32();
            var name = m.GetProperty("type_name").GetString() ?? "";
            w.TypeNames[type] = name;
            w.Modules.Add(new FakeModule
            {
                ModuleId = m.GetProperty("module_id").GetInt64(), TypeId = type, Name = name, Group = m.GetProperty("group_name").GetString() ?? "",
                HasPowerSwitch = m.GetProperty("power_switch").GetBoolean(), Online = m.GetProperty("online").GetBoolean()
            });
        }

        foreach (var file in new[] { "list_recipes.processor", "list_recipes.printer" })
        {
            var doc = Samples.Load(file);
            var moduleId = doc.GetProperty("module_id").GetInt64();
            foreach (var r in doc.GetProperty("recipes").EnumerateArray()) w.Recipes.Add(ParseRecipe(r, moduleId, w));
        }
        w.TypeNames.TryAdd(DFuelTypeId, "D-Fuel");
        w.TypeNames.TryAdd(ChippedLensTypeId, "Chipped Lens");
        return w;
    }

    private static FakeRecipe ParseRecipe(JsonElement r, long moduleId, FakeWorld w)
    {
        var recipe = new FakeRecipe
        {
            RecipeId = r.GetProperty("recipe_id").GetInt32(), Name = r.GetProperty("name").GetString() ?? "",
            Print = r.GetProperty("kind").GetString() == "print", RunSeconds = r.GetProperty("run_seconds").GetDouble(),
            MaxRuns = r.GetProperty("max_runs").GetInt32(), FacilityIds = { moduleId }, Raw = JsonNode.Parse(r.GetRawText())!.AsObject()
        };
        foreach (var i in r.GetProperty("inputs_per_run").EnumerateArray())
        {
            var input = new FakeInput
            {
                Index = i.GetProperty("index").GetInt32(), Name = i.GetProperty("name").GetString() ?? "", PerRun = i.GetProperty("per_run").GetDouble(),
                Unit = i.GetProperty("unit").GetString() == "kg" ? MaterialUnit.Kg : MaterialUnit.Units
            };
            if (i.TryGetProperty("type_id", out var t) && t.ValueKind == JsonValueKind.Number)
            {
                input.TypeId = t.GetInt32();
                w.TypeNames[input.TypeId.Value] = input.Name;
            }
            if (i.TryGetProperty("qualifying_types", out var q))
                foreach (var qt in q.EnumerateArray())
                {
                    var id = qt.GetProperty("type_id").GetInt32();
                    input.Qualifying.Add(id);
                    w.TypeNames[id] = qt.GetProperty("type_name").GetString() ?? "";
                }
            recipe.Inputs.Add(input);
        }
        foreach (var o in r.GetProperty("outputs_per_run").EnumerateArray())
        {
            var id = o.GetProperty("type_id").GetInt32();
            var name = o.GetProperty("name").GetString() ?? "";
            w.TypeNames[id] = name;
            recipe.Outputs.Add(new FakeOutput
            {
                TypeId = id, Name = name, PerRun = o.GetProperty("per_run").GetDouble(),
                Unit = o.GetProperty("unit").GetString() == "kg" ? MaterialUnit.Kg : MaterialUnit.Units
            });
        }
        return recipe;
    }
}
