# 04 Command safety: policy, catalog fingerprint, control lease

**Purpose.** The only door to the game. Everything goes through `GhostClient`, which denies by default.
**Project:** Ghost, folder `Safety`. **Depends on:** 02; runs on any `IGhostTransport`.

## Public interface
```csharp
public sealed class GhostClient : IGhostClient { public GhostClient(IGhostTransport t, CommandPolicy p, ICatalogGuard c, IControlLease l, ISafetyGate g, IApprovalBroker a, IRunLog log); }
public sealed record CatalogCommand(string Name, string Scope, string Effect, string? WalletWhen, double MaxDurationS, JsonElement InputSchema, string Description);
public enum Verdict { Allow, Ask, Deny }
public sealed record PolicyDecision(Verdict Verdict, string Reason, bool RequiresLease);
public sealed record PolicyOptions(bool SignedShipOperations, bool PowerShip, IReadOnlySet<string> ApprovedIds /* goal, blueprint need and errand ids */)
{ public bool RespawnWilderness { get; init; } public ILiveFacts? Facts { get; init; } }                       // C2
public interface ILiveFacts { bool IsLeap(long moduleId); bool InstalledByApp(long moduleId); bool IsRemedy(long itemId); }   // C2, from the latest snapshot; unknown id = false
public sealed class CommandPolicy { public CommandPolicy(PolicyOptions o); public PolicyDecision Decide(CatalogCommand c, JsonObject args, CommandIntent intent); }
public interface ICatalogGuard { CatalogCommand? Find(string name); bool ControlAllowed { get; } IReadOnlyList<string> Differences { get; } }
public sealed class CatalogGuard : ICatalogGuard { public static CatalogGuard Create(string liveCatalogJson, string baselineJson); public static string CreateBaseline(string catalogJson, IEnumerable<string> commands, IEnumerable<string> events); }
public static class UsedCommands { public static IReadOnlySet<string> Commands; public static IReadOnlySet<string> Events; }
public interface IControlLease : IAsyncDisposable { string ControllerId { get; } bool IsHeld { get; } event Action<string>? Lost; Task<bool> ClaimAsync(CancellationToken ct); Task ReleaseAsync(CancellationToken ct); }
```

**M1 change C2** (files `CommandPolicy.cs`, `UsedCommands.cs`, `GhostClient.cs` and their tests): every row marked C2 below, the two records above, the rule for the Leap under "every intent", and the new names in `UsedCommands`.
After C2 the user must run `baseline accept` once: all new commands are switched on together, so this happens only once.

## Policy rules, first match wins
1. Command not in the catalog: Deny.
2. `scope` is `wallet`, or the command is named `jump` or `jump_gate` (scope `nav`, but they can sign): Deny.
3. `effect` is `read`: Allow, no lease. This includes reads outside `UsedCommands` (the host's `capture` needs them). `ReadAsync` refuses any command whose effect is not `read`.
4. Not in `UsedCommands`: Deny.
5. The table below. Anything else: Deny.

| Command | Rule |
|---|---|
| `start_job` | Allow only for intent Production with `GoalId` in `ApprovedIds` and an explicit `runs` >= 1; otherwise Deny |
| `collect_output` | Allow for Production |
| `stop_job` | Allow for Production or Safety when `now` is absent or false; Ask when true |
| `set_ship_power` | Allow when `PowerShip`, else Ask |
| `set_module_online`, `refuel` | Allow when `SignedShipOperations`, else Ask (the client may sign these on chain) |
| `load_charge` | Allow for Mining; for Build with `GoalId` in `ApprovedIds` |
| `start_mining`, `aim_mining` | Allow for Mining |
| `take` | Allow for Mining; for Build with `GoalId` in `ApprovedIds` |
| `stop_mining`, `stop`, `clear_route`, `cast_abort` | Allow for every intent |
| `fly_to`, `cast_plot`, `cast_commit` | Allow for Travel; for Safety (retreat) |
| `set_flight_input` (pitch, yaw, roll, brake, vertical_strafe, horizontal_strafe; proven live) | Allow for Travel; for Safety |
| `notify_player`, `ask_player` | Allow, no lease |
| C2: `activate_module` | Allow for Travel and Safety when `Facts.IsLeap(module_id)`; otherwise Deny (the same command fires weapons) |
| C2: `deactivate_module` | When `Facts.IsLeap(module_id)`: Allow for every intent, like `stop`. Otherwise Deny |
| C2: `initiate_static_cast` | Allow for Travel |
| C2: `loot`, `take_from_container` | Allow for Build with `GoalId` in `ApprovedIds` (who owns it is checked by 18) |
| C2: `dock`, `undock`, `take_from_dock`, `refuel_at_dock` | Allow for Build and Travel; `cancel_docking` for every intent |
| C2: `install_module`, `install_exterior_module`, `move_module` | Allow for Build with `GoalId` in `ApprovedIds` |
| C2: `uninstall_module` | Allow for Build when `Facts.InstalledByApp(module_id)` (a Cast Torch at the wrong place, 19); otherwise Ask, only for User |
| C2: `use_item` | Allow for Safety and Build when `Facts.IsRemedy(item_id)` (Thermal Salve, Homeostatic or Psyche Inoculation); otherwise Deny |
| C2: `sever_connection`, `respawn_at` | Allow for Recovery when `RespawnWilderness`; `respawn_at` only with explicit `spawn_index` and `method_index` >= 0. Otherwise Deny |
| M3: `link_modules` | Allow for Build with `GoalId` in `ApprovedIds`; with `swap_off`: Deny |
| M6: `merge_section` | Ask, always (it can shed sections and take over a whole Creation) |
| M6: `assign_builder`, `construct_planned_section` | Allow for Build with `GoalId` in `ApprovedIds`. `plan_section`, `deliver_section`: Ask |
| M3: `jettison` with explicit `item_ids` | Ask, always, for User (making room): the question lists items and amounts |
| M7: `detach_section`, `jettison_section`, `board_ship` | Ask, always |
| `build_structure`, `deposit_items`, `jettison` (other uses), `jettison_industry_items`, `dismantle_structure`, `self_destruct`, `repackage_item`, `sell_to_trader`, `cancel_construction` | Ask, only for intent User (not in `UsedCommands` in v1, so Denied by rule 4) |

Rows marked M3-M7 enter `UsedCommands` only with the unit that uses them (15, 18-21), so they are Denied until then.
`answer_prompt`, `skip_objective`, `skip_tutorial`, `restart_tutorial` have scope `observe` but change things: Denied, always. So are `press_key` and `open_view`.
`deposit_fuel` and `set_structure_online` are `wallet` scope: Denied, always; the user does these steps.

## `ActAsync` pipeline
policy -> (Ask: `IApprovalBroker`, question names command, arguments and reason) -> `ControlAllowed` -> `ISafetyGate.Allows` (checked after any question)
-> lease held if required -> transport with timeout `max_duration_s` + 5 s and the controller id.
Any stop on the way returns `GhostOutcome.Denied` with code `policy`, `declined`, `catalog_changed`, `safety` or `no_control`, and sends nothing.
The "every intent" commands (C2: `IsAlwaysAttempted` needs the arguments too, for `deactivate_module`) skip the `ControlAllowed`, safety-gate and lease checks: they are always attempted, so a beam can always be released. They are always sent with Safety priority, whatever the intent says, so they never queue behind reads. Every decision is logged as kind `decision`.
Reads use `max_duration_s` + 5 s as well, and are never retried here.

## Fingerprint
- Baseline file `config/ghost-baseline.json`: for each used command and event, SHA-256 of canonical JSON (keys sorted, numbers unformatted) of
  `name`, `scope`, `effect`, `wallet_when`, and `input_schema` (or `payload_schema`) **with all `description` keys removed**; plus a second hash of the descriptions.
- First hash differs, or a used name is missing: add to `Differences`, `ControlAllowed=false`. Reads stay allowed.
- Only the description hash differs: warning in `Differences`, prefixed `text:`; control stays allowed.
- No or unreadable baseline: control refused. Only the host's `baseline accept` command writes the file.

`UsedCommands.Commands` = every command in the table without an "M" mark (C2 rows included), except the last row, plus the reads: `get_vitals` `get_ship_state` `list_cargo` `list_modules` `list_abilities`
`list_industry` `list_recipes` `preview_recipe` `show_info` `list_charges` `list_nearby` `list_overview` `list_signatures` `list_sites` `list_cast_targets` `get_system_map`
`get_map_info` `get_rock_analysis` `get_beam_state` `get_cast_quote` `get_cast_status` `get_flight_input` `get_direction` `look_around` `list_ships` `list_targets` `get_shell_status`
`get_temperature` `get_respawn_state` `list_sections` `list_objectives` `list_markers` `list_prompts` `list_game_messages` `available_commands`;
C2: `list_container` `list_dock_ports` `get_dock_status` `get_dock_services` `list_dock_hold` `list_fit_spots` `list_exterior_spots` `list_module_links` `list_my_structures`.
`UsedCommands.Events` = `attacked_by` `locked_by` `hull_low` `hull_critical` `shell_injured` `status_effect_armed` `fuel_low` `collision` `ship_lost` `death_screen`
`server_shutdown` `prompt_opened` `game_message` `industry_job_ready` `beam_failed` `beam_hit_changed` `module_empty` `cast_arrived` `came_to_rest` `jumped`; C2: `status_effect_triggered` `lock_released` `dock_changed` `respawn_map`.

## Lease
- `ControllerId` is a new GUID per run. Claim via `ControlAsync(Claim)` for 60 s; renew every 20 s; release on dispose.
- A refused renewal, or failure to renew for 50 s: `IsHeld=false`, raise `Lost` once. Never re-claim automatically.

## Acceptance criteria
1. Every command in the full set of effects `act`/`value` that has no table row is Denied (test with a generated catalog).
2. `answer_prompt` is Denied even though its scope is `observe`.
3. `start_job` is Denied with an unknown id, a Mining intent, or without `runs`; Allowed otherwise.
4. `refuel` runs without a question when `SignedShipOperations` is true; it asks when `SignedShipOperations` is false; a "no" returns Denied/`declined` with no transport call.
5. If the safety gate closes while the question is open, the command is not sent.
6. `ReadAsync("start_job")` returns Denied/`policy`.
7. Changing a property type in a used command's schema blocks acts but not reads and not `stop_mining`; changing only a description does neither; changing an unused command does nothing.
8. Reordered JSON keys do not change a hash.
9. Lease loss during a run makes the next act return `no_control`, and `Lost` fires exactly once.
10. C2: `activate_module` on a module that is not a Leap is Denied for every intent; on the Leap it is Allowed for Travel and Safety. `deactivate_module` on the Leap is sent with the gate closed and no lease.
11. C2: `uninstall_module` of a module the app did not install asks, and only for User. `use_item` on an item that is no remedy is Denied.
12. C2: `respawn_at` is Denied without `method_index`, for any intent but Recovery, and when `RespawnWilderness` is false.
13. `fly_to` with intent Mining or Build is Denied, with Travel allowed (the pilot of 10 B always sends Travel or Safety).

## Out of scope
Judging game state (13), quantities (14, 16), the approval UI (11).

## Change 2026-12-19
`skip_objective` is allowed (tutorial guidance only, can be taken back in the game). The app uses it for a page that only says Continue, and for a cast it really made that the game does not tick. `skip_tutorial` and `restart_tutorial` stay forbidden.
