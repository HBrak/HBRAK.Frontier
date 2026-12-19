using HBRAK.Frontier.App;
using HBRAK.Frontier.App.Host;

using var cts = new CancellationTokenSource();
int pressed = 0;
Console.CancelKeyPress += (_, e) =>
{
    if (Interlocked.Increment(ref pressed) == 1) { e.Cancel = true; cts.Cancel(); }
    else Environment.Exit(ExitCodes.Stopped);
};
// closing the console window (SIGHUP) or a kill (SIGTERM) is the same as Ctrl+C. Windows ends the process as soon as the handler returns
// (and after about 5 s in any case), so the handler waits until the stop is done.
using var ended = new ManualResetEventSlim();
void Closing(System.Runtime.InteropServices.PosixSignalContext c) { c.Cancel = true; cts.Cancel(); ended.Wait(TimeSpan.FromSeconds(10)); }
using var hup = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, Closing);
using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Closing);
Console.OutputEncoding = System.Text.Encoding.UTF8;
try { return await Cli.RunAsync(args, CliEnvironment.System(), cts.Token); }
finally { ended.Set(); }
