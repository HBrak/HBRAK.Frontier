namespace HBRAK.Frontier.Domain;

public enum MaterialUnit { Units, Kg }
public enum RecipeKind { Refine, Print }
public enum FacilityJobState { Running, Ready, Discontinuing, Completing, Paused, Unknown }
public readonly record struct Vec3(double X, double Y, double Z);

// ---- World ----
public sealed record ShipState(long ShipItemId, int SolarSystemId, bool InSpace, bool Berthed, Vec3? Position, double? MaxSpeed, double? Speed, string? WarpPhase)
{ public double? RadiusM { get; init; } }                                             // C1: get_ship_state.radius
public sealed record HeatState(double InternalK, double ExternalK, double OverheatAtK);   // C1
public sealed record Vitals(double? Fuel, double? FuelCapacity, double FuelOffline, double? FuelBurnPerMinute, double? HullHp, double? HullDamage,
    double? Capacitor, double? CapacitorCapacity, bool WarpScrambled, bool InStartCloud, bool Warping, bool Docked);
public sealed record CargoStack(long ItemId, int TypeId, string Name, double Quantity, MaterialUnit Unit, double Volume, bool IsFuel, long ContainerId);
public sealed record CargoContainer(long ContainerId, double Capacity, double Used, double Free, bool Dedicated);
public sealed record LoadedCharge(int TypeId, double? Health);
public sealed record ModuleState(long ModuleId, int TypeId, string Name, string Group, bool Online, bool Active, bool HasPowerSwitch, LoadedCharge? Charge, string? OfflineReason)
{ public ModulePlacement? Placement { get; init; } }   // C9: where the module sits (read from the game when known)

public sealed record ModulePlacement(string? Facing, int? Level, double? X, double? Y, long? SectionId);   // C9: all null = not read
public sealed record SectionState(long SectionId, int TypeId, string TypeName, bool Root, int FreeConnectors, double? LoadT, double? LimitT);
public enum AssetStatus { Confirmed, Unverified, Missing }                             // C1
// An assembly the user is not aboard (for example the base), as last seen while aboard. Role: "ship", "base", ... Kept in data/assets.json (22).
public sealed record RememberedAssembly(string Role, long ShipItemId, int SolarSystemId, Vec3? Position, IReadOnlyList<ModuleState> Modules, IReadOnlyList<SectionState> Sections,
    IReadOnlyList<CargoStack> Cargo, DateTimeOffset SeenAt)
{ public AssetStatus Status { get; init; } = AssetStatus.Unverified; public DateTimeOffset? VerifiedAt { get; init; }
  /// <summary>The base the app works from: the first one, until the user chooses another.</summary>
  public bool Home { get; init; }
  /// <summary>Module types that found no place in it: not carried there again.</summary>
  public IReadOnlyList<int> NoRoomFor { get; init; } = [];
  /// <summary>Section types the next visit leaves at the base, with the user's yes: one try for each.</summary>
  public IReadOnlyList<int> TakeOver { get; init; } = [];
  /// <summary>Where it stands when it was carried off its place (2026-12-19: a cast takes along what is right beside the ship); null = at its place.</summary>
  public Vec3? StrayAt { get; init; }
  /// <summary>The user wants it on the ship for good (2026-12-19): the next visit attaches it and leaves it there.</summary>
  public bool Join { get; init; }
  /// <summary>It is part of the ship now: only its hidden place is still used, as the home to rest at. Its sections and modules are the ship's.</summary>
  public bool Aboard { get; init; }
  /// <summary>Since when a job runs in the base's own printer; null = none.</summary>
  public DateTimeOffset? WorkingSince { get; init; }
  /// <summary>When the last job left running there is done; null = not known.</summary>
  public DateTimeOffset? ReadyAt { get; init; }
  /// <summary>One section of the ship that goes to the base with all that is in it, and the ship's Anchor with it (user, 2026-12-20); null = none.</summary>
  public long? HandOver { get; init; } }                // C1
public sealed record ThreatSpot(int SolarSystemId, Vec3 Position, int Ships, bool Npc, bool Attacked, DateTimeOffset LastSeen);       // C1: no names, no ids
public sealed record FacilityJob(long? JobId, int? RecipeId, FacilityJobState State, double? Runs, double? RunsDone, double? SecondsLeft);
public sealed record Facility(long ModuleId, string Name, bool Online, FacilityJob? Job);
public sealed record FittingStack(long ItemId, int TypeId, double Quantity);           // C1
public sealed record RecipeInput(int Index, int? TypeId, IReadOnlyList<int> QualifyingTypeIds, double PerRun, double? PerRunM3, MaterialUnit Unit)
{ public double? YouHave { get; init; } public IReadOnlyList<FittingStack>? Fitting { get; init; } }   // C1: Fitting null = not read; empty = nothing aboard is good enough
public sealed record RecipeOutput(int TypeId, double PerRun, MaterialUnit Unit);
public sealed record Recipe(int RecipeId, string Name, RecipeKind Kind, double RunSeconds, int MaxRuns, IReadOnlyList<long> FacilityIds,
    IReadOnlyList<RecipeInput> Inputs, IReadOnlyList<RecipeOutput> Outputs);
// Everything except OtherAssemblies describes the assembly the pilot is aboard; AssemblyRole says which one it is (always "ship" in M1).
public sealed record WorldSnapshot(DateTimeOffset TakenAt, string AssemblyRole, bool ShipPowered, ShipState Ship, Vitals Vitals, IReadOnlyList<CargoStack> Cargo,
    IReadOnlyList<CargoContainer> Containers, IReadOnlyList<ModuleState> Modules, IReadOnlyList<Facility> Facilities, IReadOnlyList<Recipe> Recipes,
    IReadOnlyList<SectionState> Sections, IReadOnlyList<RememberedAssembly> OtherAssemblies, bool? CanCast,
    IReadOnlyDictionary<int, string> TypeNames, IReadOnlyDictionary<int, double> VolumePerUnit /* m3 per unit or kg */, IReadOnlyList<string> Warnings)
{ public HeatState? Heat { get; init; } public bool? CanLeap { get; init; } public IReadOnlyList<ThreatSpot> Threats { get; init; } = []; }   // C1; CanLeap null = power off

// ---- Configuration ----
public enum StockMeasure { Cargo, TankAndCargo }
public sealed record GoalConfig(string Id, string Item /* exact type name or type id */, StockMeasure Measure, double Minimum, double Target, int Priority);
public sealed record ReserveConfig(string Item, double Keep);
public sealed record UpkeepConfig(GoalConfig Goal, string? FromTier /* null = always */);
public sealed record MiningPlace(string Id, int SolarSystemId, long? SiteId, Vec3? Position, double RadiusM, IReadOnlyList<string> Ores, double MaxUnitsPerTrip);
public enum PlaceMode { Approved, Rules }                                            // C1: Rules is now accepted (10, rule 4)
public sealed record PlaceRules(double? MaxDistanceM /* null = no fixed limit: the rings decide (23) */, double MaxTripFuelKg, bool NoThreats);
public sealed record MiningConfig(PlaceMode Mode, PlaceRules? Rules, double MaxBeamSeconds, double CargoMarginM3, double MinLensHealth, IReadOnlyList<MiningPlace> Places)
{ public IReadOnlyList<AvoidArea> Avoid { get; init; } = []; }                       // 23: places the app never goes to
public sealed record AvoidArea(int? SolarSystemId, Vec3? Position, double RadiusM, long? SiteId);   // 23: a circle, or one site
public sealed record TravelConfig(bool AllowCast, double MinArrivalChance, double FuelSafetyFactor, double MaxLocalFlightM, long? HomeSiteId, int? HomeSolarSystemId,
    Vec3? RetreatPosition)
{ public bool AllowHop { get; init; } = true; public double MaxLeapM { get; init; } = 200_000; public double HopAboveM { get; init; } = 100_000; }   // C1
public sealed record SafetyConfig(double FuelReserveKg, double FuelReserveMinutes, double RefuelBelowKg, double MinHullFraction, double MinCapacitorFraction, double MaxSessionMinutes,
    bool AutoRetreat, double TakeOverSeconds)
{ public double HeatLimitK { get; init; } = 470; public double HeatResumeK { get; init; } = 400; public double ThreatClearanceM { get; init; } = 50_000; }   // C1
public sealed record ApprovalConfig(bool SignedShipOperations, bool PowerShip) { public bool RespawnWilderness { get; init; } = true; }   // C1
public sealed record AutomationConfig(string Program, string GhostExe, IReadOnlyList<UpkeepConfig> Upkeep, IReadOnlyList<TierConfig> Tiers, IReadOnlyList<ReserveConfig> Reserves,
    MiningConfig Mining, TravelConfig Travel, SafetyConfig Safety, ApprovalConfig Approvals, double MinYieldRatio)
{ public DiscordConfig Discord { get; init; } = new(true, null); }
/// <summary>Spec 24. QuietHours is "HH:mm-HH:mm" in local time, or null.</summary>
public sealed record DiscordConfig(bool Enabled, string? QuietHours);

// ---- Tiers and blueprints (spec 17) ----
public sealed record TierCondition(string Check, IReadOnlyDictionary<string, string> Args);
public sealed record ItemRef(string Name, int? TypeId);
public sealed record ModuleWish(ItemRef Item, int Count, IReadOnlyList<ItemRef> LinkTo, bool Online, string? Charge /* item name, "any" or null */)
{ public ItemRef? In { get; init; }   // only modules in a section of this type count, and it is fitted there
  /// <summary>Type -> count: what a machine in the base makes it from. Not empty = the ship brings the parts, the base makes and fits it.</summary>
  public IReadOnlyDictionary<int, double> Parts { get; init; } = new Dictionary<int, double>(); }
public sealed record SectionWish(ItemRef Item, int Count) { public bool ForBase { get; init; } /* type -> count, for a recipe that only a machine in the base knows */ public IReadOnlyDictionary<int, double> Parts { get; init; } = new Dictionary<int, double>(); }   // ForBase: attached to the base, not to the ship (user, 2026-12-20)
public sealed record Blueprint(string Role /* which assembly: "ship", "base" */, IReadOnlyList<ModuleWish> Modules, IReadOnlyList<SectionWish> Sections);
public sealed record TierLimits(IReadOnlySet<string>? Recipes, IReadOnlySet<string>? Ores, IReadOnlySet<string>? Places);   // null = no limit
public sealed record TierConfig(string Id, string Title, IReadOnlyList<TierCondition> Enter, IReadOnlyList<GoalConfig> Stock, IReadOnlyList<Blueprint> Blueprints, TierLimits Limits,
    IReadOnlyList<TierCondition> Milestone, IReadOnlyList<TierCondition> Keep, string Help)
{ public IReadOnlyList<ErrandWish> Errands { get; init; } = []; }                         // C1
public sealed record ErrandWish(string Name, IReadOnlyDictionary<string, string> Args, IReadOnlyList<TierCondition> DoneWhen, bool Optional);   // C1: a one-off trip (17)
public enum Truth { False, True, Unknown }
public enum NeedKind { ObtainItem, InstallModule, LinkModule, BringOnline, LoadCharge, AddSection, FoundAssembly, UserAction, Errand /* C1 */ }
public sealed record BuildNeed(string Id, string Role, NeedKind Kind, string ItemName, int? TypeId, int Count, long? TargetId, string? Blocker, string Explanation) { public ErrandWish? Errand { get; init; } public int? InSectionType { get; init; } public int? BuildSection { get; init; } /* a module type a machine in the base makes during the visit */ public int? MakeThere { get; init; } public IReadOnlyDictionary<int, double>? Wanted { get; init; } }   // C1
public sealed record ConditionResult(TierCondition Condition, Truth Truth, string Detail);
public sealed record UserRequest(string Key, string Action, IReadOnlyList<TierCondition> DoneWhen);

// ---- Plan ----
public enum GoalState { Idle, Active, Completing, Blocked }
public enum StepState { Ready, WaitingForInput, FacilityBusy, FacilityOffline, CargoFull }
public sealed record GoalStatus(string GoalId, int TypeId /* 0 = item name not known */, double Have, double InFlight, double Minimum, double Target, GoalState State, string Explanation);
public sealed record InputChoice(int InputIndex, int TypeId, double Quantity);
public sealed record PlanStep(string GoalId, int RecipeId, string RecipeName, double Runs, int StartableRuns, long? FacilityId, IReadOnlyList<InputChoice> Inputs,
    IReadOnlyList<RecipeOutput> ExpectedOutputs /* totals for Runs */, StepState State, bool Confirmed, string Explanation);
public sealed record Acquisition(string GoalId, int TypeId, double Quantity, MaterialUnit Unit, bool SourceKnown, string Explanation);
public sealed record SurplusStack(int TypeId, double Quantity, MaterialUnit Unit, double? Volume);   // in cargo, not needed by any goal, step or reserve
public sealed record Plan(IReadOnlyList<GoalStatus> Goals, IReadOnlyList<PlanStep> Steps, IReadOnlyList<Acquisition> Acquisitions, double WasteKg,
    IReadOnlyList<SurplusStack> Surplus, IReadOnlyList<string> Problems);
