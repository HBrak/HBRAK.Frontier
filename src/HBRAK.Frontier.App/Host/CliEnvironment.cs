using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;

namespace HBRAK.Frontier.App.Host;

/// <summary>What the screen can do. Kept small so that tests can run without a console.</summary>
public interface IScreen
{
    bool Interactive { get; }
    int Width { get; }
    int Height { get; }
    void Clear();
    void Home();
    bool TryReadKey(out char key);
}

/// <summary>Everything the host takes from its surroundings, so that a test can replace it.</summary>
public sealed record CliEnvironment(
    TextWriter Out,
    TextWriter Error,
    TextReader In,
    bool OutputRedirected,
    TimeProvider Time,
    string CurrentDirectory,
    string BaseDirectory,
    Func<GhostTransportOptions, IGhostTransport>? TransportFactory,
    Func<string, bool> FileExists,
    IScreen? Screen)
{
    /// <summary>Sends the pairing request (spec 25). null in tests: nothing is ever started by accident.</summary>
    public IProcessRunner? PairRunner { get; init; }

    public static CliEnvironment System() => new(
        Console.Out, Console.Error, Console.In, Console.IsOutputRedirected, TimeProvider.System,
        Directory.GetCurrentDirectory(), AppContext.BaseDirectory, null, File.Exists, Console.IsOutputRedirected ? null : new SystemScreen())
    { PairRunner = new SystemProcessRunner() };
}

internal sealed class SystemScreen : IScreen
{
    public bool Interactive => !Console.IsOutputRedirected && !Console.IsInputRedirected;
    public int Width { get { try { return Console.WindowWidth; } catch (IOException) { return 0; } } }
    public int Height { get { try { return Console.WindowHeight; } catch (IOException) { return 0; } } }
    public void Clear() { try { Console.Clear(); } catch (IOException) { } }
    public void Home() { try { Console.SetCursorPosition(0, 0); } catch (Exception e) when (e is IOException or ArgumentOutOfRangeException) { } }
    public bool TryReadKey(out char key)
    {
        key = '\0';
        try
        {
            if (!Console.KeyAvailable) return false;
            var k = Console.ReadKey(true);
            key = k.Key == ConsoleKey.Escape ? 'q' : char.ToLowerInvariant(k.KeyChar);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }
}

/// <summary>A failure the user can act on: one sentence and an exit code. The stack trace never reaches the screen.</summary>
public sealed class HostException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int GameUnavailable = 3;
    public const int Refused = 4;
    public const int Stopped = 130;
}
