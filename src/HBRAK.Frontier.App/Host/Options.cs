namespace HBRAK.Frontier.App.Host;

public sealed record Options(string Command, IReadOnlyList<string> Args, string? ConfigPath, bool NoColor, bool Watch, string? OutFile, string? FromFile, bool DryRun, bool Help)
{
    /// <summary>Spec 25 (<c>ui</c>): the first port to try (5317 when null), no browser, and the demo with sample data and no game.</summary>
    public int? Port { get; init; }
    public bool NoBrowser { get; init; }
    public bool Demo { get; init; }
    /// <summary>ui: start watching the ship as soon as the game is there, and again whenever a run ended by itself.</summary>
    public bool Guard { get; init; }

    public const string Usage = """
        Usage: hbrak-frontier <command> [options]
          status                          one snapshot of the ship, printed
          plan [--watch]                  dry run: tier, needs, plan, sources, next step (--watch repeats every 30 s)
          places                          known places, ores, distances, paste-ready config entries
          tiers                           all tiers with their milestone and keep checks
          capture <command> [json] [--out file]   run one read command and save its raw JSON in data/captures/
          events                          print and log game events until stopped
          baseline accept [--from <catalog.json>] show what changed in the game's command list and accept it
          replay <log folder> plan        plan from a recorded run, no game needed
          run [--dry-run]                 the orchestrator: works towards the tier goals by itself (--dry-run: shows what it would send, sends no act)
          ui [--port n] [--no-browser] [--demo] [--guard]   a page in your browser: start and stop auto mode, queue jobs like "get 5000 Iron", see what the ship does (--demo: sample data, no game; --guard: always watch the ship and keep it safe, also when no job runs)
          discord test                    sends one test message with one button to your Discord DMs (needs HBRAK_DISCORD_TOKEN and HBRAK_DISCORD_USER)
        Options for all: --config <path>  --no-color
        Exit codes: 0 ok, 1 failure, 2 bad usage or config, 3 game not available, 4 refused for safety, 130 stopped.
        """;

    /// <summary>Returns null and a message when the command line cannot be understood.</summary>
    public static Options? Parse(IReadOnlyList<string> args, out string? error)
    {
        string? err = null;
        error = null;
        string? config = null, outFile = null, from = null;
        bool noColor = false, watch = false, dry = false, help = false;
        bool noBrowser = false, demo = false, guard = false;
        int? port = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string? Value()
            {
                if (i + 1 < args.Count) return args[++i];
                err = $"Option {a} needs a value.";
                return null;
            }
            switch (a)
            {
                case "--config": config = Value(); if (err != null) { error = err; return null; } break;
                case "--out": outFile = Value(); if (err != null) { error = err; return null; } break;
                case "--from": from = Value(); if (err != null) { error = err; return null; } break;
                case "--no-color": noColor = true; break;
                case "--watch": watch = true; break;
                case "--dry-run": dry = true; break;
                case "--no-browser": noBrowser = true; break;
                case "--demo": demo = true; break;
                case "--guard": guard = true; break;
                case "--port":
                    { var v = Value(); if (err != null) { error = err; return null; } if (!int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pn) || pn is < 1 or > 65535) { error = "--port needs a number from 1 to 65535."; return null; } port = pn; }
                    break;
                case "-h":
                case "--help": help = true; break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal)) { error = $"Unknown option {a}."; return null; }
                    positional.Add(a);
                    break;
            }
        }
        if (positional.Count == 0) return new Options("", [], config, noColor, watch, outFile, from, dry, help) { Port = port, NoBrowser = noBrowser, Demo = demo, Guard = guard };
        return new Options(positional[0], positional.Skip(1).ToList(), config, noColor, watch, outFile, from, dry, help) { Port = port, NoBrowser = noBrowser, Demo = demo, Guard = guard };
    }
}
