using System.Runtime.CompilerServices;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.Tests.Support;

public sealed record RunnerCall(string Exe, IReadOnlyList<string> Args, string? Stdin, TimeSpan Timeout);

/// <summary>Stand-in for the process seam (spec 03): no process is ever started.</summary>
public sealed class FakeProcessRunner : IProcessRunner
{
    private readonly object gate = new();
    private readonly List<RunnerCall> calls = new();
    private readonly List<RunnerCall> streams = new();

    public Func<RunnerCall, CancellationToken, Task<ProcessResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new ProcessResult(0, "{}", "", false));

    public Func<RunnerCall, CancellationToken, IAsyncEnumerable<string>> StreamHandler { get; set; } = (_, _) => Lines();

    public IReadOnlyList<RunnerCall> Calls { get { lock (gate) return calls.ToList(); } }
    public IReadOnlyList<RunnerCall> Streams { get { lock (gate) return streams.ToList(); } }

    public Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken ct)
    {
        var call = new RunnerCall(exe, args.ToList(), stdin, timeout);
        lock (gate) calls.Add(call);
        return Handler(call, ct);
    }

    public IAsyncEnumerable<string> StreamLinesAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var call = new RunnerCall(exe, args.ToList(), null, TimeSpan.Zero);
        lock (gate) streams.Add(call);
        return StreamHandler(call, ct);
    }

    public static async IAsyncEnumerable<string> Lines(params string[] lines)
    {
        foreach (var l in lines) yield return l;
        await Task.CompletedTask;
    }

    /// <summary>Yields the lines, then waits for the gate before ending (the child "stays alive").</summary>
    public static async IAsyncEnumerable<string> LinesThenWait(Task gate, [EnumeratorCancellation] CancellationToken ct, params string[] lines)
    {
        foreach (var l in lines) yield return l;
        await gate.WaitAsync(ct).ConfigureAwait(false);
    }

    public static ProcessResult Exit(int code, string stdout = "", string stderr = "") => new(code, stdout, stderr, false);
}

public static class Settling
{
    /// <summary>Lets background tasks run. Uses real scheduling only, no waiting for time to pass on any fake clock.</summary>
    public static async Task Settle(int rounds = 30)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Task.Yield();
            await Task.Delay(1);
        }
    }

    public static async Task WaitFor(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("timed out waiting for condition");
            await Task.Delay(2);
        }
    }
}
