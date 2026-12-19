using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Domain.Progression;

public sealed record TierInput(WorldSnapshot World, AutomationConfig Config, string? CurrentTierId, string? ReturnTo /* both memory only, null at start */,
    IReadOnlyDictionary<string, DateTimeOffset> LossSince)
{
    public IReadOnlyList<PlaceRecord> Places { get; init; } = [];                                   // C5: what was seen earlier (ore evidence, threats)
    public IReadOnlyList<(int System, Vec3 At)> QuietSites { get; init; } = [];                      // C5: sites recorded quiet
    public IReadOnlySet<string> ErrandsDone { get; init; } = new HashSet<string>();                  // C5: errands finished this session (need id "errand-<tier>-<name>")
    public IReadOnlyList<QuietSite> QuietRecords { get; init; } = [];                                // C9: quiet sites with the time they were recorded; when given, the 48 h rule is checked
    public IReadOnlyDictionary<string, int> ErrandFailures { get; init; } = new Dictionary<string, int>();   // C9: errand need id -> failed tries this session (3 ends an optional errand, asks the user for a required one)
}

public sealed record TierResult(string TierId, string? ReturnTo, string? PreviousTierId, string Reason, IReadOnlyList<ConditionResult> Enter, IReadOnlyList<ConditionResult> Milestone,
    IReadOnlyList<GoalConfig> Goals, TierLimits Limits, IReadOnlyList<BuildNeed> Needs, IReadOnlyList<UserRequest> Requests, IReadOnlyDictionary<string, DateTimeOffset> LossSince);

public enum NextStepKind { AppAction, RunJob, Wait, Obtain, AskUser, Done }

public sealed record NextStep(NextStepKind Kind, string Text);
