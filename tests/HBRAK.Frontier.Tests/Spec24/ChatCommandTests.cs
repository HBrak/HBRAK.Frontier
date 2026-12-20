using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Discord;
using HBRAK.Frontier.App.Ui;
using HBRAK.Frontier.Automation.Orchestration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec24;

/// <summary>Typed commands in the private chat (asked for by the user on 2026-12-19).</summary>
public class ChatCommandTests
{
    private sealed class Ship : IChatShip
    {
        public readonly List<string> Did = [];
        public List<PlaceChoice> Docks = [];
        private ApiResult Note(string s) { lock (Did) Did.Add(s); return ApiResult.Ok(new JsonObject { ["id"] = "j1" }); }
        private Task<ApiResult> N(string s) => Task.FromResult(Note(s));
        public JsonObject State() => new() { ["connection"] = new JsonObject { ["state"] = "connected" }, ["mode"] = new JsonObject { ["active"] = false, ["auto"] = false },
            ["ship"] = new JsonObject { ["fuel"] = 920.0, ["fuelMax"] = 1998.0, ["cargo"] = 187.0, ["cargoMax"] = 350.0, ["hull"] = 0.76, ["temperature"] = 340.0, ["power"] = true }, ["queue"] = new JsonArray() };
        public IReadOnlyList<(string Name, double Amount, string Unit)>? Inventory() => [("Copper", 392, "kg"), ("Control Frame", 8, "")];
        public Task<Objectives?> ObjectivesAsync(CancellationToken ct) => Task.FromResult<Objectives?>(new(14, 46, [("Assembly", [("Continue", false)])]));
        public Roadmap? Next() => new(8, 11, "Scout the system", ["a"], ["Find a quiet place"], ["Assembler"], false);
        public Task<ApiResult> AutoAsync(bool on) => N("auto " + on);
        public Task<ApiResult> RunQueueAsync() => N("run");
        public Task<ApiResult> StopAsync() => N("stop");
        public Task<ApiResult> FleeAsync() => N("flee");
        public Task<ApiResult> ParkAsync() => N("park");
        public Task<ApiResult> TakeOverAsync() => N("takeover");
        public Task<ApiResult> ResumeAsync() => N("resume");
        public Task<ApiResult> SkipAsync() => N("skip");
        public Task<ApiResult> AddJobAsync(JsonElement body) => N("add " + body.GetRawText());
        public Task<ApiResult> MoveAsync(string id, int to) => N("move " + id + " " + to);
        public JsonArray Items(string q) => "Iron".Contains(q, StringComparison.OrdinalIgnoreCase) ? [new JsonObject { ["typeId"] = 34, ["name"] = "Iron", ["kind"] = "material", ["unit"] = "kg" }] : [];
        public Task<IReadOnlyList<PlaceChoice>> DocksAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlaceChoice>>(Docks);
        public Task<IReadOnlyList<PlaceChoice>> SitesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlaceChoice>>([new("go", "p1", "Crossing, 329 K")]);
    }

    private readonly FakeTimeProvider _time = new();
    private readonly Ship _ship = new();
    private ChatCommands Chat() => new(_ship, _time);

    [Fact]
    public async Task Dock_offers_the_docks_and_one_click_queues_it_first_and_starts_the_queue()
    {
        _ship.Docks = [new("dock", "111", "Platform, 2 km"), new("dock", "222", "Station, 9 km")];
        var chat = Chat();
        var (_, buttons) = await chat.HandleAsync("Dock", default);
        Assert.Equal(["Platform, 2 km", "Station, 9 km"], buttons.Select(b => b.Label));
        Assert.Empty(_ship.Did);
        Assert.NotNull(await chat.ClickAsync(buttons[1].Id));
        Assert.Contains("\"kind\":\"dock\"", _ship.Did[0]);
        Assert.Contains("222", _ship.Did[0]);
        Assert.Equal(["move j1 0", "run"], _ship.Did.Skip(1));
        Assert.Null(await chat.ClickAsync(buttons[0].Id));      // one choice per message
        Assert.Null(await chat.ClickAsync(buttons[1].Id));
        Assert.Equal(3, _ship.Did.Count);
    }

    [Fact]
    public async Task An_old_choice_is_closed()
    {
        _ship.Docks = [new("dock", "111", "Platform")];
        var chat = Chat();
        var (_, buttons) = await chat.HandleAsync("dock", default);
        _time.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(await chat.ClickAsync(buttons[0].Id));
        Assert.Empty(_ship.Did);
    }

    [Theory]
    [InlineData("stop", "stop")]
    [InlineData("/Park", "park")]
    [InlineData("auto on", "auto True")]
    [InlineData("AUTO OFF", "auto False")]
    [InlineData("take over", "takeover")]
    [InlineData("skip", "skip")]
    public async Task Simple_commands(string typed, string did)
    {
        await Chat().HandleAsync(typed, default);
        Assert.Equal([did], _ship.Did);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("help")]
    [InlineData("status")]
    [InlineData("inventory")]
    [InlineData("next")]
    [InlineData("objectives")]
    [InlineData("auto")]
    [InlineData("get iron")]
    [InlineData("get -5 iron")]
    [InlineData("delete everything")]
    [InlineData("")]
    public async Task These_change_nothing(string typed)
    {
        var (text, _) = await Chat().HandleAsync(typed, default);
        Assert.NotEmpty(text);
        Assert.Empty(_ship.Did);
    }

    [Fact]
    public async Task Inventory_lists_the_hold()
    {
        var (text, _) = await Chat().HandleAsync("inventory", default);
        Assert.Contains("Copper: 392 kg", text);
        Assert.Contains("Control Frame: 8", text);
    }

    [Fact]
    public async Task Get_asks_first()
    {
        var chat = Chat();
        var (_, buttons) = await chat.HandleAsync("get 5,000 iron", default);
        Assert.Equal("5,000 kg Iron", Assert.Single(buttons).Label);
        Assert.Empty(_ship.Did);
        await chat.ClickAsync(buttons[0].Id);
        Assert.Contains("\"typeId\":34", _ship.Did[0]);
    }

    [Fact]
    public async Task Only_the_user_in_the_private_chat_is_heard()
    {
        var link = new FakeLink();
        await using var service = new DiscordService(link, TimeProvider.System, 42, null, new NoTier(), new DiscordCommands(() => { }, () => Task.CompletedTask, () => { }, () => { }), _ => { }, t => t);
        service.Listen(Chat());
        link.Type(7, true, "stop");
        link.Type(42, false, "stop");
        await Task.Delay(100);
        Assert.Empty(_ship.Did);
        link.Type(42, true, "stop");
        for (int i = 0; i < 100 && link.Sent.Count == 0; i++) await Task.Delay(20);
        Assert.Equal(["stop"], _ship.Did);
        Assert.Single(link.Sent);
    }

    [Fact]
    public async Task The_bot_speaks_again_after_a_run_has_ended_and_every_fact_has_its_own_line()
    {
        var link = new FakeLink();
        await using var service = new DiscordService(link, TimeProvider.System, 42, null, new NoTier(), new DiscordCommands(() => { }, () => Task.CompletedTask, () => { }, () => { }), _ => { }, t => t);
        service.OnEvent(new RunEnded("safety stopped the run: stopped by the user; server shutdown in 2399 s", true));
        service.OnEvent(new UnderAttack([new Attacker("player", "Someone")], 80));
        for (int i = 0; i < 200 && link.Sent.Count < 2; i++) await Task.Delay(20);
        Assert.Contains(link.Sent, m => m.Text == "Run ended.\nStopped by the user\nServer shutdown in 2399 s");
        Assert.Contains(link.Sent, m => m.Text.Contains("UNDER ATTACK"));
    }

    private sealed class NoTier : ITierMemory { public string? Get() => null; public void Set(string tierId) { } }
}
