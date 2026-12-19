using HBRAK.Frontier.Automation.Jobs;
using HBRAK.Frontier.Automation.Safety;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;

namespace HBRAK.Frontier.Tests.Support;

public sealed class ForwardGate : ISafetyGate
{
    public ISafetyGate? Target { get; set; }
    public bool Allows(CommandIntent intent, out string reason)
    {
        if (Target == null) { reason = "no supervisor yet"; return true; }
        return Target.Allows(intent, out reason);
    }
}

/// <summary>An interruptible job for the supervisor to stop.</summary>
public sealed class FakeJobHandle : IInterruptible
{
    public string Name { get; set; } = "job";
    public IntentKind Kind { get; set; } = IntentKind.Mining;
    public int Interrupts;
    public bool Hang { get; set; }
    public Task InterruptAsync(string reason)
    {
        Interlocked.Increment(ref Interrupts);
        return Hang ? new TaskCompletionSource().Task : Task.CompletedTask;
    }
}

public sealed class SafetyRig : IDisposable
{
    public PilotRig Rig { get; }
    public SafetySupervisor Sup { get; }
    public FakeGhost Ghost => Rig.Ghost;
    private readonly CancellationTokenSource cts = new();
    public Task? Loop { get; private set; }

    public SafetyRig(Func<AutomationConfig, AutomationConfig>? configure = null, HBRAK.Frontier.Automation.World.ITribeRoster? tribe = null)
    {
        var gate = new ForwardGate();
        Rig = new PilotRig(c =>
        {
            c = c with { Safety = c.Safety with { TakeOverSeconds = 0 }, Upkeep = new[] { new UpkeepConfig(new GoalConfig("fuel", "D-Fuel", StockMeasure.TankAndCargo, 200, 1000, 1), null) } };
            return configure?.Invoke(c) ?? c;
        }, gate).Ready();
        Sup = new SafetySupervisor(Rig.Client, Rig.Ghost, Rig.Config, Rig.Time, Rig.Log, Rig.Pilot, Rig.Lease, Rig.Store, new ShipServices(Rig.Client, Rig.Config, Rig.Time), snapshots: Rig.Builder, tribe: tribe);
        gate.Target = Sup;
    }

    public void Start() => Loop = Sup.RunAsync(cts.Token);

    /// <summary>Moves the fake clock in steps while the supervisor loop runs.</summary>
    public async Task Advance(double seconds, double step = 0.25)
    {
        for (var t = 0.0; t < seconds; t += step)
        {
            await Task.Delay(1);
            Rig.Time.Advance(TimeSpan.FromSeconds(step));
        }
        await Task.Delay(2);
    }

    public async Task AdvanceUntil(Func<bool> done, double maxSeconds, double step = 0.25)
    {
        for (var t = 0.0; t < maxSeconds && !done(); t += step)
        {
            await Task.Delay(1);
            Rig.Time.Advance(TimeSpan.FromSeconds(step));
        }
    }

    public void Dispose()
    {
        cts.Cancel();
        try { Loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* the loop ends by cancellation */ }
        Rig.Dispose();
    }
}
