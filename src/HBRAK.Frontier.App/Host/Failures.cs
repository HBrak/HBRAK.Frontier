using System.Text.RegularExpressions;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.App.Host;

/// <summary>Turns a refused or failed reply into one sentence for the user and an exit code.</summary>
internal static partial class Failures
{
    [GeneratedRegex(@"scope[s]?\W+['""]?([a-z_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScopeName();

    /// <summary>The state of a missing ship and the next action. <paramref name="phase"/> is the respawn phase from get_respawn_state, if it could be read.</summary>
    public static string NoShip(string? phase)
    {
        string p = (phase ?? "").ToLowerInvariant();
        if (p.Contains("death", StringComparison.Ordinal) || p.Contains("dead", StringComparison.Ordinal) || p.Contains("destroyed", StringComparison.Ordinal))
            return "Your ship was lost. The death screen is up: respawn in the game, then try again.";
        if (p.Length > 0 && !p.Contains("none", StringComparison.Ordinal) && !p.Contains("alive", StringComparison.Ordinal))
            return $"You have no ship right now (respawn state: {Text.Clean(phase, 40)}). Finish the respawn in the game, then try again.";
        return "You have no ship right now. If it was lost, respawn in the game; otherwise log in with your character. Then try again.";
    }

    public static HostException From(GhostReply r, string exePath = "")
    {
        string code = r.Error?.Code ?? "";
        string message = Text.Clean(r.Error?.Message, 200);
        switch (r.Outcome)
        {
            case GhostOutcome.NoClient:
                return new HostException(ExitCodes.GameUnavailable, "Start EVE Frontier and log in to your character.");
            case GhostOutcome.AmbiguousClient:
                return new HostException(ExitCodes.GameUnavailable, "More than one game client is running. Close the others.");
            case GhostOutcome.Denied:
                return new HostException(ExitCodes.Refused, $"The safety policy refused this: {message}.");
            case GhostOutcome.WaitTimeout:
                return new HostException(ExitCodes.Failure, "The game did not answer in time. Check that it is not paused or loading, then try again.");
            case GhostOutcome.ProtocolMismatch:
                return new HostException(ExitCodes.Failure, "ghostprotocol.exe answered in a way this app does not know. Update the app or the game.");
        }
        if (code == "exe_not_found")
            return new HostException(ExitCodes.GameUnavailable, $"ghostprotocol.exe was not found{(exePath.Length > 0 ? " at " + exePath : "")}. Check ghost_exe in config/automation.yaml.");
        if (code == "timeout")
            return new HostException(ExitCodes.Failure, "The game did not answer in time. Check that it is not paused or loading, then try again.");
        string all = (code + " " + message).ToLowerInvariant();
        if (code is "pairing_refused" or "cooling_down" || all.Contains("cooling", StringComparison.Ordinal))
        {
            var sec = Regex.Match(code + " " + message, @"(\d+(?:\.\d+)?)\s*(?:s\b|sec)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string wait = sec.Success ? $"wait {sec.Groups[1].Value} seconds" : "wait a little";
            return new HostException(ExitCodes.GameUnavailable, $"The game refused the pairing request and is cooling down: {wait}, then try again.");
        }
        if (code == "not_paired")
            return new HostException(ExitCodes.GameUnavailable, "This program is not paired with the game. Open the in-game GHOST PROTOCOL window, pair 'hbrak-frontier' and grant its scopes, then try again.");
        if (code == "no_ship")
            return new HostException(ExitCodes.GameUnavailable, NoShip(null));
        if (all.Contains("scope", StringComparison.Ordinal))
        {
            var m = ScopeName().Match(code + " " + message);
            string scope = m.Success ? $"the '{m.Groups[1].Value}' scope" : "a scope";
            return new HostException(ExitCodes.GameUnavailable, $"This program lacks {scope}. Add it in the in-game GHOST PROTOCOL window, then try again.");
        }
        if (all.Contains("pair", StringComparison.Ordinal) || all.Contains("unknown program", StringComparison.Ordinal) || all.Contains("not registered", StringComparison.Ordinal))
            return new HostException(ExitCodes.GameUnavailable, "This program is not paired with the game. Open the in-game GHOST PROTOCOL window, pair 'hbrak-frontier' and grant its scopes, then try again.");
        return code switch
        {
            "ship_not_loaded" or "no_character" => new HostException(ExitCodes.GameUnavailable, "Your character is not in a ship yet. Log in and wait until the ship is loaded, then try again."),
            _ => new HostException(ExitCodes.Failure, $"The game refused the request ({code}): {message}"),
        };
    }

    public static HostException FromSnapshot(HBRAK.Frontier.Automation.World.SnapshotFailure f)
    {
        string msg = Text.Clean(f.Message, 200);
        if (f.IsDrift)
            return new HostException(ExitCodes.Failure, $"The game's data no longer looks as this app expects ({msg}). Update the app; the details are in the run log.");
        return f.Code switch
        {
            "NoClient" or "no_client" => new HostException(ExitCodes.GameUnavailable, "Start EVE Frontier and log in to your character."),
            "AmbiguousClient" or "ambiguous_client" => new HostException(ExitCodes.GameUnavailable, "More than one game client is running. Close the others."),
            "no_ship" => new HostException(ExitCodes.GameUnavailable, NoShip(null)),
            "ship_not_loaded" or "no_character" => new HostException(ExitCodes.GameUnavailable, "Your character is not in a ship yet. Log in and wait until the ship is loaded, then try again."),
            "policy" or "read_only" => new HostException(ExitCodes.Refused, $"The safety policy refused a read: {msg}."),
            _ => From(new GhostReply(GhostOutcome.GameRefused, null, new GhostError(f.Code, f.Message, ""), TimeSpan.Zero)),
        };
    }
}
