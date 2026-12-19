using System.Text;
using HBRAK.Frontier.Automation.Config;

namespace HBRAK.Frontier.Tests.Support;

public static class ConfigKit
{
    /// <summary>The exact file spec 08 says to ship (minus the restart comment, which the shipped file must add at the top).</summary>
    public const string ShippedYaml = @"version: 1
program: hbrak-frontier
ghost_exe: 'C:\CCP\EVE Frontier\stillness\bin64\ghostprotocol.exe'

# Upkeep: what to keep in stock in every tier from from_tier on (no from_tier = always).
# What each tier adds is in config/tiers/*.yaml. Production starts below minimum and continues to target.
# Listing an item here is approval to consume materials for it, down to the reserves below.
upkeep:
  - id: fuel
    item: D-Fuel               # exact in-game name, or a type id
    measure: tank_and_cargo    # or: cargo
    minimum: 1000              # C6: was 200; a cast costs 60 kg, parking about 30 kg per hour
    target: 2500               # C6: was 1000; the Wilderness tank alone holds 1998
    priority: 1                # 1 = most important
  - id: lenses
    item: M-Lens
    minimum: 1
    target: 2
    priority: 5
    from_tier: ore-and-fuel

reserves: []                   # e.g.  - { item: Oxidiser, keep: 20 }

mining:
  mode: approved               # places listed below, or a yes to the question ""Mine <ore> at <rock>?"" (that session only)
  # mode: rules                # C6: the app chooses rocks itself, within the rules
  # rules: { max_distance_m: 500000, max_trip_fuel_kg: 150, no_threats: true }
  max_beam_seconds: 120
  cargo_margin_m3: 1.0
  min_lens_health: 0.1
  places: []

travel:
  allow_cast: false
  min_arrival_chance: 0.95
  fuel_safety_factor: 1.25
  max_local_flight_m: 15000    # C6: was 100000. fly_to makes 78 m/s and ends after 15 minutes
  max_leap_m: 200000           # C6
  hop_above_m: 100000          # C6: beyond this cast, if the ship can
  allow_hop: true              # C6: casts to open space in this system; allow_cast is for sites
  home: null                   # { solar_system_id: 30000001, site_id: ""..."" }
  retreat_position: null       # C6: no longer used, still accepted

safety:
  fuel_reserve_kg: 100
  fuel_reserve_minutes: 60
  refuel_below_kg: 300
  min_hull_fraction: 0.7
  min_capacitor_fraction: 0.35
  max_session_minutes: 240
  auto_retreat: true           # leap away when attacked or targeted; T takes over at any time
  take_over_seconds: 0         # C6: was 10. Wait before the escape; each second under fire costs about 1 % hull and 25 K
  heat_limit_k: 470            # C6: go to shade at this hull temperature ...
  heat_resume_k: 400           # C6: ... and work again below this one
  threat_clearance_m: 50000    # C6: distance kept from places where the ship was attacked

approvals:
  signed_ship_operations: true    # refuel and module switches (the client may sign these on chain)
  power_ship: true                # main power on and off
  respawn_wilderness: true        # C6: after a death wake up in the Wilderness by itself

production:
  min_yield_ratio: 0.5            # refuse a job that would give less than half the normal output
";

    public const string Upkeep = "upkeep:\n  - id: fuel\n    item: D-Fuel\n    minimum: 200\n    target: 1000\n    priority: 1\n";

    public static string Tier(string id, bool last, string? milestone = null, string? extra = null, string? keep = "keep:\n  - { check: powered }\n") =>
        "version: 1\n" + $"id: {id}\ntitle: Tier {id}\nenter: []\nstock: []\nblueprints: {{}}\nlimits: {{ recipes: all, ores: all, places: all }}\n" +
        (milestone ?? (last ? "" : "milestone:\n  - { check: powered }\n")) + (keep ?? "") + (extra ?? "") + "help: do the thing\n";

    /// <summary>Writes automation.yaml and tier files into a fresh folder and loads it.</summary>
    public static ConfigResult Load(TempDir dir, string yaml, params (string File, string Content)[] tiers)
    {
        var tierFolder = Path.Combine(dir.Path, "tiers");
        Directory.CreateDirectory(tierFolder);
        if (tiers.Length == 0) tiers = new[] { ("01-first.yaml", Tier("first", last: true)) };
        foreach (var (file, content) in tiers) File.WriteAllText(Path.Combine(tierFolder, file), content, new UTF8Encoding(false));
        var path = Path.Combine(dir.Path, "automation.yaml");
        File.WriteAllText(path, yaml, new UTF8Encoding(false));
        return ConfigLoader.Load(path);
    }

    public static (string File, string Content)[] ShippedLikeTiers() => new[]
    {
        ("01-power-up.yaml", Tier("power-up", last: false)),
        ("04-ore-and-fuel.yaml", Tier("ore-and-fuel", last: true))
    };
}
