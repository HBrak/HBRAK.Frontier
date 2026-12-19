namespace HBRAK.Frontier.Ghost.Transport;

/// <summary>Seam for tests. Implementations kill the process tree on timeout and on cancellation (then throw OperationCanceledException).
/// A process that cannot be started throws <see cref="System.ComponentModel.Win32Exception"/> or <see cref="FileNotFoundException"/>.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken ct);
    IAsyncEnumerable<string> StreamLinesAsync(string exe, IReadOnlyList<string> args, CancellationToken ct);   // ends when the process exits
}
