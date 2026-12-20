using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Testing;

/// <summary>
/// A small simulated game behind <see cref="IGhostTransport"/> (spec 06). All time comes from the FakeTimeProvider: nothing happens while it stands still.
/// Argument names the fake understands (the real names are not documented, so these are the ones to use in tests and in code under test):
/// module_id, recipe_id, runs, now, item_id, quantity, type_id, ball_id, on, online. Ids may be numbers or decimal strings.
/// </summary>
public sealed partial class FakeGhost : IGhostTransport
{
    private readonly FakeTimeProvider time;
    private readonly object gate = new();
    private readonly List<GhostRequest> calls = new();
    private readonly List<DateTimeOffset> callTimes = new();
    private readonly Dictionary<string, Func<GhostRequest, GhostReply?>> overrides = new();
    private readonly Dictionary<string, Queue<(GhostOutcome Outcome, string Code, bool EffectHappens)>> failures = new();
    private readonly Channel<GhostEvent> events = Channel.CreateUnbounded<GhostEvent>();
    private readonly List<ITimer> timers = new();
    private DateTimeOffset lastSync;
    private string? holder;
    private long beamSeq;

    public FakeGhost(FakeTimeProvider time) : this(time, new FakeWorld()) { }

    private FakeGhost(FakeTimeProvider time, FakeWorld world)
    {
        this.time = time;
        World = world;
        lastSync = time.GetUtcNow();
        CatalogCommands = FakeCatalog.DefaultCommands();
        CatalogEvents = FakeCatalog.DefaultEvents();
    }

    public static FakeGhost FromSamples(FakeTimeProvider time) => new(time, FakeWorld.FromSamples());

    public FakeWorld World { get; }
    public IReadOnlyList<GhostRequest> Calls { get { lock (gate) return calls.ToList(); } }
    /// <summary>The fake time of each entry of <see cref="Calls"/>.</summary>
    public IReadOnlyList<DateTimeOffset> CallTimes { get { lock (gate) return callTimes.ToList(); } }
    public List<(ControlVerb Verb, string ControllerId)> ControlCalls { get; } = new();
    public List<CatalogEntry> CatalogCommands { get; }
    public List<EventEntry> CatalogEvents { get; }
    public string? ControlHolder { get { lock (gate) return holder; } }

    public void Override(string command, Func<GhostRequest, GhostReply?> handler) { lock (gate) overrides[command] = handler; }

    public void FailNext(string command, GhostOutcome outcome, string code, bool effectHappens = false)
    {
        lock (gate)
        {
            if (!failures.TryGetValue(command, out var q)) failures[command] = q = new();
            q.Enqueue((outcome, code, effectHappens));
        }
    }

    public void Raise(string eventName, object payload) => Emit(eventName, JsonSerializer.SerializeToElement(payload), time.GetUtcNow());

    /// <summary>Removes and returns the events queued so far (for tests that do not run an EventsAsync consumer).</summary>
    public IReadOnlyList<GhostEvent> DrainEvents()
    {
        Tick();
        var list = new List<GhostEvent>();
        while (events.Reader.TryRead(out var e)) list.Add(e);
        return list;
    }

    /// <summary>Takes the clock into account without making a call (jobs finish, ore arrives). Every call does this first anyway.</summary>
    public void Tick() { lock (gate) Sync(); }

    /// <summary>The control holder loses the lease (optionally to someone else). The next renew is refused.</summary>
    public void RevokeControl(string? newHolder = null) { lock (gate) holder = newHolder; }

    // ---------------------------------------------------------------- transport

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            calls.Add(request);
            callTimes.Add(time.GetUtcNow());
            Sync();
            if (overrides.TryGetValue(request.Command, out var handler) && handler(request) is { } custom) return Task.FromResult(custom);
            if (failures.TryGetValue(request.Command, out var q) && q.Count > 0)
            {
                var (outcome, code, effect) = q.Dequeue();
                if (effect) Execute(request);
                return Task.FromResult(Fail(outcome, code, "injected failure"));
            }
            return Task.FromResult(Execute(request));
        }
    }

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct)
    {
        lock (gate)
        {
            ControlCalls.Add((verb, controllerId));
            switch (verb)
            {
                case ControlVerb.Claim:
                    if (holder != null && holder != controllerId) return Task.FromResult(Refuse("control_held", "another controller holds the claim"));
                    holder = controllerId;
                    return Task.FromResult(Ok(new JsonObject { ["controller"] = controllerId, ["held"] = true }));
                case ControlVerb.Renew:
                    if (holder != controllerId) return Task.FromResult(Refuse("not_holder", "the claim is not held by this controller"));
                    return Task.FromResult(Ok(new JsonObject { ["controller"] = controllerId, ["held"] = true }));
                case ControlVerb.Release:
                    if (holder != controllerId) return Task.FromResult(Refuse("not_holder", "the claim is not held by this controller"));
                    holder = null;
                    return Task.FromResult(Ok(new JsonObject { ["controller"] = controllerId, ["held"] = false }));
                default:
                    return Task.FromResult(Ok(new JsonObject { ["holder"] = holder }));
            }
        }
    }

    public Task<GhostReply> CatalogAsync(CancellationToken ct)
    {
        lock (gate) return Task.FromResult(OkRaw(JsonDocument.Parse(FakeCatalog.Build(CatalogCommands, CatalogEvents)).RootElement.Clone()));
    }

    public async IAsyncEnumerable<GhostEvent> EventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new GhostEvent("$connected", time.GetUtcNow(), JsonSerializer.SerializeToElement(new JsonObject()));
        while (await events.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            while (events.Reader.TryRead(out var e)) yield return e;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) foreach (var t in timers) t.Dispose();
        events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- reply helpers

    private static GhostReply OkRaw(JsonElement e) => new(GhostOutcome.Ok, e, null, TimeSpan.Zero);
    private static GhostReply Ok(JsonNode node) => OkRaw(JsonSerializer.SerializeToElement(node));

    /// <summary>Live error shape (session 1): {"code":-32000,"data":{"code":"game_error","detail":{"reason":...}},"message":...}; <c>GhostError.Code</c> is the reason.</summary>
    private static GhostReply Fail(GhostOutcome outcome, string code, string message, JsonObject? detail = null)
    {
        JsonObject raw;
        if (outcome == GhostOutcome.GameRefused)
        {
            var d = new JsonObject { ["reason"] = code };
            if (detail != null) foreach (var (k, v) in detail) d[k] = v?.DeepClone();
            raw = new JsonObject { ["code"] = -32000, ["data"] = new JsonObject { ["code"] = "game_error", ["detail"] = d }, ["message"] = message };
        }
        else raw = new JsonObject { ["code"] = -32602, ["data"] = new JsonObject { ["code"] = code }, ["message"] = message };
        return new GhostReply(outcome, null, new GhostError(code, message, raw.ToJsonString()), TimeSpan.Zero);
    }

    private static GhostReply Refuse(string code, string message, JsonObject? detail = null) => Fail(GhostOutcome.GameRefused, code, message, detail);

    private static JsonNode WriteId(long id) =>
        Math.Abs(id) > 9007199254740992L ? JsonValue.Create(id.ToString(System.Globalization.CultureInfo.InvariantCulture))! : JsonValue.Create(id)!;

    private static long? ReadId(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        return null;
    }

    private static long? Id(GhostRequest r, params string[] names)
    {
        foreach (var n in names) if (r.Arguments.TryGetPropertyValue(n, out var v) && ReadId(v) is { } id) return id;
        return null;
    }

    private static double? Num(GhostRequest r, params string[] names)
    {
        foreach (var n in names)
            if (r.Arguments.TryGetPropertyValue(n, out var v) && v is JsonValue)
            {
                var e = JsonSerializer.SerializeToElement(v);
                if (e.ValueKind == JsonValueKind.Number) return e.GetDouble();
            }
        return null;
    }

    private static bool? Flag(GhostRequest r, params string[] names)
    {
        foreach (var n in names) if (r.Arguments.TryGetPropertyValue(n, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    // ---------------------------------------------------------------- time

    private void Emit(string name, JsonElement payload, DateTimeOffset at) => events.Writer.TryWrite(new GhostEvent(name, at, payload));

    private void Sync()
    {
        var now = time.GetUtcNow();
        LiveSync(lastSync, now);

        foreach (var job in World.Jobs.Values.Where(j => !j.Ready && j.EndsAt <= now).ToList())
        {
            job.Ready = true;
            Emit("industry_job_ready", JsonSerializer.SerializeToElement(new JsonObject
            {
                ["job_id"] = job.JobId, ["module_id"] = WriteId(job.ModuleId), ["runs"] = job.Runs, ["runs_made"] = job.RunsMade, ["ended_early"] = job.EndedEarly
            }), job.EndsAt);
        }

        if (World.BeamFiring)
        {
            var end = now;
            if (World.BeamStopping && World.BeamStoppingUntil < end) end = World.BeamStoppingUntil;
            var seconds = (end - lastSync).TotalSeconds;
            var rock = World.Rocks.FirstOrDefault(r => r.BallId == World.BeamTargetBallId);
            if (seconds > 0 && rock != null && World.ChunksFloat && (rock.ChunkSeconds ?? World.ChunkSeconds) > 0)
            {
                var period = rock.ChunkSeconds ?? World.ChunkSeconds;
                World.BeamAccumulated += seconds;
                while (World.BeamAccumulated >= period && rock.Remaining > 0)
                {
                    World.BeamAccumulated -= period;
                    var size = rock.ChunkUnits ?? (World.ChunkUnitsByOre.TryGetValue(rock.OreTypeId, out var cu) ? cu : World.ChunkUnits);
                    size = Math.Min(size, rock.Remaining);
                    MineDeliver(rock, size, end);
                    rock.Remaining -= size;
                }
            }
            else if (seconds > 0 && rock != null)
            {
                var yield = World.YieldFactor.TryGetValue(rock.OreTypeId, out var f) ? f : 1.0;
                var amount = Math.Min(rock.RatePerSecond * yield * seconds, rock.Remaining);
                if (amount > 0)
                {
                    MineDeliver(rock, amount, end);
                    rock.Remaining -= amount;
                }
            }
            if (World.BeamStopping && now >= World.BeamStoppingUntil)
            {
                World.BeamStopping = false;
                World.BeamFiring = false;
                World.MiningCooldownUntil = World.BeamStoppingUntil + World.MiningCooldown;
            }
        }
        lastSync = now;
    }

    private void ScheduleTick(DateTimeOffset at)
    {
        var due = at - time.GetUtcNow();
        if (due <= TimeSpan.Zero) { Sync(); return; }
        timers.Add(time.CreateTimer(_ => Tick(), null, due, Timeout.InfiniteTimeSpan));
    }

    // ---------------------------------------------------------------- commands

    private GhostReply Execute(GhostRequest r) => r.Command switch
    {
        "get_vitals" => Ok(Vitals()),
        "get_ship_state" => Ok(ShipStateJson()),
        "list_cargo" => Ok(ListCargo()),
        "list_modules" => Ok(ListModules()),
        "list_abilities" => Ok(ListAbilities()),
        "list_industry" => Ok(ListIndustry()),
        "list_recipes" => ListRecipes(r),
        "list_cast_targets" => ListCastTargets(r),
        "list_overview" or "list_sites" or "list_sections" or "list_objectives" or "list_markers" or "list_signatures" => Ok(SampleNode(r.Command)),
        "list_nearby" => Ok(ListNearby(r)),
        "show_info" => ShowInfo(r),
        "list_charges" => ListCharges(r),
        "load_charge" => LoadCharge(r),
        "get_beam_state" => Ok(BeamState()),
        "set_ship_power" => SetPower(r),
        "set_module_online" => SetModuleOnline(r),
        "preview_recipe" => Preview(r, start: false),
        "start_job" => Preview(r, start: true),
        "collect_output" => Collect(r),
        "stop_job" => StopJob(r),
        "refuel" => Refuel(r),
        "start_mining" => StartMining(r),
        "stop_mining" => StopMining(),
        _ => ExecuteLive(r)
    };

    private static JsonNode SampleNode(string name) => JsonNode.Parse(Samples.Load(name).GetRawText())!;
    private static string UnitName(MaterialUnit u) => u == MaterialUnit.Kg ? "kg" : "units";

    // ---- reads

    private JsonNode Vitals()
    {
        var o = SampleNode("get_vitals").AsObject();
        o["fuel"] = World.Fuel;
        o["fuel_capacity"] = World.TankCapacity;
        o["fuel_offline"] = World.FuelOffline;
        o["hull_hp"] = World.HullHp;
        o["hull_damage"] = World.HullDamage;
        o["cargo_capacity"] = World.Containers.Where(c => !c.Dedicated).Sum(c => c.Capacity);
        o["cargo_used"] = Math.Round(World.Containers.Where(c => !c.Dedicated).Sum(c => World.Used(c.ContainerId)), 9);
        return o;
    }

    private JsonNode ListCargo()
    {
        var containers = new JsonArray();
        foreach (var c in World.Containers)
        {
            var used = World.Used(c.ContainerId);
            containers.Add(new JsonObject
            {
                ["capacity"] = c.Capacity, ["container_id"] = WriteId(c.ContainerId), ["dedicated"] = c.Dedicated,
                ["free"] = Math.Max(0, c.Capacity - used), ["name"] = c.Name, ["used"] = used
            });
        }
        var items = new JsonArray();
        foreach (var s in World.Cargo)
            items.Add(new JsonObject
            {
                ["container_id"] = WriteId(s.ContainerId), ["is_fuel"] = s.IsFuel, ["item_id"] = WriteId(s.ItemId), ["quantity"] = s.Quantity,
                ["type_id"] = s.TypeId, ["type_name"] = s.Name, ["unit"] = UnitName(s.Unit), ["volume"] = World.StackVolume(s)   // stack total
            });
        return new JsonObject { ["containers"] = containers, ["items"] = items };
    }

    private JsonNode ListModules()
    {
        var sample = SampleNode("list_modules")["modules"]!.AsArray();
        var modules = new JsonArray();
        foreach (var m in World.Modules)
        {
            var node = sample.FirstOrDefault(n => ReadId(n?["module_id"]) == m.ModuleId)?.DeepClone().AsObject()
                       ?? new JsonObject { ["module_id"] = WriteId(m.ModuleId), ["type_id"] = m.TypeId, ["type_name"] = m.Name, ["group_name"] = m.Group, ["power_switch"] = m.HasPowerSwitch };
            node["online"] = m.Online;
            node["active"] = World.BeamFiring && World.BeamModuleId == m.ModuleId;
            node["offline_reason"] = !m.Online && m.HasPowerSwitch && !World.Power ? "Main power is off" : null;
            node["charge"] = m.ChargeTypeId is { } ct
                ? new JsonObject { ["type_id"] = ct, ["type_name"] = World.NameOf(ct), ["quantity"] = m.ChargeQuantity }
                : null;
            modules.Add(node);
        }
        return new JsonObject { ["modules"] = modules };
    }

    private JsonNode ListAbilities()
    {
        var o = SampleNode("list_abilities").AsObject();
        o["ship_powered"] = World.Power;
        foreach (var n in o["modules"]!.AsArray())
            if (ReadId(n?["module_id"]) is { } id && World.Module(id) is { } m) n!["online"] = m.Online;
        return o;
    }

    private JsonNode ListIndustry()
    {
        var modules = new JsonArray();
        foreach (var id in World.Recipes.SelectMany(r => r.FacilityIds).Distinct().OrderBy(i => i))
        {
            var m = World.Module(id);
            JsonNode? job = null;
            if (World.Jobs.TryGetValue(id, out var j))
            {
                var elapsed = Math.Max(0, (time.GetUtcNow() - j.StartedAt).TotalSeconds);
                job = new JsonObject   // live shape (session 1)
                {
                    ["consumed"] = new JsonArray(j.Drawn.Select((d, ix) => (JsonNode)new JsonObject
                        { ["quantity"] = d.PerRun * j.Runs, ["type_id"] = d.TypeId, ["type_name"] = World.NameOf(d.TypeId) }).ToArray()),
                    ["job_id"] = j.JobId,
                    ["makes"] = new JsonArray(j.Recipe.Outputs.Select(o => (JsonNode)new JsonObject
                        { ["quantity"] = o.PerRun * j.Runs * (World.YieldFactor.TryGetValue(o.TypeId, out var yf) ? yf : 1.0), ["type_id"] = o.TypeId, ["type_name"] = o.Name }).ToArray()),
                    ["recipe"] = j.Recipe.Name, ["recipe_id"] = j.Recipe.RecipeId, ["runs"] = (double)j.Runs,
                    ["runs_done"] = j.Ready ? (double)j.RunsMade : Math.Min(j.Runs, Math.Floor(elapsed / j.Recipe.RunSeconds)),
                    ["runs_produced"] = null,
                    ["seconds_left"] = j.Ready ? 0.0 : Math.Max(0, (j.EndsAt - time.GetUtcNow()).TotalSeconds),
                    ["started_by_you"] = true, ["state"] = j.Ready ? "ready" : "running"
                };
            }
            modules.Add(new JsonObject { ["job"] = job, ["module_id"] = WriteId(id), ["name"] = m?.Name ?? "facility", ["online"] = m?.Online ?? false });
        }
        return new JsonObject { ["modules"] = modules };
    }

    private GhostReply ListRecipes(GhostRequest r)
    {
        var module = Id(r, "module_id") ?? World.Recipes.SelectMany(x => x.FacilityIds).FirstOrDefault();
        var list = new JsonArray();
        var only = Id(r, "recipe_id");
        foreach (var recipe in World.Recipes.Where(x => x.FacilityIds.Contains(module) && (only == null || x.RecipeId == only)))
        {
            var node = recipe.Raw?.DeepClone().AsObject() ?? RecipeJson(recipe);
            node["runs_covered"] = MaxCovered(recipe);
            foreach (var i in node["inputs_per_run"]!.AsArray())
                if (i?["type_id"] is JsonValue tv && tv.TryGetValue<int>(out var tid))
                    i["you_have"] = World.Total(tid);
            if (only != null)                                  // live (session 1): asking for one recipe adds the stacks aboard that fit each input
                foreach (var i in node["inputs_per_run"]!.AsArray())
                {
                    var fake = recipe.Inputs.FirstOrDefault(x => x.Index == (int?)i?["index"]);
                    if (fake == null) continue;
                    var types = fake.TypeId is { } ft ? new[] { ft } : fake.Qualifying.ToArray();
                    i!["stacks"] = new JsonArray(World.Cargo.Where(s => types.Contains(s.TypeId) && (fake.Fits?.Invoke(s) ?? true))
                        .Select(s => (JsonNode)new JsonObject { ["item_id"] = WriteId(s.ItemId), ["location_id"] = WriteId(s.ContainerId), ["quantity"] = s.Quantity, ["type_id"] = s.TypeId, ["type_name"] = s.Name }).ToArray());
                }
            list.Add(node);
        }
        return Ok(new JsonObject { ["module_id"] = WriteId(module), ["recipes"] = list });
    }

    private static JsonObject RecipeJson(FakeRecipe r)
    {
        var inputs = new JsonArray();
        foreach (var i in r.Inputs)
        {
            var n = new JsonObject { ["index"] = i.Index, ["name"] = i.Name, ["per_run"] = i.PerRun, ["type_id"] = i.TypeId, ["unit"] = UnitName(i.Unit), ["you_have"] = 0 };
            if (i.TypeId == null) n["qualifying_types"] = new JsonArray(i.Qualifying.Select(q => (JsonNode)new JsonObject { ["type_id"] = q, ["type_name"] = "" }).ToArray());
            inputs.Add(n);
        }
        var outputs = new JsonArray(r.Outputs.Select((o, idx) => (JsonNode)new JsonObject
            { ["index"] = idx, ["name"] = o.Name, ["per_run"] = o.PerRun, ["type_id"] = o.TypeId, ["unit"] = UnitName(o.Unit) }).ToArray());
        return new JsonObject
        {
            ["inputs_per_run"] = inputs, ["kind"] = r.Print ? "print" : "refine", ["max_runs"] = r.MaxRuns, ["name"] = r.Name, ["outputs_per_run"] = outputs,
            ["recipe_id"] = r.RecipeId, ["run_seconds"] = r.RunSeconds, ["runs_covered"] = 0
        };
    }

    private JsonNode ListNearby(GhostRequest? r = null)
    {
        var only = r?.Arguments["category_ids"] as JsonArray;
        var skip = r?.Arguments["skip_category_ids"] as JsonArray;
        var within = Num(r ?? new GhostRequest("list_nearby", new JsonObject(), TimeSpan.Zero), "distance");
        bool Wanted(int category, double distance) =>
            (only == null || only.Any(x => x!.GetValue<int>() == category)) && (skip == null || skip.All(x => x!.GetValue<int>() != category)) && (within == null || distance <= within);
        var objs = new JsonArray();
        foreach (var rock in World.Rocks.Where(x => Wanted(25, World.DistanceOf(x))))
            objs.Add(new JsonObject
            {
                ["ball_id"] = WriteId(rock.BallId), ["category_id"] = 25, ["category_name"] = "Asteroid", ["distance"] = World.DistanceOf(rock), ["group_name"] = rock.GroupName,
                ["item_id"] = null, ["name"] = rock.Name, ["owner_id"] = 500021, ["type_id"] = rock.TypeId, ["type_name"] = rock.RockTypeName ?? rock.OreName
            });
        foreach (var c in World.Chunks.Where(x => Wanted(x.CategoryId, x.Distance)))   // live group names: Carbonaceous, Metallic and Silicate Regoliths
            objs.Add(new JsonObject
            {
                ["ball_id"] = WriteId(c.BallId), ["category_id"] = c.CategoryId, ["category_name"] = c.CategoryId == 25 ? "Asteroid" : "Commodity", ["distance"] = c.Distance, ["group_name"] = c.GroupName,
                ["item_id"] = null, ["name"] = c.Name + " chunk", ["owner_id"] = c.OwnerId, ["type_id"] = c.TypeId, ["type_name"] = c.Name
            });
        foreach (var s in World.Ships.Where(x => Wanted(6, x.Distance)))
            objs.Add(new JsonObject
            {
                ["ball_id"] = WriteId(s.BallId), ["category_id"] = 6, ["category_name"] = "Ship", ["distance"] = s.Distance, ["group_name"] = "Modular",
                ["item_id"] = null, ["name"] = s.Name, ["type_id"] = s.TypeId, ["type_name"] = "Assembly"
            });
        foreach (var o in World.Objects.Where(x => Wanted(x.CategoryId, x.Distance)))
            objs.Add(new JsonObject
            {
                ["ball_id"] = WriteId(o.BallId), ["category_id"] = o.CategoryId, ["category_name"] = o.CategoryName, ["distance"] = o.Distance, ["group_name"] = o.GroupName,
                ["item_id"] = null, ["name"] = o.Name, ["owner_id"] = o.OwnerId, ["type_id"] = o.TypeId, ["type_name"] = o.TypeName
            });
        return new JsonObject { ["count"] = objs.Count, ["distance"] = 100000.0, ["objects"] = objs };
    }

    private GhostReply ListCastTargets(GhostRequest r)
    {
        var node = SampleNode("list_cast_targets").AsObject();
        if ((Id(r, "offset") ?? 0) > 0) { node["targets"] = new JsonArray(); node["truncated"] = false; }   // the sample holds the first page only
        return Ok(node);
    }

    private GhostReply ShowInfo(GhostRequest r)
    {
        var type = (int?)Id(r, "type_id") ?? (Id(r, "item_id") is { } mid ? World.Module(mid)?.TypeId : null);
        if (type == null) return Fail(GhostOutcome.BadRequest, "missing_argument", "type_id is required");
        foreach (var name in Samples.Names().Where(n => n.StartsWith("show_info.")))
        {
            var s = SampleNode(name);
            if ((int?)s["type_id"] == type) return Ok(s);
        }
        if (!World.TypeNames.TryGetValue(type.Value, out var title)) return Refuse("unknown_type", "no such type");
        return Ok(new JsonObject { ["attributes"] = new JsonArray(), ["description"] = "", ["item_id"] = null, ["title"] = title, ["type_id"] = type });
    }

    private GhostReply ListCharges(GhostRequest r)
    {
        var m = World.Module(Id(r, "module_id") ?? -1);
        if (m == null) return Refuse("unknown_module", "no such module");
        var avail = new JsonArray(World.Cargo.Where(s => World.ChargeTypes.Contains(s.TypeId))
            .Select(s => (JsonNode)new JsonObject { ["type_id"] = s.TypeId, ["type_name"] = s.Name, ["quantity"] = s.Quantity }).ToArray());
        return Ok(new JsonObject   // shape unverified
        {
            ["module_id"] = WriteId(m.ModuleId),
            ["charge"] = m.ChargeTypeId is { } ct ? new JsonObject { ["type_id"] = ct, ["type_name"] = World.NameOf(ct), ["quantity"] = m.ChargeQuantity } : null,
            ["available"] = avail
        });
    }

    private GhostReply LoadCharge(GhostRequest r)
    {
        var m = World.Module(Id(r, "module_id") ?? -1);
        if (m == null) return Refuse("unknown_module", "no such module");
        var type = (int?)Id(r, "type_id") ?? World.Cargo.FirstOrDefault(s => World.ChargeTypes.Contains(s.TypeId))?.TypeId;
        if (type == null) return Refuse("missing_item", "no charge in cargo");
        if (!World.ChargeTypes.Contains(type.Value)) return Refuse("not_charge", "not a charge");
        var have = World.Total(type.Value);
        if (have <= 0) return Refuse("missing_item", "none in cargo");
        var qty = Math.Min(Num(r, "quantity") ?? have, have);
        if (m.ChargeTypeId is { } old && old != type && m.ChargeQuantity > 0) World.AddCargo(old, null, m.ChargeQuantity, MaterialUnit.Units);
        World.TakeCargo(type.Value, qty);
        m.ChargeQuantity = (m.ChargeTypeId == type ? m.ChargeQuantity : 0) + qty;
        m.ChargeTypeId = type;
        return Ok(new JsonObject { ["module_id"] = WriteId(m.ModuleId), ["type_id"] = type, ["loaded"] = qty });
    }

    private JsonNode BeamState()
    {
        var o = SampleNode("get_beam_state").AsObject();
        var rock = World.Rocks.FirstOrDefault(x => x.BallId == World.BeamTargetBallId);
        o["firing"] = World.BeamFiring;
        o["stopping"] = World.BeamStopping;
        o["hitting"] = World.BeamFiring && rock != null ? true : null;
        o["hit_ball_id"] = World.BeamFiring && rock != null ? WriteId(rock.BallId) : null;
        o["failures"] = new JsonArray(World.BeamFailures.Select(f => (JsonNode)new JsonObject { ["seq"] = f.Seq, ["reason"] = f.Reason }).ToArray());
        o["last_seq"] = beamSeq;
        if (World.BeamReleaseInS > 0 && o["heat"] is JsonObject heat) { heat["release_in_s"] = World.BeamReleaseInS; heat["overheated"] = true; }
        if (World.BeamModuleId is { } id) o["module_id"] = WriteId(id);
        return o;
    }

    // ---- power and modules

    private GhostReply SetPower(GhostRequest r)
    {
        var on = Flag(r, "on", "power", "online");
        if (on == null) return Fail(GhostOutcome.BadRequest, "missing_argument", "'on' is required");
        World.Power = on.Value;
        if (!on.Value)
        {
            foreach (var m in World.Modules.Where(m => m.HasPowerSwitch)) m.Online = false;
            if (World.BeamFiring) { World.BeamFiring = false; World.BeamStopping = false; }
        }
        return Ok(new JsonObject { ["powered"] = World.Power });
    }

    private GhostReply SetModuleOnline(GhostRequest r)
    {
        var m = World.Module(Id(r, "module_id") ?? -1);
        if (m == null) return Refuse("unknown_module", "no such module");
        var online = Flag(r, "online", "on") ?? true;
        if (online && !World.Power) return Refuse("ship_powered_off", "main power is off");
        if (!m.HasPowerSwitch) return Refuse("no_power_switch", "the module has no power switch");
        m.Online = online;
        return Ok(new JsonObject { ["module_id"] = WriteId(m.ModuleId), ["online"] = m.Online });
    }

    // ---- industry

    private double Covered(FakeInput input, out int? chosen)
    {
        chosen = null;
        if (input.TypeId is { } t) { chosen = t; return World.Total(t); }
        double best = -1;
        foreach (var q in input.Qualifying.OrderBy(q => q))
        {
            var total = World.Total(q);
            if (total > best + 1e-12) { best = total; chosen = q; }
        }
        return Math.Max(best, 0);
    }

    private int MaxCovered(FakeRecipe recipe)
    {
        var runs = int.MaxValue;
        foreach (var i in recipe.Inputs) runs = Math.Min(runs, (int)Math.Floor(Covered(i, out _) / i.PerRun + 1e-9));
        return recipe.Inputs.Count == 0 ? 0 : Math.Min(runs, recipe.MaxRuns);
    }

    private GhostReply Preview(GhostRequest r, bool start)
    {
        // live shape (session 1: preview_recipe and start_job)
        var recipe = World.Recipe((int)(Id(r, "recipe_id") ?? -1));
        if (recipe == null) return Refuse("unknown_recipe", "no such recipe");
        var requested = Id(r, "module_id");
        long facilityId;
        if (requested != null)
        {
            if (!recipe.FacilityIds.Contains(requested.Value)) return Refuse("unknown_recipe", "the facility does not offer this recipe");
            facilityId = requested.Value;
        }
        else facilityId = recipe.FacilityIds.FirstOrDefault(f => World.Module(f)?.Online == true && !World.Jobs.ContainsKey(f), recipe.FacilityIds.FirstOrDefault());
        var facility = World.Module(facilityId);
        if (!World.Power || facility == null || !facility.Online) return Refuse("offline", "main power or the facility is off");
        if (start && World.Jobs.ContainsKey(facilityId)) return Refuse("busy", "the facility already has a job");

        var runs = (int)(Id(r, "runs") ?? 0);
        var covered = MaxCovered(recipe);
        if (runs <= 0) runs = recipe.Print ? 1 : covered;
        if (runs > recipe.MaxRuns) return Refuse("too_many_runs", $"at most {recipe.MaxRuns} runs");
        if (runs < 1 || covered < runs)
        {
            var wanted = Math.Max(runs, 1);
            var lacking = recipe.Inputs.FirstOrDefault(i => Math.Floor(Covered(i, out _) / i.PerRun + 1e-9) < wanted);
            var missing = new JsonArray();
            if (lacking != null)
                missing.Add(new JsonObject { ["index"] = lacking.Index, ["name"] = lacking.Name, ["per_run"] = lacking.PerRun, ["type_id"] = lacking.TypeId, ["unit"] = UnitName(lacking.Unit),
                    ["you_have"] = lacking.TypeId is { } lt ? World.Total(lt) : 0.0 });
            return Refuse("missing_input", lacking == null ? "inputs missing"
                : lacking.TypeId == null ? $"no single material covers {lacking.PerRun * wanted} kg for '{lacking.Name}'" : $"not enough {lacking.Name}", new JsonObject { ["missing"] = missing });
        }

        var inputsJson = new JsonArray();
        var picks = new List<(int Type, double Quantity)>();
        var drawn = new List<FakeJobInput>();
        foreach (var i in recipe.Inputs)
        {
            var need = i.PerRun * runs;
            int chosen;
            if (i.TypeId is { } fixedType) chosen = fixedType;
            else chosen = i.Qualifying.OrderBy(q => -World.Total(q)).ThenBy(q => q).First(q => World.Total(q) + 1e-9 >= need);
            picks.Add((chosen, need));
            drawn.Add(new FakeJobInput { TypeId = chosen, PerRun = i.PerRun });
            var draws = new JsonArray();
            var left = need;
            foreach (var s in World.Cargo.Where(s => s.TypeId == chosen))
            {
                if (left <= 1e-12) break;
                var takes = Math.Min(s.Quantity, left);
                draws.Add(new JsonObject { ["item_id"] = WriteId(s.ItemId), ["takes"] = takes, ["holds"] = s.Quantity });
                left -= takes;
            }
            var held = World.Total(chosen);
            inputsJson.Add(new JsonObject
            {
                ["consumed"] = need, ["draws"] = draws, ["index"] = i.Index, ["item_ids"] = new JsonArray(World.Cargo.Where(s => s.TypeId == chosen).Select(s => WriteId(s.ItemId)).ToArray()),
                ["left_over"] = Math.Max(0, held - need), ["name"] = i.TypeId == null ? i.Name : World.NameOf(chosen), ["share"] = held <= 0 ? 0 : need / held, ["unit"] = UnitName(i.Unit)
            });
        }
        var outputs = new JsonArray();
        var skipped = new JsonArray();
        foreach (var o in recipe.Outputs)
        {
            var y = World.YieldFactor.TryGetValue(o.TypeId, out var f) ? f : 1.0;
            if (y <= 0) { skipped.Add(new JsonObject { ["type_id"] = o.TypeId, ["name"] = o.Name, ["reason"] = "no yield" }); continue; }
            outputs.Add(new JsonObject
                { ["changes"] = new JsonArray(), ["index"] = outputs.Count, ["quantity"] = o.PerRun * runs * y, ["type_id"] = o.TypeId, ["type_name"] = o.Name, ["unit"] = UnitName(o.Unit), ["yield"] = y });
        }
        var reply = new JsonObject
        {
            ["inputs"] = inputsJson, ["kind"] = recipe.Print ? "print" : "refine", ["max_runs"] = recipe.MaxRuns, ["module_id"] = WriteId(facilityId), ["outputs"] = outputs,
            ["recipe"] = recipe.Name, ["recipe_id"] = recipe.RecipeId, ["runs"] = (double)runs, ["seconds"] = runs * recipe.RunSeconds, ["skipped_outputs"] = skipped
        };
        if (!start) return Ok(reply);

        foreach (var (type, qty) in picks) World.TakeCargo(type, qty);
        var now = time.GetUtcNow();
        var job = new FakeJob
        {
            JobId = World.NewJobId(), ModuleId = facilityId, Recipe = recipe, Runs = runs, RunsMade = runs, StartedAt = now,
            EndsAt = now + TimeSpan.FromSeconds(runs * recipe.RunSeconds), Drawn = drawn
        };
        World.Jobs[facilityId] = job;
        reply["job_id"] = job.JobId;
        reply["started"] = true;
        ScheduleTick(job.EndsAt);
        return Ok(reply);
    }

    private GhostReply Collect(GhostRequest r)
    {
        // live shape (session 1) plus "returned", which is unverified (no live example of a stopped job)
        FakeJob? job = null;
        if (Id(r, "module_id") is { } m) World.Jobs.TryGetValue(m, out job);
        else if (Id(r, "job_id") is { } jid) job = World.Jobs.Values.FirstOrDefault(j => j.JobId == jid);
        else job = World.Jobs.Values.FirstOrDefault(j => j.Ready) ?? World.Jobs.Values.FirstOrDefault();
        if (job == null) return Refuse("nothing_made", "there is no job to collect");
        if (!job.Ready) return Refuse("not_finished", $"The job ends in {Math.Ceiling((job.EndsAt - time.GetUtcNow()).TotalSeconds)} s: collect it then",
            new JsonObject { ["seconds_left"] = Math.Max(0, (job.EndsAt - time.GetUtcNow()).TotalSeconds) });
        if (job.RunsMade <= 0) return Refuse("nothing_made", "the job made nothing");

        var outs = new List<(int Type, string Name, double Qty, MaterialUnit Unit)>();
        foreach (var o in job.Recipe.Outputs)
        {
            var y = World.YieldFactor.TryGetValue(o.TypeId, out var f) ? f : 1.0;
            if (y > 0) outs.Add((o.TypeId, o.Name, o.PerRun * job.RunsMade * y, o.Unit));
        }
        var back = new List<(int Type, string Name, double Qty, MaterialUnit Unit)>();
        var unused = job.Runs - job.RunsMade;
        if (unused > 0)
            for (var i = 0; i < job.Drawn.Count; i++)
            {
                var input = job.Recipe.Inputs[i];
                back.Add((job.Drawn[i].TypeId, World.NameOf(job.Drawn[i].TypeId), job.Drawn[i].PerRun * unused, input.Unit));
            }
        var need = outs.Concat(back).Sum(x => x.Qty * World.VolumeOf(x.Type, x.Unit));
        if (need > World.TotalFree() + 1e-9) return Refuse("refused", FormattableString.Invariant($"The game refused it (DigitalChemistryJobError_DestinationFull: free {World.TotalFree()}, required {need}); the outputs do not fit there"));

        var items = new JsonArray();
        var returned = new JsonArray();
        foreach (var x in outs.Concat(back))
        {
            var stack = AddDelivered(x.Type, x.Name, x.Qty, x.Unit);
            var node = new JsonObject { ["item_id"] = WriteId(stack), ["quantity"] = x.Qty, ["type_id"] = x.Type, ["type_name"] = x.Name };
            if (back.Contains(x)) returned.Add(node); else items.Add(node);
        }
        World.Jobs.Remove(job.ModuleId);
        var reply = new JsonObject
        {
            ["collected"] = true, ["destination"] = "All Cargo", ["destination_id"] = WriteId(World.MainContainer.ContainerId), ["items"] = items, ["module_id"] = WriteId(job.ModuleId)
        };
        if (returned.Count > 0) reply["returned"] = returned;                  // shape unverified
        return Ok(reply);
    }

    private GhostReply StopJob(GhostRequest r)
    {
        FakeJob? job = null;
        if (Id(r, "module_id") is { } m) World.Jobs.TryGetValue(m, out job); else job = World.Jobs.Values.FirstOrDefault();
        if (job == null) return Refuse("no_job", "there is no job");
        if (job.Ready) return Refuse("not_running", "the job has already finished");
        var now = time.GetUtcNow();
        var done = (int)Math.Floor((now - job.StartedAt).TotalSeconds / job.Recipe.RunSeconds + 1e-9);
        var immediately = Flag(r, "now") == true;
        var finishing = immediately ? done : Math.Min(job.Runs, done + 1);
        if (finishing < job.Runs)
        {
            job.RunsMade = finishing;
            job.EndedEarly = true;
            job.EndsAt = immediately ? now : job.StartedAt + TimeSpan.FromSeconds(finishing * job.Recipe.RunSeconds);
            ScheduleTick(job.EndsAt);
            Sync();
        }
        return Ok(new JsonObject { ["job_id"] = job.JobId, ["stopping"] = true, ["runs_made"] = job.RunsMade });
    }

    // ---- fuel

    private GhostReply Refuel(GhostRequest r)
    {
        var room = World.TankCapacity - World.Fuel;
        if (room <= 1e-9) return Refuse("tank_full", "the tank is full");
        var itemId = Id(r, "item_id");
        var stack = itemId != null ? World.Cargo.FirstOrDefault(s => s.ItemId == itemId) : World.Cargo.FirstOrDefault(s => s.IsFuel);
        if (stack == null || !stack.IsFuel) return Refuse("not_fuel", "that is not fuel");
        if (stack.TypeId != World.TankFuelTypeId) return Refuse("other_fuel", "the tank holds another fuel");
        var move = Math.Min(Math.Min(room, Num(r, "quantity", "amount") ?? double.MaxValue), stack.Quantity);
        World.Fuel += move;
        stack.Quantity -= move;
        if (stack.Quantity <= 1e-12) World.Cargo.Remove(stack);
        return Ok(new JsonObject { ["loaded"] = move, ["fuel"] = World.Fuel, ["capacity"] = World.TankCapacity });
    }

    // ---- mining

    private GhostReply StartMining(GhostRequest r)
    {
        var module = World.Module(Id(r, "module_id") ?? World.Modules.FirstOrDefault(x => x.Group == "Extractor")?.ModuleId ?? -1);
        if (module == null) return Refuse("unknown_module", "no such module");
        if (!World.Power || !module.Online) return Refuse("offline", "the module is offline");
        var ball = Id(r, "ball_id", "target_id", "object_id");
        var rock = World.Rocks.FirstOrDefault(x => x.BallId == ball);
        if (rock == null && World.Ships.All(s => s.BallId != ball)) return Refuse("unknown_object", "no such object");
        if (rock == null) return Refuse("not_mineable", "that object cannot be mined");
        if (World.BeamFiring) return Refuse("already_firing", "the beam is already firing");
        if (World.MiningCooldownUntil is { } cd && time.GetUtcNow() < cd) return Refuse("cooldown", $"No fitted module can mine right now: module {module.ModuleId} cooldown");
        World.BeamModuleId = module.ModuleId;
        World.BeamTargetBallId = rock.BallId;
        var failure = World.BeamFailQueue.Count > 0 ? World.BeamFailQueue.Dequeue() : World.BeamFailFor?.Invoke(rock);
        if (failure == null && (module.ChargeTypeId == null || module.ChargeQuantity <= 0)) failure = "NoCharges";
        if (failure != null)
        {
            beamSeq++;
            World.BeamFailures.Add((beamSeq, failure));
            Emit("beam_failed", JsonSerializer.SerializeToElement(new JsonObject { ["module_id"] = WriteId(module.ModuleId), ["reason"] = failure, ["seq"] = beamSeq }), time.GetUtcNow());
            return Ok(new JsonObject { ["firing"] = false, ["module_id"] = WriteId(module.ModuleId) });
        }
        World.BeamFiring = true;
        World.BeamStopping = false;
        World.BeamAccumulated = 0;                                                   // a new beam starts a new chunk
        return Ok(new JsonObject { ["firing"] = true, ["module_id"] = WriteId(module.ModuleId), ["ball_id"] = WriteId(rock.BallId) });
    }

    private GhostReply StopMining()
    {
        if (!World.BeamFiring || World.BeamStopping) return Refuse("not_firing", "the beam is not firing");
        if (World.StoppingDelay <= TimeSpan.Zero)
        {
            World.BeamFiring = false;
            World.MiningCooldownUntil = time.GetUtcNow() + World.MiningCooldown;
            return Ok(new JsonObject { ["issued"] = true, ["module_id"] = WriteId(World.BeamModuleId ?? 0), ["stopped"] = true, ["stopping"] = false });
        }
        World.BeamStopping = true;
        World.BeamStoppingUntil = time.GetUtcNow() + World.StoppingDelay;
        return Ok(new JsonObject { ["issued"] = true, ["module_id"] = WriteId(World.BeamModuleId ?? 0), ["stopped"] = true, ["stopping"] = true });
    }
}
