using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Automation.World;

namespace HBRAK.Frontier.Automation.Safety;

/// <summary>Spec 24: events for the user. Only raised, never awaited: the safety work does not depend on them. Pilot names are data for the message only.</summary>
public sealed partial class SafetySupervisor
{
    /// <summary>Set by the host; the default hears nothing.</summary>
    public IUserEvents Events { get; set; } = NullUserEvents.Instance;

    private volatile int _hullPct = -1;
    private int? HullPercent => _hullPct is >= 0 and <= 100 ? _hullPct : null;

    private void Emit(UserEvent e) { try { Events.Raise(e); } catch (Exception) { } }

    private void EmitAttack()
    {
        try
        {
            var list = _lastShips.Where(s => s.Hostile || _attackers.ContainsKey(s.Id))
                .Select(s => s.Kind == ShipKind.Npc ? new Attacker("npc", s.Type)
                    : !string.IsNullOrWhiteSpace(s.PilotName) ? new Attacker("player", s.PilotName)
                    : new Attacker("unknown", "unknown attacker"))
                .ToList();
            if (list.Count == 0) list.Add(new Attacker("unknown", "unknown attacker"));
            Emit(new UnderAttack(list, HullPercent));
        }
        catch (Exception) { }
    }

    /// <summary>After the escape: the hull from the last vitals and the distance to the nearest attacker from a fresh list (read off the escape path).</summary>
    private void EmitFollowUp(bool escaped)
    {
        var hull = HullPercent;
        Fire(async () =>
        {
            double? km = null;
            try
            {
                var ships = await ShipsAsync().ConfigureAwait(false);
                var near = ships?.Where(s => s.Hostile || _attackers.ContainsKey(s.Id)).Where(s => s.Distance is not null).OrderBy(s => s.Distance).FirstOrDefault();
                if (near?.Distance is double d) km = d / 1000;
            }
            catch (Exception) { }
            Emit(new AttackFollowUp(escaped, HullPercent ?? hull, km));
        });
    }
}
