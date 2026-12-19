using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Automation.Orchestration;

namespace HBRAK.Frontier.App.Discord;

/// <summary>Questions with one button per answer. A click counts only from the configured user, in the DM, on a message with an open question.
/// Something that gives away for good (jettison, detach, merge, trade) needs a second click on "Sure".</summary>
public sealed partial class DiscordChoices(DiscordSender sender, TimeProvider time, Action<string> log) : IChoiceChannel
{
    public static readonly TimeSpan MinimumWait = TimeSpan.FromMinutes(15);

    [GeneratedRegex(@"\b(jettison|detach|merge|trade|throw away|throw out|destroy|scrap)", RegexOptions.IgnoreCase)]
    private static partial Regex Irreversible();

    private sealed class Open(string id, string question, IReadOnlyList<string> options, bool sure)
    {
        public readonly string Id = id;
        public readonly string Question = question;
        public readonly IReadOnlyList<string> Options = options;
        public readonly bool NeedsSure = sure;
        public long MessageId;
        public bool Confirming;
        public bool Done;
        public bool Announced;
        public readonly TaskCompletionSource<int?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);
    private readonly List<Open> _finished = [];

    public string Name => "Discord";

    public static bool IsIrreversible(string question) => Irreversible().IsMatch(question);

    private static int NegativeIndex(IReadOnlyList<string> o)
    {
        for (int i = 0; i < o.Count; i++) if (o[i].Equals("No", StringComparison.OrdinalIgnoreCase) || o[i].StartsWith("Cancel", StringComparison.OrdinalIgnoreCase) || o[i].StartsWith("Stop", StringComparison.OrdinalIgnoreCase)) return i;
        return o.Count - 1;
    }

    private static IReadOnlyList<DiscordButton> Buttons(string id, IReadOnlyList<string> options)
        => options.Select((o, i) => new DiscordButton($"q:{id}:{i}", DiscordText.Plain(o, 70), false)).ToList();

    public async Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout < MinimumWait) timeout = MinimumWait;
        var q = new Open(Convert.ToHexString(RandomNumberGenerator.GetBytes(6)), question, options, IsIrreversible(question));
        lock (_lock) _open[q.Id] = q;
        try
        {
            var id = await sender.SendAsync("QUESTION: " + DiscordText.Plain(question, 1500), Buttons(q.Id, options), false).ConfigureAwait(false);
            if (id is null) return null;
            lock (_lock) q.MessageId = id.Value;
            using var tcts = new CancellationTokenSource(timeout, time);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, tcts.Token);
            using var reg = cts.Token.Register(() => q.Answer.TrySetResult(null));
            return await q.Answer.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) { q.Done = true; _open.Remove(q.Id); _finished.Add(q); if (_finished.Count > 50) _finished.RemoveAt(0); }
        }
    }

    public async Task ClosedAsync(string question, IReadOnlyList<string> options, string? winner, int? index)
    {
        Open? q;
        lock (_lock) { q = _finished.LastOrDefault(x => x.Question == question && !x.Announced); if (q is not null) q.Announced = true; }
        if (q is null || q.MessageId == 0) return;
        string result = winner is null || index is null ? "No answer, did nothing." : $"Answer: {DiscordText.Plain(options[index.Value], 70)} (from {winner}).";
        await sender.EditAsync(q.MessageId, "QUESTION (closed): " + DiscordText.Plain(question, 1500) + "\n" + result, []).ConfigureAwait(false);
    }


    /// <summary>Called for every click on a button whose id starts with "q:". The caller has already checked user and DM.</summary>
    public void Click(DiscordClick c)
    {
        var p = c.ButtonId.Split(':');
        Open? q;
        lock (_lock) { _open.TryGetValue(p.Length > 1 ? p[1] : "", out q); if (q is not null && q.MessageId != c.MessageId) q = null; }
        if (q is null || q.Done || p.Length != 3) { Closed(c); return; }
        lock (_lock)
        {
            if (p[2] == "n") { Resolve(q, NegativeIndex(q.Options)); return; }
            bool sure = p[2].StartsWith('s');
            if (!int.TryParse(sure ? p[2][1..] : p[2], out int idx) || idx < 0 || idx >= q.Options.Count) return;
            if (q.NeedsSure && !sure && idx != NegativeIndex(q.Options))
            {
                q.Confirming = true;
                _ = sender.EditAsync(q.MessageId, "SURE? " + DiscordText.Plain(q.Question, 1500) + "\nYou chose: " + DiscordText.Plain(q.Options[idx], 70) + ". This cannot be undone.",
                    [new DiscordButton($"q:{q.Id}:s{idx}", "Sure", true), new DiscordButton($"q:{q.Id}:n", "Cancel")]);
                return;
            }
            if (q.NeedsSure && !sure && idx == NegativeIndex(q.Options)) { Resolve(q, idx); return; }
            Resolve(q, idx);
        }
    }

    private void Resolve(Open q, int idx)
    {
        q.Done = true;
        q.Answer.TrySetResult(idx);
    }

    private void Closed(DiscordClick c)
    {
        log("Discord: a click on a closed question was ignored.");
        if (c.Reply is { } r) _ = r("This question is closed");
    }
}
