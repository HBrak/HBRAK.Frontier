namespace HBRAK.Frontier.Domain.Planning;

/// <summary>Pure, deterministic planner: goals + snapshot in, explained plan out (spec 09).</summary>
public static class Planner
{
    public static PlannerResult Build(PlannerInput input, PlannerLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new PlanRun(input, limits ?? new PlannerLimits()).Run();
    }
}
