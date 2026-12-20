using System.Text.Json.Nodes;
using HBRAK.Frontier.Automation.Config;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.Places;
using HBRAK.Frontier.Automation.World;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.RunLog;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Ghost.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace HBRAK.Frontier.App.Host;

public sealed record Paths(string ConfigFile, string Root)
{
    public string BaselineFile => Path.Combine(Path.GetDirectoryName(ConfigFile)!, "ghost-baseline.json");
    public string DataDir => Path.Combine(Root, "data");
    public string LogDir => Path.Combine(Root, "logs");
    public string CapturesDir => Path.Combine(DataDir, "captures");
}

/// <summary>Everything a command needs, built once per start.</summary>
public sealed class HostContext : IAsyncDisposable
{
    public required CliEnvironment Env { get; init; }
    public required Paths Paths { get; init; }
    public required AutomationConfig Config { get; init; }
    public required IGhostTransport Transport { get; init; }          // logging transport (or replay)
    public required IGhostClient Client { get; init; }                // reads only
    public required ICatalogGuard Guard { get; init; }
    public required IRunLog Log { get; init; }
    public string CatalogJson { get; init; } = "";
    public string? RunLogPath { get; init; }
    public List<string> Warnings { get; } = new();
    public ISnapshotBuilder? Snapshots { get; set; }
    public ISurroundingsScanner? Scanner { get; set; }
    public IPlacesStore? Places { get; set; }
    public SnapshotLiveFacts Facts { get; init; } = new();                // read by the command policy, refreshed by every snapshot
    public DeferredSafetyGate Gate { get; init; } = new();
    public ApprovedIdSet ApprovedIds { get; init; } = new();
    public PausableApprovalBroker? Broker { get; init; }
    public UserEventBus Events { get; } = new();                       // spec 24: every listener (Discord, web UI) subscribes here
    public ChoiceRace Choices { get; init; } = new();                  // spec 24: every place where a question can be answered; the first answer counts
    public IControlLease? Lease { get; init; }
    public IAsyncDisposable? Owned { get; init; }

    public async ValueTask DisposeAsync()
    {
        await Transport.DisposeAsync().ConfigureAwait(false);
        if (Owned != null) await Owned.DisposeAsync().ConfigureAwait(false);
    }
}

public static class Startup
{
    public static Paths ResolvePaths(CliEnvironment env, string? configOption)
    {
        string file;
        if (configOption != null) file = Path.GetFullPath(configOption, env.CurrentDirectory);
        else
        {
            string local = Path.Combine(env.CurrentDirectory, "config", "automation.yaml");
            file = env.FileExists(local) || env.FileExists(Path.Combine(env.CurrentDirectory, "config", "automation.local.yaml"))
                ? local : Path.Combine(env.BaseDirectory, "config", "automation.yaml");
        }
        string configDir = Path.GetDirectoryName(file) ?? env.CurrentDirectory;
        string root = Path.GetFileName(configDir).Equals("config", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(configDir) ?? configDir : configDir;
        return new Paths(file, root);
    }

    /// <summary>Check 1: the config is valid. Prints issues; throws exit 2 on errors.</summary>
    public static AutomationConfig LoadConfig(CliEnvironment env, Paths paths)
    {
        var result = ConfigLoader.Load(paths.ConfigFile);
        foreach (var i in result.Issues)
            env.Error.WriteLine($"{(i.IsError ? "config error" : "config warning")}: {Text.Clean(i.Path, 120)}{(i.Line > 0 ? $" (line {i.Line})" : "")}: {Text.Clean(i.Message, 300)}");
        if (result.Config is null)
            throw new HostException(ExitCodes.Usage, $"The configuration has errors (listed above). Fix {Text.Clean(paths.ConfigFile, 200)} and start again.");
        return result.Config;
    }

    /// <summary>Checks 1-5 for commands that talk to the game.</summary>
    public enum Mode { ReadOnly, Run, DryRun }

    public static async Task<HostContext> StartLiveAsync(CliEnvironment env, Options o, CancellationToken ct, Mode mode = Mode.ReadOnly)
    {
        var paths = ResolvePaths(env, o.ConfigPath);
        var config = LoadConfig(env, paths);

        if (!env.FileExists(config.GhostExe))
            throw new HostException(ExitCodes.GameUnavailable, $"ghostprotocol.exe was not found at {Text.Clean(config.GhostExe, 200)}. Check ghost_exe in {Text.Clean(paths.ConfigFile, 200)}.");

        var options = new GhostTransportOptions(config.GhostExe, config.Program);
        IGhostTransport raw = env.TransportFactory is { } f ? f(options)
            : new ProcessGhostTransport(options, new SystemProcessRunner(), env.Time, NullLogger<ProcessGhostTransport>.Instance);
        ICatalogGuard? liveGuard = null;
        if (mode == Mode.DryRun)
        {
            var sync = new object();
            raw = new DryRunTransport(raw, () => liveGuard, line => { lock (sync) env.Out.WriteLine(line); });   // below everything else: no act can reach the game
        }
        var log = new FileRunLog(paths.LogDir, env.Time);
        var logging = new LoggingTransport(raw, log);

        string catalogJson = "";
        ICatalogGuard guard;
        var warnings = new List<string>();
        var reply = await logging.CatalogAsync(ct).ConfigureAwait(false);
        if (reply.Outcome != GhostOutcome.Ok || reply.Result is not { } res)
        {
            await logging.DisposeAsync().ConfigureAwait(false);
            await log.DisposeAsync().ConfigureAwait(false);
            throw Failures.From(reply, config.GhostExe);
        }
        catalogJson = res.GetRawText();
        string baseline = File.Exists(paths.BaselineFile) ? File.ReadAllText(paths.BaselineFile) : "";
        var real = CatalogGuard.Create(catalogJson, baseline);
        if (real.Differences.Contains("live catalog is unreadable"))
        {
            await logging.DisposeAsync().ConfigureAwait(false);
            await log.DisposeAsync().ConfigureAwait(false);
            throw new HostException(ExitCodes.Failure, "The game answered, but its command list could not be read. Update the app or try again after the game has fully started.");
        }
        guard = real;
        liveGuard = real;
        if (mode == Mode.Run && !real.ControlAllowed)
        {
            await logging.DisposeAsync().ConfigureAwait(false);
            await log.DisposeAsync().ConfigureAwait(false);
            throw new HostException(ExitCodes.Refused, "The app may only act with an accepted baseline of the game's commands. Run 'baseline accept' first (differences: " + Text.Clean(string.Join("; ", real.Differences.Take(3)), 300) + ").");
        }
        if (mode == Mode.DryRun) guard = new DryRunCatalogGuard(real);
        var diffs = new List<string>();
        foreach (var d in real.Differences)
        {
            if (d.StartsWith("no readable baseline", StringComparison.Ordinal))
                warnings.Add("No baseline of the game's commands has been accepted yet. Reads work; run 'baseline accept' before the app is allowed to act (M2).");
            else diffs.Add(Text.Clean(d, 120));
        }
        if (diffs.Count > 0)
            warnings.Add($"The game's command list differs from the accepted baseline in {diffs.Count} place(s), for example: {string.Join("; ", diffs.Take(3))}. Reads still work; check it and run 'baseline accept'.");

        var facts = new SnapshotLiveFacts();
        var gate = new DeferredSafetyGate();
        var approvedIds = new ApprovedIdSet();
        var choices = new ChoiceRace();
        choices.Add(new Discord.ConsoleChoiceChannel(new Discord.ConsoleLines(env.In), env.Out));
        var broker = new PausableApprovalBroker(new Discord.RaceApprovalBroker(choices));
        IControlLease lease = mode == Mode.DryRun ? new DryRunLease() : new ControlLease(logging, env.Time);
        var client = mode == Mode.ReadOnly ? Wrap(logging, guard, log, env, config, facts)
            : new GhostClient(logging, new CommandPolicy(new PolicyOptions(config.Approvals.SignedShipOperations, config.Approvals.PowerShip, approvedIds) { RespawnWilderness = config.Approvals.RespawnWilderness, Facts = facts }),
                guard, lease, gate, broker, log);
        var ctx = new HostContext
        {
            Gate = gate, ApprovedIds = approvedIds, Broker = broker, Choices = choices, Lease = lease,
            Env = env, Paths = paths, Config = config, Transport = logging, Client = client, Guard = guard, Log = log, CatalogJson = catalogJson, RunLogPath = log.FilePath, Owned = log, Facts = facts,
        };
        ctx.Warnings.AddRange(warnings);
        Wire(ctx);
        return ctx;
    }

    /// <summary>A recorded run instead of the game: no exe, no catalog.</summary>
    public static HostContext StartReplay(CliEnvironment env, Options o, string logPath)
    {
        var paths = ResolvePaths(env, o.ConfigPath);
        var config = LoadConfig(env, paths);
        ReplayTransport transport;
        try { transport = ReplayTransport.Load(logPath, ReplayMode.Lookup); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            throw new HostException(ExitCodes.Usage, $"The recorded run '{Text.Clean(logPath, 200)}' could not be read. Give the folder or file of a run log (logs/<date>/run.jsonl).");
        }
        var log = new NullRunLog();
        var facts = new SnapshotLiveFacts();
        var guard = new ReplayCatalogGuard();
        var ctx = new HostContext
        {
            Env = env, Paths = paths, Config = config, Transport = transport, Client = Wrap(transport, guard, log, env, config, facts), Guard = guard, Log = log, Facts = facts,
        };
        Wire(ctx);
        return ctx;
    }

    private static IGhostClient Wrap(IGhostTransport transport, ICatalogGuard guard, IRunLog log, CliEnvironment env, AutomationConfig config, SnapshotLiveFacts facts)
    {
        // the app stays read-only: nothing is approved, but the policy gets the facts and the respawn setting it needs to judge commands
        var policy = new CommandPolicy(new PolicyOptions(false, false, new HashSet<string>()) { RespawnWilderness = config.Approvals.RespawnWilderness, Facts = facts });
        var real = new GhostClient(transport, policy, guard, new NoControlLease(), new DenyAllSafetyGate(), new ConsoleApprovalBroker(env.In, env.Out), log);
        return new ReadOnlyClient(real, log);
    }

    private static void Wire(HostContext ctx)
    {
        var env = ctx.Env;
        var volumes = new FileVolumeBook(Path.Combine(ctx.Paths.DataDir, "volumes.json"));
        var names = new FileTypeNameBook(Path.Combine(ctx.Paths.DataDir, "type-names.json"));
        ctx.Places = new FilePlacesStore(Path.Combine(ctx.Paths.DataDir, "places.json"), env.Time, ctx.Config.Mining.Places);
        ctx.Snapshots = new SnapshotBuilder(ctx.Client, volumes, env.Time, ctx.Log, names, ctx.Places,
            () => HBRAK.Frontier.Automation.Recovery.FileAssetBook.At(Path.Combine(ctx.Paths.DataDir, "assets.json")).All, ctx.Facts);
        ctx.Scanner = new SurroundingsScanner(ctx.Client, env.Time, ctx.Log);
    }

    private static async Task<string?> ReadRespawnPhaseAsync(HostContext ctx, CancellationToken ct)
    {
        try
        {
            var r = await ctx.Client.ReadAsync("get_respawn_state", null, ct).ConfigureAwait(false);
            if (r.Outcome != GhostOutcome.Ok || r.Result is not { } root || root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            foreach (var key in new[] { "phase", "state", "screen" })
                if (root.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String) return v.GetString();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { }
        return null;
    }

    /// <summary>One snapshot, then check 6: configured names resolve.</summary>
    public static async Task<WorldSnapshot> SnapshotAsync(HostContext ctx, CancellationToken ct)
    {
        var result = await ctx.Snapshots!.BuildAsync(ct).ConfigureAwait(false);
        if (result.Snapshot is null)
        {
            var failure = result.Failure ?? new SnapshotFailure("unknown", "no snapshot", false);
            if (failure.Code == "no_ship") throw new HostException(ExitCodes.GameUnavailable, Failures.NoShip(await ReadRespawnPhaseAsync(ctx, ct).ConfigureAwait(false)));
            throw Failures.FromSnapshot(failure);
        }
        var issues = ConfigResolver.Check(ctx.Config, result.Snapshot);
        foreach (var i in issues)
            ctx.Env.Error.WriteLine($"{(i.IsError ? "config error" : "config note")}: {Text.Clean(i.Path, 120)}: {Text.Clean(i.Message, 300)}");
        if (issues.Any(i => i.IsError))
            throw new HostException(ExitCodes.Usage, "A name in the configuration is not known to the game (listed above). Correct it in the config and start again.");
        return result.Snapshot;
    }
}
