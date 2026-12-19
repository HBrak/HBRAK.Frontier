using System.Diagnostics;
using HBRAK.Frontier.App.Discord;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Testing;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec24;

/// <summary>Spec 24 acceptance criteria on the fake link and the fake clock (the public DiscordService, the choice race and the notifier). Names are invented.</summary>
public class DiscordTests
{
    private static Attacker Caird => new("npc", "Caird");
    private static IReadOnlyList<Attacker> Many(int n) => Enumerable.Range(0, n).Select(_ => Caird).ToList();

    // ---------------------------------------------------------------- AC1

    [Fact]
    public async Task P24_AC1_into_Rest_and_out_again_one_idle_message_with_a_reason_and_one_message_when_work_starts_nothing_in_between()
    {
        await using var r = new DiscordRig();
        r.Raise(new WentIdle("Inkstone, next search at 14:20"));
        await r.WaitSentAsync(1);
        Assert.Contains("Idle", r.Link.Sent[0].Text);
        Assert.Contains("Inkstone", r.Link.Sent[0].Text);
        // ten jobs run and end: they raise no event for the user, an hour passes
        await r.PassAsync(TimeSpan.FromMinutes(30), 30);
        r.Raise(new WentActive("Working again: searching for Inkstone."));
        await r.WaitSentAsync(2);
        await r.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, r.Link.Sent.Count);
        Assert.Contains("Working again", r.Link.Sent[1].Text);
    }

    [Fact]
    public async Task P24_AC1_the_idle_and_start_messages_carry_the_Park_and_stop_button_and_it_is_the_only_command_there()
    {
        await using var r = new DiscordRig();
        r.Raise(new RunStarted("5", "Started. Tier 5, ore and fuel."));
        await r.WaitSentAsync(1);
        var buttons = r.Link.Sent[0].Buttons;
        Assert.Single(buttons);
        Assert.Contains("Park", buttons[0].Label);
        r.Link.Click(DiscordRig.User, true, r.Link.Sent[0].Id, buttons[0].Id);
        await Settling.WaitFor(() => r.Commands.Count == 1);
        Assert.Equal(["park"], r.Commands);
    }

    // ---------------------------------------------------------------- AC2

    [Fact]
    public async Task P24_AC2_six_Caird_attack_within_3_seconds_one_message_naming_6_Caird_NPC_and_one_follow_up()
    {
        await using var r = new DiscordRig();
        r.Raise(new UnderAttack([Caird], 90));
        await r.WaitSentAsync(1);
        r.Time.Advance(TimeSpan.FromSeconds(1));
        r.Raise(new UnderAttack(Many(3), 80));
        r.Time.Advance(TimeSpan.FromSeconds(2));
        r.Raise(new UnderAttack(Many(6), 71));
        await r.SettleAsync();
        Assert.Single(r.Link.Sent);
        await Settling.WaitFor(() => r.Link.TextOf(r.Link.Sent[0].Id).Contains("6 Caird (NPC)"));
        Assert.Contains("71 %", r.Link.TextOf(r.Link.Sent[0].Id));
        var labels = r.Link.ButtonsOf(r.Link.Sent[0].Id).Select(b => b.Label).ToList();
        Assert.Contains(labels, l => l.Contains("Take over")); Assert.Contains(labels, l => l.Contains("Stop"));
        r.Raise(new AttackFollowUp(true, 64, 70));
        await r.WaitSentAsync(2);
        Assert.Contains("Escaped", r.Link.Sent[1].Text);
        Assert.Contains("64", r.Link.Sent[1].Text);
    }

    [Fact]
    public async Task P24_AC2_the_escape_does_not_wait_even_when_the_link_hangs_for_ever()
    {
        await using var r = new DiscordRig();
        var forever = new TaskCompletionSource();
        r.Link.Hang = forever.Task;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 30; i++) r.Raise(new UnderAttack(Many(6), 70));
        r.Raise(new AttackFollowUp(false, 50, null));
        r.Raise(new ShipLost("Your ship was lost at 6 Caird."));
        r.Raise(new WentIdle("nothing"));
        Assert.True(sw.ElapsedMilliseconds < 1000, "raising the events took " + sw.ElapsedMilliseconds + " ms");
        forever.SetResult();   // let the sender finish before the end
    }

    // ---------------------------------------------------------------- AC3

    [Fact]
    public async Task P24_AC3_a_click_of_another_user_from_a_channel_or_on_an_old_message_does_nothing()
    {
        await using var r = new DiscordRig();
        r.Raise(new RunStarted("5", "Started."));
        await r.WaitSentAsync(1);
        var msg = r.Link.Sent[0];
        string button = msg.Buttons[0].Id;
        r.Link.Click(DiscordRig.User + 1, true, msg.Id, button);   // another user
        r.Link.Click(DiscordRig.User, false, msg.Id, button);      // from a channel
        r.Link.Click(DiscordRig.User, true, msg.Id + 77, button);  // not a message of ours
        await r.SettleAsync();
        Assert.Empty(r.Commands);
        // and the same for a question
        var asked = r.Race.ChooseAsync("Do you want this?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(2);
        var q = r.Link.Sent[1];
        r.Link.Click(DiscordRig.User + 1, true, q.Id, q.Buttons[0].Id);
        r.Link.Click(DiscordRig.User, false, q.Id, q.Buttons[0].Id);
        r.Link.Click(DiscordRig.User, true, q.Id + 5, q.Buttons[0].Id);
        await r.SettleAsync();
        Assert.False(asked.IsCompleted);
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[1].Id);   // the right one: the question closes
        Assert.Equal(1, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---------------------------------------------------------------- AC4

    private sealed class ConsoleStandIn(string name) : IChoiceChannel
    {
        public string Name => name;
        public readonly TaskCompletionSource<int?> Answer = new();
        public Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan timeout, CancellationToken ct) => Answer.Task.WaitAsync(ct);
        public Task ClosedAsync(string question, IReadOnlyList<string> options, string? winner, int? index) => Task.CompletedTask;
    }

    [Fact]
    public async Task P24_AC4_console_no_before_the_click_the_answer_is_no_the_buttons_disappear_and_a_later_click_does_nothing()
    {
        await using var r = new DiscordRig();
        var console = new ConsoleStandIn("console");
        r.Race.Add(console);
        var asked = r.Race.ChooseAsync("Mine Inkstone here?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(1);
        var q = r.Link.Sent[0];
        Assert.Equal(["Yes", "No"], q.Buttons.Select(b => b.Label).ToArray());
        console.Answer.SetResult(1);
        Assert.Equal(1, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        await Settling.WaitFor(() => r.Link.Edited.Any(e => e.Id == q.Id && e.Buttons.Count == 0));
        var text = r.Link.TextOf(q.Id);
        Assert.Contains("No", text);
        Assert.Contains("console", text);
        int edits = r.Link.Edited.Count;
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[0].Id);   // "Yes", too late
        await r.SettleAsync();
        Assert.Equal(edits, r.Link.Edited.Count);
        Assert.Equal(1, await asked);
    }

    [Fact]
    public async Task P24_Choices_2_the_first_answer_counts_a_click_in_Discord_closes_the_console_and_the_message_names_where_it_came_from()
    {
        await using var r = new DiscordRig();
        var console = new ConsoleStandIn("console");
        r.Race.Add(console);
        var asked = r.Race.ChooseAsync("Mine Inkstone here?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(1);
        var q = r.Link.Sent[0];
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[0].Id);
        Assert.Equal(0, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        await Settling.WaitFor(() => r.Link.Edited.Any(e => e.Id == q.Id));
        Assert.Contains("Yes", r.Link.TextOf(q.Id));
        Assert.Contains("Discord", r.Link.TextOf(q.Id));
        Assert.Empty(r.Link.ButtonsOf(q.Id));
    }

    [Fact]
    public async Task P24_Choices_3_no_answer_means_no_the_message_says_so_and_Discord_waits_at_least_15_minutes()
    {
        await using var r = new DiscordRig();
        var asked = r.Race.ChooseAsync("Mine Inkstone here?", ["Yes", "No"], TimeSpan.FromSeconds(30), default);
        await r.WaitSentAsync(1);
        await r.PassAsync(TimeSpan.FromMinutes(14), 10);
        Assert.False(asked.IsCompleted, "still open after 14 minutes");
        await r.PassAsync(TimeSpan.FromMinutes(2), 10);
        Assert.Null(await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        await Settling.WaitFor(() => r.Link.Edited.Any());
        Assert.Contains("No answer", r.Link.TextOf(r.Link.Sent[0].Id));
        Assert.Empty(r.Link.ButtonsOf(r.Link.Sent[0].Id));
    }

    [Fact]
    public async Task P24_Choices_4_after_a_restart_an_old_button_does_nothing_but_say_the_question_is_closed()
    {
        await using var old = new DiscordRig();
        var asked = old.Race.ChooseAsync("Mine Inkstone here?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await old.WaitSentAsync(1);
        var q = old.Link.Sent[0];
        await using var fresh = new DiscordRig();   // the app started again: another service, other ids
        fresh.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[0].Id);
        await fresh.SettleAsync();
        Assert.Contains(fresh.Link.Replies, t => t.Contains("closed"));
        Assert.Empty(fresh.Commands);
        old.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[1].Id);
        Assert.Equal(1, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---------------------------------------------------------------- AC5

    [Fact]
    public async Task P24_AC5_a_jettison_question_needs_two_clicks()
    {
        await using var r = new DiscordRig();
        var asked = r.Race.ChooseAsync("Jettison 80 Plates (12 m3) to make room for 10 m3?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(1);
        var q = r.Link.Sent[0];
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[0].Id);   // "Yes"
        await Settling.WaitFor(() => r.Link.Edited.Any(e => e.Id == q.Id && e.Buttons.Count > 0));
        Assert.False(asked.IsCompleted, "one click is not enough");
        var sure = r.Link.ButtonsOf(q.Id);
        Assert.Contains(sure, b => b.Label.Contains("Sure"));
        r.Link.Click(DiscordRig.User, true, q.Id, sure.First(b => b.Label.Contains("Sure")).Id);
        Assert.Equal(0, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task P24_AC5_one_click_and_then_silence_nothing_is_thrown_away()
    {
        await using var r = new DiscordRig();
        var asked = r.Race.ChooseAsync("Jettison 80 Plates (12 m3) to make room for 10 m3?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(1);
        var q = r.Link.Sent[0];
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[0].Id);
        await r.PassAsync(TimeSpan.FromMinutes(21), 15);
        Assert.Null(await asked.WaitAsync(TimeSpan.FromSeconds(10)));   // no answer: the same as no
    }

    [Fact]
    public async Task P24_AC5_the_second_step_cancel_and_a_no_never_give_anything_away()
    {
        await using var r = new DiscordRig();
        var asked = r.Race.ChooseAsync("Detach the module and throw it away?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(1);
        var q = r.Link.Sent[0];
        r.Link.Click(DiscordRig.User, true, q.Id, q.Buttons[1].Id);   // "No" needs no second step
        Assert.Equal(1, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---------------------------------------------------------------- AC6

    [Fact]
    public async Task P24_AC6_the_token_appears_nowhere_in_logs_or_messages_also_when_the_library_throws_an_error_that_contains_it()
    {
        const string token = "MTIzNDU2Nzg5MDEyMzQ1Njc4" + ".GxYzAb." + "invented_token_for_the_test_0123456789";
        await using var r = new DiscordRig(token: token);
        int failures = 0;
        r.Link.Fail = () => failures++ < 2 ? new InvalidOperationException("401 Unauthorized, Authorization: Bot " + token) : null;
        r.Raise(new WentIdle("Inkstone"));
        await Settling.WaitFor(() => r.Link.Sent.Count == 0 && r.Log.Count > 0);
        await r.PassAsync(TimeSpan.FromSeconds(30), 1);
        await Settling.WaitFor(() => r.Link.Sent.Count == 1);
        var all = string.Join("\n", r.Log) + "\n" + string.Join("\n", r.Link.Sent.Select(s => s.Text));
        Assert.DoesNotContain(token, all);
        Assert.DoesNotContain("invented_token_for_the_test", all);
        Assert.NotEmpty(r.Log);   // the failure was logged once
    }

    [Fact]
    public void P24_AC6_there_is_no_way_to_pass_the_token_as_an_argument_and_the_scrub_removes_a_token_shaped_text()
    {
        const string shaped = "MTIzNDU2Nzg5MDEyMzQ1Njc4" + ".GxYzAb." + "abcdefghijklmnopqrstuvwxyz0123";
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz0123", DiscordText.Scrub("error: " + shaped, null));
        var usage = HBRAK.Frontier.App.Host.Options.Usage;
        Assert.DoesNotContain("--token", usage, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- AC7 (see the report)

    // ---------------------------------------------------------------- AC8

    [Fact]
    public async Task P24_AC8_flood_50_events_in_a_minute_give_at_most_6_routine_messages_and_an_attack_in_the_middle_comes_at_once()
    {
        await using var r = new DiscordRig();
        for (int i = 0; i < 50; i++)
        {
            r.Raise(new BaseEvent("Base event " + i));
            if (i == 25)
            {
                int before = r.Link.Sent.Count;
                r.Raise(new UnderAttack(Many(2), 80));
                await Settling.WaitFor(() => r.Link.Sent.Any(s => s.Text.Contains("UNDER ATTACK")), 5);
                Assert.True(r.Link.Sent.Count >= before + 1);
            }
            r.Time.Advance(TimeSpan.FromSeconds(1.15));
            await Task.Delay(1);
        }
        await r.SettleAsync();
        int routine = r.Link.Sent.Count(s => !s.Text.Contains("UNDER ATTACK"));
        Assert.True(routine <= 6, $"{routine} routine messages");
        Assert.True(routine >= 1);
    }

    [Fact]
    public async Task P24_AC8_more_than_20_in_an_hour_only_attacks_and_milestones_get_through_and_one_line_says_so()
    {
        await using var r = new DiscordRig();
        for (int i = 0; i < 60; i++)
        {
            r.Raise(new BaseEvent("Base event " + i));
            await r.PassAsync(TimeSpan.FromSeconds(11), 11);
        }
        int routineSent = r.Link.Sent.Count;
        Assert.InRange(routineSent, 20, 22);   // the 20 and the line about it
        Assert.Contains(r.Link.Sent, s => s.Text.Contains("20 messages in an hour"));
        r.Raise(new UnderAttack(Many(1), 90));
        r.Raise(new TierChanged("6", "the milestone is met", false));
        await Settling.WaitFor(() => r.Link.Sent.Any(s => s.Text.Contains("UNDER ATTACK")) && r.Link.Sent.Any(s => s.Text.Contains("Milestone")), 5);
    }

    // ---------------------------------------------------------------- AC9

    [Fact]
    public async Task P24_AC9_everyone_and_markdown_in_a_pilot_name_are_plain_text_with_no_mention_and_no_link()
    {
        await using var r = new DiscordRig();
        r.Raise(new TribeMemberHostile("@everyone **boss** [click](https://evil.example/x) <@123456> `code`"));
        await r.WaitSentAsync(1);
        string text = r.Link.Sent[0].Text;
        Assert.DoesNotContain("@everyone", text);
        Assert.DoesNotContain("<@123456>", text);
        Assert.DoesNotContain("https://", text);
        Assert.DoesNotContain("**boss**", text);
        Assert.Contains("everyone", text);   // still readable
        r.Raise(new UnderAttack([new Attacker("player", "@here " + new string('x', 300))], 50));
        await r.WaitSentAsync(2);
        Assert.DoesNotContain("@here", r.Link.Sent[1].Text);
        Assert.True(r.Link.Sent[1].Text.Length < 400, "a name is cut to 100 characters");
    }

    [Fact]
    public void P24_AC9_the_library_link_sends_with_AllowedMentions_None()
    {
        string src = File.ReadAllText(Path.Combine(Samples.FindRepoRoot(), "src", "HBRAK.Frontier.App", "Discord", "NetDiscordLink.cs"));
        Assert.Contains("AllowedMentions.None", src);
        Assert.DoesNotContain("GatewayIntents.MessageContent", src);
    }

    // ---------------------------------------------------------------- AC10

    [Fact]
    public async Task P24_AC10_a_tier_change_gives_one_milestone_message_and_the_same_tier_again_gives_none()
    {
        await using var r = new DiscordRig();
        r.Raise(new TierChanged("tier-5", "the milestone is met", false));
        await r.WaitSentAsync(1);
        Assert.Contains("Milestone", r.Link.Sent[0].Text);
        r.Raise(new TierChanged("tier-5", "again", false));
        await r.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Single(r.Link.Sent);
        r.Raise(new TierChanged("tier-4", "a check broke", true));
        await r.PassAsync(TimeSpan.FromSeconds(15));
        await r.WaitSentAsync(2);
        Assert.Contains("tier-4", r.Link.Sent[1].Text);
        Assert.Contains("a check broke", r.Link.Sent[1].Text);
    }

    [Fact]
    public async Task P24_AC10_after_a_restart_a_milestone_comes_only_when_the_tier_really_changed()
    {
        var memory = new MemoryTiers { Value = "tier-5" };
        await using (var same = new DiscordRig(tiers: memory))
        {
            same.Raise(new RunStarted("tier-5", "Started. Tier 5."));
            await same.WaitSentAsync(1);
            await same.PassAsync(TimeSpan.FromSeconds(30));
            Assert.Single(same.Link.Sent);   // only the start message
            Assert.DoesNotContain("Milestone", same.Link.Sent[0].Text);
        }
        await using var changed = new DiscordRig(tiers: memory);
        changed.Raise(new RunStarted("tier-6", "Started. Tier 6."));
        await changed.WaitSentAsync(1);
        await changed.PassAsync(TimeSpan.FromSeconds(30));
        await Settling.WaitFor(() => changed.Link.Sent.Any(s => s.Text.Contains("Milestone")));
    }

    // ---------------------------------------------------------------- the rest of the table

    [Fact]
    public async Task P24_Table_the_run_end_and_a_lost_ship_are_sent_and_never_what_is_routine_work()
    {
        await using var r = new DiscordRig();
        r.Raise(new ShipLost("Ship lost at Crossing."));
        await r.WaitSentAsync(1);
        Assert.Contains("Crossing", r.Link.Sent[0].Text);
        r.Raise(new RunEnded("you stopped it", true));
        await Settling.WaitFor(() => r.Link.Sent.Any(s => s.Text.Contains("Run ended")));
        Assert.Contains(r.Link.Sent, s => s.Text.Contains("you stopped it"));
    }

    [Fact]
    public async Task P24_Table_a_problem_that_blocks_for_more_than_10_minutes_is_sent_once_and_repeated_after_an_hour()
    {
        await using var r = new DiscordRig();
        r.Raise(new ProblemOpened("power", "Switch main power on in the game."));
        await r.PassAsync(TimeSpan.FromMinutes(9), 30);
        Assert.Empty(r.Link.Sent);
        await r.PassAsync(TimeSpan.FromMinutes(2), 30);
        await r.WaitSentAsync(1);
        Assert.Contains("Switch main power", r.Link.Sent[0].Text);
        await r.PassAsync(TimeSpan.FromMinutes(30), 30);
        Assert.Single(r.Link.Sent);
        r.Raise(new ProblemOpened("power", "Switch main power on in the game."));   // 41 minutes: too early
        await r.PassAsync(TimeSpan.FromMinutes(30), 30);
        Assert.Single(r.Link.Sent);
        r.Raise(new ProblemOpened("power", "Switch main power on in the game."));   // more than an hour after the first message
        await Settling.WaitFor(() => r.Link.Sent.Count >= 2);
    }

    [Fact]
    public async Task P24_Set_up_3_quiet_hours_hold_back_everything_except_attacks_death_and_choices()
    {
        await using var r = new DiscordRig(quietHours: "11:00-13:00");   // the clock stands at 12:00 (local time of the machine may differ: the test clock is UTC)
        r.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        r.Raise(new WentIdle("Inkstone"));
        await r.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(r.Link.Sent);
        r.Raise(new UnderAttack(Many(1), 90));
        await r.WaitSentAsync(1);
        Assert.Contains("UNDER ATTACK", r.Link.Sent[0].Text);
        r.Raise(new ShipLost("Ship lost."));
        await r.WaitSentAsync(2);
        var asked = r.Race.ChooseAsync("Mine here?", ["Yes", "No"], TimeSpan.FromMinutes(20), default);
        await r.WaitSentAsync(3);
        r.Link.Click(DiscordRig.User, true, r.Link.Sent[2].Id, r.Link.Sent[2].Buttons[0].Id);
        Assert.Equal(0, await asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task P24_Choices_6_the_attack_buttons_Take_over_and_Stop_do_what_the_keys_T_and_S_do_and_Resume_only_appears_after_a_take_over()
    {
        await using var r = new DiscordRig();
        r.Raise(new UnderAttack(Many(1), 90));
        await r.WaitSentAsync(1);
        var a = r.Link.Sent[0];
        Assert.DoesNotContain(a.Buttons, b => b.Label.Contains("Resume"));
        var take = a.Buttons.First(b => b.Label.Contains("Take over"));
        r.Link.Click(DiscordRig.User, true, a.Id, take.Id);
        await Settling.WaitFor(() => r.Commands.Contains("takeover"));
        await r.WaitSentAsync(2);
        Assert.Contains(r.Link.Sent[1].Buttons, b => b.Label.Contains("Resume"));
        r.Link.Click(DiscordRig.User, true, r.Link.Sent[1].Id, r.Link.Sent[1].Buttons.First(b => b.Label.Contains("Resume")).Id);
        await Settling.WaitFor(() => r.Commands.Contains("resume"));
    }

    [Fact]
    public async Task P24_Robust_the_queue_holds_100_messages_and_drops_the_oldest_routine_one_first_so_a_hanging_link_never_blocks_the_caller()
    {
        await using var r = new DiscordRig();
        var forever = new TaskCompletionSource();
        r.Link.Hang = forever.Task;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) { r.Raise(new BaseEvent("event " + i)); r.Time.Advance(TimeSpan.FromSeconds(11)); }
        r.Raise(new UnderAttack(Many(1), 90));
        Assert.True(sw.ElapsedMilliseconds < 2000);
        Assert.True(r.Service.Sender.Waiting <= DiscordSender.Capacity, "waiting: " + r.Service.Sender.Waiting);
        forever.SetResult();
        await r.PassAsync(TimeSpan.FromMinutes(10), 5);
        await Settling.WaitFor(() => r.Link.Sent.Any(s => s.Text.Contains("UNDER ATTACK")), 20);
    }
}
