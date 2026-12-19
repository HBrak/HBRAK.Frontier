using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Testing;

// M1 change C7 (spec 06): state for heat, flight, the Leap, floating chunks, hops, attacks and the respawn. Shapes come from data/playtest/session1.jsonl (no names or ids are copied).

/// <summary>A floating chunk of mined ore: it has to be taken with <c>take</c> before it is in the cargo.</summary>
public sealed class FakeChunk
{
    public long BallId { get; set; }
    public int TypeId { get; set; }
    public string Name { get; set; } = "";
    public double Quantity { get; set; }
    public MaterialUnit Unit { get; set; } = MaterialUnit.Units;
    // live (session 1): group ends in Regoliths, category 25, owner 1; Debris pieces: group Salvage, category 17
    public string GroupName { get; set; } = "Carbonaceous Regoliths";
    public int CategoryId { get; set; } = 25;
    public long OwnerId { get; set; } = 1;
    public double Distance { get; set; } = 500;
}

/// <summary>Any other object in list_nearby (a Spawn Container is category 11, group "Spawn Container", owner 1000442).</summary>
public sealed class FakeObject
{
    public long BallId { get; set; }
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Name { get; set; } = "";
    public int TypeId { get; set; }
    public string TypeName { get; set; } = "";
    public long OwnerId { get; set; }
    public double Distance { get; set; }
}

/// <summary>An NPC ship. While <see cref="Attacking"/> it costs the hull about 1 % per second and the temperature 25 K per second, until the ship is more than 20 km away.</summary>
public sealed class FakeNpc
{
    public long BallId { get; set; }
    public Vec3 Position { get; set; }
    public bool Attacking { get; set; }
    public bool Targeting { get; set; }
}

/// <summary>Any ship in list_ships: an NPC (npc true, a type name), a pilot (PilotId set), or an empty ship or wreck (no pilot). Live rows: an empty ship is npc false with pilot_id null.</summary>
public sealed class FakeOtherShip
{
    public long BallId { get; set; }
    public Vec3 Position { get; set; }
    public bool Npc { get; set; }
    public long? PilotId { get; set; }
    public string TypeName { get; set; } = "Raider";
    public bool Attacking { get; set; }
    public bool Targeting { get; set; }
    /// <summary>Only listed when the ship is within this distance (a field showed none of the 8 player ships that stood in it, from outside).</summary>
    public double? VisibleWithinM { get; set; }
}

public sealed partial class FakeWorld
{
    /// <summary>Other ships in list_ships (and get_direction); distance is from the ship's current position.</summary>
    public List<FakeOtherShip> OtherShips { get; } = new();
    /// <summary>Pilot ids in list_tribe_members; null = an NPC tribe (the read is refused with npc_tribe).</summary>
    public HashSet<long>? TribeMembers { get; set; } = new();
    /// <summary>list_tribe_members fails (an unknown outcome) while true.</summary>
    public bool TribeReadFails { get; set; }

    public FakeOtherShip AddShip(Vec3 at, bool npc = false, long? pilot = null, string type = "Raider", bool attacking = false, bool targeting = false)
    {
        var s = new FakeOtherShip { BallId = 9223372036810000000L + OtherShips.Count + 1, Position = at, Npc = npc, PilotId = pilot, TypeName = type, Attacking = attacking, Targeting = targeting };
        OtherShips.Add(s);
        return s;
    }

    /// <summary>Distance of a rock from the ship now: from its absolute position when it has one, else the fixed number.</summary>
    public double DistanceOf(FakeRock rock) => rock.Position is { } p ? Math.Max(0, Distance(ShipPosition, p)) : rock.Distance;

    // ---- heat (get_temperature): +3.5 K/s in sun, -3 K/s in shade; outside 462-471 K in sun, 3 K in shade
    public bool InSun { get; set; }
    public double InternalK { get; set; } = 291.6;
    public double OverheatAtK { get; set; } = 500;
    public double SunKPerSecond { get; set; } = 3.5;
    public double ShadeKPerSecond { get; set; } = 3.0;
    public double ExternalSunK { get; set; } = 466;
    public double ExternalShadeK { get; set; } = 3;

    // ---- ship motion
    public Vec3 ShipPosition { get; set; } = new(1000, 2000, 3000);
    public Vec3 Heading { get; set; } = new(1, 0, 0);
    public double MaxSpeed { get; set; }
    public double Speed { get; set; }
    public double ShipRadius { get; set; } = 24.06;
    public Vec3? FlyTarget { get; set; }
    public double FlyGap { get; set; }
    public bool Flying { get; set; }
    public string? LastFlyEnd { get; set; }

    // ---- the Leap: 1.5 km/s after 4 s, 2.5 km/s after 15 s; coasts down over 25 s after the release
    public bool LeapActive { get; set; }
    public bool LeapBlocked { get; set; }
    public DateTimeOffset LeapStartedAt { get; set; }
    public DateTimeOffset? LeapReleasedAt { get; set; }
    public double CoastFromSpeed { get; set; }

    // ---- chunks, cooldown, lagging cargo
    /// <summary>When true, mined ore floats as chunks that must be taken; otherwise it goes straight to the cargo.</summary>
    public bool ChunksFloat { get; set; }
    public List<FakeChunk> Chunks { get; } = new();
    public TimeSpan MiningCooldown { get; set; }
    public DateTimeOffset? MiningCooldownUntil { get; set; }
    /// <summary>list_cargo shows what arrived at least this long ago.</summary>
    public TimeSpan CargoLag { get; set; }
    public List<(DateTimeOffset At, int TypeId, string Name, double Quantity, MaterialUnit Unit)> PendingCargo { get; } = new();
    public List<long> TakenChunkIds { get; } = new();
    /// <summary>With <see cref="ChunksFloat"/> and a value above 0: the beam breaks off one whole chunk of <see cref="ChunkUnits"/> (or the per-ore value) every this many seconds of beam (live: 6-9 s). 0 = the old behaviour, one chunk per clock step.</summary>
    public double ChunkSeconds { get; set; }
    public double ChunkUnits { get; set; } = 12;
    public Dictionary<int, double> ChunkUnitsByOre { get; } = new();
    public double BeamAccumulated { get; set; }
    public List<FakeObject> Objects { get; } = new();
    /// <summary>Stars of get_map_info (celestials of kind stellar_object, item_id = ball id); get_direction answers for their ball id. Empty = no star in the map.</summary>
    public List<(long BallId, Vec3 At)> Stars { get; } = new();
    /// <summary>The next start_mining calls end in a beam_failed with these reasons (NoCharges, NotEnoughEnergy, TooHot, MiningLaserTooWeak, ...); the beam never fires.</summary>
    public Queue<string> BeamFailQueue { get; } = new();
    /// <summary>A reason for every start_mining on this rock, or null.</summary>
    public Func<FakeRock, string?>? BeamFailFor { get; set; }
    /// <summary>get_beam_state.heat.release_in_s while the beam is hot (TooHot).</summary>
    public double BeamReleaseInS { get; set; }

    // ---- casting (hop): charge 2 s, formation 1 s, transit 3 s, then landing; the status shows the previous cast for the first second
    public bool CastEnabled { get; set; } = true;
    public bool CastStatusStale { get; set; }
    /// <summary>The status of the cast before the first commit: arrived, landing, 0 s left (the stale values of the trap).</summary>
    public bool HasPreviousCast { get; set; } = true;
    public long? LeapModuleId { get; set; }
    public double PreviousArrival { get; set; } = 1.0;
    public Vec3? Plotted { get; set; }
    public double PlotDistance { get; set; }
    public DateTimeOffset? PlottedAt { get; set; }
    public TimeSpan PlotAlignTime { get; set; } = TimeSpan.FromSeconds(2);
    public bool PlotNeverAligns { get; set; }
    public double CastArrivalChance { get; set; } = 1.0;
    public DateTimeOffset? CastCommittedAt { get; set; }
    public bool CastLanded { get; set; }
    public double SettleLeftSeconds { get; set; }
    /// <summary>The next commits are refused with RefuseSettling ("Recharging: N s") until this time (set automatically for 20 s after a landing).</summary>
    public DateTimeOffset? SettleUntil { get; set; }
    /// <summary>Per cast (first, second, ...): the fraction of the distance that is NOT covered (the first live 10.8 million km cast ended 150,776 km short). Missing = 0.</summary>
    public List<double> CastShortFractions { get; } = new();
    public int CastsCommitted { get; set; }
    /// <summary>A commit is accepted but nothing ever happens (stale status, no cast_arrived event).</summary>
    public bool CastNeverLands { get; set; }
    /// <summary>Cast targets (site id -> position), for cast_plot with a target_id and get_direction.</summary>
    public Dictionary<long, Vec3> Sites { get; } = new();
    /// <summary>get_flight_input.suppressed (a broken cast can leave it true); a strafe from set_flight_input clears it when <see cref="StrafeClearsSuppression"/> is set.</summary>
    public bool InputSuppressed { get; set; }
    public bool StrafeClearsSuppression { get; set; } = true;
    public List<(DateTimeOffset At, double Pitch, double Yaw, double Roll, double Brake, double Vertical, double Horizontal)> Sticks { get; } = new();

    // ---- installing: with a delay the reply says pending and the module appears later (an Anchor comes online by itself afterwards)
    public TimeSpan InstallDelay { get; set; }
    public List<(DateTimeOffset At, FakeModule Module)> PendingModules { get; } = new();

    // ---- NPC ships
    public List<FakeNpc> Npcs { get; } = new();
    public double AttackHullFractionPerSecond { get; set; } = 0.01;
    public double AttackKelvinPerSecond { get; set; } = 25;
    public double AttackRangeM { get; set; } = 20_000;

    // ---- death and respawn (shape unverified except death_screen)
    public string? RespawnPhase { get; set; }
    public int RespawnSpawnIndex { get; set; } = -1;

    public double Distance(Vec3 a, Vec3 b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

    public Vec3 UnitToward(Vec3 from, Vec3 to)
    {
        var d = Distance(from, to);
        return d < 1e-9 ? Heading : new Vec3((to.X - from.X) / d, (to.Y - from.Y) / d, (to.Z - from.Z) / d);
    }

    public FakeNpc AddNpc(Vec3 position, bool attacking = false)
    {
        var npc = new FakeNpc { BallId = 9223372036840000000L + Npcs.Count + 1, Position = position, Attacking = attacking, Targeting = attacking };
        Npcs.Add(npc);
        return npc;
    }
}
