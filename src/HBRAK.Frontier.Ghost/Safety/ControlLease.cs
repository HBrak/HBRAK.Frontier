namespace HBRAK.Frontier.Ghost.Safety;

/// <summary>Writer lease: claim for 60 s, renew every 20 s. A refused renewal, or no success for 50 s, loses it for good (never re-claims by itself).</summary>
public sealed class ControlLease : IControlLease
{
    private static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LoseAfter = TimeSpan.FromSeconds(50);

    private readonly IGhostTransport _transport;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private CancellationTokenSource? _loop;
    private Task _loopTask = Task.CompletedTask;
    private volatile bool _held;
    private int _lostRaised;

    public ControlLease(IGhostTransport transport, TimeProvider time, string? controllerId = null)
    {
        _transport = transport;
        _time = time;
        ControllerId = controllerId ?? Guid.NewGuid().ToString();
    }

    public string ControllerId { get; }
    public bool IsHeld => _held;
    public event Action<string>? Lost;

    public async Task<bool> ClaimAsync(CancellationToken ct)
    {
        var reply = await _transport.ControlAsync(ControlVerb.Claim, ControllerId, ct).ConfigureAwait(false);
        // after a silence of the game the writer it names can be this very run: then a renewal takes it up again, and only the holder can renew
        // (live 2026-12-19: the app refused itself for 20 minutes)
        if (reply is { Outcome: GhostOutcome.GameRefused, Error.Code: "control_busy" })
            reply = await _transport.ControlAsync(ControlVerb.Renew, ControllerId, ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok) return false;
        lock (_gate)
        {
            if (_held) return true;
            _held = true;
            Interlocked.Exchange(ref _lostRaised, 0);
            _loop = new CancellationTokenSource();
            var token = _loop.Token;
            var timer = new PeriodicTimer(RenewEvery, _time);
            var claimedAt = _time.GetUtcNow();
            _loopTask = Task.Run(() => RenewLoopAsync(timer, claimedAt, token), CancellationToken.None);
        }
        return true;
    }

    private async Task RenewLoopAsync(PeriodicTimer timer, DateTimeOffset lastOk, CancellationToken ct)
    {
        try
        {
            using var _ = timer;
            bool failed = false;
            while (true)
            {
                if (failed) await Task.Delay(RetryAfter, _time, ct).ConfigureAwait(false);      // no answer: again at once, the claim runs out
                else if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) return;
                GhostReply? reply = null;
                try
                {
                    reply = await _transport.ControlAsync(ControlVerb.Renew, ControllerId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // counts as a failed renewal
                }

                if (reply is { Outcome: GhostOutcome.Ok })
                {
                    lastOk = _time.GetUtcNow();
                    failed = false;
                    continue;
                }
                if (reply is { Outcome: GhostOutcome.GameRefused or GhostOutcome.BadRequest or GhostOutcome.Denied })
                {
                    LoseLease($"renewal refused: {reply.Error?.Code}");
                    return;
                }
                failed = true;
                if (_time.GetUtcNow() - lastOk >= LoseAfter)
                {
                    LoseLease("no successful renewal for 50 s");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void LoseLease(string reason)
    {
        _held = false;
        if (Interlocked.Exchange(ref _lostRaised, 1) == 0) Lost?.Invoke(reason);
    }

    public async Task ReleaseAsync(CancellationToken ct)
    {
        CancellationTokenSource? loop;
        Task loopTask;
        bool wasHeld;
        lock (_gate)
        {
            loop = _loop;
            loopTask = _loopTask;
            _loop = null;
            wasHeld = _held;
            _held = false;
        }
        if (loop is not null)
        {
            loop.Cancel();
            try { await loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            loop.Dispose();
        }
        if (wasHeld) await _transport.ControlAsync(ControlVerb.Release, ControllerId, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ReleaseAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // best effort: the lease expires by itself
        }
    }
}
