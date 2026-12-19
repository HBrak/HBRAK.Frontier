using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec02;

public class ContractsTests
{
    private static readonly Assembly GhostAsm = typeof(GhostRequest).Assembly;
    private static readonly Assembly DomainAsm = typeof(WorldSnapshot).Assembly;

    private static readonly (string Name, string[] Members)[] GhostEnums =
    {
        ("GhostOutcome", new[] { "Ok", "GameRefused", "BadRequest", "NoClient", "AmbiguousClient", "WaitTimeout", "ProtocolMismatch", "Unknown", "Denied" }),
        ("CallPriority", new[] { "Normal", "Safety" }),
        ("ControlVerb", new[] { "Claim", "Renew", "Release", "Status" }),
        ("IntentKind", new[] { "Production", "Mining", "Travel", "Build", "Safety", "User", "Recovery" }),
    };

    private static readonly (string Name, string[] Members)[] DomainEnums =
    {
        ("MaterialUnit", new[] { "Units", "Kg" }),
        ("RecipeKind", new[] { "Refine", "Print" }),
        ("FacilityJobState", new[] { "Running", "Ready", "Discontinuing", "Completing", "Paused", "Unknown" }),
        ("StockMeasure", new[] { "Cargo", "TankAndCargo" }),
        ("PlaceMode", new[] { "Approved", "Rules" }),
        ("Truth", new[] { "False", "True", "Unknown" }),
        ("NeedKind", new[] { "ObtainItem", "InstallModule", "LinkModule", "BringOnline", "LoadCharge", "AddSection", "FoundAssembly", "UserAction", "Errand" }),
        ("AssetStatus", new[] { "Confirmed", "Unverified", "Missing" }),
        ("GoalState", new[] { "Idle", "Active", "Completing", "Blocked" }),
        ("StepState", new[] { "Ready", "WaitingForInput", "FacilityBusy", "FacilityOffline", "CargoFull" }),
    };

    // record name -> primary constructor parameter names, in order
    private static readonly (string Name, string[] Params)[] GhostRecords =
    {
        ("GhostError", new[] { "Code", "Message", "RawJson" }),
        ("GhostRequest", new[] { "Command", "Arguments", "Timeout", "ControllerId", "Priority" }),
        ("GhostReply", new[] { "Outcome", "Result", "Error", "Elapsed" }),
        ("GhostEvent", new[] { "Name", "ReceivedAt", "Payload" }),
        ("CommandIntent", new[] { "Kind", "Reason", "GoalId", "Priority" }),
    };

    private static readonly (string Name, string[] Params)[] DomainRecords =
    {
        ("Vec3", new[] { "X", "Y", "Z" }),
        ("ShipState", new[] { "ShipItemId", "SolarSystemId", "InSpace", "Berthed", "Position", "MaxSpeed", "Speed", "WarpPhase" }),
        ("HeatState", new[] { "InternalK", "ExternalK", "OverheatAtK" }),
        ("ThreatSpot", new[] { "SolarSystemId", "Position", "Ships", "Npc", "Attacked", "LastSeen" }),
        ("FittingStack", new[] { "ItemId", "TypeId", "Quantity" }),
        ("ErrandWish", new[] { "Name", "Args", "DoneWhen", "Optional" }),
        ("Vitals", new[] { "Fuel", "FuelCapacity", "FuelOffline", "FuelBurnPerMinute", "HullHp", "HullDamage", "Capacitor", "CapacitorCapacity", "WarpScrambled", "InStartCloud", "Warping", "Docked" }),
        ("CargoStack", new[] { "ItemId", "TypeId", "Name", "Quantity", "Unit", "Volume", "IsFuel", "ContainerId" }),
        ("CargoContainer", new[] { "ContainerId", "Capacity", "Used", "Free", "Dedicated" }),
        ("LoadedCharge", new[] { "TypeId", "Health" }),
        ("ModuleState", new[] { "ModuleId", "TypeId", "Name", "Group", "Online", "Active", "HasPowerSwitch", "Charge", "OfflineReason" }),
        ("SectionState", new[] { "SectionId", "TypeId", "TypeName", "Root", "FreeConnectors", "LoadT", "LimitT" }),
        ("RememberedAssembly", new[] { "Role", "ShipItemId", "SolarSystemId", "Position", "Modules", "Sections", "Cargo", "SeenAt" }),
        ("FacilityJob", new[] { "JobId", "RecipeId", "State", "Runs", "RunsDone", "SecondsLeft" }),
        ("Facility", new[] { "ModuleId", "Name", "Online", "Job" }),
        ("RecipeInput", new[] { "Index", "TypeId", "QualifyingTypeIds", "PerRun", "PerRunM3", "Unit" }),
        ("RecipeOutput", new[] { "TypeId", "PerRun", "Unit" }),
        ("Recipe", new[] { "RecipeId", "Name", "Kind", "RunSeconds", "MaxRuns", "FacilityIds", "Inputs", "Outputs" }),
        ("WorldSnapshot", new[] { "TakenAt", "AssemblyRole", "ShipPowered", "Ship", "Vitals", "Cargo", "Containers", "Modules", "Facilities", "Recipes", "Sections", "OtherAssemblies", "CanCast", "TypeNames", "VolumePerUnit", "Warnings" }),
        ("GoalConfig", new[] { "Id", "Item", "Measure", "Minimum", "Target", "Priority" }),
        ("ReserveConfig", new[] { "Item", "Keep" }),
        ("UpkeepConfig", new[] { "Goal", "FromTier" }),
        ("MiningPlace", new[] { "Id", "SolarSystemId", "SiteId", "Position", "RadiusM", "Ores", "MaxUnitsPerTrip" }),
        ("PlaceRules", new[] { "MaxDistanceM", "MaxTripFuelKg", "NoThreats" }),
        ("MiningConfig", new[] { "Mode", "Rules", "MaxBeamSeconds", "CargoMarginM3", "MinLensHealth", "Places" }),
        ("TravelConfig", new[] { "AllowCast", "MinArrivalChance", "FuelSafetyFactor", "MaxLocalFlightM", "HomeSiteId", "HomeSolarSystemId", "RetreatPosition" }),
        ("SafetyConfig", new[] { "FuelReserveKg", "FuelReserveMinutes", "RefuelBelowKg", "MinHullFraction", "MinCapacitorFraction", "MaxSessionMinutes", "AutoRetreat", "TakeOverSeconds" }),
        ("ApprovalConfig", new[] { "SignedShipOperations", "PowerShip" }),
        ("AutomationConfig", new[] { "Program", "GhostExe", "Upkeep", "Tiers", "Reserves", "Mining", "Travel", "Safety", "Approvals", "MinYieldRatio" }),
        ("TierCondition", new[] { "Check", "Args" }),
        ("ItemRef", new[] { "Name", "TypeId" }),
        ("ModuleWish", new[] { "Item", "Count", "LinkTo", "Online", "Charge" }),
        ("SectionWish", new[] { "Item", "Count" }),
        ("Blueprint", new[] { "Role", "Modules", "Sections" }),
        ("TierLimits", new[] { "Recipes", "Ores", "Places" }),
        ("TierConfig", new[] { "Id", "Title", "Enter", "Stock", "Blueprints", "Limits", "Milestone", "Keep", "Help" }),
        ("BuildNeed", new[] { "Id", "Role", "Kind", "ItemName", "TypeId", "Count", "TargetId", "Blocker", "Explanation" }),
        ("ConditionResult", new[] { "Condition", "Truth", "Detail" }),
        ("UserRequest", new[] { "Key", "Action", "DoneWhen" }),
        ("GoalStatus", new[] { "GoalId", "TypeId", "Have", "InFlight", "Minimum", "Target", "State", "Explanation" }),
        ("InputChoice", new[] { "InputIndex", "TypeId", "Quantity" }),
        ("PlanStep", new[] { "GoalId", "RecipeId", "RecipeName", "Runs", "StartableRuns", "FacilityId", "Inputs", "ExpectedOutputs", "State", "Confirmed", "Explanation" }),
        ("Acquisition", new[] { "GoalId", "TypeId", "Quantity", "Unit", "SourceKnown", "Explanation" }),
        ("SurplusStack", new[] { "TypeId", "Quantity", "Unit", "Volume" }),
        ("Plan", new[] { "Goals", "Steps", "Acquisitions", "WasteKg", "Surplus", "Problems" }),
    };

    // C1: init-only members with a default (not constructor parameters)
    private static readonly (string Name, string Prop)[] InitOnly =
    {
        ("ShipState", "RadiusM"), ("RememberedAssembly", "Status"), ("RememberedAssembly", "VerifiedAt"),
        ("RecipeInput", "YouHave"), ("RecipeInput", "Fitting"),
        ("WorldSnapshot", "Heat"), ("WorldSnapshot", "CanLeap"), ("WorldSnapshot", "Threats"),
        ("TravelConfig", "AllowHop"), ("TravelConfig", "MaxLeapM"), ("TravelConfig", "HopAboveM"),
        ("SafetyConfig", "HeatLimitK"), ("SafetyConfig", "HeatResumeK"), ("SafetyConfig", "ThreatClearanceM"),
        ("ApprovalConfig", "RespawnWilderness"), ("TierConfig", "Errands"), ("BuildNeed", "Errand"),
    };
    public static IEnumerable<object[]> InitOnlyData() => InitOnly.Select(e => new object[] { e.Name, e.Prop });

    [Theory, MemberData(nameof(InitOnlyData))]
    public void C1_DomainInitOnlyMemberExistsAndIsNotAConstructorParameter(string type, string prop)
    {
        var t = Find(DomainAsm, "HBRAK.Frontier.Domain", type);
        var p = t.GetProperty(prop) ?? throw new Xunit.Sdk.XunitException($"{type}.{prop} is missing");
        var setter = p.SetMethod ?? throw new Xunit.Sdk.XunitException($"{type}.{prop} has no init accessor");
        Assert.Contains(setter.ReturnParameter.GetRequiredCustomModifiers(), m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");
        var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        Assert.DoesNotContain(ctor.GetParameters(), c => c.Name == prop);
    }

    [Fact]
    public void C1_InitOnlyDefaultsMatchTheSpec()
    {
        var travel = new TravelConfig(true, 0.5, 1.2, 15_000, null, null, null);
        Assert.True(travel.AllowHop);
        Assert.Equal(200_000, travel.MaxLeapM);
        Assert.Equal(100_000, travel.HopAboveM);
        var safety = new SafetyConfig(1, 1, 1, 0.5, 0.5, 60, true, 0);
        Assert.Equal(470, safety.HeatLimitK);
        Assert.Equal(400, safety.HeatResumeK);
        Assert.Equal(50_000, safety.ThreatClearanceM);
        Assert.True(new ApprovalConfig(true, true).RespawnWilderness);
        var asm = new RememberedAssembly("base", 1, 1, null, [], [], [], DateTimeOffset.UnixEpoch);
        Assert.Equal(AssetStatus.Unverified, asm.Status);
        Assert.Null(asm.VerifiedAt);
    }

    private static readonly (string Name, string[] Methods)[] GhostInterfaces =
    {
        ("IGhostTransport", new[] { "CallAsync", "ControlAsync", "CatalogAsync", "EventsAsync", "DisposeAsync" }),
        ("IGhostClient", new[] { "ReadAsync", "ActAsync" }),
        ("ISafetyGate", new[] { "Allows" }),
        ("IApprovalBroker", new[] { "AskAsync" }),
        ("IRunLog", new[] { "Write" }),
    };

    private static Type Find(Assembly asm, string ns, string name) =>
        asm.GetType($"{ns}.{name}") ?? throw new Xunit.Sdk.XunitException($"type {ns}.{name} is missing");

    public static IEnumerable<object[]> GhostEnumData() => GhostEnums.Select(e => new object[] { e.Name });
    public static IEnumerable<object[]> DomainEnumData() => DomainEnums.Select(e => new object[] { e.Name });
    public static IEnumerable<object[]> GhostRecordData() => GhostRecords.Select(e => new object[] { e.Name });
    public static IEnumerable<object[]> DomainRecordData() => DomainRecords.Select(e => new object[] { e.Name });
    public static IEnumerable<object[]> GhostInterfaceData() => GhostInterfaces.Select(e => new object[] { e.Name });

    [Theory, MemberData(nameof(GhostEnumData))]
    public void C02_2_GhostEnumHasExactlyTheListedMembersInOrder(string name)
    {
        var t = Find(GhostAsm, "HBRAK.Frontier.Ghost", name);
        Assert.True(t.IsEnum);
        Assert.Equal(GhostEnums.First(e => e.Name == name).Members, Enum.GetNames(t));
    }

    [Theory, MemberData(nameof(DomainEnumData))]
    public void C02_2_DomainEnumHasExactlyTheListedMembersInOrder(string name)
    {
        var t = Find(DomainAsm, "HBRAK.Frontier.Domain", name);
        Assert.True(t.IsEnum);
        Assert.Equal(DomainEnums.First(e => e.Name == name).Members, Enum.GetNames(t));
    }

    [Theory, MemberData(nameof(GhostRecordData))]
    public void C02_2_GhostRecordHasTheListedConstructorParametersAndProperties(string name) =>
        AssertRecord(Find(GhostAsm, "HBRAK.Frontier.Ghost", name), GhostRecords.First(r => r.Name == name).Params);

    [Theory, MemberData(nameof(DomainRecordData))]
    public void C02_2_DomainRecordHasTheListedConstructorParametersAndProperties(string name) =>
        AssertRecord(Find(DomainAsm, "HBRAK.Frontier.Domain", name), DomainRecords.First(r => r.Name == name).Params);

    private static void AssertRecord(Type t, string[] expected)
    {
        if (!t.IsValueType) Assert.True(t.GetMethod("<Clone>$") != null, $"{t.Name} is not a record");
        else Assert.True(typeof(IEquatable<>).MakeGenericType(t).IsAssignableFrom(t), $"{t.Name} is not a record struct");
        var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        Assert.Equal(expected, ctor.GetParameters().Select(p => p.Name!).ToArray());
        foreach (var n in expected) Assert.True(t.GetProperty(n) != null, $"{t.Name}.{n} property is missing");
        if (!t.IsValueType) Assert.True(t.IsSealed, $"{t.Name} should be sealed");
    }

    [Theory, MemberData(nameof(GhostInterfaceData))]
    public void C02_2_GhostInterfaceHasTheListedMembers(string name)
    {
        var t = Find(GhostAsm, "HBRAK.Frontier.Ghost", name);
        Assert.True(t.IsInterface);
        var methods = t.GetInterfaces().Concat(new[] { t }).SelectMany(i => i.GetMethods()).Select(m => m.Name).ToHashSet();
        foreach (var m in GhostInterfaces.First(i => i.Name == name).Methods) Assert.Contains(m, methods);
    }

    [Fact]
    public void C02_2_InterfaceSignaturesMatchTheSpec()
    {
        var transport = typeof(IGhostTransport);
        Assert.Equal(typeof(Task<GhostReply>), transport.GetMethod("CallAsync")!.ReturnType);
        Assert.Equal(new[] { typeof(GhostRequest), typeof(CancellationToken) }, transport.GetMethod("CallAsync")!.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(new[] { typeof(ControlVerb), typeof(string), typeof(CancellationToken) }, transport.GetMethod("ControlAsync")!.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(new[] { typeof(CancellationToken) }, transport.GetMethod("CatalogAsync")!.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(IAsyncEnumerable<GhostEvent>), transport.GetMethod("EventsAsync")!.ReturnType);
        Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(transport));

        var client = typeof(IGhostClient);
        Assert.Equal(new[] { typeof(string), typeof(JsonObject), typeof(CancellationToken), typeof(CallPriority) }, client.GetMethod("ReadAsync")!.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(new[] { typeof(string), typeof(JsonObject), typeof(CommandIntent), typeof(CancellationToken) }, client.GetMethod("ActAsync")!.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(bool), typeof(ISafetyGate).GetMethod("Allows")!.ReturnType);
        Assert.Equal(typeof(Task<bool>), typeof(IApprovalBroker).GetMethod("AskAsync")!.ReturnType);
        Assert.Equal(typeof(void), typeof(IRunLog).GetMethod("Write")!.ReturnType);
    }

    [Fact]
    public void C02_2_RecordDefaultsAndPropertyTypesMatchTheSpec()
    {
        var req = new GhostRequest("x", new JsonObject(), TimeSpan.FromSeconds(1));
        Assert.Null(req.ControllerId);
        Assert.Equal(CallPriority.Normal, req.Priority);
        var intent = new CommandIntent(IntentKind.Mining, "why");
        Assert.Null(intent.GoalId);
        Assert.Equal(CallPriority.Normal, intent.Priority);
        Assert.Equal(typeof(JsonElement?), typeof(GhostReply).GetProperty("Result")!.PropertyType);
        Assert.Equal(typeof(GhostError), typeof(GhostReply).GetProperty("Error")!.PropertyType);
        Assert.Equal(typeof(long), typeof(CargoStack).GetProperty("ItemId")!.PropertyType);
        Assert.Equal(typeof(double?), typeof(Vitals).GetProperty("Fuel")!.PropertyType);
        Assert.Equal(typeof(long?), typeof(MiningPlace).GetProperty("SiteId")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyDictionary<int, string>), typeof(WorldSnapshot).GetProperty("TypeNames")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyDictionary<int, double>), typeof(WorldSnapshot).GetProperty("VolumePerUnit")!.PropertyType);
        Assert.Equal(typeof(bool?), typeof(WorldSnapshot).GetProperty("CanCast")!.PropertyType);
        Assert.Equal(typeof(IReadOnlySet<string>), typeof(TierLimits).GetProperty("Recipes")!.PropertyType);
        Assert.True(typeof(Vec3).IsValueType);
    }

    [Fact]
    public void C02_2_StaticSampleLoaderAndTestingTypesAreUsableAgainstTheContracts()
    {
        // the Testing project (spec 06) is written against exactly these contracts
        Assert.True(typeof(IGhostTransport).IsAssignableFrom(typeof(FakeGhost)));
        Assert.Equal(JsonValueKind.Object, Samples.Load("get_vitals").ValueKind);
    }

    [Theory]
    [InlineData("src/HBRAK.Frontier.Ghost/Contracts.cs")]
    [InlineData("src/HBRAK.Frontier.Domain/Contracts.cs")]
    public void C02_1_ContractFilesHaveNoMethodBodies(string relativePath)
    {
        var text = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), relativePath));
        var code = string.Join("\n", text.Split('\n').Select(l => { var i = l.IndexOf("//", StringComparison.Ordinal); return i >= 0 ? l[..i] : l; }));
        Assert.DoesNotContain("=>", code);
        Assert.False(Regex.IsMatch(code, @"\breturn\b"), "contract files must not contain statements");
        // init-only property blocks ({ public X { get; init; } }) are allowed; strip them before looking for bodies
        var noAccessors = Regex.Replace(code, @"\)\s*\{\s*public\b[^{}]*(\{[^{}]*\}[^{}]*)*\}", ")");
        Assert.False(Regex.IsMatch(noAccessors, @"\)\s*\{[^}]*;[^}]*\}"), "no method bodies");
    }

    [Fact]
    public void C02_1_BothContractFilesStartWithTheirNamespace()
    {
        Assert.Contains("namespace HBRAK.Frontier.Ghost;", File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "src/HBRAK.Frontier.Ghost/Contracts.cs")));
        Assert.Contains("namespace HBRAK.Frontier.Domain;", File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "src/HBRAK.Frontier.Domain/Contracts.cs")));
    }

    [Fact]
    public void C02_1_ContractAssembliesDoNotReferenceEachOther()
    {
        Assert.DoesNotContain(GhostAsm.GetReferencedAssemblies(), a => a.Name == DomainAsm.GetName().Name);
        Assert.DoesNotContain(DomainAsm.GetReferencedAssemblies(), a => a.Name == GhostAsm.GetName().Name);
    }
}
