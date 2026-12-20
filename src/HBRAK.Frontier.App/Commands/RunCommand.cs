using System.Globalization;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Automation.Flight;
using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Automation.Recovery;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.App.Commands;

/// <summary>The messages of the orchestrator as plain lines with the time. A status line is printed only when it changes.</summary>
internal sealed class ConsoleFeed(CliEnvironment env) : IUserFeed
{
    private readonly object _lock = new();
    private string _status = "";

    private void Line(string prefix, string text)
    {
        lock (_lock) env.Out.WriteLine($"{env.Time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {prefix}{Text.Clean(text, 600)}");
    }

    public void Info(string text) => Line("", text);
    public void Alert(string key, string text) { _ = key; Line("ASK: ", text); }
    public void Status(string line)
    {
        lock (_lock) { if (line == _status) return; _status = line; }
        Line("", line);
    }
}

/// <summary>The gate of a dry run: nothing is sent anyway, so the intended acts may get as far as the transport and be printed.</summary>
internal sealed class OpenGate : ISafetyGate
{
    public bool Allows(CommandIntent intent, out string reason) { reason = ""; return true; }
}

internal static class RunCommand
{
    public static async Task<int> RunAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        bool dry = o.DryRun;
        await using var ctx = await Startup.StartLiveAsync(env, o, ct, dry ? Startup.Mode.DryRun : Startup.Mode.Run).ConfigureAwait(false);
        foreach (var w in ctx.Warnings) env.Error.WriteLine("warning: " + w);
        await Startup.SnapshotAsync(ctx, ct).ConfigureAwait(false);   // fails early when no ship or a configured name is unknown

        ShowApprovals(ctx, env, dry);
        if (!dry)
        {
            env.Out.Write("Start with these goals and approvals? [y/N] ");
            var answer = env.In.ReadLine();
            if (answer is null || !answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase))
            {
                env.Out.WriteLine("Nothing was started.");
                return ExitCodes.Ok;
            }
            if (!await ctx.Lease!.ClaimAsync(ct).ConfigureAwait(false))
                throw new HostException(ExitCodes.Refused, "The control of the ship was not granted (another controller may hold it, or the scope 'control' is missing in the in-game GHOST PROTOCOL window).");
        }

        var time = env.Time;
        var (supervisor, orchestrator) = await RunGraph.BuildAsync(ctx, time, new ConsoleFeed(env), dry, null, ct).ConfigureAwait(false);
        ctx.Gate.Attach(dry ? new OpenGate() : supervisor);

        using var runCts = new CancellationTokenSource();   // not linked to ct: Ctrl+C stops the ship first, then the run (see ctrlStop)
        bool userStopped = false;
        async Task StopAsync()
        {
            userStopped = true;
            await supervisor.StopByUserAsync().ConfigureAwait(false);
            runCts.Cancel();
        }
        Task ctrlStop = Task.CompletedTask;
        using var reg = ct.Register(() => ctrlStop = StopAsync());

        await using var discord = Discord.DiscordHost.Start(env, ctx, dry, new Discord.DiscordCommands(supervisor.TakeOver, StopAsync, orchestrator.ParkAndStop, () => { supervisor.Resume(); orchestrator.NotifyUserAnswer(); }) { Flee = () => supervisor.Flee() }, ctx.Events, ctx.Choices);
        var supTask = supervisor.RunAsync(runCts.Token);
        if (dry)
        {
            var until = time.GetUtcNow() + TimeSpan.FromSeconds(20);
            while (supervisor.Status.Level != SafetyLevel.Clear && time.GetUtcNow() < until && !ct.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromMilliseconds(200), time, ct).ConfigureAwait(false);
        }
        env.Out.WriteLine(dry ? "DRY RUN: the app shows what it would do; nothing is sent to the game except reads." : "Running. S = stop, T = take over, R = resume, P = park and stop.");
        var keys = env.Screen is { Interactive: true } && !dry ? KeysAsync(env, ctx, supervisor, orchestrator, StopAsync, runCts.Token) : Task.CompletedTask;

        RunEnd end;
        try
        {
            try { end = await orchestrator.RunAsync(runCts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                env.Error.WriteLine("The run failed unexpectedly: " + Text.Clean(e.Message, 300) + ". The ship may still be doing what it was told; check the game.");
                end = new RunEnd("the run failed: " + e.Message, false);
            }
            finally { runCts.Cancel(); }
            try { await Task.WhenAll(supTask, keys).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        finally
        {
            // the stop (gate closed, lasers off, jobs interrupted) is finished before the control is given back
            try { await ctrlStop.ConfigureAwait(false); } catch (Exception) { }
            if (!dry && ctx.Lease is not null) await ctx.Lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        env.Out.WriteLine("Run ended: " + Text.Clean(end.Reason, 300));
        if (userStopped || ct.IsCancellationRequested) return ExitCodes.Stopped;
        return end.Ok ? ExitCodes.Ok : end.Reason.StartsWith("safety stopped", StringComparison.Ordinal) ? ExitCodes.Refused : ExitCodes.Failure;
    }

    private static async Task KeysAsync(CliEnvironment env, HostContext ctx, ISafetySupervisor supervisor, Orchestrator orchestrator, Func<Task> stop, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (ctx.Broker is { Asking: false } && env.Screen!.TryReadKey(out char key))
                {
                    switch (key)
                    {
                        case 's': case 'q': await stop().ConfigureAwait(false); return;
                        case 't': supervisor.TakeOver(); break;
                        case 'r': supervisor.Resume(); orchestrator.NotifyUserAnswer(); break;
                        case 'p': orchestrator.ParkAndStop(); break;
                    }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), env.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static void ShowApprovals(HostContext ctx, CliEnvironment env, bool dry)
    {
        var c = ctx.Config;
        var tw = env.Out;
        tw.WriteLine(dry ? "DRY RUN with these goals and approvals:" : "The app will act on its own with these goals and approvals:");
        foreach (var u in c.Upkeep)
            tw.WriteLine($"  upkeep {Text.Clean(u.Goal.Id, 30)}: {Text.Clean(u.Goal.Item, 40)} minimum {Text.N(u.Goal.Minimum)}, target {Text.N(u.Goal.Target)}{(u.FromTier != null ? ", from tier " + Text.Clean(u.FromTier, 30) : "")}");
        tw.WriteLine("  reserves: " + (c.Reserves.Count == 0 ? "none" : string.Join(", ", c.Reserves.Select(r => $"{Text.Clean(r.Item, 30)} {Text.N(r.Keep)}"))));
        if (c.Mining.Mode == PlaceMode.Rules)
        {
            var r = c.Mining.Rules;
            tw.WriteLine($"  mining rules (no approval per rock): the app chooses rocks itself; max trip fuel {(r is null ? "default" : Text.N(r.MaxTripFuelKg) + " kg")}, {(r is { MaxDistanceM: > 0 } ? "max distance " + Text.N(r.MaxDistanceM ?? 0) + " m" : "no fixed distance limit (growing rings around home)")}, never next to a threat, looks 30 km short first, the fuel reserve and the way back are kept.");
            if (c.Mining.Places.Count > 0) tw.WriteLine("  preferred places: " + string.Join(", ", c.Mining.Places.Select(p => $"{Text.Clean(p.Id, 30)} [{string.Join(", ", p.Ores.Select(x => Text.Clean(x, 20)))}]")));
        }
        else tw.WriteLine("  mining places: " + (c.Mining.Places.Count == 0 ? "none approved (the app asks per rock)" : string.Join(", ", c.Mining.Places.Select(p => $"{Text.Clean(p.Id, 30)} [{string.Join(", ", p.Ores.Select(x => Text.Clean(x, 20)))}]"))) + "; mode approved");
        tw.WriteLine($"  approvals: signed ship operations {(c.Approvals.SignedShipOperations ? "yes" : "no")}, main power {(c.Approvals.PowerShip ? "yes" : "no")}, respawn in the Wilderness {(c.Approvals.RespawnWilderness ? "yes" : "no")}");
        tw.WriteLine("  The tier files add their own stock goals; a blueprint entry is approval to consume materials for it. Trade, jettison, detach, merge and money always ask.");
    }
}
