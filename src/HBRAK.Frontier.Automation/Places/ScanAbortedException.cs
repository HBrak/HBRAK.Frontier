namespace HBRAK.Frontier.Automation.Places;

/// <summary>The scan cannot go on because the game client is gone (NoClient) or ambiguous.</summary>
public sealed class ScanAbortedException : Exception
{
    public ScanAbortedException(string code, string message) : base(message) => Code = code;

    public string Code { get; }
}
