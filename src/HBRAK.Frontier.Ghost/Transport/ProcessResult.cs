namespace HBRAK.Frontier.Ghost.Transport;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);
