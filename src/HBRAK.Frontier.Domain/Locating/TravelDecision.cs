namespace HBRAK.Frontier.Domain.Locating;

/// <summary>The numbers of one get_cast_quote / plot.quote the decision needs.</summary>
public sealed record CastQuote(bool Castable, double? ArrivalChance, double? FuelKg, double? FuelHeldKg, double? ChargeS, double? TransitS, bool OverCapacity, string? WhyNot);

/// <summary>May the ship cast to this place? Every failed test alone gives No with its reason. Pure.</summary>
public static class TravelDecision
{
    /// <summary>
    /// A cast to a site needs a return: the fuel for both ways and the reserve, an approved place, and home as a cast target.
    /// A hop to open space (<paramref name="isHop"/>) is one way: fuel for one way, no home rule, and a null arrival chance is allowed before plotting.
    /// </summary>
    public static (bool Go, IReadOnlyList<string> Reasons) Evaluate(CastQuote q, Vitals v, AutomationConfig c, bool destinationApproved, bool homeIsCastTarget, bool isHop)
    {
        var no = new List<string>();
        if (!q.Castable) no.Add($"not castable{(q.WhyNot is { Length: > 0 } w ? ": " + w : "")}");
        if (q.OverCapacity) no.Add("over the cast capacity");
        if (q.ArrivalChance is { } a) { if (a < c.Travel.MinArrivalChance) no.Add($"arrival chance {a:0.##} is below {c.Travel.MinArrivalChance:0.##}"); }
        else if (!isHop) no.Add("arrival chance unknown");
        if (!destinationApproved) no.Add("the destination is not approved");
        if (!isHop && !homeIsCastTarget) no.Add("home is not a cast target: no way back");
        if (!c.Travel.AllowCast && !isHop) no.Add("casting not allowed in config");
        if (isHop && !c.Travel.AllowHop) no.Add("hopping not allowed in config");
        if (q.FuelKg is not { } cost) no.Add("fuel cost unknown");
        else
        {
            var held = q.FuelHeldKg ?? v.Fuel;
            var need = cost * c.Travel.FuelSafetyFactor * (isHop ? 1 : 2) + c.Safety.FuelReserveKg;
            if (held is not { } h) no.Add("fuel held unknown");
            else if (h < need) no.Add($"fuel {h:0} kg is below the {need:0} kg needed");
        }
        return (no.Count == 0, no);
    }
}
