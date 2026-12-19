using System.Diagnostics;
using HBRAK.Frontier.App.Discord;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Tests.Spec24;

public sealed record SentMessage(long Id, string Text, IReadOnlyList<DiscordButton> Buttons);
public sealed record EditedMessage(long Id, string Text, IReadOnlyList<DiscordButton> Buttons);

/// <summary>The stand-in for Discord: records what would be sent, can hang for ever, can throw, and lets the test click.</summary>
public sealed class FakeLink : IDiscordLink
{
    private readonly object _lock = new();
    private readonly List<SentMessage> _sent = new();
    private readonly List<EditedMessage> _edited = new();
    private long _next = 1000;
    public event Action<DiscordClick>? Clicked;
    public event Action<DiscordTyped>? Typed;
    public void Type(ulong user, bool inDm, string text) => Typed?.Invoke(new DiscordTyped(user, inDm, text));
    /// <summary>When set, every call waits for this task (null: answers at once).</summary>
    public volatile Task? Hang;
    /// <summary>Throws this for the next calls while it returns an exception.</summary>
    public Func<Exception?>? Fail { get; set; }
    public List<string> Replies { get; } = new();

    public IReadOnlyList<SentMessage> Sent { get { lock (_lock) return _sent.ToList(); } }
    public IReadOnlyList<EditedMessage> Edited { get { lock (_lock) return _edited.ToList(); } }

    public async Task<long> SendAsync(string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        if (Hang is { } h) await h.WaitAsync(ct);
        if (Fail?.Invoke() is { } e) throw e;
        lock (_lock) { long id = ++_next; _sent.Add(new SentMessage(id, text, buttons.ToList())); return id; }
    }

    public async Task EditAsync(long messageId, string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        if (Hang is { } h) await h.WaitAsync(ct);
        if (Fail?.Invoke() is { } e) throw e;
        lock (_lock) _edited.Add(new EditedMessage(messageId, text, buttons.ToList()));
    }

    public void Click(ulong user, bool inDm, long messageId, string buttonId) =>
        Clicked?.Invoke(new DiscordClick(user, inDm, messageId, buttonId) { Reply = t => { lock (Replies) Replies.Add(t); return Task.CompletedTask; } });

    /// <summary>The latest text a message shows: its last edit, else what was sent.</summary>
    public string TextOf(long id)
    {
        lock (_lock) return _edited.LastOrDefault(x => x.Id == id)?.Text ?? _sent.First(x => x.Id == id).Text;
    }

    public IReadOnlyList<DiscordButton> ButtonsOf(long id)
    {
        lock (_lock) return _edited.LastOrDefault(x => x.Id == id)?.Buttons ?? _sent.First(x => x.Id == id).Buttons;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class MemoryTiers : ITierMemory
{
    public string? Value;
    public string? Get() => Value;
    public void Set(string tierId) => Value = tierId;
}

public sealed class DiscordRig : IAsyncDisposable
{
    public const ulong User = 424242;
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    public FakeLink Link { get; } = new();
    public MemoryTiers Tiers { get; }
    public List<string> Log { get; } = new();
    public List<string> Commands { get; } = new();
    public DiscordService Service { get; }
    public ChoiceRace Race { get; } = new();
    public string? Token { get; }

    public DiscordRig(string? quietHours = null, MemoryTiers? tiers = null, string? token = null)
    {
        Tiers = tiers ?? new MemoryTiers();
        Token = token;
        var commands = new DiscordCommands(() => Add("takeover"), () => { Add("stop"); return Task.CompletedTask; }, () => Add("park"), () => Add("resume"));
        Service = new DiscordService(Link, Time, User, quietHours, Tiers, commands, t => { lock (Log) Log.Add(t); }, t => DiscordText.Scrub(t, token));
        Race.Add(Service.Choices);
    }

    private void Add(string c) { lock (Commands) Commands.Add(c); }
    public void Raise(UserEvent e) => Service.OnEvent(e);

    public async Task WaitSentAsync(int count, int seconds = 10) => await Settling.WaitFor(() => Link.Sent.Count >= count, seconds);

    /// <summary>Moves the fake clock in steps and lets the sender loop (a real thread) catch up.</summary>
    public async Task PassAsync(TimeSpan span, double step = 1)
    {
        for (double s = 0; s < span.TotalSeconds; s += step)
        {
            Time.Advance(TimeSpan.FromSeconds(step));
            await Task.Delay(1);
        }
        await Settling.Settle(20);
    }

    public async Task SettleAsync() => await Settling.Settle(40);

    public ValueTask DisposeAsync() => Service.DisposeAsync();
}
