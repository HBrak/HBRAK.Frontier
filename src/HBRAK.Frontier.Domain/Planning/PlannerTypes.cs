namespace HBRAK.Frontier.Domain.Planning;

public sealed record PlannerInput(WorldSnapshot World, AutomationConfig Config, IReadOnlyList<GoalConfig> Goals, TierLimits Limits, IReadOnlySet<string> ActiveGoals,
    IReadOnlyDictionary<(int RecipeId, int MaterialTypeId, int OutputTypeId), double> YieldFactors)   // measured/nominal per output; 0 = do not use the material for that output; absent = 1
{
    /// <summary>Ores the app itself has seen or mined at a place in this system. They count as a known source, next to the configured places.</summary>
    public IReadOnlySet<string>? KnownOres { get; init; }
}

public sealed record PlannerResult(Plan Plan, IReadOnlySet<string> ActiveGoals);

public sealed record PlannerLimits(int MaxExpansions = 50_000, int MaxDepth = 12);
