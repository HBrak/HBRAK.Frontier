using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;

namespace HBRAK.Frontier.Tests.Spec16;

/// <summary>The real mining job over FakeGhost with mining.mode approved: one approved place at the ship's position, power on, laser online with a lens, a roomy hold, shade, chunks that float (live: a chunk every 8 s, 12 units Bloom, 7 Bitumen).</summary>
public sealed class MiningRig : IDisposable
{
    public const int Bloom = 97947, Bitumen = 97938, Inkstone = 97937, Noble = 97949, DebrisType = 99014;
    public const string Place = "mine", Goal = "ore";

    public PilotRig Rig { get; }
    public FakeGhost Ghost => Rig.Ghost;
    public FakeWorld World => Rig.Ghost.World;
    public MiningJob Job { get; }

    public MiningRig(bool approved = true, int? system = null, bool lens = true, bool sun = false, double hold = 500)
    {
        var pos = new Vec3(1000, 2000, 3000);
        var place = new MiningPlace(Place, system ?? TestWorld.SolarSystem, null, pos, 20_000, new[] { "Bloom", "Bitumen", "Inkstone", "Noble" }, 1000);
        Rig = new PilotRig(c => c with { Mining = c.Mining with { Mode = PlaceMode.Approved, Places = approved ? new[] { place } : Array.Empty<MiningPlace>() } }, null, Goal).Ready(false, false);
        World.InSun = sun;
        World.ChunksFloat = true;
        World.ChunkSeconds = 8;
        World.ChunkUnitsByOre[Bloom] = 12;
        World.ChunkUnitsByOre[Bitumen] = 7;
        World.ChunkUnitsByOre[Inkstone] = 7;
        World.ChunkUnitsByOre[Noble] = 12;
        World.MiningCooldown = TimeSpan.FromSeconds(2);                  // live: about 2 s after stop_mining
        World.Modules.First(m => m.ModuleId == FakeWorld.LaserId).Online = true;
        if (lens) World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        SetFreeRoom(hold);
        Job = new MiningJob(Rig.Client, Rig.Builder, Rig.Pilot, Rig.Config, Rig.Store, Rig.Time, new ShipServices(Rig.Client, Rig.Config, Rig.Time), Rig.Log);
    }

    /// <summary>Makes exactly this much room in the hold (cubic metres).</summary>
    public void SetFreeRoom(double m3)
    {
        var first = true;
        foreach (var c in World.Containers.Where(c => !c.Dedicated))
        {
            c.Capacity = World.Used(c.ContainerId) + (first ? m3 : 0);
            first = false;
        }
    }

    public FakeRock AddBloomRock(double distance = 1000)
    {
        var rock = World.AddRock(Bloom, "Bloom", 1, rockTypeName: "Ingot");
        rock.Distance = distance;
        rock.TypeId = 98859;                                              // live type id of "Ingot"
        rock.ChunkGroup = "Metallic Regoliths";
        return rock;
    }

    public FakeRock AddBitumenRock(double distance = 1000)
    {
        var rock = World.AddRock(Bitumen, "Bitumen", 1, rockTypeName: "Pitch");
        rock.Distance = distance;
        rock.TypeId = 98853;                                              // live type id of "Pitch"
        return rock;
    }

    /// <summary>Debris that breaks into a piece of group Salvage every half second of beam (1.5 s of beam gives 3 pieces).</summary>
    public FakeRock AddDebris(double distance = 800, bool barren = false)
    {
        var rock = World.AddRock(DebrisType, "Debris", 1, rockTypeName: "Salvageable Debris");
        rock.Distance = distance;
        rock.TypeId = 97356;                                              // live type id of "Salvageable Debris"
        rock.GroupName = "Cuttable Container Debris";
        rock.ChunkGroup = "Salvage";
        rock.ChunkCategory = 17;
        rock.ChunkUnits = 1;
        rock.ChunkSeconds = barren ? 1e9 : 0.5;
        return rock;
    }

    public MiningOrder Order(double units, int? ore = Bloom, string place = Place, long? rock = null) => new(Goal, place, rock, ore, units);

    public Task<MiningReport> Run(double units, int? ore = Bloom, string place = Place, long? rock = null, CancellationToken ct = default) =>
        Rig.Drive(Job.RunAsync(Order(units, ore, place, rock), ct), 0.25);

    public int Count(string command) => Rig.Count(command);

    /// <summary>Cargo of the ship (all containers) as the fake holds it.</summary>
    public double Cargo(int typeId) => World.Total(typeId);

    /// <summary>The commands that change something, in order.</summary>
    public List<string> Acts() => Ghost.Calls.Select(c => c.Command).Where(c => !(c.StartsWith("get_") || c.StartsWith("list_") || c is "available_commands" or "look_around" or "show_info")).ToList();

    public void Dispose() => Rig.Dispose();
}
