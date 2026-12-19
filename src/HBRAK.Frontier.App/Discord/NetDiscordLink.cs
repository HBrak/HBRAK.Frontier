using global::Discord;
using global::Discord.WebSocket;

namespace HBRAK.Frontier.App.Discord;

/// <summary>The only class that touches Discord.Net. Gateway intents: direct messages only (no message content, nothing privileged). Connects on first use.
/// Every message goes to the DM of the configured user with AllowedMentions.None. The token lives only here.</summary>
public sealed class NetDiscordLink(string token, ulong userId, Action<string> log) : IDiscordLink
{
    private readonly SemaphoreSlim _connect = new(1, 1);
    private DiscordSocketClient? _client;
    private IDMChannel? _dm;

    public event Action<DiscordClick>? Clicked;
    public event Action<DiscordTyped>? Typed;

    public async Task ConnectAsync(CancellationToken ct) => await EnsureAsync(ct).ConfigureAwait(false);

    // the text of a message in the bot's own DM arrives without the privileged message content intent
    private Task OnMessage(SocketMessage m)
    {
        if (m.Author.IsBot || m.Channel is not IDMChannel) return Task.CompletedTask;
        _ = Task.Run(() => { try { Typed?.Invoke(new DiscordTyped(m.Author.Id, true, m.Content ?? "")); } catch (Exception) { } });
        return Task.CompletedTask;
    }

    private async Task<IDMChannel> EnsureAsync(CancellationToken ct)
    {
        if (_dm is { } ready) return ready;
        await _connect.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_dm is { } r2) return r2;
            var client = new DiscordSocketClient(new DiscordSocketConfig { GatewayIntents = GatewayIntents.DirectMessages, LogLevel = LogSeverity.Warning, AlwaysDownloadUsers = false });
            client.Log += m => { log("Discord library: " + m.Severity + " " + m.Message); return Task.CompletedTask; };
            client.ButtonExecuted += OnButton;
            client.MessageReceived += OnMessage;
            client.SlashCommandExecuted += OnSlash;
            var ready1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready1.TrySetResult(); return Task.CompletedTask; };
            await client.LoginAsync(TokenType.Bot, token).ConfigureAwait(false);
            await client.StartAsync().ConfigureAwait(false);
            try { await ready1.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
            catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
            var user = await client.GetUserAsync(userId).ConfigureAwait(false) ?? throw new InvalidOperationException("the bot cannot see the user (it must share a server with the user)");
            _dm = await user.CreateDMChannelAsync().ConfigureAwait(false);
            _client = client;
            return _dm;
        }
        finally { _connect.Release(); }
    }

    public async Task SetCommandsAsync(IReadOnlyList<SlashCommand> commands, CancellationToken ct)
    {
        await EnsureAsync(ct).ConfigureAwait(false);
        var list = commands.Select(c =>
        {
            var b = new SlashCommandBuilder().WithName(c.Name).WithDescription(c.About).WithContextTypes(InteractionContextType.BotDm).WithIntegrationTypes(ApplicationIntegrationType.GuildInstall);
            if (c.Option is { } o)
            {
                var opt = new SlashCommandOptionBuilder().WithName(o).WithDescription(c.OptionAbout ?? o).WithType(ApplicationCommandOptionType.String).WithRequired(c.Required);
                foreach (var x in c.Choices ?? []) opt.AddChoice(x, x);
                b.AddOption(opt);
            }
            return (ApplicationCommandProperties)b.Build();
        }).ToArray();
        await _client!.BulkOverwriteGlobalApplicationCommandsAsync(list).ConfigureAwait(false);
    }

    private Task OnSlash(SocketSlashCommand c)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (c.User.Id == userId) await c.DeferAsync().ConfigureAwait(false);      // reading the game can take longer than the 3 s Discord waits
                var text = string.Join(' ', new[] { c.CommandName }.Concat(c.Data.Options.Select(o => o.Value?.ToString() ?? "")));
                Typed?.Invoke(new DiscordTyped(c.User.Id, c.IsDMInteraction, text)
                { Reply = (t, b) => c.FollowupAsync(t.Length > 1900 ? t[..1900] : t, allowedMentions: AllowedMentions.None, components: b.Count > 0 ? Build(b) : null) });
            }
            catch (Exception e) { log("Discord: a command could not be answered (" + e.GetType().Name + ")."); }
        });
        return Task.CompletedTask;
    }

    private Task OnButton(SocketMessageComponent c)
    {
        _ = Task.Run(async () =>
        {
            try { await c.DeferAsync().ConfigureAwait(false); } catch (Exception) { }
            try
            {
                Clicked?.Invoke(new DiscordClick(c.User.Id, c.Channel is IDMChannel, (long)c.Message.Id, c.Data.CustomId)
                { Reply = t => c.FollowupAsync(t, ephemeral: true, allowedMentions: AllowedMentions.None) });
            }
            catch (Exception) { }
        });
        return Task.CompletedTask;
    }

    private static MessageComponent Build(IReadOnlyList<DiscordButton> buttons)
    {
        var b = new ComponentBuilder();
        foreach (var x in buttons) b.WithButton(x.Label, x.Id, x.Danger ? ButtonStyle.Danger : ButtonStyle.Primary);
        return b.Build();
    }

    public async Task<long> SendAsync(string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        var dm = await EnsureAsync(ct).ConfigureAwait(false);
        var m = await dm.SendMessageAsync(text.Length > 1900 ? text[..1900] : text, allowedMentions: AllowedMentions.None, components: buttons.Count > 0 ? Build(buttons) : null).ConfigureAwait(false);
        return (long)m.Id;
    }

    public async Task EditAsync(long messageId, string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        var dm = await EnsureAsync(ct).ConfigureAwait(false);
        if (await dm.GetMessageAsync((ulong)messageId).ConfigureAwait(false) is not IUserMessage m) return;
        await m.ModifyAsync(p =>
        {
            p.Content = text.Length > 1900 ? text[..1900] : text;
            p.Components = Build(buttons);
            p.AllowedMentions = AllowedMentions.None;
        }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is { } c) { try { await c.StopAsync().ConfigureAwait(false); await c.DisposeAsync().ConfigureAwait(false); } catch (Exception) { } }
    }
}
