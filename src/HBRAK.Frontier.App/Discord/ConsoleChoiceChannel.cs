using System.Globalization;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.App.Discord;

/// <summary>One shared reader of console lines: a question that was answered elsewhere leaves its read pending, and the next question takes it over, so no line is lost.</summary>
public sealed class ConsoleLines(TextReader input)
{
    private readonly object _lock = new();
    private Task<string?>? _pending;

    public async Task<string?> NextAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task<string?> t;
        lock (_lock) t = _pending ??= Task.Run(input.ReadLine);
        var gate = timeout == Timeout.InfiniteTimeSpan ? Task.Delay(Timeout.Infinite, ct) : Task.Delay(timeout, ct);
        try { await Task.WhenAny(t, gate).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        if (!t.IsCompleted) return null;
        lock (_lock) if (_pending == t) _pending = null;
        return await t.ConfigureAwait(false);
    }
}

/// <summary>The console as one place to answer. Yes/No questions look exactly like before: "question [y/N] ".</summary>
public sealed class ConsoleChoiceChannel(ConsoleLines lines, TextWriter output) : IChoiceChannel
{
    public string Name => "console";

    public async Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct)
    {
        bool yesNo = options.Count == 2 && options[0] == "Yes" && options[1] == "No";
        if (yesNo) output.Write(question + " [y/N] ");
        else
        {
            output.WriteLine(question);
            for (int i = 0; i < options.Count; i++) output.WriteLine($"  {(i + 1).ToString(CultureInfo.InvariantCulture)}) {options[i]}");
            output.Write($"Choose 1-{options.Count.ToString(CultureInfo.InvariantCulture)}: ");
        }
        var line = await lines.NextAsync(timeout, ct).ConfigureAwait(false);
        if (line is null) return null;
        if (yesNo) return line.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        return int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= options.Count ? n - 1 : null;
    }

    public Task ClosedAsync(string question, IReadOnlyList<string> options, string? winner, int? index)
    {
        if (winner is null) output.WriteLine("(no answer, nothing was done)");
        else if (winner != Name && index is int i) output.WriteLine($"(answered in {winner}: {options[i]})");
        return Task.CompletedTask;
    }
}

/// <summary>The old yes/no question of the app (IApprovalBroker) asked through every channel. Several channels: at most 15 minutes (the question then counts as no).</summary>
public sealed class RaceApprovalBroker(ChoiceRace race) : IApprovalBroker
{
    private static readonly IReadOnlyList<string> YesNo = ["Yes", "No"];

    public async Task<bool> AskAsync(string question, CancellationToken ct)
    {
        var timeout = race.Count > 1 ? DiscordChoices.MinimumWait : Timeout.InfiniteTimeSpan;
        return await race.ChooseAsync(question, YesNo, timeout, ct).ConfigureAwait(false) == 0;
    }
}
