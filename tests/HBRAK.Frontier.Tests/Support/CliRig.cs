using System.Text.Json.Nodes;
using HBRAK.Frontier.App;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Transport;
using HBRAK.Frontier.Testing;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Tests.Support;

public sealed class StubScreen : IScreen
{
    public bool Interactive => false;
    public int Width => 120;
    public int Height => 40;
    public void Clear() { }
    public void Home() { }
    public bool TryReadKey(out char key) { key = '\0'; return false; }
}

/// <summary>Runs the console host against FakeGhost in a temporary folder holding a copy of the shipped config. No game, no process.</summary>
public sealed class CliRig : IDisposable
{
    public TempDir Root { get; } = new();
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    public FakeGhost Ghost { get; }
    public StringWriter Out { get; private set; } = new();
    public StringWriter Err { get; private set; } = new();
    public int TransportCreations;
    public string ConfigFile => Path.Combine(Root.Path, "config", "automation.yaml");
    public Func<GhostTransportOptions, IGhostTransport>? Factory { get; set; }
    /// <summary>Advance the fake clock one second every few ms while a command runs (for paths that wait with a fake-time delay).</summary>
    public bool AutoAdvance { get; set; }
    public Func<string, bool> FileExists { get; set; } = _ => true;

    public CliRig(double? fuel = null, string? yaml = null)
    {
        Ghost = FakeGhost.FromSamples(Time);
        if (fuel != null) Ghost.World.Fuel = fuel.Value;
        var source = Path.Combine(Samples.FindRepoRoot(), "config");
        Directory.CreateDirectory(Path.Combine(Root.Path, "config", "tiers"));
        File.Copy(Path.Combine(source, "automation.yaml"), ConfigFile);
        foreach (var f in Directory.GetFiles(Path.Combine(source, "tiers"), "*.yaml")) File.Copy(f, Path.Combine(Root.Path, "config", "tiers", Path.GetFileName(f)));
        if (yaml != null) File.WriteAllText(ConfigFile, yaml);
    }

    /// <summary>The shipped file plus approved places for Floe, Bitumen and Lampblack.</summary>
    public static string YamlWithPlaces()
    {
        var text = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "config", "automation.yaml"));
        var place = "  places:\n    - id: home-rocks\n      solar_system_id: 30000001\n      position: [1000, 2000, 3000]\n      radius_m: 50000\n      ores: [Floe, Bitumen, Lampblack]\n      max_units_per_trip: 10\n";
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^  places:.*$", place.TrimEnd('\n'));
        // the host tests pin the numbers of spec 09, case 2 (fuel 200/1000); the shipped file now asks for 1000/2500 (C6)
        return text.Replace("minimum: 1000 ", "minimum: 200 ").Replace("target: 2500 ", "target: 1000 ");
    }

    public async Task<int> Run(string[] args, string? stdin = null, CancellationToken ct = default, bool withConfig = true)
    {
        Out = new StringWriter();
        Err = new StringWriter();
        var all = withConfig && !args.Contains("--config") ? args.Concat(new[] { "--config", ConfigFile }).ToArray() : args;
        var env = new CliEnvironment(Out, Err, new StringReader(stdin ?? ""), true, Time, Root.Path, Root.Path,
            o => { Interlocked.Increment(ref TransportCreations); return Factory != null ? Factory(o) : Ghost; }, FileExists, new StubScreen());
        var task = Cli.RunAsync(all, env, ct);
        using var stop = new CancellationTokenSource();
        var pump = AutoAdvance ? Task.Run(async () => { while (!stop.IsCancellationRequested) { await Task.Delay(5); Time.Advance(TimeSpan.FromSeconds(1)); } }) : Task.CompletedTask;
        try { return await task.WaitAsync(TimeSpan.FromSeconds(60)); }
        finally { stop.Cancel(); await pump; }
    }

    public string Text => Out.ToString();
    public string ErrText => Err.ToString();
    public string All => Text + "\n" + ErrText;

    public void AssertOnlyReads()
    {
        var effects = Ghost.CatalogCommands.ToDictionary(c => c.Name, c => c.Effect);
        foreach (var call in Ghost.Calls)
            Xunit.Assert.True(effects.TryGetValue(call.Command, out var effect) && effect == "read", $"{call.Command} is not a read command");
        Xunit.Assert.Empty(Ghost.ControlCalls);
    }

    public string[] RunLogFiles() =>
        Directory.Exists(Path.Combine(Root.Path, "logs")) ? Directory.GetFiles(Path.Combine(Root.Path, "logs"), "run*.jsonl", SearchOption.AllDirectories) : Array.Empty<string>();

    public void Dispose() => Root.Dispose();
}
