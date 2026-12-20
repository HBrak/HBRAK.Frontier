using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Ghost.Safety;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec04;

public class CommandPolicyTests
{
    private static readonly IntentKind[] AllKinds = Enum.GetValues<IntentKind>();

    private static PolicyOptions Opt(bool signed = true, bool power = true, params string[] approved) =>
        new(signed, power, new HashSet<string>(approved.Length == 0 ? new[] { "goal-1" } : approved));

    private static PolicyDecision Decide(string name, IntentKind kind, string? goal = null, JsonObject? args = null, PolicyOptions? o = null,
        string scope = "ship", string effect = "act", CallPriority priority = CallPriority.Normal) =>
        new CommandPolicy(o ?? Opt()).Decide(StubGuard.Cmd(name, scope, effect), args ?? new JsonObject(), new CommandIntent(kind, "because", goal, priority));

    private static void Expect(Verdict v, string name, IntentKind kind, string? goal = null, JsonObject? args = null, PolicyOptions? o = null)
    {
        var d = Decide(name, kind, goal, args, o);
        Assert.True(d.Verdict == v, $"{name} / {kind} / goal={goal}: expected {v}, got {d.Verdict} ({d.Reason})");
        Assert.False(string.IsNullOrWhiteSpace(d.Reason), "every decision carries a reason");
    }

    // ------------------------------------------------------------------ the used sets

    private static readonly string[] Reads =
    {
        "get_vitals", "get_ship_state", "list_cargo", "list_modules", "list_abilities", "list_industry", "list_recipes", "preview_recipe", "show_info", "list_charges", "list_nearby",
        "list_overview", "list_signatures", "list_sites", "list_cast_targets", "get_system_map", "get_map_info", "get_rock_analysis", "get_beam_state", "get_cast_quote",
        "get_cast_status", "get_flight_input", "get_direction", "look_around", "list_ships", "list_targets", "get_shell_status", "get_temperature", "get_respawn_state",
        "list_sections", "list_objectives", "list_markers", "list_prompts", "list_game_messages", "available_commands",
        // C2
        "list_container", "list_dock_ports", "get_dock_status", "get_dock_services", "list_dock_hold", "list_fit_spots", "list_exterior_spots", "list_module_links", "list_my_structures", "list_tribe_members", "list_deliver_ports", "get_merge_preview"
    };

    private static readonly string[] TableActs =
    {
        "start_job", "collect_output", "stop_job", "set_ship_power", "set_module_online", "refuel", "load_charge", "start_mining", "aim_mining", "take",
        "stop_mining", "stop", "clear_route", "cast_abort", "fly_to", "cast_plot", "cast_commit", "notify_player", "ask_player",
        // C2
        "activate_module", "deactivate_module", "initiate_static_cast", "loot", "take_from_container", "dock", "undock", "take_from_dock", "refuel_at_dock", "cancel_docking",
        "install_module", "install_exterior_module", "move_module", "uninstall_module", "use_item", "sever_connection", "respawn_at", "set_flight_input", "skip_objective", "deliver_section", "detach_section", "merge_section", "move_to_container", "jettison", "stack_all"
    };

    private static readonly string[] UsedEvents =
    {
        "attacked_by", "locked_by", "hull_low", "hull_critical", "shell_injured", "status_effect_armed", "fuel_low", "collision", "ship_lost", "death_screen", "server_shutdown",
        "prompt_opened", "game_message", "industry_job_ready", "beam_failed", "beam_hit_changed", "module_empty", "cast_arrived", "came_to_rest", "jumped",
        // C2
        "status_effect_triggered", "lock_released", "dock_changed", "respawn_map"
    };

    [Fact]
    public void C04_UsedCommandsAreExactlyTheTableRowsWithoutMarkPlusTheReads() =>
        Assert.Equal(TableActs.Concat(Reads).OrderBy(x => x), UsedCommands.Commands.OrderBy(x => x));

    [Fact]
    public void C04_UsedEventsAreExactlyTheListedOnes() =>
        Assert.Equal(UsedEvents.OrderBy(x => x), UsedCommands.Events.OrderBy(x => x));

    [Fact]
    public void C04_NoMarkedOrForbiddenCommandIsUsedInV1()
    {
        foreach (var n in new[]
        {
            "link_modules",
            "assign_builder", "construct_planned_section", "plan_section", "jettison_section", "board_ship", "build_structure",
            "deposit_items", "jettison_industry_items", "dismantle_structure", "self_destruct", "repackage_item", "sell_to_trader", "cancel_construction",
            "answer_prompt", "skip_tutorial", "restart_tutorial", "press_key", "open_view", "deposit_fuel", "set_structure_online", "warp_to", "jump"
        })
            Assert.DoesNotContain(n, UsedCommands.Commands);
    }

    // ------------------------------------------------------------------ rules 1-5

    [Theory]
    [InlineData("jump")]
    [InlineData("jump_gate")]
    public void C04_Rule2_JumpCommandsAreDeniedByNameWhateverTheScopeAndEffect(string name)
    {
        foreach (var kind in AllKinds)
            foreach (var effect in new[] { "read", "act", "value" })
                foreach (var scope in new[] { "nav", "ship", "observe" })
                {
                    var d = Decide(name, kind, "goal-1", scope: scope, effect: effect);
                    Assert.True(d.Verdict == Verdict.Deny, $"{name} scope {scope} effect {effect} intent {kind} gave {d.Verdict}");
                }
    }

    [Theory]
    [InlineData("wallet")]
    public void C04_Rule2_WalletScopeAreDeniedEvenForReadsAndKnownNames(string scope)
    {
        foreach (var kind in AllKinds)
            foreach (var name in new[] { "get_vitals", "stop_mining", "start_job", "anything" })
                foreach (var effect in new[] { "read", "act", "value" })
                {
                    var d = Decide(name, kind, "goal-1", scope: scope, effect: effect);
                    Assert.True(d.Verdict == Verdict.Deny, $"scope {scope} effect {effect} command {name} intent {kind} gave {d.Verdict}: {d.Reason}");
                }
    }

    [Theory]
    [InlineData("get_vitals")]
    [InlineData("list_cargo")]
    [InlineData("a_read_the_host_capture_command_needs")]
    public void C04_Rule3_ReadEffectIsAllowedWithoutLeaseEvenOutsideUsedCommands(string name)
    {
        foreach (var kind in AllKinds)
        {
            var d = Decide(name, kind, effect: "read", scope: "observe");
            Assert.Equal(Verdict.Allow, d.Verdict);
            Assert.False(d.RequiresLease);
        }
    }

    [Fact]
    public void C04_Rule4_ActCommandsOutsideUsedCommandsAreDeniedForEveryIntentAndEffect()
    {
        foreach (var effect in new[] { "act", "value" })
            foreach (var kind in AllKinds)
                foreach (var name in new[] { "warp_to", "approach", "fire_weapon", "self_destruct", "board_ship", "some_brand_new_command" })
                    Assert.Equal(Verdict.Deny, Decide(name, kind, "goal-1", effect: effect, o: Opt(true, true, "goal-1")).Verdict);
    }

    [Fact]
    public void C04_1_EveryGeneratedActOrValueCommandWithoutATableRowIsDenied()
    {
        var table = TableActs.ToHashSet();
        var scopes = new[] { "ship", "observe", "navigation", "industry", "social" };
        var count = 0;
        for (var i = 0; i < 300; i++)
        {
            var name = $"generated_command_{i}";
            Assert.DoesNotContain(name, table);
            foreach (var kind in AllKinds)
            {
                var d = Decide(name, kind, "goal-1", scope: scopes[i % scopes.Length], effect: i % 2 == 0 ? "act" : "value", o: Opt(true, true, "goal-1"));
                Assert.Equal(Verdict.Deny, d.Verdict);
                count++;
            }
        }
        Assert.Equal(300 * AllKinds.Length, count);
    }

    [Fact]
    public void C04_1_NamesThatLookLikeTableRowsButAreNotTheSameAreDenied()
    {
        foreach (var name in new[] { "START_JOB", "start_job ", " start_job", "start_jobs", "start", "stop_mining2", "Refuel", "" })
            foreach (var kind in AllKinds)
            {
                var args = new JsonObject { ["runs"] = 1 };
                Assert.Equal(Verdict.Deny, Decide(name, kind, "goal-1", args).Verdict);
            }
    }

    // ------------------------------------------------------------------ always denied

    [Theory]
    [InlineData("answer_prompt")]
    [InlineData("skip_tutorial")]
    [InlineData("restart_tutorial")]
    [InlineData("press_key")]
    [InlineData("open_view")]
    public void C04_2_ObserveScopedButChangingCommandsAreDeniedForEveryIntent(string name)
    {
        foreach (var kind in AllKinds)
            foreach (var o in new[] { Opt(true, true, "goal-1"), Opt(false, false, "goal-1") })
                Assert.Equal(Verdict.Deny, Decide(name, kind, "goal-1", new JsonObject { ["runs"] = 1 }, o, scope: "observe", effect: "act").Verdict);
    }

    [Theory]
    [InlineData("deposit_fuel")]
    [InlineData("set_structure_online")]
    public void C04_WalletCommandsAreDeniedAlways(string name)
    {
        foreach (var kind in AllKinds) Assert.Equal(Verdict.Deny, Decide(name, kind, "goal-1", scope: "wallet").Verdict);
    }

    [Theory]
    [InlineData("link_modules")]
    [InlineData("assign_builder"), InlineData("construct_planned_section")]
    [InlineData("plan_section"), InlineData("jettison_section"), InlineData("board_ship")]
    [InlineData("build_structure"), InlineData("deposit_items"), InlineData("jettison_industry_items"), InlineData("dismantle_structure"), InlineData("self_destruct")]
    [InlineData("repackage_item"), InlineData("sell_to_trader"), InlineData("cancel_construction")]
    public void C04_RowsMarkedForLaterMilestonesAndTheIrreversibleRowAreDeniedBecauseTheyAreNotUsedYet(string name)
    {
        foreach (var kind in AllKinds)
            Assert.Equal(Verdict.Deny, Decide(name, kind, "goal-1", new JsonObject { ["item_ids"] = new JsonArray(1), ["swap_off"] = true }).Verdict);
    }

    // ------------------------------------------------------------------ start_job

    [Fact]
    public void C04_3_StartJobAllowedForProductionWithApprovedGoalAndExplicitRuns()
    {
        var d = Decide("start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 2 });
        Assert.Equal(Verdict.Allow, d.Verdict);
        Assert.True(d.RequiresLease);
        Expect(Verdict.Allow, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 1 });
        Expect(Verdict.Allow, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 25 });
        Expect(Verdict.Allow, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 1, ["recipe_id"] = 13, ["module_id"] = 1 });
    }

    [Fact]
    public void C04_3_StartJobDeniedWithAnUnknownGoalId()
    {
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-unknown", new JsonObject { ["runs"] = 1 });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, null, new JsonObject { ["runs"] = 1 });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "", new JsonObject { ["runs"] = 1 });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "GOAL-1", new JsonObject { ["runs"] = 1 });       // ids are exact
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 1 }, new PolicyOptions(true, true, new HashSet<string>()));
    }

    [Theory]
    [InlineData(IntentKind.Mining), InlineData(IntentKind.Travel), InlineData(IntentKind.Build), InlineData(IntentKind.Safety), InlineData(IntentKind.User)]
    public void C04_3_StartJobDeniedForEveryIntentButProduction(IntentKind kind) =>
        Expect(Verdict.Deny, "start_job", kind, "goal-1", new JsonObject { ["runs"] = 1 });

    [Fact]
    public void C04_3_StartJobDeniedWithoutAnExplicitRunsOfAtLeastOne()
    {
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject());
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 0 });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = -3 });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = null });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = "many" });
        Expect(Verdict.Deny, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["recipe_id"] = 13 });
    }

    [Fact]
    public void C04_StartJobIsIndependentOfTheApprovalFlags()
    {
        Expect(Verdict.Allow, "start_job", IntentKind.Production, "goal-1", new JsonObject { ["runs"] = 1 }, Opt(false, false, "goal-1"));
    }

    // ------------------------------------------------------------------ collect_output, stop_job

    [Fact]
    public void C04_CollectOutputIsAllowedForProductionOnly()
    {
        Expect(Verdict.Allow, "collect_output", IntentKind.Production);
        foreach (var k in AllKinds.Where(k => k != IntentKind.Production)) Expect(Verdict.Deny, "collect_output", k);
    }

    [Theory]
    [InlineData(IntentKind.Production), InlineData(IntentKind.Safety)]
    public void C04_StopJobAllowedForProductionOrSafetyWhenNowIsAbsentOrFalse(IntentKind kind)
    {
        Expect(Verdict.Allow, "stop_job", kind);
        Expect(Verdict.Allow, "stop_job", kind, args: new JsonObject { ["now"] = false });
        Expect(Verdict.Allow, "stop_job", kind, args: new JsonObject { ["module_id"] = 5 });
    }

    [Theory]
    [InlineData(IntentKind.Production), InlineData(IntentKind.Safety)]
    public void C04_StopJobAsksWhenNowIsTrue(IntentKind kind) =>
        Expect(Verdict.Ask, "stop_job", kind, args: new JsonObject { ["now"] = true });

    [Theory]
    [InlineData(IntentKind.Mining), InlineData(IntentKind.Travel), InlineData(IntentKind.Build), InlineData(IntentKind.User)]
    public void C04_StopJobIsDeniedForOtherIntents(IntentKind kind) => Expect(Verdict.Deny, "stop_job", kind);

    // ------------------------------------------------------------------ ship operations

    [Fact]
    public void C04_SetShipPowerAllowedWhenPowerShipElseAsk()
    {
        foreach (var kind in new[] { IntentKind.Production, IntentKind.Travel, IntentKind.Build, IntentKind.User })
        {
            Expect(Verdict.Allow, "set_ship_power", kind, o: Opt(false, true));
            Expect(Verdict.Ask, "set_ship_power", kind, o: Opt(true, false));
        }
        Assert.True(Decide("set_ship_power", IntentKind.User, o: Opt(false, true)).RequiresLease);
    }

    [Theory]
    [InlineData("set_module_online")]
    [InlineData("refuel")]
    public void C04_4_SignedShipOperationsAllowWithoutAQuestionElseAsk(string name)
    {
        foreach (var kind in new[] { IntentKind.Production, IntentKind.Travel, IntentKind.Build, IntentKind.User, IntentKind.Safety })
        {
            Expect(Verdict.Allow, name, kind, o: Opt(true, false));
            Expect(Verdict.Ask, name, kind, o: Opt(false, true));
        }
    }

    [Fact]
    public void C04_PowerFlagDoesNotInfluenceSignedOperationsAndViceVersa()
    {
        Expect(Verdict.Allow, "refuel", IntentKind.Production, o: Opt(true, false));
        Expect(Verdict.Ask, "refuel", IntentKind.Production, o: Opt(false, true));
        Expect(Verdict.Allow, "set_ship_power", IntentKind.Production, o: Opt(false, true));
        Expect(Verdict.Ask, "set_ship_power", IntentKind.Production, o: Opt(true, false));
    }

    // ------------------------------------------------------------------ mining, build

    [Fact]
    public void C04_LoadChargeAllowedForMiningAndForApprovedBuild()
    {
        Expect(Verdict.Allow, "load_charge", IntentKind.Mining);
        Expect(Verdict.Allow, "load_charge", IntentKind.Build, "goal-1");
        Expect(Verdict.Deny, "load_charge", IntentKind.Build, "goal-unknown");
        Expect(Verdict.Deny, "load_charge", IntentKind.Build, null);
        foreach (var k in new[] { IntentKind.Production, IntentKind.Travel, IntentKind.Safety, IntentKind.User }) Expect(Verdict.Deny, "load_charge", k, "goal-1");
    }

    [Theory]
    [InlineData("start_mining")]
    [InlineData("aim_mining")]
    public void C04_MiningCommandsAreAllowedForMiningOnly(string name)
    {
        Expect(Verdict.Allow, name, IntentKind.Mining);
        Assert.True(Decide(name, IntentKind.Mining).RequiresLease);
        foreach (var k in AllKinds.Where(k => k != IntentKind.Mining)) Expect(Verdict.Deny, name, k, "goal-1");
    }

    [Fact]
    public void C04_TakeAllowedForMiningAndForApprovedBuild()
    {
        Expect(Verdict.Allow, "take", IntentKind.Mining);
        Expect(Verdict.Allow, "take", IntentKind.Build, "goal-1");
        Expect(Verdict.Deny, "take", IntentKind.Build, "other");
        foreach (var k in new[] { IntentKind.Production, IntentKind.Travel, IntentKind.Safety, IntentKind.User }) Expect(Verdict.Deny, "take", k, "goal-1");
    }

    // ------------------------------------------------------------------ stop commands: always pass

    [Theory]
    [InlineData("stop_mining")]
    [InlineData("stop")]
    [InlineData("clear_route")]
    [InlineData("cast_abort")]
    public void C04_StopCommandsAreAllowedForEveryIntentAndEveryOptionSet(string name)
    {
        foreach (var kind in AllKinds)
            foreach (var o in new[] { Opt(true, true), Opt(false, false), new PolicyOptions(false, false, new HashSet<string>()) })
                foreach (var goal in new string?[] { null, "goal-1", "nonsense" })
                    Expect(Verdict.Allow, name, kind, goal, o: o);
    }

    [Fact]
    public void C04_StopCommandsAreAllowedEvenWithArbitraryArguments()
    {
        foreach (var name in new[] { "stop_mining", "stop", "clear_route", "cast_abort" })
            Expect(Verdict.Allow, name, IntentKind.User, args: new JsonObject { ["now"] = true, ["module_id"] = 99, ["x"] = new JsonObject { ["y"] = 1 } });
    }

    [Fact]
    public void C04_StopCommandsAreNotAllowedWhenTheirScopeIsWallet()
    {
        foreach (var name in new[] { "stop_mining", "stop", "clear_route", "cast_abort" })
            Assert.Equal(Verdict.Deny, Decide(name, IntentKind.Safety, scope: "wallet").Verdict);
    }

    // ------------------------------------------------------------------ travel

    [Theory]
    [InlineData("fly_to")]
    [InlineData("cast_plot")]
    [InlineData("cast_commit")]
    public void C04_TravelCommandsAreAllowedForTravelAndSafetyOnly(string name)
    {
        Expect(Verdict.Allow, name, IntentKind.Travel);
        Expect(Verdict.Allow, name, IntentKind.Safety);
        foreach (var k in new[] { IntentKind.Mining, IntentKind.Production, IntentKind.Build, IntentKind.User }) Expect(Verdict.Deny, name, k, "goal-1");
    }

    // ------------------------------------------------------------------ chat commands

    [Theory]
    [InlineData("notify_player")]
    [InlineData("ask_player")]
    public void C04_PlayerCommandsAreAllowedWithoutLeaseForEveryIntent(string name)
    {
        foreach (var k in AllKinds)
        {
            var d = Decide(name, k);
            Assert.Equal(Verdict.Allow, d.Verdict);
            Assert.False(d.RequiresLease);
        }
    }

    // ------------------------------------------------------------------ first match wins, no side effects

    [Fact]
    public void C04_DecisionsAreDeterministicAndDoNotMutateTheArguments()
    {
        var args = new JsonObject { ["runs"] = 2, ["recipe_id"] = 13 };
        var before = args.ToJsonString();
        var p = new CommandPolicy(Opt());
        var first = p.Decide(StubGuard.Cmd("start_job"), args, new CommandIntent(IntentKind.Production, "r", "goal-1"));
        var second = p.Decide(StubGuard.Cmd("start_job"), args, new CommandIntent(IntentKind.Production, "r", "goal-1"));
        Assert.Equal(first.Verdict, second.Verdict);
        Assert.Equal(before, args.ToJsonString());
    }

    [Fact]
    public void C04_ApprovedIdsAreTakenFromTheOptionsOfEachPolicyInstance()
    {
        var a = new CommandPolicy(Opt(true, true, "alpha"));
        var b = new CommandPolicy(Opt(true, true, "beta"));
        var args = new JsonObject { ["runs"] = 1 };
        var cmd = StubGuard.Cmd("start_job");
        Assert.Equal(Verdict.Allow, a.Decide(cmd, args, new CommandIntent(IntentKind.Production, "r", "alpha")).Verdict);
        Assert.Equal(Verdict.Deny, a.Decide(cmd, args, new CommandIntent(IntentKind.Production, "r", "beta")).Verdict);
        Assert.Equal(Verdict.Allow, b.Decide(cmd, args, new CommandIntent(IntentKind.Production, "r", "beta")).Verdict);
    }

    [Fact]
    public void A_confirmed_detach_never_passes_without_a_question()
    {
        foreach (var kind in AllKinds)
            foreach (var o in new[] { Opt(true, true, "goal-1"), Opt(false, false, "goal-1") })
                Assert.NotEqual(Verdict.Allow, Decide("detach_section", kind, "goal-1", new JsonObject { ["section_id"] = 1, ["connector_id"] = 2, ["confirm"] = true }, o).Verdict);
        Assert.Equal(Verdict.Ask, Decide("detach_section", IntentKind.Build, "goal-1", new JsonObject { ["confirm"] = true }).Verdict);
        Assert.Equal(Verdict.Ask, Decide("merge_section", IntentKind.Build, "goal-1", new JsonObject { ["ball_id"] = 5 }).Verdict);      // not proven to be the own base
        Assert.Equal(Verdict.Allow, Decide("detach_section", IntentKind.Build, "goal-1", new JsonObject { ["confirm"] = false }).Verdict);
    }
}
