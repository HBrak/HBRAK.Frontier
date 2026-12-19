using System.Security.Cryptography;
using HBRAK.Frontier.Automation.Orchestration;

namespace HBRAK.Frontier.App.Discord;

/// <summary>Everything Discord, behind <see cref="IDiscordLink"/>. Register <see cref="OnEvent"/> on the event bus and <see cref="Choices"/> in the choice race.</summary>
public sealed class DiscordService : IAsyncDisposable
{
    private readonly IDiscordLink _link;
    private readonly ulong _userId;
    private readonly Action<string> _log;
    private readonly string _testToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    private TaskCompletionSource<bool>? _test;
    private long _testMessage;

    public DiscordSender Sender { get; }
    public DiscordNotifier Notifier { get; }
    public DiscordChoices Choices { get; }

    public DiscordService(IDiscordLink link, TimeProvider time, ulong userId, string? quietHours, ITierMemory tiers, DiscordCommands commands, Action<string> log, Func<string, string> scrub)
    {
        _link = link;
        _userId = userId;
        _log = log;
        Sender = new DiscordSender(link, time, log, scrub);
        Notifier = new DiscordNotifier(Sender, time, quietHours, tiers, commands, log);
        Choices = new DiscordChoices(Sender, time, log);
        link.Clicked += OnClick;
        link.Typed += OnTyped;
    }

    /// <summary>The typed commands; null = this run has none.</summary>
    private ChatCommands? _chat;
    private readonly CancellationTokenSource _life = new();

    internal void Listen(ChatCommands chat)
    {
        _chat = chat;
        _ = Task.Run(async () =>
        {
            for (int wait = 10; !_life.IsCancellationRequested; wait = Math.Min(300, wait * 2))
            {
                try
                {
                    await _link.ConnectAsync(_life.Token).ConfigureAwait(false);
                    await _link.SetCommandsAsync(ChatCommands.Slash, _life.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { _log("Discord: not connected yet (" + e.GetType().Name + ")."); }
                try { await Task.Delay(TimeSpan.FromSeconds(wait), _life.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        });
    }

    private async void OnTyped(DiscordTyped t)
    {
        try
        {
            if (t.UserId != _userId || !t.InDm) { _log("Discord: a message from another user or place was ignored."); return; }
            if (_chat is not { } chat) { await Sender.SendAsync("Typed commands only work while the page version of the app (`ui`) is running.", [], false).ConfigureAwait(false); return; }
            var (text, buttons) = await chat.HandleAsync(t.Text, _life.Token).ConfigureAwait(false);
            if (t.Reply is { } reply) await reply(text, buttons).ConfigureAwait(false);
            else await Sender.SendAsync(text, buttons, false).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log("Discord: a command failed (" + e.GetType().Name + ").");
            try { await Sender.SendAsync("That command failed. Type `status` to see what is going on.", [], false).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private async Task ChatClickAsync(DiscordClick c)
    {
        try
        {
            var answer = _chat is null ? null : await _chat.ClickAsync(c.ButtonId).ConfigureAwait(false);
            await Sender.EditAsync(c.MessageId, answer ?? "This choice is closed. Type the command again.", []).ConfigureAwait(false);
        }
        catch (Exception e) { _log("Discord: a choice failed (" + e.GetType().Name + ")."); }
    }

    public void OnEvent(UserEvent e) => Notifier.OnEvent(e);

    private void OnClick(DiscordClick c)
    {
        try
        {
            // only the configured user, only in the DM; no names in the log
            if (c.UserId != _userId || !c.InDm) { _log("Discord: a click from another user or place was ignored."); return; }
            if (c.ButtonId.StartsWith("q:", StringComparison.Ordinal)) Choices.Click(c);
            else if (c.ButtonId.StartsWith("c:", StringComparison.Ordinal)) Notifier.TryCommand(c);
            else if (c.ButtonId.StartsWith("d:", StringComparison.Ordinal)) _ = ChatClickAsync(c);
            else if (c.ButtonId == "t:" + _testToken && c.MessageId == Interlocked.Read(ref _testMessage)) _test?.TrySetResult(true);
            else _log("Discord: a click on an unknown button was ignored.");
        }
        catch (Exception) { }
    }

    /// <summary>`discord test`: one message with one button; true when the click came back.</summary>
    public async Task<bool> TestAsync(TimeSpan wait, CancellationToken ct)
    {
        _test = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = await Sender.SendAsync("Test message from hbrak-frontier. Press the button.", [new DiscordButton("t:" + _testToken, "Press me")], false).ConfigureAwait(false);
        if (id is null) return false;
        Interlocked.Exchange(ref _testMessage, id.Value);
        try { return await _test.Task.WaitAsync(wait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
        finally { _ = Sender.EditAsync(id.Value, "Test message from hbrak-frontier (closed).", []); }
    }

    public async ValueTask DisposeAsync()
    {
        _link.Clicked -= OnClick;
        _link.Typed -= OnTyped;
        _life.Cancel();
        await Sender.DrainAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Sender.DisposeAsync().ConfigureAwait(false);
        await _link.DisposeAsync().ConfigureAwait(false);
    }
}
