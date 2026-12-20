using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Automation.Jobs;

/// <summary>Swaps LUX and buys lenses at the own Relay. Each of the two steps is asked on its own; one OK is good for one command. Nothing is ever tried twice.</summary>
public sealed class LensPurchase(IGhostClient client)
{
    private const int MaxLenses = 10;              // never more in one go
    private const double MaxLux = 50_000;          // never swap more than this in one go: set your own limit

    private async Task<(double Lux, double Eve, double Rate)?> WalletAsync(CancellationToken ct)
    {
        var r = await client.ReadAsync("get_wallet", null, ct).ConfigureAwait(false);
        return r.Outcome == GhostOutcome.Ok && JobJson.Num(r.Result, "balance") is { } lux && JobJson.Num(r.Result, "eve_tokens") is { } eve && JobJson.Num(r.Result, "lux_per_eve_token") is > 0 and var rate
            ? (lux, eve, rate) : null;
    }

    public async Task<JobReport> RunAsync(long relayBall, int lenses, double evePerLens, CancellationToken ct)
    {
        if (lenses is < 1 or > MaxLenses || evePerLens is not > 0) return JobReport.Of(JobOutcome.Refused, "bad_amount", $"buys 1 to {MaxLenses} lenses, at a known price");
        if (await WalletAsync(ct).ConfigureAwait(false) is not { } w) return JobReport.Of(JobOutcome.Blocked, "no_wallet", "the balances or the exchange rate could not be read");
        double cost = lenses * evePerLens;

        if (w.Eve < cost)
        {
            double lux = Math.Ceiling((cost - w.Eve) * w.Rate * 1.02);      // 2 % for a rate that moves
            if (lux > MaxLux || lux > w.Lux) return JobReport.Of(JobOutcome.Blocked, "too_dear", $"it would take {lux:0} LUX; there is {w.Lux:0} and the limit is {MaxLux:0}");
            var swap = await client.ActAsync("exchange_currency", JobJson.Args(("to", "eve"), ("amount", lux)),
                new CommandIntent(IntentKind.User, $"swap {lux:0} LUX at {w.Rate:0.##} LUX per EVE, to buy {lenses} lens(es) at {evePerLens:0.####} EVE each"), ct).ConfigureAwait(false);
            if (swap.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Refused, "declined", "the swap was not approved");
            if (swap.Outcome != GhostOutcome.Ok) return JobReport.Of(JobOutcome.Unknown, "swap_unclear", "look at your wallet before you try again: " + JobJson.Message(swap));
            if (await WalletAsync(ct).ConfigureAwait(false) is not { } after || after.Eve < cost) return JobReport.Of(JobOutcome.Blocked, "not_enough", "swapped, but there are not enough EVE tokens for the lenses yet");
        }

        var buy = await client.ActAsync("buy_lenses", JobJson.Args(("ball_id", JobJson.Id(relayBall)), ("quantity", lenses)),
            new CommandIntent(IntentKind.User, $"buy {lenses} lens(es) at {evePerLens:0.####} EVE each, {cost:0.####} EVE in all"), ct).ConfigureAwait(false);
        if (buy.Outcome == GhostOutcome.Denied) return JobReport.Of(JobOutcome.Refused, "declined", "buying was not approved");
        return buy.Outcome == GhostOutcome.Ok
            ? JobReport.Of(JobOutcome.Done, "bought", $"bought {lenses} lens(es) for about {cost:0.####} EVE")
            : JobReport.Of(JobOutcome.Unknown, "buy_unclear", "look in the Relay before you try again: " + JobJson.Message(buy));
    }
}
