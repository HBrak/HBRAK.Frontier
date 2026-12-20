using System.Globalization;
using System.Text;
using System.Text.Json;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.World;

internal sealed record RawFacility(long ModuleId, string Name, bool Online, JsonElement? Job);

/// <summary>Maps raw Ghost JSON (shapes as in docs/samples) to Domain records. Pure.</summary>
internal static class SnapshotMapper
{
    public static ShipState Ship(JsonElement e)
    {
        var j = new Js("get_ship_state");
        return new ShipState(j.Id(e, "", "ship_item_id"), j.Int(e, "", "solar_system_id"), j.Bool(e, "", "in_space"), j.Bool(e, "", "berthed"),
            j.OptVec(e, "", "position"), j.OptNum(e, "", "max_speed"), j.OptNum(e, "", "speed"), j.OptStrOrNull(e, "", "warp_phase")) { RadiusM = j.OptNum(e, "", "radius") };
    }

    /// <summary>get_temperature: { internal, external, overheat_at, state } in kelvin.</summary>
    public static HeatState Heat(JsonElement e)
    {
        var j = new Js("get_temperature");
        return new HeatState(j.Num(e, "", "internal"), j.Num(e, "", "external"), j.Num(e, "", "overheat_at"));
    }

    /// <summary>
    /// get_cast_quote {target_id:0, distance}: true when castable, or when it is false only because of the settle time, short fuel or temperature.
    /// Anything else (a Torch inside the ship's own field, no generator, over capacity) is false.
    /// </summary>
    public static bool CanCastFromQuote(JsonElement e)
    {
        var j = new Js("get_cast_quote");
        if (j.Bool(e, "", "castable")) return true;
        var settle = j.OptNum(e, "", "settle_left_s");
        var fuelShort = j.OptBool(e, "", "fuel_short");
        var temp = j.OptNum(e, "", "temperature_k");
        var limit = j.OptNum(e, "", "heat_limit_k");
        var why = j.OptStrOrNull(e, "", "why_not") ?? "";
        var hot = (temp is { } t && limit is { } l && t > l) || why.Contains("temperature", StringComparison.OrdinalIgnoreCase) || why.Contains("too hot", StringComparison.OrdinalIgnoreCase);
        return settle is > 0 || fuelShort || hot;
    }

    /// <summary>list_recipes {module_id, recipe_id}: per input index the stacks that qualify (Fitting) and you_have. Empty stacks = nothing aboard is good enough.</summary>
    public static IReadOnlyDictionary<int, (IReadOnlyList<FittingStack> Fitting, double? YouHave)> Fitting(JsonElement e, int recipeId)
    {
        var j = new Js("list_recipes");
        var result = new Dictionary<int, (IReadOnlyList<FittingStack>, double?)>();
        var i = 0;
        foreach (var r in j.Array(e, "", "recipes"))
        {
            var p = Js.P("/recipes", i++);
            if (j.Int(r, p, "recipe_id") != recipeId) continue;
            var k = 0;
            foreach (var inp in j.Array(r, p, "inputs_per_run"))
            {
                var ip = Js.P(p + "/inputs_per_run", k++);
                var stacks = new List<FittingStack>();
                if (j.Opt(inp, ip, "stacks") is { ValueKind: JsonValueKind.Array } arr)
                {
                    var n = 0;
                    foreach (var st in arr.EnumerateArray())
                    {
                        var sp = Js.P(ip + "/stacks", n++);
                        stacks.Add(new FittingStack(j.Id(st, sp, "item_id"), j.Int(st, sp, "type_id"), j.Num(st, sp, "quantity")));
                    }
                }
                else throw j.Drift(ip + "/stacks", "is missing");
                result[j.Int(inp, ip, "index")] = (stacks, j.OptNum(inp, ip, "you_have"));
            }
        }
        return result;
    }

    public static Vitals Vitals(JsonElement e)
    {
        var j = new Js("get_vitals");
        var scrambler = j.Opt(e, "", "scrambler");
        var docked = j.Opt(e, "", "docked_point_id");
        return new Vitals(
            j.NumOrNull(e, "", "fuel"), j.NumOrNull(e, "", "fuel_capacity"), j.Num(e, "", "fuel_offline"), j.OptNum(e, "", "fuel_burn_per_minute"),
            j.OptNum(e, "", "hull_hp"), j.OptNum(e, "", "hull_damage"), j.OptNum(e, "", "capacitor"), j.OptNum(e, "", "capacitor_capacity"),
            j.Bool(e, "", "warp_scrambled"),
            scrambler is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined },
            j.OptBool(e, "", "warping"),
            docked is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined });
    }

    public static IReadOnlyList<ModuleState> Modules(JsonElement e)
    {
        var j = new Js("list_modules");
        var list = new List<ModuleState>();
        var i = 0;
        foreach (var m in j.Array(e, "", "modules"))
        {
            var p = Js.P("/modules", i++);
            LoadedCharge? charge = null;
            if (j.Opt(m, p, "charge") is { ValueKind: JsonValueKind.Object } c)
                charge = new LoadedCharge(j.Int(c, p + "/charge", "type_id"), j.OptNum(c, p + "/charge", "health"));
            list.Add(new ModuleState(j.Id(m, p, "module_id"), j.Int(m, p, "type_id"), j.OptStr(m, p, "type_name"), j.OptStr(m, p, "group_name"),
                j.Bool(m, p, "online"), j.OptBool(m, p, "active"), j.OptBool(m, p, "power_switch"), charge, j.OptStrOrNull(m, p, "offline_reason"))
            {
                Placement = j.Opt(m, p, "placement") is { ValueKind: JsonValueKind.Object } at
                    ? new ModulePlacement(j.OptStrOrNull(at, p + "/placement", "facing"), (int?)j.OptNum(at, p + "/placement", "level"), j.OptNum(at, p + "/placement", "x"), j.OptNum(at, p + "/placement", "y"),
                        j.Opt(at, p + "/placement", "section_id") is null or { ValueKind: JsonValueKind.Null } ? null : j.Id(at, p + "/placement", "section_id"))
                    : null,
            });
        }
        return list;
    }

    /// <summary>Ship power and whether an online module has slot_mode "cast".</summary>
    public static (bool Powered, bool HasCastModule) Abilities(JsonElement e)
    {
        var j = new Js("list_abilities");
        var powered = j.Bool(e, "", "ship_powered");
        var cast = false;
        var i = 0;
        foreach (var m in j.Array(e, "", "modules"))
        {
            var p = Js.P("/modules", i++);
            var online = j.Bool(m, p, "online");
            var mode = j.OptStr(m, p, "slot_mode");
            if (online && string.Equals(mode, "cast", StringComparison.OrdinalIgnoreCase)) cast = true;
        }
        return (powered, cast);
    }

    public static IReadOnlyList<RawFacility> Industry(JsonElement e)
    {
        var j = new Js("list_industry");
        var list = new List<RawFacility>();
        var i = 0;
        foreach (var m in j.Array(e, "", "modules"))
        {
            var p = Js.P("/modules", i++);
            var job = j.Req(m, p, "job");
            list.Add(new RawFacility(j.Id(m, p, "module_id"), j.OptStr(m, p, "name"), j.OptBool(m, p, "online"),
                job.ValueKind == JsonValueKind.Null ? null : job));
        }
        return list;
    }

    /// <summary>Per module: no job, or the state text and job id. Used to see whether a job changed between two reads.</summary>
    public static string JobKey(IReadOnlyList<RawFacility> facilities)
    {
        var sb = new StringBuilder();
        foreach (var f in facilities.OrderBy(f => f.ModuleId))
        {
            sb.Append(f.ModuleId).Append(':');
            if (f.Job is { } job)
            {
                var state = job.ValueKind == JsonValueKind.Object && job.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "?";
                var id = job.ValueKind == JsonValueKind.Object && job.TryGetProperty("job_id", out var jid) ? jid.GetRawText() : "";
                sb.Append(state).Append('/').Append(id);
            }
            sb.Append(';');
        }
        return sb.ToString();
    }

    public static FacilityJob? Job(RawFacility f, IReadOnlyList<Recipe> recipes, List<string> warnings)
    {
        if (f.Job is not { } job) return null;
        var j = new Js("list_industry");
        var p = "/modules/" + f.ModuleId.ToString(CultureInfo.InvariantCulture) + "/job";
        j.Obj(job, p);
        var stateText = j.OptStr(job, p, "state");
        var state = Enum.TryParse<FacilityJobState>(stateText, ignoreCase: true, out var st) && Enum.IsDefined(st) ? st : FacilityJobState.Unknown;

        int? recipeId = null;
        if (job.TryGetProperty("recipe", out var r))
        {
            if (r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var rn)) recipeId = rn;
            else if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("recipe_id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.TryGetInt32(out var rn2)) recipeId = rn2;
        }
        if (recipeId is null && job.TryGetProperty("recipe_id", out var r2) && r2.ValueKind == JsonValueKind.Number && r2.TryGetInt32(out var rn3)) recipeId = rn3;
        if (recipeId is { } want && !recipes.Any(x => x.RecipeId == want))
        {
            warnings.Add($"job_recipe_unknown:{f.ModuleId}:{want}");
            recipeId = null;
        }
        else if (recipeId is null)
        {
            warnings.Add($"job_recipe_unknown:{f.ModuleId}");
        }
        return new FacilityJob(j.OptId(job, p, "job_id"), recipeId, state, j.OptNum(job, p, "runs"), j.OptNum(job, p, "runs_done"), j.OptNum(job, p, "seconds_left"));
    }

    public static (IReadOnlyList<CargoStack> Stacks, IReadOnlyList<CargoContainer> Containers) Cargo(JsonElement e)
    {
        var j = new Js("list_cargo");
        var containers = new List<CargoContainer>();
        var i = 0;
        foreach (var c in j.Array(e, "", "containers"))
        {
            var p = Js.P("/containers", i++);
            containers.Add(new CargoContainer(j.Id(c, p, "container_id"), j.Num(c, p, "capacity"), j.Num(c, p, "used"), j.Num(c, p, "free"), j.OptBool(c, p, "dedicated")));
        }
        var stacks = new List<CargoStack>();
        i = 0;
        foreach (var s in j.Array(e, "", "items"))
        {
            var p = Js.P("/items", i++);
            stacks.Add(new CargoStack(j.Id(s, p, "item_id"), j.Int(s, p, "type_id"), j.OptStr(s, p, "type_name"), j.Num(s, p, "quantity"),
                Js.Unit(j.OptStr(s, p, "unit")), j.Num(s, p, "volume"), j.OptBool(s, p, "is_fuel"), j.Id(s, p, "container_id")));
        }
        return (stacks, containers);
    }

    public static IReadOnlyList<Recipe> Recipes(JsonElement e, long moduleId, Dictionary<int, string> names)
    {
        var j = new Js("list_recipes");
        var list = new List<Recipe>();
        var i = 0;
        foreach (var r in j.Array(e, "", "recipes"))
        {
            var p = Js.P("/recipes", i++);
            var inputs = new List<RecipeInput>();
            var k = 0;
            foreach (var inp in j.Array(r, p, "inputs_per_run"))
            {
                var ip = Js.P(p + "/inputs_per_run", k++);
                var typeId = j.OptInt(inp, ip, "type_id");
                var qualifying = new List<int>();
                if (j.Opt(inp, ip, "qualifying_types") is { ValueKind: JsonValueKind.Array } q)
                {
                    foreach (var qt in q.EnumerateArray())
                    {
                        var qid = j.Int(qt, ip + "/qualifying_types", "type_id");
                        qualifying.Add(qid);
                        Name(names, qid, j.OptStr(qt, ip + "/qualifying_types", "type_name"));
                    }
                }
                if (typeId is { } tid) Name(names, tid, j.OptStr(inp, ip, "name"));
                inputs.Add(new RecipeInput(j.Int(inp, ip, "index"), typeId, qualifying, j.Num(inp, ip, "per_run"), j.OptNum(inp, ip, "per_run_m3"), Js.Unit(j.OptStr(inp, ip, "unit")))
                    { YouHave = j.OptNum(inp, ip, "you_have") });
            }
            var outputs = new List<RecipeOutput>();
            k = 0;
            foreach (var o in j.Array(r, p, "outputs_per_run"))
            {
                var op = Js.P(p + "/outputs_per_run", k++);
                var tid = j.Int(o, op, "type_id");
                Name(names, tid, j.OptStr(o, op, "name"));
                outputs.Add(new RecipeOutput(tid, j.Num(o, op, "per_run"), Js.Unit(j.OptStr(o, op, "unit"))));
            }
            var kind = string.Equals(j.OptStr(r, p, "kind"), "print", StringComparison.OrdinalIgnoreCase) ? RecipeKind.Print : RecipeKind.Refine;
            list.Add(new Recipe(j.Int(r, p, "recipe_id"), j.OptStr(r, p, "name"), kind, j.Num(r, p, "run_seconds"), j.OptInt(r, p, "max_runs") ?? 1,
                new[] { moduleId }, inputs, outputs));
        }
        return list;
    }

    public static IReadOnlyList<Recipe> MergeRecipes(IEnumerable<Recipe> all)
    {
        var merged = new List<Recipe>();
        var index = new Dictionary<string, int>();
        foreach (var r in all)
        {
            var key = Signature(r);
            if (index.TryGetValue(key, out var at))
            {
                var prev = merged[at];
                merged[at] = prev with { FacilityIds = prev.FacilityIds.Concat(r.FacilityIds.Where(f => !prev.FacilityIds.Contains(f))).ToList() };
            }
            else
            {
                index[key] = merged.Count;
                merged.Add(r);
            }
        }
        return merged;
    }

    private static string Signature(Recipe r)
    {
        var sb = new StringBuilder();
        sb.Append(r.RecipeId).Append('|').Append(r.Kind).Append('|').Append(r.RunSeconds.ToString("R", CultureInfo.InvariantCulture)).Append('|');
        foreach (var i in r.Inputs)
            sb.Append(i.Index).Append(',').Append(i.TypeId?.ToString(CultureInfo.InvariantCulture) ?? "t").Append(',')
              .Append(string.Join('+', i.QualifyingTypeIds.OrderBy(x => x))).Append(',').Append(i.PerRun.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(i.Unit).Append(';');
        sb.Append('>');
        foreach (var o in r.Outputs) sb.Append(o.TypeId).Append(',').Append(o.PerRun.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(o.Unit).Append(';');
        return sb.ToString();
    }

    public static IReadOnlyList<SectionState> Sections(JsonElement e)
    {
        var j = new Js("list_sections");
        var list = new List<SectionState>();
        var i = 0;
        foreach (var s in j.Array(e, "", "sections"))
        {
            var p = Js.P("/sections", i++);
            var free = j.Req(s, p, "free_connectors");
            if (free.ValueKind != JsonValueKind.Array) throw j.Drift(p + "/free_connectors", "is not an array");
            list.Add(new SectionState(j.Id(s, p, "section_id"), j.Int(s, p, "type_id"), j.OptStr(s, p, "type_name"), j.OptBool(s, p, "root"),
                free.GetArrayLength(), j.OptNum(s, p, "load_t"), j.OptNum(s, p, "limit_t")));
        }
        return list;
    }

    public static void Name(Dictionary<int, string> names, int id, string name)
    {
        if (name.Length > 0) names[id] = name;
    }
}
