using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec23;

public sealed class FeedLog : IUserFeed
{
    public List<string> Lines { get; } = new();
    public List<string> Alerts { get; } = new();
    public void Info(string text) { lock (Lines) Lines.Add(text); }
    public void Alert(string key, string text) { lock (Lines) Alerts.Add(key + ": " + text); }
    public void Status(string line) { }
}

/// <summary>Spec 23 on the fake: default config (mining.mode rules), the real pilot with the tribe roster and NPC types, the real mining job and the real search. No approval question exists anywhere.</summary>
public sealed class FreeRig : IDisposable
{
    public const int Bone = 98858, Inkstone = 97937, Ingot = 98859, Bloom = 97947, Pitch = 98853;

    public PilotRig Rig { get; }
    public FakeGhost Ghost => Rig.Ghost;
    public FakeWorld World => Rig.Ghost.World;
    public TribeRoster Tribe { get; private set; } = null!;
    public NpcTypes Types { get; private set; } = null!;
    public Pilot Pilot { get; private set; } = null!;
    public MiningJob Job { get; private set; } = null!;
    public FeedLog Feed { get; } = new();
    public Vec3 Start { get; }

    public FreeRig(Func<AutomationConfig, AutomationConfig>? configure = null)
    {
        Rig = new PilotRig(c =>
        {
            c = c with { Mining = c.Mining with { Mode = PlaceMode.Rules, Rules = new PlaceRules(null, 400, true), Places = Array.Empty<MiningPlace>() } };
            c = c with { Travel = c.Travel with { AllowCast = true, MinArrivalChance = 0.8 } };
            return configure?.Invoke(c) ?? c;
        }, null, "ore").Ready();
        Start = World.ShipPosition;
        World.ChunksFloat = true;
        World.ChunkSeconds = 8;
        World.ChunkUnitsByOre[Inkstone] = 7;
        World.ChunkUnitsByOre[Bloom] = 12;
        World.MiningCooldown = TimeSpan.FromSeconds(2);
        World.Modules.First(m => m.ModuleId == FakeWorld.LaserId).Online = true;
        World.LoadCharge(FakeWorld.LaserId, FakeWorld.ChippedLensTypeId, 1);
        foreach (var c in World.Containers.Where(c => !c.Dedicated)) c.Capacity = World.Used(c.ContainerId) + 400;
        World.Fuel = World.TankCapacity;
        Wire();
    }

    /// <summary>(Re)builds tribe, types, pilot and job, as after a restart: the files in the temp folder stay.</summary>
    public void Wire()
    {
        Tribe = new TribeRoster(Rig.Client, Rig.Time, Rig.Dir.File("tribe.json"));
        Types = new NpcTypes(Rig.Dir.File("npc-types.json"), Rig.Time);
        var scanner = new SurroundingsScanner(Rig.Client, Rig.Time, Rig.Log, Tribe, Types);
        Pilot = new Pilot(Rig.Client, Rig.Builder, Rig.Config, Rig.Time, Rig.Log, Rig.Store, scanner, Tribe, Types);
        Job = new MiningJob(Rig.Client, Rig.Builder, Pilot, Rig.Config, Rig.Store, Rig.Time, new ShipServices(Rig.Client, Rig.Config, Rig.Time), Rig.Log, null, null, Tribe, Types);
    }

    public SourceSearch Search(IAssetBook? assets = null)
    {
        var scanner = new SurroundingsScanner(Rig.Client, Rig.Time, Rig.Log, Tribe, Types);
        return new SourceSearch(Pilot, Rig.Client, Rig.Builder, scanner, Rig.Store, assets ?? new EmptyAssetBook(), Job, Rig.Config, Rig.Time, Feed, Rig.Log, Tribe, Types);
    }

    /// <summary>A rock at an absolute place, ahead of the start position.</summary>
    public FakeRock Rock(double metresAhead, int typeId, int oreType, string ore, double sideM = 0, string? typeName = null, string? chunkGroup = null)
    {
        var rock = World.AddRock(oreType, ore, 1, rockTypeName: typeName);
        rock.TypeId = typeId;
        rock.Position = new Vec3(Start.X + metresAhead, Start.Y + sideM, Start.Z);
        if (chunkGroup != null) rock.ChunkGroup = chunkGroup;
        return rock;
    }

    public Vec3 Ahead(double metres, double side = 0) => new(Start.X + metres, Start.Y + side, Start.Z);

    public async Task Prime() => await Rig.Drive(Rig.Builder.BuildAsync(default), 0.5);

    public int Count(string c) => Rig.Count(c);

    public MiningOrder Order(int? ore, double units, long? rock = null, string place = "auto-30000001-test") => new("ore", place, rock, ore, units);

    public async Task<MiningReport> Mine(int? ore, double units, long? rock = null)
    {
        await Prime();
        return await Rig.Drive(Job.RunAsync(Order(ore, units, rock), default), 0.5);
    }

    /// <summary>What the orchestrator does before a mining order: the pilot goes to the rock (looking first), then the job mines. Report is null when the pilot did not get there.</summary>
    public async Task<(TravelResult Go, MiningReport? Report)> Visit(FakeRock rock, int? ore, double units, bool mine = true)
    {
        await Prime();
        var go = await Rig.Drive(Pilot.GoAsync(rock.Position!.Value, 800, Rig.Travel("ore"), default), 0.5);
        if (!go.Arrived || !mine) return (go, null);
        return (go, await Rig.Drive(Job.RunAsync(Order(ore, units, rock.BallId), default), 0.5));
    }

    public double DistanceToShip(Vec3 p) => World.Distance(World.ShipPosition, p);

    public void Dispose() => Rig.Dispose();
}
