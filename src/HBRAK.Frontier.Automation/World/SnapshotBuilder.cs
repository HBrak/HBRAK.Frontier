using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.World;

public sealed class SnapshotBuilder : ISnapshotBuilder
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RecipeTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SectionTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CastTtl = TimeSpan.FromMinutes(10);
    private const int MaxJobRounds = 3;
    private const double CastQuoteDistanceM = 1_500_000;

    private readonly IGhostClient _client;
    private readonly IVolumeBook _volumes;
    private readonly TimeProvider _time;
    private readonly IRunLog _log;
    private readonly ITypeNameBook? _typeNames;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, (DateTimeOffset At, IReadOnlyList<Recipe> Recipes, Dictionary<int, string> Names)> _recipeCache = new();
    private (DateTimeOffset At, IReadOnlyList<SectionState> Sections, Dictionary<int, string> Names)? _sectionCache;
    public void ForgetSections() => _sectionCache = null;
    private readonly IPlacesStore? _places;
    private readonly Func<IReadOnlyList<RememberedAssembly>>? _assets;
    private readonly SnapshotLiveFacts? _facts;
    private WorldSnapshot? _previous;
    private (string Key, DateTimeOffset At, bool Value)? _castCache;
    private readonly Dictionary<(long Module, int Recipe), (string CargoKey, IReadOnlyDictionary<int, (IReadOnlyList<FittingStack> Fitting, double? YouHave)> Data)> _fittingCache = new();
    private volatile IReadOnlySet<int> _planRecipes = new HashSet<int>();

    /// <param name="places">C4 step 9: the threats come from here.</param>
    /// <param name="assets">C4 step 9: the remembered assemblies (the asset book of unit 22, without the Missing ones).</param>
    /// <param name="facts">C2: refreshed after every snapshot, for the policy.</param>
    public SnapshotBuilder(IGhostClient client, IVolumeBook volumes, TimeProvider time, IRunLog log, ITypeNameBook? typeNames = null, IPlacesStore? places = null,
        Func<IReadOnlyList<RememberedAssembly>>? assets = null, SnapshotLiveFacts? facts = null)
    {
        _client = client;
        _volumes = volumes;
        _time = time;
        _log = log;
        _typeNames = typeNames;
        _places = places;
        _assets = assets;
        _facts = facts;
    }

    /// <summary>C4 step 8: the recipes of the last plan. Only for these is `list_recipes {module_id, recipe_id}` read to fill <see cref="RecipeInput.Fitting"/>.</summary>
    public void SetPlanRecipes(IEnumerable<int> recipeIds) => _planRecipes = recipeIds.ToHashSet();

    public async Task<SnapshotResult> BuildAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await BuildCoreAsync(ct).ConfigureAwait(false);
            _previous = snapshot;
            _facts?.Update(snapshot);
            LogSnapshot(snapshot);
            return new SnapshotResult(snapshot, null);
        }
        catch (SnapshotException ex)
        {
            _log.Write("snapshot", new JsonObject { ["failed"] = ex.Code, ["message"] = ex.Message, ["drift"] = ex.IsDrift, ["respawnPhase"] = ex.Respawn?.Phase });
            return new SnapshotResult(null, new SnapshotFailure(ex.Code, ex.Message, ex.IsDrift, ex.Respawn));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<WorldSnapshot> BuildCoreAsync(CancellationToken ct)
    {
        var warnings = new List<string>();

        // 1. ship, vitals, modules, abilities in parallel
        var shipT = ReadAsync("get_ship_state", null, ct);
        var vitalsT = ReadAsync("get_vitals", null, ct);
        var modulesT = ReadAsync("list_modules", null, ct);
        var abilitiesT = ReadAsync("list_abilities", null, ct);
        var tasks = new Task[] { shipT, vitalsT, modulesT, abilitiesT };
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (SnapshotException) when (tasks.Any(t => t.IsFaulted))
        {
            // report the first failure in command order, not whichever finished first
            await tasks.First(t => t.IsFaulted).ConfigureAwait(false);
        }
        var ship = SnapshotMapper.Ship(shipT.Result);
        var vitals = SnapshotMapper.Vitals(vitalsT.Result);
        var modules = SnapshotMapper.Modules(modulesT.Result);
        var (powered, hasCast) = SnapshotMapper.Abilities(abilitiesT.Result);

        // C4 optional parts: a refused read gives null and a warning, never a failed snapshot
        HeatState? heat = null;
        if (await ReadOptionalAsync("get_temperature", null, warnings, ct).ConfigureAwait(false) is { } temp)
        {
            try { heat = SnapshotMapper.Heat(temp); }
            catch (SnapshotException ex) { warnings.Add($"get_temperature:{ex.Code}"); }
        }
        var online = modules.Where(m => m.Online).ToList();
        bool? canLeap = powered ? HasOnline(online, "Leap") && HasOnline(online, "Leap Booster") : null;
        bool? canCast = !powered ? null : hasCast ? await CanCastAsync(online, warnings, ct).ConfigureAwait(false) : false;

        var prev = _previous is { } p && p.Ship.ShipItemId == ship.ShipItemId ? p : null;

        if (VitalsImplausible(vitals, prev))
        {
            await Task.Delay(RetryDelay, _time, ct).ConfigureAwait(false);
            vitals = SnapshotMapper.Vitals(await ReadAsync("get_vitals", null, ct).ConfigureAwait(false));
            warnings.Add("reread:get_vitals");
        }

        // 2. industry, cargo, industry again until the jobs hold still
        IReadOnlyList<RawFacility> facilities = Array.Empty<RawFacility>();
        (IReadOnlyList<CargoStack> Stacks, IReadOnlyList<CargoContainer> Containers) cargo = (Array.Empty<CargoStack>(), Array.Empty<CargoContainer>());
        for (var round = 1; round <= MaxJobRounds; round++)
        {
            var first = SnapshotMapper.Industry(await ReadAsync("list_industry", null, ct).ConfigureAwait(false));
            cargo = SnapshotMapper.Cargo(await ReadAsync("list_cargo", null, ct).ConfigureAwait(false));
            facilities = SnapshotMapper.Industry(await ReadAsync("list_industry", null, ct).ConfigureAwait(false));
            if (SnapshotMapper.JobKey(first) == SnapshotMapper.JobKey(facilities)) break;
            if (round == MaxJobRounds) warnings.Add("unstable_jobs");
        }

        if ((cargo.Stacks.Count == 0 && prev is { Cargo.Count: > 0 }) || cargo.Stacks.Any(s => s.Quantity < 0))
        {
            await Task.Delay(RetryDelay, _time, ct).ConfigureAwait(false);
            cargo = SnapshotMapper.Cargo(await ReadAsync("list_cargo", null, ct).ConfigureAwait(false));
            warnings.Add("reread:list_cargo");
        }

        // volumes
        var stacks = ResolveVolumes(cargo.Stacks, cargo.Containers, warnings);

        // 3. recipes per facility, cached
        var names = new Dictionary<int, string>();
        var now = _time.GetUtcNow();
        var perFacility = new List<Recipe>();
        foreach (var f in facilities)
        {
            if (!_recipeCache.TryGetValue(f.ModuleId, out var cached) || now - cached.At >= RecipeTtl)
            {
                var idArg = new JsonObject { ["module_id"] = Ghost.Transport.GhostJson.WriteId(f.ModuleId) };
                var raw = await ReadAsync("list_recipes", idArg, ct).ConfigureAwait(false);
                var recipeNames = new Dictionary<int, string>();
                cached = (now, SnapshotMapper.Recipes(raw, f.ModuleId, recipeNames), recipeNames);
                _recipeCache[f.ModuleId] = cached;
            }
            perFacility.AddRange(cached.Recipes);
            foreach (var kv in cached.Names) names[kv.Key] = kv.Value;
        }
        var recipes = SnapshotMapper.MergeRecipes(perFacility);
        recipes = await ApplyFittingAsync(recipes, stacks, warnings, ct).ConfigureAwait(false);

        var facilityList = new List<Facility>();
        foreach (var f in facilities)
            facilityList.Add(new Facility(f.ModuleId, f.Name, f.Online, SnapshotMapper.Job(f, recipes, warnings)));

        // 4. sections
        if (_sectionCache is not { } sc || now - sc.At >= SectionTtl)
        {
            var sectionNames = new Dictionary<int, string>();
            var list = SnapshotMapper.Sections(await ReadAsync("list_sections", null, ct).ConfigureAwait(false));
            foreach (var s in list) SnapshotMapper.Name(sectionNames, s.TypeId, s.TypeName);
            sc = (now, list, sectionNames);
            _sectionCache = sc;
        }

        // type names: remembered first, live data overrides
        var allNames = new Dictionary<int, string>();
        if (_typeNames is not null) foreach (var kv in _typeNames.Names) allNames[kv.Key] = kv.Value;
        foreach (var kv in names) allNames[kv.Key] = kv.Value;
        foreach (var s in stacks) SnapshotMapper.Name(allNames, s.TypeId, s.Name);
        foreach (var m in modules) SnapshotMapper.Name(allNames, m.TypeId, m.Name);
        foreach (var kv in sc.Names) allNames[kv.Key] = kv.Value;
        _typeNames?.Remember(allNames);

        var others = _assets?.Invoke().Where(a => a.Status != AssetStatus.Missing).ToList() ?? new List<RememberedAssembly>();
        return new WorldSnapshot(
            now, "ship", powered, ship, vitals, stacks, cargo.Containers, modules, facilityList, recipes, sc.Sections, others,
            canCast, allNames, _volumes.PerUnit, warnings)
        { Heat = heat, CanLeap = canLeap, Threats = _places?.Threats ?? [] };
    }

    private static bool HasOnline(IEnumerable<ModuleState> online, string name) => online.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>One try, no retry: a refused or failed optional read is null plus a warning.</summary>
    private async Task<JsonElement?> ReadOptionalAsync(string command, JsonObject? args, List<string> warnings, CancellationToken ct)
    {
        var reply = await _client.ReadAsync(command, args, ct).ConfigureAwait(false);
        if (reply is { Outcome: GhostOutcome.Ok, Result: { } result }) return result;
        warnings.Add($"{command}:{reply.Error?.Code ?? reply.Outcome.ToString()}");
        return null;
    }

    /// <summary>
    /// Step 7. Read again when the set of online modules changes or after 10 minutes. A refused quote leaves CanCast null (unknown), unless the refusal says
    /// a module is missing (then false).
    /// </summary>
    private async Task<bool?> CanCastAsync(IReadOnlyList<ModuleState> online, List<string> warnings, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var key = string.Join(',', online.Select(m => m.ModuleId).OrderBy(x => x));
        if (_castCache is { } c && c.Key == key && now - c.At < CastTtl) return c.Value;
        var reply = await _client.ReadAsync("get_cast_quote", new JsonObject { ["target_id"] = 0, ["distance"] = CastQuoteDistanceM }, ct).ConfigureAwait(false);
        if (reply is { Outcome: GhostOutcome.Ok, Result: { } quote })
        {
            try
            {
                var value = SnapshotMapper.CanCastFromQuote(quote);
                _castCache = (key, now, value);
                return value;
            }
            catch (SnapshotException ex) { warnings.Add($"get_cast_quote:{ex.Code}"); return null; }
        }
        warnings.Add($"get_cast_quote:{reply.Error?.Code ?? reply.Outcome.ToString()}");
        var text = ((reply.Error?.Code ?? "") + " " + (reply.Error?.Message ?? "")).ToLowerInvariant();
        return text.Contains("module") || text.Contains("torch") || text.Contains("no_cast") ? false : null;
    }

    /// <summary>Step 8: YouHave (already mapped from list_recipes) and Fitting for the recipes of the last plan. Fitting is cached until the set of cargo item ids changes.</summary>
    private async Task<IReadOnlyList<Recipe>> ApplyFittingAsync(IReadOnlyList<Recipe> recipes, IReadOnlyList<CargoStack> stacks, List<string> warnings, CancellationToken ct)
    {
        var wanted = _planRecipes;
        if (wanted.Count == 0) return recipes;
        var cargoKey = string.Join(',', stacks.Select(x => x.ItemId).OrderBy(x => x));
        var result = new List<Recipe>(recipes.Count);
        foreach (var r in recipes)
        {
            if (!wanted.Contains(r.RecipeId) || r.FacilityIds.Count == 0) { result.Add(r); continue; }
            var module = r.FacilityIds[0];
            if (!_fittingCache.TryGetValue((module, r.RecipeId), out var cached) || cached.CargoKey != cargoKey)
            {
                var args = new JsonObject { ["module_id"] = Ghost.Transport.GhostJson.WriteId(module), ["recipe_id"] = r.RecipeId };
                if (await ReadOptionalAsync("list_recipes", args, warnings, ct).ConfigureAwait(false) is not { } raw) { result.Add(r); continue; }
                try { cached = (cargoKey, SnapshotMapper.Fitting(raw, r.RecipeId)); }
                catch (SnapshotException ex) { warnings.Add($"list_recipes:{ex.Code}"); result.Add(r); continue; }
                _fittingCache[(module, r.RecipeId)] = cached;
            }
            result.Add(r with
            {
                Inputs = r.Inputs.Select(i => cached.Data.TryGetValue(i.Index, out var f) ? i with { Fitting = f.Fitting, YouHave = f.YouHave ?? i.YouHave } : i).ToList(),
            });
        }
        return result;
    }

    private static bool VitalsImplausible(Vitals v, WorldSnapshot? prev)
    {
        if (v.Fuel is { } fuel)
        {
            if (fuel < 0) return true;
            if (v.FuelCapacity is { } cap)
            {
                if (fuel > cap * 1.01) return true;
                if (prev?.Vitals.Fuel is { } pf && cap > 0 && Math.Abs(fuel - pf) > 0.2 * cap) return true;
            }
        }
        // hull_hp is the maximum, hull_damage what is missing
        if (prev is not null && v.HullHp is { } max && max > 0 && v.HullDamage is { } d && prev.Vitals.HullDamage is { } pd && Math.Abs(d - pd) > 0.3 * max) return true;
        return false;
    }

    /// <summary>Decides whether list_cargo.volume is a stack total or a per-unit value, teaches the book, and returns stacks with totals.</summary>
    private IReadOnlyList<CargoStack> ResolveVolumes(IReadOnlyList<CargoStack> stacks, IReadOnlyList<CargoContainer> containers, List<string> warnings)
    {
        if (stacks.Count == 0) return stacks;
        var used = containers.Sum(c => c.Used);
        var sumTotal = stacks.Sum(s => s.Volume);
        var sumPerUnit = stacks.Sum(s => s.Volume * s.Quantity);
        bool Matches(double sum) => Math.Abs(sum - used) <= 0.01 * Math.Max(Math.Abs(used), 1e-9);
        var asTotal = Matches(sumTotal);
        var asPerUnit = Matches(sumPerUnit);

        IReadOnlyList<CargoStack> result = stacks;
        if (!asTotal && !asPerUnit)
        {
            warnings.Add("volume_mismatch");
            return stacks;
        }
        if (!asTotal)
            result = stacks.Select(s => s with { Volume = s.Volume * s.Quantity }).ToList();
        _volumes.Learn(result, containers);
        warnings.AddRange(_volumes.TakeWarnings());
        return result;
    }

    // ---- reading ----

    private static readonly HashSet<string> FatalCodes = new(StringComparer.Ordinal) { "no_ship", "ship_not_loaded", "no_character", "not_paired", "pairing_refused" };

    private async Task<JsonElement> ReadAsync(string command, JsonObject? args, CancellationToken ct)
    {
        string code = "read_failed";
        string message = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reply = await _client.ReadAsync(command, args is null ? null : (JsonObject)args.DeepClone(), ct).ConfigureAwait(false);
            if (reply is { Outcome: GhostOutcome.Ok, Result: { } result }) return result;

            var fatal = false;
            if (reply.Outcome == GhostOutcome.NoClient) { code = "NoClient"; fatal = true; }
            else if (reply.Outcome == GhostOutcome.AmbiguousClient) { code = "AmbiguousClient"; fatal = true; }
            else if (reply.Error is { } e && FatalCodes.Contains(e.Code)) { code = e.Code; fatal = true; }
            else code = reply.Error?.Code ?? (reply.Outcome == GhostOutcome.Ok ? "empty_result" : reply.Outcome.ToString());
            message = $"{command}: {reply.Error?.Message ?? reply.Outcome.ToString()}";
            if (fatal) break;
            if (attempt == 0) await Task.Delay(RetryDelay, _time, ct).ConfigureAwait(false);
        }
        RespawnState? respawn = code == "no_ship" ? await ReadRespawnAsync(ct).ConfigureAwait(false) : null;
        if (respawn?.Phase is { } phase) message += $" (respawn phase: {phase})";
        throw new SnapshotException(code, message, false, respawn);
    }

    private async Task<RespawnState?> ReadRespawnAsync(CancellationToken ct)
    {
        var reply = await _client.ReadAsync("get_respawn_state", null, ct).ConfigureAwait(false);
        if (reply is not { Outcome: GhostOutcome.Ok, Result: { ValueKind: JsonValueKind.Object } r }) return null;
        string? S(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString()) : null;
        var death = r.TryGetProperty("death", out var d) ? d : default;
        var hasLocations = r.TryGetProperty("locations", out var l) && l.ValueKind == JsonValueKind.Array && l.GetArrayLength() > 0;
        return new RespawnState(S(r, "phase"), S(death, "title"), S(death, "cause"), S(death, "died_at"), S(death, "solar_system_name"), hasLocations);
    }

    private static string? Clean(string? text) => text is null ? null : new string(text.Where(ch => !char.IsControl(ch)).ToArray());

    private void LogSnapshot(WorldSnapshot s)
    {
        var jobs = new JsonArray();
        foreach (var f in s.Facilities)
            jobs.Add(new JsonObject { ["module"] = f.ModuleId, ["state"] = f.Job?.State.ToString() });
        var warnings = new JsonArray();
        foreach (var w in s.Warnings) warnings.Add(w);
        _log.Write("snapshot", new JsonObject
        {
            ["fuel"] = s.Vitals.Fuel,
            ["freeVolume"] = s.Containers.Where(c => !c.Dedicated).Sum(c => c.Free),
            ["jobs"] = jobs,
            ["warnings"] = warnings,
        });
    }
}
