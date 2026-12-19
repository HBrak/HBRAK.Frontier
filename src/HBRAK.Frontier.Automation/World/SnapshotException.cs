namespace HBRAK.Frontier.Automation.World;

internal sealed class SnapshotException : Exception
{
    public SnapshotException(string code, string message, bool isDrift, RespawnState? respawn = null) : base(message)
    {
        Code = code;
        IsDrift = isDrift;
        Respawn = respawn;
    }

    public RespawnState? Respawn { get; }

    public string Code { get; }
    public bool IsDrift { get; }
}
