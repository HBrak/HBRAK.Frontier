using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost.Transport;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec25;

/// <summary>Spec 25 modes 3, acceptance criteria 1, 9, 11, and the pair and baseline buttons.</summary>
[Collection("ui")]
public class ConnectionTests
{
    private static string Conn(JsonObject s) => s["connection"]!["state"]!.ToString();

    // ---------------------------------------------------------------- AC1

    [Fact]
    public async Task P25_AC1_start_of_ui_with_a_saved_queue_no_act_is_sent_and_the_jobs_are_paused_until_Auto_or_Run_queue()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        rig.SeedQueue(("j1", "Get", UiRig.Inkstone, null, 60, 70, "Running"), ("j2", "Home", null, null, 0, null, "Waiting"));
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        var s = await rig.StateAsync();
        var queue = s["queue"]!.AsArray();
        Assert.Equal(2, queue.Count);
        Assert.All(queue, q => Assert.Equal("paused", q!["state"]!.ToString()));
        Assert.False(s["mode"]!["auto"]!.GetValue<bool>());
        Assert.False(s["mode"]!["active"]!.GetValue<bool>());
        Assert.NotEmpty(s["goals"]!.AsArray());   // the goals are shown beside the start
        rig.AssertNoAct();
        rig.AssertNoControl();
    }

    [Fact]
    public async Task P25_AC1_start_of_ui_without_a_saved_queue_nothing_acts_either()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        rig.AssertNoAct();
        rig.AssertNoControl();
    }

    [Fact]
    public async Task P25_AC1_the_press_on_Run_queue_is_the_start_it_arms_the_paused_jobs_and_then_acts_are_sent()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        await rig.AddJob("""{"kind":"home"}""");
        await rig.PassAsync(TimeSpan.FromMinutes(2));
        Assert.Empty(rig.Acts());
        var run = await rig.Post("/api/queue/run");
        Assert.Equal(200, run.Status);
        var s = await rig.WaitStateAsync(x => x["mode"]!["active"]!.GetValue<bool>(), "the run is active after the press");
        Assert.False(s["mode"]!["auto"]!.GetValue<bool>());
    }

    // ---------------------------------------------------------------- AC11

    [Fact]
    public async Task P25_AC11_without_the_game_the_page_opens_shows_no_game_and_jobs_can_be_added()
    {
        using var rig = new UiRig();
        rig.Spy.GameUp = false;
        await rig.StartAndSignInAsync();
        var s = await rig.WaitStateAsync(x => Conn(x) == "no_game", "no_game");
        Assert.False(string.IsNullOrWhiteSpace(s["connection"]!["text"]!.ToString()));
        var a = await rig.AddJob("""{"kind":"home"}""");
        var b = await rig.AddJob("""{"kind":"rest"}""");
        Assert.Equal(200, a.Status);
        Assert.Equal(200, b.Status);
        s = await rig.StateAsync();
        Assert.Equal(2, s["queue"]!.AsArray().Count);
        Assert.Null(s["ship"]);
        Assert.IsType<JsonArray>(s["log"]);
        Assert.IsType<JsonArray>(s["goals"]);
        Assert.IsType<JsonArray>(s["autoNext"]);
    }

    [Fact]
    public async Task P25_AC11_the_app_tries_to_connect_every_10_seconds_of_the_clock_and_not_much_more_often()
    {
        using var rig = new UiRig();
        rig.Spy.GameUp = false;
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "no_game", "no_game");
        await rig.PassAsync(TimeSpan.FromSeconds(2));
        int t0 = rig.Spy.CatalogTries;
        await rig.PassAsync(TimeSpan.FromSeconds(60));
        int tries = rig.Spy.CatalogTries - t0;
        Assert.InRange(tries, 5, 7);   // one try per 10 s
    }

    [Fact]
    public async Task P25_AC11_pressing_Auto_without_the_game_is_refused_with_a_sentence()
    {
        using var rig = new UiRig();
        rig.Spy.GameUp = false;
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "no_game", "no_game");
        var r = await rig.Post("/api/auto", """{"on":true}""");
        Assert.Equal(400, r.Status);
        Assert.False(string.IsNullOrWhiteSpace(r.Body?["error"]?.ToString()));
    }

    [Fact]
    public async Task P25_AC11_when_the_game_appears_it_connects_by_itself_and_still_nothing_acts_with_the_jobs_still_paused()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        rig.Spy.GameUp = false;
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "no_game", "no_game");
        await rig.AddJob("""{"kind":"home"}""");
        rig.Spy.GameUp = true;
        var s = await rig.WaitConnectedAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        s = await rig.StateAsync();
        Assert.Equal("connected", Conn(s));
        Assert.All(s["queue"]!.AsArray(), q => Assert.Equal("paused", q!["state"]!.ToString()));
        Assert.False(s["mode"]!["auto"]!.GetValue<bool>());
        Assert.False(s["mode"]!["active"]!.GetValue<bool>());
        rig.AssertNoAct();
        rig.AssertNoControl();
    }

    [Fact]
    public async Task P25_AC11_an_unapproved_list_of_commands_shows_baseline_with_the_action_accept_baseline()
    {
        using var rig = new UiRig(baseline: false);
        await rig.StartAndSignInAsync();
        var s = await rig.WaitStateAsync(x => Conn(x) == "baseline", "baseline");
        Assert.Equal("accept_baseline", s["connection"]!["action"]!.ToString());
        rig.AssertNoAct();
    }

    // ---------------------------------------------------------------- AC9

    [Fact]
    public async Task P25_AC9_a_question_is_answered_on_the_page_the_console_closes_its_own_and_the_question_is_gone()
    {
        using var rig = new UiRig(baseline: false);
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "baseline", "baseline");
        var accept = rig.Post("/api/connect", """{"action":"accept_baseline"}""");
        var s = await rig.WaitStateAsync(x => x["question"] is JsonObject, "the question on the page");
        var q = s["question"]!;
        Assert.Equal(2, q["options"]!.AsArray().Count);
        Assert.Contains("Approve", rig.Out.ToString());   // the console asked the same question
        var answer = await rig.Post("/api/answer", $$"""{"id":"{{q["id"]}}","index":0}""");
        Assert.Equal(200, answer.Status);
        Assert.Equal(200, (await accept).Status);
        Assert.Contains("answered in the page", rig.Out.ToString());
        s = await rig.StateAsync();
        Assert.Null(s["question"]);
        // a second answer to the closed question does nothing
        var again = await rig.Post("/api/answer", $$"""{"id":"{{q["id"]}}","index":1}""");
        Assert.Equal(400, again.Status);
        await rig.WaitStateAsync(x => Conn(x) == "connected", "approved list: connected");
        Assert.True(File.Exists(Path.Combine(rig.Root, "config", "ghost-baseline.json")));
    }

    [Fact]
    public async Task P25_AC9_answering_no_on_the_page_writes_no_baseline()
    {
        using var rig = new UiRig(baseline: false);
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "baseline", "baseline");
        var accept = rig.Post("/api/connect", """{"action":"accept_baseline"}""");
        var s = await rig.WaitStateAsync(x => x["question"] is JsonObject, "the question");
        await rig.Post("/api/answer", $$"""{"id":"{{s["question"]!["id"]}}","index":1}""");
        await accept;
        Assert.False(File.Exists(Path.Combine(rig.Root, "config", "ghost-baseline.json")));
        Assert.Equal("baseline", Conn(await rig.StateAsync()));
    }

    // ---------------------------------------------------------------- the pair button

    [Fact]
    public async Task P25_Calls_pair_sends_one_request_through_the_pair_runner_with_scopes_that_never_contain_wallet_also_when_pressed_twice()
    {
        using var rig = new UiRig();
        rig.Spy.NotPaired = true;
        var allow = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pair.Handler = (_, _) => allow.Task;
        await rig.StartAndSignInAsync();
        var s = await rig.WaitStateAsync(x => Conn(x) == "not_paired", "not_paired");
        Assert.Equal("pair", s["connection"]!["action"]!.ToString());
        var first = await rig.Post("/api/connect", """{"action":"pair"}""");
        var second = await rig.Post("/api/connect", """{"action":"pair"}""");
        Assert.Equal(200, first.Status);
        Assert.NotEqual(200, second.Status);
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Single(rig.Pair.Calls);
        var call = rig.Pair.Calls[0];
        Assert.Equal("pair", call.Args[0]);
        int at = call.Args.ToList().IndexOf("--scopes");
        Assert.True(at >= 0 && at + 1 < call.Args.Count, "the request names scopes");
        var scopes = call.Args[at + 1].Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(scopes);
        Assert.DoesNotContain(call.Args, a => a.Contains("wallet", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("wallet", scopes);
        // the user clicks Allow in the game: still one request, and the page connects by itself
        rig.Spy.NotPaired = false;
        allow.SetResult(new ProcessResult(0, "{}", "", false));
        await rig.WaitConnectedAsync();
        Assert.Single(rig.Pair.Calls);
    }

    [Fact]
    public async Task P25_Calls_pair_is_a_press_of_the_user_without_it_no_request_is_sent_however_long_the_app_waits()
    {
        using var rig = new UiRig();
        rig.Spy.NotPaired = true;
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "not_paired", "not_paired");
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Pair.Calls);
    }

    [Fact]
    public async Task P25_Calls_a_pair_request_that_the_game_refuses_is_said_on_the_page_and_does_not_send_a_second_one_by_itself()
    {
        using var rig = new UiRig();
        rig.Spy.NotPaired = true;
        rig.Pair.Handler = (_, _) => Task.FromResult(new ProcessResult(1, "", "pairing refused", false));
        await rig.StartAndSignInAsync();
        await rig.WaitStateAsync(x => Conn(x) == "not_paired", "not_paired");
        await rig.Post("/api/connect", """{"action":"pair"}""");
        var s = await rig.WaitStateAsync(x => x["log"]!.AsArray().Any(l => l!["text"]!.ToString().Contains("did not allow", StringComparison.OrdinalIgnoreCase)), "the refusal in the log of the page");
        Assert.Equal("not_paired", Conn(s));
        await rig.PassAsync(TimeSpan.FromMinutes(2));
        Assert.Single(rig.Pair.Calls);
    }
}
