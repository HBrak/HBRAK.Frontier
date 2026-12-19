using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.Config;

public sealed record ConfigResult(AutomationConfig? Config, IReadOnlyList<ConfigIssue> Issues);      // Config is null if there is any error
public sealed record ConfigIssue(bool IsError, string Path, int Line, string Message);               // Path like "goals[0].target"
