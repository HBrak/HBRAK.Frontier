namespace HBRAK.Frontier.Ghost.Safety;

public sealed record PolicyDecision(Verdict Verdict, string Reason, bool RequiresLease);
