using System.Text.Json.Nodes;
using HBRAK.Frontier.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec25;

/// <summary>Spec 25 acceptance criteria 2-8 and the job kinds, on the fake game with the real orchestrator behind the page.</summary>
[Collection("ui")]
public class JobTests
{
    private static JsonArray Queue(JsonObject s) => s["queue"]!.AsArray();
    private static bool QueueEmpty(JsonObject s) => Queue(s).Count == 0;
    private static IEnumerable<JsonObject> Steps(JsonObject s) => s["now"]?["steps"]?.AsArray().Select(x => x!.AsObject()) ?? [];
    private static int Rank(string st) => st switch { "next" => 0, "doing" => 1, _ => 2 };
    private static string Describe(JsonObject s) => s["now"] is JsonObject n ? n["title"] + ": " + string.Join(" | ", Steps(s).Select(x => $"{x["text"]}[{x["state"]}]")) : "no now";

    private static async Task<UiRig> ReadyAsync(Action<UiRig>? world = null)
    {
        var rig = new UiRig();
        rig.PrepareWorld();
        world?.Invoke(rig);
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        return rig;
    }

    // ---------------------------------------------------------------- AC2

    [Fact]
    public async Task P25_AC2_get_60_Bloom_the_steps_appear_in_order_before_the_work_starts_go_from_next_to_doing_to_done_one_Mine_line_grows_and_the_job_ends_Done()
    {
        using var rig = await ReadyAsync();
        double before = rig.Ghost.World.Total(UiRig.Bloom);
        await rig.AddGetAsync(UiRig.Bloom, 60);
        await rig.RunQueueAsync();
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => QueueEmpty(x) && x["now"] is JsonObject, "the job is done", 240, seen);
        await rig.WaitStateAsync(x => x["now"] is null || x["mode"]!["active"]!.GetValue<bool>() == false || QueueEmpty(x), "settle", 20, seen);
        var withNow = seen.Where(x => x["now"] is JsonObject).ToList();
        Assert.NotEmpty(withNow);

        var first = withNow.First();
        var texts = Steps(first).Select(x => x["text"]!.ToString()).ToList();
        Assert.True(texts.Count >= 3, "steps known from the start: " + string.Join(" | ", texts));
        Assert.StartsWith("Fly", texts[0]);
        Assert.StartsWith("Mine", texts[1]);
        Assert.StartsWith("Pick", texts[2]);
        Assert.True(Steps(first).Skip(1).All(x => x["state"]!.ToString() == "next"), "nothing but the first step has started when the plan first shows: " + Describe(first));

        var ranks = new Dictionary<string, int>();
        foreach (var st in withNow)
            foreach (var step in Steps(st))
            {
                string id = step["id"]!.ToString();
                int r = Rank(step["state"]!.ToString());
                if (ranks.TryGetValue(id, out int old)) Assert.True(r >= old, $"step '{step["text"]}' went back");
                ranks[id] = r;
            }

        Assert.All(withNow, x => Assert.Equal(1, Steps(x).Count(s => s["text"]!.ToString().StartsWith("Mine"))));
        var mined = withNow.Select(x => Steps(x).First(s => s["text"]!.ToString().StartsWith("Mine"))["done"]?.GetValue<double>()).Where(v => v is not null).Select(v => v!.Value).ToList();
        Assert.True(mined.Count > 0 && mined.Zip(mined.Skip(1), (a, b) => b >= a).All(b => b), "the Mine number only grows: " + string.Join(",", mined.Distinct()));
        Assert.True(mined.Max() > mined.Min(), "the Mine number grew");

        var last = seen.Last(x => QueueEmpty(x) && x["now"] is JsonObject);
        Assert.True(Steps(last).All(s => s["state"]!.ToString() == "done"), "finished lines stay visible and are done: " + Describe(last));
        Assert.True(rig.Ghost.World.Total(UiRig.Bloom) - before >= 60);
        var log = (await rig.StateAsync())["log"]!.AsArray().Select(l => l!["text"]!.ToString()).ToList();
        Assert.Contains(log, l => l.Contains("done", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- AC3

    [Fact]
    public async Task P25_AC3_get_5000_kg_of_a_material_is_mined_refined_and_done_when_the_stock_grew_by_5000_not_before()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.NickelIron);
        var add = await rig.AddJob($$"""{"kind":"get","typeId":{{UiRig.NickelIron}},"amount":5000}""");
        Assert.Equal(200, add.Status);
        await rig.RunQueueAsync();
        var seen = new List<JsonObject>();
        double deltaWhenGone = double.NaN;
        var stop = DateTime.UtcNow.AddSeconds(300);
        while (DateTime.UtcNow < stop)
        {
            var s = await rig.StateAsync();
            seen.Add(s);
            if (QueueEmpty(s)) { deltaWhenGone = w.Total(UiRig.NickelIron) - before; break; }
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(3);
        }
        var texts = seen.SelectMany(Steps).Select(s => s["text"]!.ToString()).Distinct().ToList();
        Assert.Contains(texts, t => t.StartsWith("Mine"));
        Assert.Contains(texts, t => t.StartsWith("Refine") || t.StartsWith("Make"));
        Assert.Contains("Collect", texts);
        Assert.False(double.IsNaN(deltaWhenGone), "the job did not end");
        Assert.True(deltaWhenGone >= 5000, $"the stock had grown by {deltaWhenGone} when the job was gone");
    }

    // ---------------------------------------------------------------- AC4

    [Fact]
    public async Task P25_AC4_two_jobs_and_auto_on_job_1_then_job_2_then_the_tiers()
    {
        using var rig = await ReadyAsync();
        string j1 = await rig.AddGetAsync(UiRig.Inkstone, 7);
        string j2 = await rig.AddGetAsync(UiRig.Inkstone, 7);
        await rig.Post("/api/auto", """{"on":true}""");
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => QueueEmpty(x) && x["now"]?["source"]?.ToString() == "auto", "both jobs done and the tiers working", 240, seen);
        var order = new List<string>();
        foreach (var st in seen)
        {
            if (st["now"] is not JsonObject n) continue;
            string tag = n["source"]!.ToString() == "manual" ? n["jobId"]!.ToString() : "auto";
            if (order.Count == 0 || order[^1] != tag) order.Add(tag);
        }
        Assert.True(order.Count >= 3 && order[0] == j1 && order[1] == j2 && order[2] == "auto", string.Join(" > ", order));
    }

    [Fact]
    public async Task P25_AC4_auto_off_after_job_2_the_ship_rests_with_main_power_off_and_no_tier_work_starts()
    {
        using var rig = await ReadyAsync();
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        await rig.RunQueueAsync();
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => QueueEmpty(x) && x["mode"]!["resting"]!.GetValue<bool>() && x["ship"]!["power"]!.GetValue<bool>() == false, "both done and resting with the power off", 300, seen);
        Assert.DoesNotContain(seen, x => x["now"]?["source"]?.ToString() == "auto");
        Assert.False(rig.Ghost.World.Power);
        Assert.Contains(rig.Ghost.Calls, c => c.Command == "set_ship_power");
    }

    // ---------------------------------------------------------------- AC5

    [Fact]
    public async Task P25_AC5_restart_in_the_middle_of_a_job_it_is_paused_and_after_Run_queue_only_the_rest_is_fetched()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.Inkstone);
        await rig.AddGetAsync(UiRig.Inkstone, 35);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.Total(UiRig.Inkstone) - before >= 14, "a part of it is mined", 180);
        await rig.RestartAsync();
        var s = await rig.WaitStateAsync(x => x["connection"]!["state"]!.ToString() == "connected" && Queue(x).Count > 0, "connected again with the saved job");
        double mid = w.Total(UiRig.Inkstone) - before;
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        s = await rig.StateAsync();
        Assert.Equal("paused", Queue(s)[0]!["state"]!.ToString());
        Assert.True(Math.Abs(w.Total(UiRig.Inkstone) - before - mid) < 7.1, "nothing was fetched while paused");
        await rig.RunQueueAsync();
        await rig.WaitStateAsync(QueueEmpty, "the rest is fetched", 240);
        double total = w.Total(UiRig.Inkstone) - before;
        Assert.True(total >= 35, $"the goal is reached: {total}");
        Assert.True(total < 35 + 14, $"only the rest was fetched, not 35 again: {total}");
    }

    // ---------------------------------------------------------------- AC6

    [Fact]
    public async Task P25_AC6_auto_off_during_a_beam_the_beam_is_off_and_the_ship_stopped_within_15_seconds_and_a_smelting_job_runs_on()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        var recipe = w.Recipes.First(r => !r.Print && r.FacilityIds.Contains(FakeWorld.ProcessorId));
        var now = rig.Time.GetUtcNow();
        w.Jobs[FakeWorld.ProcessorId] = new FakeJob { JobId = w.NewJobId(), ModuleId = FakeWorld.ProcessorId, Recipe = recipe, Runs = 25, RunsMade = 0, StartedAt = now, EndsAt = now.AddHours(2) };
        await rig.Post("/api/auto", """{"on":true}""");
        await rig.WaitWorldAsync(() => w.BeamFiring, "auto mode mines something by itself", 180);
        var t0 = rig.Time.GetUtcNow();
        await rig.Post("/api/auto", """{"on":false}""");
        await rig.WaitWorldAsync(() => !w.BeamFiring, "the beam goes off", 60);
        var took = rig.Time.GetUtcNow() - t0;
        Assert.True(took <= TimeSpan.FromSeconds(15), $"beam off after {took.TotalSeconds:0} s");
        Assert.Contains(rig.Ghost.Calls, c => c.Command == "stop_mining");
        await rig.WaitWorldAsync(() => w.Speed < 0.5, "the ship is stopped", 30);
        var s = await rig.StateAsync();
        Assert.False(s["mode"]!["auto"]!.GetValue<bool>());
        Assert.True(s["mode"]!["active"]!.GetValue<bool>());
        Assert.True(w.Jobs.ContainsKey(FakeWorld.ProcessorId), "the smelting job was not touched");
        Assert.Equal(25, w.Jobs[FakeWorld.ProcessorId].Runs);
    }

    [Fact]
    public async Task P25_AC6_auto_off_does_not_interrupt_a_queued_job_it_finishes()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.Inkstone);
        await rig.AddGetAsync(UiRig.Inkstone, 21);
        await rig.Post("/api/auto", """{"on":true}""");
        await rig.WaitWorldAsync(() => w.BeamFiring, "the queued job mines", 180);
        await rig.Post("/api/auto", """{"on":false}""");
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(QueueEmpty, "the queued job finishes", 240, seen);
        Assert.True(w.Total(UiRig.Inkstone) - before >= 21);
        var log = seen.Last()["log"]!.AsArray().Select(l => l!["text"]!.ToString());
        Assert.DoesNotContain(log, l => l.Contains("Interrupted", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- AC7

    [Fact]
    public async Task P25_AC7_an_attack_during_a_manual_job_Now_shows_the_escape_and_afterwards_the_job_goes_on()
    {
        using var rig = await ReadyAsync(r =>
        {
            var second = r.Ghost.World.AddRock(UiRig.Inkstone, "Inkstone", 1, rockTypeName: "Bone");   // a second rock far away, beyond the clearance of the attack
            second.TypeId = UiRig.Bone;
            second.Position = new HBRAK.Frontier.Domain.Vec3(r.Ghost.World.ShipPosition.X - 60_000, r.Ghost.World.ShipPosition.Y, r.Ghost.World.ShipPosition.Z);
            second.ChunkGroup = "Carbonaceous Regoliths";
        });
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.Inkstone);
        await rig.AddGetAsync(UiRig.Inkstone, 21);
        await rig.RunQueueAsync();
        await rig.WaitWorldAsync(() => w.BeamFiring, "the job mines", 180);
        rig.Ghost.Raise("attacked_by", new { attacker = "someone", source = "npc" });
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => x["now"]?["title"]?.ToString().Contains("scap", StringComparison.OrdinalIgnoreCase) == true, "Now shows the escape", 30, seen);
        await rig.WaitStateAsync(QueueEmpty, "afterwards the job goes on and is done", 240, seen);
        Assert.True(w.Total(UiRig.Inkstone) - before >= 21);
    }

    // ---------------------------------------------------------------- AC8

    [Fact]
    public async Task P25_AC8_a_failed_job_shows_why_the_next_one_starts_and_retry_takes_the_failed_one_again()
    {
        using var rig = await ReadyAsync();
        var w = rig.Ghost.World;
        double before = w.Total(UiRig.Inkstone);
        var bad = await rig.AddJob("""{"kind":"go","placeId":"nowhere-at-all"}""");
        string badId = bad.Body!["id"]!.ToString();
        await rig.AddGetAsync(UiRig.Inkstone, 7);
        await rig.RunQueueAsync();
        var s = await rig.WaitStateAsync(x => Queue(x).Count == 1 && Queue(x)[0]!["state"]!.ToString() == "failed", "the failed job stays, the next one is done", 240);
        var failed = Queue(s)[0]!;
        Assert.Equal(badId, failed["id"]!.ToString());
        Assert.True(failed["text"]?.ToString().Length > 3, "a reason is shown");
        Assert.True(w.Total(UiRig.Inkstone) - before >= 7, "the next job ran");
        var retry = await rig.Post($"/api/queue/{badId}/retry");
        Assert.Equal(200, retry.Status);
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => Queue(x).Count == 1 && Queue(x)[0]!["state"]!.ToString() is "failed" && x["log"]!.AsArray().Count > s["log"]!.AsArray().Count, "it is tried again and fails again with its reason", 120, seen);
        Assert.Contains(seen, x => Queue(x).Count == 1 && Queue(x)[0]!["state"]!.ToString() is "waiting" or "running" || x["now"]?["jobId"]?.ToString() == badId || x["log"]!.AsArray().Count > s["log"]!.AsArray().Count);
    }

    [Fact]
    public async Task P25_Jobs_4_a_job_that_cannot_work_is_refused_at_once_with_one_sentence()
    {
        using var rig = await ReadyAsync();
        var noAmount = await rig.AddJob($$"""{"kind":"get","typeId":{{UiRig.Inkstone}},"amount":0}""");
        var noItem = await rig.AddJob("""{"kind":"get","typeId":123456789,"amount":10}""");
        var noOre = await rig.AddJob($$"""{"kind":"search","typeId":{{UiRig.NickelIron}}}""");
        var tooBig = await rig.AddJob($$"""{"kind":"get","typeId":{{UiRig.Inkstone}},"amount":100000000}""");
        var unknownKind = await rig.AddJob("""{"kind":"dance"}""");
        foreach (var (name, r) in new[] { ("amount 0", noAmount), ("unknown item", noItem), ("search for a material", noOre), ("does not fit the hold", tooBig), ("unknown kind", unknownKind) })
        {
            Assert.True(r.Status == 400, name + " gave " + r.Status);
            Assert.False(string.IsNullOrWhiteSpace(r.Body?["error"]?.ToString()));
        }
        Assert.Empty(Queue(await rig.StateAsync()));
    }

    [Fact]
    public async Task P25_Jobs_6_the_queue_can_be_reordered_entries_removed_and_it_holds_at_most_50()
    {
        using var rig = await ReadyAsync();
        string a = await rig.AddGetAsync(UiRig.Inkstone, 5);
        string b = await rig.AddGetAsync(UiRig.Bloom, 5);
        string c = (await rig.AddJob("""{"kind":"rest"}""")).Body!["id"]!.ToString();
        Assert.Equal(200, (await rig.Post($"/api/queue/{c}/move", """{"to":0}""")).Status);
        Assert.Equal([c, a, b], Queue(await rig.StateAsync()).Select(q => q!["id"]!.ToString()).ToArray());
        Assert.Equal(200, (await rig.Api(HttpMethod.Delete, $"/api/queue/{a}")).Status);
        Assert.Equal([c, b], Queue(await rig.StateAsync()).Select(q => q!["id"]!.ToString()).ToArray());
        for (int i = 0; i < 60; i++) await rig.AddJob("""{"kind":"rest"}""");
        Assert.Equal(50, Queue(await rig.StateAsync()).Count);
        var over = await rig.AddJob("""{"kind":"rest"}""");
        Assert.Equal(400, over.Status);
    }

    [Fact]
    public async Task P25_Jobs_6_the_queue_is_saved_in_data_queue_json_and_a_corrupt_file_is_renamed_to_bad_and_the_app_starts_with_an_empty_queue()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        File.WriteAllText(Path.Combine(rig.DataDir, "queue.json"), "{ this is not json");
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        Assert.Empty(Queue(await rig.StateAsync()));
        Assert.True(File.Exists(Path.Combine(rig.DataDir, "queue.json.bad")));
        await rig.AddJob("""{"kind":"rest"}""");
        Assert.True(File.Exists(Path.Combine(rig.DataDir, "queue.json")));
        Assert.False(File.Exists(Path.Combine(rig.DataDir, "queue.json.tmp")));
    }

    // ---------------------------------------------------------------- the other kinds of job

    [Fact]
    public async Task P25_Jobs_go_to_a_known_place_ends_Done_and_the_ship_is_there()
    {
        using var rig = new UiRig();
        var (ink, _) = rig.PrepareWorld();
        var near = new HBRAK.Frontier.Domain.Vec3(rig.Ghost.World.ShipPosition.X + 6_000, rig.Ghost.World.ShipPosition.Y - 4_000, rig.Ghost.World.ShipPosition.Z);
        rig.WritePlaces([("quiet-spot", near)]);
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var list = await rig.PlacesAsync();
        Assert.Contains(list, p => p!["id"]!.ToString() == "quiet-spot");
        var add = await rig.AddJob("""{"kind":"go","placeId":"quiet-spot"}""");
        Assert.Equal(200, add.Status);
        await rig.RunQueueAsync();
        await rig.WaitStateAsync(QueueEmpty, "the go job is done", 240);
        Assert.True(rig.Ghost.World.Distance(rig.Ghost.World.ShipPosition, near) < 3_000, "the ship is at the place");
        _ = ink;
    }

    [Fact]
    public async Task P25_Jobs_home_without_a_base_goes_back_to_the_last_safe_place_and_ends_Done()
    {
        using var rig = new UiRig();
        rig.PrepareWorld();
        var start = rig.Ghost.World.ShipPosition;
        rig.WritePlaces([], safeRest: start);
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var w = rig.Ghost.World;
        await rig.AddGetAsync(UiRig.Inkstone, 7);   // moves the ship away to the rock
        var home = await rig.AddJob("""{"kind":"home"}""");
        Assert.Equal(200, home.Status);
        await rig.RunQueueAsync();
        await rig.WaitStateAsync(QueueEmpty, "both jobs are done", 300);
        Assert.True(w.Distance(w.ShipPosition, start) < 3_000, $"the ship is back where it began: {w.Distance(w.ShipPosition, start):0} m");
    }

    [Fact]
    public async Task P25_Jobs_search_for_an_ore_that_is_not_near_ends_Done_with_the_ore_found_and_a_message()
    {
        using var rig = new UiRig();
        var (ink, bloom) = rig.PrepareWorld(rockM: 12_000, leap: true);
        // the only Inkstone is far away: the first ring finds nothing, the growing search has to
        ink.Position = new HBRAK.Frontier.Domain.Vec3(rig.Ghost.World.ShipPosition.X + 160_000, rig.Ghost.World.ShipPosition.Y, rig.Ghost.World.ShipPosition.Z);
        _ = bloom;
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var add = await rig.AddJob($$"""{"kind":"search","typeId":{{UiRig.Inkstone}}}""");
        Assert.Equal(200, add.Status);
        await rig.RunQueueAsync();
        var seen = new List<JsonObject>();
        await rig.WaitStateAsync(x => QueueEmpty(x) || Queue(x).Any(q => q!["state"]!.ToString() == "failed"), "the search job ends", 60, seen);
        Assert.True(Queue(seen.Last()).Count == 0, "the search job did not finish: " + Queue(seen.Last()).ToJsonString());
        var s = seen.Last();
        var log = s["log"]!.AsArray().Select(l => l!["text"]!.ToString()).ToList();
        Assert.Contains(log, l => l.Contains("Found", StringComparison.OrdinalIgnoreCase));
        _ = ink;
    }

    [Fact]
    public async Task P25_Jobs_rest_parks_if_hot_and_switches_the_power_off_and_the_job_ends_Done()
    {
        using var rig = await ReadyAsync();
        await rig.AddJob("""{"kind":"rest"}""");
        await rig.RunQueueAsync();
        await rig.WaitStateAsync(x => QueueEmpty(x) && x["ship"]!["power"]!.GetValue<bool>() == false, "the rest job is done with the power off", 200);
        var power = string.Join(" ", rig.Ghost.Calls.Where(c => c.Command == "set_ship_power").Select(c => c.Arguments.ToJsonString()));
        Assert.True(!rig.Ghost.World.Power, "power calls: " + power + "; log: " + string.Join(" / ", (await rig.StateAsync())["log"]!.AsArray().Select(l => l!["text"]!.ToString())));
    }
}
