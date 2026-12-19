using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Safety;

/// <summary>Anything the safety supervisor may stop (spec 13). InterruptAsync must return within 15 s.</summary>
public interface IInterruptible { string Name { get; } IntentKind Kind { get; } Task InterruptAsync(string reason); }
