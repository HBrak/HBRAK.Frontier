using System.Globalization;
using System.Text.Json;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Power, refuelling and the tier 1 needs BringOnline and LoadCharge (spec 14).</summary>
public sealed class ShipServices : IShipServices
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly int[] AnchorTypes = [99419, 99000];

    private readonly IGhostClient _client;
    private readonly AutomationConfig _config;
    private readonly TimeProvider _time;
    private string? _otherFuel;                 // set once the game said other_fuel: no second try this session

    public ShipServices(IGhostClient client, AutomationConfig config, TimeProvider? time = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _time = time ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ needs

    public bool CanHandle(BuildNeed need) => need.Kind is NeedKind.BringOnline or NeedKind.LoadCharge;

    public bool IsFlyingJob(BuildNeed need) => false;

    public Task<JobReport> RunAsync(BuildNeed need, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(need);
        var intent = new CommandIntent(IntentKind.Build, $"{need.Kind}: {need.ItemName}", need.Id);
        return need.Kind switch
        {
            NeedKind.BringOnline => EnsurePowerCore(need.TargetId is { } id ? [id] : [], intent, ct),
            NeedKind.LoadCharge => LoadChargeAsync(need, intent, ct),
            _ => Task.FromResult(JobReport.Of(JobOutcome.Refused, "unsupported_need", $"{need.Kind} is not handled here"))
        };
    }

    public Task<JobReport> LoadLensAsync(BuildNeed need, CommandIntent mining, CancellationToken ct) => LoadChargeAsync(need, mining, ct, swap: true);

    // ------------------------------------------------------------------ power

    private volatile bool _resting;
    public bool Resting { get => _resting; set => _resting = value; }

    public Task<JobReport> EnsurePowerAsync(IReadOnlyList<long> facilityIds, CancellationToken ct) =>
        _resting ? Task.FromResult(JobReport.Of(JobOutcome.Blocked, "resting", "the ship rests with its power off")) :
        EnsurePowerCore(facilityIds, new CommandIntent(IntentKind.Safety, "power on or off: never held back by Conserve or Hold"), ct);

    private async Task<JobReport> EnsurePowerCore(IReadOnlyList<long> facilityIds, CommandIntent intent, CancellationToken ct)
    {
        var rows = await JobReads.ModulesAsync(_client, ct).ConfigureAwait(false);
        if (rows is null) return JobReport.Of(JobOutcome.Blocked, "read_failed", "list_modules could not be read");
        var named = rows.Where(m => facilityIds.Contains(m.Id)).ToList();
        string Need() => named.FirstOrDefault(m => !m.Online)?.Name is { Length: > 0 } n ? n : (named.FirstOrDefault()?.Name ?? "the facility");
        JobReport NeedPower() => JobReport.Of(JobOutcome.Blocked, "need_power", $"Switch on main power, the generator and {Need()} in the ship management view.");

        // 1. main power
        var abil = await _client.ReadAsync("list_abilities", null, ct).ConfigureAwait(false);
        var powered = abil.Outcome == GhostOutcome.Ok ? JobJson.Bool(abil.Result, "ship_powered") : null;
        powered ??= rows.Any(m => m.Online) && !rows.Any(m => string.Equals(m.OfflineReason, "Main power is off", StringComparison.OrdinalIgnoreCase));
        if (powered == false)
        {
            var p = await _client.ActAsync("set_ship_power", JobJson.Args(("on", true)), intent, ct).ConfigureAwait(false);
            if (p.Outcome != GhostOutcome.Ok) return Declined(p, NeedPower());
            rows = await WaitOnline(facilityIds, ct).ConfigureAwait(false) ?? rows;
        }

        // 2. what is still offline: the Fuel Bay, the generator, then the facilities
        var targets = Targets(rows, facilityIds);
        foreach (var m in targets.Where(m => !m.Online && m.HasSwitch))
        {
            var s = await _client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(m.Id)), ("online", true)), intent, ct).ConfigureAwait(false);
            if (s.Outcome != GhostOutcome.Ok) return Declined(s, NeedPower());
            rows = await WaitOnline(facilityIds, ct) ?? rows;
        }

        // 3. an Anchor that is online is switched off
        foreach (var a in rows.Where(m => m.Online && m.HasSwitch && AnchorTypes.Contains(m.TypeId)))
        {
            var s = await _client.ActAsync("set_module_online", JobJson.Args(("module_id", JobJson.Id(a.Id)), ("online", false)), intent, ct).ConfigureAwait(false);
            if (s.Outcome != GhostOutcome.Ok) return Declined(s, NeedPower());
        }

        var still = Targets(rows, facilityIds).Where(m => !m.Online).ToList();
        if (still.Count == 0) return JobReport.Of(JobOutcome.Done, "powered", "main power, the Fuel Bay, the generator and the facilities are online");
        var why = still[0].OfflineReason ?? "no reason given";
        var low = why.Contains("power", StringComparison.OrdinalIgnoreCase) && why.Contains("not enough", StringComparison.OrdinalIgnoreCase)
                  || why.Contains("insufficient", StringComparison.OrdinalIgnoreCase) || why.Contains("overload", StringComparison.OrdinalIgnoreCase);
        return JobReport.Of(JobOutcome.Blocked, "offline", $"{still[0].Name} stays offline: {why}" + (low ? " (the power output is too small)" : ""));
    }

    private static JobReport Declined(GhostReply r, JobReport needPower) =>
        r.Outcome is GhostOutcome.Denied or GhostOutcome.NoClient or GhostOutcome.AmbiguousClient
            ? needPower
            : JobReport.Of(JobOutcome.Blocked, JobJson.Code(r) is { Length: > 0 } c ? c : "need_power", $"{JobJson.Message(r)}. " + needPower.Message);

    private static IEnumerable<ModuleRow> Targets(IReadOnlyList<ModuleRow> rows, IReadOnlyList<long> facilityIds) =>
        rows.Where(m => m.Name.Contains("Fuel Bay", StringComparison.OrdinalIgnoreCase))
            .Concat(rows.Where(m => m.Group.Equals("Power Generator", StringComparison.OrdinalIgnoreCase)))
            .Concat(rows.Where(m => facilityIds.Contains(m.Id)))
            .DistinctBy(m => m.Id);

    /// <summary>Reads list_modules every second for up to 10 s, until every target is online.</summary>
    private async Task<IReadOnlyList<ModuleRow>?> WaitOnline(IReadOnlyList<long> facilityIds, CancellationToken ct)
    {
        IReadOnlyList<ModuleRow>? last = null;
        for (var i = 0; i <= 10; i++)
        {
            if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
            var rows = await JobReads.ModulesAsync(_client, ct).ConfigureAwait(false);
            if (rows is null) continue;
            last = rows;
            if (Targets(rows, facilityIds).All(m => m.Online || !m.HasSwitch)) break;
        }
        return last;
    }

    // ------------------------------------------------------------------ charges

    private async Task<JobReport> LoadChargeAsync(BuildNeed need, CommandIntent intent, CancellationToken ct, bool swap = false)
    {
        if (need.TargetId is not { } moduleId) return JobReport.Of(JobOutcome.Refused, "no_module", "the need names no module");
        var rows = await JobReads.ModulesAsync(_client, ct).ConfigureAwait(false);
        if (!swap && rows?.FirstOrDefault(m => m.Id == moduleId) is { HasCharge: true })
            return JobReport.Of(JobOutcome.Done, "loaded", "a charge is already loaded");

        var lc = await _client.ReadAsync("list_charges", JobJson.Args(("module_id", JobJson.Id(moduleId))), ct).ConfigureAwait(false);
        if (lc.Outcome != GhostOutcome.Ok) return JobReport.Of(JobOutcome.Blocked, JobJson.Code(lc), $"list_charges: {JobJson.Message(lc)}");
        // swap: the caller found the loaded lens worn or spent; load_charge puts it back into cargo, nothing is thrown away
        if (!swap && JobJson.Get(lc.Result, "charge") is not null) return JobReport.Of(JobOutcome.Done, "loaded", "a charge is already loaded");

        var available = JobJson.Arr(lc.Result, "available")
            .Select(a => (Type: JobJson.Int(a, "type_id"), Name: JobJson.Str(a, "type_name") ?? "", Qty: JobJson.Num(a, "quantity") ?? 1))
            .Where(a => a.Type is not null && a.Qty > 0).ToList();
        int? chosen;
        if (string.Equals(need.ItemName, "any", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(need.ItemName))
            chosen = available.OrderBy(a => a.Type).Select(a => a.Type).FirstOrDefault();
        else
            chosen = available.Where(a => a.Type == need.TypeId || string.Equals(a.Name, need.ItemName, StringComparison.OrdinalIgnoreCase)).Select(a => a.Type).FirstOrDefault();
        if (chosen is not { } type) return JobReport.Of(JobOutcome.Blocked, "no_charge", $"no {(string.IsNullOrWhiteSpace(need.ItemName) ? "charge" : need.ItemName)} in cargo fits module {moduleId}");

        var load = await _client.ActAsync("load_charge", JobJson.Args(("module_id", JobJson.Id(moduleId)), ("type_id", type)), intent, ct).ConfigureAwait(false);
        switch (JobJson.Classify(load))
        {
            case Reply.Ok: break;
            case Reply.Refused:
                return JobReport.Of(JobJson.Code(load) is "none_in_cargo" ? JobOutcome.Blocked : JobOutcome.Refused,
                    JobJson.Code(load) is "none_in_cargo" ? "no_charge" : JobJson.Code(load), $"load_charge: {JobJson.Message(load)}");
            case Reply.Unknown: break;                                    // verify by reading below, never repeat
            default: return JobReport.Of(JobOutcome.Blocked, JobJson.Code(load), $"load_charge was not sent: {JobJson.Message(load)}");
        }
        for (var i = 0; i <= 10; i++)
        {
            if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
            var after = await JobReads.ModulesAsync(_client, ct).ConfigureAwait(false);
            if (after?.FirstOrDefault(m => m.Id == moduleId) is { HasCharge: true } && (!swap || await LensIsGoodAsync(moduleId, ct).ConfigureAwait(false))) return JobReport.Of(JobOutcome.Done, "loaded", $"charge {type} loaded");
        }
        return JobReport.Of(JobOutcome.Unknown, "charge_unconfirmed", $"load_charge was sent but module {moduleId} shows no charge within 10 s");
    }

    private async Task<bool> LensIsGoodAsync(long moduleId, CancellationToken ct)
    {
        var lc = await _client.ReadAsync("list_charges", JobJson.Args(("module_id", JobJson.Id(moduleId))), ct).ConfigureAwait(false);
        if (lc.Outcome != GhostOutcome.Ok || JobJson.Get(lc.Result, "charge") is not { } charge) return false;
        return (JobJson.Num(charge, "health") ?? 1) >= _config.Mining.MinLensHealth;
    }

    // ------------------------------------------------------------------ fuel

    public async Task<JobReport> RefuelAsync(double maxKg, CancellationToken ct)
    {
        if (_otherFuel is { } held) return JobReport.Of(JobOutcome.Blocked, "other_fuel", held);
        var v = await _client.ReadAsync("get_vitals", null, ct, CallPriority.Safety).ConfigureAwait(false);
        if (v.Outcome != GhostOutcome.Ok || JobJson.Num(v.Result, "fuel") is not { } fuel || JobJson.Num(v.Result, "fuel_capacity") is not { } cap)
            return JobReport.Of(JobOutcome.Blocked, "read_failed", "get_vitals could not be read");
        if (fuel >= _config.Safety.RefuelBelowKg) return JobReport.Of(JobOutcome.Done, "tank_ok", $"the tank holds {Fmt(fuel)} kg, enough");
        var cargo = await JobReads.CargoAsync(_client, ct).ConfigureAwait(false);
        var stack = cargo?.Items.Where(i => i.IsFuel && i.Quantity > 0).OrderByDescending(i => i.Quantity).FirstOrDefault();
        if (stack is null) return JobReport.Of(JobOutcome.Blocked, "no_fuel", "the cargo holds no fuel");
        var amount = Math.Floor(Math.Min(maxKg, Math.Min(cap - fuel, cargo!.Items.Where(i => i.TypeId == stack.TypeId).Sum(i => i.Quantity))));
        if (amount < 1) return JobReport.Of(JobOutcome.Done, "tank_full", "the tank is full");

        var intent = new CommandIntent(IntentKind.Safety, "refuel", null, CallPriority.Safety);
        GhostReply reply;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40), _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
        {
            try { reply = await _client.ActAsync("refuel", JobJson.Args(("type_id", stack.TypeId), ("amount", (long)amount)), intent, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { reply = new GhostReply(GhostOutcome.WaitTimeout, null, new GhostError("timeout", "refuel took over 40 s", ""), TimeSpan.FromSeconds(40)); }
        }
        switch (JobJson.Classify(reply))
        {
            case Reply.Refused:
                var code = JobJson.Code(reply);
                if (code == "tank_full") return JobReport.Of(JobOutcome.Done, "tank_full", "the tank is full");
                if (code == "other_fuel")
                {
                    _otherFuel = $"The tank holds another fuel than {stack.Name}: {JobJson.Message(reply)}. Load the right fuel yourself; the app will not try again this session.";
                    return JobReport.Of(JobOutcome.Blocked, "other_fuel", _otherFuel);
                }
                return JobReport.Of(JobOutcome.Refused, code, $"refuel: {JobJson.Message(reply)}");
            case Reply.Denied:
            case Reply.NotSent:
                return JobReport.Of(JobOutcome.Blocked, JobJson.Code(reply), $"refuel was not sent: {JobJson.Message(reply)}");
        }
        // Ok (amount null and pending are normal) or unknown (timeout): read the tank, never repeat.
        for (var i = 0; i <= 30; i++)
        {
            if (i > 0) await Task.Delay(Second, _time, ct).ConfigureAwait(false);
            var now = await _client.ReadAsync("get_vitals", null, ct, CallPriority.Safety).ConfigureAwait(false);
            if (now.Outcome == GhostOutcome.Ok && JobJson.Num(now.Result, "fuel") is { } f && f > fuel + 0.5)
                return JobReport.Of(JobOutcome.Done, "refuelled", $"the tank rose by {Fmt(f - fuel)} kg to {Fmt(f)} kg");
        }
        return JobReport.Of(JobOutcome.Unknown, "refuel_unconfirmed", "the tank did not rise within 30 s; read it again before deciding");
    }

    private static string Fmt(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
}
