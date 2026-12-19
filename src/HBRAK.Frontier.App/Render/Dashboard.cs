using System.Globalization;
using HBRAK.Frontier.App.Commands;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.App.Render;

/// <summary>`plan --watch`: a fixed screen redrawn each second on a real console, plain text blocks otherwise.</summary>
internal static class Dashboard
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAsync(HostContext ctx, PlanService svc, CancellationToken ct)
    {
        var env = ctx.Env;
        var screen = env.Screen;
        bool fancy = screen is { Interactive: true } && !env.OutputRedirected && screen.Width >= 80 && screen.Height >= 24;
        var messages = new List<string>();
        void Say(string m)
        {
            messages.Add($"{env.Time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {m}");
            if (messages.Count > 8) messages.RemoveAt(0);
        }
        foreach (var w in ctx.Warnings) Say(w);

        PlanView? view = null;
        var nextRefresh = env.Time.GetUtcNow();
        bool first = true;
        if (fancy) screen!.Clear();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var now = env.Time.GetUtcNow();
                bool force = false;
                if (fancy && screen!.TryReadKey(out char key))
                {
                    if (key == 'q') return ExitCodes.Ok;
                    if (key == 'r') force = true;
                }
                if (force || now >= nextRefresh)
                {
                    try
                    {
                        var before = view?.Tier.TierId;
                        view = await svc.RunAsync(ct).ConfigureAwait(false);
                        Say(before != null && before != view.Tier.TierId ? $"tier changed: {before} -> {view.Tier.TierId}" : "refreshed from the game");
                        if (!fancy) PrintBlock(env, view);
                    }
                    catch (HostException e) when (!first)
                    {
                        view = null;       // the old plan describes a ship that is gone: never keep showing it
                        Say(e.Message);
                        if (!fancy) env.Out.WriteLine(e.Message);
                    }
                    first = false;
                    nextRefresh = env.Time.GetUtcNow() + Refresh;
                }
                if (fancy)
                {
                    int left = (int)Math.Max(0, (nextRefresh - env.Time.GetUtcNow()).TotalSeconds);
                    if (view != null) Draw(screen!, env.Out, view, messages, left);
                    else DrawMessages(screen!, env.Out, messages, left);
                }
                await Task.Delay(TimeSpan.FromSeconds(fancy ? 1 : 1), env.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Stopped;
        }
    }

    private static void DrawMessages(IScreen screen, TextWriter outw, List<string> messages, int secondsToRefresh)
    {
        var lines = new List<string> { $"HBRAK Frontier   DRY RUN   no plan to show   next refresh in {secondsToRefresh} s", "", "MESSAGES:" };
        foreach (var m in messages) lines.Add("  " + m);
        while (lines.Count < screen.Height - 1) lines.Add("");
        lines = lines.Take(screen.Height - 1).ToList();
        lines.Add("R = refresh   Q = quit");
        screen.Home();
        int w = Math.Max(10, screen.Width - 1);
        foreach (var l in lines)
        {
            string t = Text.Clean(l, 1000);
            outw.WriteLine(t.Length >= w ? t[..w] : t.PadRight(w));
        }
    }

    private static void PrintBlock(CliEnvironment env, PlanView view)
    {
        env.Out.WriteLine($"--- {view.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} ---");
        foreach (var l in PlanText.Full(view)) env.Out.WriteLine(l);
        env.Out.Flush();
    }

    private static void Draw(IScreen screen, TextWriter outw, PlanView v, List<string> messages, int secondsToRefresh)
    {
        var lines = new List<string>
        {
            $"HBRAK Frontier   DRY RUN   {v.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}   next refresh in {secondsToRefresh} s",
            PlanText.Header(v.World),
            $"TIER {v.TierIndex + 1} of {v.TierCount}: {Text.Clean(v.Tier.TierId, 40)} \"{Text.Clean(v.TierTitle, 60)}\"",
            "  Milestone: " + PlanText.Checks(v.Tier.Milestone),
        };
        if (v.Tier.Enter.Any(e => e.Truth != Truth.True)) lines.Add("  Entry not met: " + PlanText.Checks(v.Tier.Enter));
        var jobs = v.World.Facilities.Select(f => f.Job == null ? $"{Text.Clean(f.Name, 30)}: {(f.Online ? "idle" : "offline")}"
            : $"{Text.Clean(f.Name, 30)}: {f.Job.State.ToString().ToLowerInvariant()}{(f.Job.SecondsLeft is double s ? $", {Text.N(s, 0)} s left" : "")}").ToList();
        lines.Add("JOBS: " + (jobs.Count == 0 ? "no facilities" : string.Join("; ", jobs)));
        lines.Add("STOCK:");
        foreach (var g in v.Plan.Plan.Goals)
            lines.Add($"  {Text.Clean(g.GoalId, 30),-14} have {Text.N(g.Have)}  min {Text.N(g.Minimum)}  target {Text.N(g.Target)}  {g.State}");
        lines.Add($"  Fuel {(v.World.Vitals.Fuel is double f ? Text.One(f) : "?")} kg   Hold {Text.One(v.World.Containers.Sum(c => c.Used))} / {Text.One(v.World.Containers.Sum(c => c.Capacity))} m3");
        lines.Add((v.Tier.Requests.Count > 0 ? "REQUEST: " + v.Tier.Requests[0].Action : "NEXT STEP: " + v.Next.Text));
        lines.Add("MESSAGES:");
        foreach (var m in messages) lines.Add("  " + m);
        while (lines.Count < screen.Height - 1) lines.Add("");
        lines = lines.Take(screen.Height - 1).ToList();
        lines.Add("R = refresh   Q = quit      (dry run: nothing is sent to the game except reads)");
        screen.Home();
        int w = Math.Max(10, screen.Width - 1);
        foreach (var l in lines)
        {
            string t = Text.Clean(l, 1000);
            outw.WriteLine(t.Length >= w ? t[..w] : t.PadRight(w));
        }
    }
}
