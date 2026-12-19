using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBRAK.Frontier.Testing;

public sealed record CatalogEntry(string Name, string Scope, string Effect, JsonNode? InputSchema = null, string? WalletWhen = null, double MaxDurationS = 5, string Description = "")
{
    public JsonNode ToJson() => new JsonObject
    {
        ["name"] = Name, ["scope"] = Scope, ["effect"] = Effect, ["wallet_when"] = WalletWhen, ["max_duration_s"] = MaxDurationS,
        ["input_schema"] = InputSchema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        ["description"] = Description
    };
}

public sealed record EventEntry(string Name, JsonNode? PayloadSchema = null, string Description = "")
{
    public JsonNode ToJson() => new JsonObject
    {
        ["name"] = Name, ["payload_schema"] = PayloadSchema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        ["description"] = Description
    };
}

/// <summary>
/// Builds a catalog document. Shape assumed (spec 04 does not show it): {"commands":[{name,scope,effect,wallet_when,max_duration_s,input_schema,description}],
/// "events":[{name,payload_schema,description}]}. If the real catalog differs, fix it here only.
/// </summary>
public static class FakeCatalog
{
    public static string Build(IEnumerable<CatalogEntry> commands, IEnumerable<EventEntry> events)
    {
        var doc = new JsonObject
        {
            ["commands"] = new JsonArray(commands.Select(c => c.ToJson()).ToArray()),
            ["events"] = new JsonArray(events.Select(e => e.ToJson()).ToArray())
        };
        return doc.ToJsonString();
    }

    public static JsonNode Schema(params (string Name, string Type)[] properties)
    {
        var props = new JsonObject();
        foreach (var (n, t) in properties) props[n] = new JsonObject { ["type"] = t, ["description"] = "d of " + n };
        return new JsonObject { ["type"] = "object", ["properties"] = props };
    }

    /// <summary>The small table the fake serves by default: every command the fake simulates.</summary>
    public static List<CatalogEntry> DefaultCommands() => new()
    {
        new("get_vitals", "observe", "read"), new("get_ship_state", "observe", "read"), new("list_cargo", "observe", "read"),
        new("list_modules", "observe", "read"), new("list_abilities", "observe", "read"), new("list_industry", "observe", "read"),
        new("list_recipes", "observe", "read", Schema(("module_id", "integer"))), new("preview_recipe", "observe", "read", Schema(("recipe_id", "integer"), ("runs", "integer"))),
        new("show_info", "observe", "read", Schema(("type_id", "integer"))), new("list_charges", "observe", "read", Schema(("module_id", "integer"))),
        new("list_nearby", "observe", "read"), new("list_overview", "observe", "read"), new("list_sites", "observe", "read"), new("list_cast_targets", "observe", "read"),
        new("list_sections", "observe", "read"), new("list_markers", "observe", "read"), new("list_signatures", "observe", "read"), new("get_system_map", "observe", "read"), new("list_objectives", "observe", "read"), new("get_beam_state", "observe", "read"),
        new("set_ship_power", "ship", "act", Schema(("on", "boolean"))), new("set_module_online", "ship", "act", Schema(("module_id", "integer"), ("online", "boolean"))),
        new("start_job", "ship", "value", Schema(("recipe_id", "integer"), ("runs", "integer"))), new("collect_output", "ship", "act", Schema(("module_id", "integer"))),
        new("stop_job", "ship", "act", Schema(("module_id", "integer"), ("now", "boolean"))), new("refuel", "ship", "act", Schema(("quantity", "number"))),
        new("start_mining", "ship", "act", Schema(("module_id", "integer"), ("ball_id", "integer"))), new("stop_mining", "ship", "act", Schema(("module_id", "integer"))),
        new("load_charge", "ship", "act", Schema(("module_id", "integer"), ("type_id", "integer"))),
        // C7: reads and acts of the flight, the Leap, hops, chunks, fitting and the respawn
        new("get_temperature", "observe", "read"), new("get_flight_input", "observe", "read"), new("list_ships", "observe", "read"), new("get_direction", "observe", "read", Schema(("ball_id", "integer"))),
        new("get_cast_quote", "observe", "read", Schema(("target_id", "integer"), ("distance", "number"))), new("get_cast_status", "observe", "read"), new("get_respawn_state", "observe", "read"),
        new("fly_to", "nav", "act", Schema(("ball_id", "integer"), ("x", "number"), ("y", "number"), ("z", "number"), ("distance", "number"), ("go_around", "boolean"))),
        new("stop", "nav", "act"), new("clear_route", "nav", "act"), new("look_around", "observe", "read"),
        new("set_flight_input", "nav", "act", Schema(("pitch", "number"), ("yaw", "number"), ("roll", "number"), ("brake", "number"), ("vertical_strafe", "number"), ("horizontal_strafe", "number"))),
        new("activate_module", "ship", "act", Schema(("module_id", "integer"))), new("deactivate_module", "ship", "act", Schema(("module_id", "integer"))),
        new("take", "ship", "act", Schema(("ball_id", "integer"))),
        new("cast_plot", "nav", "act", Schema(("target_id", "integer"), ("distance", "number"), ("x", "number"), ("y", "number"), ("z", "number"))), new("cast_commit", "nav", "act"), new("cast_abort", "nav", "act"),
        new("install_module", "ship", "act", Schema(("item_id", "integer"), ("section_id", "integer"))), new("install_exterior_module", "ship", "act", Schema(("item_id", "integer"))),
        new("sever_connection", "character", "act"), new("respawn_at", "character", "act", Schema(("spawn_index", "integer"), ("method_index", "integer")))
    };

    public static List<EventEntry> DefaultEvents() => new()
    {
        new("industry_job_ready"), new("beam_failed"), new("fuel_low"), new("hull_low"),
        new("attacked_by"), new("locked_by"), new("ship_lost"), new("death_screen"), new("cast_arrived"), new("respawn_map")
    };
}
