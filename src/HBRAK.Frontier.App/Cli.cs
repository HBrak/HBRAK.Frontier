using HBRAK.Frontier.App.Commands;
using HBRAK.Frontier.App.Host;

namespace HBRAK.Frontier.App;

public static class Cli
{
    /// <summary>Runs one command line. Returns the exit code; no stack trace reaches the screen.</summary>
    public static async Task<int> RunAsync(string[] args, CliEnvironment env, CancellationToken ct)
    {
        var o = Options.Parse(args, out var error);
        if (o is null)
        {
            env.Error.WriteLine(error);
            env.Error.WriteLine(Options.Usage);
            return ExitCodes.Usage;
        }
        if (o.Help || o.Command.Length == 0)
        {
            (o.Help ? env.Out : env.Error).WriteLine(Options.Usage);
            return o.Help ? ExitCodes.Ok : ExitCodes.Usage;
        }
        try
        {
            return o.Command switch
            {
                "status" => await Commands.Commands.StatusAsync(env, o, ct).ConfigureAwait(false),
                "plan" => await Commands.Commands.PlanAsync(env, o, ct).ConfigureAwait(false),
                "places" => await Commands.Commands.PlacesAsync(env, o, ct).ConfigureAwait(false),
                "tiers" => await Commands.Commands.TiersAsync(env, o, ct).ConfigureAwait(false),
                "capture" => await Commands.Commands.CaptureAsync(env, o, ct).ConfigureAwait(false),
                "events" => await Commands.Commands.EventsAsync(env, o, ct).ConfigureAwait(false),
                "baseline" => await Commands.Commands.BaselineAsync(env, o, ct).ConfigureAwait(false),
                "replay" => await Commands.Commands.ReplayAsync(env, o, ct).ConfigureAwait(false),
                "run" => await Commands.RunCommand.RunAsync(env, o, ct).ConfigureAwait(false),
                "discord" => await Discord.DiscordCommand.RunAsync(env, o, ct).ConfigureAwait(false),
                "ui" => await Ui.UiCommand.RunAsync(env, o, ct).ConfigureAwait(false),
                _ => Unknown(env, o.Command),
            };
        }
        catch (HostException e)
        {
            env.Error.WriteLine(e.Message);
            return e.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Stopped;
        }
        catch (Exception e)
        {
            env.Error.WriteLine("Something unexpected went wrong. Nothing was sent to the game except reads; details are in the run log (logs folder).");
            try { Directory.CreateDirectory("logs"); File.AppendAllText(Path.Combine("logs", "errors.txt"), $"{DateTimeOffset.Now:O} {e}\n"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return ExitCodes.Failure;
        }
    }

    private static int Unknown(CliEnvironment env, string command)
    {
        env.Error.WriteLine($"Unknown command '{Text.Clean(command, 40)}'.");
        env.Error.WriteLine(Options.Usage);
        return ExitCodes.Usage;
    }
}
