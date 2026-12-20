using System.Collections.Frozen;

namespace HBRAK.Frontier.Ghost.Safety;

public static class UsedCommands
{
    public static readonly IReadOnlySet<string> Commands = new[]
    {
        // acts and values (policy table rows without an "M" mark)
        "start_job", "collect_output", "stop_job", "set_ship_power", "set_module_online", "refuel", "load_charge", "start_mining", "aim_mining", "take",
        "stop_mining", "stop", "clear_route", "cast_abort", "fly_to", "cast_plot", "cast_commit", "notify_player", "ask_player",
        // C2
        "activate_module", "deactivate_module", "initiate_static_cast", "loot", "take_from_container", "dock", "undock", "take_from_dock", "refuel_at_dock", "cancel_docking",
        "set_flight_input", "install_module", "install_exterior_module", "move_module", "uninstall_module", "use_item", "sever_connection", "respawn_at", "skip_objective", "deliver_section", "detach_section", "merge_section", "move_to_container", "jettison", "stack_all",
        // reads
        "get_vitals", "get_ship_state", "list_cargo", "list_modules", "list_abilities", "list_industry", "list_recipes", "preview_recipe", "show_info", "list_charges",
        "list_nearby", "list_overview", "list_signatures", "list_sites", "list_cast_targets", "get_system_map", "get_map_info", "get_rock_analysis", "get_beam_state",
        "get_cast_quote", "get_cast_status", "get_flight_input", "get_direction", "look_around", "list_ships", "list_targets", "get_shell_status", "get_temperature",
        "get_respawn_state", "list_sections", "list_objectives", "list_markers", "list_prompts", "list_game_messages", "available_commands",
        // C2 reads
        "list_container", "list_dock_ports", "get_dock_status", "get_dock_services", "list_dock_hold", "list_fit_spots", "list_exterior_spots", "list_module_links", "list_my_structures", "list_tribe_members", "list_deliver_ports", "get_merge_preview",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Events = new[]
    {
        "attacked_by", "locked_by", "hull_low", "hull_critical", "shell_injured", "status_effect_armed", "fuel_low", "collision", "ship_lost", "death_screen",
        "server_shutdown", "prompt_opened", "game_message", "industry_job_ready", "beam_failed", "beam_hit_changed", "module_empty", "cast_arrived", "came_to_rest", "jumped",
        // C2
        "status_effect_triggered", "lock_released", "dock_changed", "respawn_map",
    }.ToFrozenSet(StringComparer.Ordinal);
}
