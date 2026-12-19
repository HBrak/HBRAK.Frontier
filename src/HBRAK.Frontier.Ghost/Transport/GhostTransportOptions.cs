namespace HBRAK.Frontier.Ghost.Transport;

public sealed record GhostTransportOptions(string ExePath, string Program = "hbrak-frontier", int MaxConcurrentCalls = 4, int? Pid = null, IReadOnlyList<string>? EventFilter = null, int LeaseSeconds = 60);
