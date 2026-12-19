using System.Diagnostics;
using HBRAK.Frontier.App.Host;

namespace HBRAK.Frontier.App.Ui;

/// <summary><c>ui</c> (spec 25): the page on 127.0.0.1. <c>--demo</c> uses a made-up session and never creates a game transport.</summary>
internal static class UiCommand
{
    public static async Task<int> RunAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        // the demo is decided here, before anything that could reach a game is built: DemoSession has no way to create one
        ISession session = o.Demo ? new DemoSession() : new RunSession(env, o);
        await using (session.ConfigureAwait(false))
        {
            WebHost host;
            try { host = await WebHost.StartAsync(session, o.Port ?? WebHost.DefaultPort, ct).ConfigureAwait(false); }
            catch (IOException e) { throw new HostException(ExitCodes.Failure, e.Message); }
            await using (host.ConfigureAwait(false))
            {
                if (o.Guard) KeepAwake();
                session.Start(ct);
                env.Out.WriteLine(o.Demo ? "Demo: made-up data, no game." : "Nothing acts before you press Auto or Run queue on the page.");
                env.Out.WriteLine("Open " + host.Url);
                env.Out.WriteLine("Press Ctrl+C to end the app.");
                if (!o.NoBrowser) TryOpen(host.Url);
                try
                {
                    if (!o.Guard) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    // stop-guard.ps1 asks with this file, so that a flight ends and the control is given back before the process goes
                    string stop = Path.Combine(env.CurrentDirectory, "data", "live", "stop");
                    while (!File.Exists(stop)) await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                if (session is RunSession real) real.Leaving = true;      // the process ends, the user did not say stop: auto mode comes back with the next start
                await session.StopAsync().ConfigureAwait(false);   // the ship first (beam off, engines off), then the page
            }
        }
        return ExitCodes.Ok;
    }

    /// <summary>The PC does not go to sleep by itself while this process guards a ship (the screen may).</summary>
    private static void KeepAwake()
    {
        if (!OperatingSystem.IsWindows()) return;
        new Thread(() =>
        {
            while (true) { try { _ = SetThreadExecutionState(0x80000001); } catch (Exception) { return; } Thread.Sleep(TimeSpan.FromSeconds(50)); }
        }) { IsBackground = true, Name = "keep-awake" }.Start();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private static void TryOpen(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { /* the link is printed anyway */ }
    }
}
