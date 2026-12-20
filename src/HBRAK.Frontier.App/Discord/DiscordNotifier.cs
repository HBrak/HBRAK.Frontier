using System.Globalization;
using System.Security.Cryptography;
using HBRAK.Frontier.Automation.Orchestration;

namespace HBRAK.Frontier.App.Discord;

/// <summary>Remembers the last tier that was announced, so that a restart does not announce it again.</summary>
public interface ITierMemory { string? Get(); void Set(string tierId); }

/// <summary>What the buttons of attack, start and idle messages do (keys T, S, P, R of the console).</summary>
public sealed record DiscordCommands(Action TakeOver, Func<Task> Stop, Action Park, Action Resume) { public Action Flee { get; init; } = () => { }; }

/// <summary>Turns user events into messages: what is sent, what is put together, how often. Never waits for Discord; never throws into the caller.</summary>
public sealed class DiscordNotifier
{
    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AttackWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AttackEpisode = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ProblemAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProblemRepeat = TimeSpan.FromHours(1);
    private const int HourCap = 20;

    private enum Kind { Routine, Milestone }
    private sealed record Pending(string Text, IReadOnlyList<DiscordButton> Buttons);
    private sealed class Episode
    {
        public DateTimeOffset Started, Last;
        public Dictionary<string, (string Label, int Count)> Counts = new();
        public int? Hull;
        public Task<long?>? Message;
        public bool WindowOpen = true;
    }
    private sealed class Problem { public DateTimeOffset First; public DateTimeOffset? Sent; public string Text = ""; public ITimer? Timer; }

    private readonly DiscordSender _sender;
    private readonly TimeProvider _time;
    private readonly QuietHours? _quiet;
    private readonly ITierMemory _tiers;
    private readonly DiscordCommands _commands;
    private readonly Action<string> _log;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
    private readonly object _lock = new();

    private readonly List<Pending> _pending = [];
    private readonly List<string> _held = [];
    private readonly List<DateTimeOffset> _sent = [];
    private readonly Dictionary<long, string> _commandMessages = new();   // message id -> text
    private readonly Dictionary<string, Problem> _problems = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tribeTold = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRoutine = DateTimeOffset.MinValue;
    private DateTimeOffset _noticeUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _lastDeath = DateTimeOffset.MinValue;
    private ITimer? _flushTimer, _quietTimer;
    private Episode? _episode;
    private bool _takenOver, _ended;
    private int _dropped;

    public DiscordNotifier(DiscordSender sender, TimeProvider time, string? quietHours, ITierMemory tiers, DiscordCommands commands, Action<string> log)
    {
        _sender = sender;
        _time = time;
        _quiet = QuietHours.Parse(quietHours);
        _tiers = tiers;
        _commands = commands;
        _log = log;
    }

    private DateTimeOffset Now => _time.GetUtcNow();
    private DateTimeOffset Local => _time.GetLocalNow();

    private IReadOnlyList<DiscordButton> Cmd(params (string Key, string Label, bool Danger)[] b)
        => b.Select(x => new DiscordButton($"c:{_token}:{x.Key}", x.Label, x.Danger)).ToList();
    private IReadOnlyList<DiscordButton> FleeButton => Cmd(("F", "Flee now", true), ("T", "Take over", false));
    private IReadOnlyList<DiscordButton> ParkButton => Cmd(("P", "Park and stop", false));

    public void OnEvent(UserEvent e)
    {
        try { Handle(e); } catch (Exception ex) { _log("Discord: an event could not be handled (" + ex.GetType().Name + ")."); }
    }

    private void Handle(UserEvent e)
    {
        // the page starts run after run with the same Discord: a new event after the end of one belongs to the next (live 2026-12-19: the bot stayed silent)
        if (e is not HBRAK.Frontier.Automation.Orchestration.RunEnded) lock (_lock) _ended = false;
        switch (e)
        {
            case RunStarted s: RunStarted(s); break;
            case RunEnded r: RunEnded(r); break;
            case WentIdle i: Routine("Idle, main power off. Waiting for: " + DiscordText.Plain(i.Reason, 200) + ".", Kind.Routine, ParkButton); break;
            case WentActive a: Routine(DiscordText.Plain(a.Text, 200), Kind.Routine); break;
            case UnderAttack u: Attack(u); break;
            case AttackFollowUp f: FollowUp(f); break;
            case TierChanged t: Tier(t); break;
            case ShipLost l: Death(DiscordText.Plain(l.Text, 200)); break;
            case ShipRecovered r: Routine(DiscordText.Plain(r.Text, 200), Kind.Routine); break;
            case TribeMemberHostile m:
                { bool first; lock (_lock) first = _tribeTold.Add(m.Name); if (first) Routine((string.IsNullOrWhiteSpace(m.Name) ? "A member" : DiscordText.Plain(m.Name)) + " of your tribe attacked: no friend any more.", Kind.Routine); break; }
            case SearchFinished s:
                Routine(s.Found ? "Found " + DiscordText.Plain(s.What) + (s.Detail is null ? "." : ", " + DiscordText.Plain(s.Detail)) : "Search for " + DiscordText.Plain(s.What) + " ended: " + DiscordText.Plain(s.Detail ?? "nothing found") + ".", Kind.Routine); break;
            case Activity a: Doing(a.Text, a.EndsAt); break;
            case BaseEvent b: Routine(DiscordText.Plain(b.Text, 200), Kind.Routine); break;
            case ProblemOpened p: ProblemOpened(p); break;
            case ProblemClosed c: lock (_lock) { if (_problems.Remove(c.Key, out var pr)) pr.Timer?.Dispose(); } break;
            case PlayerNear n:
                Urgent(Lines(
                    n.AggressiveBefore ? "Another player is near, and they were aggressive before: leaving." : "Another player is near.",
                    "Pilot: " + (n.Name.Length > 0 ? n.Name : "unknown"),
                    "Distance: " + (n.DistanceM / 1000).ToString("0", CultureInfo.InvariantCulture) + " km",
                    n.Ship.Length > 0 ? "Ship: " + n.Ship : "",
                    n.AggressiveBefore ? "" : "I check every second and leave at once if they target or attack you."), n.AggressiveBefore ? [] : FleeButton);
                break;
            case SafetyNote sn: Routine(Lines(sn.Text.Split('\n')), Kind.Routine); break;
            case ConnectionLost c: Routine(DiscordText.Plain(c.Text, 200), Kind.Routine); break;
            case ServerShutdown s:
                Routine(Lines("Server shutdown announced.", "When: " + _time.GetLocalNow().AddSeconds(s.SecondsLeft).ToString("HH:mm", CultureInfo.InvariantCulture) + $", in {Math.Max(0, s.SecondsLeft / 60)} min",
                    "Plan: work goes on until 5 minutes before, then a safe and cool place, power off."), Kind.Routine);
                break;
            case BaselineChanged b: Routine(DiscordText.Plain(b.Text, 200), Kind.Routine); break;
        }
    }

    // ---------------------------------------------------------------- routing

    private const int ActivityCap = 10;
    private readonly Dictionary<string, DateTimeOffset> _doing = new(StringComparer.Ordinal);

    /// <summary>What the app is doing now: the same line not again within 30 minutes, ten an hour, none in the quiet hours, and never so many that the rest is held back.</summary>
    private void Doing(string text, DateTimeOffset? endsAt = null)
    {
        lock (_lock)
        {
            var now = Now;
            foreach (var old in _doing.Where(d => now - d.Value > TimeSpan.FromHours(1)).Select(d => d.Key).ToList()) _doing.Remove(old);
            if (_quiet is not null && _quiet.IsQuiet(Local) || _doing.Count >= ActivityCap || _sent.Count(t => now - t <= TimeSpan.FromHours(1)) >= HourCap - 5) return;
            if (_doing.TryGetValue(text, out var at) && now - at < TimeSpan.FromMinutes(30)) return;
            _doing[text] = now;
        }
        Routine(DiscordText.Plain(text, 200) + (endsAt is { } e ? " Ready " + DiscordText.Countdown(e) : ""), Kind.Routine);
    }

    private void Routine(string text, Kind kind, IReadOnlyList<DiscordButton>? buttons = null)
    {
        lock (_lock)
        {
            if (_ended) return;
            var now = Now;
            if (_quiet is not null && _quiet.IsQuiet(Local))
            {
                if (_held.Count < 30) _held.Add(text);
                _quietTimer ??= _time.CreateTimer(_ => QuietEnded(), null, _quiet.UntilEnd(Local) + TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                return;
            }
            _sent.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            if (_sent.Count >= HourCap && kind == Kind.Routine)
            {
                _dropped++;
                if (now >= _noticeUntil)
                {
                    _noticeUntil = _sent.Count > 0 ? _sent[0] + TimeSpan.FromHours(1) : now + TimeSpan.FromHours(1);
                    SendNow($"More than {HourCap.ToString(CultureInfo.InvariantCulture)} messages in an hour: only attacks, death, questions and milestones until {TimeZoneInfo.ConvertTime(_noticeUntil, _time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture)}.", [], true);
                }
                return;
            }
            _pending.Add(new Pending(text, buttons ?? []));
            if (now - _lastRoutine >= Spacing && _pending.Count == 1) FlushLocked();
            else _flushTimer ??= _time.CreateTimer(_ => { lock (_lock) { _flushTimer?.Dispose(); _flushTimer = null; if (!_ended) FlushLocked(); } }, null, _lastRoutine + Spacing - now > TimeSpan.Zero ? _lastRoutine + Spacing - now : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushLocked()
    {
        if (_pending.Count == 0) return;
        var text = string.Join("\n", _pending.Select(p => p.Text));
        var buttons = _pending.LastOrDefault(p => p.Buttons.Count > 0)?.Buttons ?? [];
        _pending.Clear();
        _lastRoutine = Now;
        SendNow(text, buttons, true);
    }

    private void QuietEnded()
    {
        lock (_lock)
        {
            _quietTimer?.Dispose();
            _quietTimer = null;
            if (_ended || _held.Count == 0) return;
            var text = "While you were away:\n" + string.Join("\n", _held);
            _held.Clear();
            _pending.Add(new Pending(text, []));
            FlushLocked();
        }
    }

    /// <summary>Counts the message and queues it. Caller holds the lock.</summary>
    private Task<long?> SendNow(string text, IReadOnlyList<DiscordButton> buttons, bool routine)
    {
        _sent.Add(Now);
        var task = _sender.SendAsync(text, buttons, routine);
        if (buttons.Count > 0 && buttons[0].Id.StartsWith("c:", StringComparison.Ordinal))
            _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully && t.Result is long id) lock (_lock) _commandMessages[id] = text; }, TaskScheduler.Default);
        return task;
    }

    private void Urgent(string text, IReadOnlyList<DiscordButton>? buttons = null)
    {
        lock (_lock) { if (!_ended) SendNow(text, buttons ?? [], false); }
    }

    // ---------------------------------------------------------------- events

    private void RunStarted(RunStarted s)
    {
        string? previous = _tiers.Get();
        _tiers.Set(s.TierId);
        Routine(DiscordText.Plain(s.Text, 300), Kind.Milestone, ParkButton);
        if (previous is not null && previous != s.TierId) Routine($"Milestone: tier {DiscordText.Plain(s.TierId, 30)} (before: tier {DiscordText.Plain(previous, 30)}).", Kind.Milestone);
    }

    private void Tier(TierChanged t)
    {
        if (_tiers.Get() == t.TierId) return;
        _tiers.Set(t.TierId);
        Routine((t.FellBack ? "Back to tier " : "Milestone: tier ") + DiscordText.Plain(t.TierId, 30) + (t.FellBack ? ", why: " : ". ") + DiscordText.Plain(t.Reason, 250), Kind.Milestone);
    }

    /// <summary>One fact per line (user, 2026-12-19). Every line is data: escaped on its own.</summary>
    private static string Lines(params string[] lines) => string.Join("\n", lines.Select(l => l.Trim()).Where(l => l.Length > 0).Select(l => DiscordText.Plain(char.ToUpperInvariant(l[0]) + l[1..], 200)));

    private void RunEnded(RunEnded r)
    {
        List<long> open;
        lock (_lock)
        {
            if (_ended) return;
            var why = r.Reason.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.Replace("safety stopped the run: ", "")).ToArray();
            _pending.Add(new Pending(why.Length <= 1 ? "Run ended: " + DiscordText.Plain(why.FirstOrDefault() ?? r.Reason, 200) + "." : Lines(["Run ended.", .. why]), []));
            if (_quiet is not null && _quiet.IsQuiet(Local)) _pending.RemoveRange(0, _pending.Count - 1);
            FlushLocked();
            _ended = true;
            open = [.. _commandMessages.Keys];
            _commandMessages.Clear();
            foreach (var p in _problems.Values) p.Timer?.Dispose();
            _problems.Clear();
            _flushTimer?.Dispose();
            _flushTimer = null;
            _quietTimer?.Dispose();
            _quietTimer = null;
        }
        foreach (var id in open) _ = _sender.EditAsync(id, "(this message's buttons are gone: the run has ended)", [], true);
    }

    private void Death(string text)
    {
        lock (_lock)
        {
            if (Now - _lastDeath < TimeSpan.FromSeconds(60)) return;
            _lastDeath = Now;
        }
        Urgent("SHIP LOST: " + text);
    }

    private void ProblemOpened(ProblemOpened p)
    {
        lock (_lock)
        {
            if (_ended) return;
            var now = Now;
            if (!_problems.TryGetValue(p.Key, out var pr))
            {
                pr = new Problem { First = now, Text = p.Text };
                _problems[p.Key] = pr;
                string key = p.Key;
                pr.Timer = _time.CreateTimer(_ => ProblemDue(key), null, ProblemAfter, Timeout.InfiniteTimeSpan);
                return;
            }
            pr.Text = p.Text;
        }
        ProblemDue(p.Key);
    }

    private void ProblemDue(string key)
    {
        string? text;
        lock (_lock)
        {
            text = null;
            if (_ended || !_problems.TryGetValue(key, out var pr)) return;
            var now = Now;
            if (now - pr.First < ProblemAfter || (pr.Sent is { } s && now - s < ProblemRepeat)) return;
            pr.Sent = now;
            text = pr.Text;
        }
        Routine("Needs you: " + DiscordText.Plain(text, 300), Kind.Milestone);
    }

    // ---------------------------------------------------------------- attacks

    private void Attack(UnderAttack u)
    {
        Episode ep;
        bool first = false;
        string text;
        lock (_lock)
        {
            if (_ended) return;
            var now = Now;
            if (_episode is null || now - _episode.Last > AttackEpisode) { _episode = new Episode { Started = now }; first = true; }
            ep = _episode;
            ep.Last = now;
            if (u.HullPercent is int h) ep.Hull = h;
            bool grew = false;
            foreach (var g in u.Attackers.GroupBy(a => a.Kind + "|" + a.Name))
            {
                var a = g.First();
                int n = g.Count();
                string label = a.Kind switch { "npc" => DiscordText.Plain(a.Name, 60) + " (NPC)", "player" => DiscordText.Plain(a.Name, 60) + " (player)", _ => "unknown attacker" };
                if (!ep.Counts.TryGetValue(g.Key, out var old) || old.Count < n) { ep.Counts[g.Key] = (label, n); grew = true; }
            }
            if (!first && (!ep.WindowOpen || !grew)) return;
            if (!first && now - ep.Started > AttackWindow) { ep.WindowOpen = false; return; }
            text = AttackText(ep);
            if (first)
            {
                ep.Message = SendNow(text, Cmd(("T", "Take over", false), ("S", "Stop", true)), false);
                var started = ep;
                _time.CreateTimer(_ => { lock (_lock) started.WindowOpen = false; }, null, AttackWindow, Timeout.InfiniteTimeSpan);
                return;
            }
        }
        _ = EditAttackAsync(ep, text);
    }

    private static string AttackText(Episode ep)
    {
        var who = string.Join(", ", ep.Counts.Values.Select(v => v.Label == "unknown attacker" ? v.Label : $"{v.Count.ToString(CultureInfo.InvariantCulture)} {v.Label}"));
        return $"UNDER ATTACK by {who}{(ep.Hull is int h ? $", hull {h.ToString(CultureInfo.InvariantCulture)} %" : "")}. Leaping away.";
    }

    private async Task EditAttackAsync(Episode ep, string text)
    {
        try
        {
            var id = ep.Message is null ? null : await ep.Message.ConfigureAwait(false);
            if (id is long m) await _sender.EditAsync(m, text, Cmd(("T", "Take over", false), ("S", "Stop", true))).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private void FollowUp(AttackFollowUp f)
    {
        Episode? ep;
        lock (_lock) ep = _episode;
        string hull = f.HullPercent is int h ? $", hull {h.ToString(CultureInfo.InvariantCulture)} %" : "";
        string dist = f.DistanceKm is double d ? $", {d.ToString("0", CultureInfo.InvariantCulture)} km away" : "";
        Urgent(f.Escaped ? "Escaped" + hull + dist : "Could not escape" + hull);
        if (ep?.Message is { } msg) _ = RemoveButtonsAsync(msg, AttackText(ep) + " (over)");
    }

    private async Task RemoveButtonsAsync(Task<long?> message, string text)
    {
        try
        {
            if (await message.ConfigureAwait(false) is long id)
            {
                lock (_lock) _commandMessages.Remove(id);
                await _sender.EditAsync(id, text, []).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
    }

    // ---------------------------------------------------------------- button commands

    /// <summary>True when the click was one of our command buttons and was accepted.</summary>
    public bool TryCommand(DiscordClick click)
    {
        var p = click.ButtonId.Split(':');
        if (p.Length != 3 || p[0] != "c") return false;
        string? text;
        lock (_lock)
        {
            if (p[1] != _token || !_commandMessages.TryGetValue(click.MessageId, out text)) { _ = Reply(click, "This question is closed"); return true; }
            if (p[2] == "R" && !_takenOver) return true;
            if (p[2] == "T") _takenOver = true;
            if (p[2] is "R" or "F") _takenOver = false;
            if (p[2] is "S" or "P" or "R" or "T" or "F") _commandMessages.Remove(click.MessageId);
        }
        string done = p[2] switch { "T" => "Take over", "S" => "Stop", "P" => "Park and stop", "F" => "Flee now", _ => "Resume" };
        _ = Task.Run(async () =>
        {
            try
            {
                switch (p[2])
                {
                    case "T": _commands.TakeOver(); break;
                    case "S": await _commands.Stop().ConfigureAwait(false); break;
                    case "P": _commands.Park(); break;
                    case "F": _commands.Flee(); break;
                    case "R": _commands.Resume(); break;
                }
            }
            catch (Exception) { }
        });
        _ = _sender.EditAsync(click.MessageId, text + "\n(" + done + " pressed)", []);
        if (p[2] == "T") Urgent("You are flying now. The app sends no flight commands until you press Resume.", Cmd(("R", "Resume", false)));
        return true;
    }

    private static Task Reply(DiscordClick c, string text) => c.Reply?.Invoke(text) ?? Task.CompletedTask;
}
