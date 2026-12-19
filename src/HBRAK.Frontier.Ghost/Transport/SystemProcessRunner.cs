using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace HBRAK.Frontier.Ghost.Transport;

/// <summary>Real process runner. No shell, arguments as a list, UTF-8 both ways, no window. Not used by tests.</summary>
public sealed class SystemProcessRunner : IProcessRunner
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static Process Start(string exe, IReadOnlyList<string> args, bool redirectIn)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectIn,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        if (redirectIn) psi.StandardInputEncoding = Utf8;
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = new Process { StartInfo = psi };
        p.Start();
        return p;
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    public async Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken ct)
    {
        using var p = Start(exe, args, redirectIn: true);
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            var outTask = p.StandardOutput.ReadToEndAsync(linked.Token);
            var errTask = p.StandardError.ReadToEndAsync(linked.Token);
            if (stdin is not null) await p.StandardInput.WriteAsync(stdin.AsMemory(), linked.Token).ConfigureAwait(false);
            p.StandardInput.Close();
            await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var o = await outTask.ConfigureAwait(false);
            var e = await errTask.ConfigureAwait(false);
            return new ProcessResult(p.ExitCode, o, e, false);
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            if (ct.IsCancellationRequested) throw;
            return new ProcessResult(-1, "", "", true);
        }
        catch (IOException)
        {
            Kill(p);
            if (timeoutCts.IsCancellationRequested) return new ProcessResult(-1, "", "", true);
            throw;
        }
    }

    public async IAsyncEnumerable<string> StreamLinesAsync(string exe, IReadOnlyList<string> args, [EnumeratorCancellation] CancellationToken ct)
    {
        using var p = Start(exe, args, redirectIn: false);
        try
        {
            while (true)
            {
                var line = await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                yield return line;
            }
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Kill(p);
        }
    }
}
