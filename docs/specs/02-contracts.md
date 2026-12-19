# 02 Contracts

**Purpose.** The shared types and interfaces, with no logic, so later units can be built in parallel. **Depends on:** 01.
Create the two files exactly as below. A later unit that needs a change here must report it instead of redefining a type.
Any type not listed here belongs to the unit that uses it.

**M1 change C1** (both files are built; these lines are new since the play session and carry `// C1`). New members are init-only properties with a default, not constructor parameters, so no existing constructor call breaks.
The member lists in `tests/HBRAK.Frontier.Tests/Spec02/ContractsTests.cs` must be extended.

## `src/HBRAK.Frontier.Ghost/Contracts.cs`
```csharp
namespace HBRAK.Frontier.Ghost;

public enum GhostOutcome { Ok, GameRefused, BadRequest, NoClient, AmbiguousClient, WaitTimeout, ProtocolMismatch, Unknown, Denied }
public enum CallPriority { Normal, Safety }
public enum ControlVerb { Claim, Renew, Release, Status }

// Code: the most specific code available, e.g. "ship_powered_off" or "not_in_space". RawJson: the untouched error text.
public sealed record GhostError(string Code, string Message, string RawJson);
public sealed record GhostRequest(string Command, JsonObject Arguments, TimeSpan Timeout, string? ControllerId = null, CallPriority Priority = CallPriority.Normal);
public sealed record GhostReply(GhostOutcome Outcome, JsonElement? Result, GhostError? Error, TimeSpan Elapsed);
public sealed record GhostEvent(string Name, DateTimeOffset ReceivedAt, JsonElement Payload);

public interface IGhostTransport : IAsyncDisposable
{
    Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct);
    Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct);
    Task<GhostReply> CatalogAsync(CancellationToken ct);
    IAsyncEnumerable<GhostEvent> EventsAsync(CancellationToken ct);   // also yields "$connected" and "$disconnected"
}

// Why an action is done. GoalId is the goal or blueprint-need id it serves; null for safety, travel and user actions.
public sealed record CommandIntent(IntentKind Kind, string Reason, string? GoalId = null, CallPriority Priority = CallPriority.Normal);
public enum IntentKind { Production, Mining, Travel, Build, Safety, User, Recovery }   // C1: Recovery = waking up after a death (22)

public interface IGhostClient
{
    Task<GhostReply> ReadAsync(string command, JsonObject? args, CancellationToken ct, CallPriority priority = CallPriority.Normal);
    Task<GhostReply> ActAsync(string command, JsonObject? args, CommandIntent intent, CancellationToken ct);
}
public interface ISafetyGate { bool Allows(CommandIntent intent, out string reason); }
public interface IApprovalBroker { Task<bool> AskAsync(string question, CancellationToken ct); }   // no answer = false
public interface IRunLog { void Write(string kind, JsonNode data); }                             // never throws
```

## `src/HBRAK.Frontier.Domain/Contracts.cs`
```csharp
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
{ public ModulePlacement? Placement { get; init; } }   // C9: where the module sits, null = not read
public sealed record ModulePlacement(string? Facing, int? Level, double? X, double? Y, long? SectionId);   // C9: any part may be null
public sealed record SectionState(long SectionId, int TypeId, string TypeName, bool Root, int FreeConnectors, double? LoadT, double? LimitT);
public enum AssetStatus { Confirmed, Unverified, Missing }                             // C1
// An assembly the user is not aboard (for example the base), as last seen while aboard. Role: "ship", "base", ... Kept in data/assets.json (22).
public sealed record RememberedAssembly(string Role, long ShipItemId, int SolarSystemId, Vec3? Position, IReadOnlyList<ModuleState> Modules, IReadOnlyList<SectionState> Sections,
    IReadOnlyList<CargoStack> Cargo, DateTimeOffset SeenAt)
{ public AssetStatus Status { get; init; } = AssetStatus.Unverified; public DateTimeOffset? VerifiedAt { get; init; } }                // C1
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
public sealed record PlaceRules(double MaxDistanceM, double MaxTripFuelKg, bool NoThreats);
public sealed record MiningConfig(PlaceMode Mode, PlaceRules? Rules, double MaxBeamSeconds, double CargoMarginM3, double MinLensHealth, IReadOnlyList<MiningPlace> Places);
public sealed record TravelConfig(bool AllowCast, double MinArrivalChance, double FuelSafetyFactor, double MaxLocalFlightM, long? HomeSiteId, int? HomeSolarSystemId,
    Vec3? RetreatPosition)
{ public bool AllowHop { get; init; } = true; public double MaxLeapM { get; init; } = 200_000; public double HopAboveM { get; init; } = 100_000; }   // C1
public sealed record SafetyConfig(double FuelReserveKg, double FuelReserveMinutes, double RefuelBelowKg, double MinHullFraction, double MinCapacitorFraction, double MaxSessionMinutes,
    bool AutoRetreat, double TakeOverSeconds)
{ public double HeatLimitK { get; init; } = 470; public double HeatResumeK { get; init; } = 400; public double ThreatClearanceM { get; init; } = 50_000; }   // C1
public sealed record ApprovalConfig(bool SignedShipOperations, bool PowerShip) { public bool RespawnWilderness { get; init; } = true; }   // C1
public sealed record AutomationConfig(string Program, string GhostExe, IReadOnlyList<UpkeepConfig> Upkeep, IReadOnlyList<TierConfig> Tiers, IReadOnlyList<ReserveConfig> Reserves,
    MiningConfig Mining, TravelConfig Travel, SafetyConfig Safety, ApprovalConfig Approvals, double MinYieldRatio);

// ---- Tiers and blueprints (spec 17) ----
public sealed record TierCondition(string Check, IReadOnlyDictionary<string, string> Args);
public sealed record ItemRef(string Name, int? TypeId);
public sealed record ModuleWish(ItemRef Item, int Count, IReadOnlyList<ItemRef> LinkTo, bool Online, string? Charge /* item name, "any" or null */);
public sealed record SectionWish(ItemRef Item, int Count);
public sealed record Blueprint(string Role /* which assembly: "ship", "base" */, IReadOnlyList<ModuleWish> Modules, IReadOnlyList<SectionWish> Sections);
public sealed record TierLimits(IReadOnlySet<string>? Recipes, IReadOnlySet<string>? Ores, IReadOnlySet<string>? Places);   // null = no limit
public sealed record TierConfig(string Id, string Title, IReadOnlyList<TierCondition> Enter, IReadOnlyList<GoalConfig> Stock, IReadOnlyList<Blueprint> Blueprints, TierLimits Limits,
    IReadOnlyList<TierCondition> Milestone, IReadOnlyList<TierCondition> Keep, string Help)
{ public IReadOnlyList<ErrandWish> Errands { get; init; } = []; }                         // C1
public sealed record ErrandWish(string Name, IReadOnlyDictionary<string, string> Args, IReadOnlyList<TierCondition> DoneWhen, bool Optional);   // C1: a one-off trip (17)
public enum Truth { False, True, Unknown }
public enum NeedKind { ObtainItem, InstallModule, LinkModule, BringOnline, LoadCharge, AddSection, FoundAssembly, UserAction, Errand /* C1 */ }
public sealed record BuildNeed(string Id, string Role, NeedKind Kind, string ItemName, int? TypeId, int Count, long? TargetId, string? Blocker, string Explanation) { public ErrandWish? Errand { get; init; } }   // C1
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
```
Add the needed `using` lines. Records need no validation here.

## Acceptance criteria
1. Both files compile with warnings as errors and contain no method bodies.
2. A reflection test finds every type and member listed above.
