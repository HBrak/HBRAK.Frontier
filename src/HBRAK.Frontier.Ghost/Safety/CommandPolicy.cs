using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Ghost.Safety;

/// <summary>Default-deny policy. Rule order: wallet/jump, read, not used, table, otherwise deny. (Rule 1, unknown command, is the client's: it has no CatalogCommand.)</summary>
public sealed class CommandPolicy
{
    private readonly PolicyOptions _o;

    public CommandPolicy(PolicyOptions o) => _o = o;

    // Scope observe, but they act or change the game: never.
    private static readonly HashSet<string> NeverAllowed = new(StringComparer.Ordinal)
    {
        "answer_prompt", "skip_tutorial", "restart_tutorial", "press_key", "open_view", "deposit_fuel", "set_structure_online",
        "jump", "jump_gate",
    };

    private static readonly HashSet<string> UserOnlyAsk = new(StringComparer.Ordinal)
    {
        "build_structure", "deposit_items", "jettison", "jettison_industry_items", "dismantle_structure", "self_destruct", "repackage_item", "sell_to_trader",
        "cancel_construction",
    };

    /// <summary>Commands that must always be attempted: no control, safety-gate or lease checks.</summary>
    public static bool IsAlwaysAttempted(string command) => command is "stop_mining" or "stop" or "clear_route" or "cast_abort" or "cancel_docking";

    /// <summary>C2: also true for deactivate_module on the Leap (a beam or Leap can always be released).</summary>
    public bool IsAlwaysAttempted(string command, JsonObject args)
        => IsAlwaysAttempted(command) || (command == "deactivate_module" && IsLeapArg(args));

    private bool IsRepairArg(JsonObject args) => TryId(args, "module_id", out var id) && _o.Facts is { } f && f.IsRepairer(id);

    private bool IsLeapArg(JsonObject args) => TryId(args, "module_id", out var id) && _o.Facts is { } f && f.IsLeap(id);

    /// <summary>Any integral JSON number (whatever CLR type backs it) or a decimal string.</summary>
    private static bool TryId(JsonObject args, string key, out long id)
    {
        id = 0;
        if (!args.TryGetPropertyValue(key, out var n) || n is not JsonValue v) return false;
        var raw = v.ToJsonString();
        if (raw.Length > 1 && raw[0] == '"') raw = raw[1..^1];
        if (long.TryParse(raw, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out id)) return true;
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d) && Math.Abs(d) < 9007199254740992d) { id = (long)d; return true; }
        return false;
    }

    private static bool TryIndex(JsonObject args, string key, out long idx) => TryId(args, key, out idx) && idx >= 0;

    public PolicyDecision Decide(CatalogCommand c, JsonObject args, CommandIntent intent)
    {
        var name = c.Name;
        if (name == "buy_lenses" || name == "exchange_currency" && args["to"]?.ToString() == "eve")
            return intent.Kind == IntentKind.User ? Ask($"{name} spends from your wallet") : Deny($"{name} is only for a purchase you approve");
        if (c.Scope == "wallet" || NeverAllowed.Contains(name))
            return Deny($"{name} is never allowed (wallet scope, signing or changes the game from an observe scope)");
        if (c.Effect == "read")
            return new PolicyDecision(Verdict.Allow, "read", false);
        if (!UsedCommands.Commands.Contains(name))
            return Deny($"{name} is not a command this app uses");

        var kind = intent.Kind;
        var approved = intent.GoalId is not null && _o.ApprovedIds.Contains(intent.GoalId);
        var buildApproved = kind == IntentKind.Build && approved;

        switch (name)
        {
            case "start_job":
                if (kind != IntentKind.Production) return Deny("start_job is only for Production");
                if (!approved) return Deny("start_job needs an approved goal id");
                return HasRuns(args) ? Allow("production job with explicit runs") : Deny("start_job needs an explicit runs >= 1");
            case "collect_output":
                return kind == IntentKind.Production ? Allow("collect production output") : Deny("collect_output is only for Production");
            case "stop_job":
                if (kind is not (IntentKind.Production or IntentKind.Safety)) return Deny("stop_job is only for Production or Safety");
                return IsNowFalseOrAbsent(args) ? Allow("graceful stop") : Ask("stop_job with now=true discards the job");
            case "set_ship_power":
                return _o.PowerShip ? Allow("ship power is approved") : Ask("switching ship power needs approval");
            case "set_module_online":
            case "refuel":
                return _o.SignedShipOperations ? Allow("signed ship operations are approved") : Ask($"{name} may be signed on chain");
            case "load_charge":
            case "take":
                if (kind == IntentKind.Mining) return Allow("mining");
                return buildApproved ? Allow("approved build step") : Deny($"{name} is only for Mining or an approved Build");
            case "start_mining":
            case "aim_mining":
                return kind == IntentKind.Mining ? Allow("mining") : Deny($"{name} is only for Mining");
            case "stop_mining":
            case "stop":
            case "clear_route":
            case "cast_abort":
            case "cancel_docking":
                return new PolicyDecision(Verdict.Allow, "always allowed", false);
            case "fly_to":
            case "set_flight_input":   // the unstick strafes (10 B)
            case "cast_plot":
            case "cast_commit":
                return kind is IntentKind.Travel or IntentKind.Safety ? Allow("travel or retreat") : Deny($"{name} is only for Travel or Safety");
            case "skip_objective":      // changes only the tutorial's guidance and can be taken back in the game
                return Allow("the tutorial's guidance");
            case "notify_player":
            case "ask_player":
                return new PolicyDecision(Verdict.Allow, "tell the player", false);

            // M4
            case "install_module":
            case "install_exterior_module":
                return buildApproved ? Allow("approved build step") : Deny($"{name} needs a Build intent with an approved goal id");
            case "link_modules":
                if (HasTrueFlag(args, "swap_off")) return Deny("link_modules with swap_off is never allowed");
                return buildApproved ? Allow("approved build step") : Deny("link_modules needs a Build intent with an approved goal id");
            case "loot":
            case "take_from_container":
                return buildApproved ? Allow("approved build step") : Deny($"{name} needs a Build intent with an approved goal id");
            case "move_module":
                return buildApproved ? Allow("approved build step") : Deny($"{name} needs a Build intent with an approved goal id");
            case "take_from_dock":
            case "refuel_at_dock":
            case "dock":
            case "undock":
                return kind is IntentKind.Build or IntentKind.Travel ? Allow("build or travel") : Deny($"{name} is only for Build or Travel");
            case "activate_module":
                if (kind == IntentKind.Safety && IsRepairArg(args)) return Allow("mend the own hull");
                if (!(kind is IntentKind.Travel or IntentKind.Safety)) return Deny("activate_module is only for Travel or Safety");
                return IsLeapArg(args) ? Allow("the Leap") : Deny("activate_module is only for the Leap (it also fires weapons)");
            case "deactivate_module":
                return IsRepairArg(args) ? Allow("repair unit off") : IsLeapArg(args) ? new PolicyDecision(Verdict.Allow, "release the Leap", false) : Deny("deactivate_module is only for the Leap");
            case "initiate_static_cast":
                return kind == IntentKind.Travel ? Allow("travel") : Deny("initiate_static_cast is only for Travel");
            case "uninstall_module":
                if (kind == IntentKind.Build && TryId(args, "module_id", out var uid) && _o.Facts is { } uf && uf.InstalledByApp(uid))
                    return Allow("a module the app installed itself");
                return kind == IntentKind.User ? Ask("a module comes off the ship and goes to the cargo") : Deny("uninstall_module is only for a user-initiated action");
            case "use_item":
                if (kind is not (IntentKind.Safety or IntentKind.Build)) return Deny("use_item is only for Safety or Build");
                return TryId(args, "item_id", out var iid) && _o.Facts is { } rf && rf.IsRemedy(iid) ? Allow("a remedy") : Deny("use_item is only for a remedy item");
            case "sever_connection":
                if (kind != IntentKind.Recovery) return Deny("sever_connection is only for Recovery");
                return _o.RespawnWilderness ? Allow("waking up after a death") : Deny("respawning is not approved");
            case "respawn_at":
                if (kind != IntentKind.Recovery) return Deny("respawn_at is only for Recovery");
                if (!_o.RespawnWilderness) return Deny("respawning is not approved");
                return TryIndex(args, "spawn_index", out _) && TryIndex(args, "method_index", out _)
                    ? Allow("waking up after a death") : Deny("respawn_at needs explicit spawn_index and method_index >= 0");
            case "jettison" when kind != IntentKind.User && approved && args["item_ids"] is JsonArray { Count: > 0 } waste && !args.ContainsKey("item_id") && _o.Facts is { } wf
                && waste.All(n => TryId(new JsonObject { ["i"] = n?.DeepClone() }, "i", out var wid) && wf.IsWaste(wid)):
                return Allow("by-products above the limits the user set");
            case "stack_all":           // merges equal stacks in the own hold; different properties stay apart
                return kind == IntentKind.Production && !args.ContainsKey("ball_id") ? Allow("tidy the own hold") : Deny("stack_all is only for the own hold");
            case "move_to_container":
                return buildApproved ? Allow("between the own containers") : Deny("move_to_container needs a Build intent with an approved goal id");
            case "merge_section" when buildApproved && TryId(args, "ball_id", out var mb) && _o.Facts is { } mf && mf.IsOwnBase(mb):
                return Allow("the user's own base at its hidden place");
            case "merge_section":
                return Ask("merge_section can shed sections and take over a whole Creation");
            // M5
            case "assign_builder":
            case "construct_planned_section":
            case "deliver_section":      // user, 19 Dec 2026: what the tier plan says is done without a question; taking it off again (detach) still asks
                return buildApproved ? Allow("approved build step") : Deny($"{name} needs a Build intent with an approved goal id");
            case "plan_section":
                return Ask($"{name} needs approval");
            // M7
            case "detach_section" when !HasTrueFlag(args, "confirm"):      // without confirm the game only says what would leave
                return buildApproved ? Allow("only asks what would leave") : Deny("detach_section needs a Build intent with an approved goal id");
            case "detach_section" when buildApproved && TryId(args, "section_id", out var ds) && TryId(args, "connector_id", out var dc) && _o.Facts is { } df && df.IsOwnBaseJoint(ds, dc):
                return Allow("the user's own base at its hidden place");
            case "detach_section":
            case "jettison_section":
            case "board_ship":
                return Ask($"{name} is irreversible");
        }

        if (UserOnlyAsk.Contains(name))
            return kind == IntentKind.User ? Ask($"{name} is irreversible") : Deny($"{name} is only for a user-initiated action");

        return Deny($"{name} has no policy row");
    }

    private static PolicyDecision Allow(string reason) => new(Verdict.Allow, reason, true);
    private static PolicyDecision Ask(string reason) => new(Verdict.Ask, reason, true);
    private static PolicyDecision Deny(string reason) => new(Verdict.Deny, reason, false);

    private static bool HasRuns(JsonObject args)
    {
        if (!args.TryGetPropertyValue("runs", out var n) || n is not JsonValue v) return false;
        if (v.TryGetValue<double>(out var d)) return d >= 1;
        if (v.TryGetValue<long>(out var l)) return l >= 1;
        if (v.TryGetValue<int>(out var i)) return i >= 1;
        return false;
    }

    private static bool IsNowFalseOrAbsent(JsonObject args)
    {
        if (!args.TryGetPropertyValue("now", out var n) || n is null) return true;
        return n is JsonValue v && v.TryGetValue<bool>(out var b) && !b;
    }

    private static bool HasTrueFlag(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var n) || n is null) return false;
        return !(n is JsonValue v && v.TryGetValue<bool>(out var b) && !b);
    }
}
