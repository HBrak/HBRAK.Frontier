namespace HBRAK.Frontier.App.Discord;

/// <summary>For --dry-run: nothing goes to Discord, the messages are printed as "DISCORD: ...".</summary>
public sealed class ConsoleDiscordLink(TextWriter output) : IDiscordLink
{
    private long _next = 1;
    public event Action<DiscordClick>? Clicked { add { } remove { } }

    public Task<long> SendAsync(string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _next);
        lock (output) output.WriteLine("DISCORD: " + text.Replace("\n", " / ") + Show(buttons));
        return Task.FromResult(id);
    }

    public Task EditAsync(long messageId, string text, IReadOnlyList<DiscordButton> buttons, CancellationToken ct)
    {
        lock (output) output.WriteLine("DISCORD (edit): " + text.Replace("\n", " / ") + Show(buttons));
        return Task.CompletedTask;
    }

    private static string Show(IReadOnlyList<DiscordButton> b) => b.Count == 0 ? "" : "  " + string.Join(" ", b.Select(x => "[" + x.Label + "]"));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
