using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Testing;

/// <summary>
/// M1 change C7 (spec 06). Heat, flight, the Leap, floating chunks, cooldown, lagging cargo, hops with the stale arrival, installing with pending, NPC attacks and the respawn.
/// Reply shapes follow data/playtest/session1.jsonl; replies marked "shape unverified" were never seen live. No names or ids from that file are copied.
/// Physics are simple: straight lines at 78 m/s (fly_to) or 1.5-2.5 km/s (Leap).
/// </summary>
public sealed partial class FakeGhost
{
    private Vec3 leapDir = new(1, 0, 0);
    private Vec3 flyDir = new(1, 0, 0);
    private DateTimeOffset flyStartedAt;
    private long nextChunkBall = 9223372036830000000L;

    private static JsonArray Arr(Vec3 v) => new(v.X, v.Y, v.Z);
    private static Vec3 Plus(Vec3 a, Vec3 d, double k) => new(a.X + d.X * k, a.Y + d.Y * k, a.Z + d.Z * k);

    // ---------------------------------------------------------------- time

    private void LiveSync(DateTimeOffset from, DateTimeOffset now)
    {
        if (now <= from) return;
        var t = from;
        while (t < now)
        {
            var step = Math.Min(0.25, (now - t).TotalSeconds);
            Step(t, step);
            t += TimeSpan.FromSeconds(step);
        }
        foreach (var p in World.PendingCargo.Where(p => p.At <= now).ToList())
        {
            World.AddCargo(p.TypeId, p.Name, p.Quantity, p.Unit);
            World.PendingCargo.Remove(p);
        }
        foreach (var p in World.PendingModules.Where(p => p.At <= now).ToList())
        {
            if (p.Module.Name == "Anchor") p.Module.Online = World.Power;       // an Anchor comes online by itself
            World.Modules.Add(p.Module);
            World.PendingModules.Remove(p);
        }
        if (World.CastCommittedAt is { } committed && !World.CastLanded && !World.CastNeverLands && now >= committed + TimeSpan.FromSeconds(6) && World.Plotted is { } target)
        {
            var index = World.CastsCommitted - 1;
            var short_ = index >= 0 && index < World.CastShortFractions.Count ? World.CastShortFractions[index] : 0.0;
            var origin = castFrom;
            World.ShipPosition = new Vec3(origin.X + (target.X - origin.X) * (1 - short_), origin.Y + (target.Y - origin.Y) * (1 - short_), origin.Z + (target.Z - origin.Z) * (1 - short_));
            World.SettleUntil = committed + TimeSpan.FromSeconds(6 + 20);
            World.CastLanded = true;
            World.PreviousArrival = World.CastArrivalChance;
            World.Plotted = null;
            World.InSun = false;
            Emit("cast_arrived", JsonSerializer.SerializeToElement(new JsonObject { ["outcome"] = "arrived" }), committed + TimeSpan.FromSeconds(6));
        }
        if (World.HullDamage >= World.HullHp && World.RespawnPhase == null)
        {
            World.RespawnPhase = "death_screen";
            Emit("ship_lost", JsonSerializer.SerializeToElement(new JsonObject()), now);
            Emit("death_screen", JsonSerializer.SerializeToElement(new JsonObject()), now);
        }
        if (World.RespawnPhase == "respawning" && respawnDoneAt is { } done && now >= done)
        {
            World.RespawnPhase = null;
            World.HullDamage = 0;
            World.InternalK = 291.6;
            World.ShipPosition = new Vec3(0, 0, 0);
            foreach (var n in World.Npcs) n.Attacking = false;
            respawnDoneAt = null;
        }
    }

    private DateTimeOffset? respawnDoneAt;
    private Vec3 castFrom;

    private double LeapSpeedAt(DateTimeOffset at)
    {
        var e = (at - World.LeapStartedAt).TotalSeconds;
        return World.LeapBlocked ? Math.Min(5, Math.Max(0, e)) : e <= 0 ? 0 : e <= 4 ? 1500 * (e / 4) : e <= 15 ? 1500 + 1000 * ((e - 4) / 11) : 2500;
    }

    private double CoastSpeedAt(DateTimeOffset at) =>
        World.LeapReleasedAt is { } rel ? (World.CoastFromSpeed * Math.Exp(-(at - rel).TotalSeconds / 3.6) is var v && v >= 5 ? v : 0) : 0;   // live: coasts 7-11 km after the release (2.5 km/s x 3.6 s = 9 km), under 100 m/s within 12 s

    private void Step(DateTimeOffset t0, double dt)
    {
        var mid = t0 + TimeSpan.FromSeconds(dt / 2);
        var end = t0 + TimeSpan.FromSeconds(dt);
        if (World.LeapActive || World.LeapReleasedAt != null)
        {
            var viaMid = World.LeapActive ? LeapSpeedAt(mid) : CoastSpeedAt(mid);
            World.Speed = World.LeapActive ? LeapSpeedAt(end) : CoastSpeedAt(end);                 // the speed the ship has at the end of the step
            World.ShipPosition = Plus(World.ShipPosition, leapDir, viaMid * dt);
            if (!World.LeapActive && World.Speed <= 0) World.LeapReleasedAt = null;
        }
        else if (World.Flying && World.FlyTarget is { } target)
        {
            var remaining = World.Distance(World.ShipPosition, target) - World.FlyGap;
            if (remaining <= 0 || (mid - flyStartedAt).TotalSeconds > 900)
            {
                World.Flying = false;
                World.LastFlyEnd = remaining <= 0 ? "arrived" : "timeout";
                World.Speed = 0;
            }
            else
            {
                flyDir = World.UnitToward(World.ShipPosition, target);
                var travel = Math.Min(World.MaxSpeed * dt, remaining);
                World.ShipPosition = Plus(World.ShipPosition, flyDir, travel);
                World.Speed = World.MaxSpeed;
                if (travel >= remaining - 1e-9) { World.Flying = false; World.LastFlyEnd = "arrived"; World.Speed = 0; }
            }
        }
        else World.Speed = 0;

        var k = World.InSun ? World.SunKPerSecond : -World.ShadeKPerSecond;
        foreach (var npc in World.Npcs.Where(n => n.Attacking))
        {
            if (World.Distance(World.ShipPosition, npc.Position) > World.AttackRangeM) { npc.Attacking = false; continue; }
            World.HullDamage = Math.Min(World.HullHp, World.HullDamage + World.HullHp * World.AttackHullFractionPerSecond * dt);
            k += World.AttackKelvinPerSecond;
        }
        World.InternalK = Math.Max(3, World.InternalK + k * dt);
    }

    // ---------------------------------------------------------------- cargo delivery

    private long AddDelivered(int type, string name, double qty, MaterialUnit unit)
    {
        if (World.CargoLag > TimeSpan.Zero)
        {
            World.TypeNames[type] = name;
            World.PendingCargo.Add((time.GetUtcNow() + World.CargoLag, type, name, qty, unit));
            return World.NewItemId();
        }
        return World.AddCargo(type, name, qty, unit).ItemId;
    }

    private void MineDeliver(FakeRock rock, double amount, DateTimeOffset at)
    {
        if (!World.ChunksFloat) { AddDelivered(rock.OreTypeId, rock.OreName, amount, MaterialUnit.Units); return; }
        World.TypeNames[rock.OreTypeId] = rock.OreName;
        World.Chunks.Add(new FakeChunk { BallId = nextChunkBall++, TypeId = rock.OreTypeId, Name = rock.OreName, Quantity = amount, GroupName = rock.ChunkGroup, CategoryId = rock.ChunkCategory, Distance = 300 + 40 * (World.Chunks.Count % 8) });
    }

    // ---------------------------------------------------------------- commands

    private JsonNode ShipStateJson()
    {
        var o = SampleNode("get_ship_state").AsObject();
        o["position"] = Arr(World.ShipPosition);
        o["velocity"] = Arr(Plus(new Vec3(0, 0, 0), World.Flying ? flyDir : World.LeapActive || World.LeapReleasedAt != null ? leapDir : World.Heading, World.Speed));
        o["speed"] = World.Speed;
        o["max_speed"] = World.MaxSpeed;
        o["speed_fraction"] = World.MaxSpeed > 0 ? World.Speed / World.MaxSpeed : 0.0;
        o["radius"] = World.ShipRadius;
        o["mode_name"] = World.LeapActive ? "leap" : World.Flying ? "guided" : "stop";   // shape unverified for leap
        return o;
    }

    private GhostReply ExecuteLive(GhostRequest r)
    {
        switch (r.Command)
        {
            case "get_temperature":
                return Ok(new JsonObject
                {
                    ["external"] = World.InSun ? World.ExternalSunK : World.ExternalShadeK, ["internal"] = Math.Round(World.InternalK, 1), ["overheat_at"] = World.OverheatAtK,
                    ["state"] = World.InternalK >= World.OverheatAtK ? "overheated" : World.InternalK >= 400 ? "hot" : "nominal"           // only "nominal" seen live
                });
            case "get_flight_input":
                return Ok(new JsonObject
                {
                    ["assisted_flight"] = false, ["brake"] = 0.0, ["forward"] = Arr(World.Flying ? flyDir : World.LeapActive ? leapDir : World.Heading),
                    ["guided"] = new JsonObject
                    {
                        ["blocked_by"] = null, ["detours"] = 0, ["ended_at"] = null, ["flight"] = World.Flying ? "fly_to" : null, ["last_end"] = World.LastFlyEnd,
                        ["target"] = World.Flying ? "0" : null
                    },
                    ["horizontal_strafe"] = 0.0, ["pitch"] = 0.0, ["roll"] = 0.0, ["suppressed"] = World.InputSuppressed, ["throttle"] = World.Flying ? 1.0 : 0.0, ["yaw"] = 0.0, ["vertical_strafe"] = 0.0
                });
            case "fly_to": return FlyTo(r);
            case "set_flight_input":
            {
                var v = Num(r, "vertical_strafe") ?? 0; var h = Num(r, "horizontal_strafe") ?? 0;
                World.Sticks.Add((time.GetUtcNow(), Num(r, "pitch") ?? 0, Num(r, "yaw") ?? 0, Num(r, "roll") ?? 0, Num(r, "brake") ?? 0, v, h));
                if ((v != 0 || h != 0) && World.StrafeClearsSuppression) World.InputSuppressed = false;
                return Ok(new JsonObject { ["issued"] = true });                                            // shape unverified
            }
            case "look_around":                                                                               // live shape; every direction is clear
                return Ok(new JsonObject
                {
                    ["looks"] = new JsonArray(new[] { "ahead", "behind", "left", "right", "up", "down" }.Select((n, i) => (JsonNode)new JsonObject
                    {
                        ["ahead"] = i == 0 ? 1.0 : 0.0, ["ball_id"] = null, ["direction"] = Arr(i switch { 0 => World.Heading, 1 => new Vec3(-World.Heading.X, -World.Heading.Y, -World.Heading.Z), 2 => new Vec3(0, 1, 0), 3 => new Vec3(0, -1, 0), 4 => new Vec3(0, 0, 1), _ => new Vec3(0, 0, -1) }),
                        ["distance"] = null, ["name"] = n, ["right"] = 0.0, ["type_name"] = "", ["up"] = 0.0
                    }).ToArray()),
                    ["reach"] = Num(r, "reach") ?? 6000.0, ["width"] = Num(r, "width") ?? 0.0
                });
            case "stop":
            case "clear_route":
                World.Flying = false;
                if (!World.LeapActive) World.Speed = 0;
                return Ok(new JsonObject { ["issued"] = true });
            case "activate_module": return ActivateModule(r);
            case "deactivate_module": return DeactivateModule(r);
            case "take": return Take(r);
            case "get_map_info":                                                                              // live keys; only the stars are simulated
                return Ok(new JsonObject
                {
                    ["body"] = "", ["celestials"] = new JsonArray(World.Stars.Select(st => (JsonNode)new JsonObject { ["item_id"] = st.BallId, ["kind"] = "stellar_object", ["name"] = "Test Star", ["warpable"] = false }).ToArray()),
                    ["description"] = "", ["header"] = "", ["item_id"] = 1, ["system_id"] = 30000001, ["title"] = "Test System", ["type_name"] = "Solar System"
                });
            case "list_tribe_members":
                if (World.TribeReadFails) return Fail(GhostOutcome.Unknown, "timeout", "injected failure");
                if (World.TribeMembers == null) return Refuse("npc_tribe", "your tribe is an NPC tribe and has no member list");
                return Ok(new JsonObject { ["count"] = World.TribeMembers.Count, ["members"] = new JsonArray(World.TribeMembers.Select(id => (JsonNode)new JsonObject { ["character_id"] = WriteId(id) }).ToArray()) });
            case "list_ships": return ListShips();
            case "get_direction": return GetDirection(r);
            case "get_cast_quote": return Ok(CastQuote(r, null));
            case "cast_plot": return CastPlot(r);
            case "cast_commit": return CastCommit();
            case "cast_abort":
                World.Plotted = null;
                World.CastCommittedAt = null;
                return Ok(new JsonObject { ["aborted"] = true });
            case "get_cast_status": return Ok(CastStatus());
            case "install_module":
            case "install_exterior_module": return Install(r);
            case "get_respawn_state": return RespawnState();
            case "sever_connection": return Sever();
            case "respawn_at": return RespawnAt(r);
            default: return Fail(GhostOutcome.BadRequest, "fake_unsupported", $"the fake does not simulate '{r.Command}'; use Override");
        }
    }

    // ---- flight and the Leap

    private GhostReply FlyTo(GhostRequest r)
    {
        if (!World.Power) return Refuse("ship_powered_off", "main power is off");
        if (World.MaxSpeed <= 0) return Refuse("cannot_move", "the ship has no thrust");                   // shape unverified
        Vec3 target;
        var ball = Id(r, "ball_id");
        if (ball is > 0 && World.Rocks.FirstOrDefault(x => x.BallId == ball) is { } rock) target = rock.Position ?? Plus(World.ShipPosition, World.Heading, rock.Distance);
        else if (Num(r, "x") is { } x && Num(r, "y") is { } y && Num(r, "z") is { } z) target = new Vec3(x, y, z);
        else return Fail(GhostOutcome.BadRequest, "missing_argument", "a ball_id or x, y, z is required");
        World.FlyTarget = target;
        World.FlyGap = Num(r, "distance") ?? 0;
        World.Flying = true;
        World.LastFlyEnd = null;
        flyStartedAt = time.GetUtcNow();
        flyDir = World.UnitToward(World.ShipPosition, target);
        var reply = new JsonObject { ["current_distance"] = World.Distance(World.ShipPosition, target), ["gap"] = World.FlyGap, ["issued"] = true };
        if (ball is > 0) reply["ball_id"] = WriteId(ball.Value);
        return Ok(reply);
    }

    private bool IsLeap(FakeModule m) => m.Name == "Leap" || m.ModuleId == World.LeapModuleId;

    private GhostReply ActivateModule(GhostRequest r)
    {
        var m = World.Module(Id(r, "module_id") ?? -1);
        if (m == null) return Refuse("unknown_module", "no such module");
        if (!World.Power || !m.Online) return Refuse("offline", "the module is offline");
        if (!IsLeap(m)) return Refuse("not_activatable", "that module cannot be activated");              // shape unverified
        if (!World.LeapActive)
        {
            leapDir = World.Flying ? flyDir : World.Heading;
            World.Flying = false;                                                                           // the Leap ends the fly_to
            World.LeapActive = true;
            World.LeapReleasedAt = null;
            World.LeapStartedAt = time.GetUtcNow();
        }
        return Ok(new JsonObject { ["active"] = true, ["held"] = true, ["issued"] = true, ["module_id"] = WriteId(m.ModuleId), ["pending"] = false });
    }

    private GhostReply DeactivateModule(GhostRequest r)
    {
        var m = World.Module(Id(r, "module_id") ?? -1);
        if (m == null) return Refuse("unknown_module", "no such module");
        if (!IsLeap(m) || !World.LeapActive)
            return Refuse("not_active", $"No fitted module can be stopped right now: module {m.ModuleId} not active");
        World.LeapActive = false;
        World.CoastFromSpeed = World.Speed;
        World.LeapReleasedAt = time.GetUtcNow();
        return Ok(new JsonObject { ["issued"] = true, ["module_id"] = WriteId(m.ModuleId), ["pending"] = false });
    }

    // ---- chunks

    private GhostReply Take(GhostRequest r)
    {
        var ball = Id(r, "ball_id");
        var chunk = World.Chunks.FirstOrDefault(c => c.BallId == ball);
        if (chunk != null)
        {
            World.Chunks.Remove(chunk);
            World.TakenChunkIds.Add(chunk.BallId);
            AddDelivered(chunk.TypeId, chunk.Name, chunk.Quantity, chunk.Unit);
            return Ok(new JsonObject { ["ball_id"] = WriteId(chunk.BallId), ["issued"] = true, ["pending"] = false, ["type_name"] = chunk.Name });
        }
        if (World.Rocks.Any(x => x.BallId == ball)) return Refuse("not_takeable", "That object cannot be taken (for containers and wrecks use loot)");
        return Refuse("unknown_object", $"No object {ball} near your ship: use a ball_id from list_nearby");
    }

    // ---- NPC ships

    private GhostReply ListShips()
    {
        var ships = new JsonArray(World.Npcs.Select(n => (JsonNode)new JsonObject
        {
            ["attacking_me"] = n.Attacking, ["ball_id"] = WriteId(n.BallId), ["distance"] = World.Distance(World.ShipPosition, n.Position), ["iff"] = null, ["name"] = "Test Raider",
            ["npc"] = true, ["owner_id"] = 500021, ["owner_name"] = "", ["pilot_id"] = 500021, ["pilot_name"] = "", ["resolved"] = true, ["speed"] = 0.0, ["targeting_me"] = n.Targeting,
            ["type_name"] = "Raider"
        }).ToArray());
        foreach (var o in World.OtherShips.Where(x => x.VisibleWithinM is not { } v || World.Distance(World.ShipPosition, x.Position) <= v))
            ships.Add(new JsonObject
            {
                ["attacking_me"] = o.Attacking, ["ball_id"] = WriteId(o.BallId), ["distance"] = World.Distance(World.ShipPosition, o.Position), ["iff"] = null, ["name"] = "",
                ["npc"] = o.Npc, ["owner_id"] = o.Npc ? 500021 : 1000442, ["owner_name"] = "", ["pilot_id"] = o.PilotId is { } pid ? WriteId(pid) : null, ["pilot_name"] = "", ["resolved"] = true,
                ["speed"] = 0.0, ["targeting_me"] = o.Targeting, ["type_name"] = o.TypeName
            });
        return Ok(new JsonObject { ["count"] = ships.Count, ["ships"] = ships, ["untrusted"] = new JsonArray(ships.Select((_, i) => (JsonNode)$"/ships/{i}/name").ToArray()) });
    }

    private GhostReply GetDirection(GhostRequest r)
    {
        var ball = Id(r, "ball_id");
        Vec3? at = null;
        var npc = World.Npcs.FirstOrDefault(n => n.BallId == ball);
        if (npc != null) at = npc.Position;
        else if (ball is { } sid && World.Sites.TryGetValue(sid, out var sp)) at = sp;
        else if (World.Stars.Any(st => st.BallId == ball)) at = World.Stars.First(st => st.BallId == ball).At;
        else if (World.OtherShips.FirstOrDefault(x => x.BallId == ball) is { } os) at = os.Position;
        else if (World.Rocks.FirstOrDefault(x => x.BallId == ball) is { } rock) at = rock.Position ?? Plus(World.ShipPosition, World.Heading, rock.Distance + World.ShipRadius);
        if (at == null) return Refuse("unknown_object", $"No object {ball} near your ship");
        var d = World.UnitToward(World.ShipPosition, at.Value);
        var dist = World.Distance(World.ShipPosition, at.Value);
        return Ok(new JsonObject
        {
            ["ahead"] = 1.0, ["angle_off_nose"] = 0.0, ["ball_id"] = WriteId(ball!.Value), ["centre_distance"] = dist, ["direction"] = Arr(d),
            ["distance"] = Math.Max(0, dist - World.ShipRadius), ["right"] = 0.0, ["up"] = 0.0
        });
    }

    /// <summary>An NPC ship starts shooting: <c>attacked_by</c> and <c>locked_by</c> events, and from then on hull and temperature fall (see FakeWorld).</summary>
    public void StartAttack(FakeNpc npc)
    {
        lock (gate)
        {
            Sync();
            npc.Attacking = true;
            npc.Targeting = true;
            var now = time.GetUtcNow();
            Emit("locked_by", JsonSerializer.SerializeToElement(new JsonObject { ["ball_id"] = WriteId(npc.BallId) }), now);
            Emit("attacked_by", JsonSerializer.SerializeToElement(new JsonObject { ["ball_id"] = WriteId(npc.BallId), ["npc"] = true }), now);   // shape unverified
        }
    }

    // ---- casting (hop)

    private JsonObject CastQuote(GhostRequest r, double? plottedArrival)
    {
        var target = Id(r, "target_id") ?? 0;
        var arrivalNode = target == 0 && plottedArrival == null ? null : (JsonNode)(plottedArrival ?? World.CastArrivalChance);      // null in the quote of a hop, 1.0 in the plot
        var quote = new JsonObject
        {
            ["arrival"] = arrivalNode, ["capacity_kg"] = 5000000.0, ["castable"] = World.CastEnabled, ["charge_held"] = 257.16, ["charge_need"] = 0.13, ["charge_s"] = 2.0, ["cooldown_s"] = 0.0,
            ["distance"] = Num(r, "distance") ?? 0.0, ["fuel_held_kg"] = World.Total(FakeWorld.DFuelTypeId) + World.Fuel, ["fuel_kg"] = 60.03, ["fuel_kind"] = "field", ["fuel_open_kg"] = 60.0,
            ["fuel_short"] = false, ["heat_k"] = 0.003, ["heat_limit_k"] = 800.0, ["limit"] = "charge", ["no_generator"] = false, ["over_capacity"] = false,
            ["reaches"] = new JsonObject { ["fathom"] = 321287732.45 }, ["settle_left_s"] = World.SettleUntil is { } su && time.GetUtcNow() < su ? (su - time.GetUtcNow()).TotalSeconds : World.SettleLeftSeconds, ["temperature_k"] = World.InternalK, ["transit_s"] = 3.0, ["walled"] = false
        };
        if (!World.CastEnabled) quote["why_not"] = "no cast module online";
        if (target != 0) quote["target_id"] = WriteId(target);
        return quote;
    }

    private GhostReply CastPlot(GhostRequest r)
    {
        if (!World.CastEnabled) return Refuse("cannot_cast", "no cast module online");                    // shape unverified
        var distance = Num(r, "distance") ?? 0;
        var site = Id(r, "target_id") ?? 0;
        World.Plotted = site != 0 && World.Sites.TryGetValue(site, out var sitePos) ? sitePos : Num(r, "x") is { } x && Num(r, "y") is { } y && Num(r, "z") is { } z ? new Vec3(x, y, z) : Plus(World.ShipPosition, World.Heading, distance);
        World.PlotDistance = distance;
        World.PlottedAt = time.GetUtcNow();
        World.CastCommittedAt = null;
        World.CastLanded = false;
        var dir = World.UnitToward(World.ShipPosition, World.Plotted.Value);
        return Ok(new JsonObject
        {
            ["aligning"] = true, ["hop"] = new JsonObject { ["direction"] = Arr(dir), ["distance"] = distance },
            ["plot"] = new JsonObject { ["circle_rad"] = 0.24, ["direction"] = Arr(dir), ["quote"] = CastQuote(r, World.CastArrivalChance), ["turns_ship"] = true },
            ["plotted"] = true, ["target_id"] = 0
        });
    }

    private bool Aligned() => World.Plotted != null && !World.PlotNeverAligns && World.PlottedAt is { } p && time.GetUtcNow() >= p + World.PlotAlignTime;

    private GhostReply CastCommit()
    {
        if (World.Plotted == null) return Refuse("not_plotted", "nothing is plotted");                      // shape unverified
        if (!Aligned()) return Refuse("not_aligned", "the ship is not aligned yet");                        // shape unverified
        var now = time.GetUtcNow();
        if (World.SettleUntil is { } settle && now < settle)
            return Refuse("refused", $"Recharging: {Math.Ceiling((settle - now).TotalSeconds)} s", new JsonObject { ["game_reason"] = "RefuseSettling" });   // nothing was committed
        World.CastCommittedAt = now;
        World.CastLanded = false;
        World.CastsCommitted++;
        castFrom = World.ShipPosition;
        return Ok(new JsonObject { ["charge_s"] = 2.0, ["committed"] = true, ["static_id"] = null });
    }

    /// <summary>The trap of the hop: for the first second after a commit (and always with <see cref="FakeWorld.CastStatusStale"/>) arrival and phase still show the PREVIOUS cast.</summary>
    private JsonNode CastStatus()
    {
        var now = time.GetUtcNow();
        JsonNode? phase;
        var arrival = (JsonNode)new JsonObject { ["outcome"] = "arrived", ["chance"] = World.PreviousArrival };                            // shape unverified
        var previous = new JsonObject { ["name"] = "landing", ["left_s"] = 0.0 };
        if (World.CastCommittedAt is not { } committed || World.CastStatusStale || now < committed + TimeSpan.FromSeconds(1)) phase = World.HasPreviousCast ? previous : null;
        else
        {
            var e = (now - committed).TotalSeconds;
            phase = e < 2 ? new JsonObject { ["name"] = "charge", ["left_s"] = 2 - e } : e < 3 ? new JsonObject { ["name"] = "formation", ["left_s"] = 3 - e }
                : e < 6 ? new JsonObject { ["name"] = "transit", ["left_s"] = 6 - e } : new JsonObject { ["name"] = "landing", ["left_s"] = 0.0 };
        }
        JsonNode? plot = null;
        if (World.Plotted != null)
            plot = new JsonObject { ["aligned"] = Aligned(), ["quote"] = CastQuote(new GhostRequest("get_cast_quote", new JsonObject(), TimeSpan.Zero), World.CastArrivalChance) };
        return new JsonObject
        {
            ["arrival"] = phase == null ? null : arrival, ["charging"] = phase is JsonObject po && (string?)po["name"] == "charge" && World.CastCommittedAt != null && !World.CastStatusStale,
            ["phase"] = phase, ["plot"] = plot, ["plotted"] = World.Plotted != null, ["static"] = null
        };
    }

    // ---- installing

    private GhostReply Install(GhostRequest r)
    {
        var item = Id(r, "item_id");
        var stack = World.Cargo.FirstOrDefault(s => s.ItemId == item);
        if (stack == null) return Refuse("unknown_item", "no such item aboard");                            // shape unverified
        World.TakeCargo(stack.TypeId, 1);
        var module = new FakeModule { ModuleId = World.NewItemId(), TypeId = stack.TypeId, Name = stack.Name, Group = "Module", HasPowerSwitch = true, Online = false };
        if (World.InstallDelay <= TimeSpan.Zero)
        {
            if (module.Name == "Anchor") module.Online = World.Power;
            World.Modules.Add(module);
            return Ok(new JsonObject { ["fitted"] = true, ["issued"] = true, ["item_id"] = WriteId(item!.Value) });
        }
        World.PendingModules.Add((time.GetUtcNow() + World.InstallDelay, module));
        return Ok(new JsonObject { ["fitted"] = false, ["issued"] = true, ["item_id"] = WriteId(item!.Value), ["pending"] = true });      // shape unverified
    }

    // ---- death and respawn

    private GhostReply RespawnState()
    {
        if (World.RespawnPhase == null) return Ok(new JsonObject { ["death"] = null, ["locations"] = null, ["phase"] = null });                // shape unverified
        JsonNode? locations = World.RespawnPhase == "choosing_location"
            ? new JsonArray(new JsonObject { ["spawn_index"] = 0, ["name"] = "Wilderness", ["methods"] = new JsonArray(new JsonObject { ["method_index"] = 0, ["name"] = "Clone" }) })    // shape unverified
            : null;
        return Ok(new JsonObject
        {
            ["death"] = new JsonObject { ["cause"] = "Raider", ["died_at"] = time.GetUtcNow().ToString("dd-MM-yyyy HH:mm:ss"), ["solar_system_name"] = "Test System", ["title"] = "Vessel Lost" },
            ["locations"] = locations, ["phase"] = World.RespawnPhase
        });
    }

    private GhostReply Sever()
    {
        if (World.RespawnPhase != "death_screen") return Refuse("not_dead", "the ship is not lost");                   // shape unverified
        World.RespawnPhase = "choosing_location";
        Emit("respawn_map", JsonSerializer.SerializeToElement(new JsonObject()), time.GetUtcNow());
        return Ok(new JsonObject { ["issued"] = true });
    }

    private GhostReply RespawnAt(GhostRequest r)
    {
        if (World.RespawnPhase != "choosing_location") return Refuse("not_choosing", "no respawn is being chosen");        // shape unverified
        if (Id(r, "spawn_index") is not { } spawn || Id(r, "method_index") is not { } method || spawn < 0 || method < 0)
            return Fail(GhostOutcome.BadRequest, "missing_argument", "spawn_index and method_index are required");
        World.RespawnSpawnIndex = (int)spawn;
        World.RespawnPhase = "respawning";
        respawnDoneAt = time.GetUtcNow() + TimeSpan.FromSeconds(5);
        ScheduleTick(respawnDoneAt.Value);
        return Ok(new JsonObject { ["issued"] = true });
    }
}
