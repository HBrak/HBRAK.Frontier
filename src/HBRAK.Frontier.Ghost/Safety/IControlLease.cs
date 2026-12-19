namespace HBRAK.Frontier.Ghost.Safety;

public interface IControlLease : IAsyncDisposable
{
    string ControllerId { get; }
    bool IsHeld { get; }
    event Action<string>? Lost;
    Task<bool> ClaimAsync(CancellationToken ct);
    Task ReleaseAsync(CancellationToken ct);
}
