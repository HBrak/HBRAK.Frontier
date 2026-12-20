namespace HBRAK.Frontier.Automation.Orchestration;

// Spec 24: what the user should hear about. No transport types here: the console, Discord and the local web UI (spec 25) all listen to the same events.

/// <summary>Kind is "npc", "player" or "unknown". Names from the game are data: they go into messages only, never into logs or files.</summary>
public sealed record Attacker(string Kind, string Name);

public abstract record UserEvent;
public sealed record RunStarted(string TierId, string Text) : UserEvent;
public sealed record RunEnded(string Reason, bool Ok) : UserEvent;
public sealed record WentIdle(string Reason) : UserEvent;
public sealed record WentActive(string Text) : UserEvent;
/// <summary>Raised on every attack signal; the attackers known at that moment. Listeners group them.</summary>
public sealed record UnderAttack(IReadOnlyList<Attacker> Attackers, int? HullPercent) : UserEvent;
public sealed record AttackFollowUp(bool Escaped, int? HullPercent, double? DistanceKm) : UserEvent;
public sealed record TierChanged(string TierId, string Reason, bool FellBack) : UserEvent;
public sealed record ShipLost(string Text) : UserEvent;
public sealed record ShipRecovered(string Text) : UserEvent;
public sealed record TribeMemberHostile(string Name) : UserEvent;
public sealed record SearchFinished(bool Found, string What, string? Detail) : UserEvent;
public sealed record BaseEvent(string Text) : UserEvent;
/// <summary>A new big step: crafting, searching, mining, fitting (user, 2026-12-19: "not everything, but things like this").</summary>
public sealed record Activity(string Text) : UserEvent
{
    /// <summary>When it will be ready, if the game says so.</summary>
    public DateTimeOffset? EndsAt { get; init; }
}
/// <summary>Something blocks the app and needs one action from the user. Raised again whenever the request is repeated.</summary>
public sealed record ProblemOpened(string Key, string Text) : UserEvent;
public sealed record ProblemClosed(string Key) : UserEvent;
/// <summary>A pilot who is no friend came within range. The name is for messages only, never for logs.</summary>
public sealed record PlayerNear(string Name, double DistanceM) : UserEvent
{
    /// <summary>What can be seen of the ship: its name, size against ours, speed.</summary>
    public string Ship { get; init; } = "";
    public bool AggressiveBefore { get; init; }
}
/// <summary>A safety message the user should see outside the game too.</summary>
public sealed record SafetyNote(string Text) : UserEvent;
public sealed record ConnectionLost(string Text) : UserEvent;
public sealed record ServerShutdown(int SecondsLeft) : UserEvent;
public sealed record BaselineChanged(string Text) : UserEvent;

/// <summary>Raising never waits and never throws.</summary>
public interface IUserEvents { void Raise(UserEvent e); }

public sealed class NullUserEvents : IUserEvents
{
    public static readonly NullUserEvents Instance = new();
    public void Raise(UserEvent e) { }
}

/// <summary>Several listeners at once. A listener that throws is ignored; Raise returns at once, so a slow listener must queue by itself.</summary>
public sealed class UserEventBus : IUserEvents
{
    private readonly object _lock = new();
    private Action<UserEvent>[] _listeners = [];

    public IDisposable Subscribe(Action<UserEvent> listener)
    {
        lock (_lock) _listeners = [.. _listeners, listener];
        return new Sub(this, listener);
    }

    public void Raise(UserEvent e)
    {
        Action<UserEvent>[] l;
        lock (_lock) l = _listeners;
        foreach (var a in l) { try { a(e); } catch (Exception) { /* a listener never disturbs the app */ } }
    }

    private sealed class Sub(UserEventBus bus, Action<UserEvent> l) : IDisposable
    {
        public void Dispose() { lock (bus._lock) bus._listeners = bus._listeners.Where(x => x != l).ToArray(); }
    }
}

/// <summary>Asks the user to pick one of 2 to 5 options. Returns the index, or null for no answer in time.</summary>
public interface IChoiceBroker
{
    Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct);
}

/// <summary>One place where a question can be answered (console, Discord, web UI, in-game). Each channel enforces its own timeout and returns null when it gets no answer or is cancelled.</summary>
public interface IChoiceChannel
{
    string Name { get; }
    Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct);
    /// <summary>The question is over: <paramref name="winner"/> is the channel that answered (null: nobody did). Show it and remove the buttons. Must not throw or block long.</summary>
    Task ClosedAsync(string question, IReadOnlyList<string> options, string? winner, int? index);
}

/// <summary>Asks every channel together; the first answer counts, the others are cancelled and told. Channels can be added and removed while running.</summary>
public sealed class ChoiceRace : IChoiceBroker
{
    private readonly object _lock = new();
    private List<IChoiceChannel> _channels = [];

    public IDisposable Add(IChoiceChannel channel)
    {
        lock (_lock) _channels = [.. _channels, channel];
        return new Handle(this, channel);
    }

    public int Count { get { lock (_lock) return _channels.Count; } }

    public async Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct)
    {
        if (options.Count is < 2 or > 5) throw new ArgumentOutOfRangeException(nameof(options), "2 to 5 options");
        List<IChoiceChannel> channels;
        lock (_lock) channels = [.. _channels];
        if (channels.Count == 0) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = channels.ToDictionary(c => Safe(c, question, options, timeout, cts.Token), c => c);
        string? winner = null;
        int? answer = null;
        var open = pending.Keys.ToList();
        while (open.Count > 0)
        {
            var done = await Task.WhenAny(open).ConfigureAwait(false);
            open.Remove(done);
            var r = await done.ConfigureAwait(false);
            if (r is not null) { answer = r; winner = pending[done].Name; break; }
        }
        cts.Cancel();
        try { await Task.WhenAll(pending.Keys).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        foreach (var c in channels)
        {
            try { await c.ClosedAsync(question, options, winner, answer).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        }
        return answer;
    }

    private static async Task<int?> Safe(IChoiceChannel c, string q, IReadOnlyList<string> o, TimeSpan t, CancellationToken ct)
    {
        try
        {
            var r = await Task.Run(() => c.ChooseAsync(q, o, t, ct), CancellationToken.None).ConfigureAwait(false);
            return r is int i && i >= 0 && i < o.Count ? i : null;
        }
        catch (Exception) { return null; }
    }

    private sealed class Handle(ChoiceRace race, IChoiceChannel c) : IDisposable
    {
        public void Dispose() { lock (race._lock) race._channels = race._channels.Where(x => x != c).ToList(); }
    }
}
