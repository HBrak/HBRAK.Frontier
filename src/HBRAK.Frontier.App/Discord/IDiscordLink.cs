namespace HBRAK.Frontier.App.Discord;

public sealed record DiscordButton(string Id, string Label, bool Danger = false);

/// <summary>A button click as the link saw it. <see cref="Reply"/> answers the clicker privately (may be null).</summary>
public sealed record DiscordClick(ulong UserId, bool InDm, long MessageId, string ButtonId)
{
    public Func<string, Task>? Reply { get; init; }
}

/// <summary><see cref="Reply"/> answers a "/" command in place; null for plain text.</summary>
public sealed record DiscordTyped(ulong UserId, bool InDm, string Text)
{
    public Func<string, IReadOnlyList<DiscordButton>, Task>? Reply { get; init; }
}

/// <summary>One "/" command of the list Discord shows. <paramref name="Option"/>: name of its one text field, or null.</summary>
public sealed record SlashCommand(string Name, string About, string? Option = null, string? OptionAbout = null, bool Required = false, IReadOnlyList<string>? Choices = null);

/// <summary>The only thing that touches the Discord library. Messages go to the DM of the configured user, always with AllowedMentions.None.
/// Connects by itself on first use; errors are thrown and handled (retry) by the sender.</summary>
public interface IDiscordLink : IAsyncDisposable
{
    /// <summary>A message typed to the bot.</summary>
    event Action<DiscordTyped>? Typed { add { } remove { } }
    /// <summary>Goes online without sending anything, so that typed commands arrive.</summary>
    Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Makes this the list of "/" commands that Discord shows in the bot's private chat.</summary>
    Task SetCommandsAsync(IReadOnlyList<SlashCommand> commands, CancellationToken ct) => Task.CompletedTask;
    event Action<DiscordClick>? Clicked;
    /// <summary>Returns the id of the new message.</summary>
    Task<long> SendAsync(string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct);
    /// <summary>An empty button list removes the buttons.</summary>
    Task EditAsync(long messageId, string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct);
}
